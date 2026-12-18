using System;
using System.Collections.Generic;

namespace Murmur.App.Core
{
    // List-compatible result with both Count and Length plus an implicit string[] conversion
    // so callers can pass it straight to TextPipeline context APIs.
    public sealed class ContextTermList : List<string>
    {
        public ContextTermList() { }

        public int Length
        {
            get { return Count; }
        }

        public static implicit operator string[](ContextTermList list)
        {
            return list == null ? null : list.ToArray();
        }
    }

    // Extracts high-signal technical identifiers from a window title and surrounding document
    // text, strictly in memory. Never logs or persists any of the input.
    public static class ContextVocabularyExtractor
    {
        private const int MaxInputChars = 32768;
        private const int MaxTokenLength = 64;
        private const int DefaultMaxTerms = 48;

        private static readonly HashSet<string> AcronymStopWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "I", "A", "AM", "PM", "OK",
            "THE", "AND", "FOR", "YOU", "ARE", "NOT", "BUT", "ALL", "ANY", "CAN", "HAD", "HER",
            "WAS", "ONE", "OUR", "OUT", "DAY", "GET", "HAS", "HIM", "HIS", "HOW", "MAN", "NEW",
            "NOW", "OLD", "SEE", "TWO", "WAY", "WHO", "ITS", "LET", "PUT", "SAY", "SHE", "TOO",
            "USE", "YES", "YET", "MAY", "OFF", "PER", "VIA", "THIS", "THAT", "WITH", "FROM",
            "HAVE", "WILL", "WHEN", "WHAT", "THEY", "THEM", "THEN", "THAN", "ONLY", "ALSO",
            "INTO", "OVER", "SUCH", "EACH", "MOST", "SOME", "MORE", "BEEN", "WERE", "SAID",
            "MADE", "FIND", "LONG", "DOWN", "BACK", "MUCH", "EVEN", "STILL", "BEING", "OTHER",
            "AFTER", "BEFORE", "WHERE", "WHICH", "WHILE", "ABOUT", "WOULD", "COULD", "SHOULD",
            "THERE", "THESE", "THOSE", "THEIR", "EVERY", "NEVER", "ALWAYS", "MUST", "JUST",
            "LIKE", "WANT", "NEED", "KNOW", "TIME", "GOOD", "BEST", "NEXT", "LAST", "WEEK",
            "YEAR", "TODAY", "MONDAY", "TUESDAY", "WEDNESDAY", "THURSDAY", "FRIDAY", "SATURDAY",
            "SUNDAY", "JANUARY", "FEBRUARY", "MARCH", "APRIL", "JUNE", "JULY", "AUGUST",
            "SEPTEMBER", "OCTOBER", "NOVEMBER", "DECEMBER"
        };

        private static readonly HashSet<string> HyphenStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "well-known", "long-term", "short-term", "real-time", "high-level", "low-level",
            "up-to-date", "day-to-day", "state-of-the-art", "end-to-end", "part-time", "full-time",
            "open-source", "built-in", "follow-up", "check-in", "in-depth", "on-the-go",
            "out-of-the-box", "first-class", "world-class", "next-generation", "well-being",
            "self-service", "e-mail", "co-worker", "re-enter", "non-profit", "pre-owned",
            "so-called", "high-quality", "low-cost", "cost-effective", "user-friendly",
            "easy-to-use", "step-by-step", "one-on-one", "face-to-face", "by-the-way",
            "up-and-running", "all-in-one", "fast-paced", "user-facing", "time-consuming", "cost-saving",
            "decision-making", "problem-solving", "high-impact", "low-risk", "self-contained", "well-designed",
            "short-lived", "long-lasting", "multi-step", "non-technical", "pre-existing", "one-time", "two-way",
            "three-dimensional", "old-fashioned", "middle-aged", "award-winning", "record-breaking", "co-founder",
            "mid-term", "semi-final"
        };

        private static readonly HashSet<string> DottedStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "e.g", "i.e", "a.m", "p.m", "u.s", "u.k", "et.al"
        };

        private static readonly string[] SecretPrefixes = {
            "sk-", "sk_", "ghp_", "gho_", "ghs_", "github_pat_", "xoxb-", "xoxa-", "xoxp-", "xoxr-",
            "AKIA", "AIza", "Bearer"
        };

        private static readonly string[] DomainTlds = {
            "com", "org", "net", "edu", "gov", "io", "dev", "ai", "co", "uk", "us", "ca", "au", "de", "fr",
            "app", "me", "info", "biz", "xyz", "online", "site", "tech", "cloud"
        };

        public static ContextTermList Extract(string windowTitle, string surroundingText, int maxTerms = DefaultMaxTerms)
        {
            ContextTermList terms = new ContextTermList();
            if (maxTerms <= 0) return terms;
            Dictionary<string, int> seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Scan(windowTitle, terms, seen, maxTerms);
            Scan(surroundingText, terms, seen, maxTerms);
            return terms;
        }

        private static void Scan(string source, ContextTermList terms, Dictionary<string, int> seen, int maxTerms)
        {
            if (String.IsNullOrEmpty(source)) return;
            int length = source.Length > MaxInputChars ? MaxInputChars : source.Length;
            int i = 0;
            bool skipNextToken = false;
            while (i < length)
            {
                while (i < length && char.IsWhiteSpace(source[i])) i++;
                if (i >= length) break;
                int chunkStart = i;
                while (i < length && !char.IsWhiteSpace(source[i])) i++;
                int chunkEnd = i;
                ScanChunk(source, chunkStart, chunkEnd, terms, seen, maxTerms, ref skipNextToken);
            }
        }

        private static void ScanChunk(string source, int chunkStart, int chunkEnd,
            ContextTermList terms, Dictionary<string, int> seen, int maxTerms, ref bool skipNextToken)
        {
            int start = chunkStart, end = chunkEnd;
            while (start < end && !char.IsLetterOrDigit(source[start])) start++;
            while (end > start && !char.IsLetterOrDigit(source[end - 1])) end--;
            if (start >= end) return;

            // Whole-chunk sensitive patterns: URLs, emails, assignments and obvious secrets.
            if (ContainsChar(source, start, end, '=') || ContainsChar(source, start, end, '@')
                || ContainsSequence(source, start, end, "://"))
            {
                return;
            }
            if (StartsWithIgnoreCase(source, start, end, "www.")) return;
            bool bearerChunk = true;
            for (int i = 0; i < 6; i++)
            {
                if (start + i >= end || AsciiLower(source[start + i]) != "bearer"[i]) { bearerChunk = false; break; }
            }
            if (bearerChunk && end - start == 6)
            {
                skipNextToken = true;
                return;
            }
            if (StartsWithAnySecretPrefix(source, start, end)) return;

            int pos = start;
            while (pos < end)
            {
                while (pos < end && !IsTokenChar(source[pos])) pos++;
                if (pos >= end) break;
                int tokenStart = pos;
                while (pos < end && IsTokenChar(source[pos])) pos++;
                int tokenEnd = pos;
                while (tokenStart < tokenEnd && IsLeadingOrTrailingSeparator(source[tokenStart])) tokenStart++;
                while (tokenEnd > tokenStart && IsLeadingOrTrailingSeparator(source[tokenEnd - 1])) tokenEnd--;
                if (tokenEnd - tokenStart < 2) continue;
                string token = source.Substring(tokenStart, tokenEnd - tokenStart);
                if (skipNextToken)
                {
                    skipNextToken = false;
                    continue;
                }
                if (String.Equals(token, "Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    skipNextToken = true;
                    continue;
                }
                if (StartsWithAnySecretPrefix(token, 0, token.Length)) continue;
                if (!IsHighSignalToken(token)) continue;

                int existingIndex;
                if (seen.TryGetValue(token, out existingIndex))
                {
                    if (CasingScore(token) > CasingScore(terms[existingIndex]))
                        terms[existingIndex] = token;
                    continue;
                }
                if (terms.Count >= maxTerms) continue;
                seen.Add(token, terms.Count);
                terms.Add(token);
            }
        }

        private static bool IsHighSignalToken(string token)
        {
            int len = token.Length;
            if (len < 2 || len > MaxTokenLength) return false;
            if (IsUnsafeOrRandomToken(token)) return false;

            bool hasLetter = false, hasDigit = false, hasUpper = false, hasLower = false;
            bool hasDot = false, hasUnderscore = false, hasHyphen = false;
            for (int i = 0; i < len; i++)
            {
                char c = token[i];
                if (c >= 'a' && c <= 'z') { hasLetter = true; hasLower = true; }
                else if (c >= 'A' && c <= 'Z') { hasLetter = true; hasUpper = true; }
                else if (c >= '0' && c <= '9') hasDigit = true;
                else if (c == '.') hasDot = true;
                else if (c == '_') hasUnderscore = true;
                else if (c == '-') hasHyphen = true;
            }
            if (!hasLetter) return false;

            if (hasDot)
            {
                if (IsVersionToken(token)) return true;
                if (DottedStopWords.Contains(token)) return false;
                if (IsFilenameToken(token)) return true;
                if ((hasHyphen || hasUnderscore) && hasDigit && len >= 4) return true;
                return false;
            }

            if (hasUnderscore || hasHyphen)
                return IsSnakeOrKebabToken(token, hasUnderscore, hasHyphen, hasDigit);

            if (hasDigit)
                return IsTagToken(token, hasUpper, hasLower);

            if (!hasUpper) return false;
            if (!hasLower) return IsAllowedAcronym(token);
            return IsCamelOrPascalToken(token);
        }

        private static bool IsVersionToken(string token)
        {
            int len = token.Length;
            int i = 0;
            bool vPrefix = len > 1 && (token[0] == 'v' || token[0] == 'V') && IsAsciiDigit(token[1]);
            if (vPrefix) i = 1;
            if (i >= len || !IsAsciiDigit(token[i])) return false;
            int dots = 0;
            while (i < len)
            {
                char c = token[i];
                if (IsAsciiDigit(c)) { i++; continue; }
                if (c == '.')
                {
                    dots++;
                    i++;
                    if (i >= len || !IsAsciiDigit(token[i])) return false;
                    continue;
                }
                return false;
            }
            if (dots < 1) return false;
            return vPrefix || dots >= 2;
        }

        private static bool IsFilenameToken(string token)
        {
            int len = token.Length;
            if (len < 3) return false;
            int segmentCount = 0;
            int segStart = 0;
            for (int i = 0; i <= len; i++)
            {
                if (i == len || token[i] == '.')
                {
                    int segLen = i - segStart;
                    if (segLen == 0) return false;
                    bool isFirst = segmentCount == 0;
                    bool isLast = i == len;
                    if (isFirst && !IsAsciiLetter(token[segStart])) return false;
                    if (isLast && segmentCount >= 1)
                    {
                        if (segLen > 8) return false;
                        for (int j = segStart; j < i; j++)
                            if (!IsAsciiLetterOrDigit(token[j])) return false;
                        if (IsDomainTld(token, segStart, i)) return false;
                    }
                    else
                    {
                        for (int j = segStart; j < i; j++)
                        {
                            char c = token[j];
                            if (!IsAsciiLetterOrDigit(c) && c != '_' && c != '-') return false;
                        }
                    }
                    segmentCount++;
                    segStart = i + 1;
                }
            }
            return segmentCount >= 2;
        }

        private static bool IsDomainTld(string token, int start, int end)
        {
            int len = end - start;
            for (int i = 0; i < DomainTlds.Length; i++)
            {
                string tld = DomainTlds[i];
                if (tld.Length == len && string.Compare(token, start, tld, 0, len, StringComparison.OrdinalIgnoreCase) == 0)
                    return true;
            }
            return false;
        }

        private static bool IsSnakeOrKebabToken(string token, bool hasUnderscore, bool hasHyphen, bool hasDigit)
        {
            int len = token.Length;
            if (HyphenStopWords.Contains(token)) return false;
            int segments = 0;
            int segStart = 0;
            for (int i = 0; i <= len; i++)
            {
                if (i == len || token[i] == '_' || token[i] == '-')
                {
                    int segLen = i - segStart;
                    if (segLen == 0) return false;
                    for (int j = segStart; j < i; j++)
                        if (!IsAsciiLetterOrDigit(token[j])) return false;
                    segments++;
                    segStart = i + 1;
                }
            }
            if (segments < 2) return false;
            if (hasDigit) return true;
            return hasUnderscore || hasHyphen;
        }

        private static bool IsTagToken(string token, bool hasUpper, bool hasLower)
        {
            if (!hasUpper || token.Length < 3) return false;
            int runs = 0;
            int lastKind = 0;
            int digits = 0;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                int kind = IsAsciiDigit(c) ? 1 : 2;
                if (kind == 1) digits++;
                if (kind != lastKind) { runs++; lastKind = kind; }
            }
            if (runs > 4) return false;
            if (token.Length > 12 && runs > 2) return false;
            if (digits >= 4 && hasLower && token.Length > 6) return false;
            return true;
        }

        private static bool IsAllowedAcronym(string token)
        {
            int len = token.Length;
            if (len < 2 || len > 8) return false;
            for (int i = 0; i < len; i++)
                if (token[i] < 'A' || token[i] > 'Z') return false;
            return !AcronymStopWords.Contains(token);
        }

        private static bool IsCamelOrPascalToken(string token)
        {
            if (token.Length < 3) return false;
            bool internalUpper = false;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (c >= 'A' && c <= 'Z')
                {
                    if (i > 0 && i + 1 < token.Length) internalUpper = true;
                }
            }
            // "GitHub", "PyTorch", "OAuth" and "iOS" (upper after a lower) are all identifiers;
            // a plain title-case word like "Today" has only its first letter uppercase.
            if (internalUpper) return true;
            for (int i = 1; i < token.Length; i++)
            {
                char c = token[i];
                if (c >= 'A' && c <= 'Z')
                {
                    char prev = token[i - 1];
                    if (prev >= 'a' && prev <= 'z') return true;
                }
            }
            return false;
        }

        private static bool IsUnsafeOrRandomToken(string token)
        {
            if (StartsWithAnySecretPrefix(token, 0, token.Length)) return true;
            int digits = 0, upper = 0, lower = 0, hex = 0, transitions = 0;
            char previousKind = '\0';
            bool allHexOrSeparator = true;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (c >= '0' && c <= '9') digits++;
                else if (c >= 'A' && c <= 'Z') upper++;
                else if (c >= 'a' && c <= 'z') lower++;
                bool isHexChar = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (isHexChar) hex++;
                if (!isHexChar && c != '-' && c != '_' && c != '.') allHexOrSeparator = false;
                char kind = (c >= 'a' && c <= 'z') ? 'l' : (c >= 'A' && c <= 'Z') ? 'u' : (c >= '0' && c <= '9') ? 'd' : 's';
                if (kind != previousKind)
                {
                    if (previousKind != '\0' && (kind == 'l' || kind == 'u') && (previousKind == 'l' || previousKind == 'u'))
                        transitions++;
                    previousKind = kind;
                }
            }
            if (token.Length >= 8 && hex == token.Length) return true;
            bool hasSeparator = token.IndexOf('_') >= 0 || token.IndexOf('-') >= 0 || token.IndexOf('.') >= 0;
            if (token.Length > 24)
            {
                if (!hasSeparator)
                {
                    if (digits > 0 && upper > 0 && lower > 0) return true;
                    if (digits >= 2) return true;
                    if (upper >= 2 && lower >= 2 && transitions >= token.Length / 3) return true;
                    return false;
                }
                if (allHexOrSeparator && digits > 0) return true;
                int letters = upper + lower;
                if (letters > 0 && digits * 3 >= letters && upper > 0 && lower > 0) return true;
                if (upper >= 4 && digits >= 2) return true;
            }
            return false;
        }

        private static int CasingScore(string token)
        {
            int upper = 0, lower = 0, transitions = 0;
            char previous = '\0';
            bool hasDigitOrSeparator = false;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                char kind;
                if (c >= 'A' && c <= 'Z') { upper++; kind = 'u'; }
                else if (c >= 'a' && c <= 'z') { lower++; kind = 'l'; }
                else
                {
                    if (c >= '0' && c <= '9') hasDigitOrSeparator = true;
                    if (c == '_' || c == '-' || c == '.') hasDigitOrSeparator = true;
                    previous = '\0';
                    continue;
                }
                if (previous != '\0' && previous != kind) transitions++;
                previous = kind;
            }
            int score = upper * 3 + lower + transitions * 2;
            if (upper > 0 && lower > 0) score += 2;
            if (upper > 1 && lower > 0) score += 6;
            if (hasDigitOrSeparator) score += 1;
            return score;
        }

        private static bool IsTokenChar(char c)
        {
            return IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '.';
        }

        private static bool IsLeadingOrTrailingSeparator(char c)
        {
            return c == '.' || c == '-' || c == '_';
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static bool IsAsciiDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static bool IsAsciiLetterOrDigit(char c)
        {
            return IsAsciiLetter(c) || IsAsciiDigit(c);
        }

        private static char AsciiLower(char c)
        {
            return (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
        }

        private static bool ContainsChar(string text, int start, int end, char value)
        {
            for (int i = start; i < end; i++)
                if (text[i] == value) return true;
            return false;
        }

        private static bool ContainsSequence(string text, int start, int end, string value)
        {
            int limit = end - value.Length;
            for (int i = start; i <= limit; i++)
            {
                bool match = true;
                for (int j = 0; j < value.Length; j++)
                    if (text[i + j] != value[j]) { match = false; break; }
                if (match) return true;
            }
            return false;
        }

        private static bool StartsWithIgnoreCase(string text, int start, int end, string value)
        {
            if (end - start < value.Length) return false;
            for (int i = 0; i < value.Length; i++)
                if (AsciiLower(text[start + i]) != value[i]) return false;
            return true;
        }

        private static bool StartsWithAnySecretPrefix(string text, int start, int end)
        {
            for (int p = 0; p < SecretPrefixes.Length; p++)
            {
                string prefix = SecretPrefixes[p];
                if (end - start < prefix.Length) continue;
                bool match = true;
                for (int i = 0; i < prefix.Length; i++)
                {
                    char a = text[start + i];
                    char b = prefix[i];
                    if (a >= 'a' && a <= 'z') a = (char)(a - 32);
                    if (b >= 'a' && b <= 'z') b = (char)(b - 32);
                    if (a != b) { match = false; break; }
                }
                if (match) return true;
            }
            return false;
        }
    }
}
