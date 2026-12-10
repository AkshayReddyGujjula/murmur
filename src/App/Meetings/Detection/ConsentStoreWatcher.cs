using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Murmur.App.Meetings
{
    // Secondary signal: the microphone ConsentStore under HKCU, watched with
    // RegNotifyChangeKeyValue (one-shot, re-armed after each change). Zero polling.
    // Unreliable on Windows 11 26200+ (reported to stop being written), so it only adds
    // candidates; the capture-session watcher carries the feature. Read-only: never writes.
    internal sealed class ConsentStoreWatcher : IMicActivitySource
    {
        private const string MicrophoneKey = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        private const int KeyNotify = 0x0010;
        private const int KeyRead = 0x20019;
        private const int NotifyName = 0x1;
        private const int NotifyLastSet = 0x4;
        private static readonly UIntPtr HkeyCurrentUser = new UIntPtr(0x80000001u);

        private readonly AutoResetEvent _changed = new AutoResetEvent(false);
        private readonly HashSet<string> _active = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // keys: "c:<exe or package>"
        private IntPtr _key;
        private IMicActivitySink _sink;
        private int _live;

        public string Name { get { return "microphone consent store"; } }
        public WaitHandle WakeHandle { get { return _changed; } }
        public int LiveRegistrations { get { return Volatile.Read(ref _live); } }

        public void Start(IMicActivitySink sink)
        {
            _sink = sink;
            int result = RegOpenKeyEx(HkeyCurrentUser, MicrophoneKey, 0, KeyNotify | KeyRead, out _key);
            if (result != 0) { _key = IntPtr.Zero; throw new InvalidOperationException("ConsentStore key unavailable (" + result + ")"); }
            Interlocked.Increment(ref _live);
            Arm();
            // Baseline only: an entry already "in use" at start is often stale (crashed app),
            // and the session watcher reports genuinely open microphones on its own.
            Dictionary<string, string> now = Scan();
            foreach (string key in now.Keys) _active.Add(key);
        }

        public void Service()
        {
            if (_key == IntPtr.Zero) return;
            Arm();
            Dictionary<string, string> now = Scan();
            foreach (KeyValuePair<string, string> entry in now)
                if (_active.Add(entry.Key)) _sink.Active(entry.Key, 0, entry.Value);
            List<string> stopped = new List<string>();
            foreach (string key in _active) if (!now.ContainsKey(key)) stopped.Add(key);
            for (int i = 0; i < stopped.Count; i++)
            {
                _active.Remove(stopped[i]);
                _sink.Inactive(stopped[i]);
            }
        }

        private void Arm()
        {
            int result = RegNotifyChangeKeyValue(_key, true, NotifyName | NotifyLastSet, _changed.SafeWaitHandle, true);
            if (result != 0 && _sink != null) _sink.Note("consent store watch could not re-arm (" + result + ")");
        }

        // In-use entries (LastUsedTimeStop == 0, LastUsedTimeStart != 0) of known meeting apps,
        // as key -> exe name. Only names are kept; full paths stay in the registry.
        private static Dictionary<string, string> Scan()
        {
            Dictionary<string, string> found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (RegistryKey mic = Registry.CurrentUser.OpenSubKey(MicrophoneKey, false))
                {
                    if (mic == null) return found;
                    foreach (string name in mic.GetSubKeyNames())
                    {
                        if (String.Equals(name, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                        {
                            using (RegistryKey classic = mic.OpenSubKey(name, false))
                            {
                                if (classic == null) continue;
                                foreach (string path in classic.GetSubKeyNames())
                                {
                                    string exe = ExeFromConsentPath(path);
                                    if (MeetingApps.FindByProcess(exe) == null) continue;
                                    if (InUse(classic, path)) found["c:" + exe] = exe;
                                }
                            }
                            continue;
                        }
                        MeetingApp app = MeetingApps.FindByPackage(name);
                        if (app == null || app.IsBrowser) continue;
                        if (InUse(mic, name)) found["c:" + app.ProcessNames[0]] = app.ProcessNames[0];
                    }
                }
            }
            catch (Exception) { }
            return found;
        }

        // "C:#Program Files#Zoom#bin#Zoom.exe" -> "zoom.exe"
        internal static string ExeFromConsentPath(string path)
        {
            if (String.IsNullOrEmpty(path)) return null;
            int cut = path.LastIndexOf('#');
            string exe = cut >= 0 ? path.Substring(cut + 1) : path;
            return exe.ToLowerInvariant();
        }

        private static bool InUse(RegistryKey parent, string name)
        {
            using (RegistryKey entry = parent.OpenSubKey(name, false))
            {
                if (entry == null) return false;
                object start = entry.GetValue("LastUsedTimeStart");
                object stop = entry.GetValue("LastUsedTimeStop");
                return start is long && (long)start != 0 && stop is long && (long)stop == 0;
            }
        }

        public void Dispose()
        {
            if (_key != IntPtr.Zero)
            {
                RegCloseKey(_key); // also completes the pending notification
                _key = IntPtr.Zero;
                Interlocked.Decrement(ref _live);
            }
            _changed.Dispose();
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegOpenKeyEx(UIntPtr hKey, string subKey, int options, int samDesired, out IntPtr result);

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(IntPtr hKey, bool watchSubtree, int notifyFilter, SafeWaitHandle hEvent, bool asynchronous);

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);
    }
}
