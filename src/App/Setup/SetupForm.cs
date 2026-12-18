using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Settings;
using Murmur.App.Ui;

namespace Murmur.App.Setup
{
    internal enum StepResult { NotChecked, Ok, Problem, Skipped }

    // Murmur.exe --setup: a short-lived window process, like --settings. No tray mutex, no
    // self-install, no Claude: Claude steps are asked of the tray through window messages.
    internal static class SetupProgram
    {
        internal const string WindowTitle = "Murmur Setup";

        public static int Run()
        {
            string dataDirectory = null;
            try
            {
                dataDirectory = Path.Combine(AppDataLocation.Root, "app");
                bool owned;
                using (Mutex single = new Mutex(true, "Local\\Murmur.Setup." + Program.UserKey(), out owned))
                {
                    if (!owned)
                    {
                        SettingsProgram.FocusExisting(WindowTitle);
                        return 0;
                    }
                    SettingsProgram.EnableDpiAwareness();
                    Theme.EnableProcessDarkMode();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                    string reportDirectory = dataDirectory;
                    Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                    {
                        string report = StartupFailure.WriteReport(reportDirectory, StartupFailure.FallbackDirectory(), e.Exception, "setup window", DateTime.UtcNow);
                        StartupFailure.ShowMessage(StartupFailure.FormatMessage(e.Exception, report, "Murmur Setup closed unexpectedly. Murmur still works with its defaults."));
                        Application.ExitThread();
                    };
                    using (SetupForm form = new SetupForm(dataDirectory)) Application.Run(form);
                    return 0;
                }
            }
            catch (Exception error)
            {
                string report = StartupFailure.WriteReport(dataDirectory, StartupFailure.FallbackDirectory(), error, "opening setup", DateTime.UtcNow);
                StartupFailure.ShowMessage(StartupFailure.FormatMessage(error, report, "Murmur Setup could not open."));
                return 2;
            }
        }
    }

    // The wizard window: a step strip and title on top, one step in the middle, Back/Next below.
    // All state lives here, so a step can be rebuilt (DPI change) without losing anything.
    internal sealed class SetupForm : Form
    {
        private const int WmDpiChanged = 0x02E0;
        internal static readonly string[] StepNames = { "Welcome", "Transcriber", "Microphone", "Offline model", "Shortcuts", "Meetings", "Try it", "Finish" };
        internal const int Welcome = 0, Transcriber = 1, Microphone = 2, OfflineModel = 3, Shortcuts = 4, Meetings = 5, TryIt = 6, Finish = 7;

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        internal readonly string DataDirectory, SettingsPath, ExecutablePath, ClaudePath;
        internal readonly SetupChoices Choices;
        internal AppSettings Loaded;           // settings.ini when the wizard opened
        internal Font BodyFont, HeadingFont, SectionFont;

        // Step state (read by the step views).
        internal ClaudeStatus Claude = ClaudeStatus.Unknown;
        internal bool ClaudeChecking, ClaudeAsked, NoTray;
        internal string MicName, MicError;
        internal bool MicMissing, MicVerified, MicNameRead, MicHandsFree;
        internal float MicLevel;
        internal readonly SpeechDetector Speech = new SpeechDetector();
        internal bool DictationTested, PasteLastTested;
        internal bool MeetingsEnabled, MeetingConsentTicked;
        internal bool? MeetingFolderChecked;   // null until the write test finished
        internal string MeetingFolderError, MeetingSync;
        internal long MeetingFree = -1;
        internal bool TextArrived;
        internal bool StartWithWindows;
        internal readonly ModelState Model = new ModelState();

        private readonly Panel _content, _header, _footer;
        private readonly StepStrip _strip;
        private readonly Label _title, _subtitle, _hint;
        private readonly Button _back, _next;
        private readonly SetupStep[] _steps = new SetupStep[StepNames.Length];
        private readonly List<IDisposable> _fonts = new List<IDisposable>();
        private readonly System.Windows.Forms.Timer _suspendTimer, _meterTimer;
        private readonly uint _claudeReply;
        private int _dpi = 96, _systemDpi = 96, _current = -1;
        private bool _suspended;
        private MicLevelMeter _meter;
        private int _meterTick = Environment.TickCount;

        public SetupForm(string dataDirectory)
        {
            DataDirectory = dataDirectory;
            SettingsPath = Path.Combine(dataDirectory, "settings.ini");
            ExecutablePath = Assembly.GetExecutingAssembly().Location;
            ClaudePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
            Loaded = AppSettings.Load(SettingsPath);
            Choices = SetupChoices.From(Loaded);
            StartWithWindows = !Loaded.SetupCompleted || Autostart.IsEnabled();
            MeetingsEnabled = MeetingConsentTicked = Loaded.MeetingConsentAcknowledged;
            _claudeReply = SettingsIpc.Id(SetupIpc.ClaudeStatusReply);
            try { _systemDpi = _dpi = (int)GetDpiForSystem(); } catch (EntryPointNotFoundException) { }

            Text = SetupProgram.WindowTitle;
            Icon = Logo.CreateIcon(32, false);
            BackColor = SettingsForm.Surface;
            ForeColor = SettingsForm.Ink;
            Theme.StyleForm(this);
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = false;
            ShowInTaskbar = true;

            _header = new Panel { Dock = DockStyle.Top, BackColor = SettingsForm.Surface };
            _strip = new StepStrip { Count = StepNames.Length, BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink, TabStop = false };
            _title = new Label { AutoSize = true, BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink };
            _subtitle = new Label { AutoSize = true, BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Muted };
            _header.Controls.AddRange(new Control[] { _strip, _title, _subtitle });
            _header.Resize += delegate { PlaceHeader(); };

            _footer = new Panel { Dock = DockStyle.Bottom, BackColor = SettingsForm.Surface };
            _footer.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(SettingsForm.Line)) e.Graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
            };
            _hint = new Label { AutoSize = true, BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Muted, Text = "You can skip any step and change it later in Settings." };
            _back = SetupStep.FlatButton("Back", false);
            _next = SetupStep.FlatButton("Next", true);
            _back.Click += delegate { Go(_current - 1); };
            _next.Click += delegate { if (_current == Finish) Complete(); else Go(_current + 1); };
            _footer.Controls.AddRange(new Control[] { _hint, _back, _next });
            _footer.Resize += delegate { PlaceFooter(); };

            _content = new Panel { Dock = DockStyle.Fill, BackColor = SettingsForm.Surface };
            Controls.Add(_content);
            Controls.Add(_header);
            Controls.Add(_footer);
            AcceptButton = _next;

            _suspendTimer = new System.Windows.Forms.Timer { Interval = 250 };
            _suspendTimer.Tick += delegate { KeepShortcutsSuspended(); };
            _meterTimer = new System.Windows.Forms.Timer { Interval = 50 };
            _meterTimer.Tick += delegate { OnMeterTick(); };

            ApplyDpi(_dpi, false);
            Go(Welcome);
        }

        internal int Px(int value) { return (int)Math.Round(value * _dpi / 96.0); }
        internal int CurrentStep { get { return _current; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dpi = _dpi;
            try { dpi = (int)GetDpiForWindow(Handle); } catch (EntryPointNotFoundException) { }
            if (dpi > 0 && dpi != _dpi) ApplyDpi(dpi, true);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDpiChanged)
            {
                int dpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                RECT suggested = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                if (dpi > 0 && dpi != _dpi) ApplyDpi(dpi, true);
                Bounds = new Rectangle(suggested.Left, suggested.Top, suggested.Right - suggested.Left, suggested.Bottom - suggested.Top);
                m.Result = IntPtr.Zero;
                return;
            }
            if (_claudeReply != 0 && (uint)m.Msg == _claudeReply)
            {
                OnClaudeStatus((ClaudeStatus)(int)m.WParam.ToInt64());
                return;
            }
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private void ApplyDpi(int dpi, bool rebuild)
        {
            _dpi = dpi;
            float scale = (float)dpi / _systemDpi;
            List<IDisposable> retired = new List<IDisposable>(_fonts);
            _fonts.Clear();
            BodyFont = Track(SettingsForm.CreateFont(scale, 1f, FontStyle.Regular));
            HeadingFont = Track(SettingsForm.CreateFont(scale, SettingsForm.HeadingScale, FontStyle.Bold));
            SectionFont = Track(SettingsForm.CreateFont(scale, SettingsForm.SectionScale, FontStyle.Bold));
            SuspendLayout();
            Font = BodyFont;
            _title.Font = HeadingFont;
            _subtitle.Font = BodyFont;
            _hint.Font = BodyFont;
            _back.Font = _next.Font = BodyFont;
            _back.Padding = _next.Padding = new Padding(Px(8), Px(2), Px(8), Px(2));
            // Pages scroll, so a small or highly scaled screen gets a window that fits its work area.
            Rectangle work = Screen.FromPoint(Location).WorkingArea;
            Size wanted = SizeFromClientSize(new Size(Px(720), Px(580)));
            Size = new Size(Math.Min(wanted.Width, work.Width - Px(16)), Math.Min(wanted.Height, work.Height - Px(16)));
            MinimumSize = new Size(Math.Min(SizeFromClientSize(new Size(Px(560), Px(440))).Width, Size.Width), Math.Min(SizeFromClientSize(new Size(Px(560), Px(440))).Height, Size.Height));
            _content.Padding = new Padding(Px(32), Px(4), Px(24), Px(8));
            PlaceHeader();
            PlaceFooter();
            if (rebuild)
            {
                for (int i = 0; i < _steps.Length; i++)
                {
                    if (_steps[i] == null) continue;
                    _content.Controls.Remove(_steps[i]);
                    _steps[i].Dispose();
                    _steps[i] = null;
                }
                int current = _current;
                _current = -1;
                if (current >= 0) Go(current);
            }
            ResumeLayout(true);
            foreach (IDisposable font in retired) font.Dispose();
        }

        private Font Track(Font font) { _fonts.Add(font); return font; }

        private void PlaceHeader()
        {
            if (BodyFont == null) return;   // docking lays out before the fonts exist
            int left = Px(32);
            _strip.SetBounds(left, Px(20), Math.Max(Px(200), _header.ClientSize.Width - left - Px(24)), BodyFont.Height + Px(14));
            _strip.Font = BodyFont;
            _title.Location = new Point(left - Px(2), _strip.Bottom + Px(12));
            _subtitle.MaximumSize = new Size(Math.Max(Px(300), _header.ClientSize.Width - left - Px(24)), 0);
            _subtitle.Location = new Point(left, _title.Bottom + Px(4));
            _header.Height = _subtitle.Bottom + Px(14);
        }

        private void PlaceFooter()
        {
            if (BodyFont == null) return;
            int pad = Px(14);
            _footer.Height = Math.Max(_next.Height, _hint.Height) + pad * 2;
            _next.Location = new Point(_footer.ClientSize.Width - Px(24) - _next.Width, pad);
            _back.Location = new Point(_next.Left - Px(8) - _back.Width, pad);
            _hint.MaximumSize = new Size(Math.Max(Px(120), _back.Left - Px(48)), 0);
            _hint.Location = new Point(Px(32), pad + (_next.Height - _hint.Height) / 2);
        }

        // ---- Navigation ----

        internal void Go(int index)
        {
            if (index < 0 || index >= _steps.Length) return;
            int previous = _current;
            if (previous >= 0 && _steps[previous] != null) _steps[previous].OnLeave();
            SuspendLayout();
            if (_steps[index] == null)
            {
                SetupStep step = CreateStep(index);
                step.Dock = DockStyle.Fill;
                step.Visible = false;
                step.AccessibleName = StepNames[index];
                _content.Controls.Add(step);
                step.Build();
                Theme.StyleTree(step);
                _steps[index] = step;
            }
            _current = index;
            for (int i = 0; i < _steps.Length; i++)
                if (_steps[i] != null) _steps[i].Visible = i == index;
            _strip.Current = index;
            _strip.Labels = StepNames;
            _title.Text = _steps[index].Title;
            _subtitle.Text = _steps[index].Subtitle;
            _back.Visible = index > 0;
            _next.Text = index == Welcome ? "Get started" : index == Finish ? "Done" : "Next";
            PlaceHeader();
            PlaceFooter();
            ResumeLayout(true);
            _steps[index].OnEnter();
            _steps[index].RefreshView();
            _next.Enabled = _steps[index].CanContinue;
            UpdateShortcutSuspension();
            UpdateMeter();
        }

        private SetupStep CreateStep(int index)
        {
            switch (index)
            {
                case Welcome: return new WelcomeStep(this);
                case Transcriber: return new TranscriberStep(this);
                case Microphone: return new MicrophoneStep(this);
                case OfflineModel: return new ModelStep(this);
                case Shortcuts: return new ShortcutsStep(this);
                case Meetings: return new MeetingsStep(this);
                case TryIt: return new TryItStep(this);
                default: return new FinishStep(this);
            }
        }

        // A step's status changed (background work finished, a check ran).
        internal void RefreshCurrent()
        {
            if (IsDisposed || _current < 0 || _steps[_current] == null) return;
            _steps[_current].RefreshView();
            _next.Enabled = _steps[_current].CanContinue;
        }

        internal void SetNextEnabled(bool enabled) { _next.Enabled = enabled; }

        internal void PostUi(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            UpdateShortcutSuspension();
            // Back from Claude's sign-in window or the installer: look again (at most every 5 s).
            if (_current == Transcriber && ClaudeAsked && !ClaudeChecking && unchecked(Environment.TickCount - _claudeAskedTick) > 5000)
                RequestClaudeStatus();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            UpdateShortcutSuspension();
        }

        // ---- Tray messages ----

        // The tray's message window. MURMUR_SETUP_ISOLATED=1 hides it (test runs beside a real tray).
        internal static IntPtr Tray()
        {
            if (Environment.GetEnvironmentVariable("MURMUR_SETUP_ISOLATED") == "1") return IntPtr.Zero;
            return SettingsIpc.FindTray();
        }

        internal bool PostTray(string name, IntPtr wParam, IntPtr lParam)
        {
            IntPtr tray = Tray();
            uint id = SettingsIpc.Id(name);
            return tray != IntPtr.Zero && id != 0 && PostMessage(tray, id, wParam, lParam);
        }

        internal void RequestClaudeStatus() { AskTray(SetupIpc.CheckClaude); }

        // Install / sign in / first-time setup / check. The reply arrives as ClaudeStatusReply.
        private int _claudeAskedTick;
        internal void AskTray(int action)
        {
            _claudeAskedTick = Environment.TickCount;
            if (action != SetupIpc.CheckClaude) SaveClaudeChoice();
            NoTray = !PostTray(SetupIpc.SetupRequest, new IntPtr(action), Handle);
            ClaudeAsked = true;
            ClaudeChecking = !NoTray;
            if (NoTray) Claude = File.Exists(ClaudePath) ? ClaudeStatus.Unknown : ClaudeStatus.NotInstalled;
            RefreshCurrent();
        }

        private void OnClaudeStatus(ClaudeStatus status)
        {
            ClaudeChecking = false;
            Claude = status;
            RefreshCurrent();
        }

        // The shortcut step listens for the shortcut itself, so the tray must not react to it.
        // The tray resumes on its own after 60 s, so the suspension is renewed while it applies.
        private int _suspendRenewTick;
        private void UpdateShortcutSuspension()
        {
            bool want = _current == Shortcuts && ContainsFocus && !IsDisposed;
            if (want == _suspended) return;
            _suspended = want;
            if (want)
            {
                PostSuspend();
                _suspendTimer.Start();
            }
            else
            {
                _suspendTimer.Stop();
                PostTray(SettingsIpc.ResumeShortcuts, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private bool _recorderWasActive;
        private void KeepShortcutsSuspended()
        {
            // RecorderBox resumes the tray when it stops recording; suspend again straight away.
            bool recording = _steps[Shortcuts] != null && ((ShortcutsStep)_steps[Shortcuts]).Recording;
            if (_recorderWasActive && !recording) PostSuspend();
            else if (unchecked(Environment.TickCount - _suspendRenewTick) > 30000) PostSuspend();
            _recorderWasActive = recording;
        }

        private void PostSuspend()
        {
            _suspendRenewTick = Environment.TickCount;
            PostTray(SettingsIpc.SuspendShortcuts, new IntPtr(Process.GetCurrentProcess().Id), IntPtr.Zero);
        }

        // ---- Microphone meter (only while the microphone step is shown) ----

        private void UpdateMeter()
        {
            bool want = _current == Microphone && !IsDisposed;
            if (want && _meter == null)
            {
                Speech.Reset();
                MicVerified = false;
                MicError = null;
                MicLevel = 0;
                _meter = new MicLevelMeter();
                _meter.Level += delegate(float level) { MicLevelLatest = level; };
                _meter.Error += delegate(string message) { PostUi(delegate { MicError = message; RefreshCurrent(); }); };
                _meter.Start();
                _meterTick = Environment.TickCount;
                _meterTimer.Start();
                ReadMicName();
            }
            else if (!want && _meter != null)
            {
                _meterTimer.Stop();
                _meter.Dispose();
                _meter = null;
                MicLevel = 0;
            }
        }

        internal volatile float MicLevelLatest;

        private void OnMeterTick()
        {
            int now = Environment.TickCount;
            int elapsed = unchecked(now - _meterTick);
            _meterTick = now;
            float level = MicLevelLatest;
            MicLevel = level;
            bool was = MicVerified;
            if (Speech.Feed(level, elapsed)) MicVerified = true;
            if (_current == Microphone && _steps[Microphone] != null)
            {
                ((MicrophoneStep)_steps[Microphone]).ShowLevel(level);
                if (was != MicVerified) RefreshCurrent();
            }
        }

        internal void RestartMicTest()
        {
            if (_meter != null) { _meterTimer.Stop(); _meter.Dispose(); _meter = null; }
            UpdateMeter();
            RefreshCurrent();
        }

        internal void ReadMicName()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool missing, handsFree;
                string name = MicDevice.DefaultCapture(out missing, out handsFree);
                PostUi(delegate { MicName = name; MicMissing = missing; MicHandsFree = handsFree; MicNameRead = true; RefreshCurrent(); });
            });
        }

        // ---- Saving ----

        // The tray refuses to install or sign in to Claude while settings.ini says Local only, so
        // asking for that first saves a Claude-capable transcriber choice (the tray reloads it before
        // the request, both being posted to its window in order). Other choices wait for Finish.
        private void SaveClaudeChoice()
        {
            if (Choices.Transcriber == TranscriberMode.Local) return;
            try
            {
                if (!Choices.ClaudeOptIn) return;   // Claude is opt-in: never saved without the user's yes
                AppSettings fresh = AppSettings.Load(SettingsPath);
                if (fresh.Transcriber != TranscriberMode.Local) return;
                fresh.Transcriber = Choices.Transcriber;
                fresh.ClaudeOptIn = true;   // without it, the next load would move this back to Local
                fresh.Save(SettingsPath);
            }
            catch (Exception error) { ShowError("Couldn't save settings: " + error.Message); return; }
            PostTray(SettingsIpc.SettingsChanged, IntPtr.Zero, IntPtr.Zero);
        }

        // Re-reads settings.ini, writes the wizard's changed choices over it atomically and tells
        // the tray to reload. False (and why) when the file could not be written.
        internal bool SaveChoices(bool completed)
        {
            try
            {
                AppSettings fresh = AppSettings.Load(SettingsPath);
                Choices.ApplyTo(fresh);
                if (completed) fresh.SetupCompleted = true;
                fresh.Save(SettingsPath);
                Choices.MarkSaved();
                Loaded = fresh;
            }
            catch (Exception error)
            {
                ShowError("Couldn't save settings: " + error.Message);
                return false;
            }
            PostTray(SettingsIpc.SettingsChanged, IntPtr.Zero, IntPtr.Zero);
            return true;
        }

        private void Complete()
        {
            if (!SaveChoices(true)) return;
            Autostart.Set(StartWithWindows, ExecutablePath);
            if (Autostart.IsEnabled() != StartWithWindows)
                ShowError("Windows didn't accept the Start with Windows change. You can try again in Settings > General.");
            Close();
        }

        internal void OpenSettings()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(ExecutablePath, StartupArguments.SettingsSwitch);
                info.UseShellExecute = false;
                info.WorkingDirectory = DataDirectory;
                using (Process.Start(info)) { }
            }
            catch (Exception error) { ShowError("Couldn't open Settings: " + error.Message); }
        }

        // Starts the tray when it isn't running (it opens no second wizard: this one holds the mutex).
        internal void StartTray()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(ExecutablePath);
                info.UseShellExecute = false;
                info.WorkingDirectory = Path.GetDirectoryName(ExecutablePath);
                using (Process.Start(info)) { }
            }
            catch (Exception error) { ShowError("Couldn't start Murmur: " + error.Message); }
        }

        internal void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception error) { ShowError("Couldn't open it: " + error.Message); }
        }

        internal void ShowError(string message)
        {
            Theme.ShowAlert(this, message);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && Model.Busy)
            {
                if (!Theme.ShowConfirm(this, "The model download is still running. Stop it and close setup? It resumes where it stopped next time.",
                    "OK", "Cancel"))
                {
                    e.Cancel = true;
                    return;
                }
            }
            if (Model.Cancel != null) Model.Cancel.Cancel();
            _suspendTimer.Stop();
            if (_suspended) { _suspended = false; PostTray(SettingsIpc.ResumeShortcuts, IntPtr.Zero, IntPtr.Zero); }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _suspendTimer.Dispose();
                _meterTimer.Dispose();
                if (_meter != null) { _meter.Dispose(); _meter = null; }
                foreach (IDisposable font in _fonts) font.Dispose();
                _fonts.Clear();
            }
            base.Dispose(disposing);
        }
    }

    // Offline model step state: what is installed, the recommendation, a running download.
    internal sealed class ModelState
    {
        public bool Checking, Checked, Ready, Busy;
        public string Problem, Recommendation, Status, InstalledName;
        public bool StatusIsError;
        public int Permille;
        public CancellationTokenSource Cancel;
        public bool RecommendationStarted, RecommendationReady;
        public string Suggestion;           // a roomier models folder when this drive is low on space
        public long FreeBytes = -1;
        public long DownloadBytes = -1;     // model (+ runtime when missing); -1 until known
        public int Version;                 // bumps when the folder changes, so stale checks are ignored
        public Murmur.App.Models.ModelCatalog Catalog;   // the recommendation, kept for the download
        public Murmur.App.Models.ModelEntry Entry;
    }

    // The thin progress marks above the title: one per step, done steps filled.
    internal sealed class StepStrip : Control
    {
        public int Count;
        private int _current;
        public string[] Labels;

        public StepStrip()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            AccessibleRole = AccessibleRole.ProgressBar;
        }

        public int Current
        {
            get { return _current; }
            set
            {
                _current = value;
                AccessibleName = "Step " + (value + 1) + " of " + Count + (Labels != null && value < Labels.Length ? ": " + Labels[value] : "");
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Count <= 0) return;
            string caption = "Step " + (_current + 1) + " of " + Count;
            Size text = TextRenderer.MeasureText(e.Graphics, caption, Font);
            TextRenderer.DrawText(e.Graphics, caption, Font, new Point(0, (Height - text.Height) / 2), SettingsForm.Muted);
            int left = text.Width + 12;
            int gap = Math.Max(3, Height / 8);
            int width = Math.Max(Count, Width - left);
            int segment = Math.Max(4, (width - gap * (Count - 1)) / Count);
            int bar = Math.Max(3, Height / 6);
            int top = (Height - bar) / 2;
            using (SolidBrush done = new SolidBrush(SettingsForm.Ink))
            using (SolidBrush todo = new SolidBrush(Theme.LineStrong))
                for (int i = 0; i < Count; i++)
                    e.Graphics.FillRectangle(i <= _current ? done : todo, left + i * (segment + gap), top, segment, bar);
        }
    }

    // A themed level/progress bar (stock ProgressBar ignores colours under visual styles).
    internal sealed class LevelBar : Control
    {
        private float _value;
        public float Mark = -1;   // optional threshold tick, 0..1

        public LevelBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            AccessibleRole = AccessibleRole.ProgressBar;
        }

        public float Value
        {
            get { return _value; }
            set
            {
                float v = Math.Max(0f, Math.Min(1f, value));
                if (Math.Abs(v - _value) < 0.002f) return;
                _value = v;
                AccessibleDescription = (int)Math.Round(v * 100) + "%";
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using (SolidBrush track = new SolidBrush(Theme.Selection)) e.Graphics.FillRectangle(track, ClientRectangle);
            using (SolidBrush fill = new SolidBrush(SettingsForm.Ink)) e.Graphics.FillRectangle(fill, 0, 0, (int)(Width * _value), Height);
            using (Pen border = new Pen(Theme.LineStrong)) e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            if (Mark > 0 && Mark < 1)
                using (Pen mark = new Pen(SettingsForm.Muted)) e.Graphics.DrawLine(mark, (int)(Width * Mark), 0, (int)(Width * Mark), Height);
        }
    }

    // Click it and press the shortcut: key messages go through the same ShortcutMachine the tray's
    // hook uses, so a binding counts here exactly when it would start a take.
    internal sealed class ShortcutProbe : Control
    {
        private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
        private readonly ShortcutMachine _machine = new ShortcutMachine();
        public string Prompt = "";
        public event Action<ShortcutAction> Detected;

        public ShortcutProbe()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.Text;
        }

        public void Configure(ShortcutConfig config)
        {
            config.EscapeCancels = false;
            config.Mouse = MouseTrigger.None;
            config.Meeting = ShortcutBinding.None;
            _machine.Configure(config);
            _machine.SetTakeActive(false);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Focus(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        // Every key is a key to test, except plain Tab, which still moves focus away.
        public override bool PreProcessMessage(ref Message msg)
        {
            if (msg.Msg == WmKeyDown && (int)(msg.WParam.ToInt64() & 0xFF) == 0x09 && (ModifierKeys & (Keys.Control | Keys.Alt)) == 0)
                return base.PreProcessMessage(ref msg);
            return false;
        }

        protected override bool IsInputKey(Keys keyData) { return true; }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmKeyDown || m.Msg == WmSysKeyDown || m.Msg == WmKeyUp || m.Msg == WmSysKeyUp)
            {
                long l = m.LParam.ToInt64();
                int vk = (int)(m.WParam.ToInt64() & 0xFF);
                InputEvent input = new InputEvent(KeyTranslate.ToHookVk(vk, ((l >> 24) & 1) != 0, (int)((l >> 16) & 0xFF)),
                    m.Msg == WmKeyDown || m.Msg == WmSysKeyDown, Environment.TickCount);
                input.ScanCode = (int)((l >> 16) & 0xFF);
                InputResult result = _machine.Feed(input);
                if (result.Action == ShortcutAction.Start || result.Action == ShortcutAction.PasteLast)
                {
                    _machine.SetTakeActive(false);
                    if (Detected != null) Detected(result.Action);
                }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle box = new Rectangle(0, 0, Width - 1, Height - 1);
            using (SolidBrush back = new SolidBrush(Focused ? SettingsForm.SurfaceAlt : Theme.Card)) e.Graphics.FillRectangle(back, box);
            using (Pen pen = new Pen(Focused ? Theme.LineStrong : SettingsForm.Line, Focused ? 2f : 1f))
                e.Graphics.DrawRectangle(pen, Focused ? new Rectangle(1, 1, Width - 2, Height - 2) : box);
            string text = Focused ? "Listening for your shortcut…" : Prompt;
            TextRenderer.DrawText(e.Graphics, text, Font, new Rectangle(10, 0, Width - 20, Height),
                Focused ? SettingsForm.Ink : SettingsForm.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }
}
