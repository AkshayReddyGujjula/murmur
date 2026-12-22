using System;
using System.Collections.Generic;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // What Teach a word knows, without a window: the word, what was heard each time and which of
    // those spellings will be replaced. Nothing is written before Save.
    internal sealed class TeachModel
    {
        internal const int Enough = 3, Most = 5;

        internal sealed class Try { internal string Heard; internal bool Right; internal string Spelling; }

        internal sealed class Spelling
        {
            internal string Text;
            internal bool On;
            internal bool Common { get { return VocabularyTeaching.IsCommonWordWarningNeeded(Text); } }
        }

        internal string Word = "";
        internal string Phrase;   // null: the word is said alone
        internal readonly List<Try> Tries = new List<Try>();
        internal readonly List<Spelling> Spellings = new List<Spelling>();

        internal void SetWord(string word)
        {
            word = word == null ? "" : word.Trim();
            if (word == Word) return;
            Word = word;
            Phrase = null;
            Tries.Clear();
            Spellings.Clear();
        }

        internal bool MayTry { get { return Tries.Count < Most; } }

        internal bool AlwaysRight { get { return Tries.Count > 0 && Spellings.Count == 0; } }

        // heard is normalised already (WordTeacher.Run).
        internal Try AddHeard(string heard)
        {
            bool phrase = !String.IsNullOrEmpty(Phrase);
            string variant = TeachWordDialog.VariantForHeard(phrase, Phrase, Word, heard);
            Try result = new Try { Heard = heard, Right = variant == null, Spelling = variant };
            Tries.Add(result);
            // A phrase that does not line up is kept whole and off, never saved blindly.
            bool clear = !phrase || VocabularyTeaching.ExtractMisheardVariantFromPhrase(Phrase, Word, heard) != null;
            if (variant != null && Find(variant) == null) Spellings.Add(new Spelling { Text = variant, On = clear && TeachWordDialog.CheckedByDefault(variant) });
            return result;
        }

        // Null, or the key of what is wrong with it.
        internal string AddTyped(string typed, out string spelling)
        {
            spelling = VocabularyTeaching.NormalizeHeard(typed);
            if (spelling.Length == 0) return "teach.errors.emptyVariant";
            if (VocabularyTeaching.SameAsTerm(Word, spelling)) return "teach.errors.sameAsWord";
            if (Find(spelling) != null) return "teach.errors.duplicateVariant";
            Spellings.Add(new Spelling { Text = spelling, On = TeachWordDialog.CheckedByDefault(spelling) });
            return null;
        }

        private Spelling Find(string text)
        {
            return Spellings.Find(delegate(Spelling s) { return String.Equals(s.Text, text, StringComparison.OrdinalIgnoreCase); });
        }

        internal List<string> Chosen()
        {
            List<string> chosen = new List<string>();
            foreach (Spelling spelling in Spellings) if (spelling.On) chosen.Add(spelling.Text);
            return VocabularyTeaching.Variants(Word, chosen);
        }

        internal List<string> ChosenCommon() { return Chosen().FindAll(VocabularyTeaching.IsCommonWordWarningNeeded); }

        // What dictation would write for this text once the word is saved.
        internal string Preview(string raw, string rulesPath, AppSettings settings)
        {
            TextRules rules;
            if (!TextRules.TryLoad(rulesPath, null, out rules)) rules = new TextRules();
            VocabularyTeaching.MergeVocabularyAliases(rules, Word, Chosen());
            TextPipeline pipeline = new TextPipeline(rules);
            pipeline.SetPunctuationMode(settings.PunctuationMode);
            bool pressEnter;
            return pipeline.Apply(raw, out pressEnter);
        }

        // Null when saved. Otherwise the text to show. prefix is "teach" or "fix".
        internal static string Save(string rulesPath, string word, IList<string> spellings, string prefix, out int added)
        {
            added = 0;
            TextRules rules;
            if (!TextRules.TryLoad(rulesPath, null, out rules)) return UiText.Say(prefix + ".errors.rulesUnreadable");
            VocabularyMergeResult result = VocabularyTeaching.MergeVocabularyAliases(rules, word, spellings);
            if (result.Error != null) return result.Error;
            if (result.AtCap && result.AddedAliases.Count == 0) return UiText.Say("teach.errors.listFull");
            try { rules.Save(rulesPath); }
            catch (Exception) { return UiText.Say(prefix + ".errors.saveFailed"); }
            added = result.AddedAliases.Count;
            return null;
        }
    }
}
