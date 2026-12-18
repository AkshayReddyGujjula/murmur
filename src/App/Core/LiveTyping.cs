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

        public LiveTypingTarget(IntPtr windowHandle, IntPtr focusHandle, PasteDecision decision)
            : this(windowHandle, focusHandle, decision, null, null)
        {
        }

        public LiveTypingTarget(IntPtr windowHandle, IntPtr focusHandle, PasteDecision decision, string processName, string className)
        {
            WindowHandle = windowHandle;
            FocusHandle = focusHandle;
            Decision = decision;
            ProcessName = processName;
            ClassName = className;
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
        public static bool AttachesLeftForTyping(char c)
        {
            return UnicodeTextInjector.AttachesLeftForTyping(c);
        }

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
        internal const int RunDelayMs = 10;
        internal const int MaxWordDelayMs = 15;
        internal const int MaxRunChars = 32;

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
            int length = Math.Min(MaxRunChars, text.Length - offset);
            int end = offset + length;
            if (length > 0 && end < text.Length && Char.IsHighSurrogate(text[end - 1]) && Char.IsLowSurrogate(text[end]))
                length--;
            return length;
        }
    }

    // Detects voice commands, snippets, and self-correction cues so live typing
    // can pause and let the final TextPipeline resolve them.
    public sealed class LiveTypingCommandGuard
    {
        private static readonly string[] CorrectionCues = { "sorry", "no wait", "wait no", "actually", "i mean" };

        private struct GuardToken
        {
            public string Word;
            public int Start;
            public int End;
        }

        private static readonly string[] TrailingFillers = { "um", "uh", "erm", "uhm", "er", "ah", "hmm" };
        private readonly List<string[]> phrases = new List<string[]>();
        private readonly List<string[]> hardPhrases = new List<string[]>();
        private readonly List<string[]> correctionPhrases = new List<string[]>();
        private readonly bool holdTrailingFillers;
        private int maxPhraseWords;

        public LiveTypingCommandGuard(TextRules rules)
        {
            holdTrailingFillers = rules != null && !rules.Verbatim && rules.RemoveFillers;
            if (rules == null || rules.Verbatim) return;
            if (rules.VoiceCommands != null)
            {
                for (int i = 0; i < rules.VoiceCommands.Count; i++)
                {
                    VoiceCommandRule rule = rules.VoiceCommands[i];
                    if (rule == null || !rule.Enabled || rule.Phrases == null) continue;
                    for (int j = 0; j < rule.Phrases.Length; j++) AddHardPhrase(rule.Phrases[j]);
                }
            }
            if (rules.Snippets != null)
            {
                for (int i = 0; i < rules.Snippets.Count; i++)
                {
                    SnippetRule snippet = rules.Snippets[i];
                    if (snippet != null && snippet.Enabled && snippet.Anywhere) AddHardPhrase(snippet.Trigger);
                }
            }
            if (rules.FixSelfCorrections)
            {
                for (int i = 0; i < CorrectionCues.Length; i++) AddCorrectionPhrase(CorrectionCues[i]);
            }
        }

        private void AddPhrase(string raw)
        {
            List<string> words = Tokenize(raw);
            if (words.Count == 0) return;
            phrases.Add(words.ToArray());
            if (words.Count > maxPhraseWords) maxPhraseWords = words.Count;
        }

        private void AddHardPhrase(string raw)
        {
            AddPhrase(raw);
            AddPhraseTo(hardPhrases, raw);
        }

        private void AddCorrectionPhrase(string raw)
        {
            AddPhrase(raw);
            AddPhraseTo(correctionPhrases, raw);
        }

        private static void AddPhraseTo(List<string[]> list, string raw)
        {
            List<string> words = Tokenize(raw);
            if (words.Count > 0) list.Add(words.ToArray());
        }

        public bool ContainsCommandOrCorrection(string text)
        {
            return ContainsAnyPhrase(phrases, text);
        }

        // Voice commands and Anywhere snippets only: casual words such as "actually",
        // "sorry", "i mean", "no wait" and "wait no" never trigger this hard pause.
        public bool ContainsHardCommand(string text)
        {
            return ContainsAnyPhrase(hardPhrases, text);
        }

        // Self-correction cues count only once a following word exists (not a trailing cue),
        // and "actually" only counts in a correction-style comma/sentence frame, never as a
        // casual adverb in tentative text (e.g. "this is actually good").
        public bool ContainsActiveCorrection(string text)
        {
            if (correctionPhrases.Count == 0 || String.IsNullOrWhiteSpace(text)) return false;
            List<GuardToken> tokens = TokenizeSpans(text);
            if (tokens.Count < 2) return false;
            for (int p = 0; p < correctionPhrases.Count; p++)
            {
                string[] target = correctionPhrases[p];
                int limit = tokens.Count - target.Length;
                for (int i = 0; i <= limit; i++)
                {
                    bool match = true;
                    for (int j = 0; j < target.Length; j++)
                    {
                        if (!String.Equals(tokens[i + j].Word, target[j], StringComparison.Ordinal))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (!match) continue;
                    if (i + target.Length >= tokens.Count) continue; // trailing cue not active yet
                    if (target.Length == 1 && String.Equals(target[0], "actually", StringComparison.Ordinal)
                        && !IsFramedActually(text, tokens, i))
                        continue;
                    return true;
                }
            }
            return false;
        }

        private static bool ContainsAnyPhrase(List<string[]> list, string text)
        {
            if (list.Count == 0 || String.IsNullOrWhiteSpace(text)) return false;
            List<string> words = Tokenize(text);
            if (words.Count == 0) return false;
            for (int p = 0; p < list.Count; p++)
            {
                string[] target = list[p];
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

        private static bool IsFramedActually(string text, List<GuardToken> tokens, int tokenIndex)
        {
            if (tokenIndex <= 0) return false;
            int p = tokens[tokenIndex].Start - 1;
            while (p >= 0 && (text[p] == ' ' || text[p] == '\t')) p--;
            if (p < 0) return false;
            char c = text[p];
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':' || c == '\r' || c == '\n';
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

        private static List<GuardToken> TokenizeSpans(string text)
        {
            List<GuardToken> result = new List<GuardToken>();
            if (String.IsNullOrEmpty(text)) return result;
            StringBuilder word = new StringBuilder();
            int wordStart = -1;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (Char.IsLetterOrDigit(c) || c == '\'')
                {
                    if (word.Length == 0) wordStart = i;
                    word.Append(Char.ToLowerInvariant(c));
                }
                else if (c == '\u2019')
                {
                    if (word.Length == 0) wordStart = i;
                    word.Append('\'');
                }
                else if (word.Length > 0)
                {
                    result.Add(new GuardToken { Word = word.ToString(), Start = wordStart, End = i });
                    word.Length = 0;
                    wordStart = -1;
                }
            }
            if (word.Length > 0) result.Add(new GuardToken { Word = word.ToString(), Start = wordStart, End = text.Length });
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
            if (!ime && !IsHeuristicDeniedApp(process)
                && (target.Decision == null
                    || (target.Decision.Route == PasteRoute.Inject && !target.Decision.IsTerminal)))
            {
                Func<IntPtr, IntPtr, bool> probe = TextPatternProbeOverride;
                if (probe != null)
                {
                    try { uiaAvailable = probe(target.WindowHandle, target.FocusHandle); }
                    catch { uiaAvailable = false; }
                }
                else
                {
                    UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(
                        target.WindowHandle, target.FocusHandle, 1, UiaPasswordCheck.DefaultTailTimeoutMilliseconds);
                    uiaAvailable = tail.Supported && !tail.TimedOut;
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

    public struct LivePatchPlan
    {
        public int Backspaces;
        public string InsertText;
        public bool Diverged;

        public LivePatchPlan(int backspaces, string insertText)
        {
            Backspaces = backspaces < 0 ? 0 : backspaces;
            InsertText = insertText ?? "";
            Diverged = false;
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
        public const int VerifiedRecentCommittedChars = 24;
        public const int GuardedRecentCommittedChars = 0;
        private const string AntiTriggerChars = "([{\"'@#:";

        private string _committedText = "";
        public string CommittedText = "";
        public string TypedText = "";

        private bool hasPendingCommitted;
        private string pendingCommitted;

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
            SyncCommittedBoundaryFromField();
            diverged = false;
            hasPendingCommitted = false;
            pendingCommitted = null;

            string rawCommitted = desiredCommitted ?? "";
            string rawTentative = desiredTentative ?? "";
            bool speculative = allowSpeculative && tier != LiveTargetTier.TierC_CommittedOnly;
            if (!speculative)
            {
                rawTentative = "";
            }
            else if (tier == LiveTargetTier.TierB_Guarded)
            {
                rawTentative = HoldBackAntiTriggerTentative(rawTentative);
            }
            if (LiveTypingReconciler.ContainsLineBreakOrTab(rawCommitted)
                || (speculative && LiveTypingReconciler.ContainsLineBreakOrTab(rawTentative)))
            {
                diverged = true;
                return new LivePatchPlan(0, "");
            }

            string desiredFull = UnicodeTextInjector.SanitizeForTyping(JoinParts(rawCommitted, rawTentative));
            string stableCommitted = UnicodeTextInjector.SanitizeForTyping(rawCommitted);
            if (stableCommitted.Length > desiredFull.Length
                || !desiredFull.StartsWith(stableCommitted, StringComparison.Ordinal))
            {
                stableCommitted = desiredFull;
            }

            string typed = TypedText ?? "";
            string committedState = _committedText ?? "";
            int common = LiveTypingReconciler.CommonPrefixLength(typed, desiredFull);
            int backspaces = typed.Length - common;
            string insertText = desiredFull.Substring(common);

            if (!speculative)
            {
                // Committed-only targets never receive backspaces: append new committed text only.
                if (backspaces > 0)
                {
                    diverged = true;
                    return new LivePatchPlan(0, "");
                }
                if (insertText.Length > 0)
                {
                    hasPendingCommitted = true;
                    pendingCommitted = stableCommitted;
                    return new LivePatchPlan(0, insertText);
                }
                // Zero-input no-op can never fail in SendInput, so the committed boundary must
                // advance now; callers skip RecordApplied when IsNoOp is true.
                AdvanceCommittedOnNoOp(stableCommitted);
                return new LivePatchPlan(0, "");
            }

            if (LiveTypingReconciler.ContainsLineBreakOrTab(insertText))
            {
                diverged = true;
                return new LivePatchPlan(0, "");
            }
            if (backspaces > 0 && LiveTypingReconciler.ContainsSurrogateOrCombiningMark(typed, common))
            {
                diverged = true;
                return new LivePatchPlan(0, "");
            }
            if (backspaces == 0 && insertText.Length == 0)
            {
                AdvanceCommittedOnNoOp(stableCommitted);
                return new LivePatchPlan(0, "");
            }

            int hardCap = tier == LiveTargetTier.TierA_Verified ? VerifiedMaxBackspaces : GuardedMaxBackspaces;
            int allowedBackspaces;
            if (tier == LiveTargetTier.TierA_Verified)
            {
                int provisionalTail = 0;
                if (typed.StartsWith(committedState, StringComparison.Ordinal))
                    provisionalTail = typed.Length - committedState.Length;
                allowedBackspaces = Math.Min(hardCap, provisionalTail + VerifiedRecentCommittedChars);
                if (verifiedTailChars >= 0)
                {
                    int verifiedCap = Math.Min(VerifiedMaxBackspaces, verifiedTailChars);
                    if (allowedBackspaces > verifiedCap) allowedBackspaces = verifiedCap;
                }
            }
            else
            {
                // Tier B is unverified by UIA: never backspace into CommittedText, only the
                // provisional tail in the target window, capped at GuardedMaxBackspaces.
                allowedBackspaces = typed.StartsWith(committedState, StringComparison.Ordinal)
                    ? Math.Min(hardCap, typed.Length - committedState.Length)
                    : 0;
            }
            if (backspaces > allowedBackspaces)
            {
                // Too destructive to patch live: hold it back for final reconciliation.
                diverged = true;
                return new LivePatchPlan(0, "");
            }

            LivePatchPlan plan = new LivePatchPlan(backspaces, insertText);
            hasPendingCommitted = true;
            pendingCommitted = stableCommitted;
            return plan;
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
            if (Char.IsWhiteSpace(c[c.Length - 1]) || Char.IsWhiteSpace(t[0])
                || UnicodeTextInjector.AttachesLeftForTyping(t[0]))
                return c + t;
            return c + " " + t;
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
        public const int VerifiedMaxTailFixChars = 80;
        public const int VerifiedMaxDirectAppendChars = 160;
        public const string EmptyLeftInPlaceMessage = "Typed text left in place - press Ctrl+Z to undo";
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
            verified = false;
            diverged = false;
            verifiedChars = 0;
            if (String.IsNullOrEmpty(typedText)) return;
            // Only an identity-verified logical editor read may authorize destructive edits;
            // unsupported, password, timed-out and unverified window-level tails are refused
            // without reporting divergence.
            if (tail.TimedOut || !tail.Supported || tail.IsPassword || !tail.IdentityVerified) return;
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
            if (tail.TailText.EndsWith(expectedSuffix, StringComparison.Ordinal))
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

            // Never authorize deleting more characters than UIA actually verified.
            if (backspaces > 0 && tailVerifiedByUia && verifiedTailChars >= 0 && backspaces > verifiedTailChars)
            {
                plan.Action = ReconcileAction.DivergedClipboardOnly;
                plan.ClipboardText = final;
                plan.OverlayMessage = "Final text copied - Ctrl+Z to replace";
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
            if (backspaces <= maxTailFixChars && !hasForbiddenChars && !unsafeBackspaces && remainder.Length <= maxDirectAppendChars)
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
                bool typeable = !ContainsLineBreakOrTab(tail) && tail.Length <= maxDirectAppendChars;
                if (tailBackspaces == 0)
                {
                    plan.Action = tail.Length == 0 ? ReconcileAction.ExactMatch
                        : typeable ? ReconcileAction.TailPatch : ReconcileAction.PasteRemainder;
                    if (plan.Action == ReconcileAction.TailPatch) plan.TypeText = tail;
                    else plan.PasteText = tail;
                    plan.OverlayMessage = "Typed";
                    return plan;
                }
                if (tailBackspaces <= maxTailFixChars && typeable && !ContainsSurrogateOrCombiningMark(typed, typedEnd))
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
            if (TrySendRawCore(backspaces, text, abortCheck, out sentInputs, out error, out aborted))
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
            out uint sentInputs, out string error, out bool aborted)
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
                sentInputs = sendOverride != null
                    ? sendOverride(inputs.Length)
                    : SendInput((uint)inputs.Length, inputs, InputStructSize);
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
