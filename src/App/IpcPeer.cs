using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Murmur.App.Setup;

namespace Murmur.App
{
    // Who may send the tray's same-user window messages. A process name is not proof (anything can be
    // called Murmur.exe, and the tray's own message window passes a name check), so a peer must be a
    // different process running the very same image file as the tray.
    internal static class IpcPeer
    {
        private const uint QueryLimitedInformation = 0x1000;
        private const uint GaRoot = 2;

        internal static bool IsSibling(int peerPid, int selfPid, string peerImage, string selfImage)
        {
            if (peerPid <= 0 || peerPid == selfPid) return false;
            if (String.IsNullOrEmpty(peerImage) || String.IsNullOrEmpty(selfImage)) return false;
            try { return String.Equals(Path.GetFullPath(peerImage), Path.GetFullPath(selfImage), StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return false; }
        }

        // Another live process started from this tray's own executable file.
        internal static bool IsSiblingProcess(int processId)
        {
            using (Process self = Process.GetCurrentProcess())
                return IsSibling(processId, self.Id, ImagePath(processId), ImagePath(self.Id));
        }

        // A top-level window titled like the setup wizard, owned by a sibling process.
        internal static bool IsSetupWindow(IntPtr window)
        {
            if (window == IntPtr.Zero || !IsWindow(window)) return false;
            if (GetAncestor(window, GaRoot) != window) return false;
            StringBuilder title = new StringBuilder(64);
            GetWindowText(window, title, title.Capacity);
            if (!String.Equals(title.ToString(), SetupProgram.WindowTitle, StringComparison.Ordinal)) return false;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            return IsSiblingProcess(unchecked((int)pid));
        }

        internal static string ImagePath(int processId)
        {
            IntPtr process = OpenProcess(QueryLimitedInformation, false, processId);
            if (process == IntPtr.Zero) return null;
            try
            {
                StringBuilder path = new StringBuilder(1024);
                int size = path.Capacity;
                return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString(0, size) : null;
            }
            finally { CloseHandle(process); }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int size);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    }
}
