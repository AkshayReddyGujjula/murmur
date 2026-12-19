using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Core
{
    // Remembers the app window the user was last in. Opening the tray menu moves the focus to the
    // taskbar first, so "Paste last dictation" cannot ask Windows for it when it is clicked.
    // Create and dispose on a thread with a message loop.
    public sealed class FrontWindow : IDisposable
    {
        public enum Kind { App, Shell, Desktop }

        public const int FocusAttempts = 10;
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

        private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        private readonly IWindowApi _api;
        private readonly Func<IntPtr, string> _classOf; // null for a hidden window
        private readonly uint _ownProcess;
        private readonly Action _shellOpened;
        private WinEventProc _proc; // Windows holds only the pointer; this keeps the delegate alive
        private IntPtr _hook;
        private TakeTarget _last;

        // shellOpened: the user went to the taskbar or another shell window, maybe to the tray icon.
        public FrontWindow(Action shellOpened) : this(TargetRestore.Native, ClassOf, GetCurrentProcessId(), shellOpened) { }

        internal FrontWindow(IWindowApi api, Func<IntPtr, string> classOf, uint ownProcess, Action shellOpened)
        {
            _api = api;
            _classOf = classOf;
            _ownProcess = ownProcess;
            _shellOpened = shellOpened;
        }

        // False when Windows refused the hook: the menu item then copies instead of pasting.
        public bool Start()
        {
            _proc = delegate(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time) { Note(window); };
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_hook != IntPtr.Zero) Note(_api.Foreground());
            return _hook != IntPtr.Zero;
        }

        public TakeTarget Last { get { return _last; } }

        internal void Note(IntPtr window)
        {
            if (window == IntPtr.Zero) return;
            uint process = _api.ProcessOf(window);
            if (process == _ownProcess) return;
            string className = _classOf(window);
            if (className == null) return; // already hidden again when Windows reported it
            Kind kind = KindOf(className);
            if (kind == Kind.Shell) { if (_shellOpened != null) _shellOpened(); return; }
            // On the desktop there is nothing to paste into, so an older window must not get the text.
            if (kind == Kind.Desktop) { _last = null; return; }
            // Focus stays unknown: the user may move to another field in that window before the menu opens.
            _last = new TakeTarget { Window = window, ProcessId = process, ProcessStart = process == 0 ? 0 : _api.ProcessStart(process) };
        }

        // Shell: what the user passes through on the way to the tray icon (taskbar, hidden icons, Start, Alt+Tab).
        internal static Kind KindOf(string className)
        {
            switch (className)
            {
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "NotifyIconOverflowWindow":
                case "TopLevelWindowForOverflowXamlIsland":
                case "XamlExplorerHostIslandWindow":
                case "MultitaskingViewFrame":
                case "ForegroundStaging":
                case "Windows.UI.Core.CoreWindow":
                    return Kind.Shell;
                case "Progman":
                case "WorkerW":
                    return Kind.Desktop;
                default:
                    return Kind.App;
            }
        }

        // Brings that window back to the front and lets it put the focus back into its own field,
        // so the paste checks that follow look at the right one.
        public bool TryBringBack(bool allowMinimized, out string error)
        {
            TakeTarget target = _last;
            if (target != null && _classOf(target.Window) == null) { error = "the window is closed or hidden."; return false; }
            if (!TargetRestore.TryActivate(_api, target, allowMinimized, out error)) return false;
            for (int i = 0; i < FocusAttempts && _api.FocusOf(target.Window) == IntPtr.Zero; i++) _api.Wait(TargetRestore.RetryMilliseconds);
            if (_api.Foreground() != target.Window) error = "another window came to the front.";
            else if (_api.FocusOf(target.Window) == IntPtr.Zero) error = "nothing in the window has the focus."; // a paste would go nowhere
            return error == null;
        }

        public void Dispose()
        {
            if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
            _hook = IntPtr.Zero;
            _proc = null;
        }

        private static string ClassOf(IntPtr window)
        {
            if (!IsWindowVisible(window)) return null;
            StringBuilder name = new StringBuilder(256);
            return GetClassName(window, name, name.Capacity) > 0 ? name.ToString() : "";
        }
    }
}
