using System;
using System.Collections.Generic;
using System.Globalization;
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

    public enum LiveSendResult
    {
        Sent,
        ModifierHeld,
        FocusLost,
        PasswordField,
        UiaTimeout,
        InputFailed
    }

    public enum TailPatchProgress
    {
        WaitingForKeys,
        Sent,
        Failed
    }

    public delegate LiveSendResult TailPatchSender(out string error);

    // Bounded retry for final live-typing TailPatch when the stop-shortcut modifier key
    // is still held at transcription completion. Uses stall-tolerant attempt time like
    // AutoPasteDelivery so UI work cannot exhaust the wait unseen.
    public sealed class TailPatchDelivery
    {
        public const long DeadlineMilliseconds = 1000;
        public const long MaxStepMilliseconds = 100;
        private bool finished;
        private bool started;
        private long lastElapsed;
        private long waited;

        public TailPatchProgress Attempt(long elapsedMilliseconds, TailPatchSender send, out LiveSendResult result, out string error)
        {
            error = null;
            if (finished)
            {
                result = LiveSendResult.InputFailed;
                return TailPatchProgress.Failed;
            }
            long step = started ? elapsedMilliseconds - lastElapsed : elapsedMilliseconds;
            if (step < 0) step = 0;
            if (started && step > MaxStepMilliseconds) step = MaxStepMilliseconds;
            waited += step;
            lastElapsed = elapsedMilliseconds;
            started = true;
            if (waited >= DeadlineMilliseconds)
            {
                finished = true;
                result = LiveSendResult.ModifierHeld;
                error = "Tail patch timed out waiting for shortcut keys.";
                return TailPatchProgress.Failed;
            }
            result = send(out error);
            if (result == LiveSendResult.Sent)
            {
                finished = true;
                return TailPatchProgress.Sent;
            }
            if (result == LiveSendResult.ModifierHeld)
                return TailPatchProgress.WaitingForKeys;
            finished = true;
            return TailPatchProgress.Failed;
        }
    }

    // Reuses AutoPaste's delivery guards: no terminals, no password fields, no elevated or
    // unknown-integrity targets, and the exact same foreground window + focused control as at start.
    // Search and omnibox boxes (e.g. browser search bars) are allowed; Enter and Tab are never sent.
    public static class LiveTypingGuard
    {
        public static bool CheckStart(IntPtr window, IntPtr focus, PasteDecision decision, out string reason)
        {
            return CheckStart(window, focus, null, decision, out reason);
        }

        public static bool CheckStart(IntPtr window, IntPtr focus, PasteTargetInfo info, PasteDecision decision, out string reason)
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
            if (info != null && info.PasswordCheckUnknown)
            {
                reason = "Live typing skipped: password check timed out.";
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
            LiveSendResult res = CheckContinueResult(
                expectedWindow, expectedFocus, currentWindow, currentFocus,
                passwordField ? PasswordCheckResult.IsPassword : PasswordCheckResult.NotPassword,
                modifierKeyHeld, out reason);
            focusLost = res == LiveSendResult.FocusLost || res == LiveSendResult.PasswordField || res == LiveSendResult.UiaTimeout;
            return res == LiveSendResult.Sent;
        }

        public static LiveSendResult CheckContinueResult(
            IntPtr expectedWindow,
            IntPtr expectedFocus,
            IntPtr currentWindow,
            IntPtr currentFocus,
            PasswordCheckResult passwordResult,
            bool modifierKeyHeld,
            out string reason)
        {
            if (expectedWindow == IntPtr.Zero || currentWindow != expectedWindow)
            {
                reason = "Foreground window changed.";
                return LiveSendResult.FocusLost;
            }
            if (currentFocus != expectedFocus)
            {
                reason = "Focused control changed.";
                return LiveSendResult.FocusLost;
            }
            if (passwordResult == PasswordCheckResult.IsPassword)
            {
                reason = "Focused field is a password box.";
                return LiveSendResult.PasswordField;
            }
            if (passwordResult == PasswordCheckResult.Unknown)
            {
                reason = "Password check timed out.";
                return LiveSendResult.UiaTimeout;
            }
            if (modifierKeyHeld)
            {
                reason = "Modifier key held.";
                return LiveSendResult.ModifierHeld;
            }
            reason = null;
            return LiveSendResult.Sent;
        }
    }

    internal static class LiveTypingPace
    {
        internal const int RunDelayMs = 25;
        internal const int MaxWordDelayMs = 45;
        internal const int MaxRunChars = 8;

        internal static int WordDelayMs(int wordCount, int previewStrideMs)
        {
            int budgetMs = Math.Min(360, previewStrideMs / 2);
            return Math.Max(RunDelayMs, Math.Min(MaxWordDelayMs, budgetMs / Math.Max(1, wordCount - 1)));
        }

        internal static int RunLength(string text, int offset)
        {
            int length = Math.Min(MaxRunChars, text.Length - offset);
            int end = offset + length;
            if (end < text.Length && Char.IsHighSurrogate(text[end - 1]) && Char.IsLowSurrogate(text[end]))
                length--;
            return length;
        }
    }

    // Detects voice commands, snippets, and self-correction cues so live typing
    // can pause and let the final TextPipeline resolve them.
    public sealed class LiveTypingCommandGuard
    {
        private static readonly string[] CorrectionCues = { "sorry", "no wait", "wait no", "actually", "i mean" };

        private readonly List<string[]> phrases = new List<string[]>();
        private int maxPhraseWords;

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
            if (words.Count > maxPhraseWords) maxPhraseWords = words.Count;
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

        // True when the trailing tokens match ANY proper prefix of a multi-word voice command,
        // snippet trigger or self-correction cue (e.g. "scratch" or "my sign" before "my sign off").
        public bool EndsWithCommandPrefix(string text)
        {
            return TrailingCommandPrefixWordCount(text) > 0;
        }

        public int TrailingCommandPrefixWordCount(string text)
        {
            if (phrases.Count == 0 || maxPhraseWords <= 1 || String.IsNullOrWhiteSpace(text)) return 0;
            List<string> words = Tokenize(text);
            int maxLen = Math.Min(words.Count, maxPhraseWords - 1);
            int best = 0;
            for (int len = 1; len <= maxLen; len++)
            {
                if (IsProperPrefixSuffix(words, words.Count - len, len)) best = len;
            }
            return best;
        }

        // Returns how many trailing items of rawWords form a proper prefix of any multi-word phrase,
        // so live typing holds them back until the next preview update resolves whether a trigger completes.
        public int TrailingCommandPrefixWordCount(IList<string> rawWords)
        {
            if (phrases.Count == 0 || maxPhraseWords <= 1 || rawWords == null || rawWords.Count == 0) return 0;
            int best = 0;
            List<string> suffix = new List<string>();
            for (int count = 1; count <= rawWords.Count; count++)
            {
                List<string> tokens = Tokenize(rawWords[rawWords.Count - count]);
                if (tokens.Count > 0) suffix.InsertRange(0, tokens);
                if (suffix.Count >= maxPhraseWords) break;
                if (suffix.Count > 0 && IsProperPrefixSuffix(suffix, 0, suffix.Count)) best = count;
            }
            return best;
        }

        private bool IsProperPrefixSuffix(List<string> words, int start, int length)
        {
            for (int p = 0; p < phrases.Count; p++)
            {
                string[] target = phrases[p];
                if (target.Length <= length) continue;
                bool match = true;
                for (int j = 0; j < length; j++)
                {
                    if (!String.Equals(words[start + j], target[j], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return true;
            }
            return false;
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
        DivergedClipboardOnly,
        EmptyLeftInPlace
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
        public const string EmptyLeftInPlaceMessage = "Typed text left in place - press Ctrl+Z to undo";

        public static int CommonPrefixLength(string a, string b)
        {
            if (String.IsNullOrEmpty(a) || String.IsNullOrEmpty(b)) return 0;
            int len = Math.Min(a.Length, b.Length);
            int i = 0;
            while (i < len && a[i] == b[i]) i++;
            // Never split a UTF-16 surrogate pair across the prefix boundary.
            if (i > 0 && Char.IsHighSurrogate(a[i - 1])
                && ((i < a.Length && Char.IsLowSurrogate(a[i])) || (i < b.Length && Char.IsLowSurrogate(b[i]))))
            {
                i--;
            }
            return i;
        }

        public static bool ContainsSurrogateOrCombiningMark(string text, int startIndex)
        {
            if (String.IsNullOrEmpty(text) || startIndex >= text.Length) return false;
            int start = startIndex < 0 ? 0 : startIndex;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (Char.IsSurrogate(c) || c == '\u200D') return true;
                UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.NonSpacingMark
                    || cat == UnicodeCategory.SpacingCombiningMark
                    || cat == UnicodeCategory.EnclosingMark)
                    return true;
            }
            return false;
        }

        public static ReconcilePlan Plan(string typedText, string finalText, bool focusLost, bool targetStillValid, bool targetIsPassword)
        {
            return Plan(typedText, finalText, focusLost, targetStillValid, targetIsPassword, false);
        }

        public static ReconcilePlan Plan(string typedText, string finalText, bool focusLost, bool targetStillValid, bool targetIsPassword, bool inputDiverged)
        {
            ReconcilePlan plan = new ReconcilePlan();
            string typed = typedText ?? "";
            string final = finalText ?? "";

            if (typed.Length == 0 && !inputDiverged)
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
            if (inputDiverged)
            {
                if (final.Length == 0)
                {
                    plan.Action = ReconcileAction.EmptyLeftInPlace;
                    plan.OverlayMessage = EmptyLeftInPlaceMessage;
                }
                else
                {
                    plan.Action = ReconcileAction.DivergedClipboardOnly;
                    plan.ClipboardText = final;
                    plan.OverlayMessage = "Final text copied - Ctrl+Z to replace";
                }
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
                else if (final.Length == 0)
                {
                    plan.Action = ReconcileAction.EmptyLeftInPlace;
                    plan.OverlayMessage = EmptyLeftInPlaceMessage;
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

            // Never backspace over UTF-16 surrogates, combining marks, or ZWJ clusters (UTF-16 counts
            // can over-delete into preceding text), and cap replacement length to MaxDirectAppendChars.
            bool unsafeBackspaces = ContainsSurrogateOrCombiningMark(typed, prefix);
            if (backspaces <= MaxTailFixChars && !hasForbiddenChars && !unsafeBackspaces && remainder.Length <= MaxDirectAppendChars)
            {
                plan.Action = ReconcileAction.TailPatch;
                plan.Backspaces = backspaces;
                plan.TypeText = remainder;
                plan.OverlayMessage = final.Length == 0 ? "No text" : "Typed";
                return plan;
            }

            if (final.Length == 0)
            {
                plan.Action = ReconcileAction.EmptyLeftInPlace;
                plan.OverlayMessage = EmptyLeftInPlaceMessage;
                return plan;
            }

            // An early comma or capital must not strand the rest of the take on the clipboard: when the
            // words agree, keep the typed punctuation and only finish the tail.
            int typedEnd, finalEnd;
            if (AlignWords(typed, final, out typedEnd, out finalEnd) && !ContainsLineBreakOrTab(final.Substring(0, finalEnd)))
            {
                int tailBackspaces = typed.Length - typedEnd;
                string tail = final.Substring(finalEnd);
                bool typeable = !ContainsLineBreakOrTab(tail) && tail.Length <= MaxDirectAppendChars;
                if (tailBackspaces == 0)
                {
                    plan.Action = tail.Length == 0 ? ReconcileAction.ExactMatch
                        : typeable ? ReconcileAction.TailPatch : ReconcileAction.PasteRemainder;
                    if (plan.Action == ReconcileAction.TailPatch) plan.TypeText = tail;
                    else plan.PasteText = tail;
                    plan.OverlayMessage = "Typed";
                    return plan;
                }
                if (tailBackspaces <= MaxTailFixChars && typeable && !ContainsSurrogateOrCombiningMark(typed, typedEnd))
                {
                    plan.Action = ReconcileAction.TailPatch;
                    plan.Backspaces = tailBackspaces;
                    plan.TypeText = tail;
                    plan.OverlayMessage = "Typed";
                    return plan;
                }
            }

            plan.Action = ReconcileAction.DivergedClipboardOnly;
            plan.ClipboardText = final;
            plan.OverlayMessage = "Final text copied - Ctrl+Z to replace";
            return plan;
        }

        // Longest run of leading words that are equal apart from case and surrounding punctuation.
        // The ends point just past the last agreeing word, its punctuation included.
        internal static bool AlignWords(string typed, string final, out int typedEnd, out int finalEnd)
        {
            typedEnd = 0;
            finalEnd = 0;
            int t = 0, f = 0;
            while (true)
            {
                string typedWord = NextWord(typed, ref t), finalWord = NextWord(final, ref f);
                if (typedWord == null || finalWord == null
                    || !String.Equals(typedWord, finalWord, StringComparison.OrdinalIgnoreCase)) break;
                typedEnd = t;
                finalEnd = f;
            }
            if (typedEnd == 0) return false;
            // Typed "change" against a final "change.": the full stop still belongs to the tail.
            int typedStart = WordStart(typed, typedEnd), finalStart = WordStart(final, finalEnd);
            int typedLength = typedEnd - typedStart;
            if (typedEnd == typed.Length && typedLength < finalEnd - finalStart
                && String.CompareOrdinal(typed, typedStart, final, finalStart, typedLength) == 0)
                finalEnd = finalStart + typedLength;
            return true;
        }

        private static int WordStart(string text, int end)
        {
            while (end > 0 && !Char.IsWhiteSpace(text[end - 1])) end--;
            return end;
        }

        // The next whitespace-separated word without its outer punctuation, or null at the end.
        // Tokens that are only punctuation or symbols are returned as they are.
        private static string NextWord(string text, ref int index)
        {
            while (index < text.Length && Char.IsWhiteSpace(text[index])) index++;
            if (index >= text.Length) return null;
            int start = index;
            while (index < text.Length && !Char.IsWhiteSpace(text[index])) index++;
            int first = start, last = index;
            while (first < last && IsSentencePunctuation(text[first])) first++;
            while (last > first && IsSentencePunctuation(text[last - 1])) last--;
            return first < last ? text.Substring(first, last - first) : text.Substring(start, index - start);
        }

        private static bool IsSentencePunctuation(char c)
        {
            return c == '.' || c == ',' || c == '!' || c == '?' || c == ';' || c == ':' || c == '"'
                || c == '\u201C' || c == '\u201D' || c == '\u2026';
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

        // Strips CR, LF, Tab, ASCII control characters, and unpaired UTF-16 surrogates so
        // Enter, Tab, or half a surrogate pair is never injected.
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
                if (Char.IsHighSurrogate(c))
                {
                    if (i + 1 < text.Length && Char.IsLowSurrogate(text[i + 1]))
                    {
                        if (sb != null) { sb.Append(c); sb.Append(text[i + 1]); }
                        i++;
                        continue;
                    }
                    if (sb == null) { sb = new StringBuilder(text.Length); sb.Append(text, 0, i); }
                    continue;
                }
                if (Char.IsLowSurrogate(c))
                {
                    if (sb == null) { sb = new StringBuilder(text.Length); sb.Append(text, 0, i); }
                    continue;
                }
                if (sb != null) sb.Append(c);
            }
            return sb == null ? text : sb.ToString();
        }

        // Emits backspaces followed by sanitized Unicode events. Valid surrogate pairs are
        // emitted together (high+low in the same SendInput batch), never half.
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
                char c = clean[i];
                if (Char.IsHighSurrogate(c) && i + 1 < clean.Length && Char.IsLowSurrogate(clean[i + 1]))
                {
                    ushort hi = c;
                    ushort lo = clean[++i];
                    events[idx++] = new UnicodeKeyEvent(0, hi, true, false, AutoPaste.InjectedTag);
                    events[idx++] = new UnicodeKeyEvent(0, hi, true, true, AutoPaste.InjectedTag);
                    events[idx++] = new UnicodeKeyEvent(0, lo, true, false, AutoPaste.InjectedTag);
                    events[idx++] = new UnicodeKeyEvent(0, lo, true, true, AutoPaste.InjectedTag);
                }
                else
                {
                    ushort ch = c;
                    events[idx++] = new UnicodeKeyEvent(0, ch, true, false, AutoPaste.InjectedTag);
                    events[idx++] = new UnicodeKeyEvent(0, ch, true, true, AutoPaste.InjectedTag);
                }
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
            PasteTargetInfo info = AutoPaste.Inspect(hwnd);
            PasteDecision decision = AutoPaste.Decide(info);
            if (!LiveTypingGuard.CheckStart(hwnd, focus, info, decision, out reason)) return null;
            return new LiveTypingTarget(hwnd, focus, decision);
        }

        public static LiveSendResult CheckTargetLive(LiveTypingTarget target, bool requireNoModifiers, bool allowPasswordCache, out string reason)
        {
            if (target == null)
            {
                reason = "No live typing target.";
                return LiveSendResult.FocusLost;
            }
            IntPtr currentWindow = GetForegroundWindow();
            IntPtr currentFocus = AutoPaste.FocusOf(currentWindow);
            PasswordCheckResult passwordResult = currentWindow != IntPtr.Zero
                ? AutoPaste.CheckFocusPassword(currentWindow, currentFocus, allowPasswordCache)
                : PasswordCheckResult.NotPassword;
            bool modHeld = requireNoModifiers && IsModifierHeld();
            return LiveTypingGuard.CheckContinueResult(target.WindowHandle, target.FocusHandle, currentWindow, currentFocus,
                passwordResult, modHeld, out reason);
        }

        public static LiveSendResult TrySendGuarded(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache, out bool partialInsert, out string error)
        {
            partialInsert = false;
            LiveSendResult check = CheckTargetLive(target, true, allowPasswordCache, out error);
            if (check != LiveSendResult.Sent) return check;
            uint sentInputs;
            if (TrySendRaw(backspaces, text, out sentInputs, out error))
                return LiveSendResult.Sent;
            partialInsert = sentInputs > 0;
            return LiveSendResult.InputFailed;
        }

        public static bool TrySendRaw(int backspaces, string text, out string error)
        {
            uint ignored;
            return TrySendRaw(backspaces, text, out ignored, out error);
        }

        public static bool TrySendRaw(int backspaces, string text, out uint sentInputs, out string error)
        {
            error = null;
            sentInputs = 0;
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
                sentInputs = SendInput((uint)inputs.Length, inputs, InputStructSize);
                if (sentInputs == inputs.Length) return true;
                int lastError = Marshal.GetLastWin32Error();
                error = "SendInput inserted " + sentInputs + " of " + inputs.Length + " inputs (error " + lastError + ").";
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
