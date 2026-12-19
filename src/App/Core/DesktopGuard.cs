using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Core
{
    // Whether the user's own desktop has the keyboard. The lock screen, UAC prompts and
    // Ctrl+Alt+Del run on the secure "Winlogon" desktop and screen savers on "Screen-saver";
    // input sent then never reaches the target.
    public static class DesktopGuard
    {
        private const uint DESKTOP_READOBJECTS = 0x0001;
        private const int UOI_NAME = 2;

        [DllImport("user32.dll")]
        private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
        private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, int lengthBytes, out int neededBytes);

        [DllImport("user32.dll")]
        private static extern bool CloseDesktop(IntPtr desktop);

        // Test seam: when non-null, replaces the native query.
        internal static Func<bool> IsDefaultDesktopOverride { get; set; }

        // False whenever the default desktop cannot be confirmed: opening the secure desktop is
        // refused (ERROR_ACCESS_DENIED), and a disconnected session has no input desktop at all.
        public static bool IsDefaultInputDesktop()
        {
            Func<bool> custom = IsDefaultDesktopOverride;
            return custom != null ? custom() : IsDefaultDesktopName(InputDesktopName());
        }

        internal static bool IsDefaultDesktopName(string name)
        {
            return String.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
        }

        // Null when the input desktop cannot be opened or named.
        private static string InputDesktopName()
        {
            IntPtr desktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
            if (desktop == IntPtr.Zero) return null;
            try
            {
                StringBuilder name = new StringBuilder(256);
                int needed;
                return GetUserObjectInformation(desktop, UOI_NAME, name, name.Capacity * 2, out needed) ? name.ToString() : null;
            }
            finally
            {
                CloseDesktop(desktop);
            }
        }
    }
}
