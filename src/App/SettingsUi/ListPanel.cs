using System;
using System.Collections;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Murmur.App.SettingsUi
{
    // Every list in Settings: rows in a box of limited height, a sentence in it when there is
    // nothing, and below it the buttons that act on the chosen row. Enter, Del and Space do what the
    // main button, the remove button and the switch in the row do.
    internal sealed class ListPanel : StackPanel
    {
        private readonly Rows list;
        private readonly Border frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(4) };
        private readonly StackPanel nothing = new StackPanel { Margin = new Thickness(16, 18, 16, 18), HorizontalAlignment = HorizontalAlignment.Center };
        private readonly TextBlock empty = Make.Live();
        private readonly Spinner busy = new Spinner(20);
        private readonly WrapPanel buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, -8) };
        private readonly List<Button> forOne = new List<Button>(), forAny = new List<Button>();
        private readonly Func<object, string> nameOf;
        internal Action<object> Main, Toggle;
        internal Action Remove;
        internal event Action Chosen;

        // nameOf also tells whether a row is still the same one after the list was read again.
        internal ListPanel(string name, Func<object, FrameworkElement> draw, Func<object, string> nameOf, double height = 252, bool several = false)
        {
            this.nameOf = nameOf;
            list = new Rows(draw, nameOf) { MaxHeight = height, SelectionMode = several ? SelectionMode.Extended : SelectionMode.Single };
            list.Named(name);
            list.SelectionChanged += delegate { ShowState(); if (Chosen != null) Chosen(); };
            list.PreviewKeyDown += OnKeys;
            list.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e) { if (RowOf(e.OriginalSource) != null && !InSwitch(e.OriginalSource) && Main != null && Selected != null) Main(Selected); };
            empty.TextAlignment = TextAlignment.Center;
            busy.HorizontalAlignment = HorizontalAlignment.Center;
            nothing.Children.Add(busy.At(0, 0, 0, 8));
            nothing.Children.Add(empty);
            Grid inside = new Grid();
            inside.Children.Add(list);
            inside.Children.Add(nothing);
            frame.Child = inside;
            Children.Add(frame.Colour(Border.BackgroundProperty, "Win"));
            Hot = false;
            Children.Add(buttons);
            Margin = new Thickness(0, 10, 0, 0);
            Loading("");
        }

        // Something that may be dropped here is over it.
        internal bool Hot { set { frame.Colour(Border.BorderBrushProperty, value ? "Ink" : "Line2"); } }
        internal ListBox List { get { return list; } }
        internal object Selected { get { return list.SelectedItems.Count == 1 || list.SelectionMode == SelectionMode.Single ? list.SelectedItem : null; } }
        internal IList SelectedAll { get { return new ArrayList(list.SelectedItems); } }
        internal string Empty { get { return nothing.Visibility == Visibility.Visible ? empty.Text : null; } }
        internal bool IsLoading { get { return nothing.Visibility == Visibility.Visible && busy.Visibility == Visibility.Visible; } }

        // needs: 0 always usable, 1 one chosen row, 2 one or more.
        internal Button Button(string text, Action click, int needs, string style = null)
        {
            Button button = Make.Button(text, click, style).At(0, 0, 8, 8);
            if (needs == 1) forOne.Add(button);
            if (needs == 2) forAny.Add(button);
            buttons.Children.Add(button);
            ShowState();
            return button;
        }

        internal void Loading(string text)
        {
            Make.Visible(nothing, true);
            Make.Visible(busy, true);
            Make.Visible(list, false);
            Make.Visible(empty, text.Length > 0);
            Make.Say(empty, text);
        }

        internal void Fill(IEnumerable items, string whenEmpty)
        {
            object before = list.SelectedItem;
            int index = list.SelectedIndex;
            string name = before == null ? null : nameOf(before);
            bool focus = list.IsKeyboardFocusWithin;
            ArrayList all = new ArrayList();
            foreach (object item in items) all.Add(item);
            list.ItemsSource = all;
            Make.Visible(list, all.Count > 0);
            Make.Visible(nothing, all.Count == 0);
            Make.Visible(busy, false);
            Make.Visible(empty, true);
            Make.Say(empty, all.Count == 0 ? whenEmpty : "");
            if (name != null && all.Count > 0)
            {
                int same = -1;
                for (int i = 0; i < all.Count && same < 0; i++) if (nameOf(all[i]) == name) same = i;
                list.SelectedIndex = same >= 0 ? same : Math.Min(index, all.Count - 1);   // a deleted row: the next one
                if (focus) FocusRow();
            }
            ShowState();
        }

        internal void Select(object item)
        {
            list.SelectedItem = item;
            if (item != null) list.ScrollIntoView(item);
        }

        internal void FocusRow()
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate
            {
                if (list.SelectedItem == null) { list.Focus(); return; }
                list.ScrollIntoView(list.SelectedItem);
                UIElement row = list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as UIElement;
                if (row != null) row.Focus();
            }));
        }

        private void ShowState()
        {
            int count = list.SelectedItems.Count;
            foreach (Button button in forOne) button.IsEnabled = count == 1;
            foreach (Button button in forAny) button.IsEnabled = count > 0;
        }

        private void OnKeys(object sender, KeyEventArgs e)
        {
            if (Selected != null && Main != null && (e.Key == Key.Enter || e.Key == Key.F2)) Main(Selected);
            else if (e.Key == Key.Delete && Remove != null && list.SelectedItems.Count > 0) Remove();
            else if (e.Key == Key.Space && Toggle != null && Selected != null) Toggle(Selected);
            else return;
            e.Handled = true;
        }

        // The usual look of a row: a line, a quieter one below it and something at the right.
        internal static FrameworkElement Row(string first, string second, FrameworkElement right = null, bool dim = false, bool whole = false)
        {
            DockPanel row = new DockPanel();
            if (right != null) { DockPanel.SetDock(right, Dock.Right); right.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(right.At(12, 0, 0, 0)); }
            StackPanel lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lines.Children.Add(OneLine(Make.Text(first, dim ? "Mut" : "Ink")));
            if (!String.IsNullOrEmpty(second)) lines.Children.Add((whole ? Make.Text(second, "Mut", 13) : OneLine(Make.Text(second, "Mut", 13))).At(0, 1, 0, 0));
            row.Children.Add(lines);
            return row;
        }

        internal static TextBlock OneLine(TextBlock block)
        {
            block.TextWrapping = TextWrapping.NoWrap;
            block.TextTrimming = TextTrimming.CharacterEllipsis;
            block.Text = block.Text.Replace("\r\n", " \u21B5 ").Replace("\n", " \u21B5 ");
            return block;
        }

        // The mouse works it. With the keyboard it is Space on the row.
        internal CheckBox RowSwitch(object item, bool on, bool enabled = true)
        {
            CheckBox box = new CheckBox { IsChecked = on, Focusable = false, IsEnabled = enabled };
            // Not Click: a screen reader switches it without one.
            box.Checked += delegate { Toggle(item); };
            box.Unchecked += delegate { Toggle(item); };
            return box.Named(on ? "On" : "Off");
        }

        private static bool InSwitch(object source)
        {
            for (DependencyObject at = source as DependencyObject; at != null && !(at is ListBoxItem); at = VisualTreeHelper.GetParent(at)) if (at is CheckBox) return true;
            return false;
        }

        private static ListBoxItem RowOf(object source)
        {
            DependencyObject at = source as DependencyObject;
            while (at != null && !(at is ListBoxItem)) at = at is Visual ? VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at);
            return (ListBoxItem)at;
        }

        private sealed class Rows : ListBox
        {
            private readonly Func<object, FrameworkElement> draw;
            private readonly Func<object, string> nameOf;

            internal Rows(Func<object, FrameworkElement> draw, Func<object, string> nameOf)
            {
                this.draw = draw;
                this.nameOf = nameOf;
                IsTextSearchEnabled = false;
                SetResourceReference(StyleProperty, typeof(ListBox));
            }

            // Only the rows in sight are drawn.
            protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
            {
                base.PrepareContainerForItemOverride(element, item);
                ListBoxItem row = (ListBoxItem)element;
                row.Content = draw(item);
                row.Named(nameOf(item));
            }

            // At its first or last row the page scrolls on.
            protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
            {
                base.OnPreviewMouseWheel(e);
                ScrollViewer view = VisualTreeHelper.GetChildrenCount(this) == 0 ? null : VisualTreeHelper.GetChild(this, 0) as ScrollViewer;
                if (view == null || !(e.Delta > 0 ? view.VerticalOffset <= 0 : view.VerticalOffset >= view.ScrollableHeight)) return;
                UIElement parent = VisualTreeHelper.GetParent(this) as UIElement;
                if (parent == null) return;
                e.Handled = true;
                parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = this });
            }
        }
    }
}
