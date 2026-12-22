using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App
{
    // Who may send the tray's same-user window messages. A process name is not proof (anything can be
    // called Murmur.exe, and the tray's own message window passes a name check), so a peer must be a
    // different process running the very same image file as the tray.
    internal static class IpcPeer
    {
        private const uint QueryLimitedInformation = 0x1000;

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
    }
}
