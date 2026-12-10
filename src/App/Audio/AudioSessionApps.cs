using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Audio
{
    public sealed class ProcessEntry
    {
        public int Pid;
        public int ParentPid;
        public string ExeName = "";

        public ProcessEntry() { }
        public ProcessEntry(int pid, int parentPid, string exeName)
        {
            Pid = pid;
            ParentPid = parentPid;
            ExeName = exeName ?? "";
        }
    }

    public sealed class AudioSessionInfo
    {
        public int Pid;
        public string DisplayName = "";
        public bool Active;
        public bool SystemSounds;
        public float Peak;
    }

    public interface IProcessSnapshotSource
    {
        List<ProcessEntry> Snapshot();
    }

    // Must be called on an MTA thread (or use AudioSessionApps.RunOnMta).
    public interface IAudioSessionSource
    {
        List<AudioSessionInfo> Sessions();
    }

    public sealed class CaptureAppChoice
    {
        public string ExeName = "";
        public string DisplayName = "";
        public bool Running;
        public bool PlayingAudio;

        public string Label
        {
            get
            {
                string text = DisplayName;
                if (AudioSessionApps.IsBrowser(ExeName)) text += " (all tabs and windows)";
                if (AudioSessionApps.IsExperimental(ExeName)) text += " (experimental)";
                if (PlayingAudio) text += " - playing audio";
                else if (!Running) text += " - not running";
                return text;
            }
        }
    }

    // Pure parent/child logic over a process snapshot. Root = topmost ancestor with the same exe,
    // so Chrome's audio-service child maps to the browser and include-tree captures every tab.
    public static class ProcessTree
    {
        private static readonly string[] HostedRuntimes = { "msedgewebview2.exe" };
        private static readonly string[] StopAt = { "explorer.exe", "svchost.exe", "services.exe", "wininit.exe", "winlogon.exe", "sihost.exe", "runtimebroker.exe", "system", "idle" };

        public static Dictionary<int, ProcessEntry> Index(IList<ProcessEntry> processes)
        {
            Dictionary<int, ProcessEntry> map = new Dictionary<int, ProcessEntry>();
            if (processes == null) return map;
            foreach (ProcessEntry p in processes) if (p != null && !map.ContainsKey(p.Pid)) map[p.Pid] = p;
            return map;
        }

        // App root for any PID (e.g. a session owner). WebView2 children are attributed to the
        // nearest ancestor that is not WebView2 itself (new Teams hosts its audio there).
        public static int ResolveAppRoot(IList<ProcessEntry> processes, int pid)
        {
            Dictionary<int, ProcessEntry> map = Index(processes);
            ProcessEntry start;
            if (!map.TryGetValue(pid, out start)) return pid;
            ProcessEntry current = start;
            if (Contains(HostedRuntimes, current.ExeName))
            {
                ProcessEntry host = current;
                HashSet<int> seen = new HashSet<int>();
                while (seen.Add(host.Pid))
                {
                    ProcessEntry parent;
                    if (!map.TryGetValue(host.ParentPid, out parent) || parent.Pid == host.Pid) break;
                    if (Contains(StopAt, parent.ExeName)) break;
                    host = parent;
                    if (!Contains(HostedRuntimes, host.ExeName)) { current = host; break; }
                }
            }
            return TopmostSameExe(map, current).Pid;
        }

        private static ProcessEntry TopmostSameExe(Dictionary<int, ProcessEntry> map, ProcessEntry start)
        {
            ProcessEntry current = start;
            HashSet<int> seen = new HashSet<int>();
            while (seen.Add(current.Pid))
            {
                ProcessEntry parent;
                if (!map.TryGetValue(current.ParentPid, out parent) || parent.Pid == current.Pid) break;
                if (!SameExe(parent.ExeName, current.ExeName)) break;
                current = parent;
            }
            return current;
        }

        public static HashSet<int> TreeOf(IList<ProcessEntry> processes, int rootPid)
        {
            HashSet<int> tree = new HashSet<int>();
            tree.Add(rootPid);
            if (processes == null) return tree;
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (ProcessEntry p in processes)
                {
                    if (p == null || tree.Contains(p.Pid) || p.Pid == p.ParentPid) continue;
                    if (tree.Contains(p.ParentPid)) { tree.Add(p.Pid); grew = true; }
                }
            }
            return tree;
        }

        // Picks the process tree to capture for an exe. Prefers a root whose tree currently owns an
        // audio session, then the root with the most descendants (the main app, not a helper).
        public static int FindRootForExe(IList<ProcessEntry> processes, string exeName, ICollection<int> audioPids)
        {
            if (processes == null || string.IsNullOrEmpty(exeName)) return 0;
            Dictionary<int, ProcessEntry> map = Index(processes);
            List<int> roots = new List<int>();
            foreach (ProcessEntry p in processes)
            {
                if (p == null || !SameExe(p.ExeName, exeName)) continue;
                int root = TopmostSameExe(map, p).Pid;
                if (!roots.Contains(root)) roots.Add(root);
            }
            if (roots.Count == 0) return 0;
            int best = 0;
            int bestScore = int.MinValue;
            foreach (int root in roots)
            {
                HashSet<int> tree = TreeOf(processes, root);
                int score = tree.Count;
                if (audioPids != null)
                {
                    foreach (int a in audioPids) if (tree.Contains(a)) { score += 100000; break; }
                }
                if (score > bestScore || (score == bestScore && root < best))
                {
                    best = root;
                    bestScore = score;
                }
            }
            return best;
        }

        public static bool SameExe(string a, string b)
        {
            return string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private static bool Contains(string[] list, string exe)
        {
            foreach (string item in list) if (SameExe(item, exe)) return true;
            return false;
        }
    }

    public static class AudioSessionApps
    {
        private sealed class KnownApp
        {
            public readonly string Exe;
            public readonly string Name;
            public KnownApp(string exe, string name) { Exe = exe; Name = name; }
        }

        private static readonly KnownApp[] Known =
        {
            new KnownApp("Zoom.exe", "Zoom"),
            new KnownApp("ms-teams.exe", "Microsoft Teams"),
            new KnownApp("Teams.exe", "Microsoft Teams (classic)"),
            new KnownApp("Webex.exe", "Webex"),
            new KnownApp("slack.exe", "Slack"),
            new KnownApp("Discord.exe", "Discord"),
            new KnownApp("chrome.exe", "Google Chrome"),
            new KnownApp("msedge.exe", "Microsoft Edge"),
            new KnownApp("firefox.exe", "Firefox"),
        };

        private static readonly string[] Browsers = { "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe" };
        private static readonly string[] Ignored = { "audiodg.exe", "svchost.exe", "system", "idle", "murmur.exe", "claude.exe", "explorer.exe" };

        public static bool IsBrowser(string exe)
        {
            foreach (string b in Browsers) if (ProcessTree.SameExe(b, exe)) return true;
            return false;
        }

        // New Teams desktop is known to return all-zero process loopback on some systems.
        public static bool IsExperimental(string exe)
        {
            return ProcessTree.SameExe(exe, "ms-teams.exe");
        }

        public static string[] KnownExeNames()
        {
            string[] names = new string[Known.Length];
            for (int i = 0; i < Known.Length; i++) names[i] = Known[i].Exe;
            return names;
        }

        public static string FriendlyName(string exe)
        {
            foreach (KnownApp k in Known) if (ProcessTree.SameExe(k.Exe, exe)) return k.Name;
            if (string.IsNullOrEmpty(exe)) return "";
            return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe.Substring(0, exe.Length - 4) : exe;
        }

        // Normalizes a stored exe choice: bare file name only, must end in .exe.
        public static string CleanExeName(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            string trimmed = value.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 260) return "";
            if (trimmed.IndexOfAny(new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return "";
            if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || trimmed.Length <= 4) return "";
            return trimmed;
        }

        // Pure: apps with audio sessions first (by root exe), then known meeting apps, then the
        // saved choice if it is neither, so the picker always shows what is remembered.
        public static List<CaptureAppChoice> BuildChoices(IList<ProcessEntry> processes, IList<AudioSessionInfo> sessions, string savedExe, int ownPid)
        {
            List<CaptureAppChoice> result = new List<CaptureAppChoice>();
            Dictionary<int, ProcessEntry> map = ProcessTree.Index(processes);
            HashSet<int> ownTree = ProcessTree.TreeOf(processes, ownPid);
            if (sessions != null)
            {
                foreach (AudioSessionInfo s in sessions)
                {
                    if (s == null || s.SystemSounds || s.Pid <= 0 || ownTree.Contains(s.Pid)) continue;
                    int root = ProcessTree.ResolveAppRoot(processes, s.Pid);
                    ProcessEntry rootEntry;
                    if (!map.TryGetValue(root, out rootEntry) || string.IsNullOrEmpty(rootEntry.ExeName)) continue;
                    if (IsIgnored(rootEntry.ExeName)) continue;
                    CaptureAppChoice existing = Find(result, rootEntry.ExeName);
                    if (existing == null)
                    {
                        existing = new CaptureAppChoice();
                        existing.ExeName = rootEntry.ExeName;
                        existing.DisplayName = PickName(rootEntry.ExeName, s.DisplayName);
                        existing.Running = true;
                        result.Add(existing);
                    }
                    if (s.Active) existing.PlayingAudio = true;
                }
            }
            foreach (KnownApp k in Known)
            {
                if (Find(result, k.Exe) != null) continue;
                CaptureAppChoice c = new CaptureAppChoice();
                c.ExeName = k.Exe;
                c.DisplayName = k.Name;
                c.Running = IsRunning(processes, k.Exe);
                result.Add(c);
            }
            string saved = CleanExeName(savedExe);
            if (saved.Length > 0 && Find(result, saved) == null)
            {
                CaptureAppChoice c = new CaptureAppChoice();
                c.ExeName = saved;
                c.DisplayName = FriendlyName(saved);
                c.Running = IsRunning(processes, saved);
                result.Add(c);
            }
            return result;
        }

        private static string PickName(string exe, string sessionName)
        {
            foreach (KnownApp k in Known) if (ProcessTree.SameExe(k.Exe, exe)) return k.Name;
            // Session display names are often resource refs like "@%SystemRoot%\...".
            if (!string.IsNullOrEmpty(sessionName) && sessionName[0] != '@') return sessionName;
            return FriendlyName(exe);
        }

        public static bool IsRunning(IList<ProcessEntry> processes, string exe)
        {
            if (processes == null) return false;
            foreach (ProcessEntry p in processes) if (p != null && ProcessTree.SameExe(p.ExeName, exe)) return true;
            return false;
        }

        private static bool IsIgnored(string exe)
        {
            foreach (string i in Ignored) if (ProcessTree.SameExe(i, exe)) return true;
            return false;
        }

        private static CaptureAppChoice Find(List<CaptureAppChoice> list, string exe)
        {
            foreach (CaptureAppChoice c in list) if (ProcessTree.SameExe(c.ExeName, exe)) return c;
            return null;
        }

        // Live picker list. Session enumeration runs on a short-lived MTA thread.
        public static List<CaptureAppChoice> ListChoices(string savedExe)
        {
            List<ProcessEntry> processes = new ToolhelpProcessSource().Snapshot();
            List<AudioSessionInfo> sessions = RunOnMta(delegate { return new WasapiAudioSessionSource().Sessions(); }, 3000);
            return BuildChoices(processes, sessions, savedExe, Process.GetCurrentProcess().Id);
        }

        public static T RunOnMta<T>(Func<T> work, int timeoutMs) where T : class
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
            {
                try { return work(); }
                catch (Exception) { return null; }
            }
            T result = null;
            Thread t = new Thread(delegate()
            {
                try { result = work(); }
                catch (Exception) { result = null; }
            });
            t.IsBackground = true;
            t.Name = "MurmurAudioSessions";
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return t.Join(timeoutMs) ? result : null;
        }
    }

    public sealed class ToolhelpProcessSource : IProcessSnapshotSource
    {
        private const uint Th32csSnapProcess = 0x2;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        public List<ProcessEntry> Snapshot()
        {
            List<ProcessEntry> list = new List<ProcessEntry>();
            IntPtr snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snap == IntPtr.Zero || snap == InvalidHandle) return list;
            try
            {
                PROCESSENTRY32W e = new PROCESSENTRY32W();
                e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (!Process32FirstW(snap, ref e)) return list;
                do
                {
                    list.Add(new ProcessEntry((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
                    e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                }
                while (Process32NextW(snap, ref e));
            }
            finally { CloseHandle(snap); }
            return list;
        }
    }

    // Render-session enumeration across every active output endpoint (Discord or Zoom may be on a
    // headset while the default is speakers). Call on an MTA thread.
    public sealed class WasapiAudioSessionSource : IAudioSessionSource
    {
        private const uint DeviceStateActive = 0x1;
        private const int AudioSessionStateActive = 1;
        private const int SOk = 0;
        private static readonly Guid IidAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int Item(uint index, out WasapiNative.IMMDevice device);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, uint flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, uint flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator enumerator);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
            [PreserveSig] int GetIconPath(IntPtr path);
            [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
            [PreserveSig] int GetGroupingParam(out Guid grouping);
            [PreserveSig] int SetGroupingParam(IntPtr grouping, IntPtr eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int GetSessionIdentifier(IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(IntPtr id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
            [PreserveSig] int SetDuckingPreference(int optOut);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float peak);
        }

        public List<AudioSessionInfo> Sessions()
        {
            List<AudioSessionInfo> list = new List<AudioSessionInfo>();
            WasapiNative.IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;
            try
            {
                enumerator = (WasapiNative.IMMDeviceEnumerator)new WasapiNative.MMDeviceEnumeratorComObject();
                IntPtr raw;
                if (enumerator.EnumAudioEndpoints(WasapiNative.EDataFlowRender, DeviceStateActive, out raw) < 0 || raw == IntPtr.Zero) return list;
                try { collection = (IMMDeviceCollection)Marshal.GetObjectForIUnknown(raw); }
                finally { Marshal.Release(raw); }
                uint count;
                if (collection.GetCount(out count) < 0) return list;
                for (uint i = 0; i < count; i++)
                {
                    WasapiNative.IMMDevice device = null;
                    try
                    {
                        if (collection.Item(i, out device) < 0 || device == null) continue;
                        ReadDevice(device, list);
                    }
                    catch (Exception) { }
                    finally { Release(device); }
                }
            }
            catch (Exception) { }
            finally
            {
                Release(collection);
                Release(enumerator);
            }
            return list;
        }

        private static void ReadDevice(WasapiNative.IMMDevice device, List<AudioSessionInfo> list)
        {
            Guid iid = IidAudioSessionManager2;
            object managerObj;
            if (device.Activate(ref iid, WasapiNative.ClsCtxAll, IntPtr.Zero, out managerObj) < 0 || managerObj == null) return;
            IAudioSessionManager2 manager = (IAudioSessionManager2)managerObj;
            IAudioSessionEnumerator sessions = null;
            try
            {
                if (manager.GetSessionEnumerator(out sessions) < 0 || sessions == null) return;
                int n;
                if (sessions.GetCount(out n) < 0) return;
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 control = null;
                    try
                    {
                        if (sessions.GetSession(i, out control) < 0 || control == null) continue;
                        AudioSessionInfo info = new AudioSessionInfo();
                        uint pid;
                        if (control.GetProcessId(out pid) >= 0) info.Pid = (int)pid;
                        int state;
                        if (control.GetState(out state) >= 0) info.Active = state == AudioSessionStateActive;
                        info.SystemSounds = control.IsSystemSoundsSession() == SOk;
                        string name;
                        if (control.GetDisplayName(out name) >= 0) info.DisplayName = name ?? "";
                        IAudioMeterInformation meter = control as IAudioMeterInformation;
                        float peak;
                        if (meter != null && meter.GetPeakValue(out peak) >= 0) info.Peak = peak;
                        list.Add(info);
                    }
                    catch (Exception) { }
                    finally { Release(control); }
                }
            }
            finally
            {
                Release(sessions);
                Release(manager);
            }
        }

        private static void Release(object o)
        {
            if (o == null) return;
            try { if (Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }
            catch (Exception) { }
        }
    }
}
