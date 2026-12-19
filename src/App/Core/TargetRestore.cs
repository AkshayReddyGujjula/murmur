using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Core
{
    // The window a take started in, remembered at take start. The process ID
    // and start time detect a closed window whose HWND value was reused.
    // Zero / 0 mean unknown.
    public sealed class TakeTarget
    {
        public IntPtr Window;
        public uint ProcessId;
        public long ProcessStart;
        public IntPtr Focus;
        public bool EditUnfinished;   // for a continued take: the user was editing the text when the last one ended
    }

    // Paste: into Window (the current foreground, or the unchanged start window).
    // Restore: the user switched away; bring Window back first.
    // CopyOnly: the user switched away and asked for copy only, or the start is unknown.
    public enum TargetChoice { Paste, Restore, CopyOnly }

    // The Win32 calls window restoration needs, injectable for tests.
    public interface IWindowApi
    {
        IntPtr Foreground();
        bool Exists(IntPtr window);
        uint ProcessOf(IntPtr window);          // 0 when unknown
        long ProcessStart(uint processId);      // creation FILETIME, 0 when unknown
        IntPtr FocusOf(IntPtr window);          // focused control of the window's GUI thread, or zero
        bool IsHung(IntPtr window);
        bool IsMinimized(IntPtr window);
        void Unminimize(IntPtr window);
        void Activate(IntPtr window, IntPtr focus);
        void Wait(int milliseconds);
    }

    // The Settings and setup choice "If I switch windows while Murmur is finishing".
    public static class PasteDestinations
    {
        public static readonly string[] Labels = { "Paste where I started", "Paste where I am now", "Just copy" };
        private static readonly PasteDestination[] Order = { PasteDestination.OriginalWindow, PasteDestination.CurrentWindow, PasteDestination.CopyOnly };

        public static PasteDestination At(int index)
        {
            return index >= 0 && index < Order.Length ? Order[index] : PasteDestination.OriginalWindow;
        }

        public static int IndexOf(PasteDestination destination)
        {
            int index = Array.IndexOf(Order, destination);
            return index < 0 ? 0 : index;
        }
    }

    public static class TargetRestore
    {
        public const int ActivateAttempts = 3;
        public const int RetryMilliseconds = 20;
        // After the paste chord (and a 150 ms Enter) the input is long routed to the
        // target's queue, so moving the foreground cannot redirect it.
        public const int ReturnDelayMilliseconds = 500;

        public static readonly IWindowApi Native = new NativeWindowApi();

        public static TakeTarget Capture(IWindowApi api, IntPtr window)
        {
            TakeTarget target = new TakeTarget();
            target.Window = window;
            if (window == IntPtr.Zero) return target;
            try
            {
                target.ProcessId = api.ProcessOf(window);
                if (target.ProcessId != 0) target.ProcessStart = api.ProcessStart(target.ProcessId);
                target.Focus = api.FocusOf(window);
            }
            catch
            {
            }
            return target;
        }

        // Pure. origin is null for Paste last, which always targets the current window.
        public static TargetChoice Choose(PasteDestination destination, TakeTarget origin, IntPtr foreground, out IntPtr window)
        {
            return Choose(destination, origin, foreground, origin != null ? origin.Focus : IntPtr.Zero, out window);
        }

        // Pure. Treats a focused-control change inside the same window as a switch when
        // origin.Focus was captured (nonzero).
        public static TargetChoice Choose(PasteDestination destination, TakeTarget origin, IntPtr foreground, IntPtr currentFocus, out IntPtr window)
        {
            window = foreground;
            if (origin == null || destination == PasteDestination.CurrentWindow) return TargetChoice.Paste;
            if (origin.Window == IntPtr.Zero)
            {
                window = IntPtr.Zero;
                return TargetChoice.CopyOnly;
            }
            window = origin.Window;
            bool sameFocus = origin.Focus == IntPtr.Zero || currentFocus == origin.Focus;
            if (foreground == origin.Window && sameFocus) return TargetChoice.Paste;
            return destination == PasteDestination.OriginalWindow ? TargetChoice.Restore : TargetChoice.CopyOnly;
        }

        // Read-only: the start window still exists, belongs to the same process
        // instance, answers messages and is not minimized (unless allowed).
        public static bool Validate(IWindowApi api, TakeTarget target, bool allowMinimized, out string error)
        {
            error = null;
            try
            {
                if (target == null || target.Window == IntPtr.Zero || !api.Exists(target.Window)) error = "the original window was closed.";
                else if (target.ProcessId == 0 || api.ProcessOf(target.Window) != target.ProcessId) error = "the original window belongs to another process.";
                else if (target.ProcessStart != 0 && api.ProcessStart(target.ProcessId) != target.ProcessStart) error = "the original app was restarted.";
                else if (api.IsHung(target.Window)) error = "the original window is not responding.";
                else if (!allowMinimized && api.IsMinimized(target.Window)) error = "the original window is minimized.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            return error == null;
        }

        // Validates, then brings the start window and its focused control back,
        // with a bounded retry. True only when both are verified.
        public static bool TryActivate(IWindowApi api, TakeTarget target, bool allowMinimized, out string error)
        {
            if (!Validate(api, target, allowMinimized, out error)) return false;
            try
            {
                if (api.IsMinimized(target.Window)) api.Unminimize(target.Window);
                for (int attempt = 0; attempt < ActivateAttempts; attempt++)
                {
                    if (attempt > 0) api.Wait(RetryMilliseconds);
                    api.Activate(target.Window, target.Focus);
                    if (IsActive(api, target)) return true;
                }
                error = api.Foreground() != target.Window ? "Windows did not let Murmur switch back to the original window."
                    : "the original text field could not be focused again.";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            return false;
        }

        // TryActivate, then every delivery guard again (decide: Inspect + Decide)
        // against the window now in front: password, integrity, terminal chord.
        public static bool TrySwitchBack(IWindowApi api, TakeTarget target, bool allowMinimized, PasteChord chord,
            Func<IntPtr, PasteDecision> decide, out bool password, out string error)
        {
            password = false;
            if (!TryActivate(api, target, allowMinimized, out error)) return false;
            PasteDecision again;
            try { again = decide(target.Window); }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            password = again.Route == PasteRoute.RefusePassword;
            if (password) error = "the focused field is a password box.";
            else if (again.Route != PasteRoute.Inject) error = "the window no longer allows automatic paste.";
            else if (again.Chord != chord) error = "the window's paste shortcut changed.";
            return error == null;
        }

        private static bool IsActive(IWindowApi api, TakeTarget target)
        {
            if (api.Foreground() != target.Window) return false;
            return target.Focus == IntPtr.Zero || api.FocusOf(target.Window) == target.Focus;
        }

        // Returns the user to the window they were in, but only while Murmur's
        // restored window is still in front (the user has not moved on) and the
        // previous window still exists, answers and is not minimized.
        public static bool TryReturn(IWindowApi api, TakeTarget previous, IntPtr restored, out string error)
        {
            error = null;
            try
            {
                if (previous == null || previous.Window == IntPtr.Zero || previous.Window == restored) error = "no previous window.";
                else if (api.Foreground() != restored) error = "the foreground changed after the paste.";
                else if (!api.Exists(previous.Window)) error = "the previous window was closed.";
                else if (api.IsHung(previous.Window)) error = "the previous window is not responding.";
                else if (api.IsMinimized(previous.Window)) error = "the previous window is minimized.";
                else
                {
                    api.Activate(previous.Window, previous.Focus);
                    if (api.Foreground() != previous.Window) error = "Windows did not let Murmur switch back.";
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            return error == null;
        }

        private sealed class NativeWindowApi : IWindowApi
        {
            private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            private const uint WM_NULL = 0;
            private const uint SMTO_BLOCK = 0x0001;
            private const uint SMTO_ABORTIFHUNG = 0x0002;
            private const uint HungTimeoutMilliseconds = 250;
            private const int SW_RESTORE = 9;

            [DllImport("user32.dll")]
            private static extern IntPtr GetForegroundWindow();

            [DllImport("user32.dll")]
            private static extern bool IsWindow(IntPtr window);

            [DllImport("user32.dll")]
            private static extern bool IsIconic(IntPtr window);

            [DllImport("user32.dll")]
            private static extern bool IsHungAppWindow(IntPtr window);

            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

            [DllImport("user32.dll")]
            private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

            [DllImport("user32.dll")]
            private static extern bool ShowWindow(IntPtr window, int command);

            [DllImport("user32.dll")]
            private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);

            [DllImport("user32.dll")]
            private static extern bool SetForegroundWindow(IntPtr window);

            [DllImport("user32.dll")]
            private static extern bool BringWindowToTop(IntPtr window);

            [DllImport("user32.dll")]
            private static extern IntPtr SetFocus(IntPtr window);

            [DllImport("kernel32.dll")]
            private static extern uint GetCurrentThreadId();

            [DllImport("kernel32.dll")]
            private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

            [DllImport("kernel32.dll")]
            private static extern bool CloseHandle(IntPtr handle);

            [DllImport("kernel32.dll")]
            private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

            public IntPtr Foreground() { return GetForegroundWindow(); }

            public bool Exists(IntPtr window) { return window != IntPtr.Zero && IsWindow(window); }

            public uint ProcessOf(IntPtr window)
            {
                uint processId;
                return GetWindowThreadProcessId(window, out processId) == 0 ? 0 : processId;
            }

            public long ProcessStart(uint processId)
            {
                IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
                if (process == IntPtr.Zero) return 0;
                try
                {
                    long creation, exit, kernel, user;
                    return GetProcessTimes(process, out creation, out exit, out kernel, out user) ? creation : 0;
                }
                finally { CloseHandle(process); }
            }

            public IntPtr FocusOf(IntPtr window) { return AutoPaste.FocusOf(window); }

            public bool IsHung(IntPtr window)
            {
                IntPtr result;
                return SendMessageTimeout(window, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_BLOCK | SMTO_ABORTIFHUNG, HungTimeoutMilliseconds, out result) == IntPtr.Zero;
            }

            public bool IsMinimized(IntPtr window) { return IsIconic(window); }

            public void Unminimize(IntPtr window) { ShowWindow(window, SW_RESTORE); }

            // Windows lets a process take the foreground only in some cases. Sharing
            // input state with the current foreground thread (and the target's, so
            // SetFocus can reach its control) is the documented way to qualify. A
            // hung foreground thread is never attached: calls would block on it.
            public void Activate(IntPtr window, IntPtr focus)
            {
                uint own = GetCurrentThreadId();
                IntPtr foreground = GetForegroundWindow();
                uint ignored;
                uint foregroundThread = foreground == IntPtr.Zero || IsHungAppWindow(foreground) ? 0 : GetWindowThreadProcessId(foreground, out ignored);
                uint targetThread = GetWindowThreadProcessId(window, out ignored);
                bool attachedForeground = foregroundThread != 0 && foregroundThread != own && AttachThreadInput(own, foregroundThread, true);
                bool attachedTarget = targetThread != 0 && targetThread != own && targetThread != foregroundThread && AttachThreadInput(own, targetThread, true);
                try
                {
                    SetForegroundWindow(window);
                    BringWindowToTop(window);
                    if (focus != IntPtr.Zero) SetFocus(focus);
                }
                finally
                {
                    if (attachedTarget) AttachThreadInput(own, targetThread, false);
                    if (attachedForeground) AttachThreadInput(own, foregroundThread, false);
                }
            }

            public void Wait(int milliseconds) { Thread.Sleep(milliseconds); }
        }
    }
}
