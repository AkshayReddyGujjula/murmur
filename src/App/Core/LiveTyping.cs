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
        public readonly string ProcessName;
        public readonly string ClassName;
        public readonly string EditorRuntimeId;

        public LiveTypingTarget(IntPtr windowHandle, IntPtr focusHandle, PasteDecision decision)
            : this(windowHandle, focusHandle, decision, null, null)
        {
        }

        public LiveTypingTarget(IntPtr windowHandle, IntPtr focusHandle, PasteDecision decision, string processName, string className)
            : this(windowHandle, focusHandle, decision, processName, className, null)
        {
        }

        public LiveTypingTarget(IntPtr windowHandle, IntPtr focusHandle, PasteDecision decision, string processName,
            string className, string editorRuntimeId)
        {
            WindowHandle = windowHandle;
            FocusHandle = focusHandle;
            Decision = decision;
            ProcessName = processName;
            ClassName = className;
            EditorRuntimeId = editorRuntimeId;
        }
    }

    public enum LiveSendResult
    {
        Sent,
        ModifierHeld,
        FocusLost,
        PasswordField,
        UiaTimeout,
        InputFailed,
        Aborted,
        TargetChanged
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
            if (result == LiveSendResult.ModifierHeld || result == LiveSendResult.UiaTimeout) // a slow app may answer yet
                return TailPatchProgress.WaitingForKeys;
            finished = true;
            return TailPatchProgress.Failed;
        }
    }

    // What UI Automation says about typing into the focused element. Unknown means no reliable
    // answer (slow provider, unverified element) and must not block on its own.
    public enum LiveTargetEditableState
    {
        Unknown = 0,
        Editable = 1,
        NotEditable = 2
    }

    // Reuses AutoPaste's delivery guards: no terminals, no password fields, no elevated or
    // unknown-integrity targets, and the exact same foreground window + focused control as at start.
    // Search and omnibox boxes (e.g. browser search bars) are allowed; Enter and Tab are never sent.
    public static class LiveTypingGuard
    {
        public static bool AttachesLeftForTyping(char c)
        {
            return UnicodeTextInjector.AttachesLeftForTyping(c);
        }

        // True only when the focused element is known to take text. isEditableKnown=false is the
        // Unknown state: callers refuse only when the answer is known and false.
        public static bool EvaluateEditable(UiaTextTailResult tail, string processName, string className, out bool isEditableKnown)
        {
            LiveTargetEditableState state = EvaluateEditable(tail, processName, className);
            isEditableKnown = state != LiveTargetEditableState.Unknown;
            return state == LiveTargetEditableState.Editable;
        }

        // Pure. Says nothing about password fields in the verified classes: those are refused by
        // CheckStart and CheckContinue, which must still run.
        public static LiveTargetEditableState EvaluateEditable(UiaTextTailResult tail, string processName, string className)
        {
            if (LiveTargetClassifier.IsVerifiedClass(processName, className)) return LiveTargetEditableState.Editable;
            if (tail.TimedOut || !tail.IdentityVerified) return LiveTargetEditableState.Unknown;
            if (tail.IsPassword) return LiveTargetEditableState.NotEditable;
            if (tail.IsEnabledKnown && !tail.IsEnabled) return LiveTargetEditableState.NotEditable;
            if (tail.ValuePatternPresent && tail.ValueIsReadOnly) return LiveTargetEditableState.NotEditable;
            if (tail.Supported || tail.TextPatternPresent || tail.ValuePatternPresent
                || tail.ControlTypeId == UiaPasswordCheck.ControlTypeEdit
                || tail.ControlTypeId == UiaPasswordCheck.ControlTypeDocument
                || tail.ControlTypeId == UiaPasswordCheck.ControlTypeComboBox)
                return LiveTargetEditableState.Editable;
            // A known control type with neither pattern: buttons, lists, panes, links and so on.
            return tail.ControlTypeId != 0 ? LiveTargetEditableState.NotEditable : LiveTargetEditableState.Unknown;
        }

        internal const string PasswordCheckTooSlow = "Live typing skipped: password check timed out.";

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
                reason = PasswordCheckTooSlow;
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
        internal const int RunDelayMs = 10;
        internal const int MaxWordDelayMs = 15;
        internal const int MaxRunChars = 32;
        public const int CatchUpRunChars = 96;

        internal static int WordDelayMs(int wordCount, int previewStrideMs)
        {
            int budgetMs = Math.Min(360, previewStrideMs / 2);
            return Math.Max(RunDelayMs, Math.Min(MaxWordDelayMs, budgetMs / Math.Max(1, wordCount - 1)));
        }

        internal static bool AttachesLeftForTyping(char c)
        {
            return UnicodeTextInjector.AttachesLeftForTyping(c);
        }

        internal static int RunLength(string text, int offset)
        {
            return RunLength(text, offset, MaxRunChars);
        }

        internal static int CatchUpRunLength(string text, int offset)
        {
            return RunLength(text, offset, CatchUpRunChars);
        }

        private static int RunLength(string text, int offset, int maxChars)
        {
            int length = Math.Min(maxChars, text.Length - offset);
            int end = offset + length;
            if (length > 0 && end < text.Length && Char.IsHighSurrogate(text[end - 1]) && Char.IsLowSurrogate(text[end]))
                length--;
            return length;
        }
    }

    public enum LivePauseState { Active = 0, PausedAway = 1, PendingTargetClickVerify = 2 }
    public enum LiveResumeAction { None = 0, Wait = 1, VerifyNow = 2, ResumeDirectly = 3 }

    public sealed class LivePauseResumeGate
    {
        public const long DefaultFocusSettleMs = 100;
        public const long EditSettleMs = 700;   // after the last key in the target: the user has finished editing
        public const long DefaultVerifyRetryMs = 200;
        public const long SlowVerifyRetryMs = 1500;
        public const int DefaultMaxVerifyAttempts = 8;
        private const long DifferentEditorRetryMs = 350;

        private long focusReturnedAtMs = -1;
        private long lastVerifyAttemptMs;
        private long verifyRetryDelayMs;
        private bool waitForFocusChange;
        private long settleMs = DefaultFocusSettleMs;

        public LivePauseState State { get; private set; }
        public bool IsPaused { get { return State != LivePauseState.Active; } }
        public long SafeForeignGeneration { get; private set; }
        public int VerifyAttempts { get; private set; }
        public bool RequiresPostReturnVerification { get; private set; }

        public void Reset(long initialForeignGeneration)
        {
            CompleteResume(initialForeignGeneration);
        }

        public void EnterPausedAway(bool requiresVerification)
        {
            State = LivePauseState.PausedAway;
            RequiresPostReturnVerification |= requiresVerification;
            ResetReturnTracking();
        }

        public void EnterPendingTargetClickVerify(bool afterKey = false)
        {
            EnterPausedAway(true);
            if (afterKey) settleMs = EditSettleMs;
            State = LivePauseState.PendingTargetClickVerify;
        }

        public void NoteFocusLeft()
        {
            if (!IsPaused) EnterPausedAway(false);
            else ResetReturnTracking();
        }

        // Use a monotonic clock. Only the caller can confirm that it is safe to resume.
        public LiveResumeAction EvaluateTick(long nowMs, bool targetForegroundAndFocused,
            bool modifierHeld, bool mouseButtonHeld, bool isTierA, bool editGoesOn = false)
        {
            if (!IsPaused)
            {
                if (!targetForegroundAndFocused) EnterPausedAway(isTierA);
                return LiveResumeAction.None;
            }
            RequiresPostReturnVerification |= isTierA;
            if (!targetForegroundAndFocused)
            {
                ResetReturnTracking();
                return LiveResumeAction.Wait;
            }
            if (modifierHeld || mouseButtonHeld)
            {
                focusReturnedAtMs = -1;
                return LiveResumeAction.Wait;
            }
            if (focusReturnedAtMs < 0) focusReturnedAtMs = nowMs;
            if (nowMs - focusReturnedAtMs < settleMs || editGoesOn) return LiveResumeAction.Wait;
            if (!RequiresPostReturnVerification) return LiveResumeAction.ResumeDirectly;
            if (waitForFocusChange || nowMs - lastVerifyAttemptMs < verifyRetryDelayMs)
                return LiveResumeAction.Wait;

            lastVerifyAttemptMs = nowMs;
            VerifyAttempts++;
            verifyRetryDelayMs = VerifyAttempts >= DefaultMaxVerifyAttempts ? SlowVerifyRetryMs : DefaultVerifyRetryMs;
            return LiveResumeAction.VerifyNow;
        }

        public void CompleteResume(long verifiedForeignGeneration)
        {
            State = LivePauseState.Active;
            SafeForeignGeneration = verifiedForeignGeneration;
            RequiresPostReturnVerification = false;
            settleMs = DefaultFocusSettleMs;
            ResetReturnTracking();
        }

        // Call after VerifyNow. A responsive editor mismatch has its own slow
        // retry interval. A new focus cycle or target click clears either wait.
        public void KeepPausedOnMismatch(bool waitForFocusChange)
        {
            State = LivePauseState.PausedAway;
            RequiresPostReturnVerification = true;
            this.waitForFocusChange = waitForFocusChange;
            VerifyAttempts = 0;
            verifyRetryDelayMs = DifferentEditorRetryMs;
        }

        public void OnVerifyDifferentEditorOrSelection(long nowMs)
        {
            KeepPausedOnMismatch(false);
            lastVerifyAttemptMs = nowMs;
        }

        public void OnVerifyTimedOutOrUnsupported()
        {
            // VerifyNow already consumed an attempt. Keep that count and retry delay.
            State = LivePauseState.PausedAway;
        }

        // The box has answered after all: no need to wait for the next retry.
        public void VerifySoon()
        {
            verifyRetryDelayMs = 0;
        }

        private void ResetReturnTracking()
        {
            focusReturnedAtMs = -1;
            lastVerifyAttemptMs = 0;
            verifyRetryDelayMs = 0;
            waitForFocusChange = false;
            VerifyAttempts = 0;
        }
    }

    // After the user edited what was typed live, everything said until then is finished ("sealed") and
    // theirs. The raw transcript goes on growing and changing, so the sealed part is found again in
    // every later hypothesis by its words, never by its length. Pure.
    internal static class LiveSeal
    {
        private const int AlignedWords = 32;
        private const int AddedCost = 18, MissingCost = 25, OtherCost = 20, RespelledCost = 10, LastWordGain = 15, MovedCost = 2;
        private const int MaxLooseWords = 4, MaxAddedWords = 4;

        // Where the sealed words end in raw, at a word boundary, or -1 when that cannot be told. All words
        // are aligned with the beginning of raw, and the end with the fewest added, missing and other words
        // wins, rather one where the last word is the same. It cannot be told when more than four words at
        // the end have no partner, or more than about half of the words would have changed. A place many
        // added words further on does not count: they would be lost without a word.
        // Between two words in doubt, rather lose one than bring a deleted one back. ratherRepeat is for
        // text nobody edited: then a last word that may be a new one is not skipped, and half a word
        // ("recog") is continued inside the whole one.
        internal static int FindEnd(string sealedText, string raw, bool ratherRepeat = false)
        {
            int sealedEnd, rawEnd;
            LiveTypingReconciler.AlignWordTokens(sealedText, raw, out sealedEnd, out rawEnd);
            rawEnd = SkipWords(raw, rawEnd, 0);
            string[] words = Words(sealedText.Substring(sealedEnd)), next = Words(raw.Substring(rawEnd));
            if (words.Length == 0) return rawEnd;
            if (next.Length == 0) return raw.Length;

            // cost[n]: the cheapest way to read the words so far as the first n of next. loose[n]: how many
            // of them have no partner at its end. Of a long rest only the last words are compared, starting
            // anywhere, but rather close to where they were.
            int first = Math.Max(0, words.Length - AlignedWords), count = Math.Min(next.Length, words.Length + Math.Max(MaxAddedWords, words.Length / 4));
            string[] bare = new string[count + 1];
            int[] cost = new int[count + 1], loose = new int[count + 1];
            for (int n = 0; n <= count; n++)
            {
                if (n > 0) bare[n] = Bare(next[n - 1]);
                cost[n] = first > 0 ? Math.Abs(n - first) * MovedCost : n * AddedCost;
            }
            int end = 0, best = 0;
            bool sameLast = false;
            for (int w = first; w < words.Length; w++)
            {
                string word = Bare(words[w]);
                int costBefore = cost[0], looseBefore = loose[0];
                best = cost[0] += MissingCost;
                loose[0]++;
                end = 0;
                sameLast = false;
                for (int n = 1; n <= count; n++)
                {
                    int change = word == bare[n] ? 0 : IsRespelled(word, bare[n]) ? RespelledCost : OtherCost;
                    int paired = costBefore + change, missing = cost[n] + MissingCost, added = cost[n - 1] + AddedCost;
                    int pairedLoose = change == 0 ? 0 : change == OtherCost ? looseBefore + 1 : looseBefore;
                    costBefore = cost[n];
                    looseBefore = loose[n];
                    cost[n] = Math.Min(paired, Math.Min(missing, added));
                    loose[n] = cost[n] == paired ? pairedLoose : cost[n] == missing ? loose[n] + 1 : loose[n - 1];
                    int total = cost[n] - (cost[n] == paired && change == 0 ? LastWordGain : 0);
                    if (total >= best) continue;
                    best = total;
                    end = n;
                    sameLast = cost[n] == paired && change != OtherCost;
                }
            }
            int known = Math.Min(Words(sealedText).Length, AlignedWords);
            if (loose[end] > MaxLooseWords || cost[end] > OtherCost * (known + 2) / 2) return -1;

            int at = SkipWords(raw, rawEnd, end);
            if (!ratherRepeat || end == 0) return at;
            string typed = words[words.Length - 1], now = next[end - 1];
            if (now.Length > typed.Length && now.StartsWith(typed, StringComparison.OrdinalIgnoreCase) && Char.IsLetterOrDigit(now[typed.Length])
                && Char.IsLetterOrDigit(typed[typed.Length - 1])) return at - now.Length + typed.Length;
            return sameLast ? at : SkipWords(raw, rawEnd, end - 1);
        }

        internal const int HoleWords = 6;
        private const int HoleEdgeWords = 3;

        // Whether final has a run of words before end, where typed is said to end, that typed simply passes over, so that
        // someone's words are lost. Other wording is none: what counts is how many more words final has between two
        // places where at least three words in a row are the same, or the beginning or the end. FindEnd does not look far
        // behind a hole: when many more of the typed words only come after end, that end is wrong.
        internal static bool HasHole(string typed, string final, int end)
        {
            int same, sameInAll;
            if (MostSkippedWords(typed, final.Substring(0, end), out same) >= HoleWords) return true;
            if (Words(final.Substring(end)).Length < HoleWords) return false;
            MostSkippedWords(typed, final, out sameInAll);
            return sameInAll - same >= HoleWords;
        }

        // sameWords: how many words both have, in order.
        internal static int MostSkippedWords(string typed, string final, out int sameWords)
        {
            string[] a = Words(typed), b = Words(final);
            int start = 0, aEnd = a.Length, bEnd = b.Length;
            while (start < aEnd && start < bEnd && Bare(a[start]) == Bare(b[start])) start++;
            while (aEnd > start && bEnd > start && Bare(a[aEnd - 1]) == Bare(b[bEnd - 1])) { aEnd--; bEnd--; }
            int rows = aEnd - start, columns = bEnd - start;
            for (int i = 0; i < a.Length; i++) a[i] = Bare(a[i]);
            for (int i = 0; i < b.Length; i++) b[i] = Bare(b[i]);

            // same[n]: the most words that the rest from i and n on can share, in order. passTyped: the way there
            // leaves out the word of typed.
            bool[][] passTyped = new bool[rows][];
            int[] same = new int[columns + 1];
            for (int i = rows - 1; i >= 0; i--)
            {
                bool[] pass = passTyped[i] = new bool[columns];
                for (int n = columns - 1, below = 0; n >= 0; n--)
                {
                    int old = same[n];
                    pass[n] = old >= same[n + 1];
                    same[n] = a[start + i] == b[start + n] ? below + 1 : Math.Max(old, same[n + 1]);
                    below = old;
                }
            }

            sameWords = a.Length - rows + same[0];

            int most = 0, skipped = 0, run = 0;
            for (int i = 0, n = 0; i < rows || n < columns;)
            {
                if (i < rows && n < columns && a[start + i] == b[start + n])
                {
                    if (++run == HoleEdgeWords) { most = Math.Max(most, skipped); skipped = 0; }
                    i++;
                    n++;
                    continue;
                }
                run = 0;
                if (n == columns || (i < rows && passTyped[i][n])) skipped -= SpokenWords(a[start + i++]);
                else if (HasLetterOrDigit(b[start + n++])) skipped++;
            }
            return Math.Max(most, skipped);
        }

        // "1,250" may be said in six words, "23" and "well-known" in two and "example.com" in three.
        private static int SpokenWords(string word)
        {
            int words = HasLetterOrDigit(word) && !Char.IsDigit(word[0]) ? 1 : 0;
            foreach (char c in word) words += Char.IsDigit(c) || c == '@' || c == '.' || c == '_' ? 2 : c == '-' || c == '/' ? 1 : 0;
            return words;
        }

        private static bool HasLetterOrDigit(string word)
        {
            foreach (char c in word)
                if (Char.IsLetterOrDigit(c)) return true;
            return false;
        }

        private static readonly char[] TellingChars = "0123456789'\u2019".ToCharArray();

        // The same word written differently, like "harbour" and "harbor" or "file" and "files". Never
        // "not" and "now", "can" and "can't" or two numbers.
        private static bool IsRespelled(string a, string b)
        {
            int shorter = Math.Min(a.Length, b.Length), longer = Math.Max(a.Length, b.Length), start = 0, end = 0;
            if (longer < 4) return false;
            while (start < shorter && a[start] == b[start]) start++;
            while (end < shorter - start && a[a.Length - 1 - end] == b[b.Length - 1 - end]) end++;
            return ((start == shorter && shorter > 2) || 2 * (start + end) > longer) && a.IndexOfAny(TellingChars) < 0 && b.IndexOfAny(TellingChars) < 0;
        }

        // The raw text behind everything typed so far: sealedText plus the words that typed came from.
        // Null when they cannot be found. clean is the live clean-up, which drops fillers and stutters,
        // so raw prefixes are tried until one cleans to the typed words.
        internal static string Extend(string sealedText, string raw, string typed, Func<string, string> clean)
        {
            int start = FindEnd(sealedText, raw);
            if (start < 0) return null;
            while (start < raw.Length && Char.IsWhiteSpace(raw[start])) start++;
            string rest = raw.Substring(start);
            if (String.IsNullOrWhiteSpace(rest)) return null;
            int estimate = FindEnd(typed, rest);
            int end = estimate < 0 ? rest.Length : SkipWords(rest, estimate, 8);
            for (int i = 0; i < 24 && end > 0; i++)
            {
                if (SameWords(typed, clean(rest.Substring(0, end)))) return raw.Substring(0, start + end);
                while (end > 0 && !Char.IsWhiteSpace(rest[end - 1])) end--;
                while (end > 0 && Char.IsWhiteSpace(rest[end - 1])) end--;
            }
            return estimate < 0 ? null : raw.Substring(0, start + estimate);
        }

        // How many characters of typed stand at the end of shown, when at least its last one is missing, or -1.
        // before is what stood there when typing began. All that shown holds must fit, and in one way only.
        internal static int ShownChars(string before, string typed, string shown)
        {
            string expected = PlainChars(before + typed);
            shown = PlainChars(shown);
            int found = -1;
            for (int n = typed.Length; n > 0; n--)
            {
                int end = before.Length + n, length = Math.Min(end, shown.Length);
                if ((length < 16 && end != shown.Length)
                    || String.CompareOrdinal(expected, end - length, shown, shown.Length - length, length) != 0) continue;
                if (found >= 0 || n == typed.Length) return -1;
                found = n;
            }
            return found;
        }

        // How far before the end of a box the text after the dictation begins, or -1 when it is not there. end is
        // the last text of the box. Other blank characters behind after do not count, unless the box ends exactly
        // with it: then the user has begun a new line there.
        internal static int CharsFromEnd(string end, string after)
        {
            end = PlainChars(end);
            after = PlainChars(after);
            string text = TrimBoxEnd(end), expected = TrimBoxEnd(after);
            if (text.Length > 0 && end.EndsWith(after, StringComparison.Ordinal)) return after.Length;
            return text.Length > 0 && text.EndsWith(expected, StringComparison.Ordinal) ? end.Length - text.Length + expected.Length : -1;
        }

        // How far behind the caret after begins (negative: before it). False unless it stands there exactly once.
        internal static bool FindOnce(string behind, string ahead, string after, out int offset)
        {
            string text = PlainChars(behind + ahead);
            after = PlainChars(after);
            int at = text.IndexOf(after, StringComparison.Ordinal);
            offset = at - behind.Length;
            return at >= 0 && text.IndexOf(after, at + 1, StringComparison.Ordinal) < 0;
        }

        // False when nothing stands before end or a sentence closes there: the next capital is then only the
        // one every transcript or sentence starts with.
        internal static bool IsInSentence(string raw, int end)
        {
            string before = raw.Substring(0, end).TrimEnd(' ', '"', '\u201D');
            return before.Length > 0 && ".!?\u2026".IndexOf(before[before.Length - 1]) < 0;
        }

        // An empty box is not an empty string everywhere: Chrome reports a line break, an object mark or the
        // first letter of its label.
        private static readonly char[] EmptyBoxChars = { ' ', '\r', '\n', '\t', '\u00A0', '\u200B', '\uFEFF', '\uFFFC' };

        internal static string TrimBox(string text)
        {
            return (text ?? "").Trim(EmptyBoxChars);
        }

        internal static string TrimBoxEnd(string text)
        {
            return (text ?? "").TrimEnd(EmptyBoxChars);
        }

        // What editors change on their own: spaces at a line end or next to the caret and, in Word, the quotes. Same length.
        internal static string PlainChars(string text)
        {
            return (text ?? "").Replace('\u00A0', ' ').Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u201C', '"').Replace('\u201D', '"');
        }

        // Whether text was edited from known rather than being another text: most edits leave a longer
        // run as it was, and a short rest must still begin like the original.
        internal static bool SharesText(string text, string known)
        {
            const int Run = 12;
            if (text.Length < Run) return text.Length > 0 && known.StartsWith(text, StringComparison.Ordinal);
            for (int i = 0; i + Run <= text.Length; i++)
                if (known.IndexOf(text.Substring(i, Run), StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        // Whether box, which the user edited, still ends with the sentence that known ends with: at most its last word
        // is another one, and two of its last three words are there.
        internal static bool EndsAlike(string box, string known)
        {
            string[] now = EndWords(box, 4), was = EndWords(known, 3);
            int n = now.Length, w = was.Length, same = 0;
            if (n < 2 || w < 2 || (now[n - 1] != was[w - 1] && now[n - 2] != was[w - 2])) return false;
            foreach (string word in was)
                if (Array.IndexOf(now, word) >= 0) same++;
            return same >= 2;
        }

        private static string[] EndWords(string text, int count)
        {
            string[] words = Words(text), end = new string[Math.Min(count, words.Length)];
            for (int i = 0; i < end.Length; i++) end[i] = Bare(PlainChars(words[words.Length - end.Length + i]).Trim('(', ')', '[', ']', '{', '}', '\''));
            return end;
        }

        private static bool SameWords(string a, string b)
        {
            int aEnd, bEnd;
            return LiveTypingReconciler.AlignWordTokens(a, b, out aEnd, out bEnd)
                && String.IsNullOrWhiteSpace(a.Substring(aEnd)) && String.IsNullOrWhiteSpace(b.Substring(bEnd));
        }

        private static int SkipWords(string text, int index, int count)
        {
            while (index > 0 && index < text.Length && !Char.IsWhiteSpace(text[index])) index++;
            for (; count > 0; count--)
            {
                int next = index;
                while (next < text.Length && Char.IsWhiteSpace(text[next])) next++;
                if (next == text.Length) break;
                while (next < text.Length && !Char.IsWhiteSpace(text[next])) next++;
                index = next;
            }
            return index;
        }

        internal static string[] Words(string text)
        {
            return text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        }

        internal static string Bare(string word)
        {
            return word.Trim('.', ',', '!', '?', ';', ':', '"', '\u2026').ToLowerInvariant();
        }
    }

    // Finds voice commands and Anywhere snippets in raw live text exactly as the final pass does, and
    // holds back trailing words that may still become one.
    public sealed class LiveTypingCommandGuard
    {
        private static readonly string[] CorrectionCues = { "sorry", "no wait", "wait no", "actually", "i mean" };

        private static readonly string[] TrailingFillers = { "um", "uh", "erm", "uhm", "er", "ah", "hmm" };
        private readonly List<string[]> phrases = new List<string[]>();
        private readonly VoiceCommandSet commands = VoiceCommandSet.Empty;
        private readonly bool holdTrailingFillers;
        private readonly bool holdMisheardName;
        private int maxPhraseWords;

        public LiveTypingCommandGuard(TextRules rules)
        {
            holdMisheardName = MisheardName.Create(rules) != null;
            holdTrailingFillers = rules != null && !rules.Verbatim && rules.RemoveFillers;
            if (rules == null || rules.Verbatim) return;
            commands = VoiceCommandSet.Build(rules.Bounded());
            List<VoiceCommandRule> voiceCommands = rules.ActiveVoiceCommands;
            if (voiceCommands != null)
            {
                for (int i = 0; i < voiceCommands.Count; i++)
                {
                    VoiceCommandRule rule = voiceCommands[i];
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
            if (rules.ActiveSelfCorrections)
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

        // Where the first command starts in raw text, or -1; see VoiceCommandSet.FindFirst.
        internal int FindCommand(string text, out int end, out bool closed)
        {
            return commands.FindFirst(text, out end, out closed);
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

        // Returns how many trailing items of rawWords are standalone filler words
        // ("um", "uh", "erm", ...) so committed-only typing can hold them back until the final
        // TextPipeline pass decides whether they are dropped. Disabled by Verbatim/RemoveFillers.
        public int TrailingFillerWordCount(IList<string> rawWords)
        {
            return holdTrailingFillers ? LiveTypingReconciler.TrailingFillerWordCount(rawWords) : 0;
        }

        // True when the last item of rawWords before the held ones may still turn out to be a misheard name.
        internal bool EndsWithOpenName(IList<string> rawWords, int held)
        {
            return holdMisheardName && rawWords.Count > held && MisheardName.IsOpen(rawWords[rawWords.Count - 1 - held]);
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

    public enum LiveTargetTier
    {
        TierA_Verified,
        TierB_Guarded,
        TierC_CommittedOnly
    }

    // Classifies a live typing target into how much speculative in-place editing is safe.
    public static class LiveTargetClassifier
    {
        public static Func<IntPtr, IntPtr, bool> TextPatternProbeOverride { get; set; }

        public static LiveTargetTier Classify(LiveTypingTarget target)
        {
            string editorRuntimeId;
            return Classify(target, out editorRuntimeId);
        }

        public static LiveTargetTier Classify(LiveTypingTarget target, out string editorRuntimeId)
        {
            UiaTextTailResult initialTail;
            return Classify(target, out editorRuntimeId, out initialTail);
        }

        // initialTail is the one UIA read made here, for LiveTypingGuard.EvaluateEditable. When no
        // read was made (IME open, terminal, refused route, test probe) it evaluates to Unknown.
        public static LiveTargetTier Classify(LiveTypingTarget target, out string editorRuntimeId, out UiaTextTailResult initialTail)
        {
            editorRuntimeId = "";
            initialTail = new UiaTextTailResult(false, false, "", false);
            if (target == null) return LiveTargetTier.TierC_CommittedOnly;
            string process = target.ProcessName;
            string cls = target.ClassName;
            if (String.IsNullOrEmpty(process) && String.IsNullOrEmpty(cls) && target.WindowHandle != IntPtr.Zero)
            {
                try
                {
                    PasteTargetInfo info = AutoPaste.Inspect(target.WindowHandle);
                    process = info.ProcessName;
                    cls = info.ClassName;
                }
                catch
                {
                }
            }
            bool ime = ImeState.IsComposing(target.FocusHandle != IntPtr.Zero ? target.FocusHandle : target.WindowHandle);
            bool uiaAvailable = false;
            bool heuristicDenied = IsHeuristicDeniedApp(process);
            if (!ime
                && (target.Decision == null
                    || (target.Decision.Route == PasteRoute.Inject && !target.Decision.IsTerminal)))
            {
                Func<IntPtr, IntPtr, bool> probe = TextPatternProbeOverride;
                if (probe != null)
                {
                    if (!heuristicDenied)
                    {
                        try { uiaAvailable = probe(target.WindowHandle, target.FocusHandle); }
                        catch { uiaAvailable = false; }
                    }
                }
                else
                {
                    UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(
                        target.WindowHandle, target.FocusHandle, 1, UiaPasswordCheck.DefaultTailTimeoutMilliseconds, false, true);
                    initialTail = tail;
                    bool tailReady = tail.Supported && !tail.TimedOut && !tail.IsPassword && tail.IdentityVerified;
                    if (tailReady) editorRuntimeId = tail.ElementRuntimeId;
                    uiaAvailable = tailReady && !heuristicDenied;
                }
            }
            return Classify(target.Decision, process, cls, ime, uiaAvailable);
        }

        public static LiveTargetTier ClassifyTarget(LiveTypingTarget target)
        {
            return Classify(target);
        }

        public static LiveTargetTier Classify(LiveTypingTarget target, string processName, string className,
            bool imeComposing, bool uiaTextPatternAvailable)
        {
            return Classify(target != null ? target.Decision : null, processName, className, imeComposing, uiaTextPatternAvailable);
        }

        public static LiveTargetTier Classify(string processName, string className, bool imeComposing, bool uiaTextPatternAvailable)
        {
            return Classify((PasteDecision)null, processName, className, imeComposing, uiaTextPatternAvailable);
        }

        public static LiveTargetTier Classify(PasteTargetInfo info, bool imeComposing, bool uiaTextPatternAvailable)
        {
            if (info == null) return Classify((PasteDecision)null, null, null, imeComposing, uiaTextPatternAvailable);
            if (info.PasswordCheckUnknown) return LiveTargetTier.TierC_CommittedOnly;
            PasteDecision decision = AutoPaste.Decide(info);
            return Classify(decision, info.ProcessName, info.ClassName, imeComposing, uiaTextPatternAvailable);
        }

        public static LiveTargetTier Classify(PasteDecision decision, string processName, string className,
            bool imeComposing, bool uiaTextPatternAvailable)
        {
            if (decision != null)
            {
                if (decision.IsTerminal || decision.Route != PasteRoute.Inject) return LiveTargetTier.TierC_CommittedOnly;
            }
            else if (AutoPaste.IsTerminal(processName, className))
            {
                return LiveTargetTier.TierC_CommittedOnly;
            }
            if (imeComposing || IsHeuristicDeniedApp(processName)) return LiveTargetTier.TierC_CommittedOnly;
            if (IsVerifiedClass(processName, className) || uiaTextPatternAvailable) return LiveTargetTier.TierA_Verified;
            return LiveTargetTier.TierB_Guarded;
        }

        // Classic edit controls, RichEdit (including RICHEDIT50W), and Notepad have predictable
        // caret/append behavior and never run autocomplete pickers.
        public static bool IsVerifiedClass(string processName, string className)
        {
            if (!String.IsNullOrEmpty(className))
            {
                if (String.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase)) return true;
                if (className.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase)) return true;
                if (String.Equals(className, "Notepad", StringComparison.OrdinalIgnoreCase)) return true;
            }
            string process = BaseProcessName(processName);
            return process == "notepad";
        }

        // Electron/desktop apps with heuristic auto-pair, mention or completion pickers.
        public static bool IsHeuristicDeniedApp(string processName)
        {
            string process = BaseProcessName(processName);
            return process == "code" || process == "code - insiders" || process == "cursor"
                || process == "windsurf" || process == "slack" || process == "discord"
                || process == "discordptb" || process == "discordcanary";
        }

        private static string BaseProcessName(string processName)
        {
            if (String.IsNullOrWhiteSpace(processName)) return "";
            string name = processName.Trim();
            try { name = System.IO.Path.GetFileName(name); }
            catch { }
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            return name.ToLowerInvariant();
        }
    }

    public enum LivePatchStopReason
    {
        None,
        NoOp,
        ForbiddenChars,
        UnsafeUnicode,
        ExceedsBudget,
        MissingVerification,
        DocumentDiverged
    }

    public struct LivePatchPlan
    {
        public int Backspaces;
        public string InsertText;
        public bool Diverged;
        public LivePatchStopReason StopReason;

        public LivePatchPlan(int backspaces, string insertText)
        {
            Backspaces = backspaces < 0 ? 0 : backspaces;
            InsertText = insertText ?? "";
            Diverged = false;
            StopReason = Backspaces == 0 && InsertText.Length == 0 ? LivePatchStopReason.NoOp : LivePatchStopReason.None;
        }

        public bool IsNoOp
        {
            get { return Backspaces == 0 && String.IsNullOrEmpty(InsertText); }
        }

        public bool NoOp
        {
            get { return IsNoOp; }
        }
    }

    // Pure state machine for two-zone speculative live typing: CommittedText is the stable
    // prefix and TypedText is everything currently in the target window. PlanUpdate computes
    // the minimal safe backspace/insert patch; RecordApplied advances state only after SendInput
    // actually succeeded.
    public sealed class LiveSpeculativePatcher
    {
        public const int VerifiedMaxBackspaces = 48;
        public const int GuardedMaxBackspaces = 16;
        public const int VerifiedMaxTentativeChars = 36;
        public const int GuardedMaxTentativeChars = 14;
        public const int VerifiedRecentCommittedChars = 24;
        public const int GuardedRecentCommittedChars = 0;
        private const string AntiTriggerChars = "([{\"'@#:";

        private string _committedText = "";
        public string CommittedText = "";
        public string TypedText = "";

        private bool hasPendingCommitted;
        private string pendingCommitted;
        private int lockedTypedLength;
        private int lockedDesiredLength;
        private int pendingLockedTypedLength;
        private int pendingLockedDesiredLength;

        public LiveSpeculativePatcher()
        {
        }

        public LiveSpeculativePatcher(string committedText, string typedText)
        {
            SetCommittedBoundary(committedText ?? "");
            TypedText = typedText ?? "";
        }

        private void SetCommittedBoundary(string value)
        {
            string next = value ?? "";
            _committedText = next;
            CommittedText = next;
        }

        private void SyncCommittedBoundaryFromField()
        {
            string field = CommittedText ?? "";
            if (!String.Equals(_committedText ?? "", field, StringComparison.Ordinal))
                _committedText = field;
        }

        public LivePatchPlan PlanUpdate(string desiredCommitted, string desiredTentative, LiveTargetTier tier, bool allowSpeculative, out bool diverged)
        {
            return PlanUpdate(desiredCommitted, desiredTentative, tier, allowSpeculative, out diverged, -1);
        }

        public LivePatchPlan PlanUpdate(string desiredCommitted, string desiredTentative, LiveTargetTier tier, bool allowSpeculative, out bool diverged, int verifiedTailChars = -1)
        {
            bool hasMore;
            return PlanUpdate(desiredCommitted, desiredTentative, tier, allowSpeculative, out diverged,
                verifiedTailChars, -1, out hasMore);
        }

        public LivePatchPlan PlanUpdate(string desiredCommitted, string desiredTentative, LiveTargetTier tier,
            bool allowSpeculative, out bool diverged, int verifiedTailChars, int maxInsertChars, out bool hasMore)
        {
            SyncCommittedBoundaryFromField();
            diverged = false;
            hasMore = false;
            hasPendingCommitted = false;
            pendingCommitted = null;

            string rawCommitted = desiredCommitted ?? "";
            string rawTentative = desiredTentative ?? "";
            bool speculative = allowSpeculative && tier != LiveTargetTier.TierC_CommittedOnly;
            if (LiveTypingReconciler.ContainsLineBreakOrTab(rawCommitted)
                || (speculative && LiveTypingReconciler.ContainsLineBreakOrTab(rawTentative)))
                return Stop(LivePatchStopReason.ForbiddenChars, out diverged);

            string typed = TypedText ?? "";
            string stableCommitted = UnicodeTextInjector.SanitizeForTyping(rawCommitted);
            string tentative = speculative ? UnicodeTextInjector.SanitizeForTyping(rawTentative) : "";
            // The caller formats the first send. Carry its caret space into later hypotheses
            // when the first tentative word becomes committed.
            if (typed.Length > 0 && typed[0] == ' ')
            {
                if (stableCommitted.Length > 0 && NeedsLeadingCaretSpace(stableCommitted))
                    stableCommitted = " " + stableCommitted;
                else if (stableCommitted.Length == 0 && NeedsLeadingCaretSpace(tentative))
                    tentative = " " + tentative;
            }

            int hardCap = tier == LiveTargetTier.TierA_Verified ? VerifiedMaxBackspaces : GuardedMaxBackspaces;
            if (speculative)
            {
                int maxTentative = tier == LiveTargetTier.TierA_Verified ? VerifiedMaxTentativeChars : GuardedMaxTentativeChars;
                string guess = tentative;
                tentative = TruncateTentativeAtWordBoundary(stableCommitted, tentative, maxTentative);
                if (tier == LiveTargetTier.TierB_Guarded) tentative = HoldBackAntiTriggerTentative(tentative);
                if (tentative.Length < guess.Length) HoldBackSentenceEnd(ref stableCommitted, ref tentative);
            }
            string desiredFull = JoinParts(stableCommitted, tentative);
            string committedState = _committedText ?? "";
            int typedPrefix = 0, desiredPrefix = 0;
            if (TryMapLockedPrefix(typed, desiredFull, out desiredPrefix)) typedPrefix = lockedTypedLength;
            int common = typedPrefix == 0 ? LiveTypingReconciler.CommonPrefixLength(typed, desiredFull)
                : LiveTypingReconciler.CommonPrefixLength(typed.Substring(typedPrefix), desiredFull.Substring(desiredPrefix));
            int typedKeep = typedPrefix + common;
            int desiredKeep = desiredPrefix + common;
            int backspaces = typed.Length - typedKeep;
            string insertText = desiredFull.Substring(desiredKeep);
            int nextLockedTypedLength = typedPrefix, nextLockedDesiredLength = desiredPrefix;

            if (!speculative)
            {
                if (backspaces > 0)
                    return Stop(LivePatchStopReason.DocumentDiverged, out diverged);
            }
            else if (backspaces > 0)
            {
                int provisionalTail = typed.StartsWith(committedState, StringComparison.Ordinal)
                    ? typed.Length - committedState.Length : 0;
                int recentCommitted = tier == LiveTargetTier.TierA_Verified ? VerifiedRecentCommittedChars : GuardedRecentCommittedChars;
                int allowedBackspaces = Math.Min(hardCap, provisionalTail + recentCommitted);
                if (tier == LiveTargetTier.TierA_Verified && verifiedTailChars >= 0)
                    allowedBackspaces = Math.Min(allowedBackspaces, verifiedTailChars);

                if (backspaces > allowedBackspaces)
                {
                    int alignedTypedEnd, alignedDesiredEnd;
                    if (!LiveTypingReconciler.AlignWords(typed, desiredFull, out alignedTypedEnd, out alignedDesiredEnd)
                        || alignedTypedEnd <= lockedTypedLength
                        || typed.Length - alignedTypedEnd > allowedBackspaces
                        || LiveTypingReconciler.ContainsSurrogateOrCombiningMark(typed, alignedTypedEnd))
                        return Stop(LivePatchStopReason.ExceedsBudget, out diverged);

                    typedKeep = nextLockedTypedLength = alignedTypedEnd;
                    desiredKeep = nextLockedDesiredLength = alignedDesiredEnd;
                    backspaces = typed.Length - typedKeep;
                    insertText = desiredFull.Substring(desiredKeep);
                }
                if (LiveTypingReconciler.ContainsSurrogateOrCombiningMark(typed, typedKeep))
                    return Stop(LivePatchStopReason.UnsafeUnicode, out diverged);
            }

            // Keep the committed boundary in actual editor coordinates after a spelling rebase.
            if (nextLockedTypedLength > 0)
            {
                stableCommitted = stableCommitted.Length >= nextLockedDesiredLength
                    ? typed.Substring(0, nextLockedTypedLength) + stableCommitted.Substring(nextLockedDesiredLength)
                    : "";
            }

            if (backspaces == 0 && insertText.Length == 0)
            {
                AdvanceCommittedOnNoOp(stableCommitted);
                return new LivePatchPlan(0, "");
            }
            // AlignWords can leave missing punctuation in the insertion. Once it is sent,
            // the lock must end at the full token boundary in both strings.
            if (nextLockedTypedLength > lockedTypedLength)
            {
                while (nextLockedDesiredLength < desiredFull.Length && !Char.IsWhiteSpace(desiredFull[nextLockedDesiredLength]))
                {
                    nextLockedTypedLength++;
                    nextLockedDesiredLength++;
                }
            }
            if (maxInsertChars > 0 && insertText.Length > maxInsertChars)
            {
                int lockInsertLength = nextLockedDesiredLength - desiredKeep;
                int length = Math.Min(insertText.Length, Math.Max(maxInsertChars, lockInsertLength));
                if (length < insertText.Length && Char.IsHighSurrogate(insertText[length - 1])
                    && Char.IsLowSurrogate(insertText[length]))
                    length += length <= 1 || length == lockInsertLength ? 1 : -1;
                hasMore = length < insertText.Length;
                insertText = insertText.Substring(0, length);
                int nextTypedLength = typedKeep + length;
                if (stableCommitted.Length > nextTypedLength)
                    stableCommitted = stableCommitted.Substring(0, nextTypedLength);
            }
            hasPendingCommitted = true;
            pendingCommitted = stableCommitted;
            pendingLockedTypedLength = nextLockedTypedLength;
            pendingLockedDesiredLength = nextLockedDesiredLength;
            return new LivePatchPlan(backspaces, insertText);
        }

        private bool TryMapLockedPrefix(string typed, string desired, out int mappedDesiredLength)
        {
            mappedDesiredLength = 0;
            if (lockedTypedLength == 0 || lockedTypedLength > typed.Length
                || (lockedTypedLength < typed.Length && !Char.IsWhiteSpace(typed[lockedTypedLength])))
                return false;

            string typedLocked = typed.Substring(0, lockedTypedLength);
            int typedEnd, desiredEnd;
            if (lockedDesiredLength <= desired.Length
                && (lockedDesiredLength == desired.Length || Char.IsWhiteSpace(desired[lockedDesiredLength]))
                && LiveTypingReconciler.AlignWordTokens(typedLocked, desired.Substring(0, lockedDesiredLength), out typedEnd, out desiredEnd)
                && typedEnd == lockedTypedLength && desiredEnd == lockedDesiredLength)
            {
                mappedDesiredLength = lockedDesiredLength;
                return true;
            }

            // A punctuation or compound edit can move the boundary without changing the
            // locked words. Align all those words again before using the new offset.
            if (!LiveTypingReconciler.AlignWordTokens(typedLocked, desired, out typedEnd, out desiredEnd)
                || typedEnd != lockedTypedLength)
                return false;
            mappedDesiredLength = desiredEnd;
            return true;
        }

        private static LivePatchPlan Stop(LivePatchStopReason reason, out bool diverged)
        {
            diverged = true;
            return new LivePatchPlan(0, "") { Diverged = true, StopReason = reason };
        }

        private static bool NeedsLeadingCaretSpace(string text)
        {
            return text.Length != 0 && !Char.IsWhiteSpace(text[0]) && !UnicodeTextInjector.AttachesLeftForTyping(text[0]);
        }

        public static string TruncateTentativeAtWordBoundary(string committed, string tentative, int maxTentativeChars)
        {
            string text = UnicodeTextInjector.SanitizeForTyping(tentative);
            if (text.Length == 0 || maxTentativeChars <= 0) return "";
            int separator = !String.IsNullOrEmpty(committed) && !Char.IsWhiteSpace(committed[committed.Length - 1])
                && NeedsLeadingCaretSpace(text) ? 1 : 0;
            int limit = maxTentativeChars - separator;
            if (text.Length <= limit) return text;

            int wordEnd = 0;
            while (wordEnd < text.Length && Char.IsWhiteSpace(text[wordEnd])) wordEnd++;
            while (wordEnd < text.Length && !Char.IsWhiteSpace(text[wordEnd])) wordEnd++;
            int hardCap = maxTentativeChars == GuardedMaxTentativeChars ? GuardedMaxBackspaces : VerifiedMaxBackspaces;
            if (wordEnd > limit) return wordEnd + separator <= hardCap ? text.Substring(0, wordEnd) : "";

            int end = limit;
            while (end > wordEnd && !Char.IsWhiteSpace(text[end])) end--;
            while (end > wordEnd && Char.IsWhiteSpace(text[end - 1])) end--;
            return text.Substring(0, end);
        }

        // A no-op plan sent zero SendInput events, so it cannot fail; advance the committed
        // boundary immediately while keeping it monotonic (never shrinks or rewrites a prefix).
        private void AdvanceCommittedOnNoOp(string stableCommitted)
        {
            string current = _committedText ?? "";
            string next = stableCommitted ?? "";
            if (next.Length <= current.Length) return;
            if (!next.StartsWith(current, StringComparison.Ordinal)) return;
            string typed = TypedText ?? "";
            if (!typed.StartsWith(next, StringComparison.Ordinal)) return;
            SetCommittedBoundary(next);
        }

        // The document holds only the first length characters of what was typed.
        internal void Truncate(int length)
        {
            if (TypedText.Length <= length) return;
            TypedText = TypedText.Substring(0, length);
            if (CommittedText.Length > length) SetCommittedBoundary(TypedText);
            if (lockedTypedLength > length) lockedTypedLength = lockedDesiredLength = 0;
        }

        // Applies exactly what SendInput sent: remove backspaces from the current typed tail
        // and append inserted text, updating CommittedText only once the send succeeded.
        public void RecordApplied(int backspaces, string inserted)
        {
            SyncCommittedBoundaryFromField();
            string current = TypedText ?? "";
            int remove = backspaces < 0 ? 0 : (backspaces > current.Length ? current.Length : backspaces);
            string insert = inserted ?? "";
            string next = current.Substring(0, current.Length - remove) + insert;
            TypedText = next;
            if (hasPendingCommitted)
            {
                string committed = pendingCommitted ?? "";
                ApplyCommittedAfterSend(next, committed);
                lockedTypedLength = pendingLockedTypedLength;
                lockedDesiredLength = pendingLockedDesiredLength;
                hasPendingCommitted = false;
                pendingCommitted = null;
            }
            else if (String.IsNullOrEmpty(_committedText) || !next.StartsWith(_committedText, StringComparison.Ordinal))
            {
                SetCommittedBoundary(next);
            }
        }

        private void ApplyCommittedAfterSend(string next, string committed)
        {
            string previous = _committedText ?? "";
            if (next.StartsWith(previous, StringComparison.Ordinal))
            {
                // The target still contains the previous committed prefix: never shrink it.
                if (committed.Length < previous.Length) return;
                if (committed.Length == previous.Length && !String.Equals(committed, previous, StringComparison.Ordinal))
                    return;
                SetCommittedBoundary(next.StartsWith(committed, StringComparison.Ordinal) ? committed : next);
                return;
            }
            SetCommittedBoundary(next.StartsWith(committed, StringComparison.Ordinal) ? committed : next);
        }

        public static string JoinParts(string committed, string tentative)
        {
            string c = committed ?? "";
            string t = tentative ?? "";
            if (t.Length == 0) return c;
            if (c.Length == 0) return t;
            return !Char.IsWhiteSpace(c[c.Length - 1]) && NeedsLeadingCaretSpace(t) ? c + " " + t : c + t;
        }

        // A stop at the end waits for the word after it, which decides about it.
        internal static void HoldBackSentenceEnd(ref string committed, ref string tentative)
        {
            tentative = WithoutSentenceEnd(tentative);
            if (tentative.Length == 0) committed = WithoutSentenceEnd(committed);
        }

        private static string WithoutSentenceEnd(string text)
        {
            return (text ?? "").TrimEnd('.', '!', '?', ';', '\u2026', ' ');
        }

        private static string HoldBackAntiTriggerTentative(string tentative)
        {
            if (String.IsNullOrEmpty(tentative)) return tentative;
            int end = tentative.Length;
            while (end > 0)
            {
                int tokenEnd = end;
                while (tokenEnd > 0 && Char.IsWhiteSpace(tentative[tokenEnd - 1])) tokenEnd--;
                if (tokenEnd == 0)
                {
                    end = 0;
                    break;
                }
                int tokenStart = tokenEnd;
                while (tokenStart > 0 && !Char.IsWhiteSpace(tentative[tokenStart - 1])) tokenStart--;
                if (!IsAntiTriggerStart(tentative[tokenStart])) break;
                end = tokenStart;
            }
            if (end == tentative.Length) return tentative;
            int trimmed = end;
            while (trimmed > 0 && (tentative[trimmed - 1] == ' ' || tentative[trimmed - 1] == '\t')) trimmed--;
            return tentative.Substring(0, trimmed);
        }

        private static bool IsAntiTriggerStart(char c)
        {
            return c != '\0' && AntiTriggerChars.IndexOf(c) >= 0;
        }
    }

    // What the user reads when a live-typed take does not simply end with its text in place.
    public static class LiveTypingMessages
    {
        public const string Done = "Typed";
        public const string MissingPartCopied = "Copied the missing part. Click at the end, then Ctrl+V";
        public const string WholeTextCopied = "Couldn't tell what is missing - copied the whole text";
        public const string LeftInPlace = "Typed text left in place - press Ctrl+Z to undo";
        public const string ClipboardChanged = "Clipboard changed - use Paste last for the missing part";
        public const string CopyFailed = "Couldn't copy - use Paste last for the missing part";
        public const string PasswordField = "Not pasted into a password field - use Paste last for the rest";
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
        public bool PreservedEarlierWording;
        public bool WholeText;             // DivergedClipboardOnly: ClipboardText is everything, not the missing part
    }

    // Pure reconciliation between what was typed live and the final TextPipeline output.
    public static class LiveTypingReconciler
    {
        public const int MaxTailFixChars = 24;
        public const int MaxDirectAppendChars = 64;
        public const int VerifiedMaxTailFixChars = 80;
        public const int VerifiedMaxDirectAppendChars = 160;
        private const int MinAnchorWords = 3;
        private const int MaxAnchorSkippedWords = 2;
        private const int MinAnchorDriftWords = 4;
        private static readonly string[] StandaloneFillers = { "um", "uh", "erm", "uhm", "er", "ah", "hmm" };

        // Counts trailing standalone filler words (ignoring outer punctuation and case) so
        // committed-only typing can defer them until TextPipeline decides whether to keep them.
        public static int TrailingFillerWordCount(IList<string> rawWords)
        {
            if (rawWords == null || rawWords.Count == 0) return 0;
            int count = 0;
            for (int i = rawWords.Count - 1; i >= 0; i--)
            {
                if (!IsStandaloneFillerWord(rawWords[i])) break;
                count++;
            }
            return count;
        }

        private static bool IsStandaloneFillerWord(string word)
        {
            if (String.IsNullOrEmpty(word)) return false;
            int start = 0, end = word.Length;
            while (start < end && (Char.IsWhiteSpace(word[start]) || Char.IsPunctuation(word[start]))) start++;
            while (end > start && (Char.IsWhiteSpace(word[end - 1]) || Char.IsPunctuation(word[end - 1]))) end--;
            if (start >= end) return false;
            string core = word.Substring(start, end - start);
            for (int i = 0; i < StandaloneFillers.Length; i++)
                if (String.Equals(core, StandaloneFillers[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Strict UIA tail verification: a tiny or empty tail is not proof that the caret sits
        // after our typed text, and a selection or mismatch means the target diverged.
        public static void VerifyUiaTail(string typedText, UiaTextTailResult tail, out bool verified, out bool diverged)
        {
            int verifiedChars;
            VerifyUiaTail(typedText, tail, out verified, out diverged, out verifiedChars);
        }

        public static void VerifyUiaTail(string typedText, UiaTextTailResult tail, out bool verified, out bool diverged, out int verifiedChars)
        {
            VerifyUiaTail(typedText, tail, null, out verified, out diverged, out verifiedChars);
        }

        public static void VerifyUiaTail(string typedText, UiaTextTailResult tail, string expectedRuntimeId,
            out bool verified, out bool diverged, out int verifiedChars)
        {
            verified = false;
            diverged = false;
            verifiedChars = 0;
            if (String.IsNullOrEmpty(typedText)) return;
            // Only an identity-verified logical editor read may authorize destructive edits;
            // unsupported, password, timed-out and unverified window-level tails are refused
            // without reporting divergence.
            if (tail.TimedOut || !tail.Supported || tail.IsPassword || !tail.IdentityVerified) return;
            if (!UiaPasswordCheck.EditorIdentityMatches(expectedRuntimeId, tail.ElementRuntimeId))
            {
                diverged = true;
                return;
            }
            if (tail.HasSelection)
            {
                diverged = true;
                return;
            }
            if (String.IsNullOrEmpty(tail.TailText))
            {
                diverged = true;
                return;
            }
            int minExpected = Math.Min(typedText.Length, 16);
            if (tail.TailText.Length < minExpected)
            {
                diverged = true;
                return;
            }
            int compareLen = Math.Min(typedText.Length, tail.TailText.Length);
            string expectedSuffix = typedText.Substring(typedText.Length - compareLen);
            if (LiveSeal.PlainChars(tail.TailText).EndsWith(LiveSeal.PlainChars(expectedSuffix), StringComparison.Ordinal))
            {
                verified = true;
                verifiedChars = tail.TailText.Length;
                diverged = false;
            }
            else
            {
                verified = false;
                verifiedChars = 0;
                diverged = true;
            }
        }

        public static void VerifyUiaTail(UiaTextTailResult tail, string typedText, out bool diverged, out int verifiedChars)
        {
            bool verified;
            VerifyUiaTail(typedText, tail, out verified, out diverged, out verifiedChars);
        }

        public static void VerifyUiaTail(string typedText, UiaTextTailResult tail, out bool diverged, out int verifiedChars)
        {
            bool verified;
            VerifyUiaTail(typedText, tail, out verified, out diverged, out verifiedChars);
        }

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
            return Plan(typedText, finalText, focusLost, targetStillValid, targetIsPassword, false, false);
        }

        public static ReconcilePlan Plan(string typedText, string finalText, bool focusLost, bool targetStillValid, bool targetIsPassword, bool inputDiverged)
        {
            return Plan(typedText, finalText, focusLost, targetStillValid, targetIsPassword, inputDiverged, false);
        }

        // tailVerifiedByUia widens the safe in-place patch window (80 backspaces, 160 appended
        // chars) when UIA caret/tail readback confirmed the caret is right after our typed text.
        public static ReconcilePlan Plan(string typedText, string finalText, bool focusLost, bool targetStillValid,
            bool targetIsPassword, bool inputDiverged, bool tailVerifiedByUia)
        {
            return Plan(typedText, finalText, focusLost, targetStillValid, targetIsPassword, inputDiverged,
                tailVerifiedByUia, -1);
        }

        // verifiedTailChars caps destructive backspaces to the exact number of trailing chars
        // UIA actually verified, even when tailVerifiedByUia widened the patch window.
        public static ReconcilePlan Plan(string typedText, string finalText, bool focusLost, bool targetStillValid,
            bool targetIsPassword, bool inputDiverged, bool tailVerifiedByUia, int verifiedTailChars)
        {
            int maxTailFixChars = tailVerifiedByUia ? VerifiedMaxTailFixChars : MaxTailFixChars;
            int maxDirectAppendChars = tailVerifiedByUia ? VerifiedMaxDirectAppendChars : MaxDirectAppendChars;
            if (tailVerifiedByUia && verifiedTailChars >= 0)
            {
                int verifiedCap = Math.Min(VerifiedMaxTailFixChars, verifiedTailChars);
                if (verifiedCap < maxTailFixChars) maxTailFixChars = verifiedCap;
            }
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
                    plan.OverlayMessage = LiveTypingMessages.LeftInPlace;
                }
                else OfferMissingPart(plan, typed, final);
                return plan;
            }

            int prefix = CommonPrefixLength(typed, final);
            int backspaces = typed.Length - prefix;
            string remainder = final.Substring(prefix);

            if (focusLost || !targetStillValid)
            {
                string missing = backspaces > 0 && final.Length > 0 ? MissingPart(typed, final) : null;
                if (missing != null)
                {
                    backspaces = 0;
                    remainder = missing;
                    plan.PreservedEarlierWording = true;
                }
                // Nobody is brought back, and nothing copied, for a lone full stop.
                if (backspaces == 0 && !HasWords(remainder))
                {
                    plan.Action = ReconcileAction.ExactMatch;
                    plan.OverlayMessage = LiveTypingMessages.Done;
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
                    plan.OverlayMessage = LiveTypingMessages.LeftInPlace;
                }
                else OfferMissingPart(plan, typed, final);
                return plan;
            }

            if (backspaces == 0 && remainder.Length == 0)
            {
                plan.Action = ReconcileAction.ExactMatch;
                plan.OverlayMessage = LiveTypingMessages.Done;
                return plan;
            }

            bool hasForbiddenChars = ContainsLineBreakOrTab(remainder);

            if (backspaces == 0)
            {
                if (!hasForbiddenChars && remainder.Length <= maxDirectAppendChars)
                {
                    plan.Action = ReconcileAction.TailPatch;
                    plan.Backspaces = 0;
                    plan.TypeText = remainder;
                    plan.OverlayMessage = LiveTypingMessages.Done;
                }
                else
                {
                    // Multi-line or long remainder: deliver via normal paste path (respects clipboard restore).
                    plan.Action = ReconcileAction.PasteRemainder;
                    plan.PasteText = remainder;
                    plan.OverlayMessage = LiveTypingMessages.Done;
                }
                return plan;
            }

            // Never backspace over UTF-16 surrogates, combining marks, or ZWJ clusters (UTF-16 counts
            // can over-delete into preceding text), and cap replacement length to MaxDirectAppendChars.
            bool unsafeBackspaces = ContainsSurrogateOrCombiningMark(typed, prefix);
            if (backspaces <= maxTailFixChars && !hasForbiddenChars && !unsafeBackspaces && remainder.Length <= maxDirectAppendChars)
            {
                plan.Action = ReconcileAction.TailPatch;
                plan.Backspaces = backspaces;
                plan.TypeText = remainder;
                plan.OverlayMessage = final.Length == 0 ? "No text" : LiveTypingMessages.Done;
                return plan;
            }

            if (final.Length == 0)
            {
                plan.Action = ReconcileAction.EmptyLeftInPlace;
                plan.OverlayMessage = LiveTypingMessages.LeftInPlace;
                return plan;
            }

            // An early comma or capital must not strand the rest of the take on the clipboard: when the
            // words agree, keep the typed punctuation and only finish the tail.
            int typedEnd, finalEnd;
            if (AlignWords(typed, final, out typedEnd, out finalEnd)
                && TryPlanTail(plan, typed, final, typedEnd, finalEnd, maxTailFixChars, maxDirectAppendChars))
                return plan;

            // A word the final pass heard differently early on must not strand the rest either: when
            // the last typed words are in the final text too, finish from there.
            int prefixTypedEnd, prefixFinalEnd;
            AlignWordTokens(typed, final, out prefixTypedEnd, out prefixFinalEnd);
            if (TryAlignSuffixAnchor(typed, final, prefixTypedEnd, prefixFinalEnd, maxTailFixChars, out typedEnd, out finalEnd)
                && TryPlanTail(plan, typed, final, typedEnd, finalEnd, maxTailFixChars, maxDirectAppendChars))
                return plan;

            return PlanAppend(typed, final, maxDirectAppendChars);
        }

        // What stays typed passes over words in its middle or at the start (a live decode that stalled, say), so the
        // text would not be complete behind it.
        internal static bool LeavesHole(ReconcilePlan plan, string typed, string final)
        {
            if (!plan.PreservedEarlierWording) return false;
            string rest = (plan.TypeText + plan.PasteText + plan.ClipboardText).TrimStart();
            return final.EndsWith(rest, StringComparison.Ordinal)
                && LiveSeal.HasHole(typed.Substring(0, typed.Length - plan.Backspaces), final, final.Length - rest.Length);
        }

        internal static void OfferWholeText(ReconcilePlan plan, string final)
        {
            plan.Action = ReconcileAction.DivergedClipboardOnly;
            plan.Backspaces = 0;
            plan.TypeText = plan.PasteText = "";
            plan.PreservedEarlierWording = false;
            plan.WholeText = true;
            plan.ClipboardText = final;
            plan.OverlayMessage = LiveTypingMessages.WholeTextCopied;
        }

        // What was typed stays as it is, and only what is missing after it goes in. Never a backspace.
        internal static ReconcilePlan PlanAppend(string typed, string final, int maxDirectAppendChars = MaxDirectAppendChars)
        {
            ReconcilePlan plan = new ReconcilePlan();
            string missing = MissingPart(typed, final);
            if (missing == null)
            {
                OfferMissingPart(plan, typed, final);
                return plan;
            }
            plan.PreservedEarlierWording = true;
            plan.OverlayMessage = LiveTypingMessages.Done;
            plan.Action = missing.Length == 0 ? ReconcileAction.ExactMatch
                : missing.Length <= maxDirectAppendChars && !ContainsLineBreakOrTab(missing) ? ReconcileAction.TailPatch : ReconcileAction.PasteRemainder;
            if (plan.Action == ReconcileAction.TailPatch) plan.TypeText = missing;
            else plan.PasteText = missing;
            return plan;
        }

        // The caret is not known to follow the typed text, so the user places the rest: only what is
        // missing, nothing at all when nothing is, and the whole text only when that cannot be told.
        private static void OfferMissingPart(ReconcilePlan plan, string typed, string final)
        {
            string missing = MissingPart(typed, final);
            plan.PreservedEarlierWording = missing != null;
            if (missing != null && !HasWords(missing))
            {
                plan.Action = ReconcileAction.ExactMatch;
                plan.OverlayMessage = LiveTypingMessages.Done;
                return;
            }
            plan.Action = ReconcileAction.DivergedClipboardOnly;
            plan.WholeText = missing == null;
            plan.ClipboardText = missing ?? final;
            plan.OverlayMessage = plan.WholeText ? LiveTypingMessages.WholeTextCopied : LiveTypingMessages.MissingPartCopied;
        }

        // What has to follow the typed text to complete final, with the space that belongs before it, or
        // null when that cannot be told. An earlier wording that differs stays as typed.
        internal static string MissingPart(string typed, string final)
        {
            if (String.IsNullOrWhiteSpace(typed)) return final;
            if (final.StartsWith(typed, StringComparison.Ordinal)) return final.Substring(typed.Length);
            int cut = LiveSeal.FindEnd(typed, final, true);
            if (cut < 0) return null;
            if (cut == 0) return WithLeadingSpace(final);
            string words = typed.TrimEnd();
            if (LiveSeal.Bare(words.Substring(WordStart(words, words.Length))) == LiveSeal.Bare(final.Substring(WordStart(final, cut), cut - WordStart(final, cut))))
                cut = LeaveMissingPunctuation(words, final, words.Length, cut);
            return final.Substring(cut);
        }

        internal static string WithLeadingSpace(string text)
        {
            return text.Length == 0 || Char.IsWhiteSpace(text[0]) || UnicodeTextInjector.AttachesLeftForTyping(text[0]) ? text : " " + text;
        }

        // False for a lone full stop: not worth a trip to the clipboard.
        internal static bool HasWords(string text)
        {
            foreach (char c in text ?? "")
                if (!Char.IsWhiteSpace(c) && !IsSentencePunctuation(c)) return true;
            return false;
        }

        // Keeps typed[0..typedEnd) as it stands and plans the rest of the final text after it.
        // Leaves the plan untouched when that cannot be done safely.
        private static bool TryPlanTail(ReconcilePlan plan, string typed, string final, int typedEnd, int finalEnd,
            int maxTailFixChars, int maxDirectAppendChars)
        {
            if (ContainsLineBreakOrTab(final.Substring(0, finalEnd))) return false;
            int tailBackspaces = typed.Length - typedEnd;
            string tail = final.Substring(finalEnd);
            bool typeable = !ContainsLineBreakOrTab(tail) && tail.Length <= maxDirectAppendChars;
            if (tailBackspaces == 0)
            {
                plan.Action = tail.Length == 0 ? ReconcileAction.ExactMatch
                    : typeable ? ReconcileAction.TailPatch : ReconcileAction.PasteRemainder;
                if (plan.Action == ReconcileAction.TailPatch) plan.TypeText = tail;
                else plan.PasteText = tail;
            }
            else
            {
                if (tailBackspaces > maxTailFixChars || !typeable || ContainsSurrogateOrCombiningMark(typed, typedEnd)) return false;
                plan.Action = ReconcileAction.TailPatch;
                plan.Backspaces = tailBackspaces;
                plan.TypeText = tail;
            }
            plan.PreservedEarlierWording = PrefixesDiffer(typed, final, typedEnd, finalEnd);
            plan.OverlayMessage = LiveTypingMessages.Done;
            return true;
        }

        private static bool PrefixesDiffer(string typed, string final, int typedEnd, int finalEnd)
        {
            return typedEnd != finalEnd || String.CompareOrdinal(typed, 0, final, 0, typedEnd) != 0;
        }

        internal static bool AlignWords(string typed, string final, out int typedEnd, out int finalEnd)
        {
            if (!AlignWordTokens(typed, final, out typedEnd, out finalEnd)) return false;
            finalEnd = LeaveMissingPunctuation(typed, final, typedEnd, finalEnd);
            return true;
        }

        // Typed "change" against a final "change.": the full stop still belongs to the tail.
        private static int LeaveMissingPunctuation(string typed, string final, int typedEnd, int finalEnd)
        {
            if (typedEnd != typed.Length || IsSentencePunctuation(typed[typedEnd - 1])) return finalEnd;
            int finalStart = WordStart(final, finalEnd);
            while (finalEnd > finalStart && UnicodeTextInjector.AttachesLeftForTyping(final[finalEnd - 1])
                && IsSentencePunctuation(final[finalEnd - 1]))
                finalEnd--;
            return finalEnd;
        }

        private struct WordSpan
        {
            public string Word;
            public int Start;
            public int End;
        }

        private static List<WordSpan> WordSpans(string text)
        {
            List<WordSpan> spans = new List<WordSpan>();
            int index = 0;
            while (true)
            {
                while (index < text.Length && Char.IsWhiteSpace(text[index])) index++;
                int start = index;
                string word = NextWord(text, ref index);
                if (word == null) return spans;
                spans.Add(new WordSpan { Word = word, Start = start, End = index });
            }
        }

        private static bool HasLetterOrDigit(string word)
        {
            for (int i = 0; i < word.Length; i++)
                if (Char.IsLetterOrDigit(word[i])) return true;
            return false;
        }

        private static int CountEndingBy(List<WordSpan> spans, int end)
        {
            int count = 0;
            while (count < spans.Count && spans[count].End <= end) count++;
            return count;
        }

        // Finds where the end of the typed text sits in the final text when an earlier word differs:
        // at least three matching words in a row, ending at the last typed word or up to two
        // words (and maxTailFixChars) before it. minTypedEnd/minFinalEnd end the prefix that
        // already aligned; no matched word may lie inside it.
        //
        // A phrase can occur more than once. The longest match wins, then the one with the fewest
        // words after it, then the one closest to where the typed words should be, then the rightmost. A place too many words off is never used:
        // anchoring there would silently drop or repeat what was said in between.
        internal static bool TryAlignSuffixAnchor(string typed, string final, int minTypedEnd, int minFinalEnd,
            int maxTailFixChars, out int typedEnd, out int finalEnd)
        {
            typedEnd = 0;
            finalEnd = 0;
            List<WordSpan> typedWords = WordSpans(typed), finalWords = WordSpans(final);
            int typedFirst = CountEndingBy(typedWords, minTypedEnd), finalFirst = CountEndingBy(finalWords, minFinalEnd);
            int bestTyped = -1, bestFinal = -1, bestWords = 0, bestDrift = 0;
            for (int skipped = 0; skipped <= MaxAnchorSkippedWords; skipped++)
            {
                int t = typedWords.Count - 1 - skipped;
                if (t - typedFirst + 1 < MinAnchorWords) break;
                int expected = finalFirst + t - typedFirst;
                int maxDrift = Math.Max(MinAnchorDriftWords, (t - typedFirst + 1) / 4);
                for (int f = finalWords.Count - 1; f >= finalFirst; f--)
                {
                    int drift = Math.Abs(f - expected);
                    if (drift > maxDrift) continue;
                    int words = 0;
                    for (int n = 0; t - n >= typedFirst && f - n >= finalFirst
                        && WordsEqual(typedWords[t - n].Word, finalWords[f - n].Word); n++)
                        if (HasLetterOrDigit(typedWords[t - n].Word)) words++;
                    if (words < MinAnchorWords || words < bestWords
                        || (words == bestWords && (t != bestTyped || drift >= bestDrift))) continue;
                    bestTyped = t;
                    bestFinal = f;
                    bestWords = words;
                    bestDrift = drift;
                }
            }
            // Checked last: a shorter match that needs fewer backspaces would be the wrong place.
            if (bestTyped < 0 || typed.Length - typedWords[bestTyped].End > maxTailFixChars) return false;
            typedEnd = typedWords[bestTyped].End;
            finalEnd = LeaveMissingPunctuation(typed, final, typedEnd, finalWords[bestFinal].End);
            return true;
        }

        // The ends are full token boundaries, so a later update can validate a locked prefix.
        internal static bool AlignWordTokens(string typed, string final, out int typedEnd, out int finalEnd)
        {
            typedEnd = 0;
            finalEnd = 0;
            int t = 0, f = 0;
            while (true)
            {
                string typedWord = NextWord(typed, ref t), finalWord = NextWord(final, ref f);
                if (typedWord == null || finalWord == null) break;
                if (!String.Equals(typedWord, finalWord, StringComparison.OrdinalIgnoreCase))
                {
                    int next = f;
                    if (IsEquivalentCompound(typedWord, finalWord, NextWord(final, ref next)))
                        f = next;
                    else
                    {
                        next = t;
                        if (!IsEquivalentCompound(finalWord, typedWord, NextWord(typed, ref next))) break;
                        t = next;
                    }
                }
                typedEnd = t;
                finalEnd = f;
            }
            return typedEnd != 0;
        }

        private static bool IsEquivalentCompound(string single, string first, string second)
        {
            if (second == null) return false;
            switch (single.ToLowerInvariant())
            {
                case "alright": return WordsEqual(first, "all") && WordsEqual(second, "right");
                case "anymore": return WordsEqual(first, "any") && WordsEqual(second, "more");
                case "everyday": return WordsEqual(first, "every") && WordsEqual(second, "day");
                case "sometime": return WordsEqual(first, "some") && WordsEqual(second, "time");
            }
            int hyphen = single.IndexOf('-');
            if (hyphen != first.Length || !IsCompoundPart(first) || !IsCompoundPart(second))
                return false;
            return WordsEqual(single, first + "-" + second);
        }

        private static bool IsCompoundPart(string word)
        {
            if (WordsEqual(word, "no") || WordsEqual(word, "not") || WordsEqual(word, "never") || WordsEqual(word, "non"))
                return false;
            for (int i = 0; i < word.Length; i++)
                if (!Char.IsLetter(word[i])) return false;
            return true;
        }

        private static bool WordsEqual(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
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
            // Retain leading operators and decimal points, such as !enabled and .5.
            while (first < last && (text[first] == '"' || text[first] == '\u201C' || text[first] == '\u201D')) first++;
            while (last > first && IsSentencePunctuation(text[last - 1])) last--;
            return first < last ? text.Substring(first, last - first) : text.Substring(start, index - start);
        }

        private static bool IsSentencePunctuation(char c)
        {
            return c == '.' || c == ',' || c == '!' || c == '?' || c == ';' || c == ':' || c == '"'
                || c == '\u201C' || c == '\u201D' || c == '\u2026';
        }

        public static bool ContainsLineBreakOrTab(string text)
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
        private const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, VK_MBUTTON = 0x04;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_MENU = 0x12;
        private const ushort VK_LWIN = 0x5B;
        private const ushort VK_RWIN = 0x5C;
        private const int KEY_DOWN_MASK = 0x8000;
        private static readonly int InputStructSize = Marshal.SizeOf(typeof(INPUT));

        // Test seams: when non-null, replace the native foreground/focus queries and
        // SendInput so tests can simulate target switches and sends offline.
        internal static Func<IntPtr> ForegroundWindowOverride { get; set; }
        internal static Func<IntPtr, IntPtr> FocusOfOverride { get; set; }
        internal static Func<int, uint> SendInputOverride { get; set; }

        // How many events the last SendInput took, for AfterPartialSend. UI thread only.
        internal static int LastSentInputs { get; set; }

        // What the document holds when only the first inputs of a patch went in: two events per key, the
        // backspaces first. A key that only went down has typed its character.
        internal static string AfterPartialSend(string typed, int backspaces, string text, int inputs)
        {
            string clean = SanitizeForTyping(text);
            int keys = (inputs + 1) / 2, removed = Math.Min(keys, Math.Min(backspaces, typed.Length));
            string kept = WithoutHalfPair(typed.Substring(0, typed.Length - removed));
            return WithoutHalfPair(kept + clean.Substring(0, Math.Min(clean.Length, Math.Max(0, keys - backspaces))));
        }

        // Half an emoji shows nothing in the document.
        private static string WithoutHalfPair(string text)
        {
            return text.Length > 0 && Char.IsHighSurrogate(text[text.Length - 1]) ? text.Substring(0, text.Length - 1) : text;
        }
        internal static Func<bool> MouseButtonHeldOverride { get; set; }
        internal static Func<bool> ModifierHeldOverride { get; set; }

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

        // Punctuation that attaches to the preceding word without an inserted space.
        public static bool AttachesLeftForTyping(char c)
        {
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':'
                || c == ')' || c == ']' || c == '}' || c == '\u2026';
        }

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
            Func<bool> probe = ModifierHeldOverride;
            if (probe != null) return probe();
            return (GetAsyncKeyState(VK_CONTROL) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_MENU) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_SHIFT) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_LWIN) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_RWIN) & KEY_DOWN_MASK) != 0;
        }

        public static bool IsMouseButtonHeld()
        {
            Func<bool> probe = MouseButtonHeldOverride;
            if (probe != null) return probe();
            return (GetAsyncKeyState(VK_LBUTTON) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_RBUTTON) & KEY_DOWN_MASK) != 0
                || (GetAsyncKeyState(VK_MBUTTON) & KEY_DOWN_MASK) != 0;
        }

        public static LiveTypingTarget CaptureAndCheck(out string reason)
        {
            IntPtr hwnd = GetForegroundWindow();
            IntPtr focus = AutoPaste.FocusOf(hwnd);
            return InspectTarget(hwnd, focus, out reason);
        }

        public static LiveTypingTarget InspectTarget(IntPtr hwnd, IntPtr focus, out string reason, bool allowPasswordCache = false)
        {
            PasteTargetInfo info = AutoPaste.Inspect(hwnd, allowPasswordCache);
            PasteDecision decision = AutoPaste.Decide(info);
            if (!LiveTypingGuard.CheckStart(hwnd, focus, info, decision, out reason)) return null;
            return new LiveTypingTarget(hwnd, focus, decision, info.ProcessName, info.ClassName);
        }

        private static IntPtr QueryForegroundWindow()
        {
            Func<IntPtr> probe = ForegroundWindowOverride;
            if (probe != null)
            {
                try { return probe(); }
                catch { return IntPtr.Zero; }
            }
            return GetForegroundWindow();
        }

        private static IntPtr QueryFocusOf(IntPtr window)
        {
            Func<IntPtr, IntPtr> probe = FocusOfOverride;
            if (probe != null)
            {
                try { return probe(window); }
                catch { return IntPtr.Zero; }
            }
            return AutoPaste.FocusOf(window);
        }

        // Pre-SendInput re-check: the foreground window and focused control must still be
        // the exact target captured before any UIA wait, otherwise abort without input.
        private static bool TargetStillFocused(LiveTypingTarget target)
        {
            if (target == null) return true;
            try
            {
                IntPtr foreground = ForegroundWindowOverride != null
                    ? QueryForegroundWindow()
                    : AutoPaste.CaptureTarget().WindowHandle;
                if (foreground != target.WindowHandle) return false;
                return QueryFocusOf(target.WindowHandle) == target.FocusHandle;
            }
            catch
            {
                return false;
            }
        }

        public static LiveSendResult CheckTargetLive(LiveTypingTarget target, bool requireNoModifiers, bool allowPasswordCache, out string reason)
        {
            int cacheWindowMs = allowPasswordCache ? UiaPasswordCheck.TakeBurstCacheMilliseconds : UiaPasswordCheck.LiveBurstCacheMilliseconds;
            return CheckTargetLive(target, requireNoModifiers, allowPasswordCache, cacheWindowMs, out reason);
        }

        public static LiveSendResult CheckTargetLive(LiveTypingTarget target, bool requireNoModifiers, bool allowPasswordCache, int passwordCacheWindowMs, out string reason)
        {
            if (target == null)
            {
                reason = "No live typing target.";
                return LiveSendResult.FocusLost;
            }
            IntPtr currentWindow = QueryForegroundWindow();
            IntPtr currentFocus = QueryFocusOf(currentWindow);
            PasswordCheckResult passwordResult = currentWindow != IntPtr.Zero
                ? AutoPaste.CheckFocusPassword(currentWindow, currentFocus, allowPasswordCache, UiaPasswordCheck.DefaultTimeoutMilliseconds, passwordCacheWindowMs)
                : PasswordCheckResult.NotPassword;
            bool modHeld = requireNoModifiers && IsModifierHeld();
            return LiveTypingGuard.CheckContinueResult(target.WindowHandle, target.FocusHandle, currentWindow, currentFocus,
                passwordResult, modHeld, out reason);
        }

        public static LiveSendResult TrySendGuarded(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache, out bool partialInsert, out string error)
        {
            return TrySendGuarded(target, backspaces, text, allowPasswordCache, out partialInsert, out error, null);
        }

        public static LiveSendResult TrySendGuarded(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache, out bool partialInsert, out string error, Func<bool> shouldAbort)
        {
            partialInsert = false;
            LiveSendResult check = CheckTargetLive(target, true, allowPasswordCache, out error);
            if (check != LiveSendResult.Sent) return check;
            // Re-check immediately after the UIA wait: a foreground or focus switch while
            // CheckTargetLive waited must abort before a single backspace or character is sent.
            if (!TargetStillFocused(target))
            {
                error = "Live input aborted: target window or focus changed.";
                return LiveSendResult.TargetChanged;
            }
            bool targetChanged = false;
            Func<bool> abortCheck = delegate
            {
                if (!TargetStillFocused(target))
                {
                    targetChanged = true;
                    return true;
                }
                if (shouldAbort == null) return false;
                try { return shouldAbort(); }
                catch { return true; }
            };
            uint sentInputs;
            bool aborted;
            if (TrySendRawCore(backspaces, text, abortCheck, out sentInputs, out error, out aborted, target.FocusHandle))
                return LiveSendResult.Sent;
            if (targetChanged)
            {
                partialInsert = false;
                error = "Live input aborted: target window or focus changed.";
                return LiveSendResult.TargetChanged;
            }
            if (aborted)
            {
                partialInsert = false;
                return LiveSendResult.Aborted;
            }
            partialInsert = sentInputs > 0;
            return LiveSendResult.InputFailed;
        }

        public static LiveSendResult SendPatch(LiveTypingTarget target, int backspaces, string text, Func<bool> shouldAbort = null)
        {
            bool partialInsert;
            string error;
            return SendPatch(target, backspaces, text, false, out partialInsert, out error, shouldAbort);
        }

        public static LiveSendResult SendPatch(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache, Func<bool> shouldAbort = null)
        {
            bool partialInsert;
            string error;
            return SendPatch(target, backspaces, text, allowPasswordCache, out partialInsert, out error, shouldAbort);
        }

        public static LiveSendResult SendPatch(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache,
            out bool partialInsert, out string error, Func<bool> shouldAbort = null)
        {
            return TrySendGuarded(target, backspaces, text, allowPasswordCache, out partialInsert, out error, shouldAbort);
        }

        public static LiveSendResult SendPatch(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache,
            Func<bool> shouldAbort, out bool partialInsert, out string error)
        {
            return TrySendGuarded(target, backspaces, text, allowPasswordCache, out partialInsert, out error, shouldAbort);
        }

        public static LiveSendResult SendText(LiveTypingTarget target, string text, Func<bool> shouldAbort = null)
        {
            return SendPatch(target, 0, text, false, shouldAbort);
        }

        public static LiveSendResult SendText(LiveTypingTarget target, string text, bool allowPasswordCache, Func<bool> shouldAbort = null)
        {
            return SendPatch(target, 0, text, allowPasswordCache, shouldAbort);
        }

        public static LiveSendResult SendText(LiveTypingTarget target, string text, bool allowPasswordCache,
            out bool partialInsert, out string error, Func<bool> shouldAbort = null)
        {
            return SendPatch(target, 0, text, allowPasswordCache, out partialInsert, out error, shouldAbort);
        }

        public static LiveSendResult SendText(LiveTypingTarget target, string text, bool allowPasswordCache,
            Func<bool> shouldAbort, out bool partialInsert, out string error)
        {
            return SendPatch(target, 0, text, allowPasswordCache, shouldAbort, out partialInsert, out error);
        }

        public static bool SendPatch(int backspaces, string text, Func<bool> shouldAbort = null)
        {
            string error;
            return SendPatch(backspaces, text, shouldAbort, out error);
        }

        public static bool SendPatch(int backspaces, string text, Func<bool> shouldAbort, out string error)
        {
            uint sentInputs;
            bool aborted;
            bool sent = TrySendRawCore(backspaces, text, shouldAbort, out sentInputs, out error, out aborted);
            return sent && !aborted;
        }

        public static bool SendText(string text, Func<bool> shouldAbort = null)
        {
            return SendPatch(0, text, shouldAbort);
        }

        public static bool SendText(string text, Func<bool> shouldAbort, out string error)
        {
            return SendPatch(0, text, shouldAbort, out error);
        }

        public static bool TrySendRaw(int backspaces, string text, out string error)
        {
            uint ignored;
            return TrySendRaw(backspaces, text, out ignored, out error);
        }

        public static bool TrySendRaw(int backspaces, string text, out uint sentInputs, out string error)
        {
            bool aborted;
            return TrySendRawCore(backspaces, text, null, out sentInputs, out error, out aborted);
        }

        public static bool TrySendRaw(int backspaces, string text, Func<bool> shouldAbort, out string error)
        {
            uint ignored;
            bool aborted;
            return TrySendRawCore(backspaces, text, shouldAbort, out ignored, out error, out aborted);
        }

        public static bool TrySendRaw(int backspaces, string text, Func<bool> shouldAbort, out uint sentInputs, out string error)
        {
            bool aborted;
            return TrySendRawCore(backspaces, text, shouldAbort, out sentInputs, out error, out aborted);
        }

        private static bool TrySendAborted(Func<bool> shouldAbort)
        {
            if (shouldAbort == null) return false;
            try { return shouldAbort(); }
            catch { return true; }
        }

        private static bool TrySendRawCore(int backspaces, string text, Func<bool> shouldAbort,
            out uint sentInputs, out string error, out bool aborted, IntPtr focus = default(IntPtr))
        {
            error = null;
            sentInputs = 0;
            aborted = false;
            UnicodeKeyEvent[] events = BuildEvents(backspaces, text);
            if (events.Length == 0)
            {
                if (TrySendAborted(shouldAbort))
                {
                    aborted = true;
                    error = "Live input aborted before SendInput.";
                    return false;
                }
                return true;
            }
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
                if (TrySendAborted(shouldAbort))
                {
                    aborted = true;
                    error = "Live input aborted before SendInput.";
                    return false;
                }
                Func<int, uint> sendOverride = SendInputOverride;
                sentInputs = NotepadTyping.Handles(focus)
                    ? NotepadTyping.Send(focus, backspaces, SanitizeForTyping(text), inputs.Length, delegate { return TrySendAborted(shouldAbort); })
                    : sendOverride != null
                    ? sendOverride(inputs.Length)
                    : SendInput((uint)inputs.Length, inputs, InputStructSize);
                LastSentInputs = (int)sentInputs;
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
