using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Update
{
    // A small strict JSON (RFC 8259) reader so the tray never loads System.Web.Extensions.
    // Objects become Dictionary<string, object> (duplicate keys rejected), arrays List<object>,
    // integers long, other numbers double, plus string, bool and null. Anything malformed,
    // too deep or followed by trailing text throws InvalidDataException.
    public static class StrictJson
    {
        private const int MaxDepth = 32;

        public static object Parse(string text)
        {
            if (text == null) throw new InvalidDataException("No JSON.");
            int position = 0;
            SkipSpace(text, ref position);
            object value = ReadValue(text, ref position, 0);
            SkipSpace(text, ref position);
            if (position != text.Length) throw Fail("Trailing text after JSON.");
            return value;
        }

        // Strict UTF-8 (a BOM is not allowed: RFC 8259 says senders must not add one).
        public static object Parse(byte[] utf8)
        {
            string text;
            try { text = new UTF8Encoding(false, true).GetString(utf8); }
            catch (ArgumentException) { throw Fail("JSON is not valid UTF-8."); }
            return Parse(text);
        }

        public static Dictionary<string, object> ParseObject(byte[] utf8)
        {
            Dictionary<string, object> result = Parse(utf8) as Dictionary<string, object>;
            if (result == null) throw Fail("Expected a JSON object.");
            return result;
        }

        public static string GetString(Dictionary<string, object> obj, string key)
        {
            object value;
            if (!obj.TryGetValue(key, out value) || !(value is string)) throw Fail("Missing text field " + key + ".");
            return (string)value;
        }

        public static string GetOptionalString(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj.TryGetValue(key, out value) ? value as string : null;
        }

        public static long GetLong(Dictionary<string, object> obj, string key)
        {
            object value;
            if (!obj.TryGetValue(key, out value) || !(value is long)) throw Fail("Missing whole-number field " + key + ".");
            return (long)value;
        }

        public static bool GetBool(Dictionary<string, object> obj, string key, bool fallback)
        {
            object value;
            if (!obj.TryGetValue(key, out value) || value == null) return fallback;
            if (!(value is bool)) throw Fail("Field " + key + " must be true or false.");
            return (bool)value;
        }

        public static List<object> GetArray(Dictionary<string, object> obj, string key)
        {
            object value;
            if (!obj.TryGetValue(key, out value) || !(value is List<object>)) throw Fail("Missing list field " + key + ".");
            return (List<object>)value;
        }

        private static InvalidDataException Fail(string message)
        {
            return new InvalidDataException(message);
        }

        private static void SkipSpace(string s, ref int i)
        {
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
        }

        private static object ReadValue(string s, ref int i, int depth)
        {
            if (depth > MaxDepth) throw Fail("JSON is nested too deeply.");
            if (i >= s.Length) throw Fail("Unexpected end of JSON.");
            char c = s[i];
            if (c == '{') return ReadObject(s, ref i, depth + 1);
            if (c == '[') return ReadArray(s, ref i, depth + 1);
            if (c == '"') return ReadString(s, ref i);
            if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber(s, ref i);
            if (Literal(s, ref i, "true")) return true;
            if (Literal(s, ref i, "false")) return false;
            if (Literal(s, ref i, "null")) return null;
            throw Fail("Unexpected character in JSON.");
        }

        private static bool Literal(string s, ref int i, string word)
        {
            if (String.CompareOrdinal(s, i, word, 0, word.Length) != 0 || i + word.Length > s.Length) return false;
            i += word.Length;
            return true;
        }

        private static Dictionary<string, object> ReadObject(string s, ref int i, int depth)
        {
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
            i++;
            SkipSpace(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return result; }
            while (true)
            {
                SkipSpace(s, ref i);
                if (i >= s.Length || s[i] != '"') throw Fail("Expected a field name.");
                string key = ReadString(s, ref i);
                SkipSpace(s, ref i);
                if (i >= s.Length || s[i] != ':') throw Fail("Expected ':' in JSON object.");
                i++;
                SkipSpace(s, ref i);
                object value = ReadValue(s, ref i, depth);
                if (result.ContainsKey(key)) throw Fail("Duplicate JSON field " + key + ".");
                result.Add(key, value);
                SkipSpace(s, ref i);
                if (i >= s.Length) throw Fail("Unexpected end of JSON.");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return result; }
                throw Fail("Expected ',' or '}' in JSON object.");
            }
        }

        private static List<object> ReadArray(string s, ref int i, int depth)
        {
            List<object> result = new List<object>();
            i++;
            SkipSpace(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return result; }
            while (true)
            {
                SkipSpace(s, ref i);
                result.Add(ReadValue(s, ref i, depth));
                SkipSpace(s, ref i);
                if (i >= s.Length) throw Fail("Unexpected end of JSON.");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return result; }
                throw Fail("Expected ',' or ']' in JSON array.");
            }
        }

        private static string ReadString(string s, ref int i)
        {
            i++; // opening quote
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                if (i >= s.Length) throw Fail("Unterminated JSON string.");
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c < 0x20) throw Fail("Control character in JSON string.");
                if (c != '\\') { sb.Append(c); continue; }
                if (i >= s.Length) throw Fail("Unterminated JSON escape.");
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw Fail("Bad JSON unicode escape.");
                        int code;
                        if (!Int32.TryParse(s.Substring(i, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                            throw Fail("Bad JSON unicode escape.");
                        sb.Append((char)code);
                        i += 4;
                        break;
                    default: throw Fail("Bad JSON escape.");
                }
            }
        }

        private static object ReadNumber(string s, ref int i)
        {
            int start = i;
            if (s[i] == '-') i++;
            if (i >= s.Length) throw Fail("Bad JSON number.");
            if (s[i] == '0') i++;
            else if (s[i] >= '1' && s[i] <= '9') { while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++; }
            else throw Fail("Bad JSON number.");
            bool integer = true;
            if (i < s.Length && s[i] == '.')
            {
                integer = false;
                i++;
                if (i >= s.Length || s[i] < '0' || s[i] > '9') throw Fail("Bad JSON number.");
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            }
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                integer = false;
                i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                if (i >= s.Length || s[i] < '0' || s[i] > '9') throw Fail("Bad JSON number.");
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            }
            string token = s.Substring(start, i - start);
            long whole;
            if (integer && Int64.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out whole)) return whole;
            double real;
            if (!Double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out real) || Double.IsInfinity(real))
                throw Fail("Bad JSON number.");
            return real;
        }
    }
}
