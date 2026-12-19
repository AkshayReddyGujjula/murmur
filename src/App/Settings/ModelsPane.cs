using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Hardware;
using Murmur.App.Local;
using Murmur.App.Models;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    internal sealed class ModelsPane : SettingsPane
    {
        private Label _folder, _usage, _status, _hardware, _recommendation;
        private ListView _list;
        private Button _delete, _import, _change, _recommended, _browse, _cancelButton, _use;
        private FlowLayoutPanel _downloads;
        private ProgressBar _progress;
        private ModelCatalog _catalog;
        private ModelActivation _activation;
        private int _reloadVersion;
        private bool _busy, _probeStarted;
        private CancellationTokenSource _cancel;

        internal sealed class ModelActivation
        {
            internal string Id, Root, ConfiguredRuntime, RuntimeOverride;
        }

        public ModelsPane(SettingsForm host) : base(host)
        {
            VisibleChanged += delegate { if (Visible && _folder != null) Reload(); };
        }

        internal static string StoreRoot(AppSettings settings)
        {
            return String.IsNullOrEmpty(settings.ModelsDirectory) ? ModelPaths.DefaultRoot(AppDataLocation.Root) : settings.ModelsDirectory;
        }

        public override void Build()
        {
            Section("Models folder");
            _folder = new Label { AutoSize = true, MaximumSize = new Size(Host.Px(560), 0), ForeColor = SettingsForm.Ink, AccessibleName = "Models folder path" };
            Add(_folder);
            _change = MakeButton("Change…", delegate { ChangeFolder(); });
            FlowLayoutPanel folderButtons = Flow();
            folderButtons.Controls.Add(_change);
            folderButtons.Controls.Add(MakeButton("Open folder", delegate { Host.OpenFolder(StoreRoot(Host.Current)); }));
            Add(folderButtons);
            Note("Models can be large (0.5 to 2.5 GB). Pick a drive with plenty of space. Changing the folder doesn't move existing models.");

            Section("Installed models");
            _list = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Height = Host.Px(130), AccessibleName = "Installed models", HeaderStyle = ColumnHeaderStyle.Nonclickable };
            _list.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _list.Columns.Add("Name", Host.Px(280));
            _list.Columns.Add("Size", Host.Px(110));
            _list.Columns.Add("Installed", Host.Px(120));
            _list.SelectedIndexChanged += delegate { UpdateButtons(); };
            Add(_list);
            _usage = NoteLabel("");
            Add(_usage);
            _import = MakeButton("Import model file (.gguf)…", delegate { Import(); });
            _delete = MakeButton("Delete", delegate { Delete(); });
            _delete.Enabled = false;
            FlowLayoutPanel actions = Flow();
            actions.Controls.Add(_import);
            actions.Controls.Add(_delete);
            Add(actions);
            Section("Recommended model");
            _recommendation = Note("Murmur checks your PC to choose a model when you start the download.");
            _recommended = MakeButton("Download recommended model", delegate { Download(null); });
            _browse = MakeButton("Download…", delegate { _downloads.Visible = !_downloads.Visible; });
            _browse.AccessibleName = "Browse downloadable models";
            Row(null, _recommended, _browse);
            _progress = new ProgressBar { Width = Host.Px(320), Height = Host.Px(14), Visible = false, Maximum = 1000, AccessibleName = "Model operation progress" };
            Add(_progress);
            _status = Note("");
            _status.Visible = false;
            _cancelButton = MakeButton("Cancel", delegate
            {
                if (_cancel != null) _cancel.Cancel();
                _cancelButton.Enabled = false;
            });
            _use = MakeButton("Use this model", delegate { UseDownloadedModel(); });
            Row(null, _cancelButton, _use);
            _downloads = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Dock = DockStyle.Fill, Visible = false
            };
            Add(_downloads);

            Section("This PC");
            _hardware = new Label { AutoSize = true, MaximumSize = new Size(Host.Px(560), 0), ForeColor = SettingsForm.Ink, Text = "Checking hardware…", AccessibleName = "Hardware summary" };
            Add(_hardware);
            UpdateButtons();
        }

        public override async void Reload()
        {
            if (!_probeStarted) StartProbe();
            if (_busy) return;
            string root = StoreRoot(Host.Current);
            if (!SamePath(root, _folder.Text))
            {
                _list.Items.Clear();
                ShowCatalogue(null);
                UpdateButtons();
            }
            _folder.Text = root;
            if (_activation != null && !SamePath(root, _activation.Root)) _activation = null;
            int version = ++_reloadVersion;
            try
            {
                var snapshot = await Task.Run(delegate
                {
                    var store = new ModelStore(root);
                    IList<InstalledModel> models = store.ListInstalled();
                    long usage = store.GetDiskUsage();
                    ModelCatalog catalog = null;
                    string error = null;
                    try { catalog = store.LoadCatalog(); }
                    catch (Exception failure) { error = "Couldn't read the download catalogue: " + failure.Message; }
                    return new { Models = models, Usage = usage, Catalog = catalog, Error = error };
                });
                if (IsDisposed || version != _reloadVersion) return;
                ShowInstalled(snapshot.Models, snapshot.Usage);
                ShowCatalogue(snapshot.Catalog);
                if (snapshot.Error != null) SetStatus(snapshot.Error, true);
            }
            catch (Exception error)
            {
                if (IsDisposed || version != _reloadVersion) return;
                _list.Items.Clear();
                _usage.Text = "Couldn't read the models folder: " + error.Message;
                ShowCatalogue(null);
            }
            UpdateButtons();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            if (settingsChanged && !_busy) Reload();
        }

        private void ShowInstalled(IList<InstalledModel> models, long bytes)
        {
            string selected = _list.SelectedItems.Count == 0 ? null : (string)_list.SelectedItems[0].Tag;
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                foreach (InstalledModel model in models)
                {
                    if (model.Kind == "runtime") continue;
                    var item = new ListViewItem(new[]
                    {
                        model.DisplayName ?? model.Id, FormatSize(model.SizeBytes),
                        model.InstalledUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)
                    });
                    item.Tag = model.Id;
                    _list.Items.Add(item);
                    item.Selected = String.Equals(selected, model.Id, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally { _list.EndUpdate(); }
            _usage.Text = _list.Items.Count == 0 && bytes == 0 ? "No models installed yet." : "Using " + FormatSize(bytes) + " on disk.";
        }

        private void ShowCatalogue(ModelCatalog catalog)
        {
            _catalog = catalog;
            while (_downloads.Controls.Count != 0) _downloads.Controls[0].Dispose();
            if (catalog == null) return;
            foreach (ModelEntry entry in catalog.Entries)
            {
                if (!IsDownloadable(entry)) continue;
                var row = Flow();
                string text = DownloadLabel(entry);
                var name = new Label
                {
                    Text = text, Width = Host.Px(355), Height = Font.Height * 2 + Host.Px(5),
                    ForeColor = SettingsForm.Ink, TextAlign = ContentAlignment.MiddleLeft
                };
                Button download = MakeButton("Download", delegate { Download(entry); });
                download.AccessibleName = "Download " + entry.DisplayName;
                var license = new LinkLabel
                {
                    Text = "License", AutoSize = true, AccessibleName = "License for " + entry.DisplayName,
                    LinkColor = Theme.Link, ActiveLinkColor = Theme.LinkActive, VisitedLinkColor = Theme.Link,
                    Margin = new Padding(Host.Px(4), Host.Px(7), 0, 0)
                };
                license.LinkClicked += delegate { Host.OpenUrl(entry.LicenseUrl); };
                row.Controls.AddRange(new Control[] { name, download, license });
                _downloads.Controls.Add(row);
            }
        }

        private void UpdateButtons()
        {
            if (_use == null) return;
            _change.Enabled = _import.Enabled = !_busy;
            _delete.Enabled = !_busy && _list.SelectedItems.Count != 0;
            _recommended.Enabled = _browse.Enabled = !_busy && _catalog != null && _downloads.Controls.Count != 0;
            _downloads.Enabled = !_busy;
            _cancelButton.Visible = _busy && _cancel != null;
            _use.Visible = !_busy && _activation != null;
        }

        private async void ChangeFolder()
        {
            string selected;
            using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Choose where Murmur keeps speech models.", ShowNewFolderButton = true, SelectedPath = StoreRoot(Host.Current) })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                selected = dialog.SelectedPath;
            }
            _busy = true;
            UpdateButtons();
            try
            {
                string chosen = await Task.Run(delegate { return new ModelStore(selected).Root; });
                if (!IsDisposed) Host.UpdateSettings(delegate(AppSettings s) { s.ModelsDirectory = chosen; });
            }
            catch (Exception error) { if (!IsDisposed) Host.ShowError("That folder can't hold models: " + error.Message); }
            finally { _busy = false; }
            if (IsDisposed) return;
            UpdateButtons();
            Reload();
        }

        private void Delete()
        {
            if (_list.SelectedItems.Count == 0) return;
            string id = (string)_list.SelectedItems[0].Tag;
            if (!Theme.ShowConfirm(FindForm(), "Delete " + _list.SelectedItems[0].Text + " from disk?", "OK", "Cancel")) return;
            string root = StoreRoot(Host.Current);
            RunOperation("Deleting model…", "Deleted the model.", false, delegate
            {
                new ModelStore(root).DeleteModel(id);
                return null;
            });
        }

        private void Import()
        {
            string source;
            using (OpenFileDialog open = new OpenFileDialog { Filter = "GGUF models (*.gguf)|*.gguf", Title = "Import a speech model" })
            {
                if (open.ShowDialog(FindForm()) != DialogResult.OK) return;
                source = open.FileName;
            }
            string root = StoreRoot(Host.Current);
            RunOperation("Importing model…", "Imported the model.", true, delegate(CancellationToken token)
            {
                int last = -1;
                new ModelStore(root).ImportGguf(source, false, delegate(long done, long total)
                {
                    int permille = Permille(done, total);
                    if (permille == last) return;
                    last = permille;
                    Post(delegate { _progress.Value = permille; });
                }, token);
                return null;
            });
        }

        private async void RunOperation(string starting, string finished, bool cancellable,
            Func<CancellationToken, ModelActivation> work, string cancelled = "Cancelled.")
        {
            if (_busy) return;
            _busy = true;
            _reloadVersion++;
            _activation = null;
            _cancel = cancellable ? new CancellationTokenSource() : null;
            CancellationToken token = _cancel == null ? CancellationToken.None : _cancel.Token;
            _cancelButton.Enabled = true;
            _progress.Value = 0;
            _progress.Visible = cancellable;
            SetStatus(starting, false);
            UpdateButtons();
            try
            {
                _activation = await Task.Run(delegate { using (UpdateBusy.Hold(UpdateBusy.Models)) return work(token); });
                if (!IsDisposed) SetStatus(finished, false);
            }
            catch (OperationCanceledException) { if (!IsDisposed) SetStatus(cancelled, false); }
            catch (Exception error) { if (!IsDisposed) SetStatus(ModelDownloader.Describe(error), true); }
            finally
            {
                if (_cancel != null) { _cancel.Dispose(); _cancel = null; }
                _busy = false;
            }
            if (IsDisposed) return;
            _progress.Visible = false;
            UpdateButtons();
            Reload();
        }

        private void Download(ModelEntry requested)
        {
            ModelCatalog catalog = _catalog;
            if (catalog == null) return;
            AppSettings settings = Host.Current;
            string root = StoreRoot(settings);
            if (requested != null && requested.Kind == DiarizationModelPin.Kind)
            {
                RunOperation("Downloading Nemotron-3 Diarization…", "Speaker labeling model verified and installed.", true,
                    delegate(CancellationToken token)
                    {
                        MeetingDiarization.Download(root, ReportDownload, token);
                        return null;
                    }, "Download cancelled. Start it again to resume.");
                return;
            }
            if (requested != null && requested.Kind == VadModelPin.Kind)
            {
                RunOperation("Downloading Silero VAD…", "Silero VAD v6.2 verified and installed.", true,
                    delegate(CancellationToken token)
                    {
                        new ModelDownloader(new ModelStore(root)).Download(requested, catalog.Version, token);
                        return null;
                    }, "Download cancelled. Start it again to resume.");
                return;
            }
            string modelsDirectory = settings.ModelsDirectory;
            string configuredRuntime = settings.RuntimeDirectory;
            string executable = Host.ExecutablePath;
            string workingDirectory = Host.DataDirectory;
            RunOperation(requested == null ? "Checking which model fits this PC…" : "Checking space for " + requested.DisplayName + "…",
                "Model verified and installed. Select Use this model to set it as your local model.", true,
                delegate(CancellationToken token)
                {
                    return InstallModel(catalog, requested, root, modelsDirectory, configuredRuntime, executable, workingDirectory,
                        delegate(string text) { Post(delegate { _progress.Value = 0; SetStatus(text, false); }); },
                        delegate(string recommendation) { Post(delegate { _recommendation.Text = recommendation; }); },
                        ReportDownload, token);
                }, "Download cancelled. Start it again to resume.");
        }

        // The recommended download (requested == null) or a chosen one, on the caller's background
        // thread: hardware check, then a private verified runtime when none exists, then the model.
        // Every file is verified before it is published. The setup wizard uses this too.
        internal static ModelActivation InstallModel(ModelCatalog catalog, ModelEntry requested, string root,
            string modelsDirectory, string configuredRuntime, string executable, string workingDirectory,
            Action<string> status, Action<string> recommended, Action<ModelDownloadProgress> progress, CancellationToken token)
        {
            ModelEntry entry = requested;
            string reason = null;
            if (entry == null)
            {
                LocalHardwareFacts facts = HardwareFactsMapping.ProbeChild(executable, workingDirectory);
                token.ThrowIfCancellationRequested();
                entry = Recommend(catalog, facts, WindowsHardware.Memory(), out reason);
                if (entry == null)
                    throw new InvalidOperationException(reason + " You can choose a model from Download…");
            }

            ModelEntry chosen = entry;
            if (requested == null && recommended != null)
                recommended(DownloadLabel(chosen).Replace(Environment.NewLine, " · ") + Environment.NewLine + reason);
            var downloader = new ModelDownloader(new ModelStore(root));
            token.ThrowIfCancellationRequested();
            string resolved = LocalRuntime.Resolve(configuredRuntime, root);
            string runtimeOverride = null;
            if (!HasVerifiedRuntime(resolved))
            {
                string destination = LocalRuntime.InstallFolder(modelsDirectory,
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                string fullPath, error;
                if (!RuntimeSecurity.TryNormalizeLocalPath(destination, out fullPath, out error))
                    throw new IOException("Can't install the speech runtime. " + error);

                ModelCatalog embedded = EmbeddedModelCatalog.Create();
                ModelEntry runtime = embedded.Entries.First(item => item.Id == EmbeddedModelCatalog.RuntimeId);
                bool sharesDrive = SamePath(Path.GetPathRoot(root), Path.GetPathRoot(fullPath));
                downloader.CheckSpace(chosen, sharesDrive ? runtime.SizeBytes + RuntimeArchive.MaxExtractedBytes : 0);
                status("Preparing the speech runtime (" + FormatSize(runtime.SizeBytes) + ")…");
                string installed = RuntimeInstaller.Install(fullPath, runtime, embedded.Version,
                    RuntimeSecurity.PinnedReleaseTarballSha256, VerifyRuntime, progress, token);
                if (!SamePath(LocalRuntime.Resolve(configuredRuntime, root), installed)) runtimeOverride = fullPath;
            }
            else downloader.CheckSpace(chosen, 0);

            status("Downloading or verifying " + chosen.DisplayName + "…");
            downloader.Progress += progress;
            InstalledModel model = downloader.Download(chosen, catalog.Version, token);
            return new ModelActivation { Id = model.Id, Root = root, ConfiguredRuntime = configuredRuntime, RuntimeOverride = runtimeOverride };
        }

        private void UseDownloadedModel()
        {
            ModelActivation selected = _activation;
            if (selected == null) return;
            bool saved = Host.UpdateSettings(delegate(AppSettings s)
            {
                if (!SamePath(StoreRoot(s), selected.Root) || !SamePath(s.RuntimeDirectory, selected.ConfiguredRuntime))
                    throw new InvalidOperationException("The models or runtime folder changed. Select the model again using the current folders.");
                s.LocalModelId = selected.Id;
                s.LocalModelMode = LocalModelMode.Specific;
                if (selected.RuntimeOverride != null) s.RuntimeDirectory = selected.RuntimeOverride;
            });
            if (!saved) return;
            _activation = null;
            SetStatus("Using " + selected.Id + " for local transcription.", false);
            UpdateButtons();
        }

        // A runtime other users can write is refused by the worker, so it does not count: the
        // recommended download then installs a private copy and selects it.
        internal static bool HasVerifiedRuntime(string directory)
        {
            return directory != null && RuntimeFailure(directory) == null;
        }

        private static void VerifyRuntime(string directory)
        {
            string failure = RuntimeFailure(directory);
            if (failure != null) throw new InvalidDataException(failure);
        }

        internal static string RuntimeFailure(string directory)
        {
            VerifiedRuntimeLock verified;
            string failure = RuntimeSecurity.VerifyAndLock(directory, out verified);
            if (verified == null) return failure;
            using (verified) return RuntimeSecurity.CheckDirectoryAcl(verified.Directory);
        }

        internal static string DescribeProgress(ModelDownloadProgress progress)
        {
            string speed = progress.BytesPerSecond > 0 ? " · " + FormatSize((long)progress.BytesPerSecond) + "/s" : "";
            return progress.Bytes >= progress.TotalBytes
                ? (progress.ModelId == EmbeddedModelCatalog.RuntimeId ? "Verifying or installing the speech runtime…" : "Verifying the model…")
                : (progress.ModelId == EmbeddedModelCatalog.RuntimeId ? "Speech runtime" : "Model")
                    + " · " + FormatSize(progress.Bytes) + " of " + FormatSize(progress.TotalBytes) + speed;
        }

        private void ReportDownload(ModelDownloadProgress progress)
        {
            string action = DescribeProgress(progress);
            Post(delegate
            {
                _progress.Value = Permille(progress.Bytes, progress.TotalBytes);
                SetStatus(action, false);
            });
        }

        private void SetStatus(string message, bool error)
        {
            _status.ForeColor = error ? SettingsForm.ErrorRed : SettingsForm.Muted;
            _status.Text = message;
            _status.Visible = true;
        }

        internal static int Permille(long done, long total)
        {
            return total <= 0 ? 0 : (int)Math.Min(1000, done * 1000 / total);
        }

        private static bool SamePath(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        internal static string DownloadLabel(ModelEntry model)
        {
            return model.DisplayName + Environment.NewLine + FormatSize(model.SizeBytes) + " · " + model.License;
        }

        private static bool IsDownloadable(ModelEntry entry)
        {
            return entry.Kind != "runtime" && !entry.Placeholder && entry.Files.Length == 1
                && String.Equals(entry.Files[0].FileName, entry.Id + ".gguf", StringComparison.OrdinalIgnoreCase);
        }

        internal static ModelEntry Recommend(ModelCatalog catalog, LocalHardwareFacts facts, RamProfile ram, out string reason)
        {
            var profile = new HardwareProfile { Ram = ram };
            long vram = facts.Known && facts.VulkanUsable ? Math.Max(0, facts.FreeVramMiB) : 0;
            if (vram >= LocalModelResolver.MinSmallVramMiB)
            {
                profile.Backends.VulkanUsable = true;
                profile.Gpus.Add(new GpuProfile
                {
                    Name = "Vulkan GPU", VulkanUsable = true, FreeVideoMiB = vram,
                    // The hardware facts already apply the dedicated VRAM reserve.
                    DedicatedVideoMiB = vram + (vram + 8) / 9
                });
            }
            bool lowMemory = ram.TotalMiB > 0 && ram.TotalMiB < 8192;
            ModelRecommendationMetadata nano = EmbeddedModelCatalog.Create().Entries
                .Select(entry => entry.Recommendation).First(meta => meta != null && meta.Tier == "balanced");
            var candidates = new List<ModelCandidate>();
            var entries = new Dictionary<string, ModelEntry>(StringComparer.Ordinal);
            foreach (ModelEntry entry in catalog.Entries)
            {
                ModelRecommendationMetadata meta = entry.Recommendation;
                if (!IsDownloadable(entry) || entry.Kind == DiarizationModelPin.Kind || entry.Kind == VadModelPin.Kind || meta == null) continue;
                entries.Add(entry.Id, entry);
                if (meta.Tier == "quality" && vram >= LocalModelResolver.Min2BVramMiB)
                    candidates.Add(Candidate(entry, SpeechBackend.Vulkan));
                if (meta.Tier == "balanced" && !lowMemory)
                {
                    candidates.Add(Candidate(entry, SpeechBackend.Cpu));
                    if (profile.Backends.VulkanUsable) candidates.Add(Candidate(entry, SpeechBackend.Vulkan));
                }
                if (meta.Tier == "low-memory") candidates.Add(Candidate(entry, SpeechBackend.Cpu, nano));
            }
            RecommendationResult ranked = ModelRecommender.Rank(profile, candidates);
            foreach (string tier in new[] { "quality", "balanced", "low-memory" })
            {
                ModelRecommendation best = ranked.Ranked.FirstOrDefault(item => entries[item.ModelId].Recommendation.Tier == tier);
                if (best == null) continue;
                if (tier == "quality") reason = "Vulkan has at least 4 GB of VRAM budget for the highest-accuracy model.";
                else if (tier == "low-memory") reason = "Smaller Nano model to fit the available system memory.";
                else if (best.Backend == SpeechBackend.Vulkan) reason = "Fast Nano model for the available Vulkan memory.";
                else reason = "Fast Nano model for CPU transcription.";
                return entries[best.ModelId];
            }
            reason = "No catalogue recommendation fits the hardware and currently available RAM.";
            return null;
        }

        private static ModelCandidate Candidate(ModelEntry entry, SpeechBackend backend, ModelRecommendationMetadata estimate = null)
        {
            ModelRecommendationMetadata meta = entry.Recommendation;
            bool vulkan = backend == SpeechBackend.Vulkan;
            ModelRecommendationMetadata anchors = estimate ?? meta;
            var candidate = new ModelCandidate
            {
                ModelId = entry.Id, Backend = backend, AccuracyScore = 1 - (meta.CleanWordErrorRate ?? anchors.CleanWordErrorRate ?? 1),
                RamMb = vulkan ? meta.VulkanRamMiB : meta.CpuRamMiB,
                VramMb = vulkan ? meta.VulkanVramMiB : 0,
                SizeMb = (entry.SizeBytes + (1L << 20) - 1) >> 20
            };
            // Use the Nano Q8 measurements as ranking estimates for the unmeasured Nano Q4.
            int? timing = vulkan ? meta.WarmVulkan10SecondsMs : meta.WarmCpu10SecondsMs ?? anchors.WarmCpu10SecondsMs;
            if (timing.HasValue) candidate.RtfAnchors[vulkan ? RtfClass.VulkanDiscrete : RtfClass.Cpu] = timing.Value / 10000.0;
            return candidate;
        }

        private void StartProbe()
        {
            _probeStarted = true;
            Thread worker = new Thread(delegate()
            {
                string summary;
                try { summary = ProbeInChild(Host.ExecutablePath); }
                catch (Exception error) { summary = "Couldn't check this PC's hardware: " + error.Message; }
                Post(delegate { if (!IsDisposed) _hardware.Text = summary; });
            });
            worker.IsBackground = true;
            worker.Name = "Murmur hardware probe";
            worker.Start();
        }

        // The probe loads WMI and GPU driver libraries (about 50 MB that never unload), so it runs
        // in a short-lived child: Murmur.exe --hardware-summary.
        private static string ProbeInChild(string executable)
        {
            ProcessStartInfo info = new ProcessStartInfo(executable, StartupArguments.HardwareSummarySwitch);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.StandardOutputEncoding = new UTF8Encoding(false);
            using (Process child = Process.Start(info))
            {
                System.Threading.Tasks.Task<string> output = child.StandardOutput.ReadToEndAsync();
                if (!child.WaitForExit(30000))
                {
                    try { child.Kill(); } catch (Exception) { }
                    throw new TimeoutException("the check took too long.");
                }
                if (child.ExitCode != 0 || !output.Wait(2000) || output.Result.Trim().Length == 0)
                    throw new InvalidOperationException("the check didn't finish.");
                return output.Result.Trim();
            }
        }

        internal static string Describe(HardwareProfile profile)
        {
            StringBuilder text = new StringBuilder();
            CpuProfile cpu = profile.Cpu;
            if (cpu != null)
            {
                text.Append("Processor: ").Append(String.IsNullOrEmpty(cpu.Name) ? "Unknown" : cpu.Name.Trim());
                if (cpu.PhysicalCores > 0) text.Append(" (").Append(cpu.PhysicalCores).Append(" cores, ").Append(cpu.LogicalProcessors).Append(" threads)");
                if (cpu.Avx2) text.Append(", AVX2");
                text.AppendLine();
            }
            if (profile.Ram != null && profile.Ram.TotalMiB > 0)
                text.Append("Memory: ").Append(Gb(profile.Ram.TotalMiB)).Append(" (").Append(Gb(profile.Ram.AvailableMiB)).AppendLine(" free)");
            if (profile.Gpus.Count == 0) text.AppendLine("Graphics: none found");
            foreach (GpuProfile gpu in profile.Gpus)
            {
                text.Append("Graphics: ").Append(gpu.Name);
                if (gpu.DedicatedVideoMiB > 0) text.Append(", ").Append(Gb(gpu.DedicatedVideoMiB)).Append(" video memory");
                List<string> apis = new List<string>();
                if (gpu.VulkanUsable) apis.Add("Vulkan");
                if (gpu.CudaUsable) apis.Add("CUDA");
                if (apis.Count > 0) text.Append(" (").Append(String.Join(", ", apis.ToArray())).Append(')');
                text.AppendLine();
            }
            text.Append("NPU: ").Append(profile.Npu != null && profile.Npu.Present ? (profile.Npu.Name ?? "present") : "none");
            return text.ToString();
        }

        private static string Gb(long mib)
        {
            return (mib / 1024.0).ToString(mib >= 10240 ? "0" : "0.0", CultureInfo.CurrentCulture) + " GB";
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.00", CultureInfo.CurrentCulture) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0", CultureInfo.CurrentCulture) + " MB";
            return Math.Max(0, bytes / 1024).ToString(CultureInfo.CurrentCulture) + " KB";
        }

        private void Post(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _cancel != null) _cancel.Cancel();
            base.Dispose(disposing);
        }
    }
}
