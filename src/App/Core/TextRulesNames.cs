using System;
using System.Collections.Generic;

namespace Murmur.App.Core
{
    // The name Claude is easily misheard as "cloud". A capital inside a sentence shows that a name was heard, and the
    // words beside it whether it is a product's or a person's. Only for users who have the name in their vocabulary.
    internal sealed class MisheardName
    {
        internal const string Name = "Claude";
        // "Cloud" after or before one of these is a product, a heading or the ordinary word.
        private static readonly HashSet<string> ArticleBefore = Words("the a an this that our your their its his her every each any no");
        private static readonly HashSet<string> SmallWordBefore = Words("some in on for of");
        private static readonly HashSet<string> OtherBefore = Words("google oracle ibm adobe creative alibaba salesforce sap red hat hybrid " +
            "private public amazon aws microsoft azure huawei tencent yandex elastic confluent grafana docker mongodb redis nextcloud sales " +
            "service marketing commerce data ovh digital sound tag word personal my virtual hp hpe rackspace cisco vmware nvidia jetbrains " +
            "atlassian multi inter");
        private static readonly HashSet<string> OtherAfter = Words("storage run functions function platform computing services service " +
            "provider providers native foundry front formation watch flare sql spanner build pub datastore bigtable shell console " +
            "infrastructure security backup hosting server servers atlas nine based architect engine drive kms iam dns cdn");
        // Capitalized words that do follow the name; any other one makes it part of a longer name.
        private static readonly HashSet<string> NameAfter = Words("code opus sonnet haiku codex api desktop pro max gemini i");
        private static readonly HashSet<string> ModelAfter = Words("opus sonnet haiku");

        private readonly List<string> ownPhrases = new List<string>(); // the user's own entries with the word decide for themselves

        private static HashSet<string> Words(string words) { return new HashSet<string>(words.Split(' '), StringComparer.OrdinalIgnoreCase); }

        // Null without the name, or a term that begins with it, in the enabled vocabulary, and in Verbatim.
        internal static MisheardName Create(TextRules rules)
        {
            if (rules == null || rules.Verbatim || rules.Vocabulary == null) return null;
            MisheardName result = null;
            foreach (VocabularyRule rule in rules.Vocabulary)
                if (rule != null && rule.Enabled && IsNameAt((rule.Term ?? "").TrimStart(), 0)) result = new MisheardName();
            if (result == null) return null;
            foreach (VocabularyRule rule in rules.Vocabulary)
            {
                if (rule == null || !rule.Enabled) continue;
                result.AddOwn(rule.Term);
                if (rule.SoundsLike != null) foreach (string heard in rule.SoundsLike) result.AddOwn(heard);
            }
            if (rules.Replacements != null) foreach (ReplacementRule rule in rules.Replacements) if (rule != null && rule.Enabled) result.AddOwn(rule.From);
            return result;
        }

        private static bool IsNameAt(string text, int at)
        {
            return Same(text, at, Name) && (text.Length == at + Name.Length || !Char.IsLetterOrDigit(text[at + Name.Length]));
        }

        private void AddOwn(string phrase)
        {
            if (phrase != null && (Contains(phrase, "cloud") || Contains(phrase, "claud") && !Contains(phrase, Name))) ownPhrases.Add(phrase.Trim());
        }

        // Where a word of five letters stands for the name. While typing live the last word waits for the next one.
        internal List<int> Find(string text, bool live)
        {
            List<int> found = null;
            for (int at = text.IndexOf("cl", StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf("cl", at + 2, StringComparison.OrdinalIgnoreCase))
            {
                int end = at + 5;
                bool cloud = Same(text, at, "cloud");
                if (!cloud && !Same(text, at, "claud") || at > 0 && Joins(text[at - 1]) || end < text.Length && Joins(text[end])) continue;
                if (cloud && (live && IsLastWord(text, end) || !IsName(text, at, end)) || IsOwn(text, at, end)) continue;
                if (found == null) found = new List<int>();
                found.Add(at);
            }
            return found;
        }

        // The next word decides about it, so live typing holds it back.
        internal static bool IsOpen(string word)
        {
            word = (word ?? "").TrimEnd('.', ',', '!', '?', ';', ':', '\u2026');
            return word.Length == 5 && Same(word, 0, "cloud");
        }

        // "the cloud code" and "Google Cloud Code" are not the name, whatever a longer vocabulary term sounds like.
        internal static bool IsOrdinary(string text, int at)
        {
            if (!Same(text, at, "cloud ")) return false;
            string before = WordBefore(text, at);
            return OtherBefore.Contains(before) || text[at] == 'c' && ArticleBefore.Contains(before);
        }

        private static bool IsName(string text, int at, int end)
        {
            string next = WordAfter(text, end);
            if (ModelAfter.Contains(next)) return true;
            if (text[at] != 'C' || Char.IsUpper(text[at + 1]) || StartsSentence(text, at)) return false;
            if (OtherAfter.Contains(next) || next.Length > 0 && Char.IsUpper(next[0]) && !NameAfter.Contains(next)) return false;
            string before = WordBefore(text, at);
            if (before.Length == 0) return text[SkipBlanksBack(text, at)] == ',' || text[SkipBlanksBack(text, at)] == ';';
            if (before == "I") return true;
            if (Char.IsUpper(before[0]) && !(StartsSentence(text, SkipBlanksBack(text, at) + 1 - before.Length) && TextPipeline.IsCommonEnglishWord(before)))
                return false; // a first name or a brand
            return !OtherBefore.Contains(before) && !ArticleBefore.Contains(before) && (next == "Code" || !SmallWordBefore.Contains(before));
        }

        private bool IsOwn(string text, int at, int end)
        {
            foreach (string phrase in ownPhrases)
                for (int i = Math.Max(0, end - phrase.Length); i <= at; i++) if (Same(text, i, phrase)) return true;
            return false;
        }

        private static bool Same(string text, int at, string word) { return String.Compare(text, at, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0; }
        private static bool Contains(string text, string word) { return text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0; }
        private static bool Joins(char c) { return Char.IsLetterOrDigit(c) || c == '-' || c == '_'; }

        private static bool IsLastWord(string text, int end)
        {
            for (; end < text.Length; end++) if (Char.IsLetterOrDigit(text[end])) return false;
            return true;
        }

        private static int SkipBlanksBack(string text, int at)
        {
            do at--; while (at >= 0 && (text[at] == ' ' || text[at] == '\t'));
            return at;
        }

        private static bool StartsSentence(string text, int at)
        {
            at = SkipBlanksBack(text, at);
            return at < 0 || ".!?:\"\n\r\u2026\u201C".IndexOf(text[at]) >= 0;
        }

        private static string WordBefore(string text, int at)
        {
            int end = SkipBlanksBack(text, at) + 1, start = end;
            while (start > 0 && (Char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '\'')) start--;
            return text.Substring(start, end - start);
        }

        private static string WordAfter(string text, int end)
        {
            int start = end;
            while (start < text.Length && (text[start] == ' ' || text[start] == '\t')) start++;
            int stop = start;
            while (stop < text.Length && Char.IsLetterOrDigit(text[stop])) stop++;
            return start == end ? "" : text.Substring(start, stop - start);
        }
    }
}
