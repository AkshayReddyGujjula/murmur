using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // Totals only, read straight from stats.dat by this separate process. The tray owns the
    // file and rewrites it atomically, so this pane never writes it directly.
    internal sealed class StatsPane : SettingsPane
    {
        private CheckBox _keep;
        private Label _today, _week, _all, _speed, _saved, _dictations, _share, _status;
        private NumericUpDown _wpm;
        private StatsChart _chart;
        private Button _reset;
        private UsageStatsSnapshot _snapshot;
        private DateTime _stamp = DateTime.MaxValue;

        public StatsPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Usage");
            _keep = Check("Keep usage stats", delegate(bool on) { SetKeep(on); });
            Note("Only totals are saved, on this PC next to settings.ini. Transcript text is never stored.");

            _today = Value();
            Row("Words today", _today);
            _week = Value();
            Row("Words this week", _week);
            _all = Value();
            Row("Words all time", _all);
            _speed = Value();
            Row("Average speaking speed", _speed);
            _dictations = Value();
            Row("Dictations", _dictations);
            _share = Value();
            Row("Claude vs Local", _share);

            Section("Estimated time saved");
            _wpm = Number("Typing speed", 10, 200, 5, delegate(int value)
            {
                Host.UpdateSettings(delegate(AppSettings settings) { settings.StatsTypingWpm = value; });
                Fill();
            });
            Row("Typing speed", _wpm, Inline("words per minute"));
            _saved = Value();
            Row("Time saved", _saved);
            Note("Time saved = words ÷ typing speed − speaking time, using all-time totals.");

            Section("Words per day");
            _chart = new StatsChart(Host);
            _chart.Width = Host.Px(560);
            _chart.Height = Host.Px(140);
            _chart.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _chart.AccessibleName = "Words per day, last 30 days";
            Add(_chart);
            Note("Last 30 days, local time.");

            _status = NoteLabel("");
            Add(_status);
            _reset = MakeButton("Reset stats…", delegate { ResetStats(); });
            FlowLayoutPanel actions = Flow();
            actions.Controls.Add(_reset);
            Add(actions);
            Note("Usage stats stay on this PC and are never uploaded.");
        }

        public override void Reload()
        {
            _stamp = SettingsForm.Stamp(Host.StatsPath);
            _snapshot = UsageStats.Read(Host.StatsPath, DateTime.Now);
            _keep.Checked = Host.Current.KeepStats;
            SetNumber(_wpm, Host.Current.StatsTypingWpm);
            Fill();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            if (settingsChanged || SettingsForm.Stamp(Host.StatsPath) != _stamp) Reload();
        }

        private Label Value()
        {
            return new Label { AutoSize = true, ForeColor = SettingsForm.Ink };
        }

        private void Fill()
        {
            UsageStatsSnapshot snapshot = _snapshot;
            if (snapshot == null) snapshot = UsageStats.Read(Host.StatsPath, DateTime.Now);
            _today.Text = FormatCount(snapshot.TodayTotals.Words);
            _week.Text = FormatCount(snapshot.WeekTotals.Words);
            _all.Text = FormatCount(snapshot.AllTime.Words);
            _speed.Text = FormatSpeed(snapshot.AllTime.WordsPerMinute);
            _dictations.Text = FormatCount(snapshot.AllTime.Takes);
            int wpm = (int)_wpm.Value;
            _saved.Text = FormatDuration(UsageStats.TimeSavedMs(snapshot.AllTime.Words, snapshot.AllTime.DurationMs, wpm));
            long takes = snapshot.AllTime.Takes;
            if (takes <= 0)
            {
                _share.Text = "No dictations yet";
            }
            else
            {
                long claude = Math.Min(takes, snapshot.AllTime.ClaudeTakes);
                long local = Math.Min(takes - claude, snapshot.AllTime.LocalTakes);
                int claudePercent = (int)Math.Round(100.0 * claude / takes);
                int localPercent = 100 - claudePercent;
                _share.Text = "Claude " + claudePercent + "% · Local " + localPercent + "%";
            }
            _status.Text = Host.Current.KeepStats
                ? (takes == 0 ? "No dictations recorded yet." : "")
                : "Usage stats are off. Turn them on to record new dictations.";
            _reset.Enabled = takes > 0 || File.Exists(Host.StatsPath);
            _chart.Snapshot = snapshot;
            _chart.Invalidate();
        }

        private void SetKeep(bool on)
        {
            if (!Host.UpdateSettings(delegate(AppSettings settings) { settings.KeepStats = on; }))
            {
                Reload();
                return;
            }
            if (!on && Theme.ShowConfirm(FindForm(), "Delete the usage stats saved on this PC?\r\n\r\n"
                + "No transcript text is included in them.", "Yes", "No"))
            {
                ClearStatsFile();
            }
            Reload();
        }

        private void ResetStats()
        {
            if (!Theme.ShowConfirm(FindForm(), "Delete all usage stats?\r\n\r\nThis cannot be undone.", "Yes", "No")) return;
            if (!ClearStatsFile()) return;
            Reload();
            Host.ShowSaved("Reset");
        }

        private bool ClearStatsFile()
        {
            bool? done = SettingsIpc.Send(SettingsIpc.StatsReset, IntPtr.Zero);
            if (done == false)
            {
                Host.ShowError("Murmur couldn't reset the usage stats.");
                return false;
            }
            if (done == null && SettingsIpc.FindTray() != IntPtr.Zero)
            {
                Host.ShowError("Murmur didn't respond. Try again in a moment.");
                return false;
            }
            if (done == null)
            {
                try
                {
                    if (File.Exists(Host.StatsPath)) File.Delete(Host.StatsPath);
                }
                catch (Exception error)
                {
                    Host.ShowError("Couldn't delete the usage stats: " + error.Message);
                    return false;
                }
            }
            return true;
        }

        private static string FormatCount(long value)
        {
            return value.ToString("N0", CultureInfo.CurrentCulture);
        }

        private static string FormatSpeed(double wordsPerMinute)
        {
            return Math.Round(wordsPerMinute).ToString("N0", CultureInfo.CurrentCulture) + " words per minute";
        }

        private static string FormatDuration(long milliseconds)
        {
            long seconds = (milliseconds + 500) / 1000;
            if (seconds < 60) return seconds + " sec";
            long minutes = seconds / 60;
            if (minutes < 60) return minutes + " min";
            long hours = minutes / 60;
            long remainder = minutes % 60;
            return remainder == 0 ? hours + " h" : hours + " h " + remainder + " min";
        }
    }

    // GDI bars, drawn with the shared settings colours and fonts. AutoSize-friendly: the
    // pane rebuilds this control at the current DPI and it repaints on resize.
    internal sealed class StatsChart : Control
    {
        private readonly SettingsForm _host;
        private UsageStatsSnapshot _snapshot;

        public StatsChart(SettingsForm host)
        {
            _host = host;
            BackColor = host.BackColor;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        }

        public UsageStatsSnapshot Snapshot
        {
            get { return _snapshot; }
            set { _snapshot = value; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.Clear(BackColor);
            if (_snapshot == null) return;
            int left = _host.Px(4), right = _host.Px(4), top = _host.Px(20), bottom = _host.Px(18);
            Rectangle area = new Rectangle(left, top,
                Math.Max(1, ClientSize.Width - left - right),
                Math.Max(1, ClientSize.Height - top - bottom));
            long max = 0;
            for (int i = 0; i < 30; i++)
            {
                UsageStatsDay day = _snapshot.Day(_snapshot.Today.AddDays(i - 29));
                if (day != null && day.Words > max) max = day.Words;
            }
            using (Pen axis = new Pen(SettingsForm.Muted))
                e.Graphics.DrawLine(axis, area.Left, area.Bottom, area.Right, area.Bottom);
            if (max <= 0)
            {
                TextRenderer.DrawText(e.Graphics, "No dictations yet", _host.NoteFont, ClientRectangle,
                    SettingsForm.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            TextRenderer.DrawText(e.Graphics, max.ToString("N0", CultureInfo.CurrentCulture) + " max",
                _host.NoteFont, new Rectangle(area.Left, 0, area.Width, top), SettingsForm.Muted,
                TextFormatFlags.Right | TextFormatFlags.Top);
            int slot = Math.Max(3, area.Width / 30);
            int barWidth = Math.Max(1, slot - _host.Px(2));
            using (SolidBrush bar = new SolidBrush(SettingsForm.Muted))
            using (SolidBrush todayBar = new SolidBrush(SettingsForm.Link))
            {
                for (int i = 0; i < 30; i++)
                {
                    UsageStatsDay day = _snapshot.Day(_snapshot.Today.AddDays(i - 29));
                    long words = day == null ? 0 : day.Words;
                    if (words <= 0) continue;
                    int height = (int)Math.Round(area.Height * (double)words / max);
                    if (height < 1) height = 1;
                    int x = area.Left + i * slot + (slot - barWidth) / 2;
                    e.Graphics.FillRectangle(i == 29 ? todayBar : bar, x, area.Bottom - height, barWidth, height);
                }
            }
            int todayCentre = area.Left + 29 * slot + slot / 2;
            TextRenderer.DrawText(e.Graphics, "today", _host.NoteFont,
                new Rectangle(todayCentre - slot, area.Bottom, slot * 2, Math.Max(1, ClientSize.Height - area.Bottom)),
                SettingsForm.Link, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.SingleLine);
        }
    }
}
