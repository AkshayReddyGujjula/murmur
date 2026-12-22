using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // What was dictated lately, how much of it is kept, and the totals.
    internal sealed class HistoryPage : Page
    {
        private readonly TextBox search = new TextBox { Tag = UiText.Say("history.search") };
        private readonly TextBox preview = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 84, MaxHeight = 170, VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        private readonly ListPanel list;
        private readonly TextBlock count = Make.Live();
        private readonly NumberBox limit;
        private readonly Button clear, reset;
        private readonly TextBlock[] values = new TextBlock[6];
        private readonly TextBlock statsNote;
        private readonly DayChart chart = new DayChart();
        private IList<HistoryEntry> entries = new List<HistoryEntry>();
        private DateTime historyStamp = DateTime.MaxValue, statsStamp = DateTime.MaxValue;

        internal HistoryPage(SettingsWindow host) : base(host)
        {
            Group(null, "recent");
            search.Named(UiText.Say("history.search"));
            search.TextChanged += delegate { Fill(); };
            search.PreviewKeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Escape && search.Text.Length > 0) { search.Clear(); e.Handled = true; } };
            list = new ListPanel(UiText.Of("recent-transcripts").Label, delegate(object entry) { return ListPanel.Row(((HistoryEntry)entry).Text.Trim(), When((HistoryEntry)entry)); },
                delegate(object entry) { return When((HistoryEntry)entry) + ", " + ((HistoryEntry)entry).Text; }, 262);
            list.Remove = Delete;
            list.Chosen += ShowChosen;
            list.List.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
                Copy();
                e.Handled = true;
            };
            list.Button(UiText.Say("history.copy"), Copy, 1);
            list.Button(UiText.Say("home.fixButton"), delegate { FixWordView.Open(Host, Selected.Text); }, 1);
            list.Button(UiText.Say("home.teachButton"), Teach, 1);
            list.Button(UiText.Say("history.addWord"), AddWord, 1);
            list.Button(UiText.Say("history.delete"), Delete, 1);
            preview.Named(UiText.Say("history.preview"));
            // Ctrl+C in the text keeps to the private clipboard setting too.
            preview.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, delegate(object sender, ExecutedRoutedEventArgs e)
            {
                e.Handled = true;
                if (preview.SelectionLength > 0) Host.Copy(preview.SelectedText);
            }));
            StackPanel both = new StackPanel();
            both.Children.Add(search);
            both.Children.Add(list);
            both.Children.Add(count.At(0, 10, 0, 0));
            // The text comes between the list and its buttons.
            list.Children.Insert(1, preview.At(0, 8, 0, 0));
            Row("recent-transcripts", both, true);
            ContextMenu menu = new ContextMenu();
            menu.Items.Add(Item("history.copy", Copy));
            menu.Items.Add(Item("home.teachButton", Teach));
            menu.Items.Add(Item("history.addWord", AddWord));
            menu.Opened += delegate { foreach (MenuItem item in menu.Items) item.IsEnabled = Selected != null; };
            list.List.ContextMenu = menu;
            preview.ContextMenu = menu;

            Group("What is kept", "kept");
            Switch("keep-history", delegate { return Store.Current.KeepHistory; }, Keep);
            limit = Number("history-limit", 1, 200, 1, delegate(AppSettings s) { return s.HistoryLimit; }, delegate(AppSettings s, int value) { s.HistoryLimit = value; });
            clear = Action("clear-history", UiText.Say("history.clear"), delegate
            {
                Host.Confirm(UiText.Say("history.clearTitle"), UiText.Say("history.clearText"), UiText.Say("history.clear"), "Cancel", delegate { Done(HistoryOps.Clear(Store.HistoryPath)); });
            });

            Group("Usage", "stats");
            Switch("keep-stats", delegate { return Store.Current.KeepStats; }, delegate(bool on)
            {
                if (Host.Save(delegate(AppSettings s) { s.KeepStats = on; }) && !on)
                    Host.Confirm(UiText.Say("stats.offTitle"), UiText.Say("stats.offText"), UiText.Say("stats.offYes"), UiText.Say("stats.offNo"), delegate { ClearStats(); ShowStats(); });
                ShowStats();
            });
            StackPanel totals = new StackPanel();
            UniformGrid tiles = new UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
            string[] names = { "today", "week", "all", "speed", "takes", "saved" };
            for (int i = 0; i < names.Length; i++) tiles.Children.Add(Tile(UiText.Say("stats." + names[i]), values[i] = Make.Text("", "Ink", 20, true)));
            totals.Children.Add(tiles);
            totals.Children.Add(chart.At(0, 14, 0, 0));
            statsNote = Make.Live();
            totals.Children.Add(statsNote.At(0, 10, 0, 0));
            Row("usage-summary", totals, true);
            Number("typing-speed", 10, 200, 5, delegate(AppSettings s) { return s.StatsTypingWpm; }, delegate(AppSettings s, int value) { s.StatsTypingWpm = value; }).Changed += delegate { ShowStats(); };
            reset = Action("reset-stats", UiText.Say("stats.reset"), delegate
            {
                Host.Confirm(UiText.Say("stats.resetTitle"), UiText.Say("stats.resetText"), UiText.Say("stats.reset"), "Cancel", delegate { if (ClearStats()) Host.Saved(UiText.Say("stats.resetDone")); ShowStats(); });
            });
        }

        internal ListPanel List { get { return list; } }
        internal TextBox Search { get { return search; } }
        internal TextBox Preview { get { return preview; } }

        internal override void Reload()
        {
            base.Reload();
            bool keep = Store.Current.KeepHistory;
            Enable(limit, keep);
            Enable(clear, keep);
            Read();
            ShowStats();
        }

        // Only what changed is read again: the chosen row and the text selected in it stay.
        internal override void Returned()
        {
            base.Reload();
            Enable(limit, Store.Current.KeepHistory);
            Enable(clear, Store.Current.KeepHistory);
            if (SettingsStore.Stamp(Store.HistoryPath) != historyStamp || !Store.Current.KeepHistory) Read();
            if (SettingsStore.Stamp(Store.StatsPath) != statsStamp) ShowStats();
        }

        // Dictations.

        private void Read()
        {
            historyStamp = SettingsStore.Stamp(Store.HistoryPath);
            entries = Store.Current.KeepHistory ? new TranscriptHistory(Store.HistoryPath, 200).Items : new List<HistoryEntry>();
            Fill();
        }

        private void Fill()
        {
            string query = search.Text.Trim();
            List<HistoryEntry> found = new List<HistoryEntry>();
            foreach (HistoryEntry entry in entries) if (query.Length == 0 || entry.Text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0) found.Add(entry);
            bool first = list.Selected == null;
            list.Fill(found, UiText.Say(!Store.Current.KeepHistory ? "history.off" : entries.Count == 0 ? "history.none" : "history.noMatch"));
            if (first && found.Count > 0) list.Select(found[0]);
            Make.Say(count, entries.Count == 0 ? "" : query.Length > 0 ? UiText.Say("history.found", "found", found.Count.ToString(), "count", entries.Count.ToString()) : UiText.Say(entries.Count == 1 ? "history.countOne" : "history.count", "count", entries.Count.ToString()));
            Make.Visible(count, entries.Count > 0);
            Make.Visible(search, entries.Count > 0);
            clear.IsEnabled = Store.Current.KeepHistory && entries.Count > 0;
            ShowChosen();
        }

        private static string When(HistoryEntry entry) { return entry.TimeUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture); }

        private HistoryEntry Selected { get { return (HistoryEntry)list.Selected; } }

        private void ShowChosen()
        {
            Make.Visible(preview, Selected != null);
            string text = Selected == null ? "" : Selected.Text;
            if (preview.Text != text) { preview.Text = text; preview.ScrollToHome(); }
        }

        private void Copy() { if (Selected != null) Host.Copy(Selected.Text); }

        private void Delete() { if (Selected != null) Done(HistoryOps.Delete(Store.HistoryPath, Selected.TimeUtc.Ticks)); }

        private void Done(string error)
        {
            if (error == null) Host.Saved(UiText.Say("deleted")); else Host.Alert(UiText.Say("history.notDeleted"), error);
            Read();
        }

        // The words marked in the text, as Murmur heard them.
        private string Marked { get { return preview.SelectedText.Replace("\r\n", " ").Replace('\n', ' ').Trim(); } }

        private void AddWord()
        {
            if (Selected == null) return;
            string heard = Marked;
            WordEntryView.Open(Host, WordKind.Vocabulary, null, heard.Length > TextRules.MaxPhraseLength ? heard.Substring(0, TextRules.MaxPhraseLength) : heard);
        }

        private void Teach() { if (Selected != null) TeachView.Open(Host, Marked.Length <= TextRules.MaxPhraseLength ? Marked : "", true); }

        private MenuItem Item(string text, Action click)
        {
            MenuItem item = new MenuItem { Header = UiText.Say(text) };
            item.Click += delegate { click(); };
            return item;
        }

        private void Keep(bool on)
        {
            Action save = delegate
            {
                // A running Murmur deletes the file when it sees the setting. Without one it is done here.
                string problem = null;
                if (Host.Save(delegate(AppSettings s) { s.KeepHistory = on; }) && !on && SettingsIpc.FindTray() == IntPtr.Zero)
                    try { TranscriptHistory.DeleteFile(Store.HistoryPath); } catch (Exception error) { problem = error.Message; }
                Reload();
                if (problem != null) Host.Alert(UiText.Say("history.notDeleted"), problem);
            };
            if (on) save();
            else Host.Confirm(UiText.Say("history.offTitle"), UiText.Say("history.offText"), UiText.Say("history.offYes"), "Cancel", save, Reload);
        }

        // Totals.

        private static FrameworkElement Tile(string name, TextBlock value)
        {
            StackPanel tile = new StackPanel();
            tile.Children.Add(value);
            tile.Children.Add(Make.Text(name, "Mut", 13));
            return new Border { Child = tile, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(4) }.Colour(Border.BackgroundProperty, "Raised");
        }

        private void ShowStats()
        {
            statsStamp = SettingsStore.Stamp(Store.StatsPath);
            UsageStatsSnapshot s = UsageStats.Read(Store.StatsPath, DateTime.Now);
            values[0].Text = Count(s.TodayTotals.Words);
            values[1].Text = Count(s.WeekTotals.Words);
            values[2].Text = Count(s.AllTime.Words);
            values[3].Text = UiText.Say("stats.perMinute", "count", Count((long)Math.Round(s.AllTime.WordsPerMinute)));
            values[4].Text = Count(s.AllTime.Takes);
            values[5].Text = Duration(UsageStats.TimeSavedMs(s.AllTime.Words, s.AllTime.DurationMs, Store.Current.StatsTypingWpm));
            Make.Say(statsNote, UiText.Say(!Store.Current.KeepStats ? "stats.isOff" : s.AllTime.Takes == 0 ? "stats.none" : "stats.how"));
            reset.IsEnabled = s.AllTime.Takes > 0 || File.Exists(Store.StatsPath);
            chart.Show(s);
        }

        private static string Count(long value) { return value.ToString("N0", CultureInfo.CurrentCulture); }

        internal static string Duration(long milliseconds)
        {
            long seconds = (milliseconds + 500) / 1000, minutes = seconds / 60;
            if (seconds < 60) return seconds + " sec";
            if (minutes < 60) return minutes + " min";
            return minutes % 60 == 0 ? minutes / 60 + " h" : minutes / 60 + " h " + minutes % 60 + " min";
        }

        // The tray owns the file. Only when none is running is it deleted here.
        private bool ClearStats()
        {
            string problem = null;
            bool? done = SettingsIpc.Send(SettingsIpc.StatsReset, IntPtr.Zero);
            if (done == false) problem = UiText.Say("stats.refused");
            else if (done == null && SettingsIpc.FindTray() != IntPtr.Zero) problem = UiText.Say("stats.noAnswer");
            else if (done == null) try { File.Delete(Store.StatsPath); } catch (Exception error) { problem = error.Message; }
            if (problem != null) Host.Alert(UiText.Say("stats.notReset"), problem);
            return problem == null;
        }
    }

    // Words per day for 30 days. A bar tells its day and number when the mouse is on it.
    internal sealed class DayChart : Grid
    {
        private const int Days = 30, Tallest = 96;
        private readonly Border[] bars = new Border[Days];
        private readonly TextBlock most = Make.Text("", "Mut", 12), from = Make.Text("", "Mut", 12), nothing = Make.Text(UiText.Say("stats.chartEmpty"), "Mut", 13);

        internal DayChart()
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(Tallest + 6) });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid top = new Grid();
            top.Children.Add(Make.Text(UiText.Say("stats.chart"), "Mut", 13));
            most.HorizontalAlignment = HorizontalAlignment.Right;
            top.Children.Add(most);
            Children.Add(top);
            UniformGrid area = new UniformGrid { Rows = 1 };
            for (int i = 0; i < Days; i++)
            {
                bars[i] = new Border { VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(2, 2, 0, 0), Margin = new Thickness(1.5, 0, 1.5, 0) }.Colour(Border.BackgroundProperty, i == Days - 1 ? "Ink" : "Mut");
                Grid column = new Grid { Background = System.Windows.Media.Brushes.Transparent };   // the whole column answers the mouse
                ToolTipService.SetInitialShowDelay(column, 100);
                column.Children.Add(bars[i]);
                area.Children.Add(column);
            }
            Border frame = new Border { Child = area, BorderThickness = new Thickness(0, 0, 0, 1) }.Colour(Border.BorderBrushProperty, "Line2");
            SetRow(frame, 1);
            Children.Add(frame);
            nothing.HorizontalAlignment = HorizontalAlignment.Center;
            nothing.VerticalAlignment = VerticalAlignment.Center;
            SetRow(nothing, 1);
            Children.Add(nothing);
            Grid under = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            under.Children.Add(from);
            TextBlock today = Make.Text(UiText.Say("stats.chartToday"), "Ink", 12);
            today.HorizontalAlignment = HorizontalAlignment.Right;
            under.Children.Add(today);
            SetRow(under, 2);
            Children.Add(under);
        }

        internal void Show(UsageStatsSnapshot s)
        {
            long highest = 0;
            long[] words = new long[Days];
            DateTime best = s.Today;
            for (int i = 0; i < Days; i++)
            {
                DateTime date = s.Today.AddDays(i - Days + 1);
                UsageStatsDay day = s.Day(date);
                words[i] = day == null ? 0 : day.Words;
                if (words[i] > highest) { highest = words[i]; best = date; }
                ((Grid)bars[i].Parent).ToolTip = date.ToString("D", CultureInfo.CurrentCulture) + ": " + UiText.Say("stats.words", "count", words[i].ToString("N0", CultureInfo.CurrentCulture));
            }
            for (int i = 0; i < Days; i++) bars[i].Height = words[i] == 0 ? 0 : Math.Max(2, Math.Round((double)words[i] / highest * Tallest));
            from.Text = s.Today.AddDays(1 - Days).ToString("m", CultureInfo.CurrentCulture);
            most.Text = highest == 0 ? "" : UiText.Say("stats.most", "count", highest.ToString("N0", CultureInfo.CurrentCulture), "day", best.ToString("m", CultureInfo.CurrentCulture));
            Make.Visible(nothing, highest == 0);
            this.Named(UiText.Say("stats.chart") + ". " + (highest == 0 ? UiText.Say("stats.chartEmpty") : most.Text));
        }
    }
}
