using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Murmur.App.Core;

namespace Murmur.App.SettingsUi
{
    // Fix a word: the last dictation with every word a button. Click the wrong one, type the right one.
    internal sealed class FixWordView : StackPanel
    {
        private readonly SettingsWindow host;
        private readonly string[] words;
        private readonly List<ToggleButton> buttons = new List<ToggleButton>();
        private readonly TextBlock status = Make.Live();
        private readonly StackPanel answer = new StackPanel();
        private readonly TextBox right = new TextBox { FontSize = 18, Padding = new Thickness(12, 9, 12, 9), MaxLength = TextRules.MaxPhraseLength };
        private readonly ContentControl foot = new ContentControl { Focusable = false };
        private Button save;
        private int first = -1, last = -1;
        private bool changed;

        // text null: the newest entry of the history.
        internal static FixWordView Open(SettingsWindow host, string text)
        {
            bool history = host.Store.Current.KeepHistory;
            if (text == null && history)
            {
                IList<HistoryEntry> items = new TranscriptHistory(host.Store.HistoryPath, 200).Items;
                if (items.Count > 0) text = items[0].Text;
            }
            FixWordView view = new FixWordView(host, text);
            FrameworkElement focus = String.IsNullOrWhiteSpace(text) ? view.DrawEmpty(history) : view.DrawWords();
            view.Named(UiText.Say("fix.windowTitle"));
            host.Show(view, focus, delegate { if (view.changed) host.WordsChanged(); }, view.foot, 640);
            return view;
        }

        private FixWordView(SettingsWindow host, string text)
        {
            this.host = host;
            words = (text ?? "").Split(new char[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            TextBlock title = Make.Text(UiText.Say("fix.title"), "Ink", 22, true);
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
            Children.Add(title);
        }

        internal IList<ToggleButton> Words { get { return buttons; } }
        internal TextBox Right { get { return right; } }
        internal string Status { get { return status.Text; } }

        private FrameworkElement DrawEmpty(bool history)
        {
            ((TextBlock)Children[0]).Text = UiText.Say("fix.windowTitle");
            Children.Add(Make.Text(UiText.Say(history ? "fix.errors.noRecentDictation" : "fix.errors.historyOff"), "Mut").At(0, 8, 0, 0));
            Button teach = Make.Button(UiText.Say("fix.teachButton"), Teach, "Primary");
            StackPanel line = Make.Line(Make.Button(UiText.Say("fix.closeButton"), host.CloseOverlay, "Quiet"));
            if (!history) line.Children.Add(Make.Button(UiText.Say("fix.errors.turnOnHistoryButton"), delegate { host.CloseOverlay(); host.Go(SettingsPages.History); }).At(8, 0, 0, 0));
            line.Children.Add(teach.At(10, 0, 0, 0));
            line.HorizontalAlignment = HorizontalAlignment.Right;
            foot.Content = line;
            return teach;
        }

        private FrameworkElement DrawWords()
        {
            Children.Add(Make.Text(UiText.Say("fix.hint"), "Mut").At(0, 6, 0, 12));
            WrapPanel text = new WrapPanel();
            // A very long dictation would be a wall of buttons; its end is what was said last.
            int start = Math.Max(0, words.Length - 300);
            for (int i = start; i < words.Length; i++)
            {
                int index = i;
                ToggleButton word = new ToggleButton { Content = words[i] };
                word.SetResourceReference(StyleProperty, "Word");
                word.Click += delegate { Pick(index); };
                word.Named(words[i]);
                buttons.Add(word);
                text.Children.Add(word);
            }
            KeyboardNavigation.SetDirectionalNavigation(text, KeyboardNavigationMode.Contained);
            KeyboardNavigation.SetTabNavigation(text, KeyboardNavigationMode.Once);
            Children.Add(Make.Card(new ScrollViewer { Content = text, MaxHeight = 210, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, 10));

            right.Named(UiText.Say("fix.correctionLabel"));
            right.TextChanged += delegate { if (first >= 0) Make.Say(status, ""); save.IsEnabled = right.Text.Trim().Length > 0 || (changed && first < 0); };
            right.KeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Enter && first >= 0) { e.Handled = true; Save(); } };
            answer.Children.Add(Make.Text(UiText.Say("fix.correctionPrompt"), "Ink", 15, true).At(0, 18, 0, 8));
            answer.Children.Add(right);
            answer.IsEnabled = false;
            Children.Add(answer);
            Children.Add(status.At(0, 10, 0, 0));
            status.MinHeight = 20;

            Grid last = new Grid();
            StackPanel left = Make.Line(Make.Button(UiText.Say("fix.closeButton"), host.CloseOverlay, "Quiet"), Make.Button(UiText.Say("fix.teachInsteadButton"), Teach, "Quiet"));
            left.HorizontalAlignment = HorizontalAlignment.Left;
            save = Make.Button(UiText.Say("fix.fixButton"), delegate { if (first >= 0) Save(); else host.CloseOverlay(); }, "Primary");
            save.HorizontalAlignment = HorizontalAlignment.Right;
            save.IsEnabled = false;
            last.Children.Add(left);
            last.Children.Add(save);
            foot.Content = last;
            return buttons[0];
        }

        // A word right beside the marked ones joins them ("cloud" + "code"); any other starts over.
        internal void Pick(int index)
        {
            if (first >= 0 && index == last + 1) last = index;
            else if (first >= 0 && index == first - 1) first = index;
            else if (index == first && index == last) first = last = -1;
            else first = last = index;
            Mark();
            if (first < 0) return;
            right.SelectAll();
            if (last == first) host.FocusSoon(right);
        }

        private void Mark()
        {
            int start = words.Length - buttons.Count;
            for (int i = 0; i < buttons.Count; i++) buttons[i].IsChecked = first >= 0 && i + start >= first && i + start <= last;
            answer.IsEnabled = first >= 0;
            save.Content = UiText.Say(first < 0 && changed ? "fix.doneButton" : "fix.fixButton");
            right.Text = first < 0 ? "" : Bare();
            save.IsEnabled = first >= 0 || changed;
            Make.Say(status, first >= 0 ? UiText.Say("fix.picked", "wrong", Bare()) : "");
        }

        // The marked words without the punctuation around them.
        private string Bare()
        {
            string text = String.Join(" ", words, first, last - first + 1);
            int start = 0, end = text.Length;
            while (start < end && !Char.IsLetterOrDigit(text[start])) start++;
            while (end > start && !Char.IsLetterOrDigit(text[end - 1])) end--;
            return end > start ? text.Substring(start, end - start) : text;
        }

        private void Save()
        {
            string wrong = Bare(), typed = right.Text.Trim();
            string error = typed.Length == 0 ? "fix.errors.emptyCorrection" : typed == wrong ? "fix.errors.sameWord" : null;
            if (error != null) { Make.Say(status, UiText.Say(error), "Err"); return; }
            // Only the capitals or a full stop differ: saving the spelling is enough, nothing is replaced everywhere.
            if (!VocabularyTeaching.SameAsTerm(typed, wrong) && VocabularyTeaching.IsCommonWordWarningNeeded(wrong))
                host.Confirm(UiText.Say("fix.commonWordWarningTitle"), UiText.Say("fix.commonWordWarningMessage", "wrong", wrong, "right", typed),
                    UiText.Say("fix.commonWordConfirmYes"), UiText.Say("fix.commonWordConfirmNo"), delegate { SaveNow(typed, wrong); });
            else SaveNow(typed, wrong);
        }

        private void SaveNow(string typed, string wrong)
        {
            int added;
            string error = TeachModel.Save(host.Store.TextRulesPath, typed, new string[] { wrong }, "fix", out added);
            if (error != null) { Make.Say(status, error, "Err"); return; }
            changed = true;
            host.Store.NotifyTray();
            int start = words.Length - buttons.Count;
            for (int i = first; i <= last; i++) { words[i] = i == first ? typed : ""; buttons[i - start].Content = words[i]; Make.Visible(buttons[i - start], i == first); }
            first = last = -1;
            Mark();
            Make.Say(status, "\u2713  " + UiText.Say("fix.saved", "wrong", wrong, "right", typed), "Ok");
            host.FocusSoon(save);
        }

        private void Teach()
        {
            string word = first >= 0 && right.Text.Trim() != Bare() ? right.Text.Trim() : null;
            host.CloseOverlay();
            TeachView.Open(host, word);
        }
    }
}
