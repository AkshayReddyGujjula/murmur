using System;

namespace Murmur.App.Core
{
    // Caret-aware spacing and capitalization for inserting a finished dictation at a known
    // caret. Pure and allocation-free unless the text actually needs a space or a lowered
    // first letter; never re-cases code, acronyms, the pronoun "I", weekdays/months or user
    // vocabulary terms.
    public static class CaretInsertionFormatter
    {
        private static readonly string[] ProperNames = {
            "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
            "January", "February", "March", "April", "May", "June", "July", "August",
            "September", "October", "November", "December"
        };

        // keepCapital: text goes on inside a spoken sentence, so a capital is not the one a transcript
        // starts with but belongs to the word.
        public static string FormatForCaret(string text, string textBeforeCaret, bool verbatim, TextRules rules = null, bool keepCapital = false)
        {
            if (verbatim || String.IsNullOrEmpty(text) || textBeforeCaret == null) return text;
            int len = textBeforeCaret.Length;
            if (len == 0) return text;

            int trimmedLen = len;
            while (trimmedLen > 0)
            {
                char tc = textBeforeCaret[trimmedLen - 1];
                if (tc == ' ' || tc == '\t' || tc == '\u00A0') trimmedLen--; // Chrome ends an edited line with a non-breaking space
                else break;
            }
            if (trimmedLen == 0) return text;
            bool hasTrailingSpace = trimmedLen < len;
            char boundary = textBeforeCaret[trimmedLen - 1];
            if (boundary == '\n' || boundary == '\r') return text;

            if (IsOpeningDelimiter(boundary))
            {
                if (boundary != '(' && boundary != '[' && boundary != '{') return text;
                if (!IsInsideDelimiterMidSentence(textBeforeCaret, trimmedLen - 1)) return text;
                if (keepCapital || !ShouldLowercaseFirstWord(text, rules)) return text;
                return LowercaseFirstChar(text);
            }

            if (boundary == '.' || boundary == '!' || boundary == '?')
            {
                bool prepend = !hasTrailingSpace && !char.IsWhiteSpace(text[0]) && !IsLeftAttachingPunctuation(text[0]);
                return prepend ? " " + text : text;
            }

            if (IsMidSentenceBoundary(boundary))
            {
                bool prepend = !hasTrailingSpace && !char.IsWhiteSpace(text[0]) && !IsLeftAttachingPunctuation(text[0]);
                bool lower = !keepCapital && ShouldLowercaseFirstWord(text, rules);
                if (!prepend && !lower) return text;
                if (prepend && lower)
                {
                    char[] chars = new char[text.Length + 1];
                    chars[0] = ' ';
                    chars[1] = char.ToLowerInvariant(text[0]);
                    text.CopyTo(1, chars, 2, text.Length - 1);
                    return new string(chars);
                }
                if (prepend) return " " + text;
                return LowercaseFirstChar(text);
            }
            return text;
        }

        private static bool IsOpeningDelimiter(char c)
        {
            return c == '(' || c == '[' || c == '{' || c == '"' || c == '\'' || c == '/' || c == '\\' || c == '-';
        }

        private static bool IsMidSentenceBoundary(char c)
        {
            return char.IsLetterOrDigit(c) || c == ',' || c == ';' || c == ':' || c == ')' || c == ']' || c == '}';
        }

        private static bool IsLeftAttachingPunctuation(char c)
        {
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':' || c == ')' || c == ']' || c == '}';
        }

        private static bool IsInsideDelimiterMidSentence(string textBeforeCaret, int delimiterIndex)
        {
            int i = delimiterIndex - 1;
            while (i >= 0 && (textBeforeCaret[i] == ' ' || textBeforeCaret[i] == '\t')) i--;
            if (i < 0) return false;
            char c = textBeforeCaret[i];
            return c != '\n' && c != '\r' && c != '.' && c != '!' && c != '?';
        }

        private static bool ShouldLowercaseFirstWord(string text, TextRules rules)
        {
            if (text.Length < 2) return false;
            if (!char.IsUpper(text[0]) || !char.IsLower(text[1])) return false;

            int tokenEnd = 2;
            while (tokenEnd < text.Length)
            {
                char c = text[tokenEnd];
                if (char.IsLetter(c))
                {
                    if (char.IsUpper(c)) return false;
                    tokenEnd++;
                    continue;
                }
                if ((c == '\'' || c == '’') && tokenEnd + 1 < text.Length && char.IsLetter(text[tokenEnd + 1]))
                {
                    tokenEnd++;
                    continue;
                }
                break;
            }

            if (tokenEnd < text.Length)
            {
                char next = text[tokenEnd];
                if (char.IsDigit(next) || next == '_' || next == '/' || next == '\\' || next == '-') return false;
                if (next == '.')
                {
                    if (tokenEnd + 1 < text.Length && (char.IsLetterOrDigit(text[tokenEnd + 1]) || text[tokenEnd + 1] == '_'))
                        return false;
                }
                else if (next == '\'' || next == '’')
                {
                    // contraction/possessive letters were consumed above; nothing extra to reject
                }
                else if (!char.IsWhiteSpace(next) && !IsWordEndPunctuation(next))
                {
                    return false;
                }
            }

            int baseLength = tokenEnd;
            for (int i = 1; i < tokenEnd; i++)
            {
                if (text[i] == '\'' || text[i] == '’') { baseLength = i; break; }
            }
            if (IsWeekdayOrMonth(text, baseLength)) return false;
            if (MatchesVocabularyTerm(text, baseLength, rules)) return false;
            return true;
        }

        private static bool IsWordEndPunctuation(char c)
        {
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':' ||
                c == ')' || c == ']' || c == '}' || c == '"' || c == '\'' || c == '’';
        }

        private static bool IsWeekdayOrMonth(string text, int length)
        {
            for (int i = 0; i < ProperNames.Length; i++)
            {
                string name = ProperNames[i];
                if (name.Length == length && string.Compare(text, 0, name, 0, length, StringComparison.OrdinalIgnoreCase) == 0)
                    return true;
            }
            return false;
        }

        private static bool MatchesVocabularyTerm(string text, int length, TextRules rules)
        {
            if (rules == null || rules.Vocabulary == null) return false;
            for (int i = 0; i < rules.Vocabulary.Count; i++)
            {
                VocabularyRule rule = rules.Vocabulary[i];
                if (rule == null || rule.Term == null || rule.Term.Length == 0) continue;
                if (rule.Term.Length == length &&
                    string.Compare(text, 0, rule.Term, 0, length, StringComparison.OrdinalIgnoreCase) == 0)
                    return true;
                int space = rule.Term.IndexOf(' ');
                if (space <= 0) continue;
                if (space == length && string.Compare(text, 0, rule.Term, 0, length, StringComparison.OrdinalIgnoreCase) == 0
                    && text.Length >= rule.Term.Length
                    && string.Compare(text, 0, rule.Term, 0, rule.Term.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    return true;
            }
            return false;
        }

        private static string LowercaseFirstChar(string text)
        {
            char lowered = char.ToLowerInvariant(text[0]);
            if (lowered == text[0]) return text;
            char[] chars = text.ToCharArray();
            chars[0] = lowered;
            return new string(chars);
        }
    }
}
