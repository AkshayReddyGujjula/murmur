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

        public List<CorrectionSuggestion> ObserveEdit(string deliveredText, string observedTextAfterEdit)
        {
            List<CorrectionSuggestion> ready = new List<CorrectionSuggestion>();
            if (String.IsNullOrEmpty(deliveredText) || String.IsNullOrEmpty(observedTextAfterEdit)) return ready;

            List<WordToken> before = TokenizeWords(deliveredText);
            List<WordToken> after = TokenizeWords(observedTextAfterEdit);
            if (before.Count == 0 || after.Count == 0) return ready;
            if (SameTokens(before, after) || SameAlphanumeric(before, after)) return ready;

            int prefix = 0;
            int minCount = before.Count < after.Count ? before.Count : after.Count;
            while (prefix < minCount && String.Equals(before[prefix].Text, after[prefix].Text, StringComparison.Ordinal)) prefix++;
            int suffix = 0;
            while (suffix < before.Count - prefix && suffix < after.Count - prefix &&
                String.Equals(before[before.Count - 1 - suffix].Text, after[after.Count - 1 - suffix].Text, StringComparison.Ordinal))
                suffix++;
            if (prefix == 0 || suffix == 0) return ready;

            int oldMiddle = before.Count - prefix - suffix;
            int newMiddle = after.Count - prefix - suffix;
            if (oldMiddle < 1 || oldMiddle > 2 || newMiddle < 1 || newMiddle > 2) return ready;

            string heardRaw = JoinTokens(before, prefix, oldMiddle);
            string replacement = JoinTokens(after, prefix, newMiddle);
            string rawReplacement = observedTextAfterEdit.Substring(after[prefix].Start, after[prefix + newMiddle - 1].End - after[prefix].Start);
            string heard = heardRaw.ToLowerInvariant();
            if (heard.Length < 3 || replacement.Length < 3) return ready;
            if (!HasLetter(heard) || !HasLetter(replacement)) return ready;
            if (String.Equals(heardRaw, replacement, StringComparison.Ordinal)) return ready;
            if (LooksSensitiveOrTooLong(replacement) || LooksSensitiveOrTooLong(rawReplacement)) return ready;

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
