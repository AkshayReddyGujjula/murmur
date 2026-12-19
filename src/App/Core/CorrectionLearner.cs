using System;
using System.Collections.Generic;

namespace Murmur.App.Core
{
    public sealed class CorrectionSuggestion
    {
        public string Heard;
        public string Replacement;
        public int Count;
    }

    public sealed class CorrectionAliasCandidate
    {
        public string Heard;
        public int ObservationCount;
        public bool IsCommonWord;
        public bool SelectedByDefault;
    }

    public sealed class GroupedCorrectionSuggestion
    {
        public string TargetTerm;
        public List<CorrectionAliasCandidate> Aliases = new List<CorrectionAliasCandidate>();
    }

    // One in-flight post-delivery edit check. Only a bounded suffix of the delivered text is
    // kept (never a whole transcript), and only in memory. Polls run at +7 s, +25 s and +90 s, plus
    // opportunistically when the next take starts; repeated polls of the same delivery never
    // count as independent observations.
    public sealed class PendingCorrectionCheck
    {
        public long DeliveryId;
        public IntPtr WindowHandle;
        public IntPtr FocusHandle;
        public string EditorRuntimeId;
        public string DeliveredSuffix;
        public DateTime DeliveredUtc;
        public int PollCount;
        public DateTime NextPollUtc;
        public bool Expired;
    }

    // Learns repeated post-dictation word corrections from the user's own edits. Strictly
    // in-memory: candidates are bounded and nothing is logged or written to disk. A pair is
    // only suggested after an isolated 1-2 word substitution anchored by matching words on
    // both sides has been observed twice, and once accepted or dismissed it stays silent for
    // the rest of the session.
    public sealed class CorrectionLearner
    {
        private const int MaxCandidates = 64;
        private const int MaxDecisions = 256;
        private const int MaxReplacementLength = 40;
        private const int MaxPendingChecks = 8;
        private const int MaxDeliveredSuffixLength = 512;
        // Seconds after the delivery. The last poll catches corrections made on a later read-through.
        private static readonly int[] PollSeconds = { 7, 25, 90 };

        private sealed class Candidate
        {
            public string Key;
            public string Heard;
            public string Replacement;
            public int Count;
            public bool Reported;
        }

        private struct WordToken
        {
            public int Start;
            public int End;
            public string Text;
        }

        private readonly Dictionary<string, Candidate> byKey = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        private readonly List<Candidate> recent = new List<Candidate>();
        private readonly HashSet<string> acceptedKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> acceptedOrder = new Queue<string>();
        private readonly HashSet<string> dismissedKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Queue<string> dismissedOrder = new Queue<string>();
        private readonly List<PendingCorrectionCheck> pendingQueue = new List<PendingCorrectionCheck>();
        private readonly Dictionary<long, PendingCorrectionCheck> pendingByDelivery = new Dictionary<long, PendingCorrectionCheck>();
        private readonly Dictionary<long, HashSet<string>> observedByDelivery = new Dictionary<long, HashSet<string>>();

        public List<CorrectionSuggestion> ObserveEdit(string deliveredText, string observedTextAfterEdit)
        {
            List<CorrectionSuggestion> ready = new List<CorrectionSuggestion>();
            if (String.IsNullOrEmpty(deliveredText) || String.IsNullOrEmpty(observedTextAfterEdit)) return ready;

            string heard;
            string replacement;
            string rawReplacement;
            if (!TryExtractSubstitution(deliveredText, observedTextAfterEdit, false, false, out heard, out replacement, out rawReplacement))
                return ready;
            return RecordObservation(heard, replacement);
        }

        private List<CorrectionSuggestion> RecordObservation(string heard, string replacement)
        {
            List<CorrectionSuggestion> ready = new List<CorrectionSuggestion>();
            string key = MakeKey(heard, replacement);
            if (acceptedKeys.Contains(key) || dismissedKeys.Contains(key)) return ready;

            Candidate candidate;
            if (byKey.TryGetValue(key, out candidate))
            {
                candidate.Count++;
                Touch(candidate);
            }
            else
            {
                if (byKey.Count >= MaxCandidates) EvictOldest();
                candidate = new Candidate();
                candidate.Key = key;
                candidate.Heard = heard;
                candidate.Replacement = replacement;
                candidate.Count = 1;
                byKey.Add(key, candidate);
                recent.Add(candidate);
            }

            if (candidate.Count >= 2 && !candidate.Reported)
            {
                candidate.Reported = true;
                CorrectionSuggestion suggestion = new CorrectionSuggestion();
                suggestion.Heard = candidate.Heard;
                suggestion.Replacement = candidate.Replacement;
                suggestion.Count = candidate.Count;
                ready.Add(suggestion);
            }
            return ready;
        }

        // Finds an isolated 1-2 word substitution. The classic path needs matching words on
        // both sides. With a verified boundary, a single side may anchor: sentence-start needs
        // at least two right-anchor words, sentence-end at least two left-anchor words, the
        // changed span stays 1-2 words with a reasonable length ratio, and typing appended
        // after the delivered span is ignored rather than swallowed into the replacement.
        private static bool TryExtractSubstitution(string deliveredText, string observedTextAfterEdit,
            bool allowStart, bool allowEnd, out string heard, out string replacement, out string rawReplacement)
        {
            heard = null;
            replacement = null;
            rawReplacement = null;

            List<WordToken> before = TokenizeWords(deliveredText);
            List<WordToken> after = TokenizeWords(observedTextAfterEdit);
            if (before.Count == 0 || after.Count == 0) return false;
            if (SameTokens(before, after) || SameAlphanumeric(before, after)) return false;

            int prefix = 0;
            int minCount = before.Count < after.Count ? before.Count : after.Count;
            while (prefix < minCount && String.Equals(before[prefix].Text, after[prefix].Text, StringComparison.Ordinal)) prefix++;
            int suffix = 0;
            while (suffix < before.Count - prefix && suffix < after.Count - prefix &&
                String.Equals(before[before.Count - 1 - suffix].Text, after[after.Count - 1 - suffix].Text, StringComparison.Ordinal))
                suffix++;

            int oldMiddle = before.Count - prefix - suffix;
            int newMiddle = after.Count - prefix - suffix;
            if (prefix >= 1 && suffix >= 1 && oldMiddle >= 1 && oldMiddle <= 2 && newMiddle >= 1 && newMiddle <= 2)
            {
                return ValidateSubstitution(before, after, observedTextAfterEdit, prefix, oldMiddle, prefix, newMiddle, false,
                    out heard, out replacement, out rawReplacement);
            }

            if (allowStart)
            {
                for (int oldMid = 1; oldMid <= 2; oldMid++)
                {
                    int anchorLen = before.Count - oldMid;
                    if (anchorLen < 2) continue;
                    for (int newMid = 1; newMid <= 2; newMid++)
                    {
                        if (newMid + anchorLen > after.Count) continue;
                        bool anchorMatches = true;
                        for (int k = 0; k < anchorLen; k++)
                        {
                            if (!String.Equals(before[oldMid + k].Text, after[newMid + k].Text, StringComparison.Ordinal))
                            {
                                anchorMatches = false;
                                break;
                            }
                        }
                        if (!anchorMatches) continue;
                        if (String.Equals(JoinTokens(before, 0, oldMid), JoinTokens(after, 0, newMid), StringComparison.Ordinal))
                            return false;
                        if (ValidateSubstitution(before, after, observedTextAfterEdit, 0, oldMid, 0, newMid, true,
                            out heard, out replacement, out rawReplacement))
                            return true;
                    }
                }
            }

            if (allowEnd)
            {
                for (int oldMid = 1; oldMid <= 2; oldMid++)
                {
                    int anchorLen = before.Count - oldMid;
                    if (anchorLen < 2) continue;
                    for (int newMid = 1; newMid <= 2; newMid++)
                    {
                        if (anchorLen + newMid > after.Count) continue;
                        bool anchorMatches = true;
                        for (int k = 0; k < anchorLen; k++)
                        {
                            if (!String.Equals(before[k].Text, after[k].Text, StringComparison.Ordinal))
                            {
                                anchorMatches = false;
                                break;
                            }
                        }
                        if (!anchorMatches) continue;
                        if (String.Equals(JoinTokens(before, anchorLen, oldMid), JoinTokens(after, anchorLen, newMid), StringComparison.Ordinal))
                            return false;
                        if (ValidateSubstitution(before, after, observedTextAfterEdit, anchorLen, oldMid, anchorLen, newMid, true,
                            out heard, out replacement, out rawReplacement))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool ValidateSubstitution(List<WordToken> before, List<WordToken> after, string observedTextAfterEdit,
            int beforeStart, int oldCount, int afterStart, int newCount, bool boundary,
            out string heard, out string replacement, out string rawReplacement)
        {
            heard = null;
            replacement = null;
            rawReplacement = null;

            string heardRaw = JoinTokens(before, beforeStart, oldCount);
            string replacementText = JoinTokens(after, afterStart, newCount);
            string rawReplacementText = observedTextAfterEdit.Substring(after[afterStart].Start,
                after[afterStart + newCount - 1].End - after[afterStart].Start);
            string heardLower = heardRaw.ToLowerInvariant();
            if (heardLower.Length < 3 || replacementText.Length < 3) return false;
            if (!HasLetter(heardLower) || !HasLetter(replacementText)) return false;
            if (String.Equals(heardRaw, replacementText, StringComparison.Ordinal)) return false;
            if (LooksSensitiveOrTooLong(replacementText) || LooksSensitiveOrTooLong(rawReplacementText)) return false;
            if (boundary)
            {
                int heardLen = heardLower.Length;
                int replacementLen = replacementText.Length;
                if (replacementLen * 3 < heardLen || heardLen * 3 < replacementLen) return false;
            }
            heard = heardLower;
            replacement = replacementText;
            rawReplacement = rawReplacementText;
            return true;
        }

        public void MarkAccepted(string heard, string replacement)
        {
            AcceptOrDismiss(heard, replacement, acceptedKeys, acceptedOrder, dismissedKeys);
        }

        public void MarkDismissed(string heard, string replacement)
        {
            AcceptOrDismiss(heard, replacement, dismissedKeys, dismissedOrder, acceptedKeys);
        }

        public List<CorrectionSuggestion> PendingSuggestions
        {
            get
            {
                List<CorrectionSuggestion> snapshot = new List<CorrectionSuggestion>();
                for (int i = 0; i < recent.Count; i++)
                {
                    Candidate candidate = recent[i];
                    if (candidate.Count < 2) continue;
                    if (acceptedKeys.Contains(candidate.Key) || dismissedKeys.Contains(candidate.Key)) continue;
                    CorrectionSuggestion suggestion = new CorrectionSuggestion();
                    suggestion.Heard = candidate.Heard;
                    suggestion.Replacement = candidate.Replacement;
                    suggestion.Count = candidate.Count;
                    snapshot.Add(suggestion);
                }
                return snapshot;
            }
        }

        public PendingCorrectionCheck TrackDelivery(long deliveryId, string deliveredText, IntPtr windowHandle, IntPtr focusHandle, string editorRuntimeId)
        {
            return EnsureTracked(deliveryId, deliveredText, windowHandle, focusHandle, editorRuntimeId);
        }

        public List<PendingCorrectionCheck> PendingChecks
        {
            get
            {
                List<PendingCorrectionCheck> snapshot = new List<PendingCorrectionCheck>(pendingQueue.Count);
                for (int i = 0; i < pendingQueue.Count; i++)
                {
                    PendingCorrectionCheck check = pendingQueue[i];
                    PendingCorrectionCheck copy = new PendingCorrectionCheck();
                    copy.DeliveryId = check.DeliveryId;
                    copy.WindowHandle = check.WindowHandle;
                    copy.FocusHandle = check.FocusHandle;
                    copy.EditorRuntimeId = check.EditorRuntimeId;
                    copy.DeliveredSuffix = check.DeliveredSuffix;
                    copy.DeliveredUtc = check.DeliveredUtc;
                    copy.PollCount = check.PollCount;
                    copy.NextPollUtc = check.NextPollUtc;
                    copy.Expired = check.Expired;
                    snapshot.Add(copy);
                }
                return snapshot;
            }
        }

        // Delivery-aware observation. Polling the same edit again for the same delivery is the
        // same observation, never a second independent one. startAnchored/endAnchored assert
        // that the delivered suffix cleanly covers the sentence start/end, enabling the
        // single-side boundary anchors in TryExtractSubstitution.
        public List<CorrectionSuggestion> ObserveDelivery(long deliveryId, string delivered, string edited, bool startAnchored, bool endAnchored)
        {
            List<CorrectionSuggestion> ready = new List<CorrectionSuggestion>();
            PendingCorrectionCheck check = EnsureTracked(deliveryId, delivered, IntPtr.Zero, IntPtr.Zero, null);
            if (check.PollCount < PollSeconds.Length) check.PollCount++;
            if (check.PollCount < PollSeconds.Length) check.NextPollUtc = check.DeliveredUtc.AddSeconds(PollSeconds[check.PollCount]);
            else check.Expired = true;
            if (String.IsNullOrEmpty(delivered) || String.IsNullOrEmpty(edited)) return ready;

            string heard;
            string replacement;
            string rawReplacement;
            if (!TryExtractSubstitution(delivered, edited, startAnchored, endAnchored, out heard, out replacement, out rawReplacement))
                return ready;

            HashSet<string> observed;
            if (!observedByDelivery.TryGetValue(deliveryId, out observed))
            {
                observed = new HashSet<string>(StringComparer.Ordinal);
                observedByDelivery.Add(deliveryId, observed);
            }
            if (!observed.Add(heard + "->" + replacement)) return ready;
            return RecordObservation(heard, replacement);
        }

        // Ready suggestions grouped by target replacement. A group is ready when one alias was
        // independently observed at least twice, or at least two distinct mishearings were
        // corrected to the same target. Common-word aliases are flagged and never preselected
        // on a single observation, so each variant is confirmed individually.
        public List<GroupedCorrectionSuggestion> GroupedSuggestions
        {
            get { return BuildReadyGroups(); }
        }

        public int ReadySuggestionCount
        {
            get { return BuildReadyGroups().Count; }
        }

        // Call only after the accepted aliases have been persisted (TextRules.Save succeeded).
        public void MarkAccepted(string targetTerm, IEnumerable<string> acceptedAliases)
        {
            if (String.IsNullOrEmpty(targetTerm) || acceptedAliases == null) return;
            foreach (string alias in acceptedAliases)
            {
                if (String.IsNullOrEmpty(alias)) continue;
                MarkAccepted(alias, targetTerm);
            }
        }

        public void DismissAlias(string heard, string targetTerm)
        {
            MarkDismissed(heard, targetTerm);
        }

        public void DismissTarget(string targetTerm)
        {
            if (String.IsNullOrEmpty(targetTerm)) return;
            List<string[]> pairs = new List<string[]>();
            for (int i = 0; i < recent.Count; i++)
            {
                Candidate candidate = recent[i];
                if (String.Equals(candidate.Replacement, targetTerm.Trim(), StringComparison.OrdinalIgnoreCase))
                    pairs.Add(new string[] { candidate.Heard, candidate.Replacement });
            }
            for (int i = 0; i < pairs.Count; i++) MarkDismissed(pairs[i][0], pairs[i][1]);
        }

        // Drops every in-flight check and unconfirmed candidate (used when auto-learn is
        // turned off). Accepted and dismissed decisions are kept, so settled pairs stay silent.
        public void ClearPending()
        {
            pendingQueue.Clear();
            pendingByDelivery.Clear();
            observedByDelivery.Clear();
            byKey.Clear();
            recent.Clear();
        }

        private PendingCorrectionCheck EnsureTracked(long deliveryId, string deliveredText, IntPtr windowHandle, IntPtr focusHandle, string editorRuntimeId)
        {
            PendingCorrectionCheck existing;
            if (pendingByDelivery.TryGetValue(deliveryId, out existing)) return existing;

            string suffix = "";
            if (!String.IsNullOrEmpty(deliveredText))
            {
                suffix = deliveredText.Length <= MaxDeliveredSuffixLength
                    ? deliveredText
                    : deliveredText.Substring(deliveredText.Length - MaxDeliveredSuffixLength);
            }
            PendingCorrectionCheck check = new PendingCorrectionCheck();
            check.DeliveryId = deliveryId;
            check.WindowHandle = windowHandle;
            check.FocusHandle = focusHandle;
            check.EditorRuntimeId = editorRuntimeId;
            check.DeliveredSuffix = suffix;
            check.DeliveredUtc = DateTime.UtcNow;
            check.PollCount = 0;
            check.NextPollUtc = check.DeliveredUtc.AddSeconds(PollSeconds[0]);
            check.Expired = false;
            pendingQueue.Add(check);
            pendingByDelivery.Add(deliveryId, check);
            if (!observedByDelivery.ContainsKey(deliveryId))
                observedByDelivery.Add(deliveryId, new HashSet<string>(StringComparer.Ordinal));
            while (pendingQueue.Count > MaxPendingChecks) EvictOldestCheck();
            return check;
        }

        private void EvictOldestCheck()
        {
            if (pendingQueue.Count == 0) return;
            PendingCorrectionCheck oldest = pendingQueue[0];
            pendingQueue.RemoveAt(0);
            pendingByDelivery.Remove(oldest.DeliveryId);
            observedByDelivery.Remove(oldest.DeliveryId);
        }

        private List<GroupedCorrectionSuggestion> BuildReadyGroups()
        {
            List<GroupedCorrectionSuggestion> groups = new List<GroupedCorrectionSuggestion>();
            Dictionary<string, GroupedCorrectionSuggestion> byTarget =
                new Dictionary<string, GroupedCorrectionSuggestion>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < recent.Count; i++)
            {
                Candidate candidate = recent[i];
                GroupedCorrectionSuggestion group;
                if (!byTarget.TryGetValue(candidate.Replacement, out group))
                {
                    group = new GroupedCorrectionSuggestion();
                    group.TargetTerm = candidate.Replacement;
                    byTarget.Add(candidate.Replacement, group);
                    groups.Add(group);
                }
                CorrectionAliasCandidate alias = new CorrectionAliasCandidate();
                alias.Heard = candidate.Heard;
                alias.ObservationCount = candidate.Count;
                alias.IsCommonWord = TextPipeline.IsCommonEnglishWord(candidate.Heard);
                alias.SelectedByDefault = candidate.Count >= 2;
                group.Aliases.Add(alias);
            }

            List<GroupedCorrectionSuggestion> readyGroups = new List<GroupedCorrectionSuggestion>();
            for (int i = 0; i < groups.Count; i++)
            {
                GroupedCorrectionSuggestion group = groups[i];
                bool ready = group.Aliases.Count >= 2;
                if (!ready)
                {
                    for (int j = 0; j < group.Aliases.Count; j++)
                    {
                        if (group.Aliases[j].ObservationCount >= 2) { ready = true; break; }
                    }
                }
                if (ready) readyGroups.Add(group);
            }
            return readyGroups;
        }

        private void AcceptOrDismiss(string heard, string replacement,
            HashSet<string> targetKeys, Queue<string> targetOrder, HashSet<string> otherKeys)
        {
            if (String.IsNullOrEmpty(heard) || String.IsNullOrEmpty(replacement)) return;
            string normalizedHeard = heard.Trim().ToLowerInvariant();
            string exactReplacement = replacement.Trim();
            if (normalizedHeard.Length == 0 || exactReplacement.Length == 0) return;
            string key = MakeKey(normalizedHeard, exactReplacement);
            otherKeys.Remove(key);
            if (targetKeys.Add(key))
            {
                targetOrder.Enqueue(key);
                while (targetOrder.Count > MaxDecisions)
                {
                    string old = targetOrder.Dequeue();
                    targetKeys.Remove(old);
                }
            }
            Candidate candidate;
            if (byKey.TryGetValue(key, out candidate))
            {
                byKey.Remove(key);
                recent.Remove(candidate);
            }
        }

        private void Touch(Candidate candidate)
        {
            recent.Remove(candidate);
            recent.Add(candidate);
        }

        private void EvictOldest()
        {
            if (recent.Count == 0) return;
            Candidate oldest = recent[0];
            recent.RemoveAt(0);
            byKey.Remove(oldest.Key);
        }

        private static string MakeKey(string heard, string replacement)
        {
            return heard + "\u001F" + replacement;
        }

        private static List<WordToken> TokenizeWords(string text)
        {
            List<WordToken> tokens = new List<WordToken>();
            if (String.IsNullOrEmpty(text)) return tokens;
            int i = 0;
            int len = text.Length;
            while (i < len)
            {
                while (i < len && !char.IsLetterOrDigit(text[i])) i++;
                if (i >= len) break;
                int start = i;
                while (i < len && char.IsLetterOrDigit(text[i])) i++;
                WordToken token = new WordToken();
                token.Start = start;
                token.End = i;
                token.Text = text.Substring(start, i - start);
                tokens.Add(token);
            }
            return tokens;
        }

        private static bool SameTokens(List<WordToken> a, List<WordToken> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!String.Equals(a[i].Text, b[i].Text, StringComparison.Ordinal)) return false;
            return true;
        }

        // Punctuation and spacing edits alone are never learned as word corrections.
        private static bool SameAlphanumeric(List<WordToken> a, List<WordToken> b)
        {
            int ai = 0, aPos = 0, bi = 0, bPos = 0;
            while (ai < a.Count && bi < b.Count)
            {
                if (a[ai].Text[aPos] != b[bi].Text[bPos]) return false;
                aPos++;
                if (aPos == a[ai].Text.Length) { ai++; aPos = 0; }
                bPos++;
                if (bPos == b[bi].Text.Length) { bi++; bPos = 0; }
            }
            return ai == a.Count && bi == b.Count;
        }

        private static string JoinTokens(List<WordToken> tokens, int start, int count)
        {
            if (count <= 0) return "";
            if (count == 1) return tokens[start].Text;
            return tokens[start].Text + " " + tokens[start + 1].Text;
        }

        private static bool HasLetter(string text)
        {
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text[i])) return true;
            return false;
        }

        private static bool LooksSensitiveOrTooLong(string replacement)
        {
            if (replacement.Length > MaxReplacementLength) return true;
            if (replacement.IndexOf("://", StringComparison.Ordinal) >= 0) return true;
            if (replacement.IndexOf("www.", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (replacement.IndexOf('@') >= 0 || replacement.IndexOf('=') >= 0) return true;
            if (replacement.IndexOf("Bearer", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (ContainsSecretPrefix(replacement)) return true;
            if (ContainsDomainLikeTld(replacement)) return true;
            string[] parts = replacement.Split(' ', '-', '_', '/', '\\', '.', ':');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0) continue;
                if (part.Length >= 8 && LooksHexHash(part)) return true;
                if (part.Length > 24 && MixedRandomAlnum(part)) return true;
            }
            return false;
        }

        private static readonly string[] SecretPrefixes = {
            "sk-", "sk_", "ghp_", "gho_", "ghs_", "github_pat_", "xoxb-", "xoxp-", "AKIA"
        };

        private static readonly string[] DomainTlds = {
            "com", "org", "net", "edu", "gov", "io", "dev", "ai", "co", "uk", "us", "ca", "au", "de", "fr",
            "app", "me", "info", "biz", "xyz", "online", "site", "tech"
        };

        private static bool ContainsSecretPrefix(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (i > 0)
                {
                    char prev = text[i - 1];
                    if (char.IsLetterOrDigit(prev)) continue;
                }
                for (int p = 0; p < SecretPrefixes.Length; p++)
                {
                    string prefix = SecretPrefixes[p];
                    if (i + prefix.Length > text.Length) continue;
                    if (String.Compare(text, i, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0)
                        return true;
                }
            }
            return false;
        }

        private static bool ContainsDomainLikeTld(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '.') continue;
                if (i == 0 || !char.IsLetterOrDigit(text[i - 1])) continue;
                int start = i + 1;
                int end = start;
                while (end < text.Length && char.IsLetter(text[end])) end++;
                int len = end - start;
                if (len < 2 || len > 8) continue;
                for (int t = 0; t < DomainTlds.Length; t++)
                {
                    string tld = DomainTlds[t];
                    if (tld.Length == len && String.Compare(text, start, tld, 0, len, StringComparison.OrdinalIgnoreCase) == 0)
                        return true;
                }
            }
            return false;
        }

        private static bool LooksHexHash(string token)
        {
            bool hasDigit = false;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                bool digit = c >= '0' && c <= '9';
                bool hexLetter = (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!digit && !hexLetter) return false;
                if (digit) hasDigit = true;
            }
            return hasDigit;
        }

        private static bool MixedRandomAlnum(string token)
        {
            int digits = 0, upper = 0, lower = 0, transitions = 0;
            char previous = '\0';
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                char kind;
                if (c >= '0' && c <= '9') { digits++; kind = 'd'; }
                else if (c >= 'A' && c <= 'Z') { upper++; kind = 'u'; }
                else if (c >= 'a' && c <= 'z') { lower++; kind = 'l'; }
                else return false;
                if (previous != '\0' && previous != kind) transitions++;
                previous = kind;
            }
            return digits > 0 && upper > 0 && lower > 0 && transitions >= 4;
        }
    }
}
