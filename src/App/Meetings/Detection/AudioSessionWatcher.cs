using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Meetings
{
    // Primary signal: WASAPI capture sessions on every active capture endpoint.
    // IAudioSessionNotification.OnSessionCreated + IAudioSessionEvents.OnStateChanged give an
    // event-driven "app X (PID) opened / closed the mic" without opening the microphone.
    // COM callbacks only enqueue and signal; all COM work runs in Service on the MTA
    // detector thread. Session notifications require MTA (documented WASAPI rule).
    internal sealed class AudioSessionWatcher : IMicActivitySource
    {
        private const int ECapture = 1;
        private const uint DeviceStateActive = 1;
        private const uint ClsctxAll = 23;
        private const int StateActive = 1;
        private const int StateExpired = 2;
        private const int SFalse = 1;

        private enum ItemKind { Created, State, Disconnected, Devices }

        private sealed class Item
        {
            public ItemKind Kind;
            public string Key;          // session key (State/Disconnected) or endpoint id (Created)
            public object Control;      // Created
            public int State;
        }

        private sealed class Endpoint
        {
            public string Id;
            public IAudioSessionManager2 Manager;
            public SessionNotification Sink;
            public bool Registered;
        }

        private sealed class Session
        {
            public string Key;
            public string EndpointId;
            public IAudioSessionControl2 Control;
            public SessionEvents Sink;
            public bool Registered;
            public bool Active;
            public int Pid;
        }

        private readonly object _queueLock = new object();
        private readonly Queue<Item> _queue = new Queue<Item>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Dictionary<string, Endpoint> _endpoints = new Dictionary<string, Endpoint>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Session> _sessions = new Dictionary<string, Session>(StringComparer.Ordinal);
        private IMMDeviceEnumerator _enumerator;
        private DeviceNotification _deviceSink;
        private IntPtr _deviceSinkPtr;
        private IMicActivitySink _sink;
        private int _live;
        private volatile bool _closed;

        public string Name { get { return "capture sessions"; } }
        public WaitHandle WakeHandle { get { return _wake; } }
        public int LiveRegistrations { get { return Volatile.Read(ref _live); } }

        public void Start(IMicActivitySink sink)
        {
            _sink = sink;
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            _deviceSink = new DeviceNotification(this);
            _deviceSinkPtr = Marshal.GetComInterfaceForObject(_deviceSink, typeof(IMMNotificationClient));
            if (_enumerator.RegisterEndpointNotificationCallback(_deviceSinkPtr) == 0) Interlocked.Increment(ref _live);
            else { Marshal.Release(_deviceSinkPtr); _deviceSinkPtr = IntPtr.Zero; }
            SyncEndpoints();
        }

        public void Service()
        {
            while (true)
            {
                Item item;
                lock (_queueLock)
                {
                    if (_queue.Count == 0) return;
                    item = _queue.Dequeue();
                }
                if (_closed) { Release(item.Control); continue; }
                try
                {
                    switch (item.Kind)
                    {
                        case ItemKind.Created: AddSession(item.Key, item.Control); break;
                        case ItemKind.State: OnState(item.Key, item.State); break;
                        case ItemKind.Disconnected: RemoveSession(item.Key); break;
                        case ItemKind.Devices: SyncEndpoints(); break;
                    }
                }
                catch (Exception error) { Note("session event failed (" + error.GetType().Name + ")"); }
            }
        }

        // ---- callbacks (any COM thread): enqueue and signal only ----

        private void Enqueue(Item item)
        {
            if (_closed) { Release(item.Control); return; }
            lock (_queueLock)
            {
                if (item.Kind == ItemKind.Devices)
                    foreach (Item queued in _queue) if (queued.Kind == ItemKind.Devices) return;
                _queue.Enqueue(item);
            }
            try { _wake.Set(); } catch (ObjectDisposedException) { }
        }

        // ---- detector-thread work ----

        private void SyncEndpoints()
        {
            HashSet<string> present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IMMDeviceCollection devices;
            // A failed enumeration says nothing about which microphones exist, so keep what is registered.
            if (_enumerator.EnumAudioEndpoints(ECapture, DeviceStateActive, out devices) != 0 || devices == null) return;
            try
            {
                uint count;
                if (devices.GetCount(out count) != 0) return;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice device;
                    if (devices.Item(i, out device) != 0 || device == null) continue;
                    try
                    {
                        string id;
                        if (device.GetId(out id) != 0 || String.IsNullOrEmpty(id)) continue;
                        present.Add(id);
                        if (!_endpoints.ContainsKey(id)) AddEndpoint(id, device);
                    }
                    finally { Release(device); }
                }
            }
            finally { Release(devices); }
            List<string> gone = new List<string>();
            foreach (string id in _endpoints.Keys) if (!present.Contains(id)) gone.Add(id);
            for (int i = 0; i < gone.Count; i++) RemoveEndpoint(gone[i]);
        }

        private void AddEndpoint(string id, IMMDevice device)
        {
            Guid iid = typeof(IAudioSessionManager2).GUID;
            object raw;
            if (device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out raw) != 0 || raw == null) return;
            Endpoint endpoint = new Endpoint();
            endpoint.Id = id;
            endpoint.Manager = (IAudioSessionManager2)raw;
            endpoint.Sink = new SessionNotification(this, id);
            _endpoints[id] = endpoint;
            if (endpoint.Manager.RegisterSessionNotification(endpoint.Sink) == 0)
            {
                endpoint.Registered = true;
                Interlocked.Increment(ref _live);
            }
            // The session manager starts delivering notifications only after the client
            // has enumerated once; this also picks up sessions that already exist.
            IAudioSessionEnumerator sessions;
            if (endpoint.Manager.GetSessionEnumerator(out sessions) != 0 || sessions == null) return;
            try
            {
                int count;
                if (sessions.GetCount(out count) != 0) count = 0;
                for (int i = 0; i < count; i++)
                {
                    object control;
                    if (sessions.GetSession(i, out control) == 0 && control != null) AddSession(id, control);
                }
            }
            finally { Release(sessions); }
        }

        private void RemoveEndpoint(string id)
        {
            Endpoint endpoint;
            if (!_endpoints.TryGetValue(id, out endpoint)) return;
            _endpoints.Remove(id);
            List<string> keys = new List<string>();
            foreach (Session session in _sessions.Values) if (String.Equals(session.EndpointId, id, StringComparison.OrdinalIgnoreCase)) keys.Add(session.Key);
            for (int i = 0; i < keys.Count; i++) RemoveSession(keys[i]);
            if (endpoint.Registered)
            {
                try { endpoint.Manager.UnregisterSessionNotification(endpoint.Sink); } catch (Exception) { }
                endpoint.Registered = false;
                Interlocked.Decrement(ref _live);
            }
            Release(endpoint.Manager);
        }

        private void AddSession(string endpointId, object raw)
        {
            IAudioSessionControl2 control = raw as IAudioSessionControl2;
            if (control == null) { Release(raw); return; }
            string instance;
            if (control.GetSessionInstanceIdentifier(out instance) != 0 || String.IsNullOrEmpty(instance)) { Release(control); return; }
            string key = endpointId + "|" + instance;
            int pid;
            int pidResult = control.GetProcessId(out pid); // AUDCLNT_S_NO_SINGLE_PROCESS still gives the creator
            if (pidResult < 0) pid = 0;
            if (_sessions.ContainsKey(key) || control.IsSystemSoundsSession() != SFalse || pid == 0)
            {
                Release(control);
                return;
            }
            Session session = new Session();
            session.Key = key;
            session.EndpointId = endpointId;
            session.Control = control;
            session.Pid = pid;
            session.Sink = new SessionEvents(this, key);
            _sessions[key] = session;
            if (control.RegisterAudioSessionNotification(session.Sink) == 0)
            {
                session.Registered = true;
                Interlocked.Increment(ref _live);
            }
            int state;
            if (control.GetState(out state) == 0) OnState(key, state);
        }

        private void OnState(string key, int state)
        {
            Session session;
            if (!_sessions.TryGetValue(key, out session)) return;
            if (state == StateExpired) { RemoveSession(key); return; }
            bool active = state == StateActive;
            if (active == session.Active) return;
            session.Active = active;
            if (active) _sink.Active(key, session.Pid, null);
            else _sink.Inactive(key);
        }

        private void RemoveSession(string key)
        {
            Session session;
            if (!_sessions.TryGetValue(key, out session)) return;
            _sessions.Remove(key);
            if (session.Active && _sink != null) _sink.Inactive(key);
            session.Active = false;
            if (session.Registered)
            {
                try { session.Control.UnregisterAudioSessionNotification(session.Sink); } catch (Exception) { }
                session.Registered = false;
                Interlocked.Decrement(ref _live);
            }
            Release(session.Control);
        }

        private void Note(string line)
        {
            if (_sink != null) _sink.Note(line);
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            List<string> endpoints = new List<string>(_endpoints.Keys);
            for (int i = 0; i < endpoints.Count; i++) RemoveEndpoint(endpoints[i]);
            List<string> orphans = new List<string>(_sessions.Keys);
            for (int i = 0; i < orphans.Count; i++) RemoveSession(orphans[i]);
            if (_enumerator != null && _deviceSinkPtr != IntPtr.Zero)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_deviceSinkPtr); } catch (Exception) { }
                Marshal.Release(_deviceSinkPtr);
                _deviceSinkPtr = IntPtr.Zero;
                Interlocked.Decrement(ref _live);
            }
            lock (_queueLock)
            {
                while (_queue.Count > 0) Release(_queue.Dequeue().Control);
            }
            Release(_enumerator);
            _enumerator = null;
            _wake.Dispose();
        }

        private static void Release(object com)
        {
            if (com == null || !Marshal.IsComObject(com)) return;
            try { Marshal.ReleaseComObject(com); } catch (Exception) { }
        }

        // ---- COM sinks ----

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class SessionNotification : IAudioSessionNotification
        {
            private readonly AudioSessionWatcher _owner;
            private readonly string _endpointId;
            public SessionNotification(AudioSessionWatcher owner, string endpointId) { _owner = owner; _endpointId = endpointId; }

            public int OnSessionCreated(object newSession)
            {
                Item item = new Item();
                item.Kind = ItemKind.Created;
                item.Key = _endpointId;
                item.Control = newSession;
                _owner.Enqueue(item);
                return 0;
            }
        }

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class SessionEvents : IAudioSessionEvents
        {
            private readonly AudioSessionWatcher _owner;
            private readonly string _key;
            public SessionEvents(AudioSessionWatcher owner, string key) { _owner = owner; _key = key; }

            public int OnDisplayNameChanged(IntPtr name, IntPtr context) { return 0; }
            public int OnIconPathChanged(IntPtr path, IntPtr context) { return 0; }
            public int OnSimpleVolumeChanged(float volume, int mute, IntPtr context) { return 0; }
            public int OnChannelVolumeChanged(uint count, IntPtr volumes, uint changed, IntPtr context) { return 0; }
            public int OnGroupingParamChanged(IntPtr grouping, IntPtr context) { return 0; }

            public int OnStateChanged(int state)
            {
                Item item = new Item();
                item.Kind = ItemKind.State;
                item.Key = _key;
                item.State = state;
                _owner.Enqueue(item);
                return 0;
            }

            public int OnSessionDisconnected(int reason)
            {
                Item item = new Item();
                item.Kind = ItemKind.Disconnected;
                item.Key = _key;
                _owner.Enqueue(item);
                return 0;
            }
        }

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        private sealed class DeviceNotification : IMMNotificationClient
        {
            private readonly AudioSessionWatcher _owner;
            public DeviceNotification(AudioSessionWatcher owner) { _owner = owner; }

            private int Changed()
            {
                Item item = new Item();
                item.Kind = ItemKind.Devices;
                _owner.Enqueue(item);
                return 0;
            }

            public int OnDeviceStateChanged(string id, uint state) { return Changed(); }
            public int OnDeviceAdded(string id) { return Changed(); }
            public int OnDeviceRemoved(string id) { return Changed(); }
            public int OnDefaultDeviceChanged(int flow, int role, string id) { return 0; }
            public int OnPropertyValueChanged(string id, PropertyKey key) { return 0; }
        }

        // ---- interop ----

        [StructLayout(LayoutKind.Sequential)]
        internal struct PropertyKey
        {
            public Guid FormatId;
            public int PropertyId;
        }

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
            [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
            [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport]
        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out IMMDevice device);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
            [PreserveSig] int OpenPropertyStore(uint access, out IntPtr properties);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out uint state);
        }

        [ComImport]
        [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMNotificationClient
        {
            [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string id, uint state);
            [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string id, PropertyKey key);
        }

        [ComImport]
        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr groupingParam, uint flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr groupingParam, uint flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
            [PreserveSig] int RegisterSessionNotification(IAudioSessionNotification notification);
            [PreserveSig] int UnregisterSessionNotification(IAudioSessionNotification notification);
            [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
            [PreserveSig] int UnregisterDuckNotification(IntPtr notification);
        }

        [ComImport]
        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
        }

        [ComImport]
        [Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionNotification
        {
            [PreserveSig] int OnSessionCreated([MarshalAs(UnmanagedType.IUnknown)] object newSession);
        }

        [ComImport]
        [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionControl2
        {
            // IAudioSessionControl
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr context);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr context);
            [PreserveSig] int GetGroupingParam(out Guid grouping);
            [PreserveSig] int SetGroupingParam(ref Guid grouping, IntPtr context);
            [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents events);
            [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents events);
            // IAudioSessionControl2
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out int pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
        }

        [ComImport]
        [Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioSessionEvents
        {
            [PreserveSig] int OnDisplayNameChanged(IntPtr name, IntPtr context);
            [PreserveSig] int OnIconPathChanged(IntPtr path, IntPtr context);
            [PreserveSig] int OnSimpleVolumeChanged(float volume, int mute, IntPtr context);
            [PreserveSig] int OnChannelVolumeChanged(uint count, IntPtr volumes, uint changed, IntPtr context);
            [PreserveSig] int OnGroupingParamChanged(IntPtr grouping, IntPtr context);
            [PreserveSig] int OnStateChanged(int state);
            [PreserveSig] int OnSessionDisconnected(int reason);
        }
    }
}
