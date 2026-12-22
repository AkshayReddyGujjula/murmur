using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // Teaching, the three word lists, a box to try them in and the voice commands.
    internal sealed class WordsPage : Page
    {
        private readonly ListPanel vocabulary, replacements, snippets, commands;
        private readonly CheckBox corrections;
        private readonly Button reset;
        private readonly Border broken;
        private readonly TextBox said = new TextBox { Tag = UiText.Say("words.testPlaceholder"), MinHeight = 62, MaxHeight = 140, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly TextBox written = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
        private readonly StackPanel result = new StackPanel();
        private TextRules shown;

        internal WordsPage(SettingsWindow host) : base(host)
        {
            StackPanel trouble = new StackPanel();
            trouble.Children.Add(Make.Text(UiText.Say("words.unreadable"), "Err"));
            Button open = Make.Button(UiText.Say("words.openFileButton"), OpenFile);
            open.HorizontalAlignment = HorizontalAlignment.Left;
            trouble.Children.Add(open.At(0, 12, 0, 0));
            broken = Make.Card(trouble).At(0, 0, 0, 14);
            Children.Add(broken);

            Group("Teach and fix", "teach");
            Row("teach-word", Make.Button(UiText.Say("home.teachButton"), delegate { TeachView.Open(Host, null); }, "Primary"));
            Row("fix-last-word", Make.Button(UiText.Say("home.fixButton"), delegate { FixWordView.Open(Host, null); }));
            Switch("auto-learn-words", delegate(AppSettings s) { return s.AutoLearnCorrections; }, delegate(AppSettings s, bool on) { s.AutoLearnCorrections = on; });
            Action("review-suggested-words", UiText.Say("words.reviewButton"), delegate
            {
                if (!SettingsIpc.Post(SettingsIpc.OpenCorrectionReview, IntPtr.Zero)) Host.Alert(UiText.Say("home.notRunning"), UiText.Say("words.reviewNotRunning"));
            });
            Switch("context-vocabulary", delegate(AppSettings s) { return s.ContextVocabulary; }, delegate(AppSettings s, bool on) { s.ContextVocabulary = on; });
            RuleSwitch("fuzzy-vocabulary", delegate(TextRules r) { return r.FuzzyVocabulary; }, delegate(TextRules r, bool on) { r.FuzzyVocabulary = on; });

            Group("Word lists", "lists");
            vocabulary = Words("vocabulary-list", WordKind.Vocabulary);
            vocabulary.Button(UiText.Say("words.importButton"), Import, 0);
            vocabulary.Button(UiText.Say("words.exportButton"), Export, 0);
            replacements = Words("replacements-list", WordKind.Replacement);
            snippets = Words("snippets-list", WordKind.Snippet);

            StackPanel test = new StackPanel();
            said.Named(UiText.Say("words.testPlaceholder"));
            said.TextChanged += delegate { Test(); };
            test.Children.Add(said);
            result.Children.Add(Make.Text(UiText.Say("words.testResult"), "Mut", 13).At(0, 10, 0, 2));
            written.SetResourceReference(StyleProperty, "Plain");
            AutomationProperties.SetLiveSetting(written.Named(UiText.Say("words.testResult")), AutomationLiveSetting.Polite);
            result.Children.Add(written);
            test.Children.Add(result);
            Row("test-word-rules", test, true);
            Action("open-rules-file", UiText.Say("words.openFileButton"), OpenFile);

            Group("Voice commands", "commands");
            RuleSwitch("use-voice-commands", delegate(TextRules r) { return r.UseVoiceCommands; }, delegate(TextRules r, bool on) { r.UseVoiceCommands = on; });
            corrections = RuleSwitch("fix-self-corrections", delegate(TextRules r) { return r.FixSelfCorrections; }, delegate(TextRules r, bool on) { r.FixSelfCorrections = on; });
            commands = Words("voice-commands-list", WordKind.Command);
            reset = commands.Button(UiText.Say("words.resetButton"), delegate { Host.SaveRules(delegate(TextRules r) { r.VoiceCommands = VoiceCommandRule.CreateDefaults(); return null; }); }, 0);
            commands.Button(UiText.Say("words.ownPhrasesButton"), delegate { Host.Go(SettingsPages.Words, "snippets"); snippets.List.Focus(); }, 0);
        }

        internal ListPanel Of(WordKind kind)
        {
            return kind == WordKind.Vocabulary ? vocabulary : kind == WordKind.Replacement ? replacements : kind == WordKind.Snippet ? snippets : commands;
        }

        internal TextBox Said { get { return said; } }
        internal string Written { get { return written.Text; } }

        private ListPanel Words(string id, WordKind kind)
        {
            ListPanel list = null;
            Func<object, bool> usable = delegate { return kind != WordKind.Command || shown.UseVoiceCommands; };
            list = new ListPanel(UiText.Of(id).Label, delegate(object rule)
            {
                WordEntry entry = new WordEntry(kind, rule);
                FrameworkElement right = list.RowSwitch(rule, entry.On, usable(rule));
                if (entry.Anywhere) right = Make.Line(Make.Text(UiText.Say("words.anywhereShort"), "Mut", 12), right);
                return ListPanel.Row(entry.First, entry.Detail, right, !entry.On || !usable(rule));
            }, delegate(object rule) { return new WordEntry(kind, rule).Spoken; }, 252, kind != WordKind.Command);
            list.Main = delegate(object rule) { if (usable(rule)) WordEntryView.Open(Host, kind, rule); };
            list.Toggle = delegate(object rule)
            {
                if (!usable(rule)) return;
                Host.SaveRules(delegate(TextRules r)
                {
                    object now = WordEntry.Find(r, kind, rule);
                    if (now == null) return UiText.Say("words.changedMeanwhile");
                    new WordEntry(kind, now).Switch();
                    return null;
                });
            };
            if (kind != WordKind.Command)
            {
                list.Button(UiText.Say("words.addButton"), delegate { WordEntryView.Open(Host, kind, null); }, 0);
                list.Remove = delegate
                {
                    System.Collections.IList chosen = list.SelectedAll;
                    Host.SaveRules(delegate(TextRules r)
                    {
                        foreach (object rule in chosen)
                        {
                            object now = WordEntry.Find(r, kind, rule);
                            if (now == null) return UiText.Say("words.changedMeanwhile");
                            WordEntry.List(r, kind).Remove(now);
                        }
                        return null;
                    });
                };
            }
            list.Button(UiText.Say("words.editButton"), delegate { list.Main(list.Selected); }, 1);
            if (kind != WordKind.Command) list.Button(UiText.Say("words.removeButton"), delegate { list.Remove(); }, 2);
            FrameworkElement row = Row(id, list, true);
            if (kind == WordKind.Snippet) Mark("snippets", row);
            return list;
        }

        internal override void Reload()
        {
            base.Reload();
            if (shown != Host.Rules.Current) Fill();
            Test();   // the punctuation style may be another one
        }

        private void Fill()
        {
            shown = Host.Rules.Current;
            Make.Visible(broken, !Host.Rules.Readable);
            vocabulary.Fill(shown.Vocabulary, UiText.Say("words.noVocabulary"));
            replacements.Fill(shown.Replacements, UiText.Say("words.noReplacements"));
            snippets.Fill(shown.Snippets, UiText.Say("words.noSnippets"));
            commands.Fill(shown.VoiceCommands, "");
            Enable(corrections, shown.UseVoiceCommands);
            reset.IsEnabled = shown.UseVoiceCommands;
        }

        private void Test()
        {
            written.Text = Host.Rules.Test(said.Text, Store.Current.PunctuationMode);
            Make.Visible(result, said.Text.Length > 0);
        }

        private void Import()
        {
            string file = Host.PickFile("Import vocabulary", "CSV files (*.csv)|*.csv|All files (*.*)|*.*");
            if (file == null) return;
            int added, merged;
            string error = Host.Rules.Import(file, out added, out merged);
            Reload();
            if (error != null) Host.Alert(UiText.Say("words.importFailed"), error);
            else Host.Alert(UiText.Say("words.imported"), UiText.Say("words.importedDetail", "added", added.ToString(), "updated", merged.ToString()));
        }

        private void Export()
        {
            string file = Host.PickNewFile("Export vocabulary", "CSV files (*.csv)|*.csv", "murmur-vocabulary.csv");
            if (file == null) return;
            string error = Host.Rules.Export(file);
            if (error != null) Host.Alert(UiText.Say("words.exportFailed"), error); else Host.Saved(UiText.Say("words.exported"));
        }

        private void OpenFile()
        {
            try
            {
                if (!File.Exists(Store.TextRulesPath)) new TextRules().Save(Store.TextRulesPath);
                using (Process.Start(System.IO.Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + Store.TextRulesPath + "\"")) { }
            }
            catch (Exception error) { Host.Alert(UiText.Say("words.openFailed"), error.Message); }
        }
    }

    internal enum WordKind { Vocabulary, Replacement, Snippet, Command }

    // One rule of any of the four lists, seen the same way.
    internal sealed class WordEntry
    {
        private readonly WordKind kind;
        private readonly object rule;

        internal WordEntry(WordKind kind, object rule) { this.kind = kind; this.rule = rule; }

        internal static System.Collections.IList List(TextRules rules, WordKind kind)
        {
            return kind == WordKind.Vocabulary ? rules.Vocabulary : kind == WordKind.Replacement ? rules.Replacements : kind == WordKind.Snippet ? (System.Collections.IList)rules.Snippets : rules.VoiceCommands;
        }

        // The same row in the lists as they are now, found by what it says. Null when it was changed or removed.
        internal static object Find(TextRules rules, WordKind kind, object rule)
        {
            WordEntry old = new WordEntry(kind, rule);
            foreach (object each in List(rules, kind))
            {
                WordEntry now = new WordEntry(kind, each);
                if (now.First == old.First && now.Second == old.Second && now.On == old.On && now.Anywhere == old.Anywhere) return each;
            }
            return null;
        }

        internal string First
        {
            get { return kind == WordKind.Vocabulary ? ((VocabularyRule)rule).Term : kind == WordKind.Replacement ? ((ReplacementRule)rule).From : kind == WordKind.Snippet ? ((SnippetRule)rule).Trigger : VoiceCommandRule.Label(((VoiceCommandRule)rule).Command); }
        }

        internal string Second
        {
            get
            {
                return kind == WordKind.Vocabulary ? String.Join("; ", ((VocabularyRule)rule).SoundsLike ?? new string[0]) : kind == WordKind.Replacement ? ((ReplacementRule)rule).To
                    : kind == WordKind.Snippet ? ((SnippetRule)rule).Text : String.Join("; ", ((VoiceCommandRule)rule).Phrases ?? new string[0]);
            }
        }

        internal string Detail
        {
            get
            {
                string second = Second.Trim();
                if (kind == WordKind.Vocabulary) return second.Length == 0 ? UiText.Say("words.spellingOnly") : UiText.Say("words.soundsLike", "heard", second);
                if (kind == WordKind.Command) return second.Length == 0 ? UiText.Say("words.noPhrase") : UiText.Say("words.say", "phrases", second);
                return second.Length == 0 ? UiText.Say("words.writesNothing") : "\u2192  " + second;
            }
        }

        internal bool On { get { return kind == WordKind.Vocabulary ? ((VocabularyRule)rule).Enabled : kind == WordKind.Replacement ? ((ReplacementRule)rule).Enabled : kind == WordKind.Snippet ? ((SnippetRule)rule).Enabled : ((VoiceCommandRule)rule).Enabled; } }
        internal bool Anywhere { get { return kind == WordKind.Snippet && ((SnippetRule)rule).Anywhere; } }
        internal string Spoken { get { return First + ". " + Detail + (On ? "" : ". Off"); } }

        internal void Switch()
        {
            if (kind == WordKind.Vocabulary) ((VocabularyRule)rule).Enabled = !On;
            else if (kind == WordKind.Replacement) ((ReplacementRule)rule).Enabled = !On;
            else if (kind == WordKind.Snippet) ((SnippetRule)rule).Enabled = !On;
            else ((VoiceCommandRule)rule).Enabled = !On;
        }
    }

    // Add or change one entry of a list.
    internal sealed class WordEntryView : StackPanel
    {
        private readonly SettingsWindow host;
        private readonly WordKind kind;
        private readonly object shown;   // as it was when this was opened; null: a new one
        private readonly TextBox first = new TextBox { MaxLength = TextRules.MaxPhraseLength }, second = new TextBox();
        private readonly CheckBox anywhere = new CheckBox();
        private readonly TextBlock problem = Make.Live("Err");
        private readonly bool added;

        // heard: the sounds-like spelling to begin with (History).
        internal static WordEntryView Open(SettingsWindow host, WordKind kind, object rule, string heard = null)
        {
            WordEntryView view = new WordEntryView(host, kind, rule, heard);
            StackPanel buttons = Make.Line(Make.Button("Cancel", host.CloseOverlay, "Quiet"), Make.Button(UiText.Say(rule == null ? "words.addButton" : "words.saveButton"), view.Save, "Primary").At(10, 0, 0, 0));
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            host.Show(view, kind == WordKind.Command ? view.second : view.first, null, buttons, 500);
            return view;
        }

        internal TextBox First { get { return first; } }
        internal TextBox Second { get { return second; } }
        internal CheckBox AnywhereBox { get { return anywhere; } }
        internal string Problem { get { return problem.Text; } }

        private WordEntryView(SettingsWindow host, WordKind kind, object rule, string heard)
        {
            this.host = host;
            this.kind = kind;
            added = rule == null;
            shown = rule;
            WordEntry entry = rule == null ? null : new WordEntry(kind, rule);
            string texts = "words." + (kind == WordKind.Vocabulary ? "vocabulary" : kind == WordKind.Replacement ? "replacement" : kind == WordKind.Snippet ? "snippet" : "command");
            string title = kind == WordKind.Command ? entry.First : UiText.Say(texts + (rule == null ? "AddTitle" : "EditTitle"));
            this.Named(title);
            TextBlock heading = Make.Text(title, "Ink", 22, true);
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
            Children.Add(heading);
            Children.Add(Make.Text(UiText.Say(texts + "Hint"), "Mut").At(0, 6, 0, 0));
            if (kind != WordKind.Command) Field(UiText.Say(texts + "First"), first);
            Field(UiText.Say(texts + "Second"), second);
            if (kind == WordKind.Snippet || kind == WordKind.Replacement) second.MaxLength = TextRules.MaxSnippetLength;
            if (kind == WordKind.Snippet)
            {
                second.AcceptsReturn = true;
                second.TextWrapping = TextWrapping.Wrap;
                second.MinHeight = 120;
                second.MaxHeight = 260;
                second.VerticalContentAlignment = VerticalAlignment.Top;
                second.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                anywhere.Content = UiText.Say("words.anywhere");
                anywhere.IsChecked = entry != null && entry.Anywhere;
                Children.Add(anywhere.At(0, 14, 0, 0));
            }
            if (entry != null) { first.Text = entry.First; second.Text = entry.Second.Replace("\r\n", "\n").Replace("\n", "\r\n"); }
            else if (heard != null) second.Text = heard.Length > TextRules.MaxPhraseLength ? heard.Substring(0, TextRules.MaxPhraseLength) : heard;
            first.CaretIndex = first.Text.Length;
            second.CaretIndex = second.Text.Length;
            Children.Add(problem.At(0, 12, 0, 0));
            Make.Visible(problem, false);
            second.TextChanged += delegate { Warn(); };
            first.TextChanged += delegate { Warn(); };
            Warn();
            PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key != Key.Enter || (second.AcceptsReturn && second.IsKeyboardFocused && Keyboard.Modifiers != ModifierKeys.Control) || !(e.OriginalSource is TextBox)) return;
                e.Handled = true;
                Save();
            };
        }

        private void Field(string label, TextBox box)
        {
            Children.Add(Make.Text(label).At(0, 16, 0, 6));
            Children.Add(box.Named(label));
        }

        // An everyday word as a sounds-like spelling changes it everywhere. Said, but allowed.
        private void Warn()
        {
            string common = kind == WordKind.Vocabulary ? Array.Find(WordRules.Split(second.Text), VocabularyTeaching.IsCommonWordWarningNeeded) : null;
            Say(common == null ? null : UiText.Say("words.commonWord", "heard", common, "word", first.Text.Trim().Length == 0 ? UiText.Say("words.yourWord") : first.Text.Trim()), "Warn");
        }

        private void Say(string text, string colour)
        {
            Make.Visible(problem, text != null);
            Make.Say(problem, text ?? "", colour);
        }

        private void Save()
        {
            string one = first.Text.Trim(), two = kind == WordKind.Snippet ? second.Text.Replace("\r\n", "\n") : second.Text;
            string[] parts = kind == WordKind.Vocabulary || kind == WordKind.Command ? WordRules.Split(two) : null;
            string wrong = kind == WordKind.Vocabulary ? WordRules.Phrase(one, "The word") ?? WordRules.Phrases(parts, "A sounds-like spelling")
                : kind == WordKind.Command ? WordRules.Phrases(parts, "A phrase")
                : WordRules.Phrase(one, "The phrase to say") ?? (kind == WordKind.Snippet && String.IsNullOrWhiteSpace(two) ? "The text to paste is empty." : null);
            if (wrong == null) wrong = host.Rules.Change(delegate(TextRules rules)
            {
                if (kind == WordKind.Vocabulary && added) return VocabularyTeaching.AddSoundsLike(rules, one, parts);
                System.Collections.IList list = WordEntry.List(rules, kind);
                object now = added ? null : WordEntry.Find(rules, kind, shown);
                if (!added && now == null) return UiText.Say("words.changedMeanwhile");
                if (kind == WordKind.Vocabulary) { VocabularyRule rule = (VocabularyRule)now; rule.Term = one; rule.SoundsLike = parts; }
                else if (kind == WordKind.Command) ((VoiceCommandRule)now).Phrases = parts;
                else if (kind == WordKind.Replacement)
                {
                    ReplacementRule rule = added ? new ReplacementRule { Enabled = true } : (ReplacementRule)now;
                    rule.From = one; rule.To = two;
                    if (added) list.Add(rule);
                }
                else
                {
                    SnippetRule rule = added ? new SnippetRule() : (SnippetRule)now;
                    rule.Trigger = one; rule.Text = two; rule.Anywhere = anywhere.IsChecked == true;
                    if (added) list.Add(rule);
                }
                return null;
            });
            if (wrong != null) { host.WordsChanged(); Say(wrong, "Err"); return; }
            host.CloseOverlay();
            host.WordsChanged();
            host.Saved(UiText.Say(added ? "words.added" : "words.saved"));
        }
    }
}
