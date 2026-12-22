using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.SettingsUi;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // Murmur.exe --settings: a short-lived window process. It never takes the tray's mutex
    // and never self-installs. One per user session: a second launch
    // brings the open window forward and exits.
    internal static class SettingsProgram
    {
        internal const string WindowTitle = "Murmur Settings";
        private static string MutexName { get { return "Local\\Murmur.Settings." + Program.UserKey(); } }

        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr window, string name);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int max);
        private delegate bool EnumWindowsProc(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);

        public static int Run()
        {
            return RunPane(null);
        }

        // Opens the settings window on one pane (by name), e.g. the tray's "Transcribe a file…".
        public static int RunPane(string paneName)
        {
            string dataDirectory = null;
            try
            {
                dataDirectory = Path.Combine(AppDataLocation.Root, "app");
                bool owned;
                using (Mutex single = new Mutex(true, MutexName, out owned))
                {
                    if (!owned)
                    {
                        IntPtr open = FocusExisting(WindowTitle);
                        int wanted = SettingsPages.Find(paneName);
                        if (open != IntPtr.Zero && wanted >= 0) PostMessage(open, SettingsIpc.Id(SettingsIpc.ShowPlace), new IntPtr(wanted), IntPtr.Zero);
                        return 0;
                    }
                    // .NET keeps the names of the methods this window needs and prepares them on another core next time.
                    System.Runtime.ProfileOptimization.SetProfileRoot(dataDirectory);
                    System.Runtime.ProfileOptimization.StartProfile("settings.jit");
                    EnableDpiAwareness();
                    if (SettingsPages.IsNew(paneName)) { RunNew(dataDirectory, paneName); return 0; }
                    Theme.EnableProcessDarkMode();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    string reportDirectory = dataDirectory;
                    Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                    {
                        string report = StartupFailure.WriteReport(reportDirectory, StartupFailure.FallbackDirectory(), e.Exception, "settings window", DateTime.UtcNow);
                        StartupFailure.ShowMessage(StartupFailure.FormatMessage(e.Exception, report, "Murmur Settings closed unexpectedly."));
                        Application.ExitThread();
                    };
                    using (SettingsForm form = new SettingsForm(dataDirectory, paneName)) Application.Run(form);
                    return 0;
                }
            }
            catch (Exception error)
            {
                string report = StartupFailure.WriteReport(dataDirectory, StartupFailure.FallbackDirectory(), error, "opening settings", DateTime.UtcNow);
                StartupFailure.ShowMessage(StartupFailure.FormatMessage(error, report, "Murmur Settings could not open."));
                return 2;
            }
        }

        // Not inlined: the tray uses this class too and must not load WPF.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void RunNew(string dataDirectory, string place)
        {
            SettingsUiProgram.Run(dataDirectory, SettingsPages.Find(place), delegate(Exception error)
            {
                string report = StartupFailure.WriteReport(dataDirectory, StartupFailure.FallbackDirectory(), error, "settings window", DateTime.UtcNow);
                StartupFailure.ShowMessage(StartupFailure.FormatMessage(error, report, "Murmur Settings closed unexpectedly."));
            });
        }

        // Murmur.exe --hardware-summary: one short child process per Models pane visit.
        public static int HardwareSummary()
        {
            try
            {
                string summary = ModelsPane.Describe(Murmur.App.Hardware.HardwareProbe.Run());
                using (Stream output = Console.OpenStandardOutput())
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(summary);
                    output.Write(bytes, 0, bytes.Length);
                }
                return 0;
            }
            catch (Exception) { return 1; }
        }

        // Per-monitor v2 for this process only; the tray keeps its system-aware setup. WinForms
        // does not rescale on its own without an app.config switch, so SettingsForm handles
        // WM_DPICHANGED itself.
        internal static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; }
            catch (EntryPointNotFoundException) { }
            try { if (SetProcessDpiAwareness(2) == 0) return; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        // The first instance may still be starting: look for its window for up to two seconds.
        // The setup wizard uses this too, with its own title.
        internal static IntPtr FocusExisting(string windowTitle)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                IntPtr found = FindExisting(windowTitle);
                if (found != IntPtr.Zero)
                {
                    if (IsIconic(found)) ShowWindow(found, 9); // SW_RESTORE
                    SetForegroundWindow(found);
                    return found;
                }
                Thread.Sleep(100);
            }
            return IntPtr.Zero;
        }

        private static IntPtr FindExisting(string windowTitle)
        {
            string name = Process.GetCurrentProcess().ProcessName;
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr window, IntPtr data)
            {
                if (!IsWindowVisible(window)) return true;
                StringBuilder title = new StringBuilder(64);
                GetWindowText(window, title, title.Capacity);
                if (title.ToString() != windowTitle) return true;
                uint pid;
                GetWindowThreadProcessId(window, out pid);
                try
                {
                    using (Process owner = Process.GetProcessById((int)pid))
                        if (String.Equals(owner.ProcessName, name, StringComparison.OrdinalIgnoreCase)) { found = window; return false; }
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        // Before an update: an old Settings window would save settings.ini without keys the new
        // version adds. False when the window is still open (it is showing a dialog, or won't close).
        internal static bool CloseOpenWindow() { return CloseOpenWindow(WindowTitle, MutexName, 10000); }

        internal static bool CloseOpenWindow(string windowTitle, string mutexName, int timeoutMs)
        {
            bool asked = false;
            for (int waited = 0; UpdateBusy.IsHeld(mutexName); waited += 100)
            {
                if (waited >= timeoutMs) return false;
                IntPtr window = asked ? IntPtr.Zero : FindExisting(windowTitle);
                if (window != IntPtr.Zero)
                {
                    if (!IsWindowEnabled(window) || GetProp(window, SettingsIpc.BusyProperty) != IntPtr.Zero) return false;
                    asked = PostMessage(window, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                }
                Thread.Sleep(100);
            }
            return true;
        }
    }
}
