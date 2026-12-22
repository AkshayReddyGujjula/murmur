using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // text-rules.json: vocabulary, replacements, snippets, voice commands and the clean-up switches.
    // Like the settings, each change is made on the file as it is now and saved at once.
    internal sealed class WordRules
    {
        private readonly SettingsStore store;
        private TextRules current;
        private bool readable;
        private DateTime stamp;

        internal WordRules(SettingsStore store) { this.store = store; }

        // Another object each time the file was read.
        internal TextRules Current { get { if (current == null) Read(); return current; } }
        internal bool Readable { get { if (current == null) Read(); return readable; } }

        private void Read()
        {
            stamp = SettingsStore.Stamp(store.TextRulesPath);
            readable = TextRules.TryLoad(store.TextRulesPath, null, out current);
        }

        internal void ReadIfChanged() { if (current == null || SettingsStore.Stamp(store.TextRulesPath) != stamp) Read(); }

        // Null when it was saved. row: the change names a row by its number, so it must be the list on screen.
        internal string Change(Func<TextRules, string> edit, bool row = false)
        {
            bool changed = current != null && SettingsStore.Stamp(store.TextRulesPath) != stamp;
            Read();
            if (!readable) return UiText.Say("words.unreadable");
            if (row && changed) return UiText.Say("words.changedMeanwhile");
            string problem = edit(current);
            if (problem == null && (current.Vocabulary.Count > TextRules.MaxEntries || current.Replacements.Count > TextRules.MaxEntries || current.Snippets.Count > TextRules.MaxEntries))
                problem = "Each list can hold at most " + TextRules.MaxEntries + " entries.";
            if (problem == null)
            {
                try { current.Save(store.TextRulesPath); store.NotifyTray(); }
                catch (Exception error) { problem = "Couldn't save word rules: " + error.Message; }
            }
            Read();
            return problem;
        }

        // The limits of TextPipeline, so that nothing typed here is dropped silently when it is read again.

        internal static string Phrase(string value, string what)
        {
            if (String.IsNullOrWhiteSpace(value)) return what + " is empty.";
            if (value.Trim().Length > TextRules.MaxPhraseLength) return what + " is longer than " + TextRules.MaxPhraseLength + " characters.";
            return null;
        }

        internal static string Phrases(string[] values, string what)
        {
            if (values.Length > TextRules.MaxAliases) return "There can be at most " + TextRules.MaxAliases + " of these.";
            foreach (string value in values) { string problem = Phrase(value, what); if (problem != null) return problem; }
            return null;
        }

        internal static string[] Split(string text)
        {
            List<string> parts = new List<string>();
            foreach (string part in (text ?? "").Split(';'))
                if (part.Trim().Length > 0 && !parts.Exists(delegate(string p) { return String.Equals(p, part.Trim(), StringComparison.OrdinalIgnoreCase); })) parts.Add(part.Trim());
            return parts.ToArray();
        }

        // Adds the terms of a CSV file, or their sounds-like spellings to terms that are there already.
        internal string Import(string file, out int added, out int merged)
        {
            int news = 0, old = 0;
            string error;
            try
            {
                if (new FileInfo(file).Length > TextRules.MaxFileBytes) throw new InvalidDataException("The file is larger than 16 MB.");
                List<VocabularyRule> imported = VocabularyCsv.Import(File.ReadAllText(file, Encoding.UTF8));
                error = Change(delegate(TextRules rules)
                {
                    foreach (VocabularyRule rule in imported)
                    {
                        VocabularyRule there = rules.Vocabulary.Find(delegate(VocabularyRule r) { return String.Equals(r.Term.Trim(), rule.Term, StringComparison.OrdinalIgnoreCase); });
                        string[] spellings = Split(String.Join(";", there == null ? new string[0] : there.SoundsLike ?? new string[0]) + ";" + String.Join(";", rule.SoundsLike));
                        string problem = Phrase(rule.Term, "A term") ?? Phrases(spellings, "A sounds-like spelling");
                        if (problem != null) return "\"" + (rule.Term.Length > 60 ? rule.Term.Substring(0, 60) + "\u2026" : rule.Term) + "\": " + problem;
                        if (there == null) { rules.Vocabulary.Add(new VocabularyRule { Term = rule.Term, SoundsLike = spellings }); news++; }
                        else { there.SoundsLike = spellings; old++; }
                    }
                    return null;
                });
            }
            catch (Exception problem) { error = "Couldn't import the file: " + problem.Message; }
            added = news;
            merged = old;
            return error;
        }

        internal string Export(string file)
        {
            try { File.WriteAllText(file, VocabularyCsv.Export(Current.Vocabulary), new UTF8Encoding(true)); return null; }
            catch (Exception error) { return "Couldn't export the file: " + error.Message; }
        }

        // What Murmur would write for a text somebody said.
        internal string Test(string said, PunctuationMode punctuation)
        {
            if (said.Length == 0) return "";
            try
            {
                TextPipeline pipeline = new TextPipeline(Current);
                pipeline.SetPunctuationMode(punctuation);
                bool enter;
                string written = pipeline.Apply(said, out enter);
                return enter ? written + "\r\n[then presses Enter]" : written;
            }
            catch (Exception error) { return "Couldn't run the rules: " + error.Message; }
        }
    }
}
