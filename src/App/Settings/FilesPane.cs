using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Local;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // "Transcribe a file": offline transcription of audio/video files with the configured local
    // model. Runs in this settings process, one file at a time, through the same LocalTranscriber
    // the tray uses - with a RAM pre-check (FileTranscriptionEngine.CheckMemory) so this process
    // and the tray never load two large models at once on a tight machine.
    internal sealed class FilesPane : SettingsPane
    {
        internal const FileOutputFormats DefaultFormats = FileOutputFormats.Default;
        private Label _modelStatus, _outputFolderLabel;
        private Button _goModels, _browse, _remove, _changeOutput, _start, _cancel, _openResult;
        private ListView _queue;
        private CheckBox _nextToSource, _fmtTxt, _fmtMd, _fmtSrt, _fmtVtt;
        private ProgressBar _progress;
        private Label _status;
        private Label _error;
        private string _outputFolder;
        private string _lastResultPath;
        private bool _running, _modelReady;
        private FileTranscriptionJob _job;
        private LocalTranscriber _local;
        private LocalHardwareFacts _facts;
        private bool _disposed;

        public FilesPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Transcribe a file");
            Note("Transcribe a recording or video offline with your local speech model. The audio stays on this PC; Claude is never used. Long files are decoded and transcribed in short chunks, one after another.");
            _modelStatus = NoteLabel("");
            Add(_modelStatus);
            _goModels = MakeButton("Go to Models…", delegate { Host.ShowPaneByName("Models"); });
            Add(_goModels);

            Section("Files");
            Note("Drop audio or video files anywhere on this page, or browse for them. Files are transcribed one at a time.");
            FlowLayoutPanel fileButtons = Flow();
            _browse = MakeButton("Browse…", delegate { BrowseFiles(); });
            _remove = MakeButton("Remove selected", delegate { RemoveSelected(); });
            fileButtons.Controls.Add(_browse);
            fileButtons.Controls.Add(_remove);
            Add(fileButtons);

            _queue = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = true,
                Height = Host.Px(150),
                AccessibleName = "Files to transcribe",
                HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            _queue.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _queue.SelectedIndexChanged += delegate { UpdateButtons(); };
            _queue.Columns.Add("File", Host.Px(330));
            _queue.Columns.Add("Status", Host.Px(160));
            Add(_queue);

            Section("Output");
            _nextToSource = new CheckBox
            {
                Text = "Save transcripts next to each source file",
                AutoSize = true,
                Checked = true,
                ForeColor = SettingsForm.Ink,
                AccessibleName = "Save transcripts next to each source file"
            };
            _nextToSource.CheckedChanged += delegate { UpdateOutputFolderEnabled(); };
            Add(_nextToSource);
            _outputFolderLabel = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(Host.Px(560), 0),
                ForeColor = SettingsForm.Ink,
                AccessibleName = "Output folder"
            };
            Add(_outputFolderLabel);
            _changeOutput = MakeButton("Change output folder…", delegate { ChangeOutputFolder(); });
            Add(_changeOutput);
            FlowLayoutPanel formats = Flow();
            _fmtTxt = FormatCheck("Text (.txt)", (DefaultFormats & FileOutputFormats.Txt) != 0);
            _fmtMd = FormatCheck("Markdown (.md)", (DefaultFormats & FileOutputFormats.Markdown) != 0);
            _fmtSrt = FormatCheck("Subtitles (.srt)", (DefaultFormats & FileOutputFormats.Srt) != 0);
            _fmtVtt = FormatCheck("WebVTT (.vtt)", (DefaultFormats & FileOutputFormats.Vtt) != 0);
            formats.Controls.Add(_fmtTxt);
            formats.Controls.Add(_fmtMd);
            formats.Controls.Add(_fmtSrt);
            formats.Controls.Add(_fmtVtt);
            Add(formats);

            Section("Transcribe");
            _progress = new ProgressBar { Width = Host.Px(400), Maximum = 1000, Value = 0, Visible = false, AccessibleName = "Transcription progress" };
            _progress.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            Add(_progress);
            _status = NoteLabel("Add a file to get started.");
            Add(_status);
            _error = ErrorLabel();
            FlowLayoutPanel actions = Flow();
            _start = MakeButton("Transcribe", delegate { StartQueue(); });
            _cancel = MakeButton("Cancel", delegate { CancelRun(); });
            _openResult = MakeButton("Open result", delegate { OpenLastResult(); });
            _start.Font = Host.SectionFont;
            _start.BackColor = Theme.Text;
            _start.ForeColor = Theme.OnText;
            _start.FlatAppearance.BorderColor = Theme.Text;
            _start.FlatAppearance.MouseOverBackColor = Color.FromArgb(0xD2, 0xD2, 0xD7);
            _start.FlatAppearance.MouseDownBackColor = Theme.Muted;
            actions.Controls.Add(_start);
            actions.Controls.Add(_cancel);
            actions.Controls.Add(_openResult);
            Add(actions);

            AllowDrop = true;
            DragEnter += delegate(object sender, DragEventArgs e)
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effect = DragDropEffects.Copy;
            };
            DragDrop += delegate(object sender, DragEventArgs e)
            {
                string[] files = e.Data == null ? null : e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null) AddFiles(files);
            };
            UpdateOutputFolderEnabled();
            UpdateButtons();
        }

        private CheckBox FormatCheck(string text, bool on)
        {
            CheckBox box = new CheckBox { Text = text, AutoSize = true, Checked = on, ForeColor = SettingsForm.Ink };
            box.Margin = new Padding(0, 0, Host.Px(14), 0);
            return box;
        }

        public override void Reload()
        {
            UpdateModelStatus();
            UpdateOutputFolderLabel();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            Reload();
        }

        private void UpdateModelStatus()
        {
            AppSettings settings = Host.Current;
            string root = ModelsPane.StoreRoot(settings);
            bool hasModel = LocalModels.Scan(root).Count > 0;
            bool hasRuntime = LocalRuntime.Resolve(settings.RuntimeDirectory, root) != null;
            _modelReady = hasModel && hasRuntime;
            if (_modelReady)
            {
                _modelStatus.Text = "Local speech model ready. Transcription runs entirely on this PC.";
                _modelStatus.ForeColor = SettingsForm.Muted;
                _goModels.Visible = false;
            }
            else
            {
                _modelStatus.Text = hasModel
                    ? "The local engine runtime was not found. Murmur can't transcribe files until it is installed."
                    : "No local speech model is installed yet. File transcription uses the offline model - add one in Models.";
                _modelStatus.ForeColor = SettingsForm.ErrorRed;
                _goModels.Visible = true;
            }
            UpdateButtons();
        }

        internal static string OutputFolderText(bool nextToSource, string folder)
        {
            if (nextToSource) return "Saved next to each source file.";
            return String.IsNullOrEmpty(folder) ? "Choose an output folder with the button below." : "Transcripts are saved in: " + folder;
        }

        private void UpdateOutputFolderLabel()
        {
            _outputFolderLabel.Text = OutputFolderText(_nextToSource.Checked, _outputFolder);
        }

        private void UpdateOutputFolderEnabled()
        {
            bool nextToSource = _nextToSource.Checked;
            _changeOutput.Enabled = !nextToSource && !_running;
            _outputFolderLabel.Text = OutputFolderText(nextToSource, _outputFolder);
            _outputFolderLabel.ForeColor = SettingsForm.Ink;
        }

        private void BrowseFiles()
        {
            using (OpenFileDialog dialog = new OpenFileDialog
            {
                Title = "Choose audio or video files to transcribe",
                Multiselect = true,
                Filter = "Media files (*.wav;*.mp3;*.m4a;*.aac;*.flac;*.wma;*.mp4;*.mov;*.mkv;*.webm)|*.wav;*.mp3;*.m4a;*.aac;*.flac;*.wma;*.mp4;*.mov;*.mkv;*.webm|All files (*.*)|*.*"
            })
            {
                if (dialog.ShowDialog(FindForm()) == DialogResult.OK) AddFiles(dialog.FileNames);
            }
        }

        private void AddFiles(IEnumerable<string> paths)
        {
            if (paths == null) return;
            foreach (string path in paths)
            {
                if (String.IsNullOrEmpty(path)) continue;
                string full;
                try { full = Path.GetFullPath(path); }
                catch (Exception) { continue; }
                if (!File.Exists(full)) continue;
                bool duplicate = false;
                foreach (ListViewItem item in _queue.Items)
                {
                    if (String.Equals((string)item.Tag, full, StringComparison.OrdinalIgnoreCase)) { duplicate = true; break; }
                }
                if (duplicate) continue;
                ListViewItem row = new ListViewItem(Path.GetFileName(full));
                row.Tag = full;
                row.SubItems.Add("Queued");
                row.ToolTipText = full;
                _queue.Items.Add(row);
            }
            if (_queue.Items.Count > 0 && _status.Text.StartsWith("Add ", StringComparison.Ordinal))
                _status.Text = "Ready. Press Transcribe.";
            UpdateButtons();
        }

        private void RemoveSelected()
        {
            if (_running) return;
            while (_queue.SelectedItems.Count > 0)
            {
                ListViewItem item = _queue.SelectedItems[0];
                _queue.Items.Remove(item);
            }
            UpdateButtons();
        }

        private void ChangeOutputFolder()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog
            {
                Description = "Choose where Murmur saves file transcripts.",
                ShowNewFolderButton = true,
                SelectedPath = _outputFolder ?? ""
            })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                string chosen = (dialog.SelectedPath ?? "").Trim();
                if (String.IsNullOrEmpty(chosen) || !Path.IsPathRooted(chosen))
                {
                    Host.ShowError("Please choose a valid folder path.");
                    return;
                }
                _outputFolder = chosen;
                UpdateOutputFolderLabel();
            }
        }

        private FileOutputFormats SelectedFormats()
        {
            FileOutputFormats formats = FileOutputFormats.None;
            if (_fmtTxt.Checked) formats |= FileOutputFormats.Txt;
            if (_fmtMd.Checked) formats |= FileOutputFormats.Markdown;
            if (_fmtSrt.Checked) formats |= FileOutputFormats.Srt;
            if (_fmtVtt.Checked) formats |= FileOutputFormats.Vtt;
            return formats;
        }

        private void StartQueue()
        {
            if (_running) return;
            if (_queue.Items.Count == 0)
            {
                ShowError("Add at least one file first (browse, or drop files on this page).");
                return;
            }
            FileOutputFormats formats = SelectedFormats();
            if (formats == FileOutputFormats.None)
            {
                ShowError("Choose at least one output format.");
                return;
            }
            if (!_nextToSource.Checked && String.IsNullOrEmpty(_outputFolder))
            {
                ShowError("Choose an output folder, or save transcripts next to each source file.");
                return;
            }
            _error.Visible = false;
            _running = true;
            _cancelledByUser = false;
            _lastResultPath = null;
            _progress.Value = 0;
            UpdateButtons();

            List<string> files = new List<string>();
            foreach (ListViewItem item in _queue.Items) files.Add((string)item.Tag);
            string outputFolder = _nextToSource.Checked ? null : _outputFolder;
            AppSettings settingsSnapshot = Host.Current;
            string executable = Host.ExecutablePath;
            string dataDirectory = Host.DataDirectory;
            string textRulesPath = Host.TextRulesPath;

            ThreadPool.QueueUserWorkItem(delegate
            {
                string runError = null;
                try { using (UpdateBusy.Hold(UpdateBusy.Files)) RunQueueWorker(files, formats, outputFolder, settingsSnapshot, executable, dataDirectory, textRulesPath); }
                catch (Exception error) { runError = error.Message; }
                PostUi(delegate
                {
                    _running = false;
                    if (runError != null) ShowError(runError);
                    if (!_cancelledByUser && _status.Text.StartsWith("Transcribing", StringComparison.Ordinal))
                        _status.Text = "Finished.";
                    UpdateButtons();
                });
            });
        }

        private bool _cancelledByUser;

        private void RunQueueWorker(List<string> files, FileOutputFormats formats, string outputFolder,
            AppSettings settings, string executable, string dataDirectory, string textRulesPath)
        {
            TextRules rules;
            if (TextRulesReader.Read(textRulesPath, null, out rules) == TextRulesReadStatus.Busy || rules == null)
                rules = new TextRules();
            TextPipeline pipeline = FileTranscriptionEngine.CreateFaithfulPipeline(rules, settings.PunctuationMode);
            string[] vocabulary = FileTranscriptionEngine.VocabularyTerms(rules);
            LocalHardwareFacts facts = HardwareFactsMapping.ProbeChild(executable, dataDirectory);
            _facts = facts;
            LocalEngineConfig config = FileTranscriptionEngine.BuildConfig(settings, rules, executable);
            string memoryMessage, modelId;
            if (!FileTranscriptionEngine.CheckMemory(config, facts, out memoryMessage, out modelId))
            {
                PostUi(delegate
                {
                    ShowError(memoryMessage);
                    UpdateModelStatus();
                    _status.Text = "Not started: " + memoryMessage;
                });
                return;
            }

            LocalTranscriber local = EnsureLocal(facts, config);
            IFileTranscriber transcriber = new LocalFileTranscriber(local);
            for (int i = 0; i < files.Count; i++)
            {
                string path = files[i];
                PostUi(delegate { SetItemStatus(path, "Working"); _status.Text = "Transcribing " + Path.GetFileName(path) + "…"; });
                FileTranscriptionJob job = new FileTranscriptionJob();
                _job = job;
                FileTranscriptionOptions options = new FileTranscriptionOptions();
                options.SourcePath = path;
                options.OutputDirectory = outputFolder;
                options.Formats = formats;
                options.Vocabulary = vocabulary;
                options.PostProcessText = delegate(string text) { return pipeline.Apply(text); };
                string capturedPath = path;
                FileTranscriptionResult result = job.Run(transcriber, options, delegate(FileTranscriptionProgress value)
                {
                    PostUi(delegate
                    {
                        if (_disposed) return;
                        _progress.Value = Math.Min(1000, Math.Max(0, (int)Math.Round(value.Fraction * 1000.0)));
                        string eta = value.Eta.HasValue
                            ? " · about " + Math.Max(1, (int)Math.Ceiling(value.Eta.Value.TotalSeconds)) + "s left"
                            : "";
                        string chunk = value.ChunksTotal > 0
                            ? " (chunk " + value.ChunksDone + "/" + value.ChunksTotal + ")"
                            : "";
                        _status.Text = value.Stage + chunk + eta + " — " + Path.GetFileName(capturedPath);
                    });
                });
                _job = null;
                if (result.Ok)
                {
                    string primary = PrimaryOutput(result.OutputPaths);
                    string done = result.Segments.Count == 0 ? "Done, no speech heard" : "Done";
                    PostUi(delegate
                    {
                        SetItemStatus(path, done);
                        if (primary != null) _lastResultPath = primary;
                        _progress.Value = 1000;
                        _status.Text = done + ": " + Path.GetFileName(path) + " (" + result.ChunkCount + (result.ChunkCount == 1 ? " chunk" : " chunks") + ", " + result.AudioSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s audio)";
                    });
                }
                else if (result.Status == FileTranscriptionStatus.Cancelled)
                {
                    PostUi(delegate
                    {
                        SetItemStatus(path, "Cancelled");
                        _status.Text = "Cancelled.";
                        _progress.Value = 0;
                    });
                    for (int j = i + 1; j < files.Count; j++)
                    {
                        string rest = files[j];
                        PostUi(delegate { SetItemStatus(rest, "Cancelled"); });
                    }
                    break;
                }
                else
                {
                    string message = result.Error;
                    PostUi(delegate
                    {
                        SetItemStatus(path, "Failed");
                        ShowError(Path.GetFileName(path) + ": " + message);
                        _status.Text = "Failed: " + Path.GetFileName(path);
                    });
                    if (result.Status == FileTranscriptionStatus.EngineNotReady)
                    {
                        for (int j = i + 1; j < files.Count; j++)
                        {
                            string rest = files[j];
                            PostUi(delegate { SetItemStatus(rest, "Skipped"); });
                        }
                        break;
                    }
                }
                if (_disposed) break;
            }
            // Free the model worker when the queue is done; the next run reloads it if needed.
            try { local.Stop(); } catch (Exception) { }
        }

        private LocalTranscriber EnsureLocal(LocalHardwareFacts facts, LocalEngineConfig config)
        {
            if (_local == null)
            {
                _local = new LocalTranscriber(delegate { return _facts ?? LocalHardwareFacts.Unknown(); });
            }
            _local.Configure(config);
            return _local;
        }

        internal static string PrimaryOutput(List<string> paths)
        {
            if (paths == null || paths.Count == 0) return null;
            for (int i = 0; i < paths.Count; i++)
                if (paths[i] != null && paths[i].EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return paths[i];
            for (int i = 0; i < paths.Count; i++)
                if (paths[i] != null && paths[i].EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return paths[i];
            return paths[0];
        }

        private void SetItemStatus(string path, string status)
        {
            foreach (ListViewItem item in _queue.Items)
            {
                if (String.Equals((string)item.Tag, path, StringComparison.OrdinalIgnoreCase))
                {
                    if (item.SubItems.Count > 1) item.SubItems[1].Text = status;
                    else item.SubItems.Add(status);
                    return;
                }
            }
        }

        private void ShowError(string message)
        {
            _error.Text = message;
            _error.Visible = true;
        }

        private void CancelRun()
        {
            if (!_running) return;
            _cancelledByUser = true;
            FileTranscriptionJob job = _job;
            if (job != null) job.Cancel();
            _status.Text = "Cancelling…";
        }

        private void OpenLastResult()
        {
            if (String.IsNullOrEmpty(_lastResultPath) || !File.Exists(_lastResultPath))
            {
                Host.ShowError("No finished transcript to open yet.");
                return;
            }
            try { Process.Start(new ProcessStartInfo(_lastResultPath) { UseShellExecute = true }); }
            catch (Exception error) { Host.ShowError("Couldn't open the transcript: " + error.Message); }
        }

        private void UpdateButtons()
        {
            if (_start == null) return;
            bool hasFiles = _queue.Items.Count > 0;
            _start.Enabled = !_running && hasFiles && _modelReady;
            _cancel.Enabled = _running;
            _browse.Enabled = !_running;
            _remove.Enabled = !_running && _queue.SelectedItems.Count > 0;
            _openResult.Enabled = !String.IsNullOrEmpty(_lastResultPath);
            _nextToSource.Enabled = !_running;
            _changeOutput.Enabled = !_nextToSource.Checked && !_running;
            _fmtTxt.Enabled = _fmtMd.Enabled = _fmtSrt.Enabled = _fmtVtt.Enabled = !_running;
            _progress.Visible = _running;
        }

        private void PostUi(MethodInvoker action)
        {
            if (_disposed) return;
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _disposed = true;
                FileTranscriptionJob job = _job;
                if (job != null) { try { job.Cancel(); } catch (Exception) { } }
                if (_local != null) { try { _local.Dispose(); } catch (Exception) { } _local = null; }
            }
            base.Dispose(disposing);
        }
    }
}
