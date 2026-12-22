using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Murmur.App.Core
{
    public sealed class ReplacementRule
    {
        public string From;
        public string To;
        public bool Enabled = true;
    }

    public sealed class VocabularyRule
    {
        public string Term;
        public string[] SoundsLike;
        public bool Enabled = true;
    }

    public sealed class SnippetRule
    {
        public string Trigger;
        public string Text;
        public bool Enabled = true;
        public bool Anywhere;   // also expands when said as its own sentence inside a dictation
    }

    public sealed class TextRules
    {
        internal const int MaxEntries = 2000;
        internal const int MaxAliases = 16;
        internal const int MaxPhraseLength = 200;
        internal const int MaxSnippetLength = 4000;
        internal const int MaxFileBytes = 16 * 1024 * 1024;
        private const int MaxJsonDepth = 16;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string[] EmptyAliases = new string[0];
        private static readonly string[] Help = {
            "Rules are applied to completed dictation. Enabled defaults to true. Add entries to the matching list.",
            "Replacements example: {\"From\":\"murmur app\",\"To\":\"Murmur\",\"Enabled\":true}",
            "Vocabulary example: {\"Term\":\"PyTorch\",\"SoundsLike\":[\"pie torch\"],\"Enabled\":true}",
            "Snippets example: {\"Trigger\":\"my signature\",\"Text\":\"Thanks,\\nAlex\",\"Enabled\":true,\"Anywhere\":false}",
            "VoiceCommands: NewLine, NewParagraph, ScratchThat and PressEnter, each with its Phrases. They and FixSelfCorrections count only with UseVoiceCommands true. A command works only when said as its own sentence or clause."
        };

        public bool Verbatim;
        public bool RemoveFillers = true;
        // The one switch for voice commands and spoken corrections, off unless the user turns it on.
        // While it is off VoiceCommands and FixSelfCorrections only keep their saved values.
        public bool UseVoiceCommands;
        public bool FixSelfCorrections = true;
        public bool FuzzyVocabulary = true;
        public bool FormatTechnicalText = true;
        public PunctuationMode PunctuationMode = PunctuationMode.Balanced;
        public List<ReplacementRule> Replacements = new List<ReplacementRule>();
        public List<VocabularyRule> Vocabulary = new List<VocabularyRule>();
        public List<SnippetRule> Snippets = new List<SnippetRule>();
        public List<VoiceCommandRule> VoiceCommands = VoiceCommandRule.CreateDefaults();

        // What the pipeline and the live guard act on.
        internal List<VoiceCommandRule> ActiveVoiceCommands { get { return UseVoiceCommands ? VoiceCommands : null; } }
        internal bool ActiveSelfCorrections { get { return UseVoiceCommands && FixSelfCorrections; } }

        public static TextRules Load(string path, AppLog log = null)
        {
            TextRules rules;
            TryLoad(path, log, out rules);
            return rules;
        }

        internal static bool TryLoad(string path, AppLog log, out TextRules rules)
        {
            rules = new TextRules();
            try
            {
                using (FileStream file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (StreamReader reader = new StreamReader(file, Utf8))
                {
                    if (file.Length > MaxFileBytes) throw new InvalidDataException();
                    string error;
                    if (TryParse(reader.ReadToEnd(), out rules, out error)) return true;
                    if (log != null) log.Error(error, null);
                    return false;
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error)
            {
                if (log != null) log.Error("Could not read word rules (" + error.GetType().Name + ").", null);
                return false;
            }
            return true;
        }

        public static bool TryParse(string json, out TextRules rules, out string error)
        {
            try
            {
                TextRules loaded = JsonReader.Parse(json);
                if (loaded == null) throw new InvalidDataException();
                rules = loaded.Bounded();
                error = null;
                return true;
            }
            catch (InvalidDataException)
            {
                rules = new TextRules();
                error = "Word rules are not valid JSON.";
                return false;
            }
        }

        public void Save(string path)
        {
            TextRules rules = Bounded();
            int estimatedChars = 512 + rules.Replacements.Count * 64 + rules.Vocabulary.Count * 64 + rules.Snippets.Count * 96;
            StringBuilder json = new StringBuilder(estimatedChars);
            json.AppendLine("{");
            json.Append("  \"_help\": [");
            for (int i = 0; i < Help.Length; i++)
            {
                if (i > 0) json.Append(',');
                AppendJsonString(json, Help[i]);
            }
            json.AppendLine("],");
            json.Append("  \"Verbatim\": ").Append(rules.Verbatim ? "true" : "false").AppendLine(",");
            json.Append("  \"RemoveFillers\": ").Append(rules.RemoveFillers ? "true" : "false").AppendLine(",");
            json.Append("  \"UseVoiceCommands\": ").Append(rules.UseVoiceCommands ? "true" : "false").AppendLine(",");
            json.Append("  \"FixSelfCorrections\": ").Append(rules.FixSelfCorrections ? "true" : "false").AppendLine(",");
            json.Append("  \"FuzzyVocabulary\": ").Append(rules.FuzzyVocabulary ? "true" : "false").AppendLine(",");
            json.Append("  \"FormatTechnicalText\": ").Append(rules.FormatTechnicalText ? "true" : "false").AppendLine(",");
            json.Append("  \"PunctuationMode\": ");
            AppendJsonString(json, rules.PunctuationMode.ToString());
            json.AppendLine(",");

            AppendReplacements(json, rules.Replacements).AppendLine(",");
            AppendVocabulary(json, rules.Vocabulary).AppendLine(",");
            AppendSnippets(json, rules.Snippets).AppendLine(",");
            AppendVoiceCommands(json, rules.VoiceCommands).AppendLine();
            json.AppendLine("}");

            byte[] bytes = Utf8.GetBytes(json.ToString());
            if (bytes.Length > MaxFileBytes) throw new InvalidDataException("Word rules are too large.");

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                AtomicFile.ReplaceWithRetry(temp, path);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static StringBuilder AppendReplacements(StringBuilder json, List<ReplacementRule> entries)
        {
            json.Append("  \"Replacements\": [");
            for (int i = 0; i < entries.Count; i++)
            {
                ReplacementRule rule = entries[i];
                if (i == 0) json.AppendLine();
                else json.AppendLine(",");
                json.Append("    {\"From\":");
                AppendJsonString(json, rule.From);
                json.Append(",\"To\":");
                AppendJsonString(json, rule.To);
                json.Append(",\"Enabled\":");
                json.Append(rule.Enabled ? "true}" : "false}");
            }
            if (entries.Count > 0) json.AppendLine().Append("  ");
            return json.Append(']');
        }

        private static StringBuilder AppendVocabulary(StringBuilder json, List<VocabularyRule> entries)
        {
            json.Append("  \"Vocabulary\": [");
            for (int i = 0; i < entries.Count; i++)
            {
                VocabularyRule rule = entries[i];
                if (i == 0) json.AppendLine();
                else json.AppendLine(",");
                json.Append("    {\"Term\":");
                AppendJsonString(json, rule.Term);
                json.Append(",\"SoundsLike\":[");
                if (rule.SoundsLike != null)
                {
                    for (int j = 0; j < rule.SoundsLike.Length; j++)
                    {
                        if (j > 0) json.Append(',');
                        AppendJsonString(json, rule.SoundsLike[j]);
                    }
                }
                json.Append("],\"Enabled\":");
                json.Append(rule.Enabled ? "true}" : "false}");
            }
            if (entries.Count > 0) json.AppendLine().Append("  ");
            return json.Append(']');
        }

        private static StringBuilder AppendSnippets(StringBuilder json, List<SnippetRule> entries)
        {
            json.Append("  \"Snippets\": [");
            for (int i = 0; i < entries.Count; i++)
            {
                SnippetRule rule = entries[i];
                if (i == 0) json.AppendLine();
                else json.AppendLine(",");
                json.Append("    {\"Trigger\":");
                AppendJsonString(json, rule.Trigger);
                json.Append(",\"Text\":");
                AppendJsonString(json, rule.Text);
                json.Append(",\"Enabled\":");
                json.Append(rule.Enabled ? "true" : "false");
                json.Append(",\"Anywhere\":");
                json.Append(rule.Anywhere ? "true}" : "false}");
            }
            if (entries.Count > 0) json.AppendLine().Append("  ");
            return json.Append(']');
        }

        private static StringBuilder AppendVoiceCommands(StringBuilder json, List<VoiceCommandRule> entries)
        {
            json.Append("  \"VoiceCommands\": [");
            for (int i = 0; i < entries.Count; i++)
            {
                VoiceCommandRule rule = entries[i];
                if (i == 0) json.AppendLine();
                else json.AppendLine(",");
                json.Append("    {\"Command\":");
                AppendJsonString(json, rule.Command.ToString());
                json.Append(",\"Phrases\":[");
                for (int j = 0; j < rule.Phrases.Length; j++)
                {
                    if (j > 0) json.Append(',');
                    AppendJsonString(json, rule.Phrases[j]);
                }
                json.Append("],\"Enabled\":");
                json.Append(rule.Enabled ? "true}" : "false}");
            }
            if (entries.Count > 0) json.AppendLine().Append("  ");
            return json.Append(']');
        }

        private static void AppendJsonString(StringBuilder sb, string value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }
            sb.Append('"');
            int start = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c >= 0x20 && c != '"' && c != '\\') continue;
                if (i > start) sb.Append(value, start, i - start);
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        sb.Append("\\u00");
                        sb.Append(HexDigit((c >> 4) & 0xF));
                        sb.Append(HexDigit(c & 0xF));
                        break;
                }
                start = i + 1;
            }
            if (start < value.Length) sb.Append(value, start, value.Length - start);
            sb.Append('"');
        }

        private static char HexDigit(int nibble)
        {
            return (char)(nibble < 10 ? ('0' + nibble) : ('a' + nibble - 10));
        }

        internal TextRules Bounded()
        {
            TextRules rules = new TextRules {
                Verbatim = Verbatim, RemoveFillers = RemoveFillers,
                UseVoiceCommands = UseVoiceCommands, FixSelfCorrections = FixSelfCorrections, FuzzyVocabulary = FuzzyVocabulary,
                FormatTechnicalText = FormatTechnicalText, PunctuationMode = PunctuationMode
            };
            if (!Enum.IsDefined(typeof(PunctuationMode), rules.PunctuationMode))
                rules.PunctuationMode = PunctuationMode.Balanced;
            if (Replacements != null)
            {
                int limit = Math.Min(Replacements.Count, MaxEntries);
                if (limit > 0) rules.Replacements.Capacity = limit;
                for (int i = 0; i < limit; i++)
                {
                    ReplacementRule rule = Replacements[i];
                    if (rule != null && IsPhrase(rule.From) && rule.To != null && rule.To.Length <= MaxSnippetLength)
                        rules.Replacements.Add(rule);
                }
            }
            if (Vocabulary != null)
            {
                int limit = Math.Min(Vocabulary.Count, MaxEntries);
                if (limit > 0) rules.Vocabulary.Capacity = limit;
                for (int i = 0; i < limit; i++)
                {
                    VocabularyRule rule = Vocabulary[i];
                    if (rule == null || !IsPhrase(rule.Term)) continue;
                    string[] aliases = EmptyAliases;
                    if (rule.SoundsLike != null && rule.SoundsLike.Length > 0)
                    {
                        int aliasLimit = Math.Min(rule.SoundsLike.Length, MaxAliases);
                        int valid = 0;
                        for (int j = 0; j < aliasLimit; j++)
                            if (IsPhrase(rule.SoundsLike[j])) valid++;
                        if (valid > 0)
                        {
                            aliases = new string[valid];
                            int dst = 0;
                            for (int j = 0; j < aliasLimit; j++)
                                if (IsPhrase(rule.SoundsLike[j])) aliases[dst++] = rule.SoundsLike[j];
                        }
                    }
                    rules.Vocabulary.Add(new VocabularyRule {
                        Term = rule.Term, Enabled = rule.Enabled, SoundsLike = aliases
                    });
                }
            }
            if (Snippets != null)
            {
                int limit = Math.Min(Snippets.Count, MaxEntries);
                if (limit > 0) rules.Snippets.Capacity = limit;
                for (int i = 0; i < limit; i++)
                {
                    SnippetRule rule = Snippets[i];
                    if (rule != null && IsPhrase(rule.Trigger) && rule.Text != null && rule.Text.Length <= MaxSnippetLength &&
                        !string.IsNullOrWhiteSpace(rule.Text))
                        rules.Snippets.Add(rule);
                }
            }
            // Exactly one entry per built-in command, in a fixed order; missing ones get defaults.
            rules.VoiceCommands = new List<VoiceCommandRule>(VoiceCommandRule.All.Length);
            foreach (VoiceCommand command in VoiceCommandRule.All)
            {
                VoiceCommandRule found = null;
                if (VoiceCommands != null)
                    foreach (VoiceCommandRule rule in VoiceCommands)
                        if (rule != null && rule.Command == command) { found = rule; break; }
                string[] phrases = found == null || found.Phrases == null ? VoiceCommandRule.DefaultPhrases(command) : BoundedPhrases(found.Phrases);
                rules.VoiceCommands.Add(new VoiceCommandRule { Command = command, Phrases = phrases, Enabled = found == null || found.Enabled });
            }
            return rules;
        }

        public static bool IsCommonEnglishWord(string word)
        {
            return TextPipeline.IsCommonEnglishWord(word);
        }

        private static string[] BoundedPhrases(string[] phrases)
        {
            List<string> valid = new List<string>(Math.Min(phrases.Length, MaxAliases));
            for (int i = 0; i < phrases.Length && valid.Count < MaxAliases; i++)
                if (IsPhrase(phrases[i])) valid.Add(phrases[i].Trim());
            return valid.Count == 0 ? EmptyAliases : valid.ToArray();
        }

        private static bool IsPhrase(string value)
        {
            return value != null && value.Length <= MaxPhraseLength && !string.IsNullOrWhiteSpace(value);
        }

        // Strict, lightweight JSON parser for TextRules without loading System.Web.Extensions.
        private struct JsonReader
        {
            private readonly string text;
            private int pos;
            private StringBuilder scratch;

            private JsonReader(string text)
            {
                this.text = text;
                pos = 0;
                scratch = null;
            }

            internal static TextRules Parse(string json)
            {
                if (json == null || json.Length > MaxFileBytes) throw new InvalidDataException();
                JsonReader reader = new JsonReader(json);
                reader.SkipWhitespace();
                if (reader.TryLiteral("null"))
                {
                    reader.SkipWhitespace();
                    if (reader.pos != reader.text.Length) throw new InvalidDataException();
                    return null;
                }
                TextRules rules = reader.ReadRootObject();
                reader.SkipWhitespace();
                if (reader.pos != reader.text.Length) throw new InvalidDataException();
                return rules;
            }

            private TextRules ReadRootObject()
            {
                Expect('{');
                TextRules rules = new TextRules();
                SkipWhitespace();
                if (Peek() == '}') { pos++; return rules; }
                while (true)
                {
                    string key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();
                    if (string.Equals(key, "Verbatim", StringComparison.OrdinalIgnoreCase))
                        rules.Verbatim = ReadBool();
                    else if (string.Equals(key, "RemoveFillers", StringComparison.OrdinalIgnoreCase))
                        rules.RemoveFillers = ReadBool();
                    else if (string.Equals(key, "UseVoiceCommands", StringComparison.OrdinalIgnoreCase))
                        rules.UseVoiceCommands = ReadBool();
                    else if (string.Equals(key, "FixSelfCorrections", StringComparison.OrdinalIgnoreCase))
                        rules.FixSelfCorrections = ReadBool();
                    else if (string.Equals(key, "FuzzyVocabulary", StringComparison.OrdinalIgnoreCase))
                        rules.FuzzyVocabulary = ReadBool();
                    else if (string.Equals(key, "FormatTechnicalText", StringComparison.OrdinalIgnoreCase))
                        rules.FormatTechnicalText = ReadBool();
                    else if (string.Equals(key, "PunctuationMode", StringComparison.OrdinalIgnoreCase))
                    {
                        string modeText = ReadNullableString();
                        try
                        {
                            PunctuationMode parsedMode = (PunctuationMode)Enum.Parse(typeof(PunctuationMode), modeText, true);
                            if (Enum.IsDefined(typeof(PunctuationMode), parsedMode))
                                rules.PunctuationMode = parsedMode;
                        }
                        catch (ArgumentException) { }
                        catch (OverflowException) { }
                    }
                    else if (string.Equals(key, "Replacements", StringComparison.OrdinalIgnoreCase))
                        rules.Replacements = ReadReplacementList();
                    else if (string.Equals(key, "Vocabulary", StringComparison.OrdinalIgnoreCase))
                        rules.Vocabulary = ReadVocabularyList();
                    else if (string.Equals(key, "Snippets", StringComparison.OrdinalIgnoreCase))
                        rules.Snippets = ReadSnippetList();
                    else if (string.Equals(key, "VoiceCommands", StringComparison.OrdinalIgnoreCase))
                        rules.VoiceCommands = ReadVoiceCommandList();
                    else
                        SkipValue(1);

                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == '}') { pos++; return rules; }
                    throw new InvalidDataException();
                }
            }

            private List<ReplacementRule> ReadReplacementList()
            {
                if (TryLiteral("null")) return null;
                Expect('[');
                List<ReplacementRule> list = new List<ReplacementRule>();
                SkipWhitespace();
                if (Peek() == ']') { pos++; return list; }
                while (true)
                {
                    if (TryLiteral("null")) list.Add(null);
                    else list.Add(ReadReplacement());
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == ']') { pos++; return list; }
                    throw new InvalidDataException();
                }
            }

            private ReplacementRule ReadReplacement()
            {
                Expect('{');
                ReplacementRule rule = new ReplacementRule();
                SkipWhitespace();
                if (Peek() == '}') { pos++; return rule; }
                while (true)
                {
                    string key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();
                    if (string.Equals(key, "From", StringComparison.OrdinalIgnoreCase)) rule.From = ReadNullableString();
                    else if (string.Equals(key, "To", StringComparison.OrdinalIgnoreCase)) rule.To = ReadNullableString();
                    else if (string.Equals(key, "Enabled", StringComparison.OrdinalIgnoreCase)) rule.Enabled = ReadBool();
                    else SkipValue(3);
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == '}') { pos++; return rule; }
                    throw new InvalidDataException();
                }
            }

            private List<VocabularyRule> ReadVocabularyList()
            {
                if (TryLiteral("null")) return null;
                Expect('[');
                List<VocabularyRule> list = new List<VocabularyRule>();
                SkipWhitespace();
                if (Peek() == ']') { pos++; return list; }
                while (true)
                {
                    if (TryLiteral("null")) list.Add(null);
                    else list.Add(ReadVocabulary());
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == ']') { pos++; return list; }
                    throw new InvalidDataException();
                }
            }

            private VocabularyRule ReadVocabulary()
            {
                Expect('{');
                VocabularyRule rule = new VocabularyRule();
                SkipWhitespace();
                if (Peek() == '}') { pos++; return rule; }
                while (true)
                {
                    string key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();
                    if (string.Equals(key, "Term", StringComparison.OrdinalIgnoreCase)) rule.Term = ReadNullableString();
                    else if (string.Equals(key, "SoundsLike", StringComparison.OrdinalIgnoreCase)) rule.SoundsLike = ReadStringArray();
                    else if (string.Equals(key, "Enabled", StringComparison.OrdinalIgnoreCase)) rule.Enabled = ReadBool();
                    else SkipValue(3);
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == '}') { pos++; return rule; }
                    throw new InvalidDataException();
                }
            }

            private List<SnippetRule> ReadSnippetList()
            {
                if (TryLiteral("null")) return null;
                Expect('[');
                List<SnippetRule> list = new List<SnippetRule>();
                SkipWhitespace();
                if (Peek() == ']') { pos++; return list; }
                while (true)
                {
                    if (TryLiteral("null")) list.Add(null);
                    else list.Add(ReadSnippet());
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == ']') { pos++; return list; }
                    throw new InvalidDataException();
                }
            }

            private SnippetRule ReadSnippet()
            {
                Expect('{');
                SnippetRule rule = new SnippetRule();
                SkipWhitespace();
                if (Peek() == '}') { pos++; return rule; }
                while (true)
                {
                    string key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();
                    if (string.Equals(key, "Trigger", StringComparison.OrdinalIgnoreCase)) rule.Trigger = ReadNullableString();
                    else if (string.Equals(key, "Text", StringComparison.OrdinalIgnoreCase)) rule.Text = ReadNullableString();
                    else if (string.Equals(key, "Enabled", StringComparison.OrdinalIgnoreCase)) rule.Enabled = ReadBool();
                    else if (string.Equals(key, "Anywhere", StringComparison.OrdinalIgnoreCase)) rule.Anywhere = ReadBool();
                    else SkipValue(3);
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == '}') { pos++; return rule; }
                    throw new InvalidDataException();
                }
            }

            // Unknown commands (from a newer version) are skipped; null leaves the defaults.
            private List<VoiceCommandRule> ReadVoiceCommandList()
            {
                if (TryLiteral("null")) return null;
                Expect('[');
                List<VoiceCommandRule> list = new List<VoiceCommandRule>();
                SkipWhitespace();
                if (Peek() == ']') { pos++; return list; }
                while (true)
                {
                    if (!TryLiteral("null"))
                    {
                        VoiceCommandRule rule = ReadVoiceCommand();
                        if (rule != null) list.Add(rule);
                    }
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == ']') { pos++; return list; }
                    throw new InvalidDataException();
                }
            }

            private VoiceCommandRule ReadVoiceCommand()
            {
                Expect('{');
                VoiceCommandRule rule = new VoiceCommandRule();
                bool known = false;
                SkipWhitespace();
                if (Peek() == '}') { pos++; return null; }
                while (true)
                {
                    string key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();
                    if (string.Equals(key, "Command", StringComparison.OrdinalIgnoreCase))
                    {
                        VoiceCommand command;
                        known = VoiceCommandRule.TryParseCommand(ReadNullableString(), out command);
                        rule.Command = command;
                    }
                    else if (string.Equals(key, "Phrases", StringComparison.OrdinalIgnoreCase)) rule.Phrases = ReadStringArray();
                    else if (string.Equals(key, "Enabled", StringComparison.OrdinalIgnoreCase)) rule.Enabled = ReadBool();
                    else SkipValue(3);
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == '}') { pos++; return known ? rule : null; }
                    throw new InvalidDataException();
                }
            }

            private string[] ReadStringArray()
            {
                if (TryLiteral("null")) return null;
                Expect('[');
                SkipWhitespace();
                if (Peek() == ']') { pos++; return EmptyAliases; }
                List<string> items = new List<string>(4);
                while (true)
                {
                    items.Add(ReadNullableString());
                    SkipWhitespace();
                    char next = Peek();
                    if (next == ',') { pos++; SkipWhitespace(); continue; }
                    if (next == ']') { pos++; return items.ToArray(); }
                    throw new InvalidDataException();
                }
            }

            private string ReadNullableString()
            {
                if (TryLiteral("null")) return null;
                return ReadString();
            }

            private string ReadString()
            {
                Expect('"');
                int start = pos;
                while (pos < text.Length)
                {
                    char c = text[pos];
                    if (c == '"')
                    {
                        string plain = text.Substring(start, pos - start);
                        pos++;
                        return plain;
                    }
                    if (c == '\\') break;
                    if (c < 0x20) throw new InvalidDataException();
                    pos++;
                }
                if (pos >= text.Length) throw new InvalidDataException();
                if (scratch == null) scratch = new StringBuilder(64);
                else scratch.Clear();
                if (pos > start) scratch.Append(text, start, pos - start);
                while (pos < text.Length)
                {
                    char c = text[pos++];
                    if (c == '"') return scratch.ToString();
                    if (c < 0x20) throw new InvalidDataException();
                    if (c != '\\') { scratch.Append(c); continue; }
                    if (pos >= text.Length) throw new InvalidDataException();
                    char esc = text[pos++];
                    switch (esc)
                    {
                        case '"': scratch.Append('"'); break;
                        case '\\': scratch.Append('\\'); break;
                        case '/': scratch.Append('/'); break;
                        case 'b': scratch.Append('\b'); break;
                        case 'f': scratch.Append('\f'); break;
                        case 'n': scratch.Append('\n'); break;
                        case 'r': scratch.Append('\r'); break;
                        case 't': scratch.Append('\t'); break;
                        case 'u':
                            if (pos + 4 > text.Length) throw new InvalidDataException();
                            int code = (HexValue(text[pos]) << 12) | (HexValue(text[pos + 1]) << 8)
                                | (HexValue(text[pos + 2]) << 4) | HexValue(text[pos + 3]);
                            pos += 4;
                            scratch.Append((char)code);
                            break;
                        default: throw new InvalidDataException();
                    }
                }
                throw new InvalidDataException();
            }

            private static int HexValue(char c)
            {
                if (c >= '0' && c <= '9') return c - '0';
                if (c >= 'a' && c <= 'f') return c - 'a' + 10;
                if (c >= 'A' && c <= 'F') return c - 'A' + 10;
                throw new InvalidDataException();
            }

            private bool ReadBool()
            {
                if (TryLiteral("true")) return true;
                if (TryLiteral("false")) return false;
                throw new InvalidDataException();
            }

            private void SkipValue(int depth)
            {
                if (depth > MaxJsonDepth) throw new InvalidDataException();
                SkipWhitespace();
                char c = Peek();
                if (c == '"') { ReadString(); return; }
                if (c == '{')
                {
                    pos++;
                    SkipWhitespace();
                    if (Peek() == '}') { pos++; return; }
                    while (true)
                    {
                        ReadString();
                        SkipWhitespace();
                        Expect(':');
                        SkipValue(depth + 1);
                        SkipWhitespace();
                        char next = Peek();
                        if (next == ',') { pos++; SkipWhitespace(); continue; }
                        if (next == '}') { pos++; return; }
                        throw new InvalidDataException();
                    }
                }
                if (c == '[')
                {
                    pos++;
                    SkipWhitespace();
                    if (Peek() == ']') { pos++; return; }
                    while (true)
                    {
                        SkipValue(depth + 1);
                        SkipWhitespace();
                        char next = Peek();
                        if (next == ',') { pos++; SkipWhitespace(); continue; }
                        if (next == ']') { pos++; return; }
                        throw new InvalidDataException();
                    }
                }
                if (TryLiteral("true") || TryLiteral("false") || TryLiteral("null")) return;
                SkipNumber();
            }

            private void SkipNumber()
            {
                if (pos < text.Length && text[pos] == '-') pos++;
                if (pos >= text.Length) throw new InvalidDataException();
                if (text[pos] == '0') pos++;
                else if (text[pos] >= '1' && text[pos] <= '9')
                {
                    while (pos < text.Length && text[pos] >= '0' && text[pos] <= '9') pos++;
                }
                else throw new InvalidDataException();
                if (pos < text.Length && text[pos] == '.')
                {
                    pos++;
                    if (pos >= text.Length || text[pos] < '0' || text[pos] > '9') throw new InvalidDataException();
                    while (pos < text.Length && text[pos] >= '0' && text[pos] <= '9') pos++;
                }
                if (pos < text.Length && (text[pos] == 'e' || text[pos] == 'E'))
                {
                    pos++;
                    if (pos < text.Length && (text[pos] == '+' || text[pos] == '-')) pos++;
                    if (pos >= text.Length || text[pos] < '0' || text[pos] > '9') throw new InvalidDataException();
                    while (pos < text.Length && text[pos] >= '0' && text[pos] <= '9') pos++;
                }
            }

            private void SkipWhitespace()
            {
                while (pos < text.Length)
                {
                    char c = text[pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                    else break;
                }
            }

            private char Peek()
            {
                if (pos >= text.Length) throw new InvalidDataException();
                return text[pos];
            }

            private void Expect(char expected)
            {
                if (pos >= text.Length || text[pos] != expected) throw new InvalidDataException();
                pos++;
            }

            private bool TryLiteral(string literal)
            {
                if (pos + literal.Length > text.Length) return false;
                for (int i = 0; i < literal.Length; i++)
                    if (text[pos + i] != literal[i]) return false;
                pos += literal.Length;
                return true;
            }
        }
    }

    // A snapshot of the rules. Apply uses only local state, including for fuzzy matching.
    public sealed class TextPipeline
    {
        private const RegexOptions WordOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const int MaxFuzzyReplacements = 3;
        private const int MaxBacktickDelimiter = 8;
        private const string SpeechWord = @"\p{L}[\p{L}\p{M}]*(?:['’][\p{L}\p{M}]+)*";
        private const string CapitalizedNameWord = @"(?=(?-i:\p{Lu}))(?!I(?![\w'’]))" + SpeechWord;
        private const string Months = "january|february|march|april|may|june|july|august|september|october|november|december";
        private const string Weekdays = "monday|tuesday|wednesday|thursday|friday|saturday|sunday";
        private const string DayOfMonth = @"\d{1,2}(?:st|nd|rd|th)?";
        private const string NumberWords = "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen " +
            "sixteen seventeen eighteen nineteen twenty thirty forty fifty sixty seventy eighty ninety hundred thousand million billion trillion";
        private const string NumericToken = @"(?<![\w+-])[+-]?\p{Nd}+";
        private const string TimeSuffix = @"[ \t]*(?i:[ap](?:\.?m)\b\.?)";
        private const string PathTail = @"[^\s<>""'`“”‘’]";
        private const string TechnicalTld = "com|org|net|io|dev|ai|co|uk|edu|gov";
        private const string DomainLabel = @"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?";
        private const string TechnicalStart = @"(?<![\w@./\\:+-])";
        private const string TechnicalEnd = @"(?![\w@/\\:#%'-]|’|\.[\w.-]|,\d|\?\S)";

        // Lazy regexes: avoid static initialization cost until actually required.
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly object RegexInitLock = new object();
        private static volatile Regex hyphenStuttersRegex;
        private static volatile Regex correctionsAnchoredRegex;
        private static volatile Regex protectedTextAnchoredRegex;
        private static volatile Regex technicalTextAnchoredRegex;
        private static volatile Regex spokenNumberRegex;

        private static Regex GetHyphenStuttersRegex()
        {
            Regex r = hyphenStuttersRegex;
            if (r != null) return r;
            lock (RegexInitLock)
            {
                if (hyphenStuttersRegex == null)
                    hyphenStuttersRegex = new Regex(@"(?<![\w'’-])(?<fragment>[\p{L}\p{M}]+)-[ \t]+(?=\k<fragment>)", WordOptions, MatchTimeout);
                return hyphenStuttersRegex;
            }
        }

        private static string BuildNumberPhrasePattern()
        {
            string numberWord = "(?:" + NumberWords.Replace(' ', '|') + @")(?![\w'’])";
            return numberWord +
                @"(?:(?:[ \t-]+|(?<=hundred|thousand|million|billion|trillion)[ \t]+and[ \t]+)" + numberWord + @"){0,5}";
        }

        private static Regex GetCorrectionsAnchoredRegex()
        {
            Regex r = correctionsAnchoredRegex;
            if (r != null) return r;
            lock (RegexInitLock)
            {
                if (correctionsAnchoredRegex == null)
                {
                    string name = CapitalizedNameWord + @"(?:[ \t]+" + CapitalizedNameWord + "){1,2}";
                    string correctionItem = @"(?:[+-]?\p{Nd}+|" + BuildNumberPhrasePattern() + "|" + name + "|" + SpeechWord + ")";
                    correctionsAnchoredRegex = new Regex(
                        @"\G(?<![\w'’+/-])(?<before>" + correctionItem + @")[ \t]*" +
                        @"(?:,[ \t]*(?<shortReply>no[ \t]+wait[ \t]*,[ \t]*actually)(?:[ \t]*,[ \t]*|[ \t]+)" +
                        @"|(?<shortReply>[.!])[ \t]+(?:no|(?<sorry>sorry)|i[ \t]+mean)[ \t]*,[ \t]*" +
                        @"|,[ \t]*(?:no(?:[ \t]+wait)?|(?<sorry>sorry)|i[ \t]+mean|actually)[ \t]*,[ \t]*(?![ \t]|actually(?![\w'’])))" +
                        @"(?=(?<after>" + correctionItem + @")(?![\w'’+/-])(?(shortReply)[ \t]*(?=[.!?](?!\w)|\r?\n|\z)))", WordOptions, MatchTimeout);
                }
                return correctionsAnchoredRegex;
            }
        }

        private static Regex GetProtectedTextAnchoredRegex()
        {
            Regex r = protectedTextAnchoredRegex;
            if (r != null) return r;
            lock (RegexInitLock)
            {
                if (protectedTextAnchoredRegex == null)
                {
                    protectedTextAnchoredRegex = new Regex(
                        @"\G(?:(?<quoted>""(?:\\[^\r\n]|[^""\\])*""|“[^”]*”|‘(?:’(?=\w)|[^’])*’(?!\w)" +
                        @"|(?<!\w)'(?:\\[^\r\n]|'(?=\w)|[^'\\\r\n])*'(?!\w))" +
                        @"|(?<![\w@])[\w.!#$%&'*+/=?^_{}`|~\-]+@[\w\-]+(?:\.[\w\-]+)+(?![\w@])" +
                        @"|(?<!\w)(?i:[a-z][a-z0-9+.\-]*://|www\.)" + PathTail + "+" +
                        @"|(?<!\w)(?:[a-zA-Z]:[/\\]|(?:\.\.?|~)?/|\\\\|[\w.\-]+[/\\])" + PathTail + "*" +
                        @"|(?<![\w@.-])(?i:(?:[a-z0-9-]+\.)+(?:com|org|net|edu|gov|io|dev|app|ai|me|co|uk|us|ca|au|de))(?![\w-]|\.[\w-])" +
                        @"(?:/" + PathTail + "*|[?:#]" + PathTail + "+)?" +
                        @"|(?<![\w@.-])(?=[\w.-]*\p{L})(?:\.[\w-]+|[\w-]+\.[\w-]+)(?:\.[\w-]+)*(?![\w-]|\.[\w-])" +
                        @"|(?<![\w@.-])(?i:localhost):[0-9]+(?!\w)" +
                        @"|(?<![\w-])-(?:-[\w-]+|\p{L}[\w-]*)(?:=" + PathTail + "+)?" +
                        @"|(?<!\w)(?=[\w]*[\p{L}\p{Nd}])\w*_\w*(?!\w)" +
                        @"|(?<!\w)(?=\w*\p{Ll})\p{L}[\p{L}\p{M}\p{Nd}]*\p{Lu}[\p{L}\p{M}\p{Nd}]*(?!\w)" +
                        @"|(?<!\w)(?i:[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})(?!\w)" +
                        @"|(?<!\w)(?i:(?:0x[0-9a-f]+|(?=[0-9a-f]*[0-9])(?=[0-9a-f]*[a-f])[0-9a-f]{7,}))(?!\w)" +
                        @"|(?<!\w)(?i:(?:(?:" + Weekdays + @"),?[ \t]+)?(?:(?:" + Months + @")[ \t]+" + DayOfMonth +
                            @"(?:,?[ \t]+\d{4})?|" + DayOfMonth + @"[ \t]+(?:" + Months + @"))|(?:" + Weekdays + @")[ \t]+" + DayOfMonth + @")(?!\w)" +
                        @"|(?<!\w)\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:[Zz]|[+-]\d{2}:?\d{2})?(?!\w)" +
                        "|" + NumericToken + @"(?:[.,:/-]\p{Nd}+)+(?:" + TimeSuffix + @"|%)?(?!\w)" +
                        "|" + NumericToken + "(?:" + TimeSuffix + "|%)" +
                        "|(?<integer>" + NumericToken + @")(?!\w))", RegexOptions.CultureInvariant, MatchTimeout);
                }
                return protectedTextAnchoredRegex;
            }
        }

        private static Regex GetTechnicalTextAnchoredRegex()
        {
            Regex r = technicalTextAnchoredRegex;
            if (r != null) return r;
            lock (RegexInitLock)
            {
                if (technicalTextAnchoredRegex == null)
                {
                    technicalTextAnchoredRegex = new Regex(
                        @"\G" + TechnicalStart + @"(?:(?<host>(?i:localhost))[ \t]+(?<port>[0-9]+)" +
                        @"|(?<=\A|[.!?][ \t]+|\n[ \t]*|\b(?i:to|email|mail|at)[ \t]+)" +
                        @"(?<name>[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)[ \t]+(?i:at)[ \t]+(?<domain>(?i:(?:" + DomainLabel + @"\.)+(?:" + TechnicalTld + @")))" +
                        @"|(?<label>" + DomainLabel + @")[ \t]+(?i:dot)[ \t]+(?<tld>(?i:" + TechnicalTld + @")))" + TechnicalEnd,
                        RegexOptions.CultureInvariant, MatchTimeout);
                }
                return technicalTextAnchoredRegex;
            }
        }

        private static Regex GetSpokenNumberRegex()
        {
            Regex r = spokenNumberRegex;
            if (r != null) return r;
            lock (RegexInitLock)
            {
                if (spokenNumberRegex == null)
                    spokenNumberRegex = new Regex(@"\A" + BuildNumberPhrasePattern() + @"\z", WordOptions, MatchTimeout);
                return spokenNumberRegex;
            }
        }

        // The 2,500 most frequent ASCII words in google-10000-english.
        // https://github.com/first20hours/google-10000-english (derived from the Google Web Trillion Word Corpus).
        // Built lazily on first fuzzy lookup so startup and idle memory pay nothing when unused.
        private const string CommonWordsData =
            "a ability able about above abstract abuse ac academic accept acceptance accepted access accessories accommodation " +
            "according account accounting accounts across act action actions active activities activity actual actually ad add " +
            "added addition additional address admin administration administrative ads adult adults advance advanced advantage " +
            "adventure advertise advertisement advertising advice affairs affiliate affiliates africa african after again against " +
            "age agencies agency agent agents ago agree agreement aid aids air airport al album alert all allow allowed allows " +
            "almost alone along already also alternative although always am amateur amazon america american among amount an anal " +
            "analysis and angeles animal animals announcements annual anonymous another answer answers anti any anyone anything " +
            "apartments apparel appear appears apple applicable application applications applied apply approach appropriate " +
            "approval approved approximately apr april ar architecture archive archives are area areas argument arizona army " +
            "around art article articles artist artists arts as asia asian ask asked ass assembly assessment assistance assistant " +
            "associate associated associates association at atlanta atom attack attention attorney au auction auctions audio aug " +
            "august australia australian author authority authors auto automatically automotive availability available ave avenue " +
            "average avoid award awards away az b baby back background bad bag balance ball band bank bar base baseball based " +
            "basic basis basket basketball battery bay be beach bear beautiful beauty became because become bed been before began " +
            "begin beginning behavior behind being believe below benefit benefits best better between beyond bible bid big bill " +
            "bin binding birth bit black block blog blogs blood blue board boards boat bob body bondage book books born boston " +
            "both bottom box boy boys brain branch brand brands break breakfast breast bridge brief bring british brother brought " +
            "brown browse browser budget bug build building built bus bush business businesses but button buy buyer buying by c " +
            "ca cable calendar california call called calls came camera cameras camp campaign campus can canada canadian cancer " +
            "canon capacity capital car card cards care career careers carolina carry cars cart case cases cash casino cast cat " +
            "catalog categories category cause cc cd cds cell cells center centers central centre century certain certificate " +
            "certified chain chair challenge chance change changed changes changing channel chapter character characters charge " +
            "charges charles chart chat cheap check chemical chicago chief child children china chinese choice choose chris " +
            "christian christmas church cities city civil claim claims class classes classic classical classifieds clean clear " +
            "clearly click client clients clinical clips close closed clothing club clubs cm cnet co coast cock code codes coffee " +
            "cold collection college color colorado columbia column com come comes coming command comment comments commerce " +
            "commercial commission committee common communication communications communities community companies company compare " +
            "compared comparison competition complete completed completely complex compliance component components comprehensive " +
            "computer computers computing condition conditions conference configuration congress connect connection consider " +
            "considered construction consumer contact contacts contains content contents context continue continued contract " +
            "control cool copy copyright core corner corporate corporation correct cost costs could council count counter " +
            "countries country county couple course courses court cover coverage covered covers create created creating creative " +
            "credit credits creek crime criminal criteria critical cross ct cultural culture cum cup currency current currently " +
            "custom customer customers cut cvs d da daily dakota damage dance dark data database date dates dating dave david day " +
            "days dc de dead deal deals death debt dec december decided decision dedicated deep default defense define defined " +
            "definition degree del delete delivery demand department depth des described description design designated designed " +
            "designs desk desktop detail detailed details determine determined dev develop developed developer developing " +
            "development device devices di diamond dictionary did die died diego diet difference different difficult digital " +
            "dining direct direction directions directly director directory disc disclaimer discount discuss discussion " +
            "discussions disease disk display distance distribution district division dj do doctor document documentation " +
            "documents does dog doing dollar dollars domain domestic done door double down download downloads dr draft dream " +
            "drive driver driving drop drug drugs du due during duty dvd dvds e each earlier early earth easily east eastern easy " +
            "ebay economic economy ed edge edit edition editor education educational effect effective effects effort efforts eg " +
            "eight either el election electric electrical electronic electronics element elements else em email emergency " +
            "employee employees employment en enable end ended ending ends energy engine engineering england english enjoy " +
            "enlarge enough ensure enter enterprise entertainment entire entries entry environment environmental equal equipment " +
            "error errors especially essential est established estate estimated et etc eu eur europe european evaluation even " +
            "evening event events ever every everyone everything evidence ex example examples excellent except exchange executive " +
            "exercise existing expect expected experience expert experts express extended extension external extra eye eyes f " +
            "face facilities facility fact factor factors facts faculty failure fair faith fall falls false families family fan " +
            "fantasy faq far farm fashion fast fat father favorite fax feature featured features feb february federal fee feed " +
            "feedback feel fees feet felt female festival few fi fiction field fields figure file files fill film films filter " +
            "final finally finance financial find finding fine fire firm first fish fishing fit fitness five fix fixed fl flag " +
            "flash flat flight flights floor florida flow flower flowers focus follow following follows food foot football for " +
            "force forces ford foreign forest form format former forms fort forum forums forward found foundation four frame " +
            "framework france francisco free freedom french frequently fresh fri friday friend friendly friends from front ft " +
            "fuck fucking fuel full fully fun function functional functions fund funding funds funny furniture further future g " +
            "ga gain galleries gallery game games gamma garden gas gave gay gear gene general generally generated generation " +
            "george georgia german germany get gets getting gift gifts girl girls give given gives giving glass global gmt go " +
            "goal goals god goes going gold golden golf gone good goods google got government grade graduate grand grant graphic " +
            "graphics great greater green ground group groups growing growth guarantee guest guide guidelines guides guitar guy " +
            "guys h had hair half hall hand handle hands happy hard hardcore hardware harry has have having hawaii he head " +
            "headlines health hear heard hearing heart heat heavy held hello help helpful hentai her here hi high higher highest " +
            "highly hill him himself hire his historical history hit hits hold holiday holidays home homepage homes hong hope " +
            "horse hospital host hosting hot hotel hotels hour hours house housing houston how however hp hr html huge human i " +
            "ibm ice icon id idea ideas identified identify ie if ii iii il illinois im image images immediately impact " +
            "implementation important improve improvement in inc incest inch include included includes including income increase " +
            "increased independent index india indian indiana individual individuals industrial industry info information " +
            "informed initial inn input inside install installation installed instead institute institutions instructions " +
            "instruments insurance int integrated integration intended interactive interest interested interesting interests " +
            "interface internal international internet interview into introduction investment involved iowa ip ipod iraq ireland " +
            "iron is isbn island islands israel issue issued issues it italian italy item items its itself iv j jack jackson " +
            "james jan january japan japanese java jersey jesus jewelry jim job jobs joe john johnson join joined joint jones " +
            "journal jul july jump jun june just justice k kansas kb keep key keyword keywords kids kind kinds king kingdom kit " +
            "kitchen km know knowledge known kong l la lab label labor laboratory lack lake land language languages large larger " +
            "largest las laser last late later latest latin law laws lcd le lead leader leaders leadership leading league learn " +
            "learning least leather leave led lee left legal length lesbian less let letter letters level levels library license " +
            "life light lighting like likely limit limited line lines link links linux list listed listen listing listings lists " +
            "literature little live lives living llc load loan loans local located location locations log login logo london long " +
            "longer look looked looking looks lord los loss lost lot lots louis love low lower lowest ltd lyrics m ma mac machine " +
            "machines made magazine magazines magic mail mailing main maintain maintenance major make makes making male man " +
            "manage management manager manual manufacturer manufacturers manufacturing many map maps mar march marine mark market " +
            "marketing markets martin mary mass massachusetts master match matching material materials matter mature max maximum " +
            "may maybe mb md me mean means measure measures media medical medicine medium meet meeting meetings member members " +
            "membership memory men mental menu merchant message messages met metal method methods mexico mi michael michigan " +
            "microsoft mid middle might mike miles milf military million min mind mini minimum minister minnesota minute minutes " +
            "miscellaneous miss missing mission mix mm mo mobile mode model models modern modified module moment mon monday money " +
            "monitor monitoring month monthly months more morning mortgage most mother motion motor motorola mount mountain mouse " +
            "move moved movement movie movies moving mr ms msn much multi multimedia multiple museum music musical must my myself " +
            "n na naked name named names nation national native natural nature navigation nc ne near necessary need needed needs " +
            "net network networking networks never new news newsletter newsletters next nice night nj no nokia non none nor " +
            "normal north northern not note notes nothing notice nov november now nuclear nude number numbers nursing ny o object " +
            "objects obtained ocean oct october of off offer offered offering offers office officer official often oh ohio oil ok " +
            "old older on once one ones online only ontario open opening operating operation operations opinion opinions " +
            "opportunities opportunity option optional options or oral orange order orders oregon organization organizations " +
            "original os other others otherwise our out outdoor output outside over overall overview own owned owner owners p pa " +
            "pacific pack package packages page pages paid pain palm panel paper paperback papers parent parents paris park " +
            "parking part particular particularly parties partner partners parts party pass passed password past patch path " +
            "patient patients pattern paul pay payment payments paypal pc pdf peace pennsylvania people per percent perfect " +
            "performance perhaps period permission person personal personnel persons pet peter phase phentermine phone phones " +
            "photo photography photos php physical pic pick pics picture pictures piece pink place placed places plan planning " +
            "plans plant plants plastic platform play played player players playing please plus pm po pocket point points poker " +
            "police policies policy political politics pool poor pop popular population porn porno port portable position " +
            "positive possible post posted poster posters posts potential power powered powerful pp practice practices pre " +
            "premium prepared present presentation presented president press pressure pretty prev prevent previous price prices " +
            "pricing primary prime print printer printing prior priority privacy private pro probably problem problems procedure " +
            "procedures process processes processing produce produced product production products professional professionals " +
            "professor profile profit program programme programming programs progress project projects promote properties " +
            "property proposed protect protection protein provide provided provider providers provides providing pst public " +
            "publication publications published publisher publishing pubmed purchase purpose purposes pussy put q quality " +
            "quantity quarter queen question questions quick quickly quite quote quotes r race racing radio random range rank " +
            "rape rate rated rates rather rating ratings ray rd re reach read reader readers reading ready real really reason " +
            "reasons receive received recent recently recipes recommend recommendations recommended record records recovery red " +
            "reduce reference references regarding region regional register registered registration regular regulations related " +
            "relations relationship release released releases relevant religion religious remember remote remove rent rental " +
            "rentals repair replies reply report reported reporting reports republic request requests require required " +
            "requirements requires research reserve reserved resolution resort resource resources respect respective response " +
            "responsibility responsible rest restaurant restaurants result results retail return returned returns revenue review " +
            "reviews rich richard right rights ring ringtones risk river road robert rock role room rooms root rose round royal " +
            "rss rule rules run running russia russian rw s sa safe safety said saint sale sales same sample samsung san santa " +
            "sat satellite saturday save savings saw say saying says sc scale schedule school schools science sciences scientific " +
            "score scott screen script se sea search searches season seattle sec second seconds secretary section sections sector " +
            "secure security see seem seems seen select selected selection self sell seller sellers selling senate send senior " +
            "sense sent sep separate september sequence series serious serve served server servers service services session set " +
            "sets setting settings seven several sex sexual sexy shall share she sheet ship shipping ships shirt shirts shoes " +
            "shop shopping shops short shot should show showing shown shows side sign signal signed significant signs silver " +
            "similar simple simply since single site sitemap sites situation six size skills skin skip small smart smith snow so " +
            "social society soft software sold solid solution solutions some someone something sometimes son song songs sony soon " +
            "sorry sort sorted soul sound source sources south southern space spain spanish special species specific specified " +
            "speed spirit sponsor sponsored sport sports spring square st staff stage stand standard standards star stars start " +
            "started starting state stated statement statements states station statistics stats status stay steel step steps " +
            "steve still stock stone stop storage store stores stories story straight strategies strategy stream street string " +
            "strong structure student students studies studio study stuff style sub subject subjects submit submitted subscribe " +
            "success successful such suggest suite summary summer sun sunday super supplied supplies supply support supported " +
            "sure surface surgery survey sweet switch system systems t table tables tag tags take taken takes taking talk talking " +
            "target task tax taxes teacher teachers teaching team teams tech technical techniques technologies technology teen " +
            "teens tel telephone television tell temperature ten term terms test testing tests texas text th than thank thanks " +
            "that the theatre their them theme themselves then theory therapy there therefore these they thing things think " +
            "thinking third this thomas those though thought thoughts thousands thread three through throughout thu thursday thus " +
            "tickets time times tips title titles tits to today together told tom too took tool tools top topic topics total " +
            "touch tour tourism tours towards town toys track trade trademarks trading traditional traffic training transfer " +
            "transport transportation travel treatment tree trial tried trip truck true trust truth try trying tue tuesday turn " +
            "turned tv two tx type types u uk un under understand understanding union unique unit united units universal " +
            "university unknown unless until up update updated updates upgrade upon upper urban url us usa usb use used useful " +
            "user username users uses using usr usually v va vacation valid valley value values van variable variety various " +
            "vegas vehicle vehicles version very vhs via vice video videos view viewed views village virginia virtual virus " +
            "vision visit visitors visual voice void vol volume vote votes vs w wa wait walk wall want wanted wants war warning " +
            "warranty was washington waste watch watches water way ways we weather web website websites wed wedding wednesday " +
            "week weekend weekly weeks weight welcome well went were west western what when where whether which while white who " +
            "whole wholesale whose why wi wide wife wild will william williams win wind window windows wine winning winter " +
            "wireless wisconsin wish with within without woman women wood word words work worked workers working works workshop " +
            "world worldwide worth would write writing written wrong wrote www x xbox xml xp xxx y yahoo year years yellow yes " +
            "yesterday yet york you young your yourself youth z zealand zip zone mama";

        private static readonly object CommonWordsLock = new object();
        private static volatile HashSet<string> commonWords;

        private static HashSet<string> GetCommonWords()
        {
            HashSet<string> set = commonWords;
            if (set != null) return set;
            lock (CommonWordsLock)
            {
                if (commonWords == null)
                {
                    HashSet<string> built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    int start = 0;
                    int len = CommonWordsData.Length;
                    for (int i = 0; i <= len; i++)
                    {
                        if (i == len || CommonWordsData[i] == ' ')
                        {
                            if (i > start) built.Add(CommonWordsData.Substring(start, i - start));
                            start = i + 1;
                        }
                    }
                    commonWords = built;
                }
                return commonWords;
            }
        }

        public static bool IsCommonEnglishWord(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            StringBuilder letters = null;
            for (int i = 0; i < word.Length; i++)
            {
                char c = word[i];
                if (!char.IsLetter(c)) continue;
                if (letters == null) letters = new StringBuilder(word.Length);
                letters.Append(char.ToLowerInvariant(c));
            }
            if (letters == null || letters.Length == 0) return false;
            string plain = letters.ToString();
            // A word to warn about, but not one of the list: there it would change what fuzzy matching finds.
            return plain == "cloud" || GetCommonWords().Contains(plain);
        }

        private sealed class Phrase
        {
            public readonly string From, To;
            public Phrase(string from, string to) { From = from; To = to; }
        }

        // Open-addressed case-insensitive leading-word-char-run index for O(1) zero-alloc lookup,
        // plus a small Dictionary<char, Phrase[]> for phrases starting with a non-word character.
        private sealed class PhraseIndex
        {
            internal static readonly PhraseIndex Empty = new PhraseIndex(null, null);

            private struct Bucket
            {
                public string Key;
                public int Hash;
                public Phrase[] Phrases;
            }

            private readonly Bucket[] wordBuckets;
            private readonly int wordMask;
            private readonly Dictionary<char, Phrase[]> nonWord;
            public readonly bool IsEmpty;
            public readonly bool HasNonWord;

            private PhraseIndex(Bucket[] wordBuckets, Dictionary<char, Phrase[]> nonWord)
            {
                this.wordBuckets = wordBuckets;
                wordMask = wordBuckets != null ? wordBuckets.Length - 1 : 0;
                this.nonWord = nonWord;
                HasNonWord = nonWord != null && nonWord.Count > 0;
                IsEmpty = wordBuckets == null && !HasNonWord;
            }

            internal static PhraseIndex Build(List<Phrase> phrases)
            {
                if (phrases == null || phrases.Count == 0) return Empty;
                Dictionary<string, List<Phrase>> wordGroups = null;
                Dictionary<char, List<Phrase>> nonWordGroups = null;

                for (int i = 0; i < phrases.Count; i++)
                {
                    Phrase p = phrases[i];
                    if (IsWordCharAt(p.From, 0))
                    {
                        int keyLen = LeadingWordCharRun(p.From, 0);
                        string key = keyLen == p.From.Length ? p.From : p.From.Substring(0, keyLen);
                        if (wordGroups == null) wordGroups = new Dictionary<string, List<Phrase>>(StringComparer.OrdinalIgnoreCase);
                        List<Phrase> list;
                        if (!wordGroups.TryGetValue(key, out list))
                            wordGroups.Add(key, list = new List<Phrase>(2));
                        list.Add(p);
                    }
                    else
                    {
                        char key = char.ToUpperInvariant(p.From[0]);
                        if (nonWordGroups == null) nonWordGroups = new Dictionary<char, List<Phrase>>();
                        List<Phrase> list;
                        if (!nonWordGroups.TryGetValue(key, out list))
                            nonWordGroups.Add(key, list = new List<Phrase>(2));
                        list.Add(p);
                    }
                }

                Bucket[] buckets = null;
                if (wordGroups != null && wordGroups.Count > 0)
                {
                    int cap = 8;
                    int minCap = wordGroups.Count * 2;
                    while (cap < minCap) cap <<= 1;
                    buckets = new Bucket[cap];
                    int mask = cap - 1;
                    foreach (KeyValuePair<string, List<Phrase>> kv in wordGroups)
                    {
                        Phrase[] sorted = SortLongestFirstStable(kv.Value);
                        int hash = ComputeHashIgnoreCase(kv.Key, 0, kv.Key.Length);
                        int slot = hash & mask;
                        while (buckets[slot].Key != null) slot = (slot + 1) & mask;
                        buckets[slot].Key = kv.Key;
                        buckets[slot].Hash = hash;
                        buckets[slot].Phrases = sorted;
                    }
                }

                Dictionary<char, Phrase[]> nonWordMap = null;
                if (nonWordGroups != null && nonWordGroups.Count > 0)
                {
                    nonWordMap = new Dictionary<char, Phrase[]>(nonWordGroups.Count);
                    foreach (KeyValuePair<char, List<Phrase>> kv in nonWordGroups)
                        nonWordMap.Add(kv.Key, SortLongestFirstStable(kv.Value));
                }

                return new PhraseIndex(buckets, nonWordMap);
            }

            private static Phrase[] SortLongestFirstStable(List<Phrase> list)
            {
                Phrase[] arr = list.ToArray();
                // Insertion sort is stable and fast for typical bucket sizes (1..4).
                for (int i = 1; i < arr.Length; i++)
                {
                    Phrase current = arr[i];
                    int len = current.From.Length;
                    int j = i - 1;
                    while (j >= 0 && arr[j].From.Length < len)
                    {
                        arr[j + 1] = arr[j];
                        j--;
                    }
                    arr[j + 1] = current;
                }
                return arr;
            }

            internal Phrase[] FindWord(string text, int start, int length)
            {
                if (wordBuckets == null) return null;
                int hash = ComputeHashIgnoreCase(text, start, length);
                int slot = hash & wordMask;
                while (true)
                {
                    string key = wordBuckets[slot].Key;
                    if (key == null) return null;
                    if (wordBuckets[slot].Hash == hash && key.Length == length &&
                        string.Compare(text, start, key, 0, length, StringComparison.OrdinalIgnoreCase) == 0)
                        return wordBuckets[slot].Phrases;
                    slot = (slot + 1) & wordMask;
                }
            }

            internal Phrase[] FindNonWord(char c)
            {
                if (nonWord == null) return null;
                Phrase[] result;
                return nonWord.TryGetValue(char.ToUpperInvariant(c), out result) ? result : null;
            }

            private static int ComputeHashIgnoreCase(string text, int start, int length)
            {
                unchecked
                {
                    int hash = (int)2166136261u;
                    int end = start + length;
                    for (int i = start; i < end; i++)
                    {
                        char c = text[i];
                        if (c >= 'a' && c <= 'z') c = (char)(c - 32);
                        else if (c >= 128) c = char.ToUpperInvariant(c);
                        hash = (hash ^ c) * 16777619;
                    }
                    return hash;
                }
            }
        }

        private sealed class FuzzyTerm
        {
            public readonly string Term, Letters, Skeleton;
            public readonly string[] Words;
            public FuzzyTerm(string term, string[] words)
            {
                Term = term;
                Words = words;
                Letters = string.Concat(words).ToLowerInvariant();
                Skeleton = ConsonantSkeleton(Letters);
            }
        }

        // Vowels after the first letter are dropped and adjacent duplicate consonants
        // collapse ("murmur" -> "mrmr", "murma" -> "mrm"). Used only as a conservative
        // secondary key when widening the fuzzy distance allowance.
        private static string ConsonantSkeleton(string letters)
        {
            if (string.IsNullOrEmpty(letters)) return "";
            StringBuilder skeleton = new StringBuilder(letters.Length);
            skeleton.Append(letters[0]);
            for (int i = 1; i < letters.Length; i++)
            {
                char c = letters[i];
                if (c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u') continue;
                if (skeleton.Length > 0 && skeleton[skeleton.Length - 1] == c) continue;
                skeleton.Append(c);
            }
            return skeleton.ToString();
        }

        private static bool SkeletonPrefixRelated(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            return a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
        }

        private struct Span
        {
            public readonly int Start, End;
            public readonly bool Protected;
            public Span(int start, int end, bool isProtected = false) { Start = start; End = end; Protected = isProtected; }
        }

        private struct WordToken
        {
            public int Start, End;
            public bool ValidLeft, ValidRight;
        }

        private struct ProtectedMatch
        {
            public int Index, Length;
            public bool IsQuoted, IsInteger;
        }

        private readonly bool verbatim, removeFillers, fixSelfCorrections, formatTechnicalText;
        private readonly HashSet<string> vocabularyWords;
        private PunctuationMode punctuationMode;
        private readonly Dictionary<string, string> snippets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly PhraseIndex replacements, aliases, casing;
        private readonly Dictionary<int, Dictionary<int, List<FuzzyTerm>>> fuzzy;
        private Dictionary<string, List<FuzzyTerm>> fuzzyBySkeleton;
        private readonly int maxFuzzyWords;
        private readonly VoiceCommandSet commands;
        private readonly MisheardName misheardName;

        public TextPipeline(TextRules rules)
        {
            rules = rules.Bounded();
            misheardName = MisheardName.Create(rules);
            commands = VoiceCommandSet.Build(rules);
            verbatim = rules.Verbatim;
            removeFillers = rules.RemoveFillers;
            fixSelfCorrections = rules.ActiveSelfCorrections;
            formatTechnicalText = rules.FormatTechnicalText;
            punctuationMode = Enum.IsDefined(typeof(PunctuationMode), rules.PunctuationMode)
                ? rules.PunctuationMode : PunctuationMode.Balanced;
            vocabularyWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rules.Snippets.Count; i++)
            {
                SnippetRule rule = rules.Snippets[i];
                if (rule.Enabled && !snippets.ContainsKey(rule.Trigger))
                    snippets.Add(rule.Trigger, VoiceCommandSet.NormalizeLineEndings(rule.Text));
            }

            List<Phrase> soundsLike = new List<Phrase>();
            List<Phrase> casingPhrases = new List<Phrase>(rules.Vocabulary.Count * 3);
            List<Phrase> inflections = new List<Phrase>(rules.Vocabulary.Count * 2);
            HashSet<string> common = null;

            for (int i = 0; i < rules.Vocabulary.Count; i++)
            {
                VocabularyRule rule = rules.Vocabulary[i];
                if (!rule.Enabled) continue;
                casingPhrases.Add(new Phrase(rule.Term, rule.Term));
                int termPos = 0;
                while (termPos < rule.Term.Length)
                {
                    while (termPos < rule.Term.Length && !char.IsLetter(rule.Term[termPos])) termPos++;
                    int termWordStart = termPos;
                    while (termPos < rule.Term.Length && char.IsLetter(rule.Term[termPos])) termPos++;
                    if (termPos > termWordStart) vocabularyWords.Add(rule.Term.Substring(termWordStart, termPos - termWordStart));
                }
                if (IsWordCharAt(rule.Term, rule.Term.Length - 1))
                {
                    inflections.Add(new Phrase(rule.Term + "'s", rule.Term + "'s"));
                    inflections.Add(new Phrase(rule.Term + "’s", rule.Term + "’s"));
                    if (CanAddPluralS(rule.Term)) inflections.Add(new Phrase(rule.Term + "s", rule.Term + "s"));
                }
                if (rule.SoundsLike != null)
                {
                    for (int j = 0; j < rule.SoundsLike.Length; j++)
                        soundsLike.Add(new Phrase(rule.SoundsLike[j], rule.Term));
                }
                if (!rules.FuzzyVocabulary || !IsAsciiPhrase(rule.Term)) continue;
                string[] words = SplitHorizontalWords(rule.Term);
                FuzzyTerm term = new FuzzyTerm(rule.Term, words);
                if (term.Letters.Length < 5) continue;
                if (common == null) common = GetCommonWords();
                if (common.Contains(term.Letters)) continue;
                if (fuzzy == null) fuzzy = new Dictionary<int, Dictionary<int, List<FuzzyTerm>>>();
                if (fuzzyBySkeleton == null) fuzzyBySkeleton = new Dictionary<string, List<FuzzyTerm>>(StringComparer.Ordinal);
                AddFuzzyTerm(term);
                if (words.Length > maxFuzzyWords) maxFuzzyWords = words.Length;
            }
            // Append inflections after base terms to preserve exact original tie-breaking order.
            for (int i = 0; i < inflections.Count; i++) casingPhrases.Add(inflections[i]);

            aliases = PhraseIndex.Build(soundsLike);
            casing = PhraseIndex.Build(casingPhrases);

            List<Phrase> repList = null;
            if (rules.Replacements.Count > 0)
            {
                repList = new List<Phrase>(rules.Replacements.Count);
                for (int i = 0; i < rules.Replacements.Count; i++)
                {
                    ReplacementRule rule = rules.Replacements[i];
                    if (rule.Enabled) repList.Add(new Phrase(rule.From, rule.To));
                }
            }
            replacements = PhraseIndex.Build(repList);
        }

        public void SetPunctuationMode(PunctuationMode mode)
        {
            punctuationMode = Enum.IsDefined(typeof(PunctuationMode), mode) ? mode : PunctuationMode.Balanced;
        }

        public string Apply(string transcript)
        {
            bool pressEnter, hasLineBreakCommand;
            return Apply(transcript, out pressEnter, out hasLineBreakCommand);
        }

        public string Apply(string transcript, out bool pressEnter)
        {
            bool hasLineBreakCommand;
            return Apply(transcript, out pressEnter, out hasLineBreakCommand);
        }

        // Voice commands run first, on the raw take: a whole-take snippet still wins, and a take
        // without commands goes through exactly the same clean-up as before. Each stretch of text
        // between commands is then cleaned up on its own (fillers, corrections, vocabulary,
        // punctuation, technical formatting), so line breaks never merge or trim across lines.
        // pressEnter: the take ended with a "press Enter" command.
        // hasLineBreakCommand: the take held a new-line/new-paragraph command; when the result is
        // only that break it is still delivered outside terminals.
        public string Apply(string transcript, out bool pressEnter, out bool hasLineBreakCommand)
        {
            pressEnter = false;
            hasLineBreakCommand = false;
            if (verbatim || string.IsNullOrEmpty(transcript)) return transcript;
            string snippet;
            if (snippets.Count != 0 && snippets.TryGetValue(TrimTrigger(transcript), out snippet))
                return VoiceCommandSet.NormalizeLineEndings(snippet);
            List<VoiceCommandSet.Piece> pieces = commands.IsEmpty ? null : commands.Split(transcript, out pressEnter, out hasLineBreakCommand);
            if (pieces == null) return ApplyCleanup(transcript, true);
            List<string> parts = new List<string>(pieces.Count);
            List<bool> literal = new List<bool>(pieces.Count);
            bool capitalizeNext = false;
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i].Literal)
                {
                    parts.Add(pieces[i].Text);
                    literal.Add(true);
                    capitalizeNext = String.Equals(pieces[i].Text, VoiceCommandSet.LineBreak + VoiceCommandSet.LineBreak, StringComparison.Ordinal);
                    continue;
                }
                string cleaned = ApplyCleanup(pieces[i].Text, false);
                if (capitalizeNext) cleaned = CapitalizeFirstWord(cleaned);
                capitalizeNext = false;
                parts.Add(cleaned);
                literal.Add(false);
            }
            return VoiceCommandSet.NormalizeLineEndings(VoiceCommandSet.Join(parts, literal));
        }

        // Deterministic, idempotent, live-safe cleanup for speculative typing: exact vocabulary
        // casing and explicit SoundsLike aliases, replacements, technical formatting, non-trailing
        // filler removal and stutter collapse, and punctuation tidy. Whole-take snippets, voice
        // commands, fuzzy vocabulary, and destructive cross-sentence self-corrections never run here.
        public string ApplyLiveSafe(string transcript)
        {
            if (verbatim || string.IsNullOrEmpty(transcript)) return transcript;
            string text = transcript;
            List<ProtectedMatch> protectedMatches;
            try { protectedMatches = FindProtectedMatches(text); }
            catch (RegexMatchTimeoutException) { return text; }
            text = CorrectName(text, protectedMatches, true);

            StringBuilder result = new StringBuilder(text.Length);
            List<Span> literalSpans = new List<Span>(protectedMatches.Count);
            int start = 0;
            for (int m = 0; m < protectedMatches.Count; m++)
            {
                ProtectedMatch match = protectedMatches[m];
                string part = PrepareSpeechLiveSafe(text, start, match.Index, transcript);
                AppendLiveSafeProcessed(part, result, literalSpans);
                string rewrite = null;
                if (!match.IsQuoted && !HasWhiteSpace(text, match.Index, match.Length))
                {
                    if (!aliases.IsEmpty || !replacements.IsEmpty)
                    {
                        string tokenVal = text.Substring(match.Index, match.Length);
                        string alias = MatchWholeToken(tokenVal, aliases);
                        rewrite = MatchWholeToken(alias ?? tokenVal, replacements) ?? alias;
                    }
                }
                if (rewrite != null)
                {
                    literalSpans.Add(new Span(result.Length, result.Length + rewrite.Length, false));
                    result.Append(rewrite);
                }
                else
                {
                    literalSpans.Add(new Span(result.Length, result.Length + match.Length, true));
                    result.Append(text, match.Index, match.Length);
                }
                start = match.Index + match.Length;
            }
            string tail = PrepareSpeechLiveSafe(text, start, text.Length, transcript);
            AppendLiveSafeProcessed(tail, result, literalSpans);
            text = Tidy(result.ToString(), literalSpans);
            if (formatTechnicalText)
            {
                try { text = FormatTechnical(text, literalSpans); }
                catch (RegexMatchTimeoutException) { }
            }
            return ApplyPunctuationCore(text, punctuationMode, vocabularyWords, literalSpans);
        }

        // The spoken corrections of the final pass ("Tuesday, sorry, Wednesday") on raw text, for live typing.
        internal string ApplyCorrections(string transcript)
        {
            if (verbatim || !fixSelfCorrections || string.IsNullOrEmpty(transcript)) return transcript;
            List<ProtectedMatch> protectedMatches = null;
            try { return FixCorrections(transcript, ref protectedMatches); }
            catch (RegexMatchTimeoutException) { return transcript; }
        }

        public string ApplyWithContext(string transcript, string[] contextTerms, out bool pressEnter, out bool hasLineBreakCommand)
        {
            string result = Apply(transcript, out pressEnter, out hasLineBreakCommand);
            if (verbatim || contextTerms == null || contextTerms.Length == 0 || String.IsNullOrEmpty(result)) return result;
            return ApplyContextTerms(result, contextTerms);
        }

        public string ApplyWithContext(string transcript, string[] contextTerms)
        {
            bool pressEnter, hasLineBreakCommand;
            return ApplyWithContext(transcript, contextTerms, out pressEnter, out hasLineBreakCommand);
        }

        public string ApplyLiveSafe(string transcript, string[] contextTerms)
        {
            string result = ApplyLiveSafe(transcript);
            if (verbatim || contextTerms == null || contextTerms.Length == 0 || String.IsNullOrEmpty(result)) return result;
            return ApplyContextTerms(result, contextTerms);
        }

        // Ephemeral context-aware vocabulary pass. Pure per call: only the immutable pipeline
        // flags and the caller's array are read, and all lookup tables are local, so no
        // context term is retained and concurrent calls are safe.
        private static string ApplyContextTerms(string text, string[] contextTerms)
        {
            List<string> exactTerms = new List<string>();
            Dictionary<string, string> joinMap = new Dictionary<string, string>(StringComparer.Ordinal);
            HashSet<string> joinPrefixes = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> seenTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int maxKeyLength = 0;
            for (int i = 0; i < contextTerms.Length; i++)
            {
                string raw = contextTerms[i];
                if (raw == null) continue;
                string term = raw.Trim();
                if (term.Length == 0 || IsPlainCapitalizedContextWord(term) || !seenTerms.Add(term)) continue;
                exactTerms.Add(term);
                string key = ContextAlnumKey(term);
                if (key.Length < 2) continue;
                if (!joinMap.ContainsKey(key)) joinMap.Add(key, term);
                if (key.Length > maxKeyLength) maxKeyLength = key.Length;
                for (int p = 1; p <= key.Length; p++)
                    joinPrefixes.Add(key.Substring(0, p));
            }
            if (exactTerms.Count == 0) return text;

            exactTerms.Sort(delegate(string a, string b)
            {
                return b.Length.CompareTo(a.Length);
            });

            StringBuilder result = null;
            int copied = 0;
            int index = 0;
            int len = text.Length;
            while (index < len)
            {
                bool matched = false;
                bool exactStart = index == 0 || !IsExactTermChar(text[index - 1]);
                if (exactStart)
                {
                    for (int t = 0; t < exactTerms.Count; t++)
                    {
                        string term = exactTerms[t];
                        int tlen = term.Length;
                        if (index + tlen > len) continue;
                        if (index + tlen < len && IsExactTermChar(text[index + tlen])) continue;
                        if (string.Compare(text, index, term, 0, tlen, StringComparison.OrdinalIgnoreCase) != 0) continue;
                        if (string.CompareOrdinal(text, index, term, 0, tlen) != 0)
                            AppendContextReplacement(text, ref result, ref copied, index, index + tlen, term);
                        index += tlen;
                        matched = true;
                        break;
                    }
                }
                if (matched) continue;

                if (maxKeyLength >= 2 && IsJoinWordStart(text, index))
                {
                    int phraseEnd;
                    string phraseTerm;
                    if (TryMatchContextPhrase(text, index, joinMap, joinPrefixes, maxKeyLength, out phraseEnd, out phraseTerm))
                    {
                        if (!(phraseEnd - index == phraseTerm.Length &&
                            string.CompareOrdinal(text, index, phraseTerm, 0, phraseTerm.Length) == 0))
                            AppendContextReplacement(text, ref result, ref copied, index, phraseEnd, phraseTerm);
                        index = phraseEnd;
                        continue;
                    }
                }
                index++;
            }
            if (result == null) return text;
            if (copied < len) result.Append(text, copied, len - copied);
            return result.ToString();
        }

        // Plain single capitalized words ("Main", "Visual", "Code") are ordinary prose, not
        // technical context terms; never rewrite them even if a caller passes one.
        private static bool IsPlainCapitalizedContextWord(string term)
        {
            if (String.IsNullOrEmpty(term) || term.Length < 2) return false;
            if (term[0] < 'A' || term[0] > 'Z') return false;
            bool sawLower = false;
            for (int i = 1; i < term.Length; i++)
            {
                char c = term[i];
                if (c >= 'a' && c <= 'z') { sawLower = true; continue; }
                if (c >= 'A' && c <= 'Z') return false;
                return false;
            }
            return sawLower;
        }

        private static void AppendContextReplacement(string text, ref StringBuilder result, ref int copied, int start, int end, string replacement)
        {
            if (result == null) result = new StringBuilder(text.Length + 16);
            if (start > copied) result.Append(text, copied, start - copied);
            result.Append(replacement);
            copied = end;
        }

        private static bool IsExactTermChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }

        private static bool IsJoinWordStart(string text, int index)
        {
            if (!char.IsLetterOrDigit(text[index])) return false;
            if (index == 0) return true;
            char prev = text[index - 1];
            if (char.IsLetterOrDigit(prev) || prev == '_' || prev == '-' || prev == '.') return false;
            return true;
        }

        private static bool IsJoinEndBoundary(string text, int index)
        {
            if (index >= text.Length) return true;
            char c = text[index];
            if (c == '_' || c == '-') return false;
            if (c == '.' && index + 1 < text.Length)
            {
                char next = text[index + 1];
                if (char.IsLetterOrDigit(next) || next == '_') return false;
            }
            return true;
        }

        private static bool TryMatchContextPhrase(string text, int start, Dictionary<string, string> joinMap,
            HashSet<string> joinPrefixes, int maxKeyLength, out int phraseEnd, out string phraseTerm)
        {
            phraseEnd = start;
            phraseTerm = null;
            int bestEnd = start;
            string bestTerm = null;
            StringBuilder key = new StringBuilder();
            int pos = start;
            int words = 0;
            int scannedTokens = 0;
            bool first = true;
            while (pos < text.Length && scannedTokens < 16)
            {
                if (!first)
                {
                    int gapPos = pos;
                    bool sawSpace = false, sawDot = false;
                    while (gapPos < text.Length)
                    {
                        char gc = text[gapPos];
                        if (gc == ' ' || gc == '\t') { sawSpace = true; gapPos++; continue; }
                        if (gc == '.' && !sawDot && !sawSpace) { sawDot = true; gapPos++; continue; }
                        break;
                    }
                    if (gapPos == pos || (sawDot && sawSpace)) break;
                    pos = gapPos;
                }
                if (pos >= text.Length || !char.IsLetterOrDigit(text[pos])) break;
                int wordStart = pos;
                while (pos < text.Length && char.IsLetterOrDigit(text[pos])) pos++;
                int wordEnd = pos;
                first = false;
                scannedTokens++;
                bool isDot = wordEnd - wordStart == 3 &&
                    AsciiLowerChar(text[wordStart]) == 'd' &&
                    AsciiLowerChar(text[wordStart + 1]) == 'o' &&
                    AsciiLowerChar(text[wordStart + 2]) == 't';
                if (isDot && words > 0 && HasJoinWordAfterGap(text, pos))
                    continue;
                int wordLen = wordEnd - wordStart;
                if (key.Length + wordLen > maxKeyLength) break;
                for (int i = wordStart; i < wordEnd; i++)
                {
                    char c = text[i];
                    if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                    else if (c > 127) c = char.ToLowerInvariant(c);
                    key.Append(c);
                }
                words++;
                string candidate = key.ToString();
                if (!joinPrefixes.Contains(candidate)) break;
                if (words >= 2)
                {
                    string term;
                    if (joinMap.TryGetValue(candidate, out term))
                    {
                        bestTerm = term;
                        bestEnd = wordEnd;
                    }
                }
            }
            if (bestTerm == null || !IsJoinEndBoundary(text, bestEnd)) return false;
            phraseEnd = bestEnd;
            phraseTerm = bestTerm;
            return true;
        }

        private static bool HasJoinWordAfterGap(string text, int pos)
        {
            if (pos >= text.Length) return false;
            if (char.IsLetterOrDigit(text[pos])) return true;
            bool sawSpace = false;
            while (pos < text.Length)
            {
                char gc = text[pos];
                if (gc == ' ' || gc == '\t') { sawSpace = true; pos++; continue; }
                break;
            }
            return sawSpace && pos < text.Length && char.IsLetterOrDigit(text[pos]);
        }

        private static string ContextAlnumKey(string term)
        {
            StringBuilder key = new StringBuilder(term.Length);
            for (int i = 0; i < term.Length; i++)
            {
                char c = term[i];
                if (!char.IsLetterOrDigit(c)) continue;
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                else if (c > 127) c = char.ToLowerInvariant(c);
                key.Append(c);
            }
            return key.ToString();
        }

        private static char AsciiLowerChar(char c)
        {
            return (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
        }

        // After a paragraph break, capitalise the first word unless it looks like code, a path or
        // a command (contains / \ . _ or =). Words after a plain new-line command keep the
        // engine's casing.
        private static string CapitalizeFirstWord(string text)
        {
            if (String.IsNullOrEmpty(text)) return text;
            int i = 0;
            while (i < text.Length && !char.IsLetterOrDigit(text[i])) i++;
            if (i == text.Length || !char.IsLower(text[i])) return text;
            int end = i;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            for (int j = i; j < end; j++)
            {
                char c = text[j];
                if (c == '/' || c == '\\' || c == '.' || c == '_' || c == '=') return text;
            }
            char[] chars = text.ToCharArray();
            chars[i] = char.ToUpperInvariant(chars[i]);
            return new string(chars);
        }

        private string ApplyCleanup(string transcript, bool wholeTake)
        {
            string snippet;
            string text = transcript;
            List<ProtectedMatch> protectedMatches = null;
            if (fixSelfCorrections)
            {
                try { text = FixCorrections(text, ref protectedMatches); }
                catch (RegexMatchTimeoutException) { }
            }
            if (protectedMatches == null)
            {
                try { protectedMatches = FindProtectedMatches(text); }
                catch (RegexMatchTimeoutException) { return text; }
            }

            if (wholeTake && snippets.Count != 0 && !object.ReferenceEquals(text, transcript) &&
                snippets.TryGetValue(TrimTrigger(text), out snippet)) return snippet;
            text = CorrectName(text, protectedMatches, false);

            StringBuilder result = new StringBuilder(text.Length);
            bool checkCleanedSnippet = wholeTake && removeFillers && snippets.Count != 0;
            StringBuilder snippetInput = checkCleanedSnippet && protectedMatches.Count != 0 ? new StringBuilder(text.Length) : null;
            List<Span> literalSpans = new List<Span>(protectedMatches.Count);
            int start = 0;
            int fuzzyRemaining = MaxFuzzyReplacements;
            FuzzyWorkspace fuzzyWork = null;

            for (int m = 0; m < protectedMatches.Count; m++)
            {
                ProtectedMatch match = protectedMatches[m];
                string part = PrepareSpeech(text, start, match.Index, transcript);
                AppendProcessed(part, result, literalSpans, ref fuzzyRemaining, ref fuzzyWork);
                if (snippetInput != null) snippetInput.Append(part).Append(text, match.Index, match.Length);
                string rewrite = null;
                if (!match.IsQuoted && !HasWhiteSpace(text, match.Index, match.Length))
                {
                    if (!aliases.IsEmpty || !replacements.IsEmpty)
                    {
                        string tokenVal = text.Substring(match.Index, match.Length);
                        string alias = MatchWholeToken(tokenVal, aliases);
                        rewrite = MatchWholeToken(alias ?? tokenVal, replacements) ?? alias;
                    }
                }
                if (rewrite != null)
                {
                    literalSpans.Add(new Span(result.Length, result.Length + rewrite.Length, false));
                    result.Append(rewrite);
                }
                else
                {
                    literalSpans.Add(new Span(result.Length, result.Length + match.Length, true));
                    result.Append(text, match.Index, match.Length);
                }
                start = match.Index + match.Length;
            }
            string tail = PrepareSpeech(text, start, text.Length, transcript);
            if (checkCleanedSnippet)
            {
                string cleaned = snippetInput == null ? tail : snippetInput.Append(tail).ToString();
                if (!object.ReferenceEquals(cleaned, text) && snippets.TryGetValue(TrimTrigger(cleaned), out snippet)) return snippet;
            }
            AppendProcessed(tail, result, literalSpans, ref fuzzyRemaining, ref fuzzyWork);
            text = Tidy(result.ToString(), literalSpans);
            if (formatTechnicalText)
            {
                try { text = FormatTechnical(text, literalSpans); }
                catch (RegexMatchTimeoutException) { }
            }
            return ApplyPunctuationCore(text, punctuationMode, vocabularyWords, literalSpans);
        }

        // Quoted text, paths, addresses and so on keep what they say; their places move with the text.
        private string CorrectName(string text, List<ProtectedMatch> protectedMatches, bool live)
        {
            List<int> found = misheardName == null ? null : misheardName.Find(text, live);
            for (int i = found == null ? -1 : found.Count - 1; i >= 0; i--)
            {
                int at = found[i], m = protectedMatches.Count;
                while (m > 0 && protectedMatches[m - 1].Index > at) m--;
                if (m > 0 && protectedMatches[m - 1].Index + protectedMatches[m - 1].Length > at) continue;
                text = text.Substring(0, at) + MisheardName.Name + text.Substring(at + 5);
                for (; m < protectedMatches.Count; m++)
                {
                    ProtectedMatch moved = protectedMatches[m];
                    moved.Index++;
                    protectedMatches[m] = moved;
                }
            }
            return text;
        }

        private sealed class FuzzyWorkspace
        {
            public readonly char[] Letters = new char[TextRules.MaxPhraseLength * 5 / 4];
            public readonly int[] Row = new int[TextRules.MaxPhraseLength * 5 / 4 + 1];
            public readonly List<int> WordStarts = new List<int>(8);
            public readonly List<int> WordLengths = new List<int>(8);
            public readonly List<bool> ExactWords = new List<bool>(8);
            public readonly List<Span> ExactTerms = new List<Span>(8);
        }

        private string PrepareSpeech(string text, int start, int end, string original)
        {
            if (start == end) return "";
            string part = start == 0 && end == text.Length ? text : text.Substring(start, end - start);
            return removeFillers ? CleanSpeech(text, start, end, part, start == 0 ? original : null) : part;
        }

        private string PrepareSpeechLiveSafe(string text, int start, int end, string original)
        {
            if (start == end) return "";
            string part = start == 0 && end == text.Length ? text : text.Substring(start, end - start);
            if (!removeFillers) return part;
            return CleanSpeechLiveSafe(text, start, end, part, start == 0 ? original : null, end == text.Length);
        }

        private void AppendLiveSafeProcessed(string part, StringBuilder result, List<Span> literalSpans)
        {
            if (part.Length == 0) return;
            part = RewritePhrases(part, aliases, null);
            part = RewritePhrases(part, casing, null);
            part = RewritePhrases(part, replacements, literalSpans, result.Length);
            result.Append(part);
        }

        private void AppendProcessed(string part, StringBuilder result,
            List<Span> literalSpans, ref int fuzzyRemaining, ref FuzzyWorkspace fuzzyWork)
        {
            if (part.Length == 0) return;
            part = RewritePhrases(part, aliases, null);
            List<Span> exactTerms = null;
            if (maxFuzzyWords > 0 && fuzzyRemaining > 0)
            {
                if (fuzzyWork == null) fuzzyWork = new FuzzyWorkspace();
                exactTerms = fuzzyWork.ExactTerms;
                exactTerms.Clear();
            }
            part = RewritePhrases(part, casing, exactTerms);
            if (exactTerms != null) part = RewriteFuzzy(part, exactTerms, ref fuzzyRemaining, ref fuzzyWork);
            part = RewritePhrases(part, replacements, literalSpans, result.Length);
            result.Append(part);
        }

        private static bool HasWhiteSpace(string text, int start, int length)
        {
            int end = start + length;
            for (int i = start; i < end; i++)
                if (char.IsWhiteSpace(text[i])) return true;
            return false;
        }

        private static bool CanAddPluralS(string term)
        {
            // Endings that usually take -es (including PyTorch) have no inferred plural.
            return !term.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("ch", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("sh", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("x", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("z", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAsciiPhrase(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int i = 0;
            int len = text.Length;
            if (!IsAsciiLetter(text[0])) return false;
            while (i < len)
            {
                if (!IsAsciiLetter(text[i])) return false;
                while (i < len && IsAsciiLetter(text[i])) i++;
                if (i == len) return true;
                if (text[i] != ' ' && text[i] != '\t') return false;
                while (i < len && (text[i] == ' ' || text[i] == '\t')) i++;
                if (i == len) return false;
            }
            return true;
        }

        private static string[] SplitHorizontalWords(string text)
        {
            int count = 0;
            int i = 0;
            int len = text.Length;
            while (i < len)
            {
                while (i < len && (text[i] == ' ' || text[i] == '\t')) i++;
                if (i < len)
                {
                    count++;
                    while (i < len && text[i] != ' ' && text[i] != '\t') i++;
                }
            }
            string[] words = new string[count];
            int dst = 0;
            i = 0;
            while (i < len)
            {
                while (i < len && (text[i] == ' ' || text[i] == '\t')) i++;
                int start = i;
                while (i < len && text[i] != ' ' && text[i] != '\t') i++;
                if (i > start) words[dst++] = text.Substring(start, i - start);
            }
            return words;
        }

        // Pre-filter the anchored grammar and scan backtick runs separately.
        private static List<ProtectedMatch> FindProtectedMatches(string text)
        {
            List<ProtectedMatch> matches = new List<ProtectedMatch>();
            int len = text.Length;
            Regex anchored = null;
            int[] nextBacktickRuns = null;
            int i = 0;
            while (i < len)
            {
                char c = text[i];
                if (c == '`')
                {
                    int runEnd = EndOfBacktickRun(text, i);
                    int length = runEnd - i;
                    if (length > MaxBacktickDelimiter)
                    {
                        i = runEnd;
                        continue;
                    }
                    if (nextBacktickRuns == null) nextBacktickRuns = new int[MaxBacktickDelimiter + 1];
                    int close = nextBacktickRuns[length];
                    if (close < runEnd)
                        nextBacktickRuns[length] = close = FindBacktickRun(text, runEnd, length);
                    if (close < len)
                    {
                        matches.Add(new ProtectedMatch { Index = i, Length = close + length - i, IsQuoted = true });
                        i = close + length;
                        continue;
                    }
                    // An unmatched run can still start the local part of an email address.
                    if (anchored == null) anchored = GetProtectedTextAnchoredRegex();
                    Match email = anchored.Match(text, i);
                    if (email.Success)
                    {
                        matches.Add(new ProtectedMatch { Index = i, Length = email.Length });
                        runEnd = i + email.Length;
                    }
                    i = runEnd;
                    continue;
                }
                // Characters that can never start any ProtectedText branch.
                if (c <= ' ' || c == ',' || c == ';' || c == ':' || c == '(' || c == ')' ||
                    c == '[' || c == ']' || c == '<' || c == '>' || c == '”' || c == '’')
                {
                    i++;
                    continue;
                }

                bool isQuoteOpener = c == '"' || c == '“' || c == '‘' ||
                    (c == '\'' && (i == 0 || !IsRegexWordChar(text[i - 1])));

                if (!isQuoteOpener)
                {
                    // No non-quote branch can start immediately after \w.
                    if (i > 0 && IsRegexWordChar(text[i - 1]))
                    {
                        i++;
                        continue;
                    }

                    // Fast-skip plain ASCII words (letters only, lowercase after index 0,
                    // terminated by a char that cannot continue email/url/path/domain/dotted-id/localhost)
                    // unless they are a weekday or month name.
                    if (IsAsciiLetter(c))
                    {
                        int j = i + 1;
                        while (j < len && IsAsciiLower(text[j])) j++;
                        if (j == len || IsSafePlainWordTerminator(text, j))
                        {
                            if (!IsWeekdayOrMonthSlice(text, i, j - i))
                            {
                                i = j;
                                continue;
                            }
                        }
                    }
                }

                if (anchored == null) anchored = GetProtectedTextAnchoredRegex();
                Match m = anchored.Match(text, i);
                if (m.Success)
                {
                    int length = m.Groups["quoted"].Success ? m.Length : LengthWithoutEllipsis(text, m.Index, m.Length);
                    matches.Add(new ProtectedMatch {
                        Index = m.Index,
                        Length = length,
                        IsQuoted = m.Groups["quoted"].Success,
                        IsInteger = m.Groups["integer"].Success
                    });
                    i = m.Index + length;
                    if (m.Length == 0) i++;
                }
                else
                {
                    i++;
                }
            }
            return matches;
        }

        // "24/7..." is a path to the pattern, but the dots are a pause. "src/..." is one.
        private static int LengthWithoutEllipsis(string text, int start, int length)
        {
            int end = start + length;
            while (end > start && ",;:!?".IndexOf(text[end - 1]) >= 0) end--;
            int dots = end;
            while (end > start && (text[end - 1] == '.' || text[end - 1] == '\u2026')) end--;
            bool ellipsis = dots - end > 1 || (dots > end && text[end] == '\u2026');
            return ellipsis && end > start && char.IsLetterOrDigit(text[end - 1]) ? end - start : length;
        }

        private static int EndOfBacktickRun(string text, int start)
        {
            int end = start + 1;
            while (end < text.Length && text[end] == '`') end++;
            return end;
        }

        private static int FindBacktickRun(string text, int start, int length)
        {
            // Each delimiter length advances its own cursor through the transcript.
            int i = text.IndexOf('`', start);
            while (i >= 0)
            {
                int end = EndOfBacktickRun(text, i);
                if (end - i == length) return i;
                i = text.IndexOf('`', end);
            }
            return text.Length;
        }

        private static bool IsSafePlainWordTerminator(string text, int j)
        {
            char t = text[j];
            if (t <= ' ' || t == ',' || t == ';' || t == ')' || t == ']' || t == '>' ||
                t == '(' || t == '[' || t == '<' || t == '"' || t == '”' || t == '’')
                return true;
            if (t == '.' && (j + 1 == text.Length || text[j + 1] <= ' '))
                return true;
            return false;
        }

        private static bool IsWeekdayOrMonthSlice(string text, int start, int length)
        {
            if (length < 3 || length > 9) return false;
            switch (AsciiLower(text[start]))
            {
                case 'a':
                    return (length == 5 && EqualsAsciiIgnoreCase(text, start, "april")) ||
                           (length == 6 && EqualsAsciiIgnoreCase(text, start, "august"));
                case 'd':
                    return length == 8 && EqualsAsciiIgnoreCase(text, start, "december");
                case 'f':
                    return (length == 6 && EqualsAsciiIgnoreCase(text, start, "friday")) ||
                           (length == 8 && EqualsAsciiIgnoreCase(text, start, "february"));
                case 'j':
                    return (length == 4 && (EqualsAsciiIgnoreCase(text, start, "june") || EqualsAsciiIgnoreCase(text, start, "july"))) ||
                           (length == 7 && EqualsAsciiIgnoreCase(text, start, "january"));
                case 'm':
                    return (length == 3 && EqualsAsciiIgnoreCase(text, start, "may")) ||
                           (length == 5 && EqualsAsciiIgnoreCase(text, start, "march")) ||
                           (length == 6 && EqualsAsciiIgnoreCase(text, start, "monday"));
                case 'n':
                    return length == 8 && EqualsAsciiIgnoreCase(text, start, "november");
                case 'o':
                    return length == 7 && EqualsAsciiIgnoreCase(text, start, "october");
                case 's':
                    return (length == 6 && EqualsAsciiIgnoreCase(text, start, "sunday")) ||
                           (length == 8 && EqualsAsciiIgnoreCase(text, start, "saturday")) ||
                           (length == 9 && EqualsAsciiIgnoreCase(text, start, "september"));
                case 't':
                    return (length == 7 && EqualsAsciiIgnoreCase(text, start, "tuesday")) ||
                           (length == 8 && EqualsAsciiIgnoreCase(text, start, "thursday"));
                case 'w':
                    return length == 9 && EqualsAsciiIgnoreCase(text, start, "wednesday");
                default:
                    return false;
            }
        }

        private static string Tidy(string text, List<Span> literalSpans)
        {
            int dst = 0;
            for (int i = 0; i < literalSpans.Count; i++)
            {
                if (literalSpans[i].Start != literalSpans[i].End)
                    literalSpans[dst++] = literalSpans[i];
            }
            if (dst < literalSpans.Count) literalSpans.RemoveRange(dst, literalSpans.Count - dst);

            StringBuilder result = new StringBuilder(text.Length);
            if (literalSpans.Count == 0)
            {
                AppendTidyPart(result, text, 0, text.Length, false);
                return result.ToString();
            }
            int start = 0;
            for (int i = 0; i < literalSpans.Count; i++)
            {
                Span span = literalSpans[i];
                AppendTidyPart(result, text, start, span.Start, span.Protected);
                int outputStart = result.Length;
                result.Append(text, span.Start, span.End - span.Start);
                literalSpans[i] = new Span(outputStart, result.Length, span.Protected);
                start = span.End;
            }
            AppendTidyPart(result, text, start, text.Length, false);
            return result.ToString();
        }

        private static void AppendTidyPart(StringBuilder result, string text, int start, int end, bool nextIsProtected)
        {
            bool isLast = end == text.Length;
            if (start == 0) while (start < end && char.IsWhiteSpace(text[start])) start++;
            if (isLast) while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            int copied = start;
            int i = start;
            while (i < end)
            {
                char c = text[i];
                if (c == '…' && (i + 1 == text.Length || !char.IsDigit(text[i + 1])))
                {
                    if (i > copied) result.Append(text, copied, i - copied);
                    copied = ++i;
                    result.Append("...");
                    if (i < end && char.IsLetter(text[i])) result.Append(' ');
                    continue;
                }
                if (c == ',')
                {
                    int next = i + 1;
                    while (next < end && IsHorizontalSpace(text[next])) next++;
                    if ((next == end && isLast) ||
                        (next < end && (text[next] == ',' || text[next] == '…' || IsSentencePunctuation(text[next]))))
                    {
                        if (i > copied) result.Append(text, copied, i - copied);
                        copied = i = next;
                        continue;
                    }
                }
                if (c != ' ' && c != '\t')
                {
                    i++;
                    continue;
                }
                int runStart = i;
                while (i < end && (text[i] == ' ' || text[i] == '\t')) i++;
                bool drop = i < text.Length && (i < end || !nextIsProtected) && IsTidyPunct(text[i]);
                if (drop)
                {
                    if (runStart > copied) result.Append(text, copied, runStart - copied);
                    copied = i;
                }
                else if (i - runStart > 1)
                {
                    if (runStart > copied) result.Append(text, copied, runStart - copied);
                    result.Append(' ');
                    copied = i;
                }
            }
            if (copied < end) result.Append(text, copied, end - copied);
        }

        private static bool IsTidyPunct(char c)
        {
            return c == ',' || c == '.' || c == '?' || c == '!' || c == ':' || c == ';' || c == '…';
        }

        private static string FormatTechnical(string text, List<Span> literalSpans)
        {
            StringBuilder result = null;
            Regex anchored = null;
            int copied = 0;
            int spanIndex = 0;
            int adjustedSpan = 0;
            int delta = 0;
            int len = text.Length;
            int search = 0;

            while (search < len)
            {
                int triggerEnd;
                int candStart = FindNextTechnicalCandidate(text, search, out triggerEnd);
                if (candStart < 0) break;
                if (candStart < copied) candStart = copied;

                if (anchored == null) anchored = GetTechnicalTextAnchoredRegex();
                Match match = anchored.Match(text, candStart);
                if (!match.Success)
                {
                    search = triggerEnd > search ? triggerEnd : search + 1;
                    continue;
                }

                Group port = match.Groups["port"];
                Group name = match.Groups["name"];
                Group domain = match.Groups["domain"];
                while (spanIndex < literalSpans.Count && literalSpans[spanIndex].End <= match.Index) spanIndex++;
                bool blocked = false;
                for (int i = spanIndex; i < literalSpans.Count && literalSpans[i].Start < match.Index + match.Length; i++)
                {
                    Span span = literalSpans[i];
                    if (span.Protected && (Covers(span, port) || Covers(span, name) || Covers(span, domain))) continue;
                    blocked = true;
                    break;
                }
                search = match.Index + match.Length;
                if (blocked) continue;

                while (adjustedSpan < literalSpans.Count && literalSpans[adjustedSpan].Start < match.Index)
                {
                    Span s = literalSpans[adjustedSpan];
                    literalSpans[adjustedSpan] = new Span(s.Start + delta, s.End + delta, s.Protected);
                    adjustedSpan++;
                }

                if (result == null) result = new StringBuilder(text.Length);
                result.Append(text, copied, match.Index - copied);
                int beforeReplacement = result.Length;
                if (port.Success) result.Append(match.Groups["host"].Value).Append(':').Append(port.Value);
                else if (domain.Success) result.Append(name.Value).Append('@').Append(domain.Value);
                else result.Append(match.Groups["label"].Value).Append('.').Append(match.Groups["tld"].Value.ToLowerInvariant());
                int replacementLen = result.Length - beforeReplacement;
                delta += replacementLen - match.Length;
                copied = search;
            }
            if (result == null) return text;
            while (adjustedSpan < literalSpans.Count)
            {
                Span s = literalSpans[adjustedSpan];
                literalSpans[adjustedSpan] = new Span(s.Start + delta, s.End + delta, s.Protected);
                adjustedSpan++;
            }
            return result.Append(text, copied, text.Length - copied).ToString();
        }

        public static string ApplyPunctuation(string text, PunctuationMode mode)
        {
            return ApplyPunctuationCore(text, mode, null, null);
        }

        // Only words that cannot naturally finish an English sentence (excluding prepositions like
        // "for", "with", "to", "from", "at", "in", "on", "by", "of", "that" which commonly end
        // valid sentences such as "That is what the money is for. James will pay it.").
        private static readonly HashSet<string> PunctuationIncompleteWords = new HashSet<string>(new string[] {
            "the", "a", "an", "and", "but", "or", "so", "because", "which", "when", "while", "if", "as", "than" },
            StringComparer.OrdinalIgnoreCase);

        // Closed set of common lowercase clause starters that are safe to lowercase when joining
        // a fragmented sentence (excludes personal/place names like James, Sarah, London and
        // standalone imperative verbs like Stop).
        private static readonly HashSet<string> PunctuationSafeLowercaseStarters = new HashSet<string>(new string[] {
            "the", "a", "an", "this", "that", "these", "those", "it", "its", "he", "him", "his", "she", "her",
            "they", "them", "their", "we", "us", "our", "you", "your", "there", "here", "then", "now", "also",
            "just", "still", "even", "only", "very", "really", "actually", "basically", "probably", "usually",
            "sometimes", "always", "never", "often", "maybe", "perhaps", "instead", "however", "otherwise",
            "therefore", "because", "since", "while", "when", "where", "if", "unless", "until", "before", "after",
            "although", "though", "whether", "what", "which", "who", "whom", "whose", "how", "why", "and", "but",
            "or", "so", "yet", "for", "with", "from", "into", "onto", "about", "around", "over", "under",
            "through", "during", "between", "without", "within", "against", "across", "toward", "towards",
            "is", "are", "was", "were", "be", "been", "being", "have", "has", "had", "do", "does", "did",
            "can", "could", "will", "would", "shall", "should", "must", "might", "not", "all", "some", "any",
            "every", "each", "many", "much", "more", "most", "other", "another", "such", "both", "either", "neither"
        }, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> PunctuationAbbreviations = new HashSet<string>(new string[] {
            "dr", "mr", "mrs", "ms", "prof", "sr", "jr", "st", "vs", "etc", "eg", "ie", "approx", "dept",
            "inc", "ltd", "corp", "fig", "no", "al" }, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> PunctuationContinuationConjunctions = new HashSet<string>(new string[] {
            "and", "but", "so", "or", "because", "which", "though", "although", "whereas", "while" },
            StringComparer.OrdinalIgnoreCase);

        // Protected-span-aware punctuation stage over the finished text. Protected matches are
        // recomputed on the final string and merged with literalSpans (e.g. replacement targets),
        // so dots inside or directly after code, paths, domains, versions and replacement text
        // are never touched. Balanced only repairs seam periods before a lowercase word. An ellipsis is a
        // pause: it goes where the sentence goes on, and is a normal full stop everywhere else. The same
        // for live typing: what is decided here depends on nothing behind the next word.
        private static string ApplyPunctuationCore(string text, PunctuationMode mode,
            HashSet<string> vocabularyWords, List<Span> literalSpans)
        {
            if (string.IsNullOrEmpty(text)) return text;
            if (!Enum.IsDefined(typeof(PunctuationMode), mode)) mode = PunctuationMode.Balanced;
            List<ProtectedMatch> protectedMatches;
            try { protectedMatches = FindProtectedMatches(text); }
            catch (RegexMatchTimeoutException) { return text; }
            if (protectedMatches == null) protectedMatches = new List<ProtectedMatch>();

            HashSet<int> removeDots = null;
            HashSet<int> commaDots = null;
            HashSet<int> lowerPositions = null;
            int sentenceWords = 0;
            int lastStart = -1;
            int lastEnd = -1;
            int len = text.Length;
            int i = 0;
            while (i < len)
            {
                char c = text[i];
                if (c == '\n' || c == '\r')
                {
                    sentenceWords = 0;
                    lastStart = -1;
                    lastEnd = -1;
                    i++;
                    continue;
                }
                if (char.IsLetter(c))
                {
                    int wordStart = i;
                    i = SkipPunctuationWord(text, i);
                    sentenceWords++;
                    lastStart = wordStart;
                    lastEnd = i;
                    continue;
                }
                if (c == '!' || c == '?')
                {
                    if (!IsProtectedPosition(protectedMatches, i))
                    {
                        sentenceWords = 0;
                        lastStart = -1;
                        lastEnd = -1;
                    }
                    i++;
                    continue;
                }
                if (c != '.')
                {
                    i++;
                    continue;
                }

                int dot = i;
                i++;
                bool insideProtected = IsProtectedPosition(protectedMatches, dot);
                while (i < len && text[i] == '.' && IsProtectedPosition(protectedMatches, i) == insideProtected) i++;
                bool ellipsis = i - dot > 1;
                if (ellipsis && (insideProtected || IsInsideLiteralSpan(literalSpans, dot))) continue;
                if (!insideProtected && (ellipsis || dot == 0))
                {
                    // Not "1...10", "...args" or "f(...)".
                    if ((i < len && !char.IsWhiteSpace(text[i]) && ClosingPunctuation.IndexOf(text[i]) < 0)
                        || (dot > 0 && "([{".IndexOf(text[dot - 1]) >= 0)) continue;
                    bool stays = KeepsStop(text, dot, i);
                    for (int k = stays ? dot + 1 : dot; k < i; k++) Mark(ref removeDots, k);
                    if (dot == 0) while (i < len && (text[i] == ' ' || text[i] == '\t')) Mark(ref removeDots, i++);
                    if (!stays) continue;
                }
                // A dot right after a protected token, or the token's own last character ("3 p.m."), is
                // never changed but still ends the sentence.
                bool protectedEnd = IsProtectedEndPosition(protectedMatches, insideProtected ? dot + 1 : dot);
                if (!protectedEnd && (insideProtected || IsInsideLiteralSpan(literalSpans, dot))) continue;
                if (protectedEnd || lastEnd != dot || lastStart < 0)
                {
                    sentenceWords = 0;
                    lastStart = -1;
                    lastEnd = -1;
                    continue;
                }

                string prevWord = text.Substring(lastStart, dot - lastStart);
                string prevLower = prevWord.ToLowerInvariant();
                bool prevIncomplete = PunctuationIncompleteWords.Contains(prevLower);
                bool blockedPrev = (lastStart > 0 && text[lastStart - 1] == '.')
                    || PunctuationAbbreviations.Contains(prevLower)
                    || (prevWord.Length == 1 && !prevIncomplete);

                int nextStart = -1;
                int nextEnd = -1;
                int j = i;
                if (j < len && (text[j] == ' ' || text[j] == '\t'))
                {
                    while (j < len && (text[j] == ' ' || text[j] == '\t')) j++;
                    if (j < len && char.IsLetter(text[j]) && !IsProtectedPosition(protectedMatches, j))
                    {
                        nextStart = j;
                        nextEnd = SkipPunctuationWord(text, j);
                    }
                }

                bool softened = false;
                bool comma = false;
                bool lowerNext = false;
                if (!blockedPrev && nextStart >= 0)
                {
                    string nextWord = text.Substring(nextStart, nextEnd - nextStart);
                    if (nextWord.Length > 0 && nextWord[0] >= 'a' && nextWord[0] <= 'z')
                    {
                        softened = true;
                        comma = mode == PunctuationMode.Minimal;
                    }
                    else if (mode == PunctuationMode.FewerBreaks)
                    {
                        if (prevIncomplete)
                        {
                            lowerNext = CanLowercasePunctuationNextWord(text, nextStart, nextEnd, vocabularyWords);
                            softened = lowerNext || (ellipsis && IsPronounI(nextWord));
                        }
                        else if (sentenceWords >= 3 && sentenceWords < 28
                            && IsNormalCapitalizedWord(nextWord)
                            && PunctuationContinuationConjunctions.Contains(nextWord))
                        {
                            softened = true;
                            comma = true;
                            lowerNext = true;
                        }
                    }
                    else if (mode == PunctuationMode.Minimal)
                    {
                        if (prevIncomplete)
                        {
                            lowerNext = CanLowercasePunctuationNextWord(text, nextStart, nextEnd, vocabularyWords);
                            softened = lowerNext || (ellipsis && IsPronounI(nextWord));
                        }
                        else if (sentenceWords >= 3 && sentenceWords < 28
                            && CanLowercasePunctuationNextWord(text, nextStart, nextEnd, vocabularyWords))
                        {
                            softened = true;
                            comma = true;
                            lowerNext = true;
                        }
                    }
                }

                if (softened)
                {
                    if (comma) Mark(ref commaDots, dot);
                    else Mark(ref removeDots, dot);
                    if (lowerNext) Mark(ref lowerPositions, nextStart);
                }
                else
                {
                    sentenceWords = 0;
                    lastStart = -1;
                    lastEnd = -1;
                }
            }
            if (removeDots == null && commaDots == null) return text;
            StringBuilder result = new StringBuilder(len);
            for (int pos = 0; pos < len; pos++)
            {
                if (removeDots != null && removeDots.Contains(pos)) continue;
                if (commaDots != null && commaDots.Contains(pos))
                {
                    result.Append(',');
                    continue;
                }
                char ch = text[pos];
                if (lowerPositions != null && lowerPositions.Contains(pos)) ch = char.ToLowerInvariant(ch);
                result.Append(ch);
            }
            return result.ToString();
        }

        private static void Mark(ref HashSet<int> positions, int position)
        {
            if (positions == null) positions = new HashSet<int>();
            positions.Add(position);
        }

        private const string ClosingPunctuation = ",;:?!)]}\"'”’";

        // Whether one full stop stays of the ellipsis in text[start, end): not at the beginning, not beside other
        // punctuation, and not before a word that goes on in lower case or a number.
        private static bool KeepsStop(string text, int start, int end)
        {
            if (start == 0 || text[start - 1] == '\n' || ".,;:?!".IndexOf(text[start - 1]) >= 0) return false;
            if (end < text.Length && ClosingPunctuation.IndexOf(text[end]) >= 0) return false;
            while (end < text.Length && text[end] != '\n' && !char.IsLetterOrDigit(text[end])) end++;
            return end == text.Length || text[end] == '\n' || char.IsUpper(text[end])
                || (start >= 3 && EqualsAsciiIgnoreCase(text, start - 3, "etc") && (start == 3 || !char.IsLetter(text[start - 4])));
        }

        private static bool IsPronounI(string word)
        {
            return word[0] == 'I' && (word.Length == 1 || word[1] == '\'' || word[1] == '’');
        }

        private static int SkipPunctuationWord(string text, int start)
        {
            int i = start + 1;
            int len = text.Length;
            while (i < len && char.IsLetter(text[i])) i++;
            while (i < len && (text[i] == '\'' || text[i] == '’'))
            {
                if (i + 1 >= len || !char.IsLetter(text[i + 1])) break;
                i++;
                while (i < len && char.IsLetter(text[i])) i++;
            }
            return i;
        }

        private static bool IsProtectedPosition(List<ProtectedMatch> protectedMatches, int pos)
        {
            for (int i = 0; i < protectedMatches.Count; i++)
            {
                ProtectedMatch match = protectedMatches[i];
                if (pos < match.Index) return false;
                if (pos < match.Index + match.Length) return true;
            }
            return false;
        }

        private static bool IsInsideLiteralSpan(List<Span> literalSpans, int pos)
        {
            if (literalSpans == null) return false;
            for (int i = 0; i < literalSpans.Count; i++)
            {
                Span span = literalSpans[i];
                if (pos < span.Start) return false;
                if (pos < span.End) return true;
            }
            return false;
        }

        private static bool IsProtectedEndPosition(List<ProtectedMatch> protectedMatches, int pos)
        {
            for (int i = 0; i < protectedMatches.Count; i++)
            {
                ProtectedMatch match = protectedMatches[i];
                if (match.Index + match.Length == pos) return true;
                if (match.Index > pos) return false;
            }
            return false;
        }

        private static bool IsNormalCapitalizedWord(string word)
        {
            if (word.Length < 2 || !char.IsLetter(word[0]) || !char.IsUpper(word[0])) return false;
            for (int i = 1; i < word.Length; i++)
                if (!char.IsLetter(word[i]) || !char.IsLower(word[i])) return false;
            return true;
        }

        private static bool CanLowercasePunctuationNextWord(string text, int start, int end, HashSet<string> vocabularyWords)
        {
            int wordLen = end - start;
            if (wordLen < 2) return false;
            char first = text[start];
            if (!char.IsLetter(first)) return false;
            if (first == 'I' && (text[start + 1] == '\'' || text[start + 1] == '’')) return false;
            int upperCount = 0;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '\'' || c == '’') return false;
                if (!char.IsLetter(c)) return false;
                if (char.IsUpper(c)) upperCount++;
            }
            if (upperCount >= 2) return false;
            if (end < text.Length)
            {
                char after = text[end];
                if (char.IsLetterOrDigit(after) || after == '_') return false;
                if (after == '.' && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1])) return false;
            }
            if (IsWeekdaySlice(text, start, wordLen) || IsMonthSlice(text, start, wordLen)) return false;
            StringBuilder lowered = new StringBuilder(wordLen);
            for (int i = start; i < end; i++)
                if (char.IsLetter(text[i])) lowered.Append(char.ToLowerInvariant(text[i]));
            string lowerWord = lowered.ToString();
            if (lowerWord.Length == 0) return false;
            if (!PunctuationSafeLowercaseStarters.Contains(lowerWord)) return false;
            if (vocabularyWords != null && vocabularyWords.Count > 0 && vocabularyWords.Contains(lowerWord)) return false;
            return true;
        }

        // Finds the start index of the next possible TechnicalText match (localhost <port>, <name> at <domain>, <label> dot <tld>).
        private static int FindNextTechnicalCandidate(string text, int from, out int triggerEnd)
        {
            int len = text.Length;
            triggerEnd = len;
            for (int i = from; i < len; i++)
            {
                char c = text[i];
                // 1. "localhost" followed by horizontal space and digit
                if ((c == 'l' || c == 'L') && i + 10 < len &&
                    (text[i + 9] == ' ' || text[i + 9] == '\t') &&
                    EqualsAsciiIgnoreCase(text, i, "localhost"))
                {
                    triggerEnd = i + 9;
                    return i;
                }
                // 2. Horizontal space followed by "at" or "dot" followed by horizontal space
                if (c == ' ' || c == '\t')
                {
                    int kw = i + 1;
                    while (kw < len && (text[kw] == ' ' || text[kw] == '\t')) kw++;
                    if (kw + 2 < len)
                    {
                        char k0 = text[kw];
                        bool isAt = (k0 == 'a' || k0 == 'A') && (text[kw + 1] == 't' || text[kw + 1] == 'T') &&
                            (text[kw + 2] == ' ' || text[kw + 2] == '\t');
                        bool isDot = !isAt && kw + 3 < len &&
                            (k0 == 'd' || k0 == 'D') && (text[kw + 1] == 'o' || text[kw + 1] == 'O') &&
                            (text[kw + 2] == 't' || text[kw + 2] == 'T') &&
                            (text[kw + 3] == ' ' || text[kw + 3] == '\t');
                        if (isAt || isDot)
                        {
                            // Walk back from i to the start of the preceding name/label token.
                            int start = i;
                            while (start > from)
                            {
                                char p = text[start - 1];
                                if ((p >= 'a' && p <= 'z') || (p >= '0' && p <= '9') || p == '-' || (isAt && (p == '_' || p == '.')))
                                    start--;
                                else
                                    break;
                            }
                            if (start < i)
                            {
                                triggerEnd = kw + (isAt ? 2 : 3);
                                return start;
                            }
                            // Skip past the keyword if no valid preceding token existed.
                            i = kw + (isAt ? 1 : 2);
                        }
                    }
                }
            }
            return -1;
        }

        private static bool Covers(Span span, Group group)
        {
            return group.Success && span.Start == group.Index && span.End == group.Index + group.Length;
        }

        private static string TrimTrigger(string text)
        {
            int end = text.Length;
            while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || char.IsPunctuation(text[end - 1]))) end--;
            int start = 0;
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            return text.Substring(start, end - start);
        }

        private enum CorrectionKind { None, Number, Weekday, Month, Name }

        private static readonly HashSet<string> SorryOpeners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "well", "thanks", "thank you", "hi", "hey", "right", "okay", "ok", "no", "yes", "yeah", "sure", "so", "oh", "sorry", "please"
        };

        private static readonly HashSet<string> CorrectionLeadWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "call", "choose", "email", "meet", "open", "pick", "send", "set", "ship", "tell", "use"
        };

        private static string FixCorrections(string text, ref List<ProtectedMatch> protectedMatches)
        {
            int len = text.Length;
            Regex anchored = null;
            int protectedIdx = 0;
            int[] starts = null;
            StringBuilder result = null;
            int copied = 0;
            int i = 0;

            while (i < len)
            {
                char c = text[i];
                if (c != ',' && c != '.' && c != '!')
                {
                    i++;
                    continue;
                }
                int cueWord = i + 1;
                while (cueWord < len && (text[cueWord] == ' ' || text[cueWord] == '\t')) cueWord++;
                if ((c == '.' || c == '!') && cueWord == i + 1) { i++; continue; }
                if (!StartsCorrectionCue(text, cueWord, c == ',')) { i++; continue; }

                // Walk backward from i to collect candidate starts of <before> (up to 11 words back, same line).
                int beforeEnd = i;
                while (beforeEnd > copied && (text[beforeEnd - 1] == ' ' || text[beforeEnd - 1] == '\t')) beforeEnd--;
                if (beforeEnd <= copied) { i++; continue; }

                if (starts == null) starts = new int[12];
                Match match = TryMatchCorrectionBefore(text, copied, beforeEnd, i, starts, ref anchored);
                if (match == null)
                {
                    i++;
                    continue;
                }

                Group before = match.Groups["before"];
                Group after = match.Groups["after"];
                string beforeItem = before.Value;
                string afterItem = after.Value;
                CorrectionKind kind = KindOf(beforeItem);
                if (kind == CorrectionKind.None || kind != KindOf(afterItem))
                {
                    i = match.Index + match.Length;
                    continue;
                }
                bool shortReply = match.Groups["shortReply"].Success;
                if (shortReply && (afterItem == "I" || CountHorizontalWords(text, after.Index, after.Length) > 3))
                {
                    i = match.Index + match.Length;
                    continue;
                }

                if (match.Groups["sorry"].Success && (IsSorryOpener(beforeItem) ||
                    (IsSentenceStart(text, before.Index) && (!shortReply || kind == CorrectionKind.Name))))
                {
                    i = match.Index + match.Length;
                    continue;
                }

                if (protectedMatches == null) protectedMatches = FindProtectedMatches(text);
                while (protectedIdx < protectedMatches.Count &&
                    (protectedMatches[protectedIdx].Index + protectedMatches[protectedIdx].Length <= match.Index ||
                     protectedMatches[protectedIdx].IsInteger))
                    protectedIdx++;
                if (protectedIdx < protectedMatches.Count && protectedMatches[protectedIdx].Index < after.Index + after.Length)
                {
                    i = match.Index + match.Length;
                    continue;
                }

                if (result == null) result = new StringBuilder(text.Length);
                result.Append(text, copied, match.Index - copied);
                copied = after.Index;
                i = match.Index + match.Length;
            }
            if (result == null) return text;
            protectedMatches = null;
            return result.Append(text, copied, text.Length - copied).ToString();
        }

        private static bool IsSorryOpener(string item)
        {
            if (SorryOpeners.Contains(item)) return true;
            if (item.Length <= 9 || !EqualsAsciiIgnoreCase(item, 0, "thank")) return false;
            int i = 5;
            while (i < item.Length && IsHorizontalSpace(item[i])) i++;
            return i > 5 && i + 3 == item.Length && EqualsAsciiIgnoreCase(item, i, "you");
        }

        private static bool StartsCorrectionCue(string text, int pos, bool isComma)
        {
            int rem = text.Length - pos;
            if (rem < 2) return false;
            char c = AsciiLower(text[pos]);
            if (c == 'n') return EqualsAsciiIgnoreCase(text, pos, "no");
            if (c == 's') return rem >= 5 && EqualsAsciiIgnoreCase(text, pos, "sorry");
            if (c == 'i') return rem >= 6 && (text[pos + 1] == ' ' || text[pos + 1] == '\t');
            if (isComma && c == 'a') return rem >= 8 && EqualsAsciiIgnoreCase(text, pos, "actually");
            return false;
        }

        private static Match TryMatchCorrectionBefore(string text, int minStart, int beforeEnd, int punctPos, int[] starts, ref Regex anchored)
        {
            // Collect up to 11 candidate token starts walking backward from beforeEnd.
            // (Longest NumberPhrase is 6 number words + up to 5 "and"s = 11 tokens.)
            int count = 0;
            int p = beforeEnd;
            while (p > minStart && count < 12)
            {
                // Walk back over one token (word chars, digits, apostrophes, +/-).
                int tokEnd = p;
                while (p > minStart)
                {
                    char ch = text[p - 1];
                    if (ch == '+' || ch == '-')
                    {
                        if (p < tokEnd && count < 12) starts[count++] = p;
                        p--;
                        if (ch == '+') break;
                        if (p == minStart || !IsLetterOrMarkChar(text[p - 1])) break;
                        continue;
                    }
                    if (!IsRegexWordChar(ch) && ch != '\'' && ch != '’')
                        break;
                    p--;
                }
                if (p < tokEnd && count < 12) starts[count++] = p;
                // Stop if we hit a non-horizontal-space separator.
                if (p <= minStart) break;
                char sep = text[p - 1];
                if (sep != ' ' && sep != '\t') break;
                while (p > minStart && (text[p - 1] == ' ' || text[p - 1] == '\t')) p--;
            }

            if (count == 0) return null;
            if (anchored == null) anchored = GetCorrectionsAnchoredRegex();
            // Try leftmost candidate first to match regex leftmost-longest semantics.
            for (int k = count - 1; k >= 0; k--)
            {
                Match m = anchored.Match(text, starts[k]);
                if (!m.Success || m.Index + m.Length <= punctPos) continue;
                // In "Call Alice. No, Bob.", the initial verb belongs to the sentence.
                Group before = m.Groups["before"];
                int wordEnd = before.Index;
                while (wordEnd < before.Index + before.Length && !IsHorizontalSpace(text[wordEnd])) wordEnd++;
                if (wordEnd < before.Index + before.Length && IsSentenceStart(text, before.Index) &&
                    IsCorrectionLead(text, before.Index, wordEnd)) continue;

                if (k + 1 < count && char.IsUpper(text[before.Index]) && char.IsUpper(text[starts[k + 1]]) &&
                    CountHorizontalWords(text, before.Index, before.Length) == 3)
                {
                    // Avoid treating the last three words of a longer name as the full item.
                    int previous = starts[k + 1];
                    int previousEnd = before.Index;
                    while (previousEnd > previous && IsHorizontalSpace(text[previousEnd - 1])) previousEnd--;
                    if (previousEnd < before.Index && !(IsSentenceStart(text, previous) && IsCorrectionLead(text, previous, previousEnd)))
                        return null;
                }
                return m;
            }
            return null;
        }

        private static bool IsCorrectionLead(string text, int start, int end)
        {
            return (end - start == 1 && text[start] == 'I') || CorrectionLeadWords.Contains(text.Substring(start, end - start));
        }

        private static bool FollowsEllipsis(string text, int index)
        {
            while (index > 0 && IsHorizontalSpace(text[index - 1])) index--;
            return index > 1 && text[index - 1] == '.' && text[index - 2] == '.';
        }

        private static bool IsSentenceStart(string text, int index)
        {
            while (index > 0 && IsHorizontalSpace(text[index - 1])) index--;
            return index == 0 || IsSentencePunctuation(text[index - 1]) || text[index - 1] == '\r' || text[index - 1] == '\n';
        }

        private static bool IsHorizontalSpace(char c) { return c == ' ' || c == '\t'; }

        private static bool IsSentencePunctuation(char c) { return c == '.' || c == '!' || c == '?'; }

        private static int CountHorizontalWords(string text, int start, int length)
        {
            int count = 0;
            int end = start + length;
            int i = start;
            while (i < end)
            {
                while (i < end && (text[i] == ' ' || text[i] == '\t')) i++;
                if (i < end)
                {
                    count++;
                    while (i < end && text[i] != ' ' && text[i] != '\t') i++;
                }
            }
            return count;
        }

        private static CorrectionKind KindOf(string item)
        {
            int first = item[0] == '-' || item[0] == '+' ? 1 : 0;
            if (char.IsDigit(item[first]) || GetSpokenNumberRegex().IsMatch(item)) return CorrectionKind.Number;
            if (IsWeekdaySlice(item, 0, item.Length)) return CorrectionKind.Weekday;
            if (IsMonthSlice(item, 0, item.Length)) return CorrectionKind.Month;
            if (char.IsUpper(item[0])) return CorrectionKind.Name;
            return CorrectionKind.None;
        }

        private static bool IsWeekdaySlice(string text, int start, int length)
        {
            if (length < 6 || length > 9) return false;
            switch (AsciiLower(text[start]))
            {
                case 'm': return length == 6 && EqualsAsciiIgnoreCase(text, start, "monday");
                case 't': return (length == 7 && EqualsAsciiIgnoreCase(text, start, "tuesday")) ||
                                 (length == 8 && EqualsAsciiIgnoreCase(text, start, "thursday"));
                case 'w': return length == 9 && EqualsAsciiIgnoreCase(text, start, "wednesday");
                case 'f': return length == 6 && EqualsAsciiIgnoreCase(text, start, "friday");
                case 's': return (length == 6 && EqualsAsciiIgnoreCase(text, start, "sunday")) ||
                                 (length == 8 && EqualsAsciiIgnoreCase(text, start, "saturday"));
                default: return false;
            }
        }

        private static bool IsMonthSlice(string text, int start, int length)
        {
            if (length < 3 || length > 9) return false;
            switch (AsciiLower(text[start]))
            {
                case 'j': return (length == 4 && (EqualsAsciiIgnoreCase(text, start, "june") || EqualsAsciiIgnoreCase(text, start, "july"))) ||
                                 (length == 7 && EqualsAsciiIgnoreCase(text, start, "january"));
                case 'f': return length == 8 && EqualsAsciiIgnoreCase(text, start, "february");
                case 'm': return (length == 3 && EqualsAsciiIgnoreCase(text, start, "may")) ||
                                 (length == 5 && EqualsAsciiIgnoreCase(text, start, "march"));
                case 'a': return (length == 5 && EqualsAsciiIgnoreCase(text, start, "april")) ||
                                 (length == 6 && EqualsAsciiIgnoreCase(text, start, "august"));
                case 's': return length == 9 && EqualsAsciiIgnoreCase(text, start, "september");
                case 'o': return length == 7 && EqualsAsciiIgnoreCase(text, start, "october");
                case 'n': return length == 8 && EqualsAsciiIgnoreCase(text, start, "november");
                case 'd': return length == 8 && EqualsAsciiIgnoreCase(text, start, "december");
                default: return false;
            }
        }

        private static string CleanSpeech(string text, int start, int end, string part, string originalStart)
        {
            return CleanSpeechCore(text, start, end, part, originalStart, false);
        }

        private static string CleanSpeechLiveSafe(string text, int start, int end, string part, string originalStart, bool keepTrailingFiller)
        {
            return CleanSpeechCore(text, start, end, part, originalStart, keepTrailingFiller);
        }

        private static string CleanSpeechCore(string text, int start, int end, string part, string originalStart, bool keepTrailingFiller)
        {
            string clean = RemoveFillersFast(text, start, end, part, keepTrailingFiller);
            if (clean.Length != part.Length && start == 0 && end == text.Length && IsOnlyWhitespaceOrPunctuation(clean)) return "";
            if (HasHyphenSpace(clean))
            {
                try { clean = GetHyphenStuttersRegex().Replace(clean, ""); }
                catch (RegexMatchTimeoutException) { }
            }
            clean = CollapseRepeatsFast(clean);
            if (originalStart == null) return clean;
            int originalLetter = FirstLetter(originalStart);
            if (originalLetter < 0 || !char.IsUpper(originalStart[originalLetter])) return clean;
            int first = FirstLetter(clean);
            if (first >= 0 && char.IsLower(clean[first]))
                clean = clean.Substring(0, first) + char.ToUpperInvariant(clean[first]) + clean.Substring(first + 1);
            return clean;
        }

        private static bool IsOnlyWhitespaceOrPunctuation(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c)) return false;
            }
            return true;
        }

        private static bool HasHyphenSpace(string text)
        {
            int end = text.Length - 1;
            for (int i = 0; i < end; i++)
            {
                if (text[i] == '-' && (text[i + 1] == ' ' || text[i + 1] == '\t')) return true;
            }
            return false;
        }

        private static readonly HashSet<string> QuantityWords = new HashSet<string>((NumberWords +
            " mm cm m km ft yd mi mg g kg lb lbs oz ml l ms s min hr hz khz mhz ghz kb mb gb tb mah v mv w kw wh kwh" +
            " amps amperes volts watts meters metres centimeters millimeters kilograms grams liters litres milliseconds").Split(' '),
            StringComparer.OrdinalIgnoreCase);

        private static string RemoveFillersFast(string text, int start, int end, string part)
        {
            return RemoveFillersFast(text, start, end, part, false);
        }

        private static bool OnlyTrailingPunctuationOrSpace(string text, int index, int end)
        {
            for (int k = index; k < end; k++)
            {
                char c = text[k];
                if (char.IsWhiteSpace(c)) continue;
                if (c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':') continue;
                return false;
            }
            return true;
        }

        private static string RemoveFillersFast(string text, int start, int end, string part, bool keepTrailingFiller)
        {
            StringBuilder result = null;
            int copied = start;
            int capitalizeAt = -1;
            bool startedSentence = false;
            int i = start;
            while (i < end)
            {
                char c = AsciiLower(text[i]);
                if ((c != 'u' && c != 'e' && c != 'a' && c != 'h') ||
                    (i > start && IsSpeechBoundaryChar(text[i - 1])))
                {
                    i++;
                    continue;
                }
                int matchLen = MatchFillerWord(text, i, c, end - i);
                if (matchLen == 0)
                {
                    i++;
                    continue;
                }
                int next = i + matchLen;
                if (next < end && IsSpeechBoundaryChar(text[next]))
                {
                    i = next;
                    continue;
                }
                if (keepTrailingFiller && OnlyTrailingPunctuationOrSpace(text, next, end))
                {
                    i = next;
                    continue;
                }
                bool ambiguous = c == 'a' || c == 'h' || (c == 'e' && matchLen == 2);
                if (ambiguous && (!IsLowercaseAscii(text, i, next) ||
                    HasQuantityNeighbor(text, i - 1, -1) || HasQuantityNeighbor(text, next, 1)))
                {
                    i = next;
                    continue;
                }

                bool consecutive = i == copied && result != null;
                startedSentence = consecutive ? startedSentence : IsSentenceStart(text, i);
                // At the beginning and after "..." the filler's own capital tells whether a sentence starts.
                bool capitalize = startedSentence && (consecutive ? capitalizeAt == i : char.IsUpper(text[i]) || (i != 0 && !FollowsEllipsis(text, i)));
                while (next < end && IsHorizontalSpace(text[next])) next++;
                if (next < end && (text[next] == ',' || (startedSentence && IsSentencePunctuation(text[next])))) next++;
                while (next < end && IsHorizontalSpace(text[next])) next++;

                if (result == null) result = new StringBuilder(end - start);
                AppendWithCapital(result, text, copied, i, capitalizeAt);
                capitalizeAt = capitalize ? next : -1;
                copied = i = next;
            }
            if (result == null) return part;
            AppendWithCapital(result, text, copied, end, capitalizeAt);
            return result.ToString();
        }

        private static void AppendWithCapital(StringBuilder result, string text, int start, int end, int capitalizeAt)
        {
            if (capitalizeAt >= start && capitalizeAt < end && char.IsLower(text[capitalizeAt]))
            {
                result.Append(text, start, capitalizeAt - start).Append(char.ToUpperInvariant(text[capitalizeAt]));
                start = capitalizeAt + 1;
            }
            result.Append(text, start, end - start);
        }

        private static bool IsLowercaseAscii(string text, int start, int end)
        {
            for (int i = start; i < end; i++)
                if (!IsAsciiLower(text[i])) return false;
            return true;
        }

        private static bool HasQuantityNeighbor(string text, int index, int direction)
        {
            while (index >= 0 && index < text.Length && IsHorizontalSpace(text[index])) index += direction;
            if (index < 0 || index >= text.Length) return false;
            if (text[index] == ',')
            {
                index += direction;
                while (index >= 0 && index < text.Length && IsHorizontalSpace(text[index])) index += direction;
            }
            if (direction > 0 && index < text.Length && (text[index] == '+' || text[index] == '-')) index++;
            if (index >= 0 && index < text.Length && (text[index] == '%' || char.GetUnicodeCategory(text[index]) == UnicodeCategory.CurrencySymbol))
                index += direction;
            int edge = index;
            while (index >= 0 && index < text.Length && IsRegexWordChar(text[index]))
            {
                if (char.IsDigit(text[index])) return true;
                index += direction;
            }
            int length = Math.Abs(index - edge);
            return length > 0 && length <= 12 && QuantityWords.Contains(text.Substring(direction > 0 ? edge : index + 1, length));
        }

        private static int MatchFillerWord(string text, int i, char c0, int rem)
        {
            if (rem < 2) return 0;
            char c1 = AsciiLower(text[i + 1]);
            switch (c0)
            {
                case 'u':
                    if (c1 == 'm') return 2;
                    if (c1 == 'h') return (rem >= 3 && AsciiLower(text[i + 2]) == 'm') ? 3 : 2;
                    return 0;
                case 'e':
                    if (c1 == 'r') return (rem >= 3 && AsciiLower(text[i + 2]) == 'm') ? 3 : 2;
                    return 0;
                case 'a':
                    return c1 == 'h' ? 2 : 0;
                case 'h':
                    return (rem >= 3 && c1 == 'm' && AsciiLower(text[i + 2]) == 'm') ? 3 : 0;
                default:
                    return 0;
            }
        }

        // Exact equivalent of PhraseRepeats.Replace(clean, "${phrase}") followed by Stutters.Replace(clean, ...).
        private static string CollapseRepeatsFast(string text)
        {
            if (text.Length < 3) return text;
            List<WordToken> tokens = TokenizeSpeechWords(text);
            if (tokens.Count < 2) return text;

            // Pass 1: PhraseRepeats (2- and 3-word phrases, 3-word tried first matching greedy regex).
            string afterPhrases = CollapsePhraseRepeats(text, tokens);
            if (!object.ReferenceEquals(afterPhrases, text))
            {
                text = afterPhrases;
                tokens = TokenizeSpeechWords(text);
                if (tokens.Count < 2) return text;
            }

            // Pass 2: Single-word Stutters (preserving legitimate doubles: that, had, is).
            return CollapseWordStutters(text, tokens);
        }

        private static List<WordToken> TokenizeSpeechWords(string text)
        {
            List<WordToken> tokens = new List<WordToken>();
            int len = text.Length;
            int i = 0;
            while (i < len)
            {
                char c = text[i];
                if (!IsLetterChar(c))
                {
                    i++;
                    continue;
                }
                int start = i;
                bool validLeft = start == 0 || !IsSpeechBoundaryChar(text[start - 1]);
                i++;
                while (i < len && IsLetterOrMarkChar(text[i])) i++;
                while (i < len && (text[i] == '\'' || text[i] == '’'))
                {
                    int next = i + 1;
                    if (next >= len || !IsLetterOrMarkChar(text[next])) break;
                    i = next + 1;
                    while (i < len && IsLetterOrMarkChar(text[i])) i++;
                }
                int end = i;
                bool validRight = end == len || !IsSpeechBoundaryChar(text[end]);
                tokens.Add(new WordToken { Start = start, End = end, ValidLeft = validLeft, ValidRight = validRight });
            }
            return tokens;
        }

        private static string CollapsePhraseRepeats(string text, List<WordToken> tokens)
        {
            StringBuilder sb = null;
            int copied = 0;
            int n = tokens.Count;
            int i = 0;
            while (i + 3 < n)
            {
                if (!tokens[i].ValidLeft || !IsHorizontalSpaceNonEmpty(text, tokens[i].End, tokens[i + 1].Start))
                {
                    i++;
                    continue;
                }

                // Try 3-word phrase first (greedy third group in PhraseRepeats regex).
                if (i + 5 < n && IsHorizontalSpaceNonEmpty(text, tokens[i + 1].End, tokens[i + 2].Start))
                {
                    int matchEnd = MatchPhraseCopies(text, tokens, i, 3);
                    if (matchEnd >= 0)
                    {
                        if (sb == null) sb = new StringBuilder(text.Length);
                        sb.Append(text, copied, tokens[i + 2].End - copied);
                        copied = tokens[matchEnd - 1].End;
                        i = matchEnd;
                        continue;
                    }
                }

                // Try 2-word phrase.
                {
                    int matchEnd = MatchPhraseCopies(text, tokens, i, 2);
                    if (matchEnd >= 0)
                    {
                        if (sb == null) sb = new StringBuilder(text.Length);
                        sb.Append(text, copied, tokens[i + 1].End - copied);
                        copied = tokens[matchEnd - 1].End;
                        i = matchEnd;
                        continue;
                    }
                }

                i++;
            }
            return sb == null ? text : sb.Append(text, copied, text.Length - copied).ToString();
        }

        private static int MatchPhraseCopies(string text, List<WordToken> tokens, int startIdx, int phraseLen)
        {
            int n = tokens.Count;
            int nextIdx = startIdx + phraseLen;
            int copies = 0;
            while (nextIdx + phraseLen <= n)
            {
                if (!IsRepeatSeparator(text, tokens[nextIdx - 1].End, tokens[nextIdx].Start)) break;
                bool ok = true;
                for (int k = 0; k < phraseLen; k++)
                {
                    if (k > 0 && !IsHorizontalSpaceNonEmpty(text, tokens[nextIdx + k - 1].End, tokens[nextIdx + k].Start))
                    {
                        ok = false;
                        break;
                    }
                    WordToken a = tokens[startIdx + k];
                    WordToken b = tokens[nextIdx + k];
                    int lenA = a.End - a.Start;
                    if (lenA != b.End - b.Start ||
                        string.Compare(text, a.Start, text, b.Start, lenA, StringComparison.OrdinalIgnoreCase) != 0)
                    {
                        ok = false;
                        break;
                    }
                }
                if (!ok || !tokens[nextIdx + phraseLen - 1].ValidRight) break;
                copies++;
                nextIdx += phraseLen;
            }
            return copies > 0 ? nextIdx : -1;
        }

        private static string CollapseWordStutters(string text, List<WordToken> tokens)
        {
            StringBuilder sb = null;
            int copied = 0;
            int n = tokens.Count;
            int i = 0;
            while (i + 1 < n)
            {
                WordToken first = tokens[i];
                if (!first.ValidLeft) { i++; continue; }
                int firstLen = first.End - first.Start;
                int j = i + 1;
                while (j < n)
                {
                    WordToken next = tokens[j];
                    if (!next.ValidRight) break;
                    if (!IsRepeatSeparator(text, tokens[j - 1].End, next.Start) && !IsPauseBeforeRepeat(text, tokens[j - 1].End, next)) break;
                    if (next.End - next.Start != firstLen ||
                        string.Compare(text, first.Start, text, next.Start, firstLen, StringComparison.OrdinalIgnoreCase) != 0)
                        break;
                    j++;
                }
                if (j == i + 1)
                {
                    i++;
                    continue;
                }
                // Found a repeat run tokens[i .. j-1].
                bool keepDouble = IsLegitimateDouble(text, first.Start, firstLen);
                int keepEnd = keepDouble ? tokens[i + 1].End : first.End;
                int runEnd = tokens[j - 1].End;
                if (keepEnd < runEnd)
                {
                    if (sb == null) sb = new StringBuilder(text.Length);
                    sb.Append(text, copied, keepEnd - copied);
                    copied = runEnd;
                }
                i = j;
            }
            return sb == null ? text : sb.Append(text, copied, text.Length - copied).ToString();
        }

        private static bool IsLegitimateDouble(string text, int start, int length)
        {
            if (length == 4) return EqualsAsciiIgnoreCase(text, start, "that");
            if (length == 3) return EqualsAsciiIgnoreCase(text, start, "had");
            if (length == 2) return EqualsAsciiIgnoreCase(text, start, "is");
            return false;
        }

        private static bool IsHorizontalSpaceNonEmpty(string text, int start, int end)
        {
            if (start >= end) return false;
            for (int i = start; i < end; i++)
                if (text[i] != ' ' && text[i] != '\t') return false;
            return true;
        }

        // "the... the shop", but not "John... John said": that may be a new sentence.
        private static bool IsPauseBeforeRepeat(string text, int start, WordToken next)
        {
            string gap = text.Substring(start, next.Start - start).Replace("\u2026", "...");
            int dots = gap.IndexOf("...", StringComparison.Ordinal);
            return dots >= 0 && gap[gap.Length - 1] == ' ' && IsRepeatSeparator(gap.Remove(dots, 3), 0, gap.Length - 3)
                && (char.IsLower(text[next.Start]) || IsPronounI(text.Substring(next.Start, next.End - next.Start)));
        }

        private static bool IsRepeatSeparator(string text, int start, int end)
        {
            if (start >= end) return false;
            bool sawComma = false;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == ' ' || c == '\t') continue;
                if (c == ',' && !sawComma) { sawComma = true; continue; }
                return false;
            }
            return true;
        }

        private static bool IsLetterChar(char c)
        {
            if (c < 128) return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
            return char.IsLetter(c);
        }

        private static bool IsLetterOrMarkChar(char c)
        {
            if (c < 128) return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
            if (char.IsLetter(c)) return true;
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            return cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.SpacingCombiningMark || cat == UnicodeCategory.EnclosingMark;
        }

        private static bool IsSpeechBoundaryChar(char c)
        {
            if (c == '\'' || c == '’' || c == '-') return true;
            return IsRegexWordChar(c);
        }

        private static bool IsRegexWordChar(char c)
        {
            if (c < 128)
                return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
            if (char.IsLetterOrDigit(c)) return true;
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            return cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.ConnectorPunctuation ||
                cat == UnicodeCategory.DecimalDigitNumber;
        }

        private static int FirstLetter(string text)
        {
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text[i])) return i;
            return -1;
        }

        private static string MatchWholeToken(string token, PhraseIndex index)
        {
            if (token.Length == 0 || index.IsEmpty) return null;
            Phrase[] phrases;
            if (IsWordCharAt(token, 0))
            {
                int keyLen = LeadingWordCharRun(token, 0);
                phrases = index.FindWord(token, 0, keyLen);
            }
            else
            {
                phrases = index.FindNonWord(token[0]);
            }
            if (phrases == null) return null;
            for (int i = 0; i < phrases.Length; i++)
            {
                Phrase phrase = phrases[i];
                if (token.Length == phrase.From.Length &&
                    string.Equals(token, phrase.From, StringComparison.OrdinalIgnoreCase))
                    return phrase.To;
            }
            return null;
        }

        private static string RewritePhrases(string text, PhraseIndex index, List<Span> matches, int offset = 0)
        {
            if (index.IsEmpty) return text;
            StringBuilder result = null;
            int copied = 0;
            int len = text.Length;
            int i = 0;
            while (i < len)
            {
                if (IsWordCharAt(text, i))
                {
                    int wordEnd = LeadingWordCharRunEnd(text, i);
                    if (!IsWordAt(text, i - 1))
                    {
                        int wordLen = wordEnd - i;
                        Phrase[] phrases = index.FindWord(text, i, wordLen);
                        if (phrases != null)
                        {
                            bool matched = false;
                            for (int p = 0; p < phrases.Length; p++)
                            {
                                Phrase phrase = phrases[p];
                                int end = i + phrase.From.Length;
                                if (end > len || IsWordAt(text, end)) continue;
                                // First wordLen characters are already guaranteed to match OrdinalIgnoreCase.
                                if (phrase.From.Length > wordLen &&
                                    string.Compare(text, i + wordLen, phrase.From, wordLen, phrase.From.Length - wordLen, StringComparison.OrdinalIgnoreCase) != 0)
                                    continue;
                                if (result == null) result = new StringBuilder(len);
                                result.Append(text, copied, i - copied);
                                if (matches != null) matches.Add(new Span(offset + result.Length, offset + result.Length + phrase.To.Length));
                                result.Append(phrase.To);
                                copied = end;
                                i = end;
                                matched = true;
                                break;
                            }
                            if (matched) continue;
                        }
                    }
                    i = wordEnd;
                    continue;
                }

                if (index.HasNonWord && !IsWordAt(text, i - 1))
                {
                    Phrase[] phrases = index.FindNonWord(text[i]);
                    if (phrases != null)
                    {
                        bool matched = false;
                        for (int p = 0; p < phrases.Length; p++)
                        {
                            Phrase phrase = phrases[p];
                            int end = i + phrase.From.Length;
                            if (end > len || IsWordAt(text, end)) continue;
                            if (string.Compare(text, i, phrase.From, 0, phrase.From.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                            if (result == null) result = new StringBuilder(len);
                            result.Append(text, copied, i - copied);
                            if (matches != null) matches.Add(new Span(offset + result.Length, offset + result.Length + phrase.To.Length));
                            result.Append(phrase.To);
                            copied = end;
                            i = end;
                            matched = true;
                            break;
                        }
                        if (matched) continue;
                    }
                }
                i++;
            }
            return result == null ? text : result.Append(text, copied, len - copied).ToString();
        }

        private static int LeadingWordCharRun(string text, int start)
        {
            return LeadingWordCharRunEnd(text, start) - start;
        }

        private static int LeadingWordCharRunEnd(string text, int start)
        {
            int i = start + 1;
            int len = text.Length;
            while (i < len && IsWordCharAt(text, i)) i++;
            return i;
        }

        private static bool IsWordAt(string text, int index)
        {
            if (index < 0 || index >= text.Length) return false;
            char c = text[index];
            if (c == '\'' || c == '’') return IsWordCharAt(text, index - 1) && IsWordCharAt(text, index + 1);
            return IsWordCharAt(text, index);
        }

        private static bool IsWordCharAt(string text, int index)
        {
            if (index < 0 || index >= text.Length) return false;
            char c = text[index];
            if (c < 128)
                return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
            if (char.IsLetterOrDigit(c)) return true;
            if (char.IsLowSurrogate(c) && index > 0 && char.IsHighSurrogate(text[index - 1])) index--;
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, index);
            return category <= UnicodeCategory.EnclosingMark || category == UnicodeCategory.DecimalDigitNumber
                || category == UnicodeCategory.ConnectorPunctuation;
        }

        private void AddFuzzyTerm(FuzzyTerm term)
        {
            Dictionary<int, List<FuzzyTerm>> codes;
            if (!fuzzy.TryGetValue(term.Words.Length, out codes))
                fuzzy.Add(term.Words.Length, codes = new Dictionary<int, List<FuzzyTerm>>());
            int code = SoundexKey(term.Letters);
            List<FuzzyTerm> terms;
            if (!codes.TryGetValue(code, out terms)) codes.Add(code, terms = new List<FuzzyTerm>());
            terms.Add(term);
            if (fuzzyBySkeleton != null && term.Skeleton.Length > 0)
            {
                int minPrefix = term.Skeleton.Length >= 3 ? 3 : term.Skeleton.Length;
                for (int p = minPrefix; p <= term.Skeleton.Length; p++)
                {
                    string key = term.Words.Length + "|" + term.Skeleton.Substring(0, p);
                    List<FuzzyTerm> skeletonTerms;
                    if (!fuzzyBySkeleton.TryGetValue(key, out skeletonTerms))
                        fuzzyBySkeleton.Add(key, skeletonTerms = new List<FuzzyTerm>());
                    if (!skeletonTerms.Contains(term)) skeletonTerms.Add(term);
                }
            }
        }

        private static string ConsonantSkeleton(char[] letters, int length)
        {
            if (length == 0) return "";
            StringBuilder skeleton = new StringBuilder(length);
            skeleton.Append(letters[0]);
            for (int i = 1; i < length; i++)
            {
                char c = letters[i];
                if (c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u') continue;
                if (skeleton.Length > 0 && skeleton[skeleton.Length - 1] == c) continue;
                skeleton.Append(c);
            }
            return skeleton.ToString();
        }

        private List<FuzzyTerm> FindSkeletonTerms(int wordCount, char[] letters, int length)
        {
            if (fuzzyBySkeleton == null || length == 0) return null;
            string skeleton = ConsonantSkeleton(letters, length);
            if (skeleton.Length == 0) return null;
            List<FuzzyTerm> merged = null;
            int minPrefix = skeleton.Length >= 3 ? 3 : skeleton.Length;
            for (int p = minPrefix; p <= skeleton.Length; p++)
            {
                List<FuzzyTerm> terms;
                string key = wordCount + "|" + skeleton.Substring(0, p);
                if (!fuzzyBySkeleton.TryGetValue(key, out terms)) continue;
                if (merged == null) merged = new List<FuzzyTerm>();
                for (int t = 0; t < terms.Count; t++)
                    if (!merged.Contains(terms[t])) merged.Add(terms[t]);
            }
            return merged;
        }

        private string RewriteFuzzy(string text, List<Span> exactTerms, ref int remaining, ref FuzzyWorkspace work)
        {
            if (fuzzy == null) return text;
            int len = text.Length;
            StringBuilder result = null;
            int exact = 0;
            int copied = 0;
            const int maxLetters = TextRules.MaxPhraseLength * 5 / 4;
            HashSet<string> common = null;

            int pos = 0;
            while (pos < len && remaining > 0)
            {
                while (pos < len && !IsAsciiLetter(text[pos])) pos++;
                if (pos >= len) break;
                int firstStart = pos;
                while (pos < len && IsAsciiLetter(text[pos])) pos++;
                int firstEnd = pos;

                if (firstStart < copied || IsWordAt(text, firstStart - 1)) continue;
                while (exact < exactTerms.Count && exactTerms[exact].End <= firstStart) exact++;

                if (work == null) work = new FuzzyWorkspace();
                char[] letterBuf = work.Letters;
                int letterLen = 0;
                List<int> wordStarts = work.WordStarts;
                List<int> wordLengths = work.WordLengths;
                List<bool> exactWords = work.ExactWords;
                wordStarts.Clear();
                wordLengths.Clear();
                exactWords.Clear();

                int spanIndex = exact;
                int end = firstStart;
                int bestEnd = end;
                FuzzyTerm best = null;

                int wStart = firstStart;
                int wEnd = firstEnd;
                while (wordStarts.Count < maxFuzzyWords)
                {
                    if (!HorizontalSpace(text, end, wStart)) break;
                    end = wEnd;
                    int wLen = wEnd - wStart;
                    if (IsWordAt(text, end) || letterLen + wLen > maxLetters) break;

                    wordStarts.Add(wStart);
                    wordLengths.Add(wLen);
                    for (int k = 0; k < wLen; k++) letterBuf[letterLen++] = AsciiLower(text[wStart + k]);

                    while (spanIndex < exactTerms.Count && exactTerms[spanIndex].End <= wStart) spanIndex++;
                    exactWords.Add(spanIndex < exactTerms.Count && exactTerms[spanIndex].Start < end);

                    Dictionary<int, List<FuzzyTerm>> codes;
                    List<FuzzyTerm> terms = null;
                    bool soundexHit = letterLen >= 4
                        && fuzzy.TryGetValue(wordStarts.Count, out codes)
                        && codes.TryGetValue(SoundexKey(letterBuf, letterLen), out terms);
                    if (!soundexHit && letterLen >= 4)
                        terms = FindSkeletonTerms(wordStarts.Count, letterBuf, letterLen);
                    if (terms != null)
                    {
                        string joined = new string(letterBuf, 0, letterLen);
                        if (common == null) common = GetCommonWords();
                        if (!common.Contains(joined))
                        {
                            FuzzyTerm match = NearestTerm(terms, text, wordStarts, wordLengths, exactWords, joined, work.Row, common);
                            if (match != null)
                            {
                                best = match;
                                bestEnd = end;
                            }
                        }
                    }

                    if (wordStarts.Count >= maxFuzzyWords) break;
                    // Find next ASCII word after wEnd
                    int next = wEnd;
                    while (next < len && !IsAsciiLetter(text[next])) next++;
                    if (next >= len) break;
                    wStart = next;
                    while (next < len && IsAsciiLetter(text[next])) next++;
                    wEnd = next;
                }

                if (best == null || misheardName != null && MisheardName.IsOrdinary(text, firstStart)) continue;
                if (result == null) result = new StringBuilder(len);
                result.Append(text, copied, firstStart - copied).Append(best.Term);
                copied = bestEnd;
                remaining--;
                if (pos < copied) pos = copied;
            }
            return result == null ? text : result.Append(text, copied, len - copied).ToString();
        }

        private static bool HorizontalSpace(string text, int start, int end)
        {
            for (int i = start; i < end; i++)
                if (text[i] != ' ' && text[i] != '\t') return false;
            return true;
        }

        private static FuzzyTerm NearestTerm(List<FuzzyTerm> terms, string text, List<int> wordStarts, List<int> wordLengths,
            List<bool> exactWords, string joined, int[] row, HashSet<string> common)
        {
            FuzzyTerm best = null, second = null;
            int bestDistance = 0, bestLength = 1, secondDistance = 0, secondLength = 1;
            string joinedSkeleton = ConsonantSkeleton(joined);
            for (int t = 0; t < terms.Count; t++)
            {
                FuzzyTerm term = terms[t];
                int length = Math.Max(term.Letters.Length, joined.Length);
                int limit = length / 5;
                // Conservative widening: only long terms sharing the first three letters and a
                // related consonant skeleton, with neither side a common word, may reach
                // distance 2 ("murma" -> "Murmur"). The ambiguity check below still applies.
                if (limit < 2 && term.Letters.Length >= 6 && joined.Length >= 5
                    && term.Letters[0] == joined[0] && term.Letters[1] == joined[1] && term.Letters[2] == joined[2]
                    && !common.Contains(term.Letters) && !common.Contains(joined)
                    && SkeletonPrefixRelated(term.Skeleton, joinedSkeleton))
                    limit = 2;
                if (Math.Abs(term.Letters.Length - joined.Length) > limit) continue;
                if (joined.Length == term.Letters.Length + 1 && joined[joined.Length - 1] == 's' &&
                    joined.StartsWith(term.Letters, StringComparison.Ordinal)) continue;
                if (ChangesKnownWord(term, text, wordStarts, wordLengths, exactWords, common)) continue;
                int distance = Levenshtein(term.Letters, joined, limit, row);
                if (distance > limit) continue;
                if (best == null || distance * bestLength < bestDistance * length)
                {
                    if (best != null && term.Term != best.Term)
                    {
                        second = best;
                        secondDistance = bestDistance;
                        secondLength = bestLength;
                    }
                    best = term;
                    bestDistance = distance;
                    bestLength = length;
                }
                else if (term.Term != best.Term && (second == null || distance * secondLength < secondDistance * length))
                {
                    second = term;
                    secondDistance = distance;
                    secondLength = length;
                }
            }
            // Compare the normalized scores exactly. A gap of 1/20 is enough.
            if (second != null && 20 * (secondDistance * bestLength - bestDistance * secondLength) < bestLength * secondLength)
                return null;
            return best;
        }

        private static bool ChangesKnownWord(FuzzyTerm term, string text, List<int> wordStarts, List<int> wordLengths,
            List<bool> exactWords, HashSet<string> common)
        {
            for (int i = 0; i < wordStarts.Count; i++)
            {
                int wStart = wordStarts[i];
                int wLen = wordLengths[i];
                string targetWord = term.Words[i];
                if (exactWords[i] && (wLen != targetWord.Length || string.Compare(text, wStart, targetWord, 0, wLen, StringComparison.Ordinal) != 0))
                    return true;
                if (wLen != targetWord.Length || string.Compare(text, wStart, targetWord, 0, wLen, StringComparison.OrdinalIgnoreCase) != 0)
                {
                    if (common.Contains(text.Substring(wStart, wLen)))
                        return true;
                }
            }
            return false;
        }

        private static int SoundexKey(string letters)
        {
            const string codes = "01230120022455012623010202";
            char c0 = letters[0];
            char c1 = '0', c2 = '0', c3 = '0';
            char previous = codes[c0 - 'a'];
            int count = 1;
            for (int i = 1; i < letters.Length && count < 4; i++)
            {
                char letter = letters[i];
                if (letter == 'h' || letter == 'w') continue;
                char code = codes[letter - 'a'];
                if (code != '0' && code != previous)
                {
                    if (count == 1) c1 = code;
                    else if (count == 2) c2 = code;
                    else c3 = code;
                    count++;
                }
                previous = code;
            }
            return (c0 << 24) | (c1 << 16) | (c2 << 8) | c3;
        }

        private static int SoundexKey(char[] letters, int length)
        {
            const string codes = "01230120022455012623010202";
            char c0 = letters[0];
            char c1 = '0', c2 = '0', c3 = '0';
            char previous = codes[c0 - 'a'];
            int count = 1;
            for (int i = 1; i < length && count < 4; i++)
            {
                char letter = letters[i];
                if (letter == 'h' || letter == 'w') continue;
                char code = codes[letter - 'a'];
                if (code != '0' && code != previous)
                {
                    if (count == 1) c1 = code;
                    else if (count == 2) c2 = code;
                    else c3 = code;
                    count++;
                }
                previous = code;
            }
            return (c0 << 24) | (c1 << 16) | (c2 << 8) | c3;
        }

        private static int Levenshtein(string term, string input, int limit, int[] row)
        {
            int inputLen = input.Length;
            int termLen = term.Length;
            for (int j = 0; j <= inputLen; j++) row[j] = j;
            for (int i = 1; i <= termLen; i++)
            {
                char tc = term[i - 1];
                int diagonal = row[0];
                row[0] = i;
                int minimum = i;
                for (int j = 1; j <= inputLen; j++)
                {
                    int above = row[j];
                    int left = row[j - 1];
                    int minInsDel = (above < left ? above : left) + 1;
                    int sub = diagonal + (tc == input[j - 1] ? 0 : 1);
                    int val = minInsDel < sub ? minInsDel : sub;
                    row[j] = val;
                    if (val < minimum) minimum = val;
                    diagonal = above;
                }
                if (minimum > limit) return limit + 1;
            }
            return row[inputLen];
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        private static bool IsAsciiLower(char c)
        {
            return c >= 'a' && c <= 'z';
        }

        private static char AsciiLower(char c)
        {
            return (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
        }

        private static bool EqualsAsciiIgnoreCase(string text, int start, string lowerLiteral)
        {
            int len = lowerLiteral.Length;
            if (start + len > text.Length) return false;
            for (int i = 0; i < len; i++)
            {
                char c = text[start + i];
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                if (c != lowerLiteral[i]) return false;
            }
            return true;
        }
    }
}
