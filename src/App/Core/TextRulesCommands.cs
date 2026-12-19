using System;
using System.Collections.Generic;
using System.Text;

namespace Murmur.App.Core
{
    public enum VoiceCommand { NewLine, NewParagraph, ScratchThat, PressEnter }

    // A built-in voice command with its editable trigger phrases. A file without the
    // VoiceCommands key (or without one of the commands) gets the defaults below.
    public sealed class VoiceCommandRule
    {
        public VoiceCommand Command;
        public string[] Phrases;
        public bool Enabled = true;

        public static readonly VoiceCommand[] All = { VoiceCommand.NewLine, VoiceCommand.NewParagraph, VoiceCommand.ScratchThat, VoiceCommand.PressEnter };

        public static string[] DefaultPhrases(VoiceCommand command)
        {
            switch (command)
            {
                case VoiceCommand.NewLine: return new[] { "new line", "newline" };
                case VoiceCommand.NewParagraph: return new[] { "new paragraph" };
                case VoiceCommand.ScratchThat: return new[] { "scratch that" };
                default: return new[] { "press enter", "send" };
            }
        }

        public static string Label(VoiceCommand command)
        {
            switch (command)
            {
                case VoiceCommand.NewLine: return "New line";
                case VoiceCommand.NewParagraph: return "New paragraph";
                case VoiceCommand.ScratchThat: return "Scratch that";
                default: return "Press Enter";
            }
        }

        public static List<VoiceCommandRule> CreateDefaults()
        {
            List<VoiceCommandRule> list = new List<VoiceCommandRule>(All.Length);
            foreach (VoiceCommand command in All)
                list.Add(new VoiceCommandRule { Command = command, Phrases = DefaultPhrases(command), Enabled = true });
            return list;
        }

        internal static bool TryParseCommand(string value, out VoiceCommand command)
        {
            foreach (VoiceCommand candidate in All)
            {
                if (String.Equals(value, candidate.ToString(), StringComparison.OrdinalIgnoreCase)) { command = candidate; return true; }
            }
            command = VoiceCommand.NewLine;
            return false;
        }
    }

    // Finds voice commands in a transcript. A trigger counts only when it is a whole clause:
    // bounded by the start or end of the text, a line break, or . ! ? ; , followed by
    // whitespace. Case, surrounding punctuation and (with RemoveFillers) standalone fillers
    // are ignored. Pure and allocation-light: only clauses short enough to be a trigger are
    // normalised.
    internal sealed class VoiceCommandSet
    {
        internal const string LineBreak = "\r\n";

        private enum Action { NewLine, NewParagraph, ScratchThat, PressEnter, Insert }

        private sealed class Entry
        {
            public readonly Action Action;
            public readonly string Text;
            public Entry(Action action, string text) { Action = action; Text = text; }
        }

        // One piece of the output: text still to be cleaned up, or literal output.
        internal struct Piece
        {
            public readonly string Text;
            public readonly bool Literal;
            public Piece(string text, bool literal) { Text = text; Literal = literal; }
        }

        internal static readonly VoiceCommandSet Empty = new VoiceCommandSet();
        private static readonly string[] Fillers = { "um", "uh", "erm", "uhm", "er", "ah", "hmm" };

        private readonly Dictionary<string, Entry> phrases = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private int maxKeyLength;
        private bool skipFillers;

        internal bool IsEmpty { get { return phrases.Count == 0; } }

        // rules must already be Bounded(). Built-in commands win over snippet triggers.
        internal static VoiceCommandSet Build(TextRules rules)
        {
            VoiceCommandSet set = new VoiceCommandSet();
            set.skipFillers = rules.RemoveFillers;
            if (rules.ActiveVoiceCommands != null)
            {
                foreach (VoiceCommandRule rule in rules.ActiveVoiceCommands)
                {
                    if (rule == null || !rule.Enabled || rule.Phrases == null) continue;
                    Action action = rule.Command == VoiceCommand.NewLine ? Action.NewLine
                        : rule.Command == VoiceCommand.NewParagraph ? Action.NewParagraph
                        : rule.Command == VoiceCommand.ScratchThat ? Action.ScratchThat : Action.PressEnter;
                    foreach (string phrase in rule.Phrases) set.Add(phrase, new Entry(action, null));
                }
            }
            if (rules.Snippets != null)
            {
                foreach (SnippetRule snippet in rules.Snippets)
                    if (snippet != null && snippet.Enabled && snippet.Anywhere)
                        set.Add(snippet.Trigger, new Entry(Action.Insert, NormalizeLineEndings(snippet.Text)));
            }
            return set.IsEmpty ? Empty : set;
        }

        // Delivered text uses CRLF everywhere; snippets are stored with LF.
        internal static string NormalizeLineEndings(string text)
        {
            if (String.IsNullOrEmpty(text) || (text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0)) return text;
            StringBuilder result = new StringBuilder(text.Length + 8);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    result.Append("\r\n");
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                }
                else if (c == '\n') result.Append("\r\n");
                else result.Append(c);
            }
            return result.ToString();
        }

        private void Add(string phrase, Entry entry)
        {
            string key = Key(phrase, 0, phrase == null ? 0 : phrase.Length, false);
            if (String.IsNullOrEmpty(key) || phrases.ContainsKey(key)) return;
            phrases.Add(key, entry);
            if (key.Length > maxKeyLength) maxKeyLength = key.Length;
        }

        // Normalises the phrase in text[start, end): lowercase, words separated by one space,
        // hyphens as spaces. Returns null when it holds anything but letters, digits,
        // apostrophes, hyphens and whitespace (quotes, code, symbols are never commands).
        // With skipFillers, standalone fillers at either end are dropped.
        internal static string Key(string text, int start, int end, bool skipFillers)
        {
            if (text == null) return null;
            StringBuilder key = new StringBuilder(end - start);
            bool space = false;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (char.IsLetterOrDigit(c) || c == '\'' || c == '’')
                {
                    if (space && key.Length > 0) key.Append(' ');
                    space = false;
                    key.Append(c == '’' ? '\'' : char.ToLowerInvariant(c));
                }
                else if (char.IsWhiteSpace(c) || c == '-') space = true;
                else return null;
            }
            if (!skipFillers || key.Length == 0) return key.ToString();
            string value = key.ToString();
            int first = 0, last = value.Length;
            while (true)
            {
                int wordEnd = value.IndexOf(' ', first);
                if (wordEnd < 0 || wordEnd > last) wordEnd = last;
                if (wordEnd == last || !IsFiller(value, first, wordEnd)) break;
                first = wordEnd + 1;
            }
            while (last > first)
            {
                int wordStart = value.LastIndexOf(' ', last - 1, last - first) + 1;
                if (wordStart <= first || !IsFiller(value, wordStart, last)) break;
                last = wordStart - 1;
            }
            if (IsFiller(value, first, last)) return "";
            return first == 0 && last == value.Length ? value : value.Substring(first, last - first);
        }

        private static bool IsFiller(string value, int start, int end)
        {
            int length = end - start;
            foreach (string filler in Fillers)
                if (filler.Length == length && String.CompareOrdinal(value, start, filler, 0, length) == 0) return true;
            return false;
        }

        // Clause boundary: a line break, or . ! ? ; , followed by whitespace, the end,
        // or trailing sentence punctuation (. ! ?) reaching whitespace or the end.
        private static bool IsBoundary(string text, int i)
        {
            char c = text[i];
            if (c == '\r' || c == '\n') return true;
            if (c != '.' && c != '!' && c != '?' && c != ';' && c != ',') return false;
            int j = i + 1;
            if (c == '.' || c == '!' || c == '?')
            {
                while (j < text.Length && (text[j] == '.' || text[j] == '!' || text[j] == '?')) j++;
            }
            return j == text.Length || char.IsWhiteSpace(text[j]);
        }

        // Splits text at commands. Returns null when there is no command (the caller then
        // processes the text as before). Text pieces still need clean-up; literal pieces
        // (line breaks, snippet text) are output as is.
        internal List<Piece> Split(string text, out bool pressEnter, out bool hasLineBreakCommand)
        {
            pressEnter = false;
            hasLineBreakCommand = false;
            if (IsEmpty || String.IsNullOrEmpty(text)) return null;
            List<Piece> pieces = null;
            StringBuilder current = null;
            int copied = 0;     // text[copied, clauseStart) still has to be appended to current
            int capitalizeFrom = -1;  // after "scratch that": capitalise the next word from here
            int length = text.Length;
            int clauseStart = 0;
            while (clauseStart <= length)
            {
                int clauseEnd = clauseStart;
                while (clauseEnd < length && !IsBoundary(text, clauseEnd)) clauseEnd++;
                int next = clauseEnd < length ? clauseEnd + 1 : length + 1;
                Entry entry = Match(text, clauseStart, clauseEnd);
                if (entry != null && entry.Action == Action.PressEnter && !OnlyNoiseAfter(text, next)) entry = null;
                if (entry != null)
                {
                    if (pieces == null) { pieces = new List<Piece>(4); current = new StringBuilder(text.Length); }
                    current.Append(text, copied, clauseStart - copied);
                    if (capitalizeFrom >= 0) Capitalize(current, capitalizeFrom);
                    capitalizeFrom = -1;
                    Flush(pieces, current);
                    switch (entry.Action)
                    {
                        case Action.NewLine:
                            pieces.Add(new Piece(LineBreak, true));
                            hasLineBreakCommand = true;
                            break;
                        case Action.NewParagraph:
                            pieces.Add(new Piece(LineBreak + LineBreak, true));
                            hasLineBreakCommand = true;
                            break;
                        case Action.Insert: pieces.Add(new Piece(entry.Text, true)); break;
                        case Action.PressEnter:
                            pressEnter = true;
                            // OnlyNoiseAfter already verified everything after next is whitespace,
                            // punctuation or fillers; consume it so stray punctuation never leaks.
                            copied = length;
                            clauseStart = length + 1;
                            continue;
                        default: if (Scratch(pieces, current)) capitalizeFrom = current.Length; break;
                    }
                    copied = Math.Min(next, length);
                }
                clauseStart = next;
            }
            if (pieces == null) return null;
            current.Append(text, copied, length - copied);
            if (capitalizeFrom >= 0) Capitalize(current, capitalizeFrom);
            Flush(pieces, current);
            return pieces;
        }

        // The first command in text[0, end), matched exactly as Split does, or -1. closed: its closing
        // punctuation is there, so more words can no longer turn it into ordinary speech.
        internal int FindFirst(string text, out int end, out bool closed)
        {
            end = -1;
            closed = false;
            if (IsEmpty || String.IsNullOrEmpty(text)) return -1;
            for (int start = 0; start < text.Length; start = end)
            {
                end = start;
                while (end < text.Length && !IsBoundary(text, end)) end++;
                closed = end < text.Length;
                if (closed) end++;
                Entry entry = Match(text, start, closed ? end - 1 : end);
                if (entry == null) continue;
                if (entry.Action != Action.PressEnter) return start;
                // "Send" is a command only at the very end of a take, which is not known yet.
                closed = false;
                if (OnlyNoiseAfter(text, end)) return start;
            }
            return -1;
        }

        private Entry Match(string text, int start, int end)
        {
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            // Fillers can add a few characters around a trigger; anything longer is ordinary speech.
            if (end == start || end - start > maxKeyLength + (skipFillers ? 24 : 0)) return null;
            string key = Key(text, start, end, skipFillers);
            Entry entry;
            return key != null && key.Length > 0 && phrases.TryGetValue(key, out entry) ? entry : null;
        }

        // Only whitespace, punctuation and (with RemoveFillers) fillers remain from index on.
        private bool OnlyNoiseAfter(string text, int index)
        {
            if (index >= text.Length) return true;
            for (int i = index; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c) || char.IsPunctuation(c)) continue;
                if (!skipFillers || !char.IsLetter(c)) return false;
                int end = i;
                while (end < text.Length && char.IsLetter(text[end])) end++;
                string word = text.Substring(i, end - i).ToLowerInvariant();
                if (!IsFiller(word, 0, word.Length)) return false;
                i = end - 1;
            }
            return true;
        }

        // Ends the current text piece. A comma or semicolon left dangling before the command
        // is dropped; sentence punctuation is kept.
        private static void Flush(List<Piece> pieces, StringBuilder current)
        {
            TrimEnd(current);
            if (current.Length > 0 && (current[current.Length - 1] == ',' || current[current.Length - 1] == ';'))
            {
                current.Length--;
                TrimEnd(current);
            }
            int start = 0;
            while (start < current.Length && char.IsWhiteSpace(current[start])) start++;
            if (start < current.Length) pieces.Add(new Piece(current.ToString(start, current.Length - start), false));
            current.Clear();
        }

        // Removes the last item: a line break or inserted text, else the last sentence of the
        // preceding text (a sentence holding only fillers does not count). Returns whether the
        // next text should start with a capital because the removed sentence did.
        private bool Scratch(List<Piece> pieces, StringBuilder current)
        {
            if (pieces.Count == 0) return false;
            Piece last = pieces[pieces.Count - 1];
            pieces.RemoveAt(pieces.Count - 1);
            if (last.Literal) return false;
            string remaining = last.Text;
            bool upper = false;
            for (int attempt = 0; attempt < 2 && remaining.Length > 0; attempt++)
            {
                int cut = LastSentenceStart(remaining);
                string removed = remaining.Substring(cut);
                remaining = remaining.Substring(0, cut).TrimEnd();
                int letter = 0;
                while (letter < removed.Length && !char.IsLetter(removed[letter])) letter++;
                upper = letter < removed.Length && char.IsUpper(removed[letter]);
                if (!skipFillers || !OnlyNoiseAfter(removed, 0)) break;
            }
            // Text continues the remaining sentence, so later words join it.
            if (remaining.Length > 0) current.Append(remaining).Append(' ');
            return upper && (remaining.Length == 0 || EndsSentence(remaining));
        }

        private static int LastSentenceStart(string text)
        {
            int end = text.Length;
            while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || text[end - 1] == '.' || text[end - 1] == '!' || text[end - 1] == '?')) end--;
            for (int i = end - 1; i >= 0; i--)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || ((c == '.' || c == '!' || c == '?') && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])))
                    return i + 1;
            }
            return 0;
        }

        private static bool EndsSentence(string text)
        {
            char c = text[text.Length - 1];
            return c == '.' || c == '!' || c == '?';
        }

        // Capitalises the first word from index on when it is a plain lowercase word (not code
        // such as file.cs or snake_case).
        private static void Capitalize(StringBuilder text, int index)
        {
            int i = index;
            while (i < text.Length && !char.IsLetterOrDigit(text[i])) i++;
            if (i == text.Length) return;
            int end = i;
            while (end < text.Length && char.IsLetter(text[end])) end++;
            for (int j = i; j < end; j++) if (!char.IsLower(text[j])) return;
            if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_' || (text[end] == '.' && end + 1 < text.Length && char.IsLetter(text[end + 1])))) return;
            text[i] = char.ToUpperInvariant(text[i]);
        }

        private static void TrimEnd(StringBuilder text)
        {
            int end = text.Length;
            while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
            text.Length = end;
        }

        // Joins cleaned pieces: line breaks join tightly, other neighbours get one space.
        internal static string Join(List<string> parts, List<bool> literal)
        {
            StringBuilder result = new StringBuilder();
            bool previousBreak = true;
            for (int i = 0; i < parts.Count; i++)
            {
                string part = parts[i];
                if (String.IsNullOrEmpty(part)) continue;
                bool isBreak = literal[i] && part.Trim().Length == 0;
                if (result.Length > 0 && !previousBreak && !isBreak &&
                    !char.IsWhiteSpace(result[result.Length - 1]) && !char.IsWhiteSpace(part[0])) result.Append(' ');
                result.Append(part);
                previousBreak = isBreak || (literal[i] && part.EndsWith("\n", StringComparison.Ordinal));
            }
            return result.ToString();
        }
    }
}
