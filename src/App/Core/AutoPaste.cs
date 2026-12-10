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

        public AutoPasteTarget(IntPtr windowHandle, uint clipboardSequence)
        {
            WindowHandle = windowHandle;
            ClipboardSequence = clipboardSequence;
        }

        public bool IsCaptured
        {
            get { return WindowHandle != IntPtr.Zero; }
        }
    }

    public enum PasteChord { CtrlV, CtrlShiftV, ShiftInsert }

    public enum PasteRoute { Inject, ClipboardOnlyElevated, RefusePassword }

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
    // null or -1 and never block delivery on their own.
    public sealed class PasteTargetInfo
    {
        public string ProcessName;
        public string ClassName;
        public int TargetIntegrity = -1;
        public int OwnIntegrity = -1;
        public bool PasswordField;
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
        // dwExtraInfo on every injected key event ('MRMR'), so a future
        // keyboard hook can ignore Murmur's own input.
        public const int InjectedTag = 0x4D524D52;

        public static AutoPasteTarget SelectTarget(PasteDestination destination, IntPtr originalWindow, AutoPasteTarget current)
        {
            return destination == PasteDestination.OriginalWindow
                ? new AutoPasteTarget(originalWindow, current.ClipboardSequence) : current;
        }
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
        private const ushort VK_RCONTROL = 0xA3;
        private const ushort VK_RMENU = 0xA5;
        // Unassigned key sent before releasing Alt or Win so the release does
        // not open the target's menu bar or the Start menu.
        private const ushort VK_MASK = 0xE8;
        private static readonly ushort[] SidedModifiers = { 0xA0, 0xA1, 0xA2, VK_RCONTROL, 0xA4, VK_RMENU, VK_LWIN, VK_RWIN };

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
                return Marshal.SizeOf(typeof(INPUT));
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
                error = "Auto-paste skipped: clipboard changed.";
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
                GetForegroundWindow,
                GetClipboardSequenceNumber,
                releaseHeldModifiers ? (Func<bool>)delegate { return false; } : IsModifierKeyDown,
                delegate(out string injectError)
                {
                    if (FocusIsPassword(target.WindowHandle))
                    {
                        injectError = PasswordError;
                        return false;
                    }
                    return SendStrokes(BuildPasteStrokes(PlanModifierRelease(IsKeyDown), chord), out injectError);
                },
                out error);
        }

        // Enter after a successful paste: same window and no held modifier
        // (so it cannot become Ctrl+Enter). The clipboard may change freely.
        public static bool TrySendEnter(AutoPasteTarget target, out string error)
        {
            return TrySendToTarget(
                target,
                GetForegroundWindow,
                delegate { return target.ClipboardSequence; },
                IsModifierKeyDown,
                delegate(out string injectError)
                {
                    return SendStrokes(new KeyStroke[] { new KeyStroke(VK_RETURN, false), new KeyStroke(VK_RETURN, true) }, out injectError);
                },
                out error);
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
            List<ushort> release = new List<ushort>();
            for (int i = 0; i < SidedModifiers.Length; i++)
            {
                if (isKeyDown(SidedModifiers[i])) release.Add(SidedModifiers[i]);
            }
            return release.ToArray();
        }

        public static KeyStroke[] BuildPasteStrokes(ushort[] release, PasteChord chord)
        {
            List<KeyStroke> strokes = new List<KeyStroke>();
            bool mask = false;
            for (int i = 0; i < release.Length; i++)
            {
                ushort key = release[i];
                if (key == 0xA4 || key == VK_RMENU || key == VK_LWIN || key == VK_RWIN) mask = true;
            }
            if (mask)
            {
                strokes.Add(new KeyStroke(VK_MASK, false));
                strokes.Add(new KeyStroke(VK_MASK, true));
            }
            for (int i = 0; i < release.Length; i++) strokes.Add(new KeyStroke(release[i], true));
            ushort first = chord == PasteChord.ShiftInsert ? VK_SHIFT : VK_CONTROL;
            ushort key2 = chord == PasteChord.ShiftInsert ? VK_INSERT : VK_V;
            strokes.Add(new KeyStroke(first, false));
            if (chord == PasteChord.CtrlShiftV) strokes.Add(new KeyStroke(VK_SHIFT, false));
            strokes.Add(new KeyStroke(key2, false));
            strokes.Add(new KeyStroke(key2, true));
            if (chord == PasteChord.CtrlShiftV) strokes.Add(new KeyStroke(VK_SHIFT, true));
            strokes.Add(new KeyStroke(first, true));
            return strokes.ToArray();
        }

        // Windows Terminal, Alacritty and WezTerm bind Ctrl+Shift+V. Classic
        // conhost pastes with Ctrl+V by default (its Ctrl+Shift+V option is
        // off by default); mintty pastes with Shift+Insert by default.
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
            string process = (processName ?? "").ToLowerInvariant();
            string cls = className ?? "";
            if (cls == "CASCADIA_HOSTING_WINDOW_CLASS" || process == "windowsterminal.exe" || process == "openconsole.exe"
                || process == "alacritty.exe" || process == "wezterm-gui.exe")
                return PasteChord.CtrlShiftV;
            if (cls == "ConsoleWindowClass" || process == "conhost.exe") return PasteChord.CtrlV;
            if (process == "mintty.exe") return PasteChord.ShiftInsert;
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
        // asks for confirmation), so each run of line breaks becomes one space.
        public static string FlattenForTerminal(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            StringBuilder result = new StringBuilder(text.Length);
            bool pendingBreak = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n')
                {
                    pendingBreak = true;
                    continue;
                }
                if (pendingBreak && result.Length > 0 && result[result.Length - 1] != ' ' && c != ' ') result.Append(' ');
                pendingBreak = false;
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
            string cls = className.ToUpperInvariant();
            return cls == "EDIT" || cls.StartsWith("RICHEDIT") || cls.Contains(".EDIT.") || cls.Contains(".RICHEDIT");
        }

        public static PasteDecision Decide(PasteTargetInfo info)
        {
            PasteDecision decision = new PasteDecision();
            decision.Chord = ChordFor(info.ProcessName, info.ClassName);
            decision.IsTerminal = IsTerminal(info.ProcessName, info.ClassName);
            if (info.PasswordField) decision.Route = PasteRoute.RefusePassword;
            else if (TargetIsMoreTrusted(info.TargetIntegrity, info.OwnIntegrity)) decision.Route = PasteRoute.ClipboardOnlyElevated;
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

        public static PasteTargetInfo Inspect(IntPtr window)
        {
            PasteTargetInfo info = new PasteTargetInfo();
            info.OwnIntegrity = CurrentIntegrity();
            if (window == IntPtr.Zero) return info;
            try
            {
                StringBuilder cls = new StringBuilder(256);
                if (GetClassName(window, cls, cls.Capacity) > 0) info.ClassName = cls.ToString();
                uint processId;
                GetWindowThreadProcessId(window, out processId);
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
                info.PasswordField = FocusIsPassword(window);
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

        // Classic edit controls only. UI Automation IsPassword (browsers,
        // WPF, UWP) is not queried: it needs extra assemblies and can be slow.
        public static bool FocusIsPassword(IntPtr window)
        {
            if (window == IntPtr.Zero) return false;
            try
            {
                uint processId;
                uint thread = GetWindowThreadProcessId(window, out processId);
                if (thread == 0) return false;
                GUITHREADINFO gui = new GUITHREADINFO();
                gui.cbSize = (uint)Marshal.SizeOf(typeof(GUITHREADINFO));
                if (!GetGUIThreadInfo(thread, ref gui) || gui.hwndFocus == IntPtr.Zero) return false;
                StringBuilder cls = new StringBuilder(256);
                if (GetClassName(gui.hwndFocus, cls, cls.Capacity) <= 0) return false;
                return IsPasswordEdit(cls.ToString(), GetWindowLongPtr(gui.hwndFocus, GWL_STYLE).ToInt64());
            }
            catch
            {
                return false;
            }
        }

        // ---- Input injection ----

        public static bool TrySendCtrlV(out string error)
        {
            return SendCtrlVInputs(out error);
        }

        private static bool SendCtrlVInputs(out string error)
        {
            return SendStrokes(BuildPasteStrokes(new ushort[0], PasteChord.CtrlV), out error);
        }

        // One SendInput call so no physical input interleaves with the batch.
        internal static bool SendStrokes(KeyStroke[] strokes, out string error)
        {
            error = null;
            try
            {
                INPUT[] inputs = new INPUT[strokes.Length];
                for (int i = 0; i < strokes.Length; i++)
                {
                    ushort key = strokes[i].VirtualKey;
                    bool extended = key == VK_RCONTROL || key == VK_RMENU || key == VK_LWIN || key == VK_RWIN || key == VK_INSERT;
                    inputs[i].type = INPUT_KEYBOARD;
                    inputs[i].ki.wVk = key;
                    inputs[i].ki.wScan = 0;
                    inputs[i].ki.dwFlags = (strokes[i].KeyUp ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
                    inputs[i].ki.time = 0;
                    inputs[i].ki.dwExtraInfo = new IntPtr(InjectedTag);
                }
                int size = Marshal.SizeOf(typeof(INPUT));
                uint sent = SendInput((uint)inputs.Length, inputs, size);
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
