using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Meetings
{
    // One Toolhelp snapshot (names + parent PIDs), taken only when a candidate is classified.
    // Window titles are read on demand for browser checks and are never logged or stored.
    internal sealed class ProcessView : IProcessView
    {
        private readonly Dictionary<int, ProcessFacts> _processes = new Dictionary<int, ProcessFacts>();

        public static ProcessView Snapshot()
        {
            ProcessView view = new ProcessView();
            IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return view;
            try
            {
                PROCESSENTRY32 entry = new PROCESSENTRY32();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                bool more = Process32First(snap, ref entry);
                while (more)
                {
                    ProcessFacts facts = new ProcessFacts();
                    facts.Pid = (int)entry.th32ProcessID;
                    facts.ParentPid = (int)entry.th32ParentProcessID;
                    facts.Name = (entry.szExeFile ?? "").ToLowerInvariant();
                    view._processes[facts.Pid] = facts;
                    more = Process32Next(snap, ref entry);
                }
            }
            finally { CloseHandle(snap); }
            return view;
        }

        public bool TryGet(int pid, out ProcessFacts facts)
        {
            if (!_processes.TryGetValue(pid, out facts)) return false;
            if (facts.CreatedTicks == 0)
            {
                facts.CreatedTicks = CreationTicks(pid);
                _processes[pid] = facts;
            }
            return true;
        }

        public IList<int> FindByName(string exeName)
        {
            List<int> pids = new List<int>();
            foreach (ProcessFacts facts in _processes.Values)
                if (String.Equals(facts.Name, exeName, StringComparison.OrdinalIgnoreCase)) pids.Add(facts.Pid);
            pids.Sort();
            return pids;
        }

        public IList<string> WindowTitles(int pid)
        {
            List<string> titles = new List<string>();
            StringBuilder buffer = new StringBuilder(512);
            EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
            {
                if (!IsWindowVisible(hwnd)) return true;
                uint owner;
                GetWindowThreadProcessId(hwnd, out owner);
                if ((int)owner != pid) return true;
                buffer.Length = 0;
                if (GetWindowText(hwnd, buffer, buffer.Capacity) > 0) titles.Add(buffer.ToString());
                return true;
            }, IntPtr.Zero);
            return titles;
        }

        private static long CreationTicks(int pid)
        {
            IntPtr handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (handle == IntPtr.Zero) return 0;
            try
            {
                long created, exited, kernel, user;
                return GetProcessTimes(handle, out created, out exited, out kernel, out user) ? created : 0;
            }
            finally { CloseHandle(handle); }
        }

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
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
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
        private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
        private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    }
}
