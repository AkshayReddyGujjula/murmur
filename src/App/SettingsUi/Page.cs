using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Murmur.App.Core;

namespace Murmur.App.SettingsUi
{
    // One page: headed groups of rows. Each control reads its value in a loader, so a reload is all
    // it takes to show what the tray changed meanwhile.
    internal abstract class Page : StackPanel
    {
        protected readonly SettingsWindow Host;
        protected bool Loading;
        private readonly List<Action> loaders = new List<Action>();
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

        protected StackPanel Group(string title, string name = null)
        {
            if (title != null)
            {
                TextBlock heading = Make.Text(title, "Ink", 15, true).At(2, Children.Count == 0 ? 0 : 12, 0, 8);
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
            }
            row.Children.Add(left);
            if (control != null) row.Children.Add(control);
            return Put(row);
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
            CheckBox box = new CheckBox();
            RoutedEventHandler changed = delegate { if (!Loading) set(box.IsChecked == true); };
            box.Checked += changed;
            box.Unchecked += changed;
            OnLoad(delegate { box.IsChecked = get(); });
            Row(id, box);
            return box;
        }

        // The values are the option.<value> lines of Texts.txt.
        protected ComboBox Choice(string id, Func<AppSettings, string> get, Action<AppSettings, string> set, double width = 250)
        {
            ComboBox box = new ComboBox { Width = width };
            List<KeyValuePair<string, string>> options = UiText.Of(id).Options;
            foreach (KeyValuePair<string, string> option in options) box.Items.Add(option.Value);
            OnLoad(delegate
            {
                string value = get(Store.Current);
                box.SelectedIndex = options.FindIndex(delegate(KeyValuePair<string, string> o) { return o.Key == value; });
            });
            box.SelectionChanged += delegate
            {
                if (Loading || box.SelectedIndex < 0) return;
                string value = options[box.SelectedIndex].Key;
                Host.Save(delegate(AppSettings s) { set(s, value); });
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
        internal WrapLabel(string text, InfoIcon icon)
        {
            TextWrapping = TextWrapping.Wrap;
            this.Colour(ForegroundProperty, "Ink");
            int last = text.LastIndexOf(' ') + 1;
            Inlines.Add(new System.Windows.Documents.Run(text.Substring(0, last)));
            // The last word and the icon stay together, so the icon never starts a line alone.
            StackPanel end = new StackPanel { Orientation = Orientation.Horizontal };
            TextBlock word = new TextBlock { Text = text.Substring(last), VerticalAlignment = VerticalAlignment.Top }.Colour(ForegroundProperty, "Ink");
            end.Children.Add(word);
            end.Children.Add(icon);
            Inlines.Add(new System.Windows.Documents.InlineUIContainer(end));
            word.Loaded += delegate { SetBaselineOffset(end, word.BaselineOffset); };
        }
    }
}
