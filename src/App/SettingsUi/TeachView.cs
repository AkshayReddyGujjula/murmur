using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace Murmur.App.SettingsUi
{
    // Teach a word: type it, say it three times, check it. Laid over the window.
    internal sealed class TeachView : StackPanel
    {
        private readonly SettingsWindow host;
        private readonly TeachModel model = new TeachModel();
        private readonly TextBlock[] stepNames = new TextBlock[3];
        private readonly Border[] stepLines = new Border[3];
        private readonly Grid screen = new Grid();
        private readonly ContentControl foot = new ContentControl { Focusable = false };
        private SpeakPanel speak;
        private int step;
        private bool more, changed;

        // change: the word is only a start, so it is shown for editing first.
        internal static TeachView Open(SettingsWindow host, string word, bool change = false)
        {
            TeachView view = new TeachView(host);
            if (!String.IsNullOrEmpty(word)) view.model.SetWord(word);
            view.Named(UiText.Say("teach.windowTitle"));
            FrameworkElement focus = view.Draw(change || String.IsNullOrEmpty(word) ? 0 : 1);
            host.Show(view, focus, view.Closed, view.foot, 560);
            return view;
        }

        private TeachView(SettingsWindow host)
        {
            this.host = host;
            Grid steps = new Grid { Margin = new Thickness(0, 0, 0, 22) };
            for (int i = 0; i < 3; i++)
            {
                steps.ColumnDefinitions.Add(new ColumnDefinition());
                stepLines[i] = new Border { Height = 3, CornerRadius = new CornerRadius(1.5) };
                stepNames[i] = Make.Text(UiText.Say("teach.steps." + (i + 1)), "Mut", 12.5).At(0, 7, 0, 0);
                StackPanel part = new StackPanel { Margin = new Thickness(i == 0 ? 0 : 4, 0, i == 2 ? 0 : 4, 0) };
                part.Children.Add(stepLines[i]);
                part.Children.Add(stepNames[i]);
                Grid.SetColumn(part, i);
                steps.Children.Add(part);
            }
            Children.Add(steps);
            screen.MinHeight = 280;
            Children.Add(screen);
        }

        internal TeachModel Model { get { return model; } }
        internal int Step { get { return step; } }
        internal SpeakPanel Speak { get { return speak; } }

        private void Closed()
        {
            if (speak != null) speak.Dispose();
            if (changed) host.WordsChanged();
        }

        // Shows one step (3 = saved) and returns what should have the focus.
        internal FrameworkElement Draw(int to)
        {
            step = to;
            if (speak != null) { speak.Dispose(); speak = null; }
            for (int i = 0; i < 3; i++)
            {
                stepLines[i].Colour(Border.BackgroundProperty, i < step ? "Ok" : i == step ? "Ink" : "Line2");
                stepNames[i].Colour(TextBlock.ForegroundProperty, i <= step ? "Ink" : "Mut");
                stepNames[i].Named(UiText.Say("teach.steps." + (i + 1)) + (i < step ? ", done" : i == step ? ", now" : ""));
            }
            FrameworkElement focus;
            StackPanel page = new StackPanel();
            if (step == 0) focus = DrawType(page);
            else if (step == 1) focus = DrawSay(page);
            else if (step == 2) focus = DrawCheck(page);
            else focus = DrawSaved(page);
            screen.Children.Clear();
            screen.Children.Add(page);
            Look.Enter(page, 8);
            if (IsLoaded) host.FocusSoon(focus);
            return focus;
        }

        private static TextBlock Title(string text)
        {
            TextBlock title = Make.Text(text, "Ink", 22, true);
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
            return title;
        }

        private void Foot(FrameworkElement left, FrameworkElement right)
        {
            Grid line = new Grid();
            left.HorizontalAlignment = HorizontalAlignment.Left;
            right.HorizontalAlignment = HorizontalAlignment.Right;
            line.Children.Add(left);
            line.Children.Add(right);
            foot.Content = line;
        }

        // 1. Type it.
        private FrameworkElement DrawType(StackPanel page)
        {
            page.Children.Add(Title(UiText.Say("teach.step1.title")));
            page.Children.Add(Make.Text(UiText.Say("teach.step1.hint"), "Mut").At(0, 6, 0, 16));
            TextBox word = new TextBox { Text = model.Word, FontSize = 20, Padding = new Thickness(14, 10, 14, 10), Tag = UiText.Say("teach.step1.placeholder"), MaxLength = Core.TextRules.MaxPhraseLength };
            word.Named(UiText.Say("teach.step1.inputLabel"), UiText.Say("teach.step1.hint"));
            page.Children.Add(word);
            Button next = Make.Button(UiText.Say("teach.step1.nextButton"), delegate { model.SetWord(word.Text); Draw(1); }, "Primary");
            next.IsEnabled = word.Text.Trim().Length > 0;
            next.IsDefault = true;
            word.TextChanged += delegate { next.IsEnabled = word.Text.Trim().Length > 0; };
            word.CaretIndex = word.Text.Length;
            Foot(Make.Button(UiText.Say("teach.step1.cancelButton"), host.CloseOverlay, "Quiet"), next);
            return word;
        }

        // 2. Say it.
        private FrameworkElement DrawSay(StackPanel page)
        {
            bool done = model.Tries.Count >= TeachModel.Enough && !more;
            TextBlock title = Title(UiText.Say(done ? "teach.step2.doneTitle" : model.Phrase == null ? "teach.step2.title" : "teach.step2.phraseTitle", "word", model.Word, "phrase", model.Phrase));
            title.TextAlignment = TextAlignment.Center;
            page.Children.Add(title);
            Button next = Make.Button(UiText.Say("teach.step2.nextButton"), delegate { more = false; Draw(2); }, "Primary");
            FrameworkElement focus = next;
            if (done) page.Children.Add(Center(Make.Text(UiText.Say("teach.step2.hintDone"), "Mut")).At(0, 8, 0, 22));
            else
            {
                speak = new SpeakPanel(host, false);
                int left = TeachModel.Enough - model.Tries.Count;
                speak.Idle(UiText.Say(model.Tries.Count == 0 ? "teach.step2.hintInitial" : left > 0 ? "teach.step2.hintNext" : "teach.step2.hintMore", "remaining", left.ToString()));
                speak.Heard += delegate(string heard) { model.AddHeard(heard); if (model.Tries.Count >= TeachModel.Enough) more = false; Draw(1); };
                speak.PhaseChanged += delegate { if (speak != null) next.IsEnabled = model.Tries.Count > 0 && speak.State == SpeakPanel.Phase.Idle; };
                page.Children.Add(speak);
                focus = speak.RecordButton;
            }
            page.Children.Add(Slots());

            if (done)
            {
                if (model.AlwaysRight) page.Children.Add(Center(Make.Text(UiText.Say("teach.step2.heardRightEveryTime", "word", model.Word), "Mut")).At(0, 14, 0, 0));
                Button again = Make.Button(UiText.Say("teach.step2.moreButton"), delegate { more = true; Draw(1); });
                again.HorizontalAlignment = HorizontalAlignment.Center;
                Make.Visible(again, model.MayTry);
                page.Children.Add(again.At(0, 12, 0, 0));
            }
            else page.Children.Add(PhraseChoice(title));

            StackPanel left2 = Make.Line(Make.Button(UiText.Say("teach.step2.backButton"), delegate { more = false; Draw(0); }, "Quiet"));
            if (model.Tries.Count == 0) left2.Children.Add(Make.Button(UiText.Say("teach.step2.skipButton"), delegate { Draw(2); }, "Quiet"));
            next.IsEnabled = model.Tries.Count > 0;
            Foot(left2, next);
            return focus;
        }

        private static TextBlock Center(TextBlock text) { text.TextAlignment = TextAlignment.Center; return text; }

        private FrameworkElement Slots()
        {
            WrapPanel slots = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
            for (int i = 0; i < Math.Max(TeachModel.Enough, model.Tries.Count); i++)
            {
                TeachModel.Try one = i < model.Tries.Count ? model.Tries[i] : null;
                string text = one == null ? (i + 1).ToString() : one.Right ? "\u2713  " + UiText.Say("teach.step2.slotHeardRight") : UiText.Say("teach.step2.slotHeardOther", "heard", one.Heard);
                TextBlock label = Center(Make.Text(text, one == null ? "Mut" : "Ink", 13));
                Border slot = new Border { Child = label, MinWidth = 124, MaxWidth = 230, Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(5), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
                slot.Colour(Border.BorderBrushProperty, one == null ? "Line2" : one.Right ? "Ok" : "Warn");
                slots.Children.Add(slot);
                if (one != null && i == model.Tries.Count - 1) Look.Enter(slot, 8);
            }
            return slots;
        }

        // Some words are only misheard inside a sentence.
        private FrameworkElement PhraseChoice(TextBlock title)
        {
            StackPanel panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            CheckBox inPhrase = new CheckBox { Content = UiText.Say("teach.step2.phraseSwitch"), IsChecked = model.Phrase != null, HorizontalAlignment = HorizontalAlignment.Center };
            TextBox phrase = new TextBox { Text = model.Phrase, Width = 300, Margin = new Thickness(0, 10, 0, 0), MaxLength = 200 };
            phrase.Named(UiText.Say("teach.step2.phraseLabel"));
            Make.Visible(phrase, model.Phrase != null);
            Make.OnSwitched(inPhrase, delegate { model.Phrase = inPhrase.IsChecked == true ? "open " + model.Word : null; Draw(1); });
            // Only the title says it, so nothing is drawn anew: the click that took the focus still counts.
            phrase.LostKeyboardFocus += delegate
            {
                if (phrase.Text.Trim().Length == 0 || model.Phrase == null) return;
                model.Phrase = phrase.Text.Trim();
                title.Height = title.ActualHeight;   // a longer phrase must not move the button under the pointer
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                title.Text = UiText.Say("teach.step2.phraseTitle", "phrase", model.Phrase);
            };
            panel.Children.Add(inPhrase);
            panel.Children.Add(phrase);
            return panel;
        }

        // 3. Check it.
        private FrameworkElement DrawCheck(StackPanel page)
        {
            StackPanel example = new StackPanel();
            TextBlock title = Title(""), hint = Make.Text("", "Mut").At(0, 6, 0, 14);
            page.Children.Add(title);
            page.Children.Add(hint);
            page.Children.Add(example);
            StackPanel list = new StackPanel();
            page.Children.Add(list);
            Action refresh = null;
            refresh = delegate
            {
                List<string> chosen = model.Chosen();
                title.Text = UiText.Say(chosen.Count > 0 ? "teach.step3.title" : "teach.step3.titleSpelling", "word", model.Word);
                hint.Text = UiText.Say(model.Spellings.Count == 0 ? "teach.step3.hintSpelling" : "teach.step3.hint", "word", model.Word);
                example.Children.Clear();
                if (chosen.Count > 0)
                {
                    example.Children.Add(Sentence("teach.step3.beforeLabel", chosen[0], "Warn", true));
                    example.Children.Add(Sentence("teach.step3.afterLabel", model.Word, "Ok", false).At(0, 8, 0, 14));
                }
            };
            foreach (TeachModel.Spelling spelling in model.Spellings.ToArray()) list.Children.Add(SpellingRow(spelling, refresh));
            refresh();

            WrapPanel extras = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            page.Children.Add(extras);
            Expandable(page, extras, "teach.step3.typeButton", TypeSpelling);
            Expandable(page, extras, "teach.step3.testSentenceButton", TestSentence);

            Button save = Make.Button(UiText.Say("teach.step3.saveButton"), Save, "Primary");
            Foot(Make.Button(UiText.Say("teach.step3.backButton"), delegate { Draw(1); }, "Quiet"), save);
            return save;
        }

        private static Border Sentence(string label, string word, string colour, bool struck)
        {
            StackPanel lines = new StackPanel();
            lines.Children.Add(Make.Text(UiText.Say(label), "Mut", 12.5));
            string[] parts = UiText.Say("teach.step3.exampleSentence").Split(new string[] { "{word}" }, StringSplitOptions.None);
            TextBlock text = Make.Text("", "Ink", 15).At(0, 2, 0, 0);
            text.Inlines.Add(new Run(parts[0]));
            Run mark = new Run(word) { FontWeight = FontWeights.SemiBold };
            mark.SetResourceReference(TextElement.ForegroundProperty, colour);
            if (struck) mark.TextDecorations = TextDecorations.Strikethrough;
            text.Inlines.Add(mark);
            text.Inlines.Add(new Run(parts[1]));
            lines.Children.Add(text);
            return Make.Card(lines, 13);
        }

        private FrameworkElement SpellingRow(TeachModel.Spelling spelling, Action refresh)
        {
            Grid row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel left = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            CheckBox on = new CheckBox { IsChecked = spelling.On, Content = UiText.Say("teach.step3.replaceSwitch", "heard", spelling.Text, "word", model.Word), HorizontalAlignment = HorizontalAlignment.Left };
            Make.OnSwitched(on, delegate { spelling.On = on.IsChecked == true; refresh(); });
            left.Children.Add(on);
            if (spelling.Common) left.Children.Add(Make.Text(UiText.Say("teach.step3.commonWordInlineWarning", "heard", spelling.Text), "Warn", 13).At(54, 3, 0, 0));
            row.Children.Add(left);
            Button remove = Make.Button(UiText.Say("teach.step2.removeMishearingButton"), delegate { model.Spellings.Remove(spelling); Draw(2); }, "Quiet");
            remove.Named(UiText.Say("teach.step2.removeMishearingButton") + " " + spelling.Text);
            remove.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            return row;
        }

        // A button that makes room for the thing it names.
        private void Expandable(StackPanel page, WrapPanel buttons, string key, Func<FrameworkElement> make)
        {
            Button open = null;
            open = Make.Button(UiText.Say(key), delegate
            {
                buttons.Children.Remove(open);
                FrameworkElement content = make();
                page.Children.Add(content);
                Look.Enter(content, 8);
                content.Loaded += delegate { content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)); content.BringIntoView(); };
            });
            buttons.Children.Add(open.At(0, 0, 8, 8));
        }

        private FrameworkElement TypeSpelling()
        {
            StackPanel panel = new StackPanel { Margin = new Thickness(0, 10, 0, 6) };
            panel.Children.Add(Make.Text(UiText.Say("teach.step2.manualVariantLabel"), "Mut", 13).At(0, 0, 0, 6));
            Grid line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition());
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBox box = new TextBox { Tag = UiText.Say("teach.step2.manualVariantPlaceholder"), MaxLength = Core.TextRules.MaxPhraseLength };
            box.Named(UiText.Say("teach.step2.manualVariantLabel"));
            TextBlock error = Make.Live("Err");
            Action add = delegate
            {
                string spelling, wrong = model.AddTyped(box.Text, out spelling);
                if (wrong == null) Draw(2); else Make.Say(error, UiText.Say(wrong, "heard", spelling), "Err");
            };
            box.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; add(); } };
            Button button = Make.Button(UiText.Say("teach.step2.manualVariantButton"), add).At(8, 0, 0, 0);
            Grid.SetColumn(button, 1);
            line.Children.Add(box);
            line.Children.Add(button);
            panel.Children.Add(line);
            panel.Children.Add(error.At(0, 6, 0, 0));
            return panel;
        }

        private FrameworkElement TestSentence()
        {
            StackPanel panel = new StackPanel { Margin = new Thickness(0, 8, 0, 6) };
            speak = new SpeakPanel(host, true);
            speak.Idle(UiText.Say("teach.step3.testSentenceHint", "word", model.Word));
            StackPanel result = new StackPanel();
            speak.Heard += delegate(string raw)
            {
                result.Children.Clear();
                result.Children.Add(Said("teach.step3.testRawLabel", raw));
                result.Children.Add(Said("teach.step3.testWrittenLabel", model.Preview(raw, host.Store.TextRulesPath, host.Store.Current)).At(0, 8, 0, 0));
                speak.Idle(UiText.Say("teach.step3.testComplete"));
                Look.Enter(result, 8);
                result.BringIntoView();
            };
            panel.Children.Add(speak);
            panel.Children.Add(result);
            return panel;
        }

        internal static Border Said(string label, string text)
        {
            StackPanel lines = new StackPanel();
            lines.Children.Add(Make.Text(UiText.Say(label), "Mut", 12.5));
            TextBox words = new TextBox { Text = text, FontSize = 15, Margin = new Thickness(-2, 2, 0, 0) };
            words.SetResourceReference(StyleProperty, "Plain");
            lines.Children.Add(words.Named(UiText.Say(label)));
            return Make.Card(lines, 13);
        }

        private void Save()
        {
            List<string> common = model.ChosenCommon();
            if (common.Count == 0) { SaveNow(); return; }
            string words = String.Join("\", \"", common.ToArray());
            host.Confirm(UiText.Say("teach.step3.commonWordConfirmTitle"), UiText.Say("teach.step3.commonWordConfirmMessage", "heard", words, "word", model.Word),
                UiText.Say("teach.step3.commonWordConfirmYes"), UiText.Say("teach.step3.commonWordConfirmNo"), SaveNow,
                delegate { foreach (TeachModel.Spelling spelling in model.Spellings) if (spelling.Common) spelling.On = false; Draw(2); });
        }

        private int added;

        private void SaveNow()
        {
            string error = TeachModel.Save(host.Store.TextRulesPath, model.Word, model.Chosen(), "teach", out added);
            if (error != null) { host.Alert("That was not saved", error); return; }
            changed = true;
            host.Store.NotifyTray();
            Draw(3);
        }

        private FrameworkElement DrawSaved(StackPanel page)
        {
            page.VerticalAlignment = VerticalAlignment.Center;
            TextBlock tick = Look.Icon("\uE73E", 42, "Ok");
            tick.HorizontalAlignment = HorizontalAlignment.Center;
            page.Children.Add(tick.At(0, 12, 0, 12));
            page.Children.Add(Center(Title(UiText.Say("teach.saved.title", "word", model.Word))));
            page.Children.Add(Center(Make.Text(UiText.Say(added == 0 ? "teach.saved.spellingOnlyDetail" : added == 1 ? "teach.saved.oneVariantDetail" : "teach.saved.variantsDetail", "word", model.Word, "count", added.ToString())
                + " " + UiText.Say("teach.saved.hint"), "Mut")).At(0, 8, 0, 0));
            Button again = Make.Button(UiText.Say("teach.saved.teachAnotherButton"), delegate { model.SetWord(""); Draw(0); });
            Button close = Make.Button(UiText.Say("teach.saved.closeButton"), host.CloseOverlay, "Primary");
            Foot(again, close);
            return close;
        }
    }
}
