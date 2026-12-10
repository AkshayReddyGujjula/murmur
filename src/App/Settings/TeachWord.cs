using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // When a teach-a-word recording stops: after 3 s, or once the speaker has been quiet for
    // 0.7 s after speaking. Levels are MicLevelMeter meter values (-60..0 dBFS mapped to 0..1).
    internal sealed class RecordingStopPolicy
    {
        internal const int MaxMs = 3000;
        internal const int QuietMs = 700;
        internal const float SpeechLevel = 0.35f;  // about -39 dBFS
        internal const float QuietLevel = 0.25f;   // about -45 dBFS
        private bool heard;
        private long lastLoudMs;

        internal bool HeardSpeech { get { return heard; } }

        internal bool ShouldStop(long elapsedMs, float level)
        {
            if (level >= SpeechLevel) { heard = true; lastLoudMs = elapsedMs; }
            else if (heard && level >= QuietLevel) lastLoudMs = elapsedMs;
            if (elapsedMs >= MaxMs) return true;
            return heard && elapsedMs - lastLoudMs >= QuietMs;
        }
    }

    // Transcribes one teach-a-word recording and forgets the audio. The transcriber is
    // injected so tests can use a fake; the dialog uses the offline local engine.
    internal sealed class WordTeacher
    {
        private readonly Func<float[], LocalOutcome> transcribe;

        internal WordTeacher(Func<float[], LocalOutcome> transcribe) { this.transcribe = transcribe; }

        // Returns what was heard, or null with an error. The samples are zeroed afterwards.
        internal string Run(float[] pcm16k, out string error)
        {
            try
            {
                error = null;
                if (pcm16k == null || pcm16k.Length == 0) { error = "Couldn't record from the microphone."; return null; }
                if (!TranscriberPolicy.HasSound(pcm16k)) { error = "Nothing heard. Speak a little louder or closer to the microphone."; return null; }
                LocalOutcome outcome = transcribe(pcm16k);
                if (outcome == null || !outcome.Ok)
                {
                    error = "Couldn't transcribe: " + (outcome == null || String.IsNullOrEmpty(outcome.Message) ? "the local engine gave no result." : outcome.Message);
                    return null;
                }
                string heard = VocabularyTeaching.NormalizeHeard(outcome.Text);
                if (heard.Length == 0) { error = "Nothing heard. Try again."; return null; }
                return heard;
            }
            finally { if (pcm16k != null) Array.Clear(pcm16k, 0, pcm16k.Length); }
        }

        internal static string Describe(string term, string heard)
        {
            return VocabularyTeaching.SameAsTerm(term, heard) ? heard + "   (already right, not added)" : heard;
        }
    }

    // A simple level meter drawn with the Settings window's colours.
    internal sealed class LevelBar : Control
    {
        private float level;

        internal LevelBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            TabStop = false;
            AccessibleRole = AccessibleRole.ProgressBar;
            AccessibleName = "Microphone level";
        }

        internal float Level
        {
            get { return level; }
            set { float v = Math.Max(0f, Math.Min(1f, value)); if (v != level) { level = v; Invalidate(); } }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (SolidBrush track = new SolidBrush(Theme.Card))
                e.Graphics.FillRectangle(track, 1, 1, Math.Max(0, Width - 2), Math.Max(0, Height - 2));
            using (Pen border = new Pen(SettingsForm.Muted))
                e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            int fill = (int)Math.Round((Width - 4) * level);
            if (fill > 0)
                using (SolidBrush brush = new SolidBrush(SettingsForm.Ink))
                    e.Graphics.FillRectangle(brush, 2, 2, fill, Height - 4);
        }
    }

    // Text > Vocabulary > Teach a word: record the word 2-3 times (about 3 s each), transcribe
    // each recording with the offline engine in a worker child of this settings process (as
    // Engine > Test local engine does), show what was heard, and save the variants as "sounds
    // like" spellings. Audio stays in memory and is cleared after each transcription.
    internal sealed class TeachWordDialog : Form
    {
        internal const int MaxAttempts = 3;
        private readonly SettingsForm _host;
        private readonly TextBox _term;
        private readonly Button _record, _remove, _save, _openModels;
        private readonly LevelBar _meter;
        private readonly Label _status;
        private readonly ListBox _attempts;
        private readonly List<string> _heard = new List<string>();
        private readonly TakeAudioBuffer _buffer = new TakeAudioBuffer();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly object _peakLock = new object(), _factsLock = new object();
        private readonly LocalTranscriber _local;
        private readonly WordTeacher _teacher;
        private readonly bool _ready;
        private MicLevelMeter _mic;
        private RecordingStopPolicy _policy;
        private float _peak;
        private bool _recording, _transcribing;
        private int _takeId;
        private LocalHardwareFacts _facts;

        public TeachWordDialog(SettingsForm host)
        {
            _host = host;
            Text = "Teach a word";
            Font = host.Font;
            ForeColor = SettingsForm.Ink;
            BackColor = Theme.Window;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            TableLayoutPanel layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(host.Px(14)) };
            int width = host.Px(440);
            layout.Controls.Add(Note("Type the word as it should be written, press Record and say it. Do this two or three times. " +
                "Murmur shows what it heard each time and saves those spellings as \"sounds like\" for the word. " +
                "Recordings stay in memory and are discarded after each one is transcribed.", width, SettingsForm.Muted));

            FlowLayoutPanel wordRow = Flow();
            wordRow.Controls.Add(new Label { Text = "Word or phrase", AutoSize = true, Padding = new Padding(0, host.Px(4), host.Px(8), 0) });
            _term = new TextBox { Width = host.Px(300), MaxLength = TextRules.MaxPhraseLength, AccessibleName = "Word or phrase to teach" };
            _term.TextChanged += delegate { RefreshAttempts(); };
            wordRow.Controls.Add(_term);
            layout.Controls.Add(wordRow);

            FlowLayoutPanel recordRow = Flow();
            _record = Button("&Record", delegate { ToggleRecording(); });
            int meterHeight = Math.Max(host.Px(10), Font.Height / 2);
            int meterTop = Math.Max(0, (host.Px(30) - meterHeight) / 2);
            _meter = new LevelBar { Width = host.Px(160), Height = meterHeight, Margin = new Padding(host.Px(8), meterTop, host.Px(8), 0) };
            _openModels = Button("Open &Models", delegate { Close(); _host.ShowSection("Models"); });
            _openModels.Visible = false;
            recordRow.Controls.Add(_record);
            recordRow.Controls.Add(_meter);
            recordRow.Controls.Add(_openModels);
            layout.Controls.Add(recordRow);
            _status = Note("", width, SettingsForm.Muted);
            _status.AccessibleRole = AccessibleRole.StatusBar;
            layout.Controls.Add(_status);

            layout.Controls.Add(new Label { Text = "What Murmur heard:", AutoSize = true, Margin = new Padding(0, host.Px(8), 0, host.Px(2)) });
            _attempts = new ListBox { Width = width, IntegralHeight = true, AccessibleName = "What Murmur heard" };
            _attempts.Height = _attempts.ItemHeight * MaxAttempts + host.Px(6);
            _attempts.SelectedIndexChanged += delegate { UpdateButtons(); };
            layout.Controls.Add(_attempts);
            _remove = Button("Re&move attempt", delegate { RemoveAttempt(); });
            layout.Controls.Add(_remove);

            FlowLayoutPanel buttons = Flow();
            buttons.Anchor = AnchorStyles.Right;
            buttons.Margin = new Padding(0, host.Px(12), 0, 0);
            _save = Button("&Save", delegate { SaveWord(); });
            Button cancel = Button("Cancel", delegate { Close(); });
            buttons.Controls.Add(_save);
            buttons.Controls.Add(cancel);
            layout.Controls.Add(buttons);
            CancelButton = cancel;
            Controls.Add(layout);
            Theme.StyleForm(this);

            AppSettings s = host.Current;
            LocalEngineConfig config = new LocalEngineConfig();   // as Engine > Test local engine
            config.WorkerPath = host.ExecutablePath;
            config.ModelsRoot = ModelsPane.StoreRoot(s);
            config.RuntimeDirectory = s.RuntimeDirectory;
            config.ModelId = s.LocalModelId;
            config.Backend = s.LocalBackend == LocalBackendMode.Vulkan ? AsrBackend.Vulkan : s.LocalBackend == LocalBackendMode.Cpu ? AsrBackend.Cpu : (AsrBackend?)null;
            config.Style = s.LocalStyle == LocalStyleMode.Verbatim ? AsrStyle.Verbatim : AsrStyle.Clean;   // as dictation writes it
            config.IdleMinutes = 1;
            string executable = host.ExecutablePath, directory = host.DataDirectory;
            _local = new LocalTranscriber(delegate
            {
                lock (_factsLock) { if (_facts == null) _facts = HardwareFactsMapping.ProbeChild(executable, directory); return _facts; }
            });
            _local.Configure(config);
            _teacher = new WordTeacher(delegate(float[] pcm) { return _local.Transcribe(pcm, null); });
            string reason;
            _ready = _local.IsReady(out reason);
            if (!_ready)
            {
                _status.ForeColor = SettingsForm.ErrorRed;
                _status.Text = "Teaching a word needs the offline engine and a downloaded model. " + reason + ".";
                _openModels.Visible = true;
            }
            else _local.Prewarm();   // the model loads while the user gets ready to speak

            _timer.Interval = 50;
            _timer.Tick += delegate { Tick(); };
            UpdateButtons();
        }

        private Label Note(string text, int width, Color color)
        {
            return new Label { Text = text, AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = color, Margin = new Padding(0, 0, 0, _host.Px(6)) };
        }

        private FlowLayoutPanel Flow()
        {
            return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, _host.Px(4), 0, _host.Px(4)) };
        }

        private Button Button(string text, EventHandler click)
        {
            Button button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, UseVisualStyleBackColor = true };
            button.MinimumSize = new Size(0, _host.Px(30));
            button.Padding = new Padding(_host.Px(8), _host.Px(2), _host.Px(8), _host.Px(2));
            button.Click += click;
            return button;
        }

        private void UpdateButtons()
        {
            _record.Text = _recording ? "&Stop" : "&Record";
            _record.Enabled = _ready && !_transcribing && (_recording || _heard.Count < MaxAttempts);
            _remove.Enabled = !_recording && _attempts.SelectedIndex >= 0;
            _save.Enabled = !_recording && !_transcribing && _term.Text.Trim().Length > 0 && _heard.Count > 0;
        }

        private void RefreshAttempts()
        {
            int selected = _attempts.SelectedIndex;
            _attempts.Items.Clear();
            foreach (string heard in _heard) _attempts.Items.Add(WordTeacher.Describe(_term.Text, heard));
            if (selected >= 0 && selected < _attempts.Items.Count) _attempts.SelectedIndex = selected;
            UpdateButtons();
        }

        private void SetStatus(string text, bool error)
        {
            _status.ForeColor = error ? SettingsForm.ErrorRed : SettingsForm.Muted;
            _status.Text = text;
        }

        private void ToggleRecording()
        {
            if (_recording) { FinishRecording(); return; }
            if (!_ready || _transcribing || _heard.Count >= MaxAttempts) return;
            if (_mic == null)
            {
                _mic = new MicLevelMeter(_buffer);
                _mic.Level += delegate(float level) { lock (_peakLock) { if (level > _peak) _peak = level; } };
                _mic.Error += delegate(string message) { Post(delegate { if (_recording) { FinishRecording(); SetStatus(message, true); } }); };
            }
            lock (_peakLock) _peak = 0f;
            _buffer.Begin(++_takeId);
            _policy = new RecordingStopPolicy();
            _recording = true;
            _mic.Start();
            _clock.Restart();
            _timer.Start();
            SetStatus("Listening… say the word.", false);
            UpdateButtons();
        }

        private void Tick()
        {
            if (!_recording) return;
            float level;
            lock (_peakLock) { level = _peak; _peak = 0f; }
            _meter.Level = level;
            if (_policy.ShouldStop(_clock.ElapsedMilliseconds, level)) FinishRecording();
        }

        private void FinishRecording()
        {
            _timer.Stop();
            _recording = false;
            _mic.Stop();
            _buffer.End();
            _meter.Level = 0f;
            float[] pcm = _buffer.IsAvailable ? _buffer.SnapshotFloat32() : null;
            _buffer.Discard();
            _transcribing = true;
            SetStatus("Transcribing… (the first time loads the model, which can take a few seconds)", false);
            UpdateButtons();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error;
                string heard;
                try { heard = _teacher.Run(pcm, out error); }
                catch (Exception exception) { heard = null; error = "Couldn't transcribe: " + exception.Message; }
                Post(delegate
                {
                    _transcribing = false;
                    if (heard != null)
                    {
                        _heard.Add(heard);
                        SetStatus(_heard.Count < MaxAttempts ? "Got it. Say it again, or save." : "Done. Remove any attempt that is wrong, then save.", false);
                    }
                    else SetStatus(error, true);
                    RefreshAttempts();
                });
            });
        }

        private void RemoveAttempt()
        {
            int index = _attempts.SelectedIndex;
            if (index < 0 || index >= _heard.Count) return;
            _heard.RemoveAt(index);
            RefreshAttempts();
        }

        private void SaveWord()
        {
            string term = _term.Text.Trim();
            string error = _host.AddVocabulary(term, _heard);
            if (error != null) { SetStatus(error, true); return; }
            int added = VocabularyTeaching.Variants(term, _heard).Count;
            _host.ShowSaved(added == 0 ? "Added (already heard right)" : "Added " + added + " sounds-like");
            DialogResult = DialogResult.OK;
            Close();
        }

        private void Post(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Stop();
            _recording = false;
            if (_mic != null) _mic.Dispose();
            _buffer.Discard();
            LocalTranscriber local = _local;
            ThreadPool.QueueUserWorkItem(delegate { local.Dispose(); });   // can wait for a run in progress
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }
    }

    // Add word (Text > Vocabulary) and Add to vocabulary (History): the correct spelling plus
    // what speech recognition wrote, saved as a "sounds like" spelling.
    internal static class AddWordDialog
    {
        internal static bool Ask(IWin32Window owner, SettingsForm host, string term, string heard, out string chosenTerm, out string chosenHeard)
        {
            chosenTerm = chosenHeard = null;
            using (Form dialog = new Form())
            {
                dialog.Text = "Add to vocabulary";
                dialog.Font = host.Font;
                dialog.ForeColor = SettingsForm.Ink;
                dialog.BackColor = Theme.Window;
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MinimizeBox = false;
                dialog.MaximizeBox = false;
                dialog.ShowInTaskbar = false;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.AutoSize = true;
                dialog.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                TableLayoutPanel layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(host.Px(14)) };
                Label note = new Label { Text = "Murmur writes the correct spelling whenever it hears the sounds-like text.",
                    AutoSize = true, MaximumSize = new Size(host.Px(420), 0), ForeColor = SettingsForm.Muted, Margin = new Padding(0, 0, 0, host.Px(8)) };
                layout.Controls.Add(note, 0, 0);
                layout.SetColumnSpan(note, 2);
                TextBox correct = new TextBox { Width = host.Px(280), MaxLength = TextRules.MaxPhraseLength, Text = term ?? "", AccessibleName = "Correct spelling" };
                TextBox sounds = new TextBox { Width = host.Px(280), MaxLength = TextRules.MaxPhraseLength, Text = (heard ?? "").Trim(), AccessibleName = "Sounds like (optional)" };
                layout.Controls.Add(new Label { Text = "Correct spelling", AutoSize = true, Margin = new Padding(0, host.Px(6), host.Px(8), 0) }, 0, 1);
                layout.Controls.Add(correct, 1, 1);
                layout.Controls.Add(new Label { Text = "Sounds like (optional)", AutoSize = true, Margin = new Padding(0, host.Px(6), host.Px(8), 0) }, 0, 2);
                layout.Controls.Add(sounds, 1, 2);
                FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(0, host.Px(12), 0, 0) };
                Button ok = new Button { Text = "&Add", DialogResult = DialogResult.OK, AutoSize = true, UseVisualStyleBackColor = true };
                Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, UseVisualStyleBackColor = true };
                buttons.Controls.Add(ok);
                buttons.Controls.Add(cancel);
                layout.Controls.Add(buttons, 0, 3);
                layout.SetColumnSpan(buttons, 2);
                dialog.Controls.Add(layout);
                Theme.StyleForm(dialog);
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                ok.Enabled = correct.Text.Trim().Length > 0;
                correct.TextChanged += delegate { ok.Enabled = correct.Text.Trim().Length > 0; };
                // With a selection from History, the user types the correct spelling first.
                dialog.Shown += delegate { (correct.Text.Length == 0 ? correct : sounds).Focus(); };
                if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
                chosenTerm = correct.Text.Trim();
                chosenHeard = sounds.Text.Trim();
                return chosenTerm.Length > 0;
            }
        }
    }
}
