using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Hardware;
using Murmur.App.Models;

namespace Murmur.App.Settings
{
    // Model store management and a hardware summary. Imports and the hardware probe run on
    // background threads; nothing here loads a model.
    internal sealed class ModelsPane : SettingsPane
    {
        private Label _folder, _usage, _status, _hardware;
        private ListView _list;
        private Button _delete, _import, _change;
        private ProgressBar _progress;
        private bool _busy, _probeStarted;
        private CancellationTokenSource _cancel;

        public ModelsPane(SettingsForm host) : base(host) { }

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
            _list.Columns.Add("Name", Host.Px(300));
            _list.Columns.Add("Size", Host.Px(90), HorizontalAlignment.Right);
            _list.Columns.Add("Installed", Host.Px(120));
            _list.SelectedIndexChanged += delegate { _delete.Enabled = !_busy && _list.SelectedItems.Count > 0; };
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
            _progress = new ProgressBar { Width = Host.Px(320), Height = Host.Px(14), Visible = false, Maximum = 1000, AccessibleName = "Import progress" };
            Add(_progress);
            _status = ErrorLabel();

            Section("Recommended model");
            Button download = MakeButton("Download recommended model", delegate { });
            download.Enabled = false;
            Add(download);
            Note("Available after the engine update.");

            Section("This PC");
            _hardware = new Label { AutoSize = true, MaximumSize = new Size(Host.Px(560), 0), ForeColor = SettingsForm.Ink, Text = "Checking hardware…", AccessibleName = "Hardware summary" };
            Add(_hardware);
        }

        public override void Reload()
        {
            _folder.Text = StoreRoot(Host.Current);
            RefreshList();
            if (!_probeStarted) StartProbe();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            if (settingsChanged && !_busy) Reload();
        }

        private ModelStore Store()
        {
            return new ModelStore(StoreRoot(Host.Current));
        }

        private void RefreshList()
        {
            _list.Items.Clear();
            try
            {
                ModelStore store = Store();
                foreach (InstalledModel model in store.ListInstalled())
                {
                    ListViewItem item = new ListViewItem(new string[] { model.DisplayName ?? model.Id, FormatSize(model.SizeBytes), model.InstalledUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture) });
                    item.Tag = model.Id;
                    _list.Items.Add(item);
                }
                _usage.Text = _list.Items.Count == 0 ? "No models installed yet." : "Using " + FormatSize(store.GetDiskUsage()) + " on disk.";
            }
            catch (Exception error) { _usage.Text = "Couldn't read the models folder: " + error.Message; }
            _delete.Enabled = !_busy && _list.SelectedItems.Count > 0;
        }

        private void ChangeFolder()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "Choose where Murmur keeps speech models.", ShowNewFolderButton = true, SelectedPath = StoreRoot(Host.Current) })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                string path;
                try
                {
                    path = new ModelStore(dialog.SelectedPath).Root; // validates: normal path, no reparse points
                }
                catch (Exception error) { Host.ShowError("That folder can't hold models: " + error.Message); return; }
                string chosen = path;
                Host.UpdateSettings(delegate(AppSettings s) { s.ModelsDirectory = chosen; });
                Reload();
            }
        }

        private void Delete()
        {
            if (_list.SelectedItems.Count == 0) return;
            string id = (string)_list.SelectedItems[0].Tag;
            if (MessageBox.Show(FindForm(), "Delete " + _list.SelectedItems[0].Text + " from disk?", SettingsProgram.WindowTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            try { Store().DeleteModel(id); }
            catch (Exception error) { Host.ShowError("Couldn't delete the model: " + error.Message); }
            RefreshList();
        }

        private void Import()
        {
            if (_busy)
            {
                if (_cancel != null) _cancel.Cancel();
                return;
            }
            string source;
            using (OpenFileDialog open = new OpenFileDialog { Filter = "GGUF models (*.gguf)|*.gguf", Title = "Import a speech model" })
            {
                if (open.ShowDialog(FindForm()) != DialogResult.OK) return;
                source = open.FileName;
            }
            ModelStore store;
            try { store = Store(); }
            catch (Exception error) { Host.ShowError("The models folder can't be used: " + error.Message); return; }
            _busy = true;
            _cancel = new CancellationTokenSource();
            CancellationToken token = _cancel.Token;
            _import.Text = "Cancel import";
            _change.Enabled = false;
            _delete.Enabled = false;
            _progress.Value = 0;
            _progress.Visible = true;
            _status.Visible = false;
            int lastPermille = -1;
            Thread worker = new Thread(delegate()
            {
                string failure = null;
                try
                {
                    store.ImportGguf(source, false, delegate(long done, long total)
                    {
                        int permille = total <= 0 ? 0 : (int)Math.Min(1000, done * 1000 / total);
                        if (permille == Interlocked.Exchange(ref lastPermille, permille)) return;
                        Post(delegate { if (!IsDisposed) _progress.Value = permille; });
                    }, token);
                }
                catch (OperationCanceledException) { failure = "Import cancelled."; }
                catch (Exception error) { failure = "Couldn't import the model: " + error.Message; }
                Post(delegate { FinishImport(failure); });
            });
            worker.IsBackground = true;
            worker.Name = "Murmur model import";
            worker.Start();
        }

        private void FinishImport(string failure)
        {
            if (IsDisposed) return;
            _busy = false;
            if (_cancel != null) { _cancel.Dispose(); _cancel = null; }
            _import.Text = "Import model file (.gguf)…";
            _change.Enabled = true;
            _progress.Visible = false;
            _status.Text = failure ?? "";
            _status.Visible = failure != null;
            if (failure == null) Host.ShowSaved();
            RefreshList();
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
