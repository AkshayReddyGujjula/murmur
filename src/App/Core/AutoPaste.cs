using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Core
{
    public struct AutoPasteTarget
    {
        public readonly IntPtr WindowHandle;
        public readonly uint ClipboardSequence;
        // Murmur's private clipboard marker (ClipboardWriter.MarkerFormat).
        // Guid.Empty skips the marker check.
        public readonly Guid ClipboardMarker;

        public AutoPasteTarget(IntPtr windowHandle, uint clipboardSequence)
            : this(windowHandle, clipboardSequence, Guid.Empty)
        {
        }

        public AutoPasteTarget(IntPtr windowHandle, uint clipboardSequence, Guid clipboardMarker)
        {
            WindowHandle = windowHandle;
            ClipboardSequence = clipboardSequence;
            ClipboardMarker = clipboardMarker;
        }

        public bool IsCaptured
        {
            get { return WindowHandle != IntPtr.Zero; }
        }
    }

    public enum PasteChord { CtrlV, CtrlShiftV, ShiftInsert }

    public enum PasteRoute { Inject, ClipboardOnlyElevated, ClipboardOnlyUnknown, RefusePassword }

    public struct KeyStroke
    {
        public readonly ushort VirtualKey;
        public readonly bool KeyUp;

        public KeyStroke(ushort virtualKey, bool keyUp)
        {
            VirtualKey = virtualKey;
            KeyUp = keyUp;
        }
    }

    // What Murmur could learn about the paste target. Unknown values stay
    // null or -1. With a known window, an unknown integrity level means
    // clipboard-only (Decide).
    public sealed class PasteTargetInfo
    {
        public bool HasWindow;
        public string ProcessName;
        public string ClassName;
        public int TargetIntegrity = -1;
        public int OwnIntegrity = -1;
        public bool PasswordField;
        public bool PasswordCheckUnknown;
    }

    public sealed class PasteDecision
    {
        public PasteRoute Route;
        public PasteChord Chord;
        public bool IsTerminal;
    }

    public static class AutoPaste
    {
        public const string KeysHeldError = "Auto-paste skipped: a modifier key is held.";
        public const string PasswordError = "Auto-paste skipped: the focused field is a password box.";
        public const string ClipboardChangedError = "Auto-paste skipped: clipboard changed.";
        // dwExtraInfo on every injected key event ('MRMR'), so a future
        // keyboard hook can ignore Murmur's own input.
        public const int InjectedTag = 0x4D524D52;

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_V = 0x56;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_MENU = 0x12;
        private const ushort VK_LWIN = 0x5B;
        private const ushort VK_RWIN = 0x5C;
        private const int KEY_DOWN_MASK = 0x8000;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_INSERT = 0x2D;
        private const ushort VK_END = 0x23;
        private const ushort VK_RCONTROL = 0xA3;
        private const ushort VK_RMENU = 0xA5;
        // Unassigned key sent before releasing Alt or Win so the release does
        // not open the target's menu bar or the Start menu.
        private const ushort VK_MASK = 0xE8;
        private static readonly ushort[] SidedModifiers = { 0xA0, 0xA1, 0xA2, VK_RCONTROL, 0xA4, VK_RMENU, VK_LWIN, VK_RWIN };
        private static readonly ushort[] EmptyUshorts = new ushort[0];
        private static readonly KeyStroke[] EnterStrokes = { new KeyStroke(VK_RETURN, false), new KeyStroke(VK_RETURN, true) };
        private static readonly int InputStructSize = Marshal.SizeOf(typeof(INPUT));
        private static readonly int GuiThreadInfoSize = Marshal.SizeOf(typeof(GUITHREADINFO));
        private static readonly Func<bool> AlwaysFalse = delegate { return false; };
        private static readonly Func<IntPtr> ForegroundProvider = GetForegroundWindow;
        private static readonly Func<uint> ClipboardSeqProvider = GetClipboardSequenceNumber;
        private static readonly Func<bool> ModifierDownProvider = IsModifierKeyDown;
        private static readonly Func<int, bool> KeyDownCheck = IsKeyDown;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUT
        {
            [FieldOffset(0)]
            public uint type;
            [FieldOffset(8)]
            public MOUSEINPUT mi;
            [FieldOffset(8)]
            public KEYBDINPUT ki;
        }

        public delegate bool Injector(out string error);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        public static int InputSize
        {
            get
            {
                return InputStructSize;
            }
        }

        // Capture only when the app asks: foreground window plus the clipboard
        // sequence number. No focus change, no window or process enumeration.
        public static AutoPasteTarget CaptureTarget()
        {
            return new AutoPasteTarget(GetForegroundWindow(), GetClipboardSequenceNumber());
        }

        // Pure check. Returns false with a reason unless the captured window is
        // still the nonzero foreground window, the clipboard is unchanged and
        // no modifier key is held.
        public static bool ValidateTarget(
            AutoPasteTarget target,
            IntPtr foregroundWindow,
            uint clipboardSequence,
            bool modifierKeyHeld,
            out string error)
        {
            error = null;
            if (target.WindowHandle == IntPtr.Zero)
            {
                error = "Auto-paste skipped: no target window.";
                return false;
            }
            if (foregroundWindow != target.WindowHandle)
            {
                error = "Auto-paste skipped: foreground window changed.";
                return false;
            }
            if (clipboardSequence != target.ClipboardSequence)
            {
                error = ClipboardChangedError;
                return false;
            }
            if (modifierKeyHeld)
            {
                error = KeysHeldError;
                return false;
            }
            return true;
        }

        public static bool TrySendToTarget(AutoPasteTarget target, out string error)
        {
            return TrySendPaste(target, PasteChord.CtrlV, false, out error);
        }

        // Guarded paste. With releaseHeldModifiers the held-key guard is
        // skipped and any logically down modifier gets a synthetic key-up
        // (never re-pressed) in the same SendInput batch as the chord.
        public static bool TrySendPaste(AutoPasteTarget target, PasteChord chord, bool releaseHeldModifiers, out string error)
        {
            return TrySendToTarget(
                target,
                ForegroundProvider,
                ClipboardSeqProvider,
                releaseHeldModifiers ? AlwaysFalse : ModifierDownProvider,
                delegate(out string injectError)
                {
                    if (FocusIsPassword(target.WindowHandle))
                    {
                        injectError = PasswordError;
                        return false;
                    }
                    // Another app may have replaced the clipboard between
                    // Murmur's write and the sequence baseline.
                    if (target.ClipboardMarker != Guid.Empty && !ClipboardWriter.HasMarker(target.ClipboardMarker))
                    {
                        injectError = ClipboardChangedError;
                        return false;
                    }
                    return SendStrokes(BuildPasteStrokes(PlanModifierRelease(KeyDownCheck), chord), out injectError);
                },
                out error);
        }

        // Enter after a successful paste: same window, same focused control
        // (captured right after the paste), not a password field, and no held
        // modifier (so it cannot become Ctrl+Enter). The clipboard may change.
        public static bool TrySendEnter(AutoPasteTarget target, IntPtr pastedFocus, out string error)
        {
            return TrySendToTarget(
                target,
                ForegroundProvider,
                delegate { return target.ClipboardSequence; },
                ModifierDownProvider,
                delegate(out string injectError)
                {
                    if (!EnterAllowed(pastedFocus, FocusOf(target.WindowHandle), FocusIsPassword(target.WindowHandle), out injectError)) return false;
                    return SendStrokes(EnterStrokes, out injectError);
                },
                out error);
        }

        // Pure. An unknown focus (zero) never gets Enter.
        public static bool EnterAllowed(IntPtr pastedFocus, IntPtr currentFocus, bool password, out string error)
        {
            error = null;
            if (pastedFocus == IntPtr.Zero || currentFocus != pastedFocus) error = "focused control changed.";
            else if (password) error = "the focused field is a password box.";
            return error == null;
        }

        // Injectable guard for tests and callers that supply their own state.
        // The injector runs only after every guard passes.
        public static bool TrySendToTarget(
            AutoPasteTarget target,
            Func<IntPtr> foregroundWindowProvider,
            Func<uint> clipboardSequenceProvider,
            Func<bool> modifierKeyProvider,
            Injector injector,
            out string error)
        {
            error = null;
            if (foregroundWindowProvider == null
                || clipboardSequenceProvider == null
                || modifierKeyProvider == null
                || injector == null)
            {
                error = "Auto-paste skipped: guard is not configured.";
                return false;
            }
            IntPtr foregroundWindow;
            uint clipboardSequence;
            bool modifierKeyHeld;
            try
            {
                foregroundWindow = foregroundWindowProvider();
                clipboardSequence = clipboardSequenceProvider();
                modifierKeyHeld = modifierKeyProvider();
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            if (!ValidateTarget(target, foregroundWindow, clipboardSequence, modifierKeyHeld, out error))
            {
                return false;
            }
            try
            {
                bool sent = injector(out error);
                if (!sent && error == null)
                {
                    error = "Auto-paste failed: no input was sent.";
                }
                return sent;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool IsModifierKeyDown()
        {
            return IsKeyDown(VK_CONTROL)
                || IsKeyDown(VK_MENU)
                || IsKeyDown(VK_SHIFT)
                || IsKeyDown(VK_LWIN)
                || IsKeyDown(VK_RWIN);
        }

        private static bool IsKeyDown(int virtualKey)
        {
            return (GetAsyncKeyState(virtualKey) & KEY_DOWN_MASK) != 0;
        }

        // ---- Pure delivery decisions ----

        // Left and right Shift, Ctrl, Alt and Win. AltGr is logically
        // RMENU plus LCONTROL, so both sides are covered.
        public static ushort[] PlanModifierRelease(Func<int, bool> isKeyDown)
        {
            int mask = 0;
            int count = 0;
            for (int i = 0; i < SidedModifiers.Length; i++)
            {
                if (isKeyDown(SidedModifiers[i]))
                {
                    mask |= (1 << i);
                    count++;
                }
            }
            if (count == 0) return EmptyUshorts;
            ushort[] release = new ushort[count];
            int dst = 0;
            for (int i = 0; i < SidedModifiers.Length; i++)
            {
                if ((mask & (1 << i)) != 0) release[dst++] = SidedModifiers[i];
            }
            return release;
        }

        public static KeyStroke[] BuildPasteStrokes(ushort[] release, PasteChord chord)
        {
            bool mask = false;
            for (int i = 0; i < release.Length; i++)
            {
                ushort key = release[i];
                if (key == 0xA4 || key == VK_RMENU || key == VK_LWIN || key == VK_RWIN) { mask = true; break; }
            }
            int chordLen = chord == PasteChord.CtrlShiftV ? 6 : 4;
            KeyStroke[] strokes = new KeyStroke[(mask ? 2 : 0) + release.Length + chordLen];
            int idx = 0;
            if (mask)
            {
                strokes[idx++] = new KeyStroke(VK_MASK, false);
                strokes[idx++] = new KeyStroke(VK_MASK, true);
            }
            for (int i = 0; i < release.Length; i++) strokes[idx++] = new KeyStroke(release[i], true);
            ushort first = chord == PasteChord.ShiftInsert ? VK_SHIFT : VK_CONTROL;
            ushort key2 = chord == PasteChord.ShiftInsert ? VK_INSERT : VK_V;
            strokes[idx++] = new KeyStroke(first, false);
            if (chord == PasteChord.CtrlShiftV) strokes[idx++] = new KeyStroke(VK_SHIFT, false);
            strokes[idx++] = new KeyStroke(key2, false);
            strokes[idx++] = new KeyStroke(key2, true);
            if (chord == PasteChord.CtrlShiftV) strokes[idx++] = new KeyStroke(VK_SHIFT, true);
            strokes[idx++] = new KeyStroke(first, true);
            return strokes;
        }

        // Windows Terminal, Alacritty, WezTerm and Tabby bind Ctrl+Shift+V. Classic
        // conhost pastes with Ctrl+V by default (its Ctrl+Shift+V option is off by
        // default); mintty, PuTTY, KiTTY and ConEmu paste reliably with Shift+Insert.
        public static bool IsTerminal(string processName, string className)
        {
            return TerminalChord(processName, className).HasValue;
        }

        public static PasteChord ChordFor(string processName, string className)
        {
            PasteChord? chord = TerminalChord(processName, className);
            return chord.HasValue ? chord.Value : PasteChord.CtrlV;
        }

        private static PasteChord? TerminalChord(string processName, string className)
        {
            if (className == "CASCADIA_HOSTING_WINDOW_CLASS"
                || string.Equals(processName, "windowsterminal.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "openconsole.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "alacritty.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "wezterm-gui.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "tabby.exe", StringComparison.OrdinalIgnoreCase))
                return PasteChord.CtrlShiftV;
            if (className == "ConsoleWindowClass"
                || string.Equals(processName, "conhost.exe", StringComparison.OrdinalIgnoreCase))
                return PasteChord.CtrlV;
            if (className == "PuTTY"
                || className == "KiTTY"
                || className == "VirtualConsoleClass"
                || string.Equals(processName, "mintty.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "putty.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "kitty.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "kitty_portable.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "conemu.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "conemu64.exe", StringComparison.OrdinalIgnoreCase))
                return PasteChord.ShiftInsert;
            return null;
        }

        public static string ChordLabel(PasteChord chord)
        {
            switch (chord)
            {
                case PasteChord.CtrlShiftV: return "Ctrl+Shift+V";
                case PasteChord.ShiftInsert: return "Shift+Insert";
                default: return "Ctrl+V";
            }
        }

        // A multi-line terminal paste can run commands (and Windows Terminal
        // asks for confirmation), so each run of line breaks, together with the
        // spaces and tabs around it, becomes one space.
        public static string FlattenForTerminal(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0) return text;
            StringBuilder result = new StringBuilder(text.Length);
            bool pendingBreak = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n')
                {
                    int end = result.Length;
                    while (end > 0 && (result[end - 1] == ' ' || result[end - 1] == '\t')) end--;
                    result.Length = end;
                    pendingBreak = true;
                    continue;
                }
                if (pendingBreak)
                {
                    if (c == ' ' || c == '\t') continue;
                    if (result.Length > 0) result.Append(' ');
                    pendingBreak = false;
                }
                result.Append(c);
            }
            return result.ToString();
        }

        // Windows blocks input into a process with a higher integrity level
        // (UIPI). Unknown levels (-1) never block.
        public static bool TargetIsMoreTrusted(int targetIntegrity, int ownIntegrity)
        {
            return targetIntegrity >= 0 && ownIntegrity >= 0 && targetIntegrity > ownIntegrity;
        }

        // ES_PASSWORD (0x20) means "password" only for edit controls; other
        // classes reuse that bit for unrelated styles.
        public static bool IsPasswordEdit(string className, long style)
        {
            if ((style & 0x20) == 0 || string.IsNullOrEmpty(className)) return false;
            return string.Equals(className, "EDIT", StringComparison.OrdinalIgnoreCase)
                || className.StartsWith("RICHEDIT", StringComparison.OrdinalIgnoreCase)
                || className.IndexOf(".EDIT.", StringComparison.OrdinalIgnoreCase) >= 0
                || className.IndexOf(".RICHEDIT", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static PasteDecision Decide(PasteTargetInfo info)
        {
            PasteDecision decision = new PasteDecision();
            PasteChord? terminal = TerminalChord(info.ProcessName, info.ClassName);
            decision.IsTerminal = terminal.HasValue;
            decision.Chord = terminal.HasValue ? terminal.Value : PasteChord.CtrlV;
            if (info.PasswordField) decision.Route = PasteRoute.RefusePassword;
            else if (TargetIsMoreTrusted(info.TargetIntegrity, info.OwnIntegrity)) decision.Route = PasteRoute.ClipboardOnlyElevated;
            // A known window whose integrity cannot be read (often an elevated or
            // protected process) may silently drop input: do not claim "Pasted".
            else if (info.HasWindow && (info.TargetIntegrity < 0 || info.OwnIntegrity < 0)) decision.Route = PasteRoute.ClipboardOnlyUnknown;
            else decision.Route = PasteRoute.Inject;
            return decision;
        }

        // ---- Win32 target inspection (read-only, never throws) ----

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint TOKEN_QUERY = 0x0008;
        private const int TokenIntegrityLevel = 25;
        private const int GWL_STYLE = -16;

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public uint cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public int left, top, right, bottom;
        }

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

        private static int ownIntegrity = -2;
        private static readonly uint CurrentProcessId = GetCurrentProcessId();

        public static PasteTargetInfo Inspect(IntPtr window, bool allowPasswordCache = false)
        {
            PasteTargetInfo info = new PasteTargetInfo();
            info.OwnIntegrity = CurrentIntegrity();
            if (window == IntPtr.Zero) return info;
            info.HasWindow = true;
            try
            {
                StringBuilder cls = new StringBuilder(256);
                if (GetClassName(window, cls, cls.Capacity) > 0) info.ClassName = cls.ToString();
                uint processId;
                uint thread = GetWindowThreadProcessId(window, out processId);
                if (processId != 0)
                {
                    IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
                    if (process != IntPtr.Zero)
                    {
                        try
                        {
                            StringBuilder path = new StringBuilder(1024);
                            uint size = (uint)path.Capacity;
                            if (QueryFullProcessImageName(process, 0, path, ref size)) info.ProcessName = System.IO.Path.GetFileName(path.ToString());
                            info.TargetIntegrity = IntegrityOf(process);
                        }
                        finally { CloseHandle(process); }
                    }
                }
                if (thread != 0)
                {
                    IntPtr focus;
                    if (FocusIsPasswordForThread(thread, out focus))
                    {
                        info.PasswordField = true;
                    }
                    else if (window == GetForegroundWindow() && processId != 0 && processId != CurrentProcessId)
                    {
                        PasswordCheckResult uia = UiaPasswordCheck.CheckForeground(window, focus, allowPasswordCache,
                            UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.TakeBurstCacheMilliseconds);
                        if (uia == PasswordCheckResult.IsPassword) info.PasswordField = true;
                        else if (uia == PasswordCheckResult.Unknown) info.PasswordCheckUnknown = true;
                    }
                }
            }
            catch
            {
            }
            return info;
        }

        public static int CurrentIntegrity()
        {
            if (ownIntegrity == -2) ownIntegrity = IntegrityOf(GetCurrentProcess());
            return ownIntegrity;
        }

        // Mandatory integrity RID (0x1000 low, 0x2000 medium, 0x3000 high), or -1.
        private static int IntegrityOf(IntPtr process)
        {
            IntPtr token = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(process, TOKEN_QUERY, out token)) return -1;
                int length;
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out length);
                if (length <= 0) return -1;
                buffer = Marshal.AllocHGlobal(length);
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out length)) return -1;
                // TOKEN_MANDATORY_LABEL starts with SID_AND_ATTRIBUTES.Sid.
                IntPtr sid = Marshal.ReadIntPtr(buffer);
                int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (count < 1) return -1;
                return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
            }
            catch
            {
                return -1;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }

        // The focused control of the window's GUI thread, or zero if unknown.
        public static IntPtr FocusOf(IntPtr window)
        {
            if (window == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                uint processId;
                uint thread = GetWindowThreadProcessId(window, out processId);
                if (thread == 0) return IntPtr.Zero;
                GUITHREADINFO gui = new GUITHREADINFO();
                gui.cbSize = (uint)GuiThreadInfoSize;
                return GetGUIThreadInfo(thread, ref gui) ? gui.hwndFocus : IntPtr.Zero;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        // Checks classic ES_PASSWORD first, then COM UI Automation (browsers, Electron, WPF, UWP)
        // when window is the current foreground window.
        public static bool FocusIsPassword(IntPtr window)
        {
            return CheckFocusPassword(window, FocusOf(window), false) == PasswordCheckResult.IsPassword;
        }

        internal static PasswordCheckResult CheckFocusPassword(IntPtr window, IntPtr focus, bool allowCache)
        {
            return CheckFocusPassword(window, focus, allowCache, UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.LiveBurstCacheMilliseconds);
        }

        internal static PasswordCheckResult CheckFocusPassword(IntPtr window, IntPtr focus, bool allowCache, int timeoutMs, int cacheWindowMs)
        {
            if (window == IntPtr.Zero) return PasswordCheckResult.NotPassword;
            try
            {
                uint processId;
                uint thread = GetWindowThreadProcessId(window, out processId);
                if (thread != 0)
                {
                    IntPtr threadFocus;
                    if (FocusIsPasswordForThread(thread, out threadFocus))
                        return PasswordCheckResult.IsPassword;
                    if (focus == IntPtr.Zero) focus = threadFocus;
                }
                if (window == GetForegroundWindow() && processId != 0 && processId != CurrentProcessId)
                    return UiaPasswordCheck.CheckForeground(window, focus, allowCache, timeoutMs, cacheWindowMs);
                return PasswordCheckResult.NotPassword;
            }
            catch
            {
                return PasswordCheckResult.NotPassword;
            }
        }

        private static bool FocusIsPasswordForThread(uint thread, out IntPtr hwndFocus)
        {
            hwndFocus = IntPtr.Zero;
            GUITHREADINFO gui = new GUITHREADINFO();
            gui.cbSize = (uint)GuiThreadInfoSize;
            if (!GetGUIThreadInfo(thread, ref gui) || gui.hwndFocus == IntPtr.Zero) return false;
            hwndFocus = gui.hwndFocus;
            long style = GetWindowLongPtr(gui.hwndFocus, GWL_STYLE).ToInt64();
            if ((style & 0x20) == 0) return false;
            StringBuilder cls = new StringBuilder(256);
            if (GetClassName(gui.hwndFocus, cls, cls.Capacity) <= 0) return false;
            return IsPasswordEdit(cls.ToString(), style);
        }

        // ---- Input injection ----

        // Kept for callers without a captured target: Ctrl+V into the current
        // foreground window through the guarded path (held keys, password field).
        public static bool TrySendCtrlV(out string error)
        {
            return TrySendPaste(CaptureTarget(), PasteChord.CtrlV, false, out error);
        }

        private static readonly KeyStroke[] CtrlEndStrokes = { new KeyStroke(VK_CONTROL, false), new KeyStroke(VK_END, false),
            new KeyStroke(VK_END, true), new KeyStroke(VK_CONTROL, true) };

        // The caret to the end of the focused box. The caller has checked the target and the held keys.
        internal static bool SendCtrlEnd(out string error)
        {
            return SendStrokes(CtrlEndStrokes, out error);
        }

        internal static Func<KeyStroke[], bool> SendStrokesOverride { get; set; } // test seam; null in production

        // One SendInput call so no physical input interleaves with the batch.
        internal static bool SendStrokes(KeyStroke[] strokes, out string error)
        {
            error = null;
            if (SendStrokesOverride != null) return SendStrokesOverride(strokes);
            try
            {
                INPUT[] inputs = new INPUT[strokes.Length];
                for (int i = 0; i < strokes.Length; i++)
                {
                    ushort key = strokes[i].VirtualKey;
                    bool extended = key == VK_RCONTROL || key == VK_RMENU || key == VK_LWIN || key == VK_RWIN || key == VK_INSERT || key == VK_END;
                    inputs[i].type = INPUT_KEYBOARD;
                    inputs[i].ki.wVk = key;
                    inputs[i].ki.wScan = 0;
                    inputs[i].ki.dwFlags = (strokes[i].KeyUp ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
                    inputs[i].ki.time = 0;
                    inputs[i].ki.dwExtraInfo = new IntPtr(InjectedTag);
                }
                uint sent = SendInput((uint)inputs.Length, inputs, InputStructSize);
                if (sent == inputs.Length)
                {
                    error = null;
                    return true;
                }
                int lastError = Marshal.GetLastWin32Error();
                error = "SendInput inserted " + sent.ToString() + " of " + inputs.Length.ToString() + " inputs (error " + lastError.ToString() + ").";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static void SendCtrlV()
        {
            try
            {
                string error;
                TrySendCtrlV(out error);
            }
            catch
            {
            }
        }
    }
}
