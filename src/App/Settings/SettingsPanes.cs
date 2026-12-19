using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Ui;
using Murmur.App.Update;

namespace Murmur.App.Settings
{
    // A scrollable column of rows. Build creates controls once; Reload copies values in while
    // Host.Loading suppresses change events, so only user edits save.
    internal abstract class SettingsPane : Panel
    {
        protected readonly SettingsForm Host;
        protected readonly TableLayoutPanel Stack;

        protected SettingsPane(SettingsForm host)
        {
            Host = host;
            AutoScroll = true;
            BackColor = Theme.Window;
            Padding = new Padding(0, 0, host.Px(8), host.Px(12));
            Stack = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
            Stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            Controls.Add(Stack);
        }

        public abstract void Build();
        public abstract void Reload();
        public virtual void OnExternalChange(bool settingsChanged) { if (settingsChanged) Reload(); }

        // In a window narrower than its longest row the page also scrolls sideways.
        internal void KeepRowsReachable()
        {
            int widest = 0;
            foreach (Control row in Stack.Controls)
                if (row is FlowLayoutPanel) widest = Math.Max(widest, row.PreferredSize.Width);
            AutoScrollMinSize = new Size(widest, 0); // the free space behind the last control makes up for the page's own
        }

        protected T Add<T>(T control) where T : Control
        {
            if (control.Margin == DefaultMargin) control.Margin = new Padding(0, Host.Px(3), 0, Host.Px(3));
            Stack.RowCount = Stack.Controls.Count + 1;
            Stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Stack.Controls.Add(control, 0, Stack.Controls.Count);
            return control;
        }

        protected Label Section(string text)
        {
            Label label = new Label { Text = text, AutoSize = true, Font = Host.SectionFont, ForeColor = SettingsForm.Ink };
            label.Margin = new Padding(0, Stack.Controls.Count == 0 ? Host.Px(4) : Host.Px(22), 0, Host.Px(6));
            return Add(label);
        }

        protected Label Note(string text)
        {
            return Add(NoteLabel(text));
        }

        protected Label NoteLabel(string text)
        {
            Label label = new Label { Text = text, AutoSize = true, ForeColor = SettingsForm.Muted, MaximumSize = new Size(Host.Px(560), 0) };
            label.Margin = new Padding(Host.Px(2), 0, 0, Host.Px(6));
            // Guidance stays Muted (above disabled controls in the hierarchy); when the
            // note itself is disabled it takes DisabledText, which the retokened
            // palette keeps below Muted on every surface.
            label.EnabledChanged += delegate { label.ForeColor = label.Enabled ? SettingsForm.Muted : Theme.DisabledText; };
            return label;
        }

        protected Label ErrorLabel()
        {
            Label label = new Label { AutoSize = true, ForeColor = SettingsForm.ErrorRed, Visible = false, MaximumSize = new Size(Host.Px(560), 0) };
            label.AccessibleRole = AccessibleRole.Alert;
            return Add(label);
        }

        protected CheckBox Check(string text, Action<bool> changed)
        {
            CheckBox box = new CheckBox { Text = text, AutoSize = true, ForeColor = SettingsForm.Ink };
            box.CheckedChanged += delegate { if (!Host.Loading) changed(box.Checked); };
            return Add(box);
        }

        protected ComboBox Combo(string accessibleName, string[] items, Action<int> changed)
        {
            ComboBox combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = accessibleName, Width = Host.Px(320) };
            combo.Items.AddRange(items);
            combo.SelectedIndexChanged += delegate { if (!Host.Loading && combo.SelectedIndex >= 0) changed(combo.SelectedIndex); };
            return combo;
        }

        protected NumericUpDown Number(string accessibleName, int min, int max, int step, Action<int> changed)
        {
            NumericUpDown number = new NumericUpDown { Minimum = min, Maximum = max, Increment = step, Width = Host.Px(80), AccessibleName = accessibleName, TextAlign = HorizontalAlignment.Right };
            number.ValueChanged += delegate { if (!Host.Loading) changed((int)number.Value); };
            return number;
        }

        protected Button MakeButton(string text, EventHandler click)
        {
            Button button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, UseVisualStyleBackColor = false, FlatStyle = FlatStyle.Flat, BackColor = Theme.Card, ForeColor = Theme.Text };
            button.FlatAppearance.BorderColor = Theme.LineStrong;
            button.FlatAppearance.MouseOverBackColor = Theme.Raised;
            button.FlatAppearance.MouseDownBackColor = Theme.Selection;
            button.Padding = new Padding(Host.Px(8), Host.Px(2), Host.Px(8), Host.Px(2));
            button.Click += click;
            return button;
        }

        // A label column of fixed width, then the controls side by side.
        protected FlowLayoutPanel Row(string label, params Control[] controls)
        {
            FlowLayoutPanel row = Flow();
            if (label != null)
            {
                Label caption = new Label { Text = label, AutoSize = false, Width = Host.Px(168), Height = Font.Height + Host.Px(10), TextAlign = ContentAlignment.MiddleLeft, ForeColor = SettingsForm.Ink };
                caption.Margin = new Padding(0, Host.Px(2), Host.Px(8), Host.Px(2));
                row.Controls.Add(caption);
                foreach (Control control in controls)
                    if (String.IsNullOrEmpty(control.AccessibleName)) control.AccessibleName = label;
            }
            foreach (Control control in controls)
            {
                control.Margin = new Padding(0, Host.Px(2), Host.Px(8), Host.Px(2));
                row.Controls.Add(control);
            }
            return Add(row);
        }

        protected FlowLayoutPanel Flow()
        {
            return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0) };
        }

        protected Label Inline(string text)
        {
            return new Label { Text = text, AutoSize = true, ForeColor = SettingsForm.Muted, Padding = new Padding(0, Host.Px(6), 0, 0) };
        }

        // The caption label Row() created first in a row, if the row has one.
        protected static Label RowCaption(FlowLayoutPanel row)
        {
            return row != null && row.Controls.Count > 0 ? row.Controls[0] as Label : null;
        }

        // A caption or hint belonging to a control dims with that control: Ink captions
        // and Muted hints/notes use DisabledText while their control is disabled.
        internal static void DimCaption(Label caption, bool enabled)
        {
            if (caption != null) caption.ForeColor = enabled ? SettingsForm.Ink : Theme.DisabledText;
        }

        internal static void DimHint(Label hint, bool enabled)
        {
            if (hint != null) hint.ForeColor = enabled ? SettingsForm.Muted : Theme.DisabledText;
        }

        protected static void Select(ComboBox combo, int index)
        {
            if (combo.SelectedIndex != index) combo.SelectedIndex = index;
        }

        protected static void SetNumber(NumericUpDown number, int value)
        {
            number.Value = Math.Max(number.Minimum, Math.Min(number.Maximum, value));
        }
    }

    // Click (or Enter/Space) to record; then the next shortcut pressed is captured. While
    // recording, the tray's shortcuts are suspended so Ctrl+Space or Right Ctrl reach this box.
    internal sealed class RecorderBox : Control
    {
        private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
        private readonly ShortcutRecorder _recorder = new ShortcutRecorder();
        private readonly Timer _timeout = new Timer { Interval = 30000 };
        private ShortcutBinding _binding = ShortcutBinding.None;
        private bool _recording;
        private const string IdleHint = " — click to record", RecordingHint = "Press keys…  (Esc cancels)";
        private const int SidePadding = 8;
        public bool AllowNone;
        public event Action<ShortcutBinding> Recorded;

        public RecorderBox()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            BackColor = Theme.Card;
            AccessibleRole = AccessibleRole.PushButton;
            _timeout.Tick += delegate { Stop(); };
        }

        public ShortcutBinding Binding
        {
            get { return _binding; }
            set
            {
                _binding = value ?? ShortcutBinding.None;
                AccessibleDescription = "Current shortcut: " + _binding.Label + ". Press Enter to record a new one.";
                FitText();
                Invalidate();
            }
        }

        // As wide as the longer of its two texts, so neither is cut at any scaling.
        private void FitText()
        {
            int idle = TextRenderer.MeasureText(_binding.Label, Font).Width + TextRenderer.MeasureText(IdleHint, Font).Width;
            Width = Math.Max(idle, TextRenderer.MeasureText(RecordingHint, Font).Width) + 2 * SidePadding;
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            FitText();
        }

        public bool IsRecording { get { return _recording; } }

        private void Start()
        {
            if (_recording) return;
            _recorder.Reset();
            _recording = true;
            SettingsIpc.Post(SettingsIpc.SuspendShortcuts, new IntPtr(Process.GetCurrentProcess().Id));
            _timeout.Start();
            AccessibleDescription = "Recording. Press the new shortcut, or Esc to cancel." + (AllowNone ? " Backspace sets None." : "");
            AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
            Invalidate();
        }

        private void Stop()
        {
            if (!_recording) return;
            _recording = false;
            _timeout.Stop();
            SettingsIpc.Post(SettingsIpc.ResumeShortcuts, IntPtr.Zero);
            Binding = _binding;
            AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Focus();
            Start();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!_recording && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)) { Start(); e.Handled = true; }
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Stop();
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        // While recording, Tab, Enter, Alt and F10 are keys to capture, not dialog navigation.
        public override bool PreProcessMessage(ref Message msg)
        {
            if (_recording) return false;
            return base.PreProcessMessage(ref msg);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return _recording || base.IsInputKey(keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (_recording && (m.Msg == WmKeyDown || m.Msg == WmSysKeyDown || m.Msg == WmKeyUp || m.Msg == WmSysKeyUp))
            {
                long l = m.LParam.ToInt64();
                int vk = (int)(m.WParam.ToInt64() & 0xFF);
                bool extended = ((l >> 24) & 1) != 0;
                int scan = (int)((l >> 16) & 0xFF);
                bool down = m.Msg == WmKeyDown || m.Msg == WmSysKeyDown;
                RecorderOutcome outcome = down ? _recorder.KeyDown(vk, extended, scan) : _recorder.KeyUp(vk, extended, scan);
                if (outcome == RecorderOutcome.Recorded) Finish(_recorder.Result);
                else if (outcome == RecorderOutcome.Cancelled) Stop();
                else if (outcome == RecorderOutcome.Cleared) { if (AllowNone) Finish(ShortcutBinding.None); else Stop(); }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private void Finish(ShortcutBinding binding)
        {
            Stop();
            if (Recorded != null && binding != null) Recorded(binding);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle box = new Rectangle(0, 0, Width - 1, Height - 1);
            using (SolidBrush back = new SolidBrush(_recording ? Theme.Raised : Theme.Card))
                e.Graphics.FillRectangle(back, box);
            Color line = Focused || _recording ? Theme.LineStrong : Theme.Line;
            using (Pen pen = new Pen(line, Focused || _recording ? 2f : 1f))
                e.Graphics.DrawRectangle(pen, Focused || _recording ? new Rectangle(1, 1, Width - 2, Height - 2) : box);
            Rectangle area = new Rectangle(SidePadding, 0, Width - 2 * SidePadding, Height);
            if (_recording)
            {
                TextRenderer.DrawText(e.Graphics, RecordingHint, Font, area,
                    SettingsForm.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }
            else
            {
                // Idle: the binding plus a muted click-to-record hint, so the box does not
                // read as a plain read-only text box.
                string text = _binding.Label;
                TextRenderer.DrawText(e.Graphics, text, Font, area,
                    SettingsForm.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                int textWidth = TextRenderer.MeasureText(e.Graphics, text, Font).Width;
                TextRenderer.DrawText(e.Graphics, IdleHint, Font,
                    new Rectangle(area.X + textWidth, 0, Math.Max(0, area.Width - textWidth), Height),
                    SettingsForm.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Stop(); _timeout.Dispose(); }
            base.Dispose(disposing);
        }
    }

    internal sealed class GeneralPane : SettingsPane
    {
        private CheckBox _autostart, _keepHistory, _pillAlerts;
        private ListView _problems;
        private Button _copyProblems, _clearProblems;
        private Label _noProblems;
        private ComboBox _placement;
        private NumericUpDown _limit;
        private Label _limitCaption, _limitInline;
        private Button _clear;

        public GeneralPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Startup");
            _autostart = Check("Start Murmur when you sign in to Windows", delegate(bool on)
            {
                Autostart.Set(on, Host.ExecutablePath);
                if (Autostart.IsEnabled() == on) Host.ShowSaved();
                else Host.ShowError("Windows didn't accept the startup change.");
            });
            Add(MakeButton("Run setup again…", delegate
            {
                try
                {
                    ProcessStartInfo info = new ProcessStartInfo(Host.ExecutablePath, StartupArguments.SetupSwitch);
                    info.UseShellExecute = false;
                    info.WorkingDirectory = Host.DataDirectory;
                    using (Process.Start(info)) { }
                }
                catch (Exception error) { Host.ShowError("Couldn't open setup: " + error.Message); }
            }));
            Section("Recording pill");
            _placement = Combo("Recording pill position", new string[] { "Bottom of the screen", "Top of the screen" },
                delegate(int index) { Host.UpdateSettings(delegate(AppSettings s) { s.Placement = index == 1 ? OverlayPlacement.TopCenter : OverlayPlacement.BottomCenter; }); });
            Row("Position", _placement);
            _pillAlerts = Check("Show alerts on the recording pill", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.PillAlerts = on; }); });
            Note("The pill opens to say what went wrong and what to do. When off, a failed take shows a red X and the reason is in the tray menu.");
            Section("History");
            _keepHistory = Check("Keep recent transcripts (encrypted, on this PC only)", delegate(bool on)
            {
                if (!on && !Theme.ShowConfirm(FindForm(), "Turning history off deletes the saved transcripts. Continue?", "OK", "Cancel"))
                {
                    Host.Loading = true; _keepHistory.Checked = true; Host.Loading = false;
                    return;
                }
                Host.UpdateSettings(delegate(AppSettings s) { s.KeepHistory = on; });
                SetHistoryLimitEnabled(on);
            });
            _limit = Number("Number of transcripts to keep", 1, 200, 1, delegate(int value) { Host.UpdateSettings(delegate(AppSettings s) { s.HistoryLimit = value; }); });
            _limitInline = Inline("transcripts");
            _limitCaption = RowCaption(Row("Keep the last", _limit, _limitInline));
            _clear = MakeButton("Clear history…", delegate
            {
                if (Theme.ShowConfirm(FindForm(), "Delete all saved transcripts?", "OK", "Cancel"))
                {
                    string error = HistoryOps.Clear(Host);
                    if (error == null) Host.ShowSaved(); else Host.ShowError(error);
                }
            });
            Add(_clear);
            Section("Troubleshooting");
            Label caption = Add(new Label { Text = "Recent problems", AutoSize = true, ForeColor = SettingsForm.Ink });
            caption.Margin = new Padding(0, 0, 0, Host.Px(3));
            _problems = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Height = Host.Px(150), AccessibleName = "Recent problems", HeaderStyle = ColumnHeaderStyle.Nonclickable };
            _problems.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _problems.Columns.Add("When", Host.Px(120));
            _problems.Columns.Add("What happened", Host.Px(400));
            _problems.ClientSizeChanged += delegate { _problems.Columns[1].Width = Math.Max(Host.Px(200), _problems.ClientSize.Width - _problems.Columns[0].Width); };
            Add(_problems);
            _noProblems = NoteLabel("No problems so far.");
            Add(_noProblems);
            _copyProblems = MakeButton("Copy", delegate { CopyProblems(); });
            _clearProblems = MakeButton("Clear", delegate
            {
                if (ProblemLog.Clear(ProblemsPath)) Host.ShowSaved("Cleared");
                else Host.ShowError("Couldn't clear the list.");
                ReloadProblems();
            });
            FlowLayoutPanel actions = Flow();
            actions.Controls.Add(_copyProblems);
            actions.Controls.Add(_clearProblems);
            actions.Controls.Add(MakeButton("Open logs folder", delegate { Host.OpenFolder(Host.DataDirectory); }));
            Add(actions);
            Note("The list and the logs never contain what you said.");
        }

        private string ProblemsPath { get { return ProblemLog.PathIn(Host.DataDirectory); } }

        private void ReloadProblems()
        {
            _problems.BeginUpdate();
            _problems.Items.Clear();
            foreach (Problem problem in ProblemLog.Read(ProblemsPath))
                _problems.Items.Add(new ListViewItem(new string[] { problem.TimeUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), problem.Text }));
            _problems.EndUpdate();
            bool any = _problems.Items.Count > 0;
            _problems.Visible = any;
            _noProblems.Visible = !any;
            _copyProblems.Enabled = _clearProblems.Enabled = any;
        }

        private void CopyProblems()
        {
            string error;
            if (ClipboardWriter.TrySetText(ProblemsText(_problems), Host.Current.PrivateClipboard, out error)) Host.ShowSaved("Copied");
            else Host.ShowError("Couldn't copy: " + error);
        }

        internal static string ProblemsText(ListView list)
        {
            StringBuilder text = new StringBuilder();
            foreach (ListViewItem item in list.Items) text.AppendLine(item.Text + "\t" + item.SubItems[1].Text);
            return text.ToString();
        }

        public override void Reload()
        {
            AppSettings s = Host.Current;
            bool autostart;
            try { autostart = Autostart.IsEnabled(); } catch (Exception) { autostart = false; }
            _autostart.Checked = autostart;
            Select(_placement, s.Placement == OverlayPlacement.TopCenter ? 1 : 0);
            _pillAlerts.Checked = s.PillAlerts;
            ReloadProblems();
            _keepHistory.Checked = s.KeepHistory;
            SetNumber(_limit, s.HistoryLimit);
            SetHistoryLimitEnabled(s.KeepHistory);
        }

        // History off deletes the saved transcripts, so the limit row (with its caption
        // and suffix) and Clear history… go disabled with the checkbox.
        private void SetHistoryLimitEnabled(bool enabled)
        {
            _limit.Enabled = enabled;
            _clear.Enabled = enabled;
            DimCaption(_limitCaption, enabled);
            DimHint(_limitInline, enabled);
        }

        public override void OnExternalChange(bool settingsChanged) { Reload(); }
    }

    internal sealed class ShortcutsPane : SettingsPane
    {
        private static readonly string[] Presets = { "Ctrl+Space", "Ctrl+Shift+Space", "Ctrl+Alt+Space", "Alt+Shift+Space", "RCtrl", "RAlt" };
        internal static readonly string[] ModeNotes = {
            "Tap to start and tap again to stop, or hold while you speak and let go to finish.",
            "Hold the shortcut while you speak. Letting go finishes.",
            "Press once to start and again to stop." };
        private RecorderBox _dictation, _pasteLast, _meeting;
        private ComboBox _preset, _mode, _mouse;
        private NumericUpDown _hold;
        private Label _modeNote, _error, _holdCaption, _holdInline;
        private CheckBox _escape;

        public ShortcutsPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Dictation");
            _dictation = Recorder("Dictation shortcut", false);
            _dictation.Recorded += delegate(ShortcutBinding b) { Apply(b, Host.Current.PasteLastShortcut, Host.Current.MeetingShortcut); };
            string[] labels = new string[Presets.Length + 1];
            for (int i = 0; i < Presets.Length; i++) labels[i] = ShortcutBinding.Parse(Presets[i]).Label;
            labels[Presets.Length] = "Custom";
            _preset = Combo("Shortcut presets", labels, delegate(int index)
            {
                if (index < Presets.Length) Apply(ShortcutBinding.Parse(Presets[index]), Host.Current.PasteLastShortcut, Host.Current.MeetingShortcut);
                else _dictation.Focus();
            });
            _preset.Width = Host.Px(170);
            Row("Shortcut", _dictation);
            Row("Preset", _preset);
            Note("Click the first box and press the keys you want, or pick a preset. A modifier on its own works too, for example Right Ctrl. Esc cancels.");
            _mode = Combo("Shortcut mode", new string[] { "Hybrid", "Hold to talk", "Press to start and stop" }, delegate(int index)
            {
                ShortcutMode mode = index == 0 ? ShortcutMode.Hybrid : index == 1 ? ShortcutMode.Hold : ShortcutMode.Toggle;
                Host.UpdateSettings(delegate(AppSettings s) { s.ShortcutMode = mode; });
                ShowMode(mode);
            });
            _mode.Width = Host.Px(220);
            Row("Mode", _mode);
            _modeNote = Note("");
            _hold = Number("Hold threshold in milliseconds", 100, 1000, 50, delegate(int value) { Host.UpdateSettings(delegate(AppSettings s) { s.HoldThresholdMs = value; }); });
            _holdInline = Inline("ms (a longer press counts as a hold)");
            _holdCaption = RowCaption(Row("Hold threshold", _hold, _holdInline));
            _mouse = Combo("Mouse side button", new string[] { "Off", "Back button (X1)", "Forward button (X2)" }, delegate(int index)
            {
                MouseTrigger trigger = index == 1 ? MouseTrigger.XButton1 : index == 2 ? MouseTrigger.XButton2 : MouseTrigger.None;
                Host.UpdateSettings(delegate(AppSettings s) { s.MouseTrigger = trigger; });
            });
            _mouse.Width = Host.Px(220);
            Row("Mouse side button", _mouse);
            _escape = Check("Esc cancels a recording", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.EscapeCancels = on; }); });

            Section("Other shortcuts");
            _pasteLast = Recorder("Paste last dictation shortcut", true);
            _pasteLast.Recorded += delegate(ShortcutBinding b) { Apply(Host.Current.DictationShortcut, b, Host.Current.MeetingShortcut); };
            Row("Paste last dictation", _pasteLast);
            _meeting = Recorder("Meeting shortcut", true);
            _meeting.Recorded += delegate(ShortcutBinding b) { Apply(Host.Current.DictationShortcut, Host.Current.PasteLastShortcut, b); };
            Row("Start or stop a meeting", _meeting);
            Note("Backspace while recording sets None.");
            _error = ErrorLabel();
        }

        private RecorderBox Recorder(string name, bool allowNone)
        {
            RecorderBox box = new RecorderBox { AllowNone = allowNone, AccessibleName = name };
            box.Height = Font.Height + Host.Px(12);
            return box;
        }

        private void Apply(ShortcutBinding dictation, ShortcutBinding pasteLast, ShortcutBinding meeting)
        {
            string error = ShortcutValidation.Check(dictation, pasteLast, meeting);
            if (error != null)
            {
                _error.Text = error;
                _error.Visible = true;
                Reload();
                return;
            }
            _error.Visible = false;
            Host.UpdateSettings(delegate(AppSettings s) { s.DictationShortcut = dictation; s.PasteLastShortcut = pasteLast; s.MeetingShortcut = meeting; });
            Reload();
        }

        private void ShowMode(ShortcutMode mode)
        {
            _modeNote.Text = ModeNotes[mode == ShortcutMode.Hybrid ? 0 : mode == ShortcutMode.Hold ? 1 : 2];
            _hold.Enabled = mode != ShortcutMode.Toggle;
            DimCaption(_holdCaption, _hold.Enabled);
            DimHint(_holdInline, _hold.Enabled);
        }

        public override void Reload()
        {
            bool loading = Host.Loading;
            Host.Loading = true;
            try
            {
                AppSettings s = Host.Current;
                _dictation.Binding = s.DictationShortcut;
                int preset = Presets.Length;
                for (int i = 0; i < Presets.Length; i++) if (ShortcutBinding.Parse(Presets[i]).Equals(s.DictationShortcut)) preset = i;
                Select(_preset, preset);
                Select(_mode, s.ShortcutMode == ShortcutMode.Hybrid ? 0 : s.ShortcutMode == ShortcutMode.Hold ? 1 : 2);
                ShowMode(s.ShortcutMode);
                SetNumber(_hold, s.HoldThresholdMs);
                Select(_mouse, s.MouseTrigger == MouseTrigger.XButton1 ? 1 : s.MouseTrigger == MouseTrigger.XButton2 ? 2 : 0);
                _escape.Checked = s.EscapeCancels;
                _pasteLast.Binding = s.PasteLastShortcut;
                _meeting.Binding = s.MeetingShortcut;
            }
            finally { Host.Loading = loading; }
        }
    }

    internal sealed class PastePane : SettingsPane
    {
        private CheckBox _auto, _enter, _private, _restore, _return, _minimized;
        private ComboBox _into;
        private Label _intoCaption, _intoNote, _enterNote;

        public PastePane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("After a transcript is ready");
            _auto = Check("Paste automatically", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.AutoPaste = on; }); Enable(); });
            Note("Pastes the transcript into the target app when possible. Detected password fields are never pasted into.");
            _into = Combo("If I switch windows while Murmur is finishing", PasteDestinations.Labels,
                delegate(int index) { Host.UpdateSettings(delegate(AppSettings s) { s.PasteInto = PasteDestinations.At(index); }); Enable(); });
            _intoCaption = RowCaption(Row("If I switch windows", _into));
            _intoNote = Note("While Murmur is finishing a take. Murmur only switches back to a window that is still open and responding.");
            _return = Check("Return me to the window I was in", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.ReturnToPreviousWindow = on; }); });
            _minimized = Check("Also switch back to a minimized window", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.RestoreMinimizedTarget = on; }); });
            _enter = Check("Press Enter after pasting", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.SendEnterAfterPaste = on; }); });
            _enterNote = Note("Sends the message straight away in chat apps. Never sent in terminals.");
            _restore = Check("Restore my clipboard after pasting", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.RestoreClipboardAfterPaste = on; }); });
            Note("Puts back what you copied before an automatic paste or Paste last.");
            Section("Privacy");
            _private = Check("Keep transcripts out of clipboard history", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.PrivateClipboard = on; }); });
            Note("Hides transcripts from Win+V history and cloud clipboard sync.");
        }

        private void Enable()
        {
            _into.Enabled = _auto.Checked;
            _enter.Enabled = _auto.Checked;
            bool original = _auto.Checked && _into.SelectedIndex == PasteDestinations.IndexOf(PasteDestination.OriginalWindow);
            _return.Enabled = original;
            _minimized.Enabled = original;
            DimCaption(_intoCaption, _into.Enabled);
            DimHint(_intoNote, _into.Enabled);
            DimHint(_enterNote, _enter.Enabled);
        }

        public override void Reload()
        {
            AppSettings s = Host.Current;
            _auto.Checked = s.AutoPaste;
            Select(_into, PasteDestinations.IndexOf(s.PasteInto));
            _return.Checked = s.ReturnToPreviousWindow;
            _minimized.Checked = s.RestoreMinimizedTarget;
            _enter.Checked = s.SendEnterAfterPaste;
            _private.Checked = s.PrivateClipboard;
            _restore.Checked = s.RestoreClipboardAfterPaste;
            Enable();
        }
    }

    internal sealed class EnginePane : SettingsPane
    {
        // Indexed by TranscriberMode (Auto, Claude, Local).
        internal static readonly string[] TranscriberNotes = {
            "Opt-in. Uses Claude, and this PC transcribes when Claude is unavailable (not installed, signed out, offline) or a take fails. Anthropic's terms may not allow this use of Claude Code.",
            "Opt-in. Only Claude transcribes; a failed take is kept for 10 minutes but never transcribed on this PC. Anthropic's terms may not allow this use of Claude Code.",
            "The default. Everything stays on this PC and Claude is never started. Needs an offline model (see Models).",
        };

        // The transcriber list shows Local first; each entry maps to its TranscriberMode.
        internal static readonly TranscriberMode[] TranscriberOrder = { TranscriberMode.Local, TranscriberMode.Claude, TranscriberMode.Auto };
        internal static readonly string[] TranscriberLabels = { "Local only (recommended)", "Claude only (opt-in)", "Auto: Claude first, local fallback (opt-in)" };

        // The local model picker: three presets, plus Specific to pin one downloaded model.
        internal static readonly LocalModelMode[] ModelModeOrder = { LocalModelMode.Auto, LocalModelMode.Fastest, LocalModelMode.BestQuality, LocalModelMode.Specific };
        internal static readonly string[] ModelModeLabels = {
            "Auto (recommended — Cohere 2B Q4 / Nano)",
            "Fastest (instant streaming — Parakeet / Nemotron)",
            "Best quality (highest accuracy — Cohere 2B)",
            "Specific model…" };

        // The dictation backup policy picker: archive every take, keep failures only, or keep
        // audio in memory only (no backup files at all).
        internal static readonly TakeBackupPolicy[] BackupPolicyOrder = { TakeBackupPolicy.ArchiveAll, TakeBackupPolicy.FailuresOnly, TakeBackupPolicy.Off };
        internal static readonly string[] BackupPolicyLabels = {
            "Keep all dictations (rolling archive)",
            "Failed and interrupted takes only",
            "Off (keep audio in memory only)" };

        internal static int BackupPolicyIndex(TakeBackupPolicy policy)
        {
            int index = Array.IndexOf(BackupPolicyOrder, policy);
            return index < 0 ? 0 : index;
        }

        internal static string BackupRoot(string dataDirectory)
        {
            return String.IsNullOrEmpty(dataDirectory) ? "backups" : Path.Combine(dataDirectory, "backups");
        }

        // Shown before Claude or Auto is first turned on, in Settings and in setup. Claude dictation
        // runs Claude Code's voice mode with the user's own Claude.ai account and never submits a
        // prompt; Anthropic's terms may not allow that, so it is never on without this yes.
        internal const string ClaudeOptInWarning =
            "Turn on Claude transcription?\r\n\r\n" +
            "Murmur would run Claude Code's voice dictation in a hidden window with your Claude.ai account and copy out the text, " +
            "without ever sending it to Claude as a prompt. Anthropic's terms may not allow this kind of automated use: " +
            "your Claude account could be limited or suspended, and Claude Code updates may break it at any time.\r\n\r\n" +
            "Your voice is sent to Anthropic whenever Claude transcribes. Local keeps everything on this PC.";
        internal const string ClaudeOptInYes = "Turn on Claude";
        internal const string ClaudeOptInNo = "Keep Local";

        // True when Claude may be used: already opted in, or the user accepts the warning now.
        internal static bool ConfirmClaude(IWin32Window owner, bool alreadyOptedIn)
        {
            return alreadyOptedIn || Theme.ShowConfirm(owner, ClaudeOptInWarning, ClaudeOptInYes, ClaudeOptInNo);
        }

        internal static int TranscriberIndex(TranscriberMode mode)
        {
            int index = Array.IndexOf(TranscriberOrder, mode);
            return index < 0 ? 0 : index;
        }

        internal static int ModelModeIndex(LocalModelMode mode)
        {
            int index = Array.IndexOf(ModelModeOrder, mode);
            return index < 0 ? 0 : index;
        }

        internal static LocalModelPreset ToLocalModelPreset(LocalModelMode mode)
        {
            if (mode == LocalModelMode.Fastest) return LocalModelPreset.Fastest;
            if (mode == LocalModelMode.BestQuality) return LocalModelPreset.BestQuality;
            if (mode == LocalModelMode.Specific) return LocalModelPreset.Specific;
            return LocalModelPreset.Auto;
        }

        private static AsrBackend? ForcedBackend(AppSettings s)
        {
            if (s == null) return null;
            if (s.LocalBackend == LocalBackendMode.Vulkan) return AsrBackend.Vulkan;
            if (s.LocalBackend == LocalBackendMode.Cpu) return AsrBackend.Cpu;
            return null;
        }

        internal static string DescribeResolved(LocalPlan plan)
        {
            if (plan == null || plan.Model == null) return "No speech model installed yet — download one in Models.";
            return "Currently resolves to: " + LocalModels.Describe(plan.Model);
        }
        private RadioButton _always, _sleep, _demand;
        private NumericUpDown _minutes, _localIdle;
        private ComboBox _transcriber, _modelMode, _model, _backend, _style, _livePreview, _backupPolicy;
        private NumericUpDown _backupRetentionDays;
        private CheckBox _liveSpeculativeTyping, _adaptiveMicDsp;
        private Label _transcriberNote, _modelResolvedNote, _modelCaption, _runtime, _runtimeProblem, _minutesInline, _testResult, _backupRetentionCaption, _backupRetentionInline;
        private FlowLayoutPanel _modelRow;
        private Button _test;
        private readonly List<string> _modelIds = new List<string>();
        private readonly List<LocalModelInfo> _installedModels = new List<LocalModelInfo>();
        private bool _testing;

        public EnginePane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Transcriber");
            _transcriber = Combo("Transcriber", TranscriberLabels, delegate(int index) { ChooseTranscriber(TranscriberOrder[index]); });
            Row("Transcribe with", _transcriber);
            _transcriberNote = Note(TranscriberNotes[(int)TranscriberMode.Local]);

            Section("Claude lifetime");
            _always = Radio("Always ready", EngineMode.AlwaysReady);
            Add(_always);
            Note("Starts instantly. Claude stays loaded and uses memory while idle.");
            _sleep = Radio("Sleep after", EngineMode.UnloadWhenIdle);
            _minutes = Number("Minutes idle before Claude sleeps", 1, 240, 5, delegate(int value) { Host.UpdateSettings(delegate(AppSettings s) { s.IdleUnloadMinutes = value; }); });
            FlowLayoutPanel sleepRow = Flow();
            _sleep.Margin = new Padding(0, Host.Px(4), Host.Px(4), 0);
            _minutes.Margin = new Padding(0, Host.Px(2), Host.Px(6), 0);
            sleepRow.Controls.Add(_sleep);
            sleepRow.Controls.Add(_minutes);
            _minutesInline = Inline("minutes idle");
            sleepRow.Controls.Add(_minutesInline);
            Add(sleepRow);
            Note("Frees the memory when you're not dictating. The first take after a sleep starts a little slower.");
            _demand = Radio("Start on demand", EngineMode.OnDemand);
            Add(_demand);
            Note("Least memory: Claude starts for each take and closes afterwards.");

            Section("Local engine");
            _modelMode = Combo("Local model mode", ModelModeLabels, delegate(int index)
            {
                LocalModelMode mode = ModelModeOrder[index];
                if (!Host.UpdateSettings(delegate(AppSettings s) { s.LocalModelMode = mode; })) { Reload(); return; }
                UpdateModelMode(mode);
            });
            Row("Model", _modelMode);
            _modelResolvedNote = Note("");
            _model = Combo("Specific local model", new string[0], delegate(int index)
            {
                string id = index < 0 || index >= _modelIds.Count ? null : _modelIds[index];
                if (!Host.UpdateSettings(delegate(AppSettings s) { s.LocalModelId = id; s.LocalModelMode = LocalModelMode.Specific; })) { Reload(); return; }
                UpdateResolvedNote();
            });
            _modelRow = Row("Specific model", _model);
            _modelCaption = RowCaption(_modelRow);
            _backend = Combo("Backend", new string[] { "Auto", "GPU (Vulkan)", "CPU" },
                delegate(int index)
                {
                    if (Host.UpdateSettings(delegate(AppSettings s) { s.LocalBackend = (LocalBackendMode)index; })) UpdateResolvedNote();
                });
            Row("Backend", _backend);
            _style = Combo("Style", new string[] { "Clean (drops um, uh and false starts)", "Verbatim" },
                delegate(int index) { Host.UpdateSettings(delegate(AppSettings s) { s.LocalStyle = (LocalStyleMode)index; }); });
            Row("Style", _style);
            Note("Verbatim in Text also makes the local engine verbatim.");
            _adaptiveMicDsp = Check("Adaptive microphone cleanup (high-pass filter and auto-leveling)", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.AdaptiveMicDsp = on; }); });
            _livePreview = Combo("Live preview (offline mode)",
                new string[] { "Off", "Caption pill", "Type live into the app", "Both" },
                delegate(int index) { Host.UpdateSettings(delegate(AppSettings s) { s.LivePreview = (LivePreviewMode)index; }); SetLivePreviewEnabled((LivePreviewMode)index); });
            Row("Live preview (offline)", _livePreview);
            _liveSpeculativeTyping = Check("Type words as I speak and correct in place", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.LiveSpeculativeTyping = on; }); });
            Note("Offline mode only (Claude mode has no interim text). Runs identically on AC and battery.");
            Section("Backup recordings");
            _backupPolicy = Combo("Backup recordings", BackupPolicyLabels, delegate(int index)
            {
                TakeBackupPolicy policy = BackupPolicyOrder[index];
                Host.UpdateSettings(delegate(AppSettings s) { s.TakeBackupPolicy = policy; });
                SetBackupRetentionEnabled(policy != TakeBackupPolicy.Off);
            });
            _backupPolicy.Width = Host.Px(340);
            Row("Backup recordings", _backupPolicy);
            _backupRetentionDays = Number("Backup retention in days", 1, 30, 1, delegate(int value) { Host.UpdateSettings(delegate(AppSettings s) { s.TakeBackupRetentionDays = value; }); });
            _backupRetentionInline = Inline("days");
            _backupRetentionCaption = RowCaption(Row("Keep backups for", _backupRetentionDays, _backupRetentionInline));
            Note("Older backups are deleted for good, not moved to the Recycle Bin. Backups are stored as plain WAVs in a private folder accessible only to your Windows account (and administrators). Pressing Esc to cancel permanently deletes that recording.");
            Add(MakeButton("Recover backups…", delegate
            {
                if (SettingsIpc.Post(SettingsIpc.OpenBackupRecovery, IntPtr.Zero)) return;
                Host.OpenFolder(BackupRoot(Host.DataDirectory));
            }));
            _localIdle = Number("Minutes the local engine stays loaded", 1, 240, 1, delegate(int value) { Host.UpdateSettings(delegate(AppSettings s) { s.LocalIdleMinutes = value; }); });
            Row("Keep loaded for", _localIdle, Inline("minutes after the last take"));
            Note("Then the engine process exits and all its memory returns to Windows.");
            // Full-width rows, not a fixed caption flow row: long paths wrap within the
            // stack width instead of clipping at the pane edge.
            Add(new Label { Text = "Runtime folder", AutoSize = true, ForeColor = SettingsForm.Ink });
            _runtime = new Label { AutoSize = true, MaximumSize = new Size(Host.Px(560), 0), ForeColor = SettingsForm.Ink, AccessibleName = "Runtime folder" };
            Add(_runtime);
            _runtimeProblem = ErrorLabel();
            FlowLayoutPanel runtimeButtons = Flow();
            runtimeButtons.Controls.Add(MakeButton("Change…", delegate { ChangeRuntime(); }));
            runtimeButtons.Controls.Add(MakeButton("Use default", delegate { Host.UpdateSettings(delegate(AppSettings s) { s.RuntimeDirectory = null; }); Reload(); }));
            Add(runtimeButtons);
            _test = MakeButton("Test local engine", delegate { RunTest(); });
            _testResult = new Label { AutoSize = true, MaximumSize = new Size(Host.Px(560), 0), ForeColor = SettingsForm.Muted };
            FlowLayoutPanel testRow = Flow();
            testRow.Controls.Add(_test);
            _testResult.Padding = new Padding(0, Host.Px(6), 0, 0);
            testRow.Controls.Add(_testResult);
            Add(testRow);
            Note("Loads the model and transcribes one second of a test tone. No microphone audio is used.");
        }

        // Claude and Auto are opt-in: the first switch to either asks for an explicit yes. A no keeps
        // the saved choice and puts the list back.
        private void ChooseTranscriber(TranscriberMode mode)
        {
            AppSettings current = Host.Current;
            bool optedIn = current != null && current.ClaudeOptIn;
            if (mode != TranscriberMode.Local && !ConfirmClaude(FindForm(), optedIn))
            {
                Reload();
                return;
            }
            if (!Host.UpdateSettings(delegate(AppSettings s)
            {
                s.Transcriber = mode;
                if (mode != TranscriberMode.Local) s.ClaudeOptIn = true;
            }))
            {
                Reload();
                return;
            }
            _transcriberNote.Text = TranscriberNotes[(int)mode];
        }

        private RadioButton Radio(string text, EngineMode mode)
        {
            RadioButton radio = new RadioButton { Text = text, AutoSize = true };
            radio.CheckedChanged += delegate
            {
                if (Host.Loading || !radio.Checked) return;
                Host.UpdateSettings(delegate(AppSettings s) { s.Engine = mode; });
                _minutes.Enabled = mode == EngineMode.UnloadWhenIdle;
                DimHint(_minutesInline, _minutes.Enabled);
            };
            return radio;
        }

        public override void Reload()
        {
            AppSettings s = Host.Current;
            bool loading = Host.Loading;
            Host.Loading = true;
            try
            {
                _always.Checked = s.Engine == EngineMode.AlwaysReady;
                _sleep.Checked = s.Engine == EngineMode.UnloadWhenIdle;
                _demand.Checked = s.Engine == EngineMode.OnDemand;
                SetNumber(_minutes, s.IdleUnloadMinutes);
                _minutes.Enabled = s.Engine == EngineMode.UnloadWhenIdle;
                DimHint(_minutesInline, _minutes.Enabled);
                Select(_transcriber, TranscriberIndex(s.Transcriber));
                _transcriberNote.Text = TranscriberNotes[(int)s.Transcriber];
                Select(_backend, (int)s.LocalBackend);
                Select(_style, (int)s.LocalStyle);
                Select(_livePreview, (int)s.LivePreview);
                _liveSpeculativeTyping.Checked = s.LiveSpeculativeTyping;
                _adaptiveMicDsp.Checked = s.AdaptiveMicDsp;
                SetLivePreviewEnabled(s.LivePreview);
                SetNumber(_localIdle, s.LocalIdleMinutes);
                Select(_backupPolicy, BackupPolicyIndex(s.TakeBackupPolicy));
                SetNumber(_backupRetentionDays, s.TakeBackupRetentionDays);
                SetBackupRetentionEnabled(s.TakeBackupPolicy != TakeBackupPolicy.Off);

                string root = ModelsPane.StoreRoot(s);
                _installedModels.Clear();
                _modelIds.Clear();
                _model.Items.Clear();
                int selected = -1;
                foreach (LocalModelInfo model in LocalModels.Scan(root))
                {
                    _installedModels.Add(model);
                    _modelIds.Add(model.Id);
                    _model.Items.Add(LocalModels.Describe(model));
                    if (String.Equals(model.Id, s.LocalModelId, StringComparison.OrdinalIgnoreCase)) selected = _modelIds.Count - 1;
                }
                if (!String.IsNullOrEmpty(s.LocalModelId) && selected < 0)
                {
                    _modelIds.Add(s.LocalModelId);
                    _model.Items.Add(s.LocalModelId + " (not found)");
                    selected = _modelIds.Count - 1;
                }
                _model.SelectedIndex = selected;
                Select(_modelMode, ModelModeIndex(s.LocalModelMode));
                UpdateModelMode(s.LocalModelMode);

                string resolved = LocalRuntime.Resolve(s.RuntimeDirectory, root);
                string shown = String.IsNullOrEmpty(s.RuntimeDirectory) ? "Default (" + (resolved ?? DefaultInstallFolder(s)) + ")" : s.RuntimeDirectory;
                string runtimeProblem = resolved == null ? "Not found: put transcribe.cpp 0.6.0 (transcribe.dll) here."
                    : RuntimeSecurity.CheckDirectoryAcl(resolved) == null ? null
                    : "Other users can change this folder, so Murmur will not load it. In Settings > Models, use"
                        + " \"Download recommended model\" to install a private copy, or remove write access for other users.";
                // The path itself is informational and stays Ink; only the problem line is red.
                _runtime.Text = shown;
                _runtimeProblem.Text = runtimeProblem ?? "";
                _runtimeProblem.Visible = runtimeProblem != null;
                _test.Enabled = !_testing;
            }
            finally { Host.Loading = loading; }
        }

        // The specific-model row only applies when that preset is chosen; in-place typing only
        // applies in the modes that type into the app.
        private void SetLivePreviewEnabled(LivePreviewMode mode)
        {
            _liveSpeculativeTyping.Enabled = mode == LivePreviewMode.TypeLive || mode == LivePreviewMode.Both;
        }

        private void SetBackupRetentionEnabled(bool enabled)
        {
            if (_backupRetentionDays == null) return;
            _backupRetentionDays.Enabled = enabled;
            DimCaption(_backupRetentionCaption, enabled);
            DimHint(_backupRetentionInline, enabled);
        }

        private void UpdateModelMode(LocalModelMode mode)
        {
            bool specific = mode == LocalModelMode.Specific;
            if (_modelRow != null) _modelRow.Visible = specific;
            if (_model != null)
            {
                _model.Visible = specific;
                _model.Enabled = specific;
            }
            DimCaption(_modelCaption, specific);
            UpdateResolvedNote();
        }

        // Lightweight preview only: Unknown hardware facts (Vulkan usable, not integrated,
        // VRAM unknown) plus system RAM, so Auto resolves to compact Cohere 2B Q4_K_M on
        // Vulkan on a typical PC without probing hardware on the UI thread.
        private void UpdateResolvedNote()
        {
            if (_modelResolvedNote == null) return;
            AppSettings s = Host.Current;
            if (s == null) { _modelResolvedNote.Text = DescribeResolved(null); return; }
            ulong totalRam = 0, availRam = 0;
            LocalMemory.TryGetSystem(out totalRam, out availRam);
            LocalPlan plan = null;
            if (_installedModels.Count != 0)
                plan = LocalModelResolver.Resolve(_installedModels, s.LocalModelId, ForcedBackend(s),
                    LocalHardwareFacts.Unknown(), null, ToLocalModelPreset(s.LocalModelMode), availRam, totalRam);
            _modelResolvedNote.Text = DescribeResolved(plan);
        }

        // Where "Download recommended model" installs the runtime when no folder is configured.
        private static string DefaultInstallFolder(AppSettings s)
        {
            return LocalRuntime.InstallFolder(s.ModelsDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }

        private void ChangeRuntime()
        {
            AppSettings s = Host.Current;
            string start = s.RuntimeDirectory ?? DefaultInstallFolder(s);
            using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Choose the transcribe.cpp 0.6.0 runtime folder (it holds transcribe.dll).", ShowNewFolderButton = false })
            {
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start)) dialog.SelectedPath = start;
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                string chosen = dialog.SelectedPath;
                if (LocalRuntime.Resolve(chosen, null) == null) { Host.ShowError("That folder has no transcribe.dll (directly or in one subfolder)."); return; }
                Host.UpdateSettings(delegate(AppSettings x) { x.RuntimeDirectory = chosen; });
                Reload();
            }
        }

        // Runs in the background: probe the GPU in a child, then load and transcribe a tone in a
        // worker child of this settings process. The worker exits when the test finishes.
        private void RunTest()
        {
            if (_testing) return;
            _testing = true;
            _test.Enabled = false;
            _testResult.ForeColor = SettingsForm.Muted;
            _testResult.Text = "Testing… (loading a model can take a few seconds)";
            AppSettings s = Host.Current;
            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = Host.ExecutablePath;
            config.ModelsRoot = ModelsPane.StoreRoot(s);
            config.RuntimeDirectory = s.RuntimeDirectory;
            config.ModelId = s.LocalModelId;
            config.Preset = ToLocalModelPreset(s.LocalModelMode);
            config.Backend = ForcedBackend(s);
            config.Style = s.LocalStyle == LocalStyleMode.Verbatim ? AsrStyle.Verbatim : AsrStyle.Clean;
            config.IdleMinutes = 1;
            string executable = Host.ExecutablePath, directory = Host.DataDirectory;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                string text;
                bool ok = false;
                try
                {
                    LocalOutcome outcome = LocalTranscriber.SelfTest(config, HardwareFactsMapping.ProbeChild(executable, directory));
                    ok = outcome.Ok;
                    text = DescribeTest(outcome);
                }
                catch (Exception error) { text = "Test failed: " + error.Message; }
                PostUi(delegate
                {
                    _testing = false;
                    _test.Enabled = true;
                    _testResult.ForeColor = ok ? SettingsForm.SavedGreen : SettingsForm.ErrorRed;
                    _testResult.Text = text;
                });
            });
        }

        internal static string DescribeTest(LocalOutcome outcome)
        {
            if (!outcome.Ok) return "Failed" + (String.IsNullOrEmpty(outcome.ModelId) ? "" : " (" + outcome.ModelId + ")") + ": " + outcome.Error + ". " + outcome.Message;
            return "OK: " + outcome.ModelId + " on " + (outcome.Backend == "vulkan" ? "GPU (Vulkan)" : "CPU")
                + ", loaded in " + Math.Round(outcome.LoadMs) + " ms, 1 s of audio in " + Math.Round(outcome.RunMs) + " ms.";
        }

        private void PostUi(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }
    }

    internal sealed class AboutPane : SettingsPane
    {
        internal const string RepositoryUrl = "https://github.com/AkshayReddyGujjula/murmur";
        internal const string LatestReleaseUrl = RepositoryUrl + "/releases/latest";

        private CheckBox _autoCheck;
        private string UpdateIni { get { return Path.Combine(Host.DataDirectory, "update.ini"); } }

        public AboutPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            FlowLayoutPanel brand = Flow();
            PictureBox logo = new PictureBox { Size = new Size(Host.Px(48), Host.Px(48)), AccessibleName = "Murmur logo", AccessibleRole = AccessibleRole.Graphic };
            logo.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Logo.Draw(e.Graphics, new RectangleF(0, 0, logo.Width - 1, logo.Height - 1), false);
            };
            Label name = new Label { Text = "Murmur", AutoSize = true, Font = Host.HeadingFont, Padding = new Padding(Host.Px(8), Host.Px(8), 0, 0) };
            brand.Controls.Add(logo);
            brand.Controls.Add(name);
            Add(brand);
            Note("Version " + Version());
            Note("Dictation for Windows. Press a shortcut, speak, and your words are copied (and pasted if you like). Speech is transcribed on this PC by an offline model, or by Claude Code if you turn that on in Engine.");
            Section("Links");
            Add(Link("Read me and help", RepositoryUrl + "#readme"));
            Section("Updates");
            _autoCheck = Check("Check for a new version once a day", delegate(bool on)
            {
                if (UpdateState.Change(UpdateIni, delegate(UpdateState state) { state.AutoCheck = on; })) Host.ShowSaved();
                else Host.ShowError("Couldn't save the setting.");
            });
            Label status = null;
            Add(MakeButton("Update Murmur", delegate
            {
                status.Text = SettingsIpc.Post(SettingsIpc.UpdateNow, IntPtr.Zero)
                    ? "Murmur shows the result near the clock. This window closes if it installs a new version."
                    : "Murmur isn't running. Start it, then try again.";
            }));
            status = Note("");
            Section("Licenses");
            Note("Murmur is built with the .NET Framework and Windows only: it bundles no third-party code. " +
                 "Claude Code is installed separately and is covered by Anthropic's terms. " +
                 "Speech models you import keep their own licenses.");
        }

        private LinkLabel Link(string text, string url)
        {
            LinkLabel link = new LinkLabel { Text = text, AutoSize = true, LinkColor = Theme.Link, ActiveLinkColor = Theme.LinkActive, VisitedLinkColor = Theme.Link, AccessibleName = text };
            link.LinkClicked += delegate { Host.OpenUrl(url); };
            return link;
        }

        // build.mjs embeds the VERSION file; test builds and older builds say so instead.
        internal static string Version()
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Murmur.VERSION"))
                {
                    if (stream == null) return "(development build)";
                    using (StreamReader reader = new StreamReader(stream)) return reader.ReadToEnd().Trim();
                }
            }
            catch (Exception) { return "(development build)"; }
        }

        public override void Reload() { _autoCheck.Checked = UpdateState.Load(UpdateIni).AutoCheck; }
    }
}
