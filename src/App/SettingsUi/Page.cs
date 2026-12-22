using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // One page: headed groups of rows. Each control reads its value in a loader, so a reload is all
    // it takes to show what the tray changed meanwhile.
    internal abstract class Page : StackPanel
    {
        protected readonly SettingsWindow Host;
        protected bool Loading;
        private readonly List<Action> loaders = new List<Action>();
        private readonly Dictionary<FrameworkElement, StackPanel> labels = new Dictionary<FrameworkElement, StackPanel>();
        private readonly Dictionary<string, FrameworkElement> groups = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        private StackPanel rows;

        protected Page(SettingsWindow host)
        {
            Host = host;
            MaxWidth = 760;
            HorizontalAlignment = HorizontalAlignment.Stretch;
        }

        protected SettingsStore Store { get { return Host.Store; } }

        internal virtual void Reload()
        {
            Loading = true;
            try { foreach (Action load in loaders) load(); }
            finally { Loading = false; }
        }

        // The window came back to the front. The settings, the history or the models may have changed.
        internal virtual void Returned() { Reload(); }

        internal virtual void Closed() { }

        protected void OnLoad(Action load) { loaders.Add(load); }

        internal FrameworkElement FindGroup(string name)
        {
            FrameworkElement group;
            return name != null && groups.TryGetValue(name, out group) ? group : null;
        }

        // A row that Go finds by this name.
        protected void Mark(string name, FrameworkElement row) { groups[name] = row; }

        protected StackPanel Group(string title, string name = null)
        {
            if (title != null)
            {
                TextBlock heading = Make.Text(title, "Ink", 15, true).At(2, groups.Count == 0 ? 0 : 12, 0, 8);
                AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
                Children.Add(heading);
            }
            rows = new StackPanel();
            Border card = Make.Card(rows, 0).At(0, 0, 0, 14);
            Children.Add(card);
            if (name != null) groups[name] = title == null ? card : (FrameworkElement)Children[Children.Count - 2];
            return rows;
        }

        // Label, info icon and hint on the left, the control on the right (or below when it is wide).
        protected FrameworkElement Row(string id, FrameworkElement control, bool below = false)
        {
            SettingText text = UiText.Of(id);
            WrapLabel label = new WrapLabel(text.Label, new InfoIcon(id));
            StackPanel left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(label);
            if (text.Hint != null) left.Children.Add(Make.Text(text.Hint, "Mut", 13).At(0, 2, 0, 0));
            if (control != null && String.IsNullOrEmpty(AutomationProperties.GetName(control))) control.Named(text.Label, text.Hint);
            Grid row = new Grid();
            if (below)
            {
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                if (control != null) { Grid.SetRow(control, 1); if (control.Margin == new Thickness()) control.Margin = new Thickness(0, 10, 0, 0); }
            }
            else
            {
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                if (control != null) { Grid.SetColumn(control, 1); control.Margin = new Thickness(18, 0, 0, 0); }
                Panel several = control as Panel;
                ComboBox list = control as ComboBox ?? (several == null ? null : several.Children.OfType<ComboBox>().FirstOrDefault());
                // In a narrow window the list gives way, so that the label and its icon stay readable.
                if (list != null) row.SizeChanged += delegate { list.MaxWidth = Math.Max(110, row.ActualWidth - 170 - (control.ActualWidth - list.ActualWidth)); };
            }
            row.Children.Add(left);
            if (control != null) { row.Children.Add(control); labels[control] = left; }
            return Put(row);
        }

        // A message below the label and hint of this control's row.
        protected TextBlock Below(FrameworkElement control, string colour)
        {
            TextBlock message = Make.Live(colour).At(0, 4, 0, 0);
            message.FontSize = 13;
            Make.Visible(message, false);
            labels[control].Children.Add(message);
            return message;
        }

        protected static void Tell(TextBlock message, string text, string colour)
        {
            Make.Visible(message, !String.IsNullOrEmpty(text));
            Make.Say(message, text ?? "", colour);
        }

        // A control that has no effect right now, with its label. The info icon keeps working.
        protected void Enable(FrameworkElement control, bool on)
        {
            control.IsEnabled = on;
            StackPanel left;
            if (!labels.TryGetValue(control, out left)) return;
            ((WrapLabel)left.Children[0]).Dim(!on);
            for (int i = 1; i < left.Children.Count; i++) left.Children[i].Opacity = on ? 1 : 0.65;
        }

        // Anything as a row of the current group, with the line above it.
        protected FrameworkElement Put(FrameworkElement content)
        {
            Border row = new Border { Child = content, Padding = new Thickness(16, 12, 16, 12), MinHeight = 58, BorderThickness = new Thickness(0, rows.Children.Count == 0 ? 0 : 1, 0, 0) };
            row.Colour(Border.BorderBrushProperty, "Line");
            rows.Children.Add(row);
            return row;
        }

        protected CheckBox Switch(string id, Func<AppSettings, bool> get, Action<AppSettings, bool> set)
        {
            return Switch(id, delegate { return get(Store.Current); }, delegate(bool on) { Host.Save(delegate(AppSettings s) { set(s, on); }); });
        }

        protected CheckBox Switch(string id, Func<bool> get, Action<bool> set)
        {
            CheckBox box = SmallSwitch(null, get, set);
            Row(id, box);
            return box;
        }

        // A switch with its own words, for a row that holds several.
        protected CheckBox SmallSwitch(string words, Func<bool> get, Action<bool> set)
        {
            CheckBox box = new CheckBox { Content = words };
            RoutedEventHandler changed = delegate { if (!Loading) set(box.IsChecked == true); };
            box.Checked += changed;
            box.Unchecked += changed;
            OnLoad(delegate { box.IsChecked = get(); });
            return box;
        }

        // A switch that is kept in the word rules file.
        protected CheckBox RuleSwitch(string id, Func<TextRules, bool> get, Action<TextRules, bool> set)
        {
            return Switch(id, delegate { return get(Host.Rules.Current); }, delegate(bool on) { Host.SaveRules(delegate(TextRules rules) { set(rules, on); return null; }); });
        }

        protected ComboBox Choice(string id, Func<AppSettings, string> get, Action<AppSettings, string> set, double width = 250)
        {
            return Choice(id, delegate { return get(Store.Current); }, delegate(string value) { Host.Save(delegate(AppSettings s) { set(s, value); }); }, width);
        }

        protected static T Read<T>(string value) { return (T)Enum.Parse(typeof(T), value); }

        // The values are the option.<value> lines of Texts.txt.
        protected ComboBox Choice(string id, Func<string> get, Action<string> set, double width = 250)
        {
            ComboBox box = new ComboBox { Width = width };
            List<KeyValuePair<string, string>> options = UiText.Of(id).Options;
            foreach (KeyValuePair<string, string> option in options) box.Items.Add(option.Value);
            OnLoad(delegate
            {
                string value = get();
                box.SelectedIndex = options.FindIndex(delegate(KeyValuePair<string, string> o) { return o.Key == value; });
            });
            box.SelectionChanged += delegate
            {
                if (Loading || box.SelectedIndex < 0) return;
                set(options[box.SelectedIndex].Key);
            };
            Row(id, box);
            return box;
        }

        protected NumberBox Number(string id, int least, int most, int step, Func<AppSettings, int> get, Action<AppSettings, int> set)
        {
            NumberBox box = new NumberBox(least, most, step, UiText.Of(id).Label);
            OnLoad(delegate { box.Value = get(Store.Current); });
            box.Changed += delegate(int value) { Host.Save(delegate(AppSettings s) { set(s, value); }); };
            Row(id, box);
            return box;
        }

        protected ShortcutBox Shortcut(string id, bool allowNone, Func<AppSettings, ShortcutBinding> get, Action<AppSettings, ShortcutBinding> set)
        {
            ShortcutBox box = new ShortcutBox(UiText.Of(id).Label, allowNone);
            Row(id, box);
            TextBlock problem = Below(box, "Err");
            box.Recorded += delegate(ShortcutBinding keys) { SaveShortcut(delegate(AppSettings s) { set(s, keys); }, problem); };
            OnLoad(delegate { if (!box.IsRecording) box.Binding = get(Store.Current); });
            return box;
        }

        // Saved only when no other shortcut uses the same keys.
        protected void SaveShortcut(Action<AppSettings> set, TextBlock problem)
        {
            AppSettings trial = AppSettings.Load(Store.SettingsPath);
            set(trial);
            string error = ShortcutValidation.Check(trial.DictationShortcut, trial.PasteLastShortcut, trial.MeetingShortcut);
            Tell(problem, error == null ? null : error + " " + UiText.Say("shortcut.kept"), "Err");
            if (error == null) Host.Save(set);
            Reload();
        }

        // A path with its buttons. standard null: there is no other folder to go back to.
        protected WrapPanel Folder(string id, Func<string> path, Action change, Action standard)
        {
            StackPanel box = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            TextBlock text = Make.Text("");
            WrapPanel buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, -8) };
            buttons.Children.Add(Make.Button(UiText.Say("folder.change"), change).At(0, 0, 8, 8));
            if (standard != null) buttons.Children.Add(Make.Button(UiText.Say("folder.standard"), delegate { standard(); Reload(); }).At(0, 0, 8, 8));
            buttons.Children.Add(Make.Button(UiText.Say("folder.open"), delegate { Host.OpenFolder(path()); }).At(0, 0, 8, 8));
            foreach (Button button in buttons.Children) button.Named((string)button.Content, UiText.Of(id).Label);
            box.Children.Add(text);
            box.Children.Add(buttons);
            OnLoad(delegate { text.Text = path(); });
            Row(id, box, true);
            return buttons;
        }

        // Something more in the row that was made last, over its whole width.
        protected void Inside(FrameworkElement content)
        {
            Border row = (Border)rows.Children[rows.Children.Count - 1];
            StackPanel both = new StackPanel();
            UIElement first = row.Child;
            row.Child = both;
            both.Children.Add(first);
            content.Margin = new Thickness(0, 10, 0, 0);
            both.Children.Add(content);
        }

        // Work on another thread, then its end here. Nothing happens any more once the window is closed.
        protected void Later(Action work, Action<Exception> done)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                Exception failure = null;
                try { work(); } catch (Exception error) { failure = error; }
                Dispatcher.BeginInvoke(new Action(delegate { if (Host.IsOpen) done(failure); }));
            });
        }

        protected Button Action(string id, string text, Action click)
        {
            Button button = Make.Button(text, click);
            Row(id, button);
            button.Named(text, UiText.Of(id).Label);
            return button;
        }
    }

    // A label that wraps, with the info icon right after its last word.
    internal sealed class WrapLabel : TextBlock
    {
        private readonly TextBlock word;

        internal void Dim(bool on)
        {
            this.Colour(ForegroundProperty, on ? "Mut" : "Ink");
            word.Colour(ForegroundProperty, on ? "Mut" : "Ink");
        }

        internal WrapLabel(string text, InfoIcon icon)
        {
            TextWrapping = TextWrapping.Wrap;
            this.Colour(ForegroundProperty, "Ink");
            int last = text.LastIndexOf(' ') + 1;
            Inlines.Add(new System.Windows.Documents.Run(text.Substring(0, last)));
            // The last word and the icon stay together, so the icon never starts a line alone.
            StackPanel end = new StackPanel { Orientation = Orientation.Horizontal };
            word = new TextBlock { Text = text.Substring(last), VerticalAlignment = VerticalAlignment.Top }.Colour(ForegroundProperty, "Ink");
            end.Children.Add(word);
            end.Children.Add(icon);
            Inlines.Add(new System.Windows.Documents.InlineUIContainer(end));
            word.Loaded += delegate { SetBaselineOffset(end, word.BaselineOffset); };
        }
    }
}
