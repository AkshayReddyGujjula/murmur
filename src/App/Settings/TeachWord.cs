using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.SettingsUi;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // When a teach-a-word recording stops: after 3 s, or once the speaker has been quiet for
    // 0.7 s after speaking. A test sentence may run up to 5 s with 0.9 s of quiet.
    // Levels are MicLevelMeter meter values (-60..0 dBFS mapped to 0..1).
    internal sealed class RecordingStopPolicy
    {
        internal const int MaxMs = 3000;
        internal const int QuietMs = 700;
        internal const int TestMaxMs = 5000;
        internal const int TestQuietMs = 900;
        internal const float SpeechLevel = 0.35f;  // about -39 dBFS
        internal const float QuietLevel = 0.25f;   // about -45 dBFS
        private readonly int maxMs;
        private readonly int quietMs;
        private bool heard;
        private long lastLoudMs;

        internal RecordingStopPolicy() : this(MaxMs, QuietMs) { }

        internal RecordingStopPolicy(int maxMs, int quietMs)
        {
            this.maxMs = maxMs > 0 ? maxMs : MaxMs;
            this.quietMs = quietMs > 0 ? quietMs : QuietMs;
        }

        internal bool HeardSpeech { get { return heard; } }

        internal bool ShouldStop(long elapsedMs, float level)
        {
            if (level >= SpeechLevel) { heard = true; lastLoudMs = elapsedMs; }
            else if (heard && level >= QuietLevel) lastLoudMs = elapsedMs;
            if (elapsedMs >= maxMs) return true;
            return heard && elapsedMs - lastLoudMs >= quietMs;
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
                if (pcm16k == null || pcm16k.Length == 0) { error = UiText.Say("teach.errors.micUnavailable"); return null; }
                if (!TranscriberPolicy.HasSound(pcm16k)) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                LocalOutcome outcome = transcribe(pcm16k);
                if (outcome == null || !outcome.Ok)
                {
                    error = outcome == null || String.IsNullOrEmpty(outcome.Message) ? UiText.Say("teach.errors.transcriptionFailed") : outcome.Message.TrimEnd('.') + ".";
                    return null;
                }
                string heard = VocabularyTeaching.NormalizeHeard(outcome.Text);
                if (heard.Length == 0) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                return heard;
            }
            finally { if (pcm16k != null) Array.Clear(pcm16k, 0, pcm16k.Length); }
        }

        // Like Run, but keeps the engine's raw (un-normalised) text for the in-dialog test.
        internal string RunRaw(float[] pcm16k, out string error)
        {
            try
            {
                error = null;
                if (pcm16k == null || pcm16k.Length == 0) { error = UiText.Say("teach.errors.micUnavailable"); return null; }
                if (!TranscriberPolicy.HasSound(pcm16k)) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                LocalOutcome outcome = transcribe(pcm16k);
                if (outcome == null || !outcome.Ok)
                {
                    error = outcome == null || String.IsNullOrEmpty(outcome.Message) ? UiText.Say("teach.errors.transcriptionFailed") : outcome.Message.TrimEnd('.') + ".";
                    return null;
                }
                string raw = outcome.Text == null ? "" : outcome.Text.Trim();
                if (raw.Length == 0) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                return raw;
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

    // Teach a word: record the word (alone or in a short phrase), transcribe each recording
    // with the offline engine, show what was heard as editable mishearings, optionally test
    // a sentence in-dialog, then save the ticked spellings as "sounds like" for the word.
    // Hosted in Settings it uses its own local transcriber child; hosted by the tray it
    // reuses the tray's already-warm worker through transcribeRaw (no second 2 GB worker)
    // and saves directly to the tray's text-rules file. Audio stays in memory and is
    // cleared after each transcription; unaccepted candidates are never persisted.
    internal sealed class TeachWordDialog : Form
    {
        internal const int MaxAttempts = 5;
        private SettingsForm _host;
        private readonly AppSettings _settings;
        private string _textRulesPath;
        private Func<string, string> _previewCleanPipeline;
        private Action<string> _onSavedNotice;
        private bool _trayHosted;
        private bool _adaptiveMicDsp = true;
        private TextBox _term;
        private ComboBox _recordMode;
        private FlowLayoutPanel _promptRow;
        private TextBox _promptPhrase;
        private Button _record, _remove, _save, _openModels, _addVariant, _testSentence;
        private LevelBar _meter;
        private Label _status;
        private CheckedListBox _attempts;
        private TextBox _manualVariant;
        private TextBox _testRaw, _testWritten;
        private readonly List<string> _heard = new List<string>();
        private readonly List<bool> _checked = new List<bool>();
        private readonly TakeAudioBuffer _buffer = new TakeAudioBuffer();
        private readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer();
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly object _peakLock = new object(), _factsLock = new object();
        private LocalTranscriber _local;
        private WordTeacher _teacher;
        private bool _ready;
        private MicLevelMeter _mic;
        private RecordingStopPolicy _policy;
        private float _peak;
        private bool _recording, _testRecording, _transcribing;
        private int _takeId;
        private int _teachAttempts;
        private LocalHardwareFacts _facts;

        // Tray-hosted constructor: reuses the tray's warm local transcriber (zero extra model
        // worker) and applies the live text pipeline for in-dialog sentence verification.
        public TeachWordDialog(
            AppSettings settings,
            string textRulesPath,
            Func<float[], LocalOutcome> transcribeRaw,
            Func<string, string> previewCleanPipeline,
            Action<string> onSavedNotice,
            string initialTerm)
        {
            _host = null;
            _settings = settings;
            _trayHosted = true;
            _textRulesPath = textRulesPath;
            _previewCleanPipeline = previewCleanPipeline;
            _onSavedNotice = onSavedNotice;
            _adaptiveMicDsp = settings == null || settings.AdaptiveMicDsp;
            BuildUi(initialTerm);
            if (transcribeRaw != null)
            {
                _teacher = new WordTeacher(transcribeRaw);
                _ready = true;
            }
            else
            {
                _ready = false;
                _status.ForeColor = SettingsForm.ErrorRed;
                _status.Text = "Teaching a word needs the offline engine, which isn't available right now.";
            }
            UpdateButtons();
        }

        public TeachWordDialog(SettingsForm host)
        {
            _host = host;
            _trayHosted = false;
            AppSettings s = host == null ? new AppSettings() : host.Current;
            if (s == null) s = new AppSettings();
            _settings = s;
            _adaptiveMicDsp = s.AdaptiveMicDsp;
            _textRulesPath = host == null ? null : host.TextRulesPath;
            BuildUi(null);

            LocalEngineConfig config = new LocalEngineConfig();   // as Engine > Test local engine
            config.WorkerPath = host.ExecutablePath;
            config.ModelsRoot = ModelsPane.StoreRoot(s);
            config.RuntimeDirectory = s.RuntimeDirectory;
            config.ModelId = s.LocalModelId;
            config.Preset = EnginePane.ToLocalModelPreset(s.LocalModelMode);
            config.Backend = s.LocalBackend == LocalBackendMode.Vulkan ? AsrBackend.Vulkan : s.LocalBackend == LocalBackendMode.Cpu ? AsrBackend.Cpu : (AsrBackend?)null;
            bool verbatimRules = false;
            TextRules loadedRules;
            if (!String.IsNullOrEmpty(_textRulesPath) && TextRules.TryLoad(_textRulesPath, null, out loadedRules) && loadedRules.Verbatim) verbatimRules = true;
            config.Style = verbatimRules || s.LocalStyle == LocalStyleMode.Verbatim ? AsrStyle.Verbatim : AsrStyle.Clean;   // Text > Verbatim wins, as dictation writes it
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
            UpdateButtons();
        }

        // DPI scaling for tray-hosted mode, where there is no SettingsForm to ask Px().
        internal int Px(int value)
        {
            if (_host != null) return _host.Px(value);
            float dpi = 96f;
            try
            {
                int deviceDpi = DeviceDpi;
                if (deviceDpi > 0) dpi = deviceDpi;
                else if (IsHandleCreated)
                {
                    using (Graphics graphics = Graphics.FromHwnd(Handle)) dpi = graphics.DpiX;
                }
            }
            catch (Exception) { }
            return (int)Math.Round(value * dpi / 96.0);
        }

        private void BuildUi(string initialTerm)
        {
            Text = "Teach a word";
            if (_host != null)
            {
                Font = _host.Font;
                StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false;
            }
            else StartPosition = FormStartPosition.CenterScreen;
            ForeColor = SettingsForm.Ink;
            BackColor = Theme.Window;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            TableLayoutPanel layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Px(14)) };
            int width = Px(460);
            layout.Controls.Add(Note("Type the word as it should be written, press Record and say it a few times. " +
                "Murmur shows what it heard each time; tick the mishearings to save as \"sounds like\" spellings, or type known ones below. " +
                "Recordings stay in memory and are discarded after each one is transcribed.", width, SettingsForm.Muted));

            FlowLayoutPanel wordRow = Flow();
            wordRow.Controls.Add(new Label { Text = "Word or phrase", AutoSize = true, Padding = new Padding(0, Px(4), Px(8), 0) });
            _term = new TextBox { Width = Px(300), MaxLength = TextRules.MaxPhraseLength, AccessibleName = "Word or phrase to teach", Text = initialTerm ?? "" };
            _term.TextChanged += delegate { OnTermChanged(); };
            wordRow.Controls.Add(_term);
            layout.Controls.Add(wordRow);

            FlowLayoutPanel modeRow = Flow();
            modeRow.Controls.Add(new Label { Text = "Recording mode", AutoSize = true, Padding = new Padding(0, Px(4), Px(8), 0) });
            _recordMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(260), AccessibleName = "Recording mode" };
            _recordMode.Items.Add("Say the word alone");
            _recordMode.Items.Add("Say it in a short phrase");
            _recordMode.SelectedIndex = 0;
            _recordMode.SelectedIndexChanged += delegate { UpdatePromptRow(); UpdateButtons(); };
            _recordMode.Margin = new Padding(3, 3, 3, Px(8)); // the themed list ends up taller than the row was laid out for
            modeRow.Controls.Add(_recordMode);
            layout.Controls.Add(modeRow);

            _promptRow = Flow();
            _promptRow.Controls.Add(new Label { Text = "Phrase to say", AutoSize = true, Padding = new Padding(0, Px(4), Px(8), 0) });
            _promptPhrase = new TextBox { Width = Px(300), MaxLength = TextRules.MaxPhraseLength, AccessibleName = "Short phrase to say, with the word in it" };
            _promptRow.Controls.Add(_promptPhrase);
            _promptRow.Visible = false;
            layout.Controls.Add(_promptRow);

            FlowLayoutPanel recordRow = Flow();
            _record = Button("&Record", delegate { ToggleRecording(); });
            int meterHeight = Math.Max(Px(10), Font.Height / 2);
            int meterTop = Math.Max(0, (Px(30) - meterHeight) / 2);
            _meter = new LevelBar { Width = Px(160), Height = meterHeight, Margin = new Padding(Px(8), meterTop, Px(8), 0) };
            _openModels = Button("Open &Models", delegate { Close(); if (_host != null) _host.ShowSection("Models"); });
            _openModels.Visible = false;
            recordRow.Controls.Add(_record);
            recordRow.Controls.Add(_meter);
            recordRow.Controls.Add(_openModels);
            layout.Controls.Add(recordRow);
            _status = Note("", width, SettingsForm.Muted);
            _status.AccessibleRole = AccessibleRole.StatusBar;
            layout.Controls.Add(_status);

            layout.Controls.Add(new Label { Text = "Mishearings — tick the ones to save:", AutoSize = true, Margin = new Padding(0, Px(8), 0, Px(2)) });
            _attempts = new CheckedListBox { Width = width, IntegralHeight = false, CheckOnClick = true, AccessibleName = "Misheard spellings" };
            _attempts.Height = _attempts.ItemHeight * (MaxAttempts + 2) + Px(6);
            _attempts.SelectedIndexChanged += delegate { UpdateButtons(); };
            _attempts.ItemCheck += delegate { Post(delegate { SyncCheckedFromUi(); UpdateButtons(); }); };
            layout.Controls.Add(_attempts);

            FlowLayoutPanel manualRow = Flow();
            _manualVariant = new TextBox { Width = Px(220), MaxLength = TextRules.MaxPhraseLength, AccessibleName = "Misheard spelling to add" };
            _manualVariant.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { AddManualVariant(); e.Handled = true; e.SuppressKeyPress = true; }
            };
            manualRow.Controls.Add(_manualVariant);
            _addVariant = Button("&Add variant", delegate { AddManualVariant(); });
            _remove = Button("Re&move", delegate { RemoveAttempt(); });
            manualRow.Controls.Add(_addVariant);
            manualRow.Controls.Add(_remove);
            layout.Controls.Add(manualRow);

            layout.Controls.Add(new Label { Text = "Test it in a sentence:", AutoSize = true, Margin = new Padding(0, Px(10), 0, Px(2)) });
            FlowLayoutPanel testRow = Flow();
            _testSentence = Button("&Test in a sentence", delegate { ToggleTestRecording(); });
            testRow.Controls.Add(_testSentence);
            testRow.Controls.Add(new Label { Text = "Say a short sentence with the word in it.", AutoSize = true, Padding = new Padding(Px(8), Px(6), 0, 0), ForeColor = SettingsForm.Muted });
            layout.Controls.Add(testRow);
            layout.Controls.Add(new Label { Text = "Raw heard:", AutoSize = true, Margin = new Padding(0, Px(4), 0, Px(2)) });
            _testRaw = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = width, Height = Px(36), AccessibleName = "Raw heard in test sentence" };
            layout.Controls.Add(_testRaw);
            layout.Controls.Add(new Label { Text = "Murmur will write:", AutoSize = true, Margin = new Padding(0, Px(6), 0, Px(2)) });
            _testWritten = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = width, Height = Px(36), AccessibleName = "Murmur will write in test sentence" };
            layout.Controls.Add(_testWritten);

            FlowLayoutPanel buttons = Flow();
            buttons.Anchor = AnchorStyles.Right;
            buttons.Margin = new Padding(0, Px(12), 0, 0);
            _save = Button("&Save", delegate { SaveWord(); });
            Button cancel = Button("Cancel", delegate { Close(); });
            buttons.Controls.Add(_save);
            buttons.Controls.Add(cancel);
            layout.Controls.Add(buttons);
            CancelButton = cancel;
            Controls.Add(layout);
            Theme.StyleForm(this);
            _timer.Interval = 50;
            _timer.Tick += delegate { Tick(); };
        }

        private Label Note(string text, int width, Color color)
        {
            return new Label { Text = text, AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = color, Margin = new Padding(0, 0, 0, Px(6)) };
        }

        private FlowLayoutPanel Flow()
        {
            return new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, Px(4), 0, Px(4)) };
        }

        private Button Button(string text, EventHandler click)
        {
            Button button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, UseVisualStyleBackColor = true };
            button.MinimumSize = new Size(0, Px(30));
            button.Padding = new Padding(Px(8), Px(2), Px(8), Px(2));
            button.Click += click;
            return button;
        }

        private bool PhraseMode { get { return _recordMode != null && _recordMode.SelectedIndex == 1; } }

        internal void SetInitialTerm(string term)
        {
            if (_term != null && !String.IsNullOrEmpty(term)) _term.Text = term;
        }

        // Common single-word mishearings start unticked: saving one replaces that word everywhere.
        internal static bool CheckedByDefault(string alias)
        {
            return !VocabularyTeaching.IsCommonWordWarningNeeded(alias);
        }

        // The variant a hearing contributes. Null when it already matches the term (alone) or
        // the whole prompted phrase (phrase mode). Phrase mode extracts the misheard span via
        // the anchor alignment; an ambiguous hearing is returned whole so the caller can show
        // it unticked for the user to edit — never a blind save of the heard phrase.
        internal static string VariantForHeard(bool phraseMode, string promptPhrase, string term, string heard)
        {
            if (String.IsNullOrEmpty(heard)) return null;
            if (!phraseMode) return VocabularyTeaching.SameAsTerm(term, heard) ? null : VocabularyTeaching.NormalizeHeard(heard);
            string prompt = promptPhrase == null ? "" : promptPhrase.Trim();
            if (prompt.Length == 0) return VocabularyTeaching.SameAsTerm(term, heard) ? null : VocabularyTeaching.NormalizeHeard(heard);
            if (VocabularyTeaching.SameAsTerm(prompt, heard)) return null;
            string extracted = VocabularyTeaching.ExtractMisheardVariantFromPhrase(prompt, term, heard);
            return extracted != null ? extracted : VocabularyTeaching.NormalizeHeard(heard);
        }

        private void OnTermChanged()
        {
            RefreshAttempts();
            if (PhraseMode && _promptPhrase != null && _promptPhrase.Text.Trim().Length == 0 && _term.Text.Trim().Length > 0)
                _promptPhrase.Text = "open " + _term.Text.Trim();
        }

        private void UpdatePromptRow()
        {
            if (_promptRow == null) return;
            _promptRow.Visible = PhraseMode;
            if (PhraseMode && _promptPhrase.Text.Trim().Length == 0 && _term.Text.Trim().Length > 0)
                _promptPhrase.Text = "open " + _term.Text.Trim();
        }

        private void UpdateButtons()
        {
            if (_record == null || _attempts == null) return;
            _record.Text = _recording ? "&Stop" : "&Record";
            _record.Enabled = _ready && !_transcribing && !_testRecording && (_recording || _teachAttempts < MaxAttempts);
            if (_testSentence != null)
            {
                _testSentence.Text = _testRecording ? "Stop &test" : "&Test in a sentence";
                _testSentence.Enabled = _ready && !_transcribing && !_recording;
            }
            if (_addVariant != null) _addVariant.Enabled = !_recording && !_testRecording && !_transcribing;
            if (_remove != null) _remove.Enabled = !_recording && !_testRecording && !_transcribing && _attempts.SelectedIndex >= 0;
            if (_save != null) _save.Enabled = !_recording && !_testRecording && !_transcribing && _term.Text.Trim().Length > 0;
        }

        private void RefreshAttempts()
        {
            if (_attempts == null) return;
            int selected = _attempts.SelectedIndex;
            _attempts.Items.Clear();
            for (int i = 0; i < _heard.Count; i++)
            {
                string display = WordTeacher.Describe(_term.Text, _heard[i]);
                if (VocabularyTeaching.IsCommonWordWarningNeeded(_heard[i])) display = display + "  (common word — replaces everywhere)";
                _attempts.Items.Add(display);
                if (i < _checked.Count) _attempts.SetItemChecked(i, _checked[i]);
            }
            if (selected >= 0 && selected < _attempts.Items.Count) _attempts.SelectedIndex = selected;
            UpdateButtons();
        }

        private void SyncCheckedFromUi()
        {
            if (_attempts == null) return;
            for (int i = 0; i < _heard.Count && i < _attempts.Items.Count; i++)
                if (i < _checked.Count) _checked[i] = _attempts.GetItemChecked(i);
        }

        private List<string> CheckedVariants()
        {
            List<string> variants = new List<string>();
            for (int i = 0; i < _heard.Count; i++)
                if (i < _checked.Count && _checked[i]) variants.Add(_heard[i]);
            return variants;
        }

        private void AddEntry(string variant, bool ticked)
        {
            _heard.Add(variant);
            _checked.Add(ticked);
        }

        private void SetStatus(string text, bool error)
        {
            _status.ForeColor = error ? SettingsForm.ErrorRed : SettingsForm.Muted;
            _status.Text = text;
        }

        private void EnsureMic()
        {
            if (_mic != null) return;
            _mic = new MicLevelMeter(_buffer);
            _mic.EnableDsp = _adaptiveMicDsp;
            _mic.Level += delegate(float level) { lock (_peakLock) { if (level > _peak) _peak = level; } };
            _mic.CaptureStarted += delegate
            {
                Post(delegate
                {
                    if (!_recording && !_testRecording) return;
                    // The clock starts when audio actually flows, so WASAPI open time
                    // never eats into the speaking window.
                    _policy = _testRecording
                        ? new RecordingStopPolicy(RecordingStopPolicy.TestMaxMs, RecordingStopPolicy.TestQuietMs)
                        : new RecordingStopPolicy();
                    _clock.Restart();
                    SetStatus(PhraseMode ? "Listening… say the phrase." : "Listening… say the word.", false);
                });
            };
            _mic.Error += delegate(string message)
            {
                Post(delegate
                {
                    if (_recording || _testRecording) { FinishRecording(_testRecording); SetStatus(message, true); }
                });
            };
        }

        private void ToggleRecording()
        {
            if (_recording) { FinishRecording(false); return; }
            StartRecording(false);
        }

        private void ToggleTestRecording()
        {
            if (_testRecording) { FinishRecording(true); return; }
            StartRecording(true);
        }

        private void StartRecording(bool test)
        {
            if (!_ready || _transcribing || _recording || _testRecording) return;
            if (!test && _teachAttempts >= MaxAttempts) return;
            EnsureMic();
            lock (_peakLock) _peak = 0f;
            _buffer.Begin(++_takeId);
            _policy = test
                ? new RecordingStopPolicy(RecordingStopPolicy.TestMaxMs, RecordingStopPolicy.TestQuietMs)
                : new RecordingStopPolicy();
            if (test) _testRecording = true; else _recording = true;
            _mic.Start();
            _clock.Restart();
            _timer.Start();
            SetStatus("Starting microphone…", false);
            UpdateButtons();
        }

        private void Tick()
        {
            if (!_recording && !_testRecording) return;
            float level;
            lock (_peakLock) { level = _peak; _peak = 0f; }
            _meter.Level = level;
            if (_policy != null && _policy.ShouldStop(_clock.ElapsedMilliseconds, level)) FinishRecording(_testRecording);
        }

        private void FinishRecording(bool test)
        {
            // Read now: the user can change these while the recording is transcribed.

            string term = _term.Text.Trim();
            bool phrase = PhraseMode;
            string prompt = _promptPhrase.Text;
            _timer.Stop();
            if (test) _testRecording = false; else _recording = false;
            if (_mic != null) _mic.Stop();
            _buffer.End();
            _meter.Level = 0f;
            float[] pcm = _buffer.IsAvailable ? _buffer.SnapshotFloat32() : null;
            _buffer.Discard();
            _transcribing = true;
            SetStatus(test ? "Transcribing test sentence…" : "Transcribing… (the first time loads the model, which can take a few seconds)", false);
            UpdateButtons();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                string heard = null;
                try { heard = _teacher == null ? null : (test ? _teacher.RunRaw(pcm, out error) : _teacher.Run(pcm, out error)); }
                catch (Exception exception) { heard = null; error = "Couldn't transcribe: " + exception.Message; }
                Post(delegate
                {
                    _transcribing = false;
                    if (test) HandleTestResult(heard, error);
                    else HandleTeachResult(heard, error, term, phrase, prompt);
                    UpdateButtons();
                });
            });
        }

        private void HandleTeachResult(string heard, string error, string term, bool phrase, string prompt)
        {
            if (heard == null) { SetStatus(error, true); RefreshAttempts(); return; }
            _teachAttempts++;
            string variant = VariantForHeard(phrase, prompt, term, heard);
            if (variant == null)
            {
                RefreshAttempts();
                if (_heard.Count == 0)
                {
                    SetStatus(phrase
                        ? "Heard the phrase right as “" + heard + "” — type spellings it usually gets wrong below, or Save spelling only."
                        : "Heard right in isolation — try saying it in a phrase above, or type spellings it usually gets wrong below (or Save spelling only).", false);
                }
                else SetStatus("Heard right that time as “" + heard + "”.", false);
                return;
            }
            bool extractedOk = phrase && VocabularyTeaching.ExtractMisheardVariantFromPhrase(prompt, term, heard) != null;
            int existing = _heard.FindIndex(delegate(string h) { return String.Equals(h, variant, StringComparison.OrdinalIgnoreCase); });
            if (existing < 0)
            {
                // An ambiguous phrase hearing stays unticked: the user edits or removes it
                // rather than Murmur blindly saving the whole heard phrase as an alias.
                AddEntry(variant, extractedOk || !phrase ? CheckedByDefault(variant) : false);
                existing = _heard.Count - 1;
            }
            RefreshAttempts();
            if (existing >= 0 && existing < _attempts.Items.Count) _attempts.SelectedIndex = existing;
            if (phrase && !extractedOk)
                SetStatus("Heard “" + heard + "”. That didn't line up cleanly with “" + prompt.Trim() + "”, so the spelling below is unticked — edit it, add your own variant under it, or Save spelling only.", false);
            else if (phrase)
                SetStatus("Heard “" + heard + "” — that mishears “" + term + "” as “" + variant + "”.", false);
            else
                SetStatus(_teachAttempts < MaxAttempts ? "Got it. Say it again, or save." : "Done. Unticked spellings won't be saved.", false);
        }

        private void HandleTestResult(string raw, string error)
        {
            if (raw == null)
            {
                _testRaw.Text = "";
                _testWritten.Text = "";
                SetStatus(error, true);
                return;
            }
            string cleaned;
            try { cleaned = PreviewWithTempRules(raw); }
            catch (Exception exception)
            {
                _testRaw.Text = raw;
                _testWritten.Text = "";
                SetStatus("Couldn't run the test: " + exception.Message, true);
                return;
            }
            _testRaw.Text = raw;
            _testWritten.Text = cleaned ?? "";
            SetStatus("Test complete — check Raw heard against Murmur will write, then Save when it looks right.", false);
        }

        // Saved rules plus the currently ticked variants, in memory only: nothing is
        // written to disk until Save, so the test shows exactly what Save would do.
        private string PreviewWithTempRules(string raw)
        {
            SyncCheckedFromUi();
            string term = _term.Text.Trim();
            List<string> variants = VocabularyTeaching.Variants(term, CheckedVariants());
            TextRules rules;
            if (String.IsNullOrEmpty(_textRulesPath) || !TextRules.TryLoad(_textRulesPath, null, out rules))
            {
                if (_previewCleanPipeline != null) return _previewCleanPipeline(raw);
                rules = new TextRules();
            }
            if (term.Length > 0) VocabularyTeaching.MergeVocabularyAliases(rules, term, variants);
            TextPipeline pipeline = new TextPipeline(rules);
            if (_settings != null) pipeline.SetPunctuationMode(_settings.PunctuationMode);
            bool pressEnter;
            return pipeline.Apply(raw, out pressEnter);
        }

        private void AddManualVariant()
        {
            if (_recording || _testRecording || _transcribing) return;
            string term = _term.Text.Trim();
            string variant = VocabularyTeaching.NormalizeHeard(_manualVariant.Text);
            if (variant.Length == 0)
            {
                SetStatus("Type a misheard spelling first, for example momo or open mama.", true);
                _manualVariant.Focus();
                return;
            }
            if (term.Length > 0 && VocabularyTeaching.SameAsTerm(term, variant))
            {
                SetStatus("“" + variant + "” is already the correct spelling — nothing to add.", true);
                return;
            }
            int existing = _heard.FindIndex(delegate(string h) { return String.Equals(h, variant, StringComparison.OrdinalIgnoreCase); });
            if (existing >= 0)
            {
                _attempts.SelectedIndex = existing;
                SetStatus("“" + variant + "” is already in the list.", false);
                return;
            }
            bool ticked = CheckedByDefault(variant);
            AddEntry(variant, ticked);
            _manualVariant.Clear();
            RefreshAttempts();
            _attempts.SelectedIndex = _heard.Count - 1;
            SetStatus(ticked
                ? "Added “" + variant + "”."
                : "Added “" + variant + "” unticked — it's a common word, so tick it only if every “" + variant + "” should become “" + term + "”.", false);
        }

        private void RemoveAttempt()
        {
            SyncCheckedFromUi();
            int index = _attempts.SelectedIndex;
            if (index < 0 || index >= _heard.Count) return;
            string removed = _heard[index];
            _heard.RemoveAt(index);
            if (index < _checked.Count) _checked.RemoveAt(index);
            if (_teachAttempts > 0) _teachAttempts--;
            RefreshAttempts();
            SetStatus("Removed “" + removed + "”.", false);
        }

        private void SaveWord()
        {
            SyncCheckedFromUi();
            string term = _term.Text.Trim();
            if (term.Length == 0) { SetStatus("Type the word or phrase first.", true); _term.Focus(); return; }
            List<string> variants = VocabularyTeaching.Variants(term, CheckedVariants());
            List<string> common = new List<string>();
            foreach (string variant in variants)
                if (VocabularyTeaching.IsCommonWordWarningNeeded(variant)) common.Add(variant);
            if (common.Count > 0)
            {
                string message = "These spellings are common words and will be replaced everywhere you dictate:\r\n\r\n"
                    + String.Join(", ", common.ToArray())
                    + "\r\n\r\nSave them anyway? If you only mean it inside a phrase, add a phrase spelling such as “open mama” instead.";
                if (MessageBox.Show(this, message, "Teach a word", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            if (_trayHosted)
            {
                if (String.IsNullOrEmpty(_textRulesPath)) { SetStatus("Word rules file is unavailable.", true); return; }
                TextRules rules;
                if (!TextRules.TryLoad(_textRulesPath, null, out rules))
                {
                    SetStatus("text-rules.json couldn't be read, so nothing was saved. Fix or delete it in Text first.", true);
                    return;
                }
                VocabularyMergeResult result = VocabularyTeaching.MergeVocabularyAliases(rules, term, variants);
                if (result.Error != null) { SetStatus(result.Error, true); return; }
                try { rules.Save(_textRulesPath); }
                catch (Exception exception) { SetStatus("Couldn't save word rules: " + exception.Message, true); return; }
                string notice = result.AddedAliases.Count == 0
                    ? "Saved spelling for “" + term + "”"
                    : "Added " + result.AddedAliases.Count + " sounds-like";
                if (result.SkippedAlreadyKnown.Count > 0) notice = notice + " (" + result.SkippedAlreadyKnown.Count + " already known)";
                if (result.AtCap) notice = notice + " — the sounds-like list is full, so later ones were left off";
                try { if (_onSavedNotice != null) _onSavedNotice(notice); }
                catch (Exception) { }
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            string error = _host.AddVocabulary(term, variants);
            if (error != null) { SetStatus(error, true); return; }
            int added = VocabularyTeaching.Variants(term, variants).Count;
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
            _testRecording = false;
            if (_mic != null) _mic.Dispose();
            _buffer.Discard();
            LocalTranscriber local = _local;
            if (local != null) ThreadPool.QueueUserWorkItem(delegate { local.Dispose(); });   // can wait for a run in progress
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
