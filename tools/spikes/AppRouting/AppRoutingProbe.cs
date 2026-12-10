using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.Spikes.AppRouting
{
    internal enum EDataFlow
    {
        eRender = 0,
        eCapture = 1,
        eAll = 2
    }

    internal enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr p;
        public IntPtr p2;
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint pcDevices);

        [PreserveSig]
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint cProps);

        [PreserveSig]
        int GetAt(uint iProp, out PROPERTYKEY pkey);

        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);

        [PreserveSig]
        int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);

        [PreserveSig]
        int Commit();
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioClient
    {
        [PreserveSig]
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);
    }

    internal static class NativeWinRT
    {
        public const int RO_INIT_MULTITHREADED = 1;
        public const uint DEVICE_STATE_ACTIVE = 0x00000001;
        public const uint STGM_READ = 0x00000000;
        public const uint CLSCTX_ALL = 0x17;
        public const int AUDCLNT_SHAREMODE_SHARED = 0;

        public static readonly Guid IID_IInspectable = new Guid("AF86E2E0-B12D-4C6A-9C5A-D7AA65101E90");
        public static readonly Guid IID_AudioPolicyConfigFactory_21H2 = new Guid("AB3D4648-E242-459F-B02F-541C70306324");
        public static readonly Guid IID_AudioPolicyConfigFactory_Downlevel = new Guid("2A59116D-6C4F-45E0-A74F-707E3FEF9258");
        public static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");

        public static PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        [DllImport("combase.dll")]
        public static extern int RoInitialize(int initType);

        [DllImport("combase.dll")]
        public static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

        [DllImport("combase.dll", CharSet = CharSet.Unicode)]
        public static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

        [DllImport("combase.dll")]
        public static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll")]
        public static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

        [DllImport("ole32.dll")]
        public static extern int PropVariantClear(ref PROPVARIANT pvar);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentProcessId();

        public static IntPtr CreateHString(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return IntPtr.Zero;
            }
            IntPtr hstr;
            int hr = WindowsCreateString(value, (uint)value.Length, out hstr);
            if (hr != 0)
            {
                throw new COMException("WindowsCreateString failed", hr);
            }
            return hstr;
        }

        public static string ReadHString(IntPtr hstring)
        {
            if (hstring == IntPtr.Zero)
            {
                return null;
            }
            uint len;
            IntPtr buf = WindowsGetStringRawBuffer(hstring, out len);
            if (buf == IntPtr.Zero || len == 0)
            {
                return string.Empty;
            }
            return Marshal.PtrToStringUni(buf, (int)len);
        }
    }

    internal sealed class AudioPolicyConfigClient : IDisposable
    {
        private const string RuntimeClassName = "Windows.Media.Internal.AudioPolicyConfig";
        private const string MmDevApiPrefix = @"\\?\SWD#MMDEVAPI#";
        private const string CaptureInterfaceSuffix = "#{2eef81be-33fa-4800-9670-1cd474972c3f}";
        private const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

        // Vtable slot offsets on IAudioPolicyConfigFactory (incl. IUnknown[0..2] + IInspectable[3..5]).
        // Slot 27 (ClearAllPersistedApplicationDefaultEndpoints) is intentionally NOT bound.
        private const int Slot_QueryInterface = 0;
        private const int Slot_GetIids = 3;
        private const int Slot_GetRuntimeClassName = 4;
        private const int Slot_SetPersistedDefaultAudioEndpoint = 25;
        private const int Slot_GetPersistedDefaultAudioEndpoint = 26;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDelegate(IntPtr thisPtr, ref Guid riid, out IntPtr ppvObject);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetIidsDelegate(IntPtr thisPtr, out uint iidCount, out IntPtr iids);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetRuntimeClassNameDelegate(IntPtr thisPtr, out IntPtr className);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetPersistedDefaultAudioEndpointDelegate(IntPtr thisPtr, uint processId, int flow, int role, IntPtr deviceIdHString);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetPersistedDefaultAudioEndpointDelegate(IntPtr thisPtr, uint processId, int flow, int role, out IntPtr deviceIdHString);

        private IntPtr _factoryPtr;
        private Guid _activeIid;
        private bool _disposed;

        public Guid ActiveIid
        {
            get { return _activeIid; }
        }

        private AudioPolicyConfigClient(IntPtr factoryPtr, Guid activeIid)
        {
            _factoryPtr = factoryPtr;
            _activeIid = activeIid;
        }

        public static void InspectFactory()
        {
            IntPtr classHStr = NativeWinRT.CreateHString(RuntimeClassName);
            IntPtr inspectablePtr = IntPtr.Zero;
            try
            {
                Guid iidInspectable = NativeWinRT.IID_IInspectable;
                int hr = NativeWinRT.RoGetActivationFactory(classHStr, ref iidInspectable, out inspectablePtr);
                Console.WriteLine("RoGetActivationFactory(IInspectable): hr=0x{0:X8} ptr=0x{1:X}", hr, inspectablePtr.ToInt64());
                if (hr != 0 || inspectablePtr == IntPtr.Zero)
                {
                    return;
                }

                IntPtr vtable = Marshal.ReadIntPtr(inspectablePtr);
                var getIids = (GetIidsDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtable, IntPtr.Size * Slot_GetIids), typeof(GetIidsDelegate));

                uint count;
                IntPtr iidsPtr;
                int hrIids = getIids(inspectablePtr, out count, out iidsPtr);
                Console.WriteLine("IInspectable.GetIids: hr=0x{0:X8} count={1}", hrIids, count);
                if (hrIids == 0 && iidsPtr != IntPtr.Zero)
                {
                    try
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            byte[] bytes = new byte[16];
                            Marshal.Copy(new IntPtr(iidsPtr.ToInt64() + (long)(i * 16)), bytes, 0, 16);
                            Guid g = new Guid(bytes);
                            Console.WriteLine("  IID[{0}]: {1}", i, g.ToString("D"));
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(iidsPtr);
                    }
                }

                var getClass = (GetRuntimeClassNameDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtable, IntPtr.Size * Slot_GetRuntimeClassName), typeof(GetRuntimeClassNameDelegate));
                IntPtr nameHstr;
                int hrName = getClass(inspectablePtr, out nameHstr);
                Console.WriteLine("IInspectable.GetRuntimeClassName: hr=0x{0:X8} name='{1}'", hrName, NativeWinRT.ReadHString(nameHstr) ?? "<null>");
                if (nameHstr != IntPtr.Zero)
                {
                    NativeWinRT.WindowsDeleteString(nameHstr);
                }

                var qi = (QueryInterfaceDelegate)Marshal.GetDelegateForFunctionPointer(
                    Marshal.ReadIntPtr(vtable, IntPtr.Size * Slot_QueryInterface), typeof(QueryInterfaceDelegate));

                Guid g21 = NativeWinRT.IID_AudioPolicyConfigFactory_21H2;
                IntPtr p21;
                int hr21 = qi(inspectablePtr, ref g21, out p21);
                Console.WriteLine("QI(21H2 {0}): hr=0x{1:X8} ptr=0x{2:X}", g21, hr21, p21.ToInt64());
                if (p21 != IntPtr.Zero) Marshal.Release(p21);

                Guid gDown = NativeWinRT.IID_AudioPolicyConfigFactory_Downlevel;
                IntPtr pDown;
                int hrDown = qi(inspectablePtr, ref gDown, out pDown);
                Console.WriteLine("QI(Downlevel {0}): hr=0x{1:X8} ptr=0x{2:X}", gDown, hrDown, pDown.ToInt64());
                if (pDown != IntPtr.Zero) Marshal.Release(pDown);
            }
            finally
            {
                if (inspectablePtr != IntPtr.Zero)
                {
                    Marshal.Release(inspectablePtr);
                }
                if (classHStr != IntPtr.Zero)
                {
                    NativeWinRT.WindowsDeleteString(classHStr);
                }
            }
        }

        public static AudioPolicyConfigClient Create()
        {
            IntPtr classHStr = NativeWinRT.CreateHString(RuntimeClassName);
            try
            {
                Guid[] candidates = new Guid[]
                {
                    NativeWinRT.IID_AudioPolicyConfigFactory_21H2,
                    NativeWinRT.IID_AudioPolicyConfigFactory_Downlevel
                };

                int lastHr = 0;
                for (int i = 0; i < candidates.Length; i++)
                {
                    Guid iid = candidates[i];
                    IntPtr ptr;
                    int hr = NativeWinRT.RoGetActivationFactory(classHStr, ref iid, out ptr);
                    if (hr == 0 && ptr != IntPtr.Zero)
                    {
                        return new AudioPolicyConfigClient(ptr, iid);
                    }
                    lastHr = hr;
                }

                throw new COMException("RoGetActivationFactory failed for all known AudioPolicyConfig IIDs", lastHr);
            }
            finally
            {
                if (classHStr != IntPtr.Zero)
                {
                    NativeWinRT.WindowsDeleteString(classHStr);
                }
            }
        }

        public static string PackEndpointId(string endpointId, EDataFlow flow)
        {
            if (string.IsNullOrEmpty(endpointId))
            {
                return null;
            }
            string suffix = (flow == EDataFlow.eCapture) ? CaptureInterfaceSuffix : RenderInterfaceSuffix;
            return MmDevApiPrefix + endpointId + suffix;
        }

        public static string UnpackEndpointId(string packed)
        {
            if (string.IsNullOrEmpty(packed))
            {
                return packed;
            }
            string s = packed;
            if (s.StartsWith(MmDevApiPrefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(MmDevApiPrefix.Length);
            }
            if (s.EndsWith(CaptureInterfaceSuffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - CaptureInterfaceSuffix.Length);
            }
            else if (s.EndsWith(RenderInterfaceSuffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - RenderInterfaceSuffix.Length);
            }
            return s;
        }

        public int SetSelfPersistedDefaultAudioEndpoint(EDataFlow flow, ERole role, string rawEndpointId)
        {
            // SAFETY: Always target ONLY the current process PID.
            uint selfPid = NativeWinRT.GetCurrentProcessId();
            string packed = PackEndpointId(rawEndpointId, flow);
            IntPtr hstr = NativeWinRT.CreateHString(packed);
            try
            {
                IntPtr vtable = Marshal.ReadIntPtr(_factoryPtr);
                IntPtr fnPtr = Marshal.ReadIntPtr(vtable, IntPtr.Size * Slot_SetPersistedDefaultAudioEndpoint);
                var fn = (SetPersistedDefaultAudioEndpointDelegate)Marshal.GetDelegateForFunctionPointer(
                    fnPtr, typeof(SetPersistedDefaultAudioEndpointDelegate));
                return fn(_factoryPtr, selfPid, (int)flow, (int)role, hstr);
            }
            finally
            {
                if (hstr != IntPtr.Zero)
                {
                    NativeWinRT.WindowsDeleteString(hstr);
                }
            }
        }

        public int GetSelfPersistedDefaultAudioEndpoint(EDataFlow flow, ERole role, out string rawPacked, out string unpacked)
        {
            uint selfPid = NativeWinRT.GetCurrentProcessId();
            IntPtr vtable = Marshal.ReadIntPtr(_factoryPtr);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, IntPtr.Size * Slot_GetPersistedDefaultAudioEndpoint);
            var fn = (GetPersistedDefaultAudioEndpointDelegate)Marshal.GetDelegateForFunctionPointer(
                fnPtr, typeof(GetPersistedDefaultAudioEndpointDelegate));

            IntPtr outHstr;
            int hr = fn(_factoryPtr, selfPid, (int)flow, (int)role, out outHstr);
            try
            {
                rawPacked = NativeWinRT.ReadHString(outHstr);
                unpacked = UnpackEndpointId(rawPacked);
            }
            finally
            {
                if (outHstr != IntPtr.Zero)
                {
                    NativeWinRT.WindowsDeleteString(outHstr);
                }
            }
            return hr;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                if (_factoryPtr != IntPtr.Zero)
                {
                    Marshal.Release(_factoryPtr);
                    _factoryPtr = IntPtr.Zero;
                }
            }
        }
    }

    internal static class EndpointHelper
    {
        public sealed class EndpointInfo
        {
            public string Id;
            public string FriendlyName;
        }

        public static string GetDeviceFriendlyName(IMMDevice device)
        {
            if (device == null) return "<null>";
            IPropertyStore store = null;
            try
            {
                int hr = device.OpenPropertyStore(NativeWinRT.STGM_READ, out store);
                if (hr != 0 || store == null)
                {
                    return "<OpenPropertyStore hr=0x" + hr.ToString("X8") + ">";
                }
                PROPVARIANT pv;
                PROPERTYKEY key = NativeWinRT.PKEY_Device_FriendlyName;
                hr = store.GetValue(ref key, out pv);
                if (hr != 0)
                {
                    return "<GetValue hr=0x" + hr.ToString("X8") + ">";
                }
                try
                {
                    if (pv.vt == 31 && pv.p != IntPtr.Zero) // VT_LPWSTR
                    {
                        return Marshal.PtrToStringUni(pv.p);
                    }
                    return "<vt=" + pv.vt + ">";
                }
                finally
                {
                    NativeWinRT.PropVariantClear(ref pv);
                }
            }
            finally
            {
                if (store != null) Marshal.ReleaseComObject(store);
            }
        }

        public static EndpointInfo GetDefaultEndpoint(EDataFlow flow, ERole role, out int hr)
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice device = null;
            try
            {
                hr = enumerator.GetDefaultAudioEndpoint(flow, role, out device);
                if (hr != 0 || device == null)
                {
                    return null;
                }
                string id;
                device.GetId(out id);
                string name = GetDeviceFriendlyName(device);
                return new EndpointInfo { Id = id, FriendlyName = name };
            }
            finally
            {
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        public static List<EndpointInfo> EnumerateActiveEndpoints(EDataFlow flow)
        {
            var results = new List<EndpointInfo>();
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDeviceCollection collection = null;
            try
            {
                int hr = enumerator.EnumAudioEndpoints(flow, NativeWinRT.DEVICE_STATE_ACTIVE, out collection);
                if (hr != 0 || collection == null)
                {
                    throw new COMException("EnumAudioEndpoints failed", hr);
                }
                uint count;
                collection.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    try
                    {
                        collection.Item(i, out dev);
                        if (dev != null)
                        {
                            string id;
                            dev.GetId(out id);
                            string name = GetDeviceFriendlyName(dev);
                            results.Add(new EndpointInfo { Id = id, FriendlyName = name });
                        }
                    }
                    finally
                    {
                        if (dev != null) Marshal.ReleaseComObject(dev);
                    }
                }
            }
            finally
            {
                if (collection != null) Marshal.ReleaseComObject(collection);
                Marshal.ReleaseComObject(enumerator);
            }
            return results;
        }

        public static IDisposable InitializeSessionOnly(EDataFlow flow)
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice device = null;
            object clientObj = null;
            IntPtr mixFormat = IntPtr.Zero;
            try
            {
                int hr = enumerator.GetDefaultAudioEndpoint(flow, ERole.eConsole, out device);
                if (hr != 0 || device == null)
                {
                    throw new COMException("GetDefaultAudioEndpoint failed for session init", hr);
                }
                Guid iid = NativeWinRT.IID_IAudioClient;
                hr = device.Activate(ref iid, NativeWinRT.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                if (hr != 0 || clientObj == null)
                {
                    throw new COMException("IMMDevice.Activate(IAudioClient) failed", hr);
                }
                var client = (IAudioClient)clientObj;
                hr = client.GetMixFormat(out mixFormat);
                if (hr != 0 || mixFormat == IntPtr.Zero)
                {
                    throw new COMException("IAudioClient.GetMixFormat failed", hr);
                }
                // Initialize ONLY (100ms shared mode buffer); NEVER call Start().
                hr = client.Initialize(NativeWinRT.AUDCLNT_SHAREMODE_SHARED, 0, 1000000, 0, mixFormat, IntPtr.Zero);
                Console.WriteLine("IAudioClient.Initialize({0}, shared, NO Start): hr=0x{1:X8}", flow, hr);
                if (hr != 0)
                {
                    Marshal.ReleaseComObject(clientObj);
                    clientObj = null;
                }
                return new ComHolder(clientObj);
            }
            finally
            {
                if (mixFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormat);
                if (device != null) Marshal.ReleaseComObject(device);
                Marshal.ReleaseComObject(enumerator);
            }
        }

        private sealed class ComHolder : IDisposable
        {
            private object _obj;
            public ComHolder(object obj) { _obj = obj; }
            public void Dispose()
            {
                if (_obj != null)
                {
                    Marshal.ReleaseComObject(_obj);
                    _obj = null;
                }
            }
        }
    }

    internal static class Program
    {
        private static int Main(string[] args)
        {
            int roHr = NativeWinRT.RoInitialize(NativeWinRT.RO_INIT_MULTITHREADED);

            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            string cmd = args[0].ToLowerInvariant();
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            uint pid = NativeWinRT.GetCurrentProcessId();

            Console.WriteLine("[AppRoutingProbe] PID={0} Exe={1} RoInit=0x{2:X8}", pid, exePath, roHr);

            try
            {
                if (cmd == "inspect-factory")
                {
                    AudioPolicyConfigClient.InspectFactory();
                    return 0;
                }
                if (cmd == "list")
                {
                    RunList();
                    return 0;
                }
                if (cmd == "get-default")
                {
                    RunGetDefault();
                    return 0;
                }
                if (cmd == "get-self")
                {
                    bool initRender = HasFlag(args, "--init-render");
                    bool initCapture = HasFlag(args, "--init-capture");
                    RunGetSelf(initRender, initCapture);
                    return 0;
                }
                if (cmd == "set-self")
                {
                    if (args.Length < 2)
                    {
                        Console.Error.WriteLine("set-self requires <endpoint-id>");
                        return 2;
                    }
                    string targetId = args[1];
                    ERole[] roles = ParseRoles(args, new ERole[] { ERole.eConsole, ERole.eMultimedia });
                    bool initRender = HasFlag(args, "--init-render");
                    bool initCapture = HasFlag(args, "--init-capture");
                    RunSetSelf(targetId, roles, initRender, initCapture);
                    return 0;
                }
                if (cmd == "clear-self")
                {
                    ERole[] roles = ParseRoles(args, new ERole[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications });
                    bool initRender = HasFlag(args, "--init-render");
                    bool initCapture = HasFlag(args, "--init-capture");
                    RunClearSelf(roles, initRender, initCapture);
                    return 0;
                }

                Console.Error.WriteLine("Unknown command: " + cmd);
                PrintUsage();
                return 2;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ERROR: " + ex.ToString());
                return 3;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  AppRoutingProbe.exe inspect-factory");
            Console.WriteLine("  AppRoutingProbe.exe list");
            Console.WriteLine("  AppRoutingProbe.exe get-default");
            Console.WriteLine("  AppRoutingProbe.exe get-self");
            Console.WriteLine("  AppRoutingProbe.exe set-self <endpoint-id> [--roles console|multimedia|communications|console+multimedia|all] [--init-render]");
            Console.WriteLine("  AppRoutingProbe.exe clear-self [--roles console|console+multimedia|all]");
        }

        private static bool HasFlag(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static ERole[] ParseRoles(string[] args, ERole[] defaultRoles)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--roles", StringComparison.OrdinalIgnoreCase))
                {
                    string val = args[i + 1].ToLowerInvariant();
                    if (val == "console") return new ERole[] { ERole.eConsole };
                    if (val == "multimedia") return new ERole[] { ERole.eMultimedia };
                    if (val == "communications") return new ERole[] { ERole.eCommunications };
                    if (val == "console+multimedia") return new ERole[] { ERole.eConsole, ERole.eMultimedia };
                    if (val == "all") return new ERole[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications };
                    throw new ArgumentException("Unknown --roles value: " + val);
                }
            }
            return defaultRoles;
        }

        private static void RunList()
        {
            int hrCon, hrMul, hrCom;
            var defCon = EndpointHelper.GetDefaultEndpoint(EDataFlow.eCapture, ERole.eConsole, out hrCon);
            var defMul = EndpointHelper.GetDefaultEndpoint(EDataFlow.eCapture, ERole.eMultimedia, out hrMul);
            var defCom = EndpointHelper.GetDefaultEndpoint(EDataFlow.eCapture, ERole.eCommunications, out hrCom);

            var list = EndpointHelper.EnumerateActiveEndpoints(EDataFlow.eCapture);
            Console.WriteLine("Active capture endpoints ({0}):", list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var ep = list[i];
                var tags = new List<string>();
                if (defCon != null && string.Equals(ep.Id, defCon.Id, StringComparison.OrdinalIgnoreCase)) tags.Add("DEFAULT:eConsole");
                if (defMul != null && string.Equals(ep.Id, defMul.Id, StringComparison.OrdinalIgnoreCase)) tags.Add("DEFAULT:eMultimedia");
                if (defCom != null && string.Equals(ep.Id, defCom.Id, StringComparison.OrdinalIgnoreCase)) tags.Add("DEFAULT:eCommunications");
                string tagStr = tags.Count > 0 ? " [" + string.Join(", ", tags.ToArray()) + "]" : "";
                Console.WriteLine("  [{0}] {1} | {2}{3}", i, ep.Id, ep.FriendlyName, tagStr);
            }
        }

        private static void RunGetDefault()
        {
            ERole[] roles = new ERole[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications };
            for (int i = 0; i < roles.Length; i++)
            {
                int hr;
                var ep = EndpointHelper.GetDefaultEndpoint(EDataFlow.eCapture, roles[i], out hr);
                if (ep != null)
                {
                    Console.WriteLine("GetDefaultAudioEndpoint(eCapture, {0}): hr=0x{1:X8} | {2} | {3}", roles[i], hr, ep.Id, ep.FriendlyName);
                }
                else
                {
                    Console.WriteLine("GetDefaultAudioEndpoint(eCapture, {0}): hr=0x{1:X8} | <none>", roles[i], hr);
                }
            }
        }

        private static void RunGetSelf(bool initRender, bool initCapture)
        {
            IDisposable session = null;
            try
            {
                if (initRender) session = EndpointHelper.InitializeSessionOnly(EDataFlow.eRender);
                else if (initCapture) session = EndpointHelper.InitializeSessionOnly(EDataFlow.eCapture);

                RunGetSelfCore();
            }
            finally
            {
                if (session != null) session.Dispose();
            }
        }

        private static void RunGetSelfCore()
        {
            using (var client = AudioPolicyConfigClient.Create())
            {
                Console.WriteLine("AudioPolicyConfigFactory IID={0}", client.ActiveIid);
                ERole[] roles = new ERole[] { ERole.eConsole, ERole.eMultimedia, ERole.eCommunications };
                for (int i = 0; i < roles.Length; i++)
                {
                    string raw, unpacked;
                    int hr = client.GetSelfPersistedDefaultAudioEndpoint(EDataFlow.eCapture, roles[i], out raw, out unpacked);
                    Console.WriteLine("GetPersistedDefaultAudioEndpoint(self, eCapture, {0}): hr=0x{1:X8} raw='{2}' unpacked='{3}'",
                        roles[i], hr, raw ?? "<null>", unpacked ?? "<null>");
                }
            }
        }

        private static void RunSetSelf(string endpointId, ERole[] roles, bool initRender, bool initCapture)
        {
            IDisposable session = null;
            try
            {
                if (initRender)
                {
                    session = EndpointHelper.InitializeSessionOnly(EDataFlow.eRender);
                }
                else if (initCapture)
                {
                    session = EndpointHelper.InitializeSessionOnly(EDataFlow.eCapture);
                }

                using (var client = AudioPolicyConfigClient.Create())
                {
                    Console.WriteLine("AudioPolicyConfigFactory IID={0}", client.ActiveIid);
                    Console.WriteLine("Packed capture deviceId='{0}'", AudioPolicyConfigClient.PackEndpointId(endpointId, EDataFlow.eCapture));
                    for (int i = 0; i < roles.Length; i++)
                    {
                        int hr = client.SetSelfPersistedDefaultAudioEndpoint(EDataFlow.eCapture, roles[i], endpointId);
                        Console.WriteLine("SetPersistedDefaultAudioEndpoint(self, eCapture, {0}): hr=0x{1:X8}", roles[i], hr);
                    }
                }

                Console.WriteLine("--- After set-self (same process, fresh enumerator) ---");
                RunGetSelfCore();
                RunGetDefault();
            }
            finally
            {
                if (session != null) session.Dispose();
            }
        }

        private static void RunClearSelf(ERole[] roles, bool initRender, bool initCapture)
        {
            IDisposable session = null;
            try
            {
                if (initRender)
                {
                    session = EndpointHelper.InitializeSessionOnly(EDataFlow.eRender);
                }
                else if (initCapture)
                {
                    session = EndpointHelper.InitializeSessionOnly(EDataFlow.eCapture);
                }

                using (var client = AudioPolicyConfigClient.Create())
                {
                    Console.WriteLine("AudioPolicyConfigFactory IID={0}", client.ActiveIid);
                    for (int i = 0; i < roles.Length; i++)
                    {
                        int hr = client.SetSelfPersistedDefaultAudioEndpoint(EDataFlow.eCapture, roles[i], null);
                        Console.WriteLine("Clear SetPersistedDefaultAudioEndpoint(self, eCapture, {0}, NULL): hr=0x{1:X8}", roles[i], hr);
                    }
                }

                Console.WriteLine("--- After clear-self (same process, fresh enumerator) ---");
                RunGetSelfCore();
                RunGetDefault();
            }
            finally
            {
                if (session != null) session.Dispose();
            }
        }
    }
}
