using System;
using System.Collections.Generic;
using System.Text;

namespace Murmur.App.Core
{
    // Adds "sounds like" spellings to a vocabulary term: used by Teach a word (what the local
    // engine heard) and by History (a phrase the user selected). Pure; the caller saves.
    public static class VocabularyTeaching
    {
        // Lowercase, words separated by one space, no punctuation at either end, commas and
        // semicolons inside become spaces ("Cooper net, ease." -> "cooper net ease").
        // Punctuation inside a word (next.js, o'brien) is kept.
        public static string NormalizeHeard(string heard)
        {
            if (heard == null) return "";
            StringBuilder result = new StringBuilder(heard.Length);
            bool space = false;
            for (int i = 0; i < heard.Length; i++)
            {
                char c = heard[i];
                if (char.IsWhiteSpace(c) || c == ',' || c == ';') { space = true; continue; }
                if (space && result.Length > 0) result.Append(' ');
                space = false;
                result.Append(char.ToLowerInvariant(c));
            }
            int start = 0, end = result.Length;
            while (start < end && !char.IsLetterOrDigit(result[start])) start++;
            while (end > start && !char.IsLetterOrDigit(result[end - 1])) end--;
            return result.ToString(start, end - start).Trim();
        }

        // The attempt already reads as the term, apart from case and punctuation.
        public static bool SameAsTerm(string term, string heard)
        {
            return String.Equals(Comparable(term), Comparable(heard), StringComparison.Ordinal);
        }

        private static string Comparable(string text)
        {
            StringBuilder result = new StringBuilder(text == null ? 0 : text.Length);
            bool space = false;
            if (text != null)
            {
                foreach (char c in text)
                {
                    if (char.IsLetterOrDigit(c))
                    {
                        if (space && result.Length > 0) result.Append(' ');
                        space = false;
                        result.Append(char.ToLowerInvariant(c));
                    }
                    else if (char.IsWhiteSpace(c)) space = true;
                }
            }
            return result.ToString();
        }

        // Normalised, de-duplicated variants, without empty ones and ones equal to the term.
        public static List<string> Variants(string term, IEnumerable<string> heard)
        {
            List<string> variants = new List<string>();
            if (heard == null) return variants;
            foreach (string attempt in heard)
            {
                string variant = NormalizeHeard(attempt);
                if (variant.Length == 0 || variant.Length > TextRules.MaxPhraseLength || SameAsTerm(term, variant)) continue;
                if (!variants.Exists(delegate(string v) { return String.Equals(v, variant, StringComparison.OrdinalIgnoreCase); })) variants.Add(variant);
            }
            return variants;
        }

        // Adds the variants to the term (matched case-insensitively; a new term is appended and
        // a disabled one is turned on). Returns an error and leaves rules unchanged when a
        // limit would be broken.
        public static string AddSoundsLike(TextRules rules, string term, IEnumerable<string> heard)
        {
            term = term == null ? "" : term.Trim();
            if (term.Length == 0) return "Type the word or phrase first.";
            if (term.Length > TextRules.MaxPhraseLength) return "The word is longer than " + TextRules.MaxPhraseLength + " characters.";
            List<string> variants = Variants(term, heard);
            VocabularyRule existing = null;
            foreach (VocabularyRule rule in rules.Vocabulary)
                if (rule != null && rule.Term != null && String.Equals(rule.Term.Trim(), term, StringComparison.OrdinalIgnoreCase)) { existing = rule; break; }
            List<string> merged = new List<string>();
            if (existing != null && existing.SoundsLike != null) merged.AddRange(existing.SoundsLike);
            foreach (string variant in variants)
                if (!merged.Exists(delegate(string v) { return String.Equals(v.Trim(), variant, StringComparison.OrdinalIgnoreCase); })) merged.Add(variant);
            if (merged.Count > TextRules.MaxAliases)
                return "\"" + term + "\" would have " + merged.Count + " sounds-like spellings; the limit is " + TextRules.MaxAliases + ". Remove some in Text > Vocabulary first.";
            if (existing == null)
            {
                if (rules.Vocabulary.Count >= TextRules.MaxEntries) return "The vocabulary is full (" + TextRules.MaxEntries + " terms).";
                rules.Vocabulary.Add(new VocabularyRule { Term = term, SoundsLike = merged.ToArray(), Enabled = true });
            }
            else
            {
                existing.SoundsLike = merged.ToArray();
                existing.Enabled = true;
            }
            return null;
        }

        // Teach a Word v2: warn before globally mapping a common single word ("mama", "more").
        // Multi-word phrase aliases are safe (they never hijack standalone uses), so they
        // never need the warning.
        public static bool IsCommonWordWarningNeeded(string alias)
        {
            if (string.IsNullOrEmpty(alias)) return false;
            string normalized = NormalizeHeard(alias);
            if (normalized.Length == 0 || normalized.IndexOf(' ') >= 0) return false;
            return TextPipeline.IsCommonEnglishWord(normalized);
        }

        // Aligns a prompted phrase ("open Murmur") with what was heard ("open mama") and
        // extracts the misheard span ("mama"). Returns null unless the fixed anchor words
        // around the target match unambiguously and in the same positions; the caller must
        // never blindly save the whole heard phrase as an alias.
        public static string ExtractMisheardVariantFromPhrase(string promptPhrase, string targetTerm, string rawHeard)
        {
            if (string.IsNullOrEmpty(promptPhrase) || string.IsNullOrEmpty(targetTerm) || string.IsNullOrEmpty(rawHeard)) return null;
            List<string> promptTokens = TeachTokens(promptPhrase);
            List<string> targetTokens = TeachTokens(targetTerm);
            List<string> heardTokens = TeachTokens(rawHeard);
            if (promptTokens.Count == 0 || targetTokens.Count == 0 || heardTokens.Count == 0) return null;
            if (promptTokens.Count != heardTokens.Count) return null;

            int targetStart = -1;
            int targetOccurrences = 0;
            for (int start = 0; start + targetTokens.Count <= promptTokens.Count; start++)
            {
                bool matches = true;
                for (int k = 0; k < targetTokens.Count; k++)
                {
                    if (!String.Equals(promptTokens[start + k], targetTokens[k], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }
                if (matches)
                {
                    targetOccurrences++;
                    targetStart = start;
                }
            }
            if (targetOccurrences != 1) return null;

            for (int i = 0; i < promptTokens.Count; i++)
            {
                if (i >= targetStart && i < targetStart + targetTokens.Count) continue;
                if (!String.Equals(promptTokens[i], heardTokens[i], StringComparison.Ordinal)) return null;
            }

            StringBuilder extracted = new StringBuilder();
            for (int i = targetStart; i < targetStart + targetTokens.Count; i++)
            {
                if (extracted.Length > 0) extracted.Append(' ');
                extracted.Append(heardTokens[i]);
            }
            string variant = extracted.ToString();
            if (variant.Length == 0 || SameAsTerm(targetTerm, variant)) return null;
            return variant;
        }

        private static List<string> TeachTokens(string text)
        {
            List<string> tokens = new List<string>();
            if (text == null) return tokens;
            int i = 0;
            while (i < text.Length)
            {
                while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
                if (i >= text.Length) break;
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                int tokenStart = start;
                int tokenEnd = i;
                while (tokenStart < tokenEnd && !char.IsLetterOrDigit(text[tokenStart])) tokenStart++;
                while (tokenEnd > tokenStart && !char.IsLetterOrDigit(text[tokenEnd - 1])) tokenEnd--;
                if (tokenEnd <= tokenStart) continue;
                StringBuilder token = new StringBuilder(tokenEnd - tokenStart);
                for (int k = tokenStart; k < tokenEnd; k++) token.Append(char.ToLowerInvariant(text[k]));
                tokens.Add(token.ToString());
            }
            return tokens;
        }

        // Teach a Word v2 merge: dedupes case-insensitively, strips aliases identical to the
        // term, caps at TextRules.MaxAliases (reporting AtCap instead of failing), and can
        // create a spelling-only term when no aliases are confirmed. The caller saves.
        public static VocabularyMergeResult MergeVocabularyAliases(TextRules rules, string term, IEnumerable<string> aliases)
        {
            VocabularyMergeResult result = new VocabularyMergeResult();
            if (rules == null)
            {
                result.Error = "Word rules are unavailable.";
                return result;
            }
            term = term == null ? "" : term.Trim();
            if (term.Length == 0)
            {
                result.Error = "Type the word or phrase first.";
                return result;
            }
            if (term.Length > TextRules.MaxPhraseLength)
            {
                result.Error = "The word is longer than " + TextRules.MaxPhraseLength + " characters.";
                return result;
            }

            List<string> variants = Variants(term, aliases);
            // Variants drops aliases that already read as the term; report them so callers can settle them.
            if (aliases != null)
            {
                foreach (string alias in aliases)
                {
                    string known = NormalizeHeard(alias);
                    if (known.Length > 0 && SameAsTerm(term, known) && !result.SkippedAlreadyKnown.Contains(known))
                        result.SkippedAlreadyKnown.Add(known);
                }
            }
            VocabularyRule existing = null;
            foreach (VocabularyRule rule in rules.Vocabulary)
                if (rule != null && rule.Term != null && String.Equals(rule.Term.Trim(), term, StringComparison.OrdinalIgnoreCase)) { existing = rule; break; }

            List<string> merged = new List<string>();
            if (existing != null && existing.SoundsLike != null) merged.AddRange(existing.SoundsLike);

            foreach (string variant in variants)
            {
                if (merged.Exists(delegate(string v) { return String.Equals(v.Trim(), variant, StringComparison.OrdinalIgnoreCase); }))
                {
                    result.SkippedAlreadyKnown.Add(variant);
                    continue;
                }
                if (merged.Count >= TextRules.MaxAliases)
                {
                    result.AtCap = true;
                    continue;
                }
                merged.Add(variant);
                result.AddedAliases.Add(variant);
            }

            if (existing == null)
            {
                if (rules.Vocabulary.Count >= TextRules.MaxEntries)
                {
                    result.Error = "The vocabulary is full (" + TextRules.MaxEntries + " terms).";
                    result.AddedAliases.Clear();
                    return result;
                }
                rules.Vocabulary.Add(new VocabularyRule { Term = term, SoundsLike = merged.ToArray(), Enabled = true });
                result.CreatedTerm = true;
            }
            else
            {
                existing.SoundsLike = merged.ToArray();
                existing.Enabled = true;
            }
            return result;
        }

        // Loads the rules file, adds the variants and saves. An unreadable file is never
        // overwritten.
        public static string AddToFile(string path, string term, IEnumerable<string> heard)
        {
            TextRules rules;
            if (!TextRules.TryLoad(path, null, out rules)) return "text-rules.json couldn't be read, so nothing was saved. Fix or delete it in Text first.";
            string error = AddSoundsLike(rules, term, heard);
            if (error != null) return error;
            try { rules.Save(path); }
            catch (Exception exception) { return "Couldn't save word rules: " + exception.Message; }
            return null;
        }
    }

    public sealed class VocabularyMergeResult
    {
        public List<string> AddedAliases = new List<string>();
        public List<string> SkippedAlreadyKnown = new List<string>();
        public bool CreatedTerm;
        public bool AtCap;
        public string Error;
    }
}
