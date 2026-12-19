using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Hardware;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Models;
using Murmur.App.Settings;
using Murmur.App.Ui;

namespace Murmur.App.Setup
{
    // One wizard page: a scrollable column like a Settings pane. Views read the form's state in
    // RefreshView, so a page can be rebuilt at any time (DPI change) without losing anything.
    internal abstract class SetupStep : Panel
    {
        protected readonly SetupForm Host;
        protected readonly TableLayoutPanel Stack;
        internal const string Tick = "✓ ", Cross = "✗ ", Dot = "• ";

        protected SetupStep(SetupForm host)
        {
            Host = host;
            AutoScroll = true;
            BackColor = SettingsForm.Surface;
            ForeColor = SettingsForm.Ink;
            Padding = new Padding(0, 0, host.Px(8), host.Px(12));
            Stack = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, BackColor = SettingsForm.Surface };
            Stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            Controls.Add(Stack);
        }

        public abstract string Title { get; }
        public abstract string Subtitle { get; }
        public virtual bool CanContinue { get { return true; } }
        public abstract void Build();
        public virtual void RefreshView() { }
        public virtual void OnEnter() { }
        public virtual void OnLeave() { }

        protected int Wrap { get { return Host.Px(600); } }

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
            Label label = MakeLabel(text, SettingsForm.Ink);
            label.Font = Host.SectionFont;
            label.Margin = new Padding(0, Stack.Controls.Count == 0 ? Host.Px(4) : Host.Px(20), 0, Host.Px(6));
            return Add(label);
        }

        protected Label Body(string text) { return Add(MakeLabel(text, SettingsForm.Ink)); }

        protected Label Note(string text)
        {
            Label label = MakeLabel(text, SettingsForm.Muted);
            label.Margin = new Padding(Host.Px(2), 0, 0, Host.Px(6));
            return Add(label);
        }

        protected Label MakeLabel(string text, Color color)
        {
            return new Label { Text = text, AutoSize = true, ForeColor = color, BackColor = SettingsForm.Surface, MaximumSize = new Size(Wrap, 0), Font = Host.BodyFont };
        }

        // A ✓ / ✗ / • line. Empty text hides it.
        protected Label Status()
        {
            Label label = MakeLabel("", SettingsForm.Muted);
            label.AccessibleRole = AccessibleRole.StaticText;
            return Add(label);
        }

        internal static void Show(Label label, StepResult result, string text)
        {
            label.Visible = !String.IsNullOrEmpty(text);
            label.Text = (result == StepResult.Ok ? Tick : result == StepResult.Problem ? Cross : Dot) + text;
            label.ForeColor = result == StepResult.Ok ? SettingsForm.SavedGreen : result == StepResult.Problem ? SettingsForm.ErrorRed : SettingsForm.Muted;
            label.AccessibleName = (result == StepResult.Ok ? "Done: " : result == StepResult.Problem ? "Problem: " : "") + text;
        }

        protected static void Warn(Label label, string text)
        {
            label.Visible = !String.IsNullOrEmpty(text);
            label.Text = text ?? "";
            label.ForeColor = SettingsForm.Warning;
        }

        // primary=true (Ink-white fill) is reserved for the footer Next/Done/Get started button;
        // every in-page action is a secondary button, so a page never shows two white primaries (D-10).
        // Secondaries use the Card fill + LineStrong edge tokens so they read as buttons on Window (D-01).
        internal static Button FlatButton(string text, bool primary)
        {
            Button button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false };
            button.BackColor = primary ? SettingsForm.Ink : Theme.Card;
            button.ForeColor = primary ? SettingsForm.OnInk : SettingsForm.Ink;
            button.FlatAppearance.BorderColor = primary ? SettingsForm.Ink : Theme.LineStrong;
            button.FlatAppearance.MouseOverBackColor = primary ? SettingsForm.Muted : SettingsForm.SurfaceAlt;
            button.FlatAppearance.MouseDownBackColor = primary ? SettingsForm.Muted : SettingsForm.Line;
            button.Cursor = Cursors.Hand;
            return button;
        }

        protected Button MakeButton(string text, bool primary, EventHandler click)
        {
            Button button = FlatButton(text, primary);
            button.Font = Host.BodyFont;
            button.Padding = new Padding(Host.Px(8), Host.Px(2), Host.Px(8), Host.Px(2));
            button.Click += click;
            return button;
        }

        protected CheckBox Check(string text, Action<bool> changed)
        {
            CheckBox box = new CheckBox { Text = text, AutoSize = true, ForeColor = SettingsForm.Ink, BackColor = SettingsForm.Surface, FlatStyle = FlatStyle.Flat, Font = Host.BodyFont };
            box.MaximumSize = new Size(Wrap, 0);
            box.CheckedChanged += delegate { if (!_loading) changed(box.Checked); };
            return Add(box);
        }

        protected RadioButton Radio(string text, Action changed)
        {
            RadioButton radio = new RadioButton { Text = text, AutoSize = true, ForeColor = SettingsForm.Ink, BackColor = SettingsForm.Surface, FlatStyle = FlatStyle.Flat, Font = Host.BodyFont };
            radio.MaximumSize = new Size(Wrap, 0);
            radio.CheckedChanged += delegate { if (!_loading && radio.Checked) changed(); };
            return Add(radio);
        }

        protected ComboBox Combo(string name, string[] items, Action<int> changed)
        {
            ComboBox combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, AccessibleName = name, Width = Host.Px(320), BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink, Font = Host.BodyFont };
            combo.Items.AddRange(items);
            combo.SelectedIndexChanged += delegate { if (!_loading && combo.SelectedIndex >= 0) changed(combo.SelectedIndex); };
            return combo;
        }

        protected LinkLabel Link(string text, Action click)
        {
            LinkLabel link = new LinkLabel { Text = text, AutoSize = true, LinkColor = SettingsForm.Link, ActiveLinkColor = SettingsForm.Ink, VisitedLinkColor = SettingsForm.Link, BackColor = SettingsForm.Surface, Font = Host.BodyFont, AccessibleName = text };
            link.LinkClicked += delegate { click(); };
            return link;
        }

        protected FlowLayoutPanel Flow()
        {
            return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0), BackColor = SettingsForm.Surface, MaximumSize = new Size(Wrap, 0) };
        }

        // A caption column, then the controls side by side.
        protected FlowLayoutPanel Row(string caption, params Control[] controls)
        {
            Label captionLabel;
            return Row(caption, out captionLabel, controls);
        }

        // Row overload that retains the caption label, for captions that must follow a control's
        // Enabled state (dim with it, D-03).
        protected FlowLayoutPanel Row(string caption, out Label captionLabel, params Control[] controls)
        {
            captionLabel = null;
            FlowLayoutPanel row = Flow();
            if (caption != null)
            {
                Label label = MakeLabel(caption, SettingsForm.Ink);
                captionLabel = label;
                label.AutoSize = false;
                label.Size = new Size(Host.Px(150), Host.BodyFont.Height + Host.Px(12));
                label.TextAlign = ContentAlignment.MiddleLeft;
                label.Margin = new Padding(0, Host.Px(2), Host.Px(8), Host.Px(2));
                row.Controls.Add(label);
                foreach (Control control in controls)
                    if (String.IsNullOrEmpty(control.AccessibleName)) control.AccessibleName = caption;
            }
            foreach (Control control in controls)
            {
                control.Margin = new Padding(0, Host.Px(2), Host.Px(8), Host.Px(2));
                row.Controls.Add(control);
            }
            return Add(row);
        }

        protected FlowLayoutPanel Buttons(params Control[] controls)
        {
            return Row(null, controls);
        }

        private bool _loading;
        protected void Loading(Action action)
        {
            bool was = _loading;
            _loading = true;
            try { action(); }
            finally { _loading = was; }
        }

        protected RecorderBox Recorder(string name, bool allowNone)
        {
            RecorderBox box = new RecorderBox { AllowNone = allowNone, AccessibleName = name, BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink, Font = Host.BodyFont };
            box.Size = new Size(Host.Px(220), Host.BodyFont.Height + Host.Px(8));
            return box;
        }

        internal static string FormatFree(long bytes, string path)
        {
            if (bytes < 0) return "Free space unknown";
            string drive = "";
            try { drive = Path.GetPathRoot(path).TrimEnd('\\'); } catch (Exception) { }
            return ModelsPane.FormatSize(bytes) + " free on " + (String.IsNullOrEmpty(drive) ? "this drive" : drive);
        }
    }

    internal sealed class WelcomeStep : SetupStep
    {
        public WelcomeStep(SetupForm host) : base(host) { }
        public override string Title { get { return "Welcome to Murmur"; } }
        public override string Subtitle { get { return "Let's get dictation working. It takes about three minutes."; } }

        public override void Build()
        {
            PictureBox logo = new PictureBox { Size = new Size(Host.Px(56), Host.Px(56)), BackColor = SettingsForm.Surface, AccessibleName = "Murmur logo", AccessibleRole = AccessibleRole.Graphic };
            logo.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Logo.Draw(e.Graphics, new RectangleF(0, 0, logo.Width - 1, logo.Height - 1), false);
            };
            logo.Margin = new Padding(0, Host.Px(4), 0, Host.Px(10));
            Add(logo);
            Body("Press a shortcut, speak, and Murmur copies your words, ready to paste. It can also paste them for you if you turn that on.");
            Body("It transcribes with an offline speech model on this PC. Claude transcription is optional and stays off unless you turn it on.");
            Section("Privacy");
            Body("With the offline model, your voice never leaves this PC. Meetings and file transcription always stay on this PC.");
            Section("What happens next");
            Note("Choose how to transcribe, check your microphone, get the offline model, set your shortcut, and try it out. "
                + "Every step can be skipped and changed later in Settings.");
        }
    }

    internal sealed class TranscriberStep : SetupStep
    {
        private RadioButton _auto, _claude, _local;
        private Label _installed, _signedIn, _suggest, _signInNote;
        private Button _install, _signIn, _setup, _check, _useLocal, _startTray;
        private Control _claudeSection;
        private System.Windows.Forms.Timer _installPoll;

        public TranscriberStep(SetupForm host) : base(host) { }
        public override string Title { get { return "How should Murmur transcribe?"; } }
        public override string Subtitle { get { return "Local is the default: your voice stays on this PC. Claude is opt-in."; } }

        public override void Build()
        {
            _local = Radio("Local only: everything stays on this PC (recommended)", delegate { Choose(TranscriberMode.Local); });
            Note(EnginePane.TranscriberNotes[(int)TranscriberMode.Local]);
            _claude = Radio("Claude only (opt-in)", delegate { Choose(TranscriberMode.Claude); });
            Note(EnginePane.TranscriberNotes[(int)TranscriberMode.Claude]);
            _auto = Radio("Auto: Claude first, this PC as a fallback (opt-in)", delegate { Choose(TranscriberMode.Auto); });
            Note(EnginePane.TranscriberNotes[(int)TranscriberMode.Auto]);

            _claudeSection = Section("Claude Code");
            _installed = Status();
            _signedIn = Status();
            _install = MakeButton("Install Claude Code", false, delegate { Host.AskTray(SetupIpc.InstallClaude); _installPoll.Start(); });
            _signIn = MakeButton("Sign in to Claude", false, delegate { Host.AskTray(SetupIpc.SignIn); });
            _setup = MakeButton("Run Claude first-time setup", false, delegate { Host.AskTray(SetupIpc.FirstTimeSetup); });
            _check = MakeButton("Check again", false, delegate { Host.RequestClaudeStatus(); });
            _startTray = MakeButton("Start Murmur", false, delegate { Host.StartTray(); Host.RequestClaudeStatus(); });
            Buttons(_install, _signIn, _startTray, _check, _setup);
            _signInNote = Note("Sign in opens a small window, and your browser asks you to sign in. If the browser shows a code, "
                + "paste it into the small window (right-click) and press Enter. Murmur has its own sign-in, so your other Claude apps aren't affected. "
                + "First-time setup asks a few questions: press Enter to accept, and choose \"Yes, I trust this folder\" if asked. Close the window when it shows an empty box.");
            _suggest = MakeLabel("", SettingsForm.Warning);
            Add(_suggest);
            _useLocal = MakeButton("Use Local only", false, delegate { Choose(TranscriberMode.Local); RefreshView(); });
            Buttons(_useLocal);

            // The installer runs in its own window; notice claude.exe appearing.
            _installPoll = new System.Windows.Forms.Timer { Interval = 3000 };
            _installPoll.Tick += delegate
            {
                if (File.Exists(Host.ClaudePath) && !Host.ClaudeChecking) { _installPoll.Stop(); Host.RequestClaudeStatus(); }
            };
        }

        // Claude and Auto are opt-in: the first pick of either asks for an explicit yes, and a no
        // keeps the current choice (RefreshCurrent puts the radios back).
        private void Choose(TranscriberMode mode)
        {
            if (mode != TranscriberMode.Local)
            {
                if (!EnginePane.ConfirmClaude(FindForm(), Host.Choices.ClaudeOptIn)) { Host.RefreshCurrent(); return; }
                Host.Choices.ClaudeOptIn = true;
            }
            Host.Choices.Transcriber = mode;
            if (mode != TranscriberMode.Local && !Host.ClaudeAsked) Host.RequestClaudeStatus();
            Host.RefreshCurrent();
        }

        public override void OnEnter()
        {
            // Local only never asks about Claude (that would start Claude Code to check the sign-in).
            if (!Host.ClaudeAsked && Host.Choices.Transcriber != TranscriberMode.Local) Host.RequestClaudeStatus();
        }

        public override void OnLeave() { _installPoll.Stop(); }

        public override void RefreshView()
        {
            TranscriberMode mode = Host.Choices.Transcriber;
            Loading(delegate
            {
                _auto.Checked = mode == TranscriberMode.Auto;
                _claude.Checked = mode == TranscriberMode.Claude;
                _local.Checked = mode == TranscriberMode.Local;
            });
            bool exists = File.Exists(Host.ClaudePath);
            ClaudeStatus status = Host.Claude;
            if (status == ClaudeStatus.Installing || status == ClaudeStatus.NotInstalled) { if (!exists) _installPoll.Start(); }

            if (Host.NoTray && !exists) Show(_installed, StepResult.Problem, "Claude Code isn't installed. Start Murmur to install it from here.");
            else if (status == ClaudeStatus.Installing) Show(_installed, StepResult.NotChecked, "Installing Claude Code… follow the installer window.");
            else if (!exists) Show(_installed, StepResult.Problem, "Claude Code isn't installed.");
            else Show(_installed, StepResult.Ok, "Claude Code is installed.");

            if (Host.NoTray) Show(_signedIn, StepResult.Problem, "Murmur isn't running, so the sign-in can't be checked. Start Murmur, then check again.");
            else if (!exists) Show(_signedIn, StepResult.NotChecked, "");
            else if (Host.ClaudeChecking) Show(_signedIn, StepResult.NotChecked, "Checking your Claude sign-in…");
            else if (status == ClaudeStatus.SignedIn) Show(_signedIn, StepResult.Ok, "Signed in to Claude.");
            else if (status == ClaudeStatus.SignedOut) Show(_signedIn, StepResult.Problem, "Not signed in to Claude.");
            else if (status == ClaudeStatus.Busy) Show(_signedIn, StepResult.NotChecked, "Finish the Claude window, then click Check again.");
            else Show(_signedIn, StepResult.Problem, "Couldn't confirm the sign-in. Sign in, then click Check again.");

            bool claudeShown = mode != TranscriberMode.Local;
            _claudeSection.Visible = _installed.Visible = claudeShown;
            _signedIn.Visible = claudeShown && _signedIn.Text.Length > 2;
            _install.Visible = claudeShown && !exists && !Host.NoTray && status != ClaudeStatus.Installing;
            _signIn.Visible = claudeShown && exists && !Host.NoTray && status != ClaudeStatus.SignedIn;
            _setup.Visible = claudeShown && exists && !Host.NoTray;
            _startTray.Visible = claudeShown && Host.NoTray;
            _check.Visible = claudeShown;
            _check.Enabled = !Host.ClaudeChecking;
            _signInNote.Visible = claudeShown && exists && !Host.NoTray;

            bool ready = Host.Claude == ClaudeStatus.SignedIn;
            string advice = null;
            if (!ready && !Host.ClaudeChecking && mode == TranscriberMode.Auto)
                advice = "Claude isn't ready yet, so this PC will transcribe. Get the offline model in the Offline model step, or choose Local only.";
            else if (!ready && !Host.ClaudeChecking && mode == TranscriberMode.Claude)
                advice = "Claude only can't transcribe until Claude is ready. Local only works without Claude.";
            Warn(_suggest, advice);
            _useLocal.Visible = advice != null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _installPoll != null) _installPoll.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class MicrophoneStep : SetupStep
    {
        private Label _name, _bluetooth, _status;
        private LevelBar _bar;

        public MicrophoneStep(SetupForm host) : base(host) { }
        public override string Title { get { return "Check your microphone"; } }
        public override string Subtitle { get { return "Murmur always uses the Windows default microphone."; } }

        public override void Build()
        {
            _name = MakeLabel("Finding your microphone…", SettingsForm.Ink);
            _name.Font = Host.SectionFont;
            Row("Microphone", _name);
            _name.Padding = new Padding(0, Host.Px(5), 0, 0);   // level with the caption
            _bluetooth = MakeLabel("", SettingsForm.Warning);
            Add(_bluetooth);
            Section("Say something…");
            _bar = new LevelBar { Size = new Size(Host.Px(380), Host.Px(16)), Mark = SpeechDetector.Threshold, AccessibleName = "Microphone level", BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink };
            _bar.Margin = new Padding(0, Host.Px(4), 0, Host.Px(6));
            Add(_bar);
            _status = Status();
            Buttons(MakeButton("Test again", false, delegate { Host.ReadMicName(); Host.RestartMicTest(); }));
            Add(Link("Change the default microphone in Windows sound settings", delegate { Host.OpenUrl("ms-settings:sound"); }));
            Add(Link("Microphone privacy settings", delegate { Host.OpenUrl("ms-settings:privacy-microphone"); }));
            Note("Nothing is recorded or saved here: Murmur only shows the level.");
        }

        public void ShowLevel(float level) { if (_bar != null) _bar.Value = level; }

        public override void RefreshView()
        {
            if (!Host.MicNameRead) _name.Text = "Finding your microphone…";
            else if (Host.MicMissing) _name.Text = "No microphone found";
            else _name.Text = String.IsNullOrEmpty(Host.MicName) ? "Default microphone" : Host.MicName;
            Warn(_bluetooth, Host.MicHandsFree
                ? "This is a Bluetooth headset in hands-free mode: it sounds muffled and is transcribed less accurately. A wired or USB microphone, or your PC's built-in one, works better."
                : null);
            if (Host.MicMissing) Show(_status, StepResult.Problem, "No microphone found. Plug one in, or pick one in Windows sound settings, then click Test again.");
            else if (Host.MicError != null) Show(_status, StepResult.Problem, "Murmur couldn't open the microphone (" + Host.MicError + "). Check Windows microphone privacy settings, then click Test again.");
            else if (Host.MicVerified) Show(_status, StepResult.Ok, "Speech heard. Your microphone works.");
            else Show(_status, StepResult.NotChecked, "Say a sentence at your normal volume. The bar should pass the mark.");
        }
    }

    internal sealed class ModelStep : SetupStep
    {
        private Label _need, _recommend, _folder, _space, _suggest, _status, _result;
        private Button _change, _useSuggest, _download, _cancel;
        private LevelBar _bar;

        public ModelStep(SetupForm host) : base(host) { }
        public override string Title { get { return "Offline speech model"; } }
        public override string Subtitle { get { return "Needed for Local only, for Auto when Claude is unavailable, and for meetings."; } }

        private string Root()
        {
            return String.IsNullOrEmpty(Host.Choices.ModelsDirectory) ? ModelPaths.DefaultRoot(AppDataLocation.Root) : Host.Choices.ModelsDirectory;
        }

        public override void Build()
        {
            _need = Note("");
            _result = Status();
            Section("Recommended for this PC");
            _recommend = Body("Checking this PC…");
            Section("Models folder");
            _folder = Body("");
            _space = Note("");
            _change = MakeButton("Change…", false, delegate { ChangeFolder(); });
            Buttons(_change);
            _suggest = MakeLabel("", SettingsForm.Warning);
            Add(_suggest);
            _useSuggest = MakeButton("Use the suggested folder", false, delegate { UseFolder(Host.Model.Suggestion); });
            Buttons(_useSuggest);
            Section("Download");
            _download = MakeButton("Download now", false, delegate { Download(); });
            _cancel = MakeButton("Cancel", false, delegate { if (Host.Model.Cancel != null) Host.Model.Cancel.Cancel(); _cancel.Enabled = false; });
            Buttons(_download, _cancel);
            _bar = new LevelBar { Size = new Size(Host.Px(380), Host.Px(12)), AccessibleName = "Download progress", BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink };
            Add(_bar);
            _status = Status();
            Note("Prefer to wait? Click Next: you can download a model any time in Settings > Models.");
        }

        public override void OnEnter()
        {
            ModelState m = Host.Model;
            if (!m.Checked && !m.Checking) CheckInstalled();
            if (!m.RecommendationStarted) StartRecommendation();
        }

        // Is a verified model and a verified private runtime in place for the chosen folder?
        private void CheckInstalled()
        {
            ModelState m = Host.Model;
            m.Checking = true;
            int version = m.Version;
            string root = Root(), runtimeSetting = Host.Choices.RuntimeDirectory;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ready = false;
                string problem = null, name = null, suggestion = null;
                long free = DriveAdvice.FreeBytes(root);
                try
                {
                    suggestion = DriveAdvice.SuggestModelsRoot(root, DriveAdvice.Read());
                    InstalledModel model = new ModelStore(root).ListInstalled().FirstOrDefault(item => item.Kind == "model");
                    string runtime = LocalRuntime.Resolve(runtimeSetting, root);
                    string runtimeProblem = runtime == null ? "No speech runtime yet." : ModelsPane.RuntimeFailure(runtime);
                    if (model == null) problem = "No offline model installed yet.";
                    else if (runtimeProblem != null) problem = "The model is installed, but the speech runtime isn't ready: " + runtimeProblem;
                    else { ready = true; name = model.DisplayName ?? model.Id; }
                }
                catch (Exception error) { problem = "Couldn't check the models folder: " + error.Message; }
                Host.PostUi(delegate
                {
                    if (version != m.Version) return;
                    m.Checking = false;
                    m.Checked = true;
                    m.Ready = ready;
                    m.Problem = problem;
                    m.InstalledName = name;
                    m.Suggestion = suggestion;
                    m.FreeBytes = free;
                    Host.RefreshCurrent();
                });
            });
        }

        // The same recommendation as Settings > Models: hardware facts from a child process,
        // ranked against current memory.
        private void StartRecommendation()
        {
            ModelState m = Host.Model;
            m.RecommendationStarted = true;
            string root = Root(), runtimeSetting = Host.Choices.RuntimeDirectory;
            string exe = Host.ExecutablePath, data = Host.DataDirectory;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text;
                ModelCatalog catalog = null;
                ModelEntry entry = null;
                long bytes = -1;
                try
                {
                    catalog = new ModelStore(root).LoadCatalog();
                    string reason;
                    entry = ModelsPane.Recommend(catalog, HardwareFactsMapping.ProbeChild(exe, data), WindowsHardware.Memory(), out reason);
                    if (entry == null) text = reason;
                    else
                    {
                        bytes = entry.SizeBytes;
                        if (!ModelsPane.HasVerifiedRuntime(LocalRuntime.Resolve(runtimeSetting, root)))
                            bytes += EmbeddedModelCatalog.Create().Entries.First(item => item.Id == EmbeddedModelCatalog.RuntimeId).SizeBytes;
                        text = entry.DisplayName + " · " + ModelsPane.FormatSize(bytes) + " to download" + Environment.NewLine + reason;
                    }
                }
                catch (Exception error) { text = "Couldn't check this PC: " + error.Message; }
                Host.PostUi(delegate
                {
                    m.Catalog = catalog;
                    m.Entry = entry;
                    m.Recommendation = text;
                    m.DownloadBytes = bytes;
                    m.RecommendationReady = entry != null;
                    Host.RefreshCurrent();
                });
            });
        }

        private void ChangeFolder()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Choose where Murmur keeps speech models.", ShowNewFolderButton = true, SelectedPath = Root() })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                UseFolder(dialog.SelectedPath);
            }
        }

        private void UseFolder(string folder)
        {
            if (String.IsNullOrEmpty(folder)) return;
            string root;
            try { root = new ModelStore(folder).Root; }
            catch (Exception error) { Host.ShowError("That folder can't hold models: " + error.Message); return; }
            Host.Choices.ModelsDirectory = root;
            ModelState m = Host.Model;
            m.Version++;
            m.Checked = false;
            m.Ready = false;
            m.Suggestion = null;
            CheckInstalled();
            Host.RefreshCurrent();
        }

        private void Download()
        {
            ModelState m = Host.Model;
            if (m.Busy) return;
            m.Busy = true;
            m.Cancel = new CancellationTokenSource();
            m.Permille = 0;
            SetStatus("Starting…", false);
            CancellationToken token = m.Cancel.Token;
            string root = Root(), modelsDirectory = Host.Choices.ModelsDirectory, runtimeSetting = Host.Choices.RuntimeDirectory;
            string exe = Host.ExecutablePath, data = Host.DataDirectory;
            ModelCatalog catalog = m.Catalog;
            ModelEntry entry = m.Entry;
            Host.RefreshCurrent();
            ThreadPool.QueueUserWorkItem(delegate
            {
                ModelsPane.ModelActivation activation = null;
                string failure = null;
                bool cancelled = false;
                try
                {
                    if (catalog == null) catalog = new ModelStore(root).LoadCatalog();
                    activation = ModelsPane.InstallModel(catalog, entry, root, modelsDirectory, runtimeSetting, exe, data,
                        delegate(string text) { Host.PostUi(delegate { m.Permille = 0; SetStatus(text, false); }); },
                        delegate(string text) { Host.PostUi(delegate { m.Recommendation = text; Host.RefreshCurrent(); }); },
                        delegate(ModelDownloadProgress progress)
                        {
                            int permille = ModelsPane.Permille(progress.Bytes, progress.TotalBytes);
                            string text = ModelsPane.DescribeProgress(progress);
                            Host.PostUi(delegate { m.Permille = permille; SetStatus(text, false); });
                        }, token);
                }
                catch (OperationCanceledException) { cancelled = true; }
                catch (Exception error) { failure = ModelDownloader.Describe(error); }
                Host.PostUi(delegate
                {
                    m.Busy = false;
                    if (m.Cancel != null) { m.Cancel.Dispose(); m.Cancel = null; }
                    if (cancelled) SetStatus("Download cancelled. Start it again to resume.", false);
                    else if (failure != null) SetStatus(failure, true);
                    else if (activation != null && SamePath(activation.Root, Root()))
                    {
                        // Like "Use this model" in Settings > Models; saved now so the tray can use it.
                        Host.Choices.LocalModelId = activation.Id;
                        if (activation.RuntimeOverride != null) Host.Choices.RuntimeDirectory = activation.RuntimeOverride;
                        SetStatus(Host.SaveChoices(false) ? "Downloaded and verified. Murmur will use this model." : "Downloaded, but the setting couldn't be saved.", false);
                    }
                    m.Version++;
                    CheckInstalled();
                    Host.RefreshCurrent();
                });
            });
        }

        private static bool SamePath(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        private void SetStatus(string text, bool error)
        {
            Host.Model.Status = text;
            Host.Model.StatusIsError = error;
            Host.RefreshCurrent();
        }

        public override void RefreshView()
        {
            ModelState m = Host.Model;
            string root = Root();
            _need.Text = Host.Choices.Transcriber == TranscriberMode.Claude
                ? "You chose Claude only, so you can skip this. Meetings still need it."
                : "This PC can transcribe without Claude once the model is installed (about 0.5 to 2.5 GB).";
            if (m.Checking || !m.Checked) Show(_result, StepResult.NotChecked, "Checking what's installed…");
            else if (m.Ready) Show(_result, StepResult.Ok, (m.InstalledName ?? "A model") + " and the speech runtime are installed and verified.");
            else Show(_result, StepResult.Problem, m.Problem ?? "No offline model installed yet.");
            _recommend.Text = m.Recommendation ?? "Checking this PC…";
            _folder.Text = root;
            _space.Text = m.Checked ? FormatFree(m.FreeBytes, root)
                + (m.DownloadBytes > 0 && m.FreeBytes >= 0 && m.FreeBytes < m.DownloadBytes + (1L << 30) ? ". That's not enough for this download." : "") : "";
            string drive = "";
            try { drive = Path.GetPathRoot(root).TrimEnd('\\'); } catch (Exception) { }
            Warn(_suggest, m.Suggestion == null ? null
                : drive + " has less than 10 GB free. Keep models on a roomier drive: " + m.Suggestion);
            _useSuggest.Visible = m.Suggestion != null && !m.Busy;
            _change.Enabled = !m.Busy;
            _download.Visible = !m.Ready || m.Busy;
            _download.Enabled = !m.Busy && m.RecommendationReady;
            _download.Text = m.Ready ? "Download now" : m.Status != null && m.Status.StartsWith("Download cancelled", StringComparison.Ordinal) ? "Resume download" : "Download now";
            _cancel.Visible = m.Busy;
            _cancel.Enabled = m.Busy && m.Cancel != null && !m.Cancel.IsCancellationRequested;
            _bar.Visible = m.Busy;
            _bar.Value = m.Permille / 1000f;
            if (m.Status == null) _status.Visible = false;
            else Show(_status, m.StatusIsError ? StepResult.Problem : StepResult.NotChecked, m.Status);
        }
    }

    internal sealed class ShortcutsStep : SetupStep
    {
        private RecorderBox _dictation, _pasteLast;
        private ComboBox _mode;
        private Label _modeNote, _error, _dictationTest, _pasteTest;
        private ShortcutProbe _probe;

        public ShortcutsStep(SetupForm host) : base(host) { }
        public override string Title { get { return "Your shortcuts"; } }
        public override string Subtitle { get { return "Press one shortcut to dictate anywhere. You can change them now or later."; } }
        internal bool Recording { get { return (_dictation != null && _dictation.IsRecording) || (_pasteLast != null && _pasteLast.IsRecording); } }

        public override void Build()
        {
            _dictation = Recorder("Dictation shortcut", false);
            _dictation.Recorded += delegate(ShortcutBinding b) { Apply(b, Host.Choices.PasteLast); };
            Row("Dictation", _dictation);
            _mode = Combo("Shortcut mode", new string[] { "Hybrid (tap or hold)", "Hold to talk", "Press to start and stop" }, delegate(int index)
            {
                Host.Choices.Mode = index == 0 ? ShortcutMode.Hybrid : index == 1 ? ShortcutMode.Hold : ShortcutMode.Toggle;
                ResetTests();
            });
            _mode.Width = Host.Px(240);
            Row("Mode", _mode);
            _modeNote = Note("");
            _pasteLast = Recorder("Paste last transcript shortcut", true);
            _pasteLast.Recorded += delegate(ShortcutBinding b) { Apply(Host.Choices.Dictation, b); };
            Row("Paste last transcript", _pasteLast);
            Note("Click a box and press the keys you want. A modifier on its own works for dictation, for example Right Ctrl. Backspace sets None for paste last.");
            _error = MakeLabel("", SettingsForm.ErrorRed);
            _error.AccessibleRole = AccessibleRole.Alert;
            Add(_error);

            Section("Press it now to test");
            _probe = new ShortcutProbe { Size = new Size(Host.Px(460), Host.BodyFont.Height + Host.Px(22)), Font = Host.BodyFont, BackColor = SettingsForm.Surface, ForeColor = SettingsForm.Ink, AccessibleName = "Shortcut test area" };
            _probe.Detected += delegate(ShortcutAction action)
            {
                if (action == ShortcutAction.Start) Host.DictationTested = true;
                else if (action == ShortcutAction.PasteLast) Host.PasteLastTested = true;
                Host.RefreshCurrent();
            };
            Add(_probe);
            _dictationTest = Status();
            _pasteTest = Status();
            Note("While this page is open, Murmur ignores its shortcuts, so nothing is recorded or pasted.");
        }

        private void Apply(ShortcutBinding dictation, ShortcutBinding pasteLast)
        {
            string error = ShortcutValidation.Check(dictation, pasteLast, Host.Choices.Meeting);
            _error.Text = error ?? "";
            _error.Visible = error != null;
            if (error == null)
            {
                Host.Choices.Dictation = dictation;
                Host.Choices.PasteLast = pasteLast;
                ResetTests();
            }
            RefreshView();
        }

        private void ResetTests()
        {
            Host.DictationTested = false;
            Host.PasteLastTested = false;
            Host.RefreshCurrent();
        }

        public override void OnEnter()
        {
            if (_probe != null) BeginInvoke((MethodInvoker)delegate { if (!_probe.IsDisposed) _probe.Focus(); });
        }

        public override void RefreshView()
        {
            SetupChoices c = Host.Choices;
            Loading(delegate
            {
                _dictation.Binding = c.Dictation;
                _pasteLast.Binding = c.PasteLast;
                int mode = c.Mode == ShortcutMode.Hybrid ? 0 : c.Mode == ShortcutMode.Hold ? 1 : 2;
                if (_mode.SelectedIndex != mode) _mode.SelectedIndex = mode;
            });
            _modeNote.Text = ShortcutsPane.ModeNotes[_mode.SelectedIndex];
            ShortcutConfig config = new ShortcutConfig();
            config.Dictation = c.Dictation;
            config.PasteLast = c.PasteLast;
            config.Mode = c.Mode;
            config.HoldThresholdMs = Host.Loaded.HoldThresholdMs;
            _probe.Configure(config);
            _probe.Prompt = "Click here, then press " + c.Dictation.Label + (c.PasteLast.IsEmpty ? "" : " or " + c.PasteLast.Label);
            _probe.Invalidate();
            if (Host.DictationTested) Show(_dictationTest, StepResult.Ok, c.Dictation.Label + " works.");
            else Show(_dictationTest, StepResult.NotChecked, "Press " + c.Dictation.Label + " in the box above.");
            if (c.PasteLast.IsEmpty) _pasteTest.Visible = false;
            else if (Host.PasteLastTested) Show(_pasteTest, StepResult.Ok, c.PasteLast.Label + " works.");
            else Show(_pasteTest, StepResult.NotChecked, "Optional: press " + c.PasteLast.Label + " too.");
        }
    }

    internal sealed class MeetingsStep : SetupStep
    {
        private CheckBox _enable, _consent;
        private Label _folder, _space, _sync, _writable, _error, _shortcutError;
        private RecorderBox _shortcut;
        private FlowLayoutPanel _folderButtons, _shortcutRow;
        private readonly List<Control> _details = new List<Control>();
        private int _checkVersion;

        public MeetingsStep(SetupForm host) : base(host) { }
        public override string Title { get { return "Meetings (optional)"; } }
        public override string Subtitle { get { return "Record a call on this PC and get a transcript. Nothing is uploaded."; } }
        public override bool CanContinue { get { return !Host.MeetingsEnabled || Host.MeetingConsentTicked; } }

        public override void Build()
        {
            _enable = Check("Set up meeting recording", delegate(bool on)
            {
                Host.MeetingsEnabled = on;
                if (!on) Host.Choices.MeetingsDirectory = Host.Loaded.MeetingsDirectory;
                Host.Choices.MeetingConsent = on && Host.MeetingConsentTicked;
                if (on) CheckFolder();
                Host.RefreshCurrent();
            });
            Note("Murmur records your microphone and the PC's sound, then transcribes both with the offline model.");
            _details.Add(Section("Meetings folder"));
            _folder = Body("");
            _details.Add(_folder);
            _folderButtons = Buttons(
                MakeButton("Change…", false, delegate { ChangeFolder(); }),
                MakeButton("Use default", false, delegate { Host.Choices.MeetingsDirectory = null; CheckFolder(); Host.RefreshCurrent(); }));
            _details.Add(_folderButtons);
            _space = Note("");
            _details.Add(_space);
            _writable = Status();
            _details.Add(_writable);
            _sync = MakeLabel("", SettingsForm.Warning);
            Add(_sync);
            _details.Add(_sync);

            _details.Add(Section("Consent"));
            _details.Add(Body("Recording others may require their consent. Murmur records your microphone and system audio locally on this PC and never uploads it. "
                + "Make sure everyone on the call knows if local law or policy requires it."));
            _consent = Check("I understand, and I'll tell people when it's required", delegate(bool on)
            {
                Host.MeetingConsentTicked = on;
                Host.Choices.MeetingConsent = Host.MeetingsEnabled && on;
                Host.RefreshCurrent();
            });
            _details.Add(_consent);
            _error = MakeLabel("", SettingsForm.ErrorRed);
            Add(_error);
            _details.Add(_error);

            _details.Add(Section("Shortcut"));
            _shortcut = Recorder("Meeting shortcut", true);
            _shortcut.Recorded += delegate(ShortcutBinding b)
            {
                string error = ShortcutValidation.Check(Host.Choices.Dictation, Host.Choices.PasteLast, b);
                _shortcutError.Text = error ?? "";
                _shortcutError.Visible = error != null;
                if (error == null) Host.Choices.Meeting = b;
                RefreshView();
            };
            _shortcutRow = Row("Start or stop", _shortcut);
            _details.Add(_shortcutRow);
            _shortcutError = MakeLabel("", SettingsForm.ErrorRed);
            Add(_shortcutError);
            _details.Add(_shortcutError);
            _details.Add(Note("Meetings use the offline model from the Offline model step."));
        }

        public override void OnEnter()
        {
            if (Host.MeetingsEnabled && Host.MeetingFolderChecked == null) CheckFolder();
        }

        private string Folder() { return MeetingPaths.ResolveDirectory(Host.Choices.MeetingsDirectory); }

        private void ChangeFolder()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Choose where Murmur saves meetings.", ShowNewFolderButton = true })
            {
                string current = Folder();
                if (Directory.Exists(current)) dialog.SelectedPath = current;
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                Host.Choices.MeetingsDirectory = dialog.SelectedPath;
            }
            CheckFolder();
            Host.RefreshCurrent();
        }

        // Sync folder, free space and a real write test, off the UI thread.
        private void CheckFolder()
        {
            string folder = Folder();
            int version = ++_checkVersion;
            Host.MeetingFolderChecked = null;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error;
                bool ok = FolderCheck.TryWritable(folder, out error);
                string sync = SyncFolders.Detect(folder, SyncEnvironment(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DropboxRoots());
                long free = DriveAdvice.FreeBytes(folder);
                Host.PostUi(delegate
                {
                    if (version != _checkVersion || IsDisposed) return;
                    Host.MeetingFolderChecked = ok;
                    Host.MeetingFolderError = error;
                    Host.MeetingSync = sync;
                    Host.MeetingFree = free;
                    Host.RefreshCurrent();
                });
            });
        }

        internal static IDictionary<string, string> SyncEnvironment()
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in new string[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                string value = Environment.GetEnvironmentVariable(key);
                if (!String.IsNullOrEmpty(value)) env[key] = value;
            }
            return env;
        }

        private static IList<string> DropboxRoots()
        {
            List<string> roots = new List<string>();
            foreach (Environment.SpecialFolder folder in new Environment.SpecialFolder[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData })
            {
                try
                {
                    string info = Path.Combine(Environment.GetFolderPath(folder), "Dropbox", "info.json");
                    if (File.Exists(info) && new FileInfo(info).Length < 65536) roots.AddRange(SyncFolders.DropboxRoots(File.ReadAllText(info)));
                }
                catch (Exception) { }
            }
            return roots;
        }

        public override void RefreshView()
        {
            bool on = Host.MeetingsEnabled;
            Loading(delegate { _enable.Checked = on; _consent.Checked = Host.MeetingConsentTicked; });
            foreach (Control control in _details) control.Visible = on;
            if (!on) { Host.SetNextEnabled(true); return; }
            string folder = Folder();
            _folder.Text = folder;
            bool? ok = Host.MeetingFolderChecked;
            _space.Text = ok == null ? "" : FormatFree(Host.MeetingFree, folder) + " (about 230 MB per hour of meeting audio)";
            if (ok == null) Show(_writable, StepResult.NotChecked, "Checking the folder…");
            else if (ok.Value) Show(_writable, StepResult.Ok, "Murmur can save files here.");
            else Show(_writable, StepResult.Problem, "Murmur can't save here: " + Host.MeetingFolderError + " Choose another folder.");
            Warn(_sync, Host.MeetingSync == null ? null
                : "This folder is synced by " + Host.MeetingSync + ", so recordings and transcripts would be uploaded. Choose a folder outside it to keep meetings on this PC.");
            _shortcut.Binding = Host.Choices.Meeting;
            _error.Text = "Tick the consent box, or untick \"Set up meeting recording\" to skip.";
            _error.Visible = !Host.MeetingConsentTicked;
            Host.SetNextEnabled(CanContinue);
        }
    }

    internal sealed class TryItStep : SetupStep
    {
        private Label _steps, _status, _pasteNote, _nothing, _intoCaption, _liveNote;
        private Control _liveSection, _liveRow;
        private TextBox _box;
        private CheckBox _auto;
        private ComboBox _into, _live;
        private Button _startTray;
        private int _length;

        public TryItStep(SetupForm host) : base(host) { }
        public override string Title { get { return "Try it"; } }
        public override string Subtitle { get { return "Dictate into the box below to check everything works together."; } }

        public override void Build()
        {
            _steps = Body("");
            _box = new TextBox
            {
                Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, Font = Host.BodyFont,
                BackColor = Theme.Card, ForeColor = SettingsForm.Ink, AccessibleName = "Test box"
            };
            _box.TextChanged += delegate
            {
                // Typing adds one character at a time; a delivered transcript arrives at once.
                if (_box.TextLength - _length >= 2 && !Host.TextArrived) { Host.TextArrived = true; Host.RefreshCurrent(); }
                _length = _box.TextLength;
            };
            // Words typed live arrive one character at a time too, but as a key no keyboard has.
            _box.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Packet && !Host.TextArrived) { Host.TextArrived = true; Host.RefreshCurrent(); }
            };
            // A FixedSingle TextBox keeps a system-grey native border Theme does not repaint while
            // enabled (D-04), so the box is borderless inside a 1px frame painted with the theme token.
            Panel boxFrame = new Panel
            {
                Size = new Size(Host.Px(520), Host.BodyFont.Height * 4 + Host.Px(12)),
                BackColor = Theme.Card, Padding = new Padding(1)
            };
            boxFrame.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Theme.LineStrong)) e.Graphics.DrawRectangle(pen, 0, 0, boxFrame.Width - 1, boxFrame.Height - 1);
            };
            _box.Dock = DockStyle.Fill;
            boxFrame.Controls.Add(_box);
            Add(boxFrame);
            _status = Status();
            _nothing = MakeLabel("", SettingsForm.Warning);
            Add(_nothing);
            _startTray = MakeButton("Start Murmur", false, delegate { Host.StartTray(); Host.RefreshCurrent(); });
            Buttons(_startTray);

            _liveSection = Section("While you speak");
            _live = Combo("Show my words", LiveWordChoices.For(Host.Choices.LivePreview), delegate(int index)
            {
                Host.Choices.LivePreview = LiveWordChoices.At(index);
                Host.SaveChoices(false);
            });
            _liveRow = Row("Show my words", _live);
            _liveNote = Note("");

            Section("When a transcript is ready");
            _auto = Check("Paste automatically", delegate(bool on) { Host.Choices.AutoPaste = on; Host.SaveChoices(false); Host.RefreshCurrent(); });
            _into = Combo("If I switch windows while Murmur is finishing", PasteDestinations.Labels, delegate(int index)
            {
                Host.Choices.PasteInto = PasteDestinations.At(index);
                Host.SaveChoices(false);
            });
            Row("If I switch windows", out _intoCaption, _into);
            _pasteNote = Note("");
            Note("Murmur always copies the transcript too. Password fields are never pasted into.");
        }

        // The tray must already use the shortcut, transcriber and model chosen so far.
        public override void OnEnter()
        {
            Host.SaveChoices(false);
            Host.NoTray = SetupForm.Tray() == IntPtr.Zero;
            BeginInvoke((MethodInvoker)delegate { if (!_box.IsDisposed) _box.Focus(); });
        }

        public override void RefreshView()
        {
            SetupChoices c = Host.Choices;
            Host.NoTray = SetupForm.Tray() == IntPtr.Zero;
            string stop = c.Mode == ShortcutMode.Hold ? "let go" : c.Mode == ShortcutMode.Toggle ? "press it again" : "press it again (or hold it while you talk and let go)";
            _steps.Text = "1. Click in the box.   2. Press " + c.Dictation.Label + " and say a sentence.   3. To finish, " + stop + ".";
            Loading(delegate
            {
                _auto.Checked = c.AutoPaste;
                int into = PasteDestinations.IndexOf(c.PasteInto);
                if (_into.SelectedIndex != into) _into.SelectedIndex = into;
                int live = LiveWordChoices.IndexOf(c.LivePreview);
                if (_live.SelectedIndex != live) _live.SelectedIndex = live;
            });
            // Claude sends no words before the end, so the question is only for the offline engine.
            _liveSection.Visible = _liveRow.Visible = _liveNote.Visible = c.Transcriber != TranscriberMode.Claude;
            _liveNote.Text = c.Transcriber == TranscriberMode.Auto ? "Only when this PC transcribes. With Claude, the words come when you finish."
                : "If this PC is too slow for it, the words come when you finish.";
            _into.Enabled = c.AutoPaste;
            // The caption belongs to the combo, so it dims with it (D-03).
            if (_intoCaption != null) _intoCaption.ForeColor = c.AutoPaste ? SettingsForm.Ink : Theme.DisabledText;
            _pasteNote.Text = c.AutoPaste ? "The text appears in the box by itself."
                : "Auto paste is off, so Murmur copies the text: click the box and press Ctrl+V.";
            if (Host.NoTray) Show(_status, StepResult.Problem, "Murmur isn't running, so nothing can be transcribed. Start it, then try again.");
            else if (Host.TextArrived) Show(_status, StepResult.Ok, "Text arrived. Murmur works.");
            else Show(_status, StepResult.NotChecked, "Waiting for your words…");
            _startTray.Visible = Host.NoTray;
            bool claude = c.Transcriber != TranscriberMode.Local && Host.Claude == ClaudeStatus.SignedIn;
            bool local = c.Transcriber != TranscriberMode.Claude && Host.Model.Ready;
            Warn(_nothing, claude || local || Host.TextArrived || (!Host.ClaudeAsked && c.Transcriber != TranscriberMode.Local) ? null
                : "Neither Claude nor the offline model is ready, so there is nothing to transcribe with yet. Go back to Transcriber or Offline model.");
        }
    }

    internal sealed class FinishStep : SetupStep
    {
        private CheckBox _autostart;
        private TableLayoutPanel _summary;

        public FinishStep(SetupForm host) : base(host) { }
        public override string Title { get { return AllGood() ? "You're all set" : "Almost done"; } }
        public override string Subtitle { get { return "Here's what setup checked. Click Done to save."; } }

        public override void Build()
        {
            _summary = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = SettingsForm.Surface };
            _summary.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _summary.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Add(_summary);
            Section("Startup");
            _autostart = Check("Start Murmur when you sign in to Windows", delegate(bool on) { Host.StartWithWindows = on; });
            Add(Link("Open Settings", delegate { Host.OpenSettings(); }));
            Note("Everything here can be changed later in Settings. You can run setup again from the Murmur menu or Settings > General.");
        }

        internal sealed class Line
        {
            public StepResult Result;
            public string Text;
            public int Step;
        }

        internal List<Line> Lines()
        {
            List<Line> lines = new List<Line>();
            SetupChoices c = Host.Choices;
            bool claude = Host.Claude == ClaudeStatus.SignedIn;
            bool local = Host.Model.Ready;
            string mode = c.Transcriber == TranscriberMode.Auto ? "Auto" : c.Transcriber == TranscriberMode.Claude ? "Claude only" : "Local only";
            bool works = c.Transcriber == TranscriberMode.Auto ? claude || local : c.Transcriber == TranscriberMode.Claude ? claude : local;
            lines.Add(new Line { Step = SetupForm.Transcriber, Result = works ? StepResult.Ok : StepResult.Problem,
                Text = mode + ": " + (works ? (c.Transcriber != TranscriberMode.Local && claude ? "Claude is ready" : "this PC transcribes")
                    : c.Transcriber == TranscriberMode.Local ? "no offline model yet" : "Claude isn't ready" + (c.Transcriber == TranscriberMode.Auto ? " and no offline model" : "")) });
            lines.Add(new Line { Step = SetupForm.Microphone, Result = Host.MicVerified ? StepResult.Ok : StepResult.Problem,
                Text = Host.MicVerified ? "Microphone works" + (String.IsNullOrEmpty(Host.MicName) ? "" : " (" + Host.MicName + ")") : "Microphone not confirmed" });
            lines.Add(new Line { Step = SetupForm.OfflineModel, Result = local ? StepResult.Ok : c.Transcriber == TranscriberMode.Claude ? StepResult.Skipped : StepResult.Problem,
                Text = local ? "Offline model installed and verified" : "No offline model" + (c.Transcriber == TranscriberMode.Claude ? " (not needed for Claude only)" : "") });
            lines.Add(new Line { Step = SetupForm.Shortcuts, Result = Host.DictationTested ? StepResult.Ok : StepResult.Problem,
                Text = c.Dictation.Label + (Host.DictationTested ? " works" : " not tested") + " · paste last: " + c.PasteLast.Label });
            bool meetingsOk = Host.MeetingsEnabled && Host.MeetingConsentTicked && Host.MeetingFolderChecked == true;
            lines.Add(new Line { Step = SetupForm.Meetings, Result = !Host.MeetingsEnabled ? StepResult.Skipped : meetingsOk ? StepResult.Ok : StepResult.Problem,
                Text = !Host.MeetingsEnabled ? "Meetings off (turn on any time in Settings > Meetings)"
                    : meetingsOk ? "Meetings save to " + MeetingPaths.ResolveDirectory(c.MeetingsDirectory) + (Host.MeetingSync != null ? " (synced by " + Host.MeetingSync + ")" : "")
                    : "Meetings folder can't be used" });
            lines.Add(new Line { Step = SetupForm.TryIt, Result = Host.TextArrived ? StepResult.Ok : StepResult.Problem,
                Text = Host.TextArrived ? "Dictation reached the test box" : "Dictation not tried yet" });
            return lines;
        }

        private bool AllGood()
        {
            foreach (Line line in Lines()) if (line.Result == StepResult.Problem) return false;
            return true;
        }

        public override void RefreshView()
        {
            Loading(delegate { _autostart.Checked = Host.StartWithWindows; });
            _summary.SuspendLayout();
            while (_summary.Controls.Count > 0) _summary.Controls[0].Dispose();
            _summary.RowStyles.Clear();
            List<Line> lines = Lines();
            _summary.RowCount = lines.Count;
            for (int i = 0; i < lines.Count; i++)
            {
                Line line = lines[i];
                Label text = MakeLabel("", SettingsForm.Muted);
                text.MaximumSize = new Size(Host.Px(480), 0);
                Show(text, line.Result, line.Text);
                text.Margin = new Padding(0, Host.Px(3), Host.Px(12), Host.Px(3));
                _summary.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                _summary.Controls.Add(text, 0, i);
                if (line.Result == StepResult.Problem)
                {
                    int step = line.Step;
                    LinkLabel fix = Link("Fix", delegate { Host.Go(step); });
                    fix.AccessibleName = "Fix: " + line.Text;
                    fix.Margin = new Padding(0, Host.Px(3), 0, Host.Px(3));
                    _summary.Controls.Add(fix, 1, i);
                }
            }
            _summary.ResumeLayout(true);
        }
    }
}
