using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Core
{
    public sealed class LiveTypingTarget
    {
        public readonly IntPtr WindowHandle;
        public readonly IntPtr FocusHandle;
        public readonly PasteDecision Decision;

        public LiveTypingTarget(IntPtr windowHandle, IntPtr focusHandle, PasteDecision decision)
        {
            WindowHandle = windowHandle;
            FocusHandle = focusHandle;
            Decision = decision;
        }
    }

    // Reuses AutoPaste's delivery guards: no terminals, no password fields, no elevated or
    // unknown-integrity targets, and the exact same foreground window + focused control as at start.
    // Search and omnibox boxes (e.g. browser search bars) are allowed; Enter and Tab are never sent.
    public static class LiveTypingGuard
    {
        public static bool CheckStart(IntPtr window, IntPtr focus, PasteDecision decision, out string reason)
        {
            if (window == IntPtr.Zero)
            {
                reason = "No focused target window.";
                return false;
            }
            if (decision == null)
            {
                reason = "Target could not be inspected.";
                return false;
            }
            if (decision.Route == PasteRoute.RefusePassword)
            {
                reason = "Live typing skipped: password field.";
                return false;
            }
            if (decision.Route == PasteRoute.ClipboardOnlyElevated)
            {
                reason = "Live typing skipped: elevated window.";
                return false;
            }
            if (decision.Route == PasteRoute.ClipboardOnlyUnknown)
            {
                reason = "Live typing skipped: target integrity unknown.";
                return false;
            }
            if (decision.IsTerminal)
            {
                reason = "Live typing skipped: terminal window.";
                return false;
            }
            reason = null;
            return true;
        }

        // Checked before every live-typing burst and before tail reconciliation.
        // A window/focus change or password field permanently stops live typing for the take (focusLost=true).
        // A held modifier key only defers the burst (focusLost=false).
        public static bool CheckContinue(
            IntPtr expectedWindow,
            IntPtr expectedFocus,
            IntPtr currentWindow,
            IntPtr currentFocus,
            bool passwordField,
            bool modifierKeyHeld,
            out bool focusLost,
            out string reason)
        {
            focusLost = false;
            if (expectedWindow == IntPtr.Zero || currentWindow != expectedWindow)
            {
                focusLost = true;
                reason = "Foreground window changed.";
                return false;
            }
            if (currentFocus != expectedFocus)
            {
                focusLost = true;
                reason = "Focused control changed.";
                return false;
            }
            if (passwordField)
            {
                focusLost = true;
                reason = "Focused field is a password box.";
                return false;
            }
            if (modifierKeyHeld)
            {
                reason = "Modifier key held.";
                return false;
            }
            reason = null;
            return true;
        }
    }

    // Detects voice commands (e.g. "scratch that", "new line", "press enter"), mid-dictation snippets,
    // and self-correction cues in live preview text so live typing pauses before injecting command words
    // literally and lets the final TextPipeline pass resolve them cleanly.
    public sealed class LiveTypingCommandGuard
    {
        private static readonly string[] CorrectionCues = { "sorry", "no wait", "wait no", "actually", "i mean" };

        private readonly List<string[]> phrases = new List<string[]>();
        private readonly HashSet<string> prefixWords = new HashSet<string>(StringComparer.Ordinal);

        public LiveTypingCommandGuard(TextRules rules)
        {
            if (rules == null || rules.Verbatim) return;
            if (rules.VoiceCommands != null)
            {
                for (int i = 0; i < rules.VoiceCommands.Count; i++)
                {
                    VoiceCommandRule rule = rules.VoiceCommands[i];
                    if (rule == null || !rule.Enabled || rule.Phrases == null) continue;
                    for (int j = 0; j < rule.Phrases.Length; j++) AddPhrase(rule.Phrases[j]);
                }
            }
            if (rules.Snippets != null)
            {
                for (int i = 0; i < rules.Snippets.Count; i++)
                {
                    SnippetRule snippet = rules.Snippets[i];
                    if (snippet != null && snippet.Enabled && snippet.Anywhere) AddPhrase(snippet.Trigger);
                }
            }
            if (rules.FixSelfCorrections)
            {
                for (int i = 0; i < CorrectionCues.Length; i++) AddPhrase(CorrectionCues[i]);
            }
        }

        private void AddPhrase(string raw)
        {
            List<string> words = Tokenize(raw);
            if (words.Count == 0) return;
            phrases.Add(words.ToArray());
            if (words.Count > 1) prefixWords.Add(words[0]);
        }

        public bool ContainsCommandOrCorrection(string text)
        {
            if (phrases.Count == 0 || String.IsNullOrWhiteSpace(text)) return false;
            List<string> words = Tokenize(text);
            if (words.Count == 0) return false;
            for (int p = 0; p < phrases.Count; p++)
            {
                string[] target = phrases[p];
                int limit = words.Count - target.Length;
                for (int i = 0; i <= limit; i++)
                {
                    bool match = true;
                    for (int j = 0; j < target.Length; j++)
                    {
                        if (!String.Equals(words[i + j], target[j], StringComparison.Ordinal))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) return true;
                }
            }
            return false;
        }

        // True when the trailing word could start a multi-word voice command (e.g. "scratch" before "that"),
        // allowing the caller to hold back that trailing word until the next preview update.
        public bool EndsWithCommandPrefix(string text)
        {
            if (prefixWords.Count == 0 || String.IsNullOrWhiteSpace(text)) return false;
            List<string> words = Tokenize(text);
            return words.Count > 0 && prefixWords.Contains(words[words.Count - 1]);
        }

        private static List<string> Tokenize(string text)
        {
            List<string> result = new List<string>();
            if (String.IsNullOrEmpty(text)) return result;
            StringBuilder word = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (Char.IsLetterOrDigit(c) || c == '\'')
                {
                    word.Append(Char.ToLowerInvariant(c));
                }
                else if (c == '\u2019')
                {
                    word.Append('\'');
                }
                else if (word.Length > 0)
                {
                    result.Add(word.ToString());
                    word.Length = 0;
                }
            }
            if (word.Length > 0) result.Add(word.ToString());
            return result;
        }
    }

    public enum ReconcileAction
    {
        DeliverNormally,
        RefusePassword,
        FocusLostDeliverRemainder,
        ExactMatch,
        TailPatch,
        PasteRemainder,
        DivergedClipboardOnly
    }

    public sealed class ReconcilePlan
    {
        public ReconcileAction Action;
        public int Backspaces;
        public string TypeText = "";
        public string PasteText = "";
        public string ClipboardText = "";
        public string OverlayMessage = "";
    }

    // Pure reconciliation between what was typed live and the final TextPipeline output.
    public static class LiveTypingReconciler
    {
        public const int MaxTailFixChars = 24;
        public const int MaxDirectAppendChars = 64;

        public static int CommonPrefixLength(string a, string b)
        {
            if (String.IsNullOrEmpty(a) || String.IsNullOrEmpty(b)) return 0;
            int len = Math.Min(a.Length, b.Length);
            int i = 0;
            while (i < len && a[i] == b[i]) i++;
            return i;
        }

        public static ReconcilePlan Plan(string typedText, string finalText, bool focusLost, bool targetStillValid, bool targetIsPassword)
        {
            ReconcilePlan plan = new ReconcilePlan();
            string typed = typedText ?? "";
            string final = finalText ?? "";

            if (typed.Length == 0)
            {
                plan.Action = ReconcileAction.DeliverNormally;
                return plan;
            }
            if (targetIsPassword)
            {
                plan.Action = ReconcileAction.RefusePassword;
                plan.OverlayMessage = "Not pasted into a password field";
                return plan;
            }

            int prefix = CommonPrefixLength(typed, final);
            int backspaces = typed.Length - prefix;
            string remainder = final.Substring(prefix);

            if (focusLost || !targetStillValid)
            {
                if (backspaces == 0 && remainder.Length == 0)
                {
                    plan.Action = ReconcileAction.ExactMatch;
                    plan.OverlayMessage = "Typed";
                    return plan;
                }
                if (backspaces == 0)
                {
                    // Hand the untyped remainder to the normal Deliver(text, origin, ...) path,
                    // which decides per PasteInto whether to switch back, paste where the user is, or copy only.
                    plan.Action = ReconcileAction.FocusLostDeliverRemainder;
                    plan.PasteText = remainder;
                    plan.OverlayMessage = "Focus changed - delivering rest";
                }
                else
                {
                    plan.Action = ReconcileAction.DivergedClipboardOnly;
                    plan.ClipboardText = final;
                    plan.OverlayMessage = "Focus changed - final text copied";
                }
                return plan;
            }

            if (backspaces == 0 && remainder.Length == 0)
            {
                plan.Action = ReconcileAction.ExactMatch;
                plan.OverlayMessage = "Typed";
                return plan;
            }

            bool hasForbiddenChars = ContainsLineBreakOrTab(remainder);

            if (backspaces == 0)
            {
                if (!hasForbiddenChars && remainder.Length <= MaxDirectAppendChars)
                {
                    plan.Action = ReconcileAction.TailPatch;
                    plan.Backspaces = 0;
                    plan.TypeText = remainder;
                    plan.OverlayMessage = "Typed";
                }
                else
                {
                    // Multi-line or long remainder: deliver via normal paste path (respects clipboard restore).
                    plan.Action = ReconcileAction.PasteRemainder;
                    plan.PasteText = remainder;
                    plan.OverlayMessage = "Typed";
                }
                return plan;
            }

            if (backspaces <= MaxTailFixChars && !hasForbiddenChars)
            {
                plan.Action = ReconcileAction.TailPatch;
                plan.Backspaces = backspaces;
                plan.TypeText = remainder;
                plan.OverlayMessage = "Typed";
                return plan;
            }

            plan.Action = ReconcileAction.DivergedClipboardOnly;
            plan.ClipboardText = final;
            plan.OverlayMessage = "Final text copied - Ctrl+Z to replace";
            return plan;
        }

        private static bool ContainsLineBreakOrTab(string text)
        {
            if (String.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\t') return true;
            }
            return false;
        }
    }

    public struct UnicodeKeyEvent
    {
        public readonly ushort VirtualKey;
        public readonly ushort ScanCode;
        public readonly bool Unicode;
        public readonly bool KeyUp;
        public readonly int ExtraInfo;

        public UnicodeKeyEvent(ushort virtualKey, ushort scanCode, bool unicode, bool keyUp, int extraInfo)
        {
            VirtualKey = virtualKey;
            ScanCode = scanCode;
            Unicode = unicode;
            KeyUp = keyUp;
            ExtraInfo = extraInfo;
        }
    }

    // Injects Unicode text and optional backspaces via SendInput(KEYEVENTF_UNICODE), tagged with
    // AutoPaste.InjectedTag so Murmur's keyboard hook ignores it. Never sends Enter or Tab.
    public static class UnicodeTextInjector
    {
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;
        private const ushort VK_BACK = 0x08;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_MENU = 0x12;
        private const ushort VK_LWIN = 0x5B;
        private const ushort VK_RWIN = 0x5C;
        private const int KEY_DOWN_MASK = 0x8000;
        private static readonly int InputStructSize = Marshal.SizeOf(typeof(INPUT));

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public uint mouseData, dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk, wScan;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct INPUT
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public MOUSEINPUT mi;
            [FieldOffset(8)] public KEYBDINPUT ki;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        // Strips CR, LF, Tab and ASCII control characters so Enter or Tab is never injected.
        public static string SanitizeForTyping(string text)
        {
            if (String.IsNullOrEmpty(text)) return "";
            StringBuilder sb = null;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < 0x20 || c == 0x7F)
                {
                    if (sb == null) { sb = new StringBuilder(text.Length); sb.Append(text, 0, i); }
                    continue;
                }
                if (sb != null) sb.Append(c);
            }
            return sb == null ? text : sb.ToString();
        }

        public static UnicodeKeyEvent[] BuildEvents(int backspaces, string text)
        {
            int bs = backspaces > 0 ? backspaces : 0;
            string clean = SanitizeForTyping(text);
            UnicodeKeyEvent[] events = new UnicodeKeyEvent[(bs + clean.Length) * 2];
            int idx = 0;
            for (int i = 0; i < bs; i++)
            {
                events[idx++] = new UnicodeKeyEvent(VK_BACK, 0, false, false, AutoPaste.InjectedTag);
                events[idx++] = new UnicodeKeyEvent(VK_BACK, 0, false, true, AutoPaste.InjectedTag);
            }
            for (int i = 0; i < clean.Length; i++)
            {
                ushort ch = clean[i];
                events[idx++] = new UnicodeKeyEvent(0, ch, true, false, AutoPaste.InjectedTag);
                events[idx++] = new UnicodeKeyEvent(0, ch, true, true, AutoPaste.InjectedTag);
            }
            return events;
        }

        public static bool IsModifierHeld()
        {
            return (GetAsyncKeyState(VK_CONTROL) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_MENU) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_SHIFT) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_LWIN) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_RWIN) & KEY_DOWN_MASK) != 0;
        }

        public static LiveTypingTarget CaptureAndCheck(out string reason)
        {
            IntPtr hwnd = GetForegroundWindow();
            IntPtr focus = AutoPaste.FocusOf(hwnd);
            return InspectTarget(hwnd, focus, out reason);
        }

        public static LiveTypingTarget InspectTarget(IntPtr hwnd, IntPtr focus, out string reason)
        {
            PasteDecision decision = AutoPaste.Decide(AutoPaste.Inspect(hwnd));
            if (!LiveTypingGuard.CheckStart(hwnd, focus, decision, out reason)) return null;
            return new LiveTypingTarget(hwnd, focus, decision);
        }

        public static bool CheckTargetLive(LiveTypingTarget target, bool requireNoModifiers, out bool focusLost, out bool passwordField, out string reason)
        {
            focusLost = false;
            passwordField = false;
            if (target == null)
            {
                focusLost = true;
                reason = "No live typing target.";
                return false;
            }
            IntPtr currentWindow = GetForegroundWindow();
            IntPtr currentFocus = AutoPaste.FocusOf(currentWindow);
            passwordField = currentWindow != IntPtr.Zero && AutoPaste.FocusIsPassword(currentWindow);
            bool modHeld = requireNoModifiers && IsModifierHeld();
            return LiveTypingGuard.CheckContinue(target.WindowHandle, target.FocusHandle, currentWindow, currentFocus,
                passwordField, modHeld, out focusLost, out reason);
        }

        public static bool TrySendGuarded(LiveTypingTarget target, int backspaces, string text, out bool focusLost, out string error)
        {
            bool passwordField;
            if (!CheckTargetLive(target, true, out focusLost, out passwordField, out error))
                return false;
            return TrySendRaw(backspaces, text, out error);
        }

        public static bool TrySendRaw(int backspaces, string text, out string error)
        {
            error = null;
            UnicodeKeyEvent[] events = BuildEvents(backspaces, text);
            if (events.Length == 0) return true;
            try
            {
                INPUT[] inputs = new INPUT[events.Length];
                for (int i = 0; i < events.Length; i++)
                {
                    UnicodeKeyEvent ev = events[i];
                    inputs[i].type = INPUT_KEYBOARD;
                    inputs[i].ki.wVk = ev.VirtualKey;
                    inputs[i].ki.wScan = ev.ScanCode;
                    inputs[i].ki.dwFlags = (ev.Unicode ? KEYEVENTF_UNICODE : 0) | (ev.KeyUp ? KEYEVENTF_KEYUP : 0);
                    inputs[i].ki.time = 0;
                    inputs[i].ki.dwExtraInfo = new IntPtr(ev.ExtraInfo);
                }
                uint sent = SendInput((uint)inputs.Length, inputs, InputStructSize);
                if (sent == inputs.Length) return true;
                int lastError = Marshal.GetLastWin32Error();
                error = "SendInput inserted " + sent + " of " + inputs.Length + " inputs (error " + lastError + ").";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
