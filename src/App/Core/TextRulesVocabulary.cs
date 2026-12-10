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
}
