using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Models;
using Murmur.App.Settings;
using Murmur.App.Update;

namespace Murmur.App.SettingsUi
{
    // What most people never need: speech models, the engine, backups, problems and the version.
    internal sealed class AdvancedPage : Page
    {
        private const string Downloads = "download-models";
        // Tests: no child process of the test program and no real model.
        internal static Func<string, string> Hardware = ModelInstall.ProbeInChild;
        internal static Func<LocalEngineConfig, string, LocalOutcome> SelfTest = delegate(LocalEngineConfig config, string dataDirectory)
        {
            return LocalTranscriber.SelfTest(config, HardwareFactsMapping.ProbeChild(config.WorkerPath, dataDirectory));
        };

        private readonly ComboBox mode, model = new ComboBox { Width = 330 }, backend;
        private readonly TextBlock inUse;
        private readonly FrameworkElement modelRow;
        private readonly WrapPanel folderButtons;
        private readonly ListPanel installed;
        private readonly TextBlock usage = Make.Live(), advice = Make.Text(UiText.Say("models.advice"), "Mut", 13);
        private readonly Button import, delete, recommended, all, use, test;
        private readonly StackPanel catalogue = new StackPanel();
        private readonly WorkView work;
        private readonly TextBlock runtimeProblem = Make.Live("Err"), hardware = Make.Live(), testResult = Make.Live(), updateNote;
        private readonly StackPanel hardwareLine;
        private readonly Spinner hardwareBusy = new Spinner(16);
        private readonly NumberBox backupDays;
        private readonly ListPanel problems;
        private readonly Button copyProblems, clearProblems;
        private readonly List<string> modelIds = new List<string>();
        private List<LocalModelInfo> usable = new List<LocalModelInfo>();
        private ModelCatalog catalog;
        private bool asked, testing, wasBusy;
        private string shownRoot;
        private int look;

        internal AdvancedPage(SettingsWindow host) : base(host)
        {
            Group("Speech models", "models");
            mode = Choice("model-choice", delegate(AppSettings s) { return s.LocalModelMode.ToString(); }, delegate(AppSettings s, string value) { s.LocalModelMode = Read<LocalModelMode>(value); });
            mode.SelectionChanged += delegate { if (!Loading) ShowModelChoice(); };
            inUse = Below(mode, "Mut");
            modelRow = Row("specific-model", model);
            model.SelectionChanged += delegate
            {
                if (Loading || model.SelectedIndex < 0) return;
                string id = modelIds[model.SelectedIndex];
                Host.Save(delegate(AppSettings s) { s.LocalModelId = id; s.LocalModelMode = LocalModelMode.Specific; });
                ShowModelChoice();
            };
            recommended = Make.Button(UiText.Say("models.recommended"), delegate { Download(null); }, "Primary");
            all = Make.Button(UiText.Say("models.showAll"), delegate { ShowCatalogue(catalogue.Visibility != Visibility.Visible); });
            use = Make.Button(UiText.Say("models.use"), UseDownloaded, "Primary");
            WrapPanel get = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            get.Children.Add(recommended.At(0, 0, 8, 0));
            get.Children.Add(all);
            Row(Downloads, get, true);
            Inside(advice);
            work = new WorkView(Host.Work, Downloads);
            StackPanel more = new StackPanel();
            more.Children.Add(work);
            use.HorizontalAlignment = HorizontalAlignment.Left;
            more.Children.Add(use.At(0, 10, 0, 0));
            Make.Visible(catalogue, false);
            more.Children.Add(catalogue.At(0, 6, 0, 0));
            Inside(more);
            installed = new ListPanel(UiText.Of("installed-models").Label, delegate(object m) { return ListPanel.Row(NameOf(m), Detail(m)); }, delegate(object m) { return NameOf(m) + ", " + Detail(m); }, 190);
            installed.Remove = Delete;
            installed.Chosen += ShowModelButtons;
            import = installed.Button(UiText.Say("models.import"), Import, 0);
            delete = installed.Button(UiText.Say("models.delete"), Delete, 0);
            StackPanel both = new StackPanel();
            both.Children.Add(installed.At(0, 0, 0, 0));
            both.Children.Add(usage.At(0, 10, 0, 0));
            Row("installed-models", both, true);
            folderButtons = Folder("models-folder", delegate { return ModelInstall.StoreRoot(Store.Current); }, ChangeModelsFolder, null);

            Group("Engine and hardware", "engine");
            backend = Choice("hardware-choice", delegate(AppSettings s) { return s.LocalBackend.ToString(); }, delegate(AppSettings s, string value) { s.LocalBackend = Read<LocalBackendMode>(value); });
            backend.SelectionChanged += delegate { if (!Loading) ShowModelChoice(); };
            Choice("engine-style", delegate(AppSettings s) { return s.LocalStyle.ToString(); }, delegate(AppSettings s, string value) { s.LocalStyle = Read<LocalStyleMode>(value); }, 300);
            Switch("mic-cleanup", delegate(AppSettings s) { return s.AdaptiveMicDsp; }, delegate(AppSettings s, bool on) { s.AdaptiveMicDsp = on; });
            Number("engine-sleep-minutes", 1, 240, 1, delegate(AppSettings s) { return s.LocalIdleMinutes; }, delegate(AppSettings s, int value) { s.LocalIdleMinutes = value; });
            test = Make.Button(UiText.Say("engine.test"), RunTest);
            Row("test-local-engine", test);
            Inside(testResult);
            Make.Visible(testResult, false);
            hardwareLine = Make.Line(hardwareBusy, hardware);
            hardware.TextWrapping = TextWrapping.Wrap;
            Row("hardware-summary", hardwareLine, true);
            Folder("runtime-folder", RuntimeText, ChangeRuntime, delegate { Host.Save(delegate(AppSettings s) { s.RuntimeDirectory = null; }); });
            Inside(runtimeProblem);

            Group("Backup recordings", "backups");
            Choice("backup-recordings", delegate(AppSettings s) { return s.TakeBackupPolicy.ToString(); }, delegate(AppSettings s, string value) { s.TakeBackupPolicy = Read<TakeBackupPolicy>(value); }, 300)
                .SelectionChanged += delegate { if (!Loading) ShowBackups(); };
            backupDays = Number("backup-days", 1, 30, 1, delegate(AppSettings s) { return s.TakeBackupRetentionDays; }, delegate(AppSettings s, int value) { s.TakeBackupRetentionDays = value; });
            Action("recover-backups", UiText.Say("backups.recover"), delegate { if (!SettingsIpc.Post(SettingsIpc.OpenBackupRecovery, IntPtr.Zero)) Host.OpenFolder(EngineSetup.BackupRoot(Store.DataDirectory)); });

            Group("Troubleshooting", "problems");
            problems = new ListPanel(UiText.Of("recent-problems").Label, delegate(object p) { return DrawProblem((Problem)p); }, delegate(object p) { return When((Problem)p) + ", " + ((Problem)p).Text; }, 200);
            copyProblems = problems.Button(UiText.Say("history.copy"), delegate { Host.Copy(ProblemsText(ProblemLog.Read(ProblemsPath))); }, 0);
            clearProblems = problems.Button(UiText.Say("problems.clear"), delegate
            {
                if (ProblemLog.Clear(ProblemsPath)) Host.Saved(UiText.Say("problems.cleared")); else Host.Alert(UiText.Say("problems.notCleared"), UiText.Say("problems.inUse"));
                ShowProblems();
            }, 0);
            Row("recent-problems", problems, true);
            Action("open-logs-folder", UiText.Say("folder.open"), delegate { Host.OpenFolder(Store.DataDirectory); });
            Action("run-setup-again", UiText.Say("setup.run"), delegate { Host.StartMurmur(StartupArguments.SetupSwitch); });

            Group("Updates and about", "about");
            Switch("auto-check-updates", delegate { return UpdateState.Load(UpdateIni).AutoCheck; }, delegate(bool on)
            {
                if (UpdateState.Change(UpdateIni, delegate(UpdateState state) { state.AutoCheck = on; })) Host.Saved();
                else { Host.Alert("That was not saved", UiText.Say("about.notSaved")); Reload(); }
            });
            Button now = null;
            now = Action("update-now", UiText.Say("about.update"), delegate
            {
                bool sent = SettingsIpc.Post(SettingsIpc.UpdateNow, IntPtr.Zero);
                Tell(updateNote, UiText.Say(sent ? "about.updateSent" : "about.notRunning"), sent ? "Mut" : "Warn");
            });
            updateNote = Below(now, "Mut");
            StackPanel about = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            about.Children.Add(Make.Text(UiText.Say("about.version", "version", AppInfo.Version())));
            about.Children.Add(Make.Text(UiText.Say("about.licences"), "Mut", 13).At(0, 6, 0, 0));
            Button help = Make.Button(UiText.Say("about.help"), delegate { Host.OpenUrl(AppInfo.RepositoryUrl + "#readme"); });
            help.HorizontalAlignment = HorizontalAlignment.Left;
            about.Children.Add(help.At(0, 12, 0, 0));
            Row("about-and-licences", about, true);

            Host.Work.Changed += WorkChanged;
            installed.Loading(UiText.Say("models.looking"));
            ShowModelButtons();
        }

        internal ListPanel Installed { get { return installed; } }
        internal ListPanel Problems { get { return problems; } }
        internal string TestText { get { return testResult.Visibility == Visibility.Visible ? testResult.Text : null; } }

        internal override void Reload()
        {
            base.Reload();
            ShowBackups();
            ShowProblems();
            LookAtModels();
            if (asked) return;
            asked = true;
            string found = null;
            Make.Say(hardware, UiText.Say("engine.checking"));
            Later(delegate { found = Hardware(Store.ExecutablePath); }, delegate(Exception error)
            {
                Make.Visible(hardwareBusy, false);
                hardware.Margin = new Thickness(0);
                Make.Say(hardware, error == null ? found : UiText.Say("engine.notChecked", "why", error.Message), error == null ? "Ink" : "Warn");
            });
        }

        internal override void Closed() { Host.Work.Changed -= WorkChanged; work.Leave(); }

        // Models.

        private static string NameOf(object model) { return ((InstalledModel)model).DisplayName ?? ((InstalledModel)model).Id; }

        private static string Detail(object model)
        {
            InstalledModel m = (InstalledModel)model;
            return ModelInstall.FormatSize(m.SizeBytes) + "  \u00B7  " + UiText.Say("models.installedOn", "day", m.InstalledUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));
        }

        // The folder may be on a slow drive, so it is read on another thread.
        private void LookAtModels()
        {
            int mine = ++look;
            AppSettings s = Store.Current;
            string root = ModelInstall.StoreRoot(s), problem = null, runtime = null;
            if (!ModelInstall.SamePath(root, shownRoot)) { installed.Loading(UiText.Say("models.looking")); catalog = null; ShowModelButtons(); }
            shownRoot = root;
            if (Host.Work.Ready != null && !ModelInstall.SamePath(root, Host.Work.Ready.Root)) Host.Work.Used(null);
            List<InstalledModel> models = new List<InstalledModel>();
            List<LocalModelInfo> scanned = null;
            ModelCatalog found = null;
            long bytes = 0;
            Later(delegate
            {
                ModelStore store = new ModelStore(root);
                foreach (InstalledModel m in store.ListInstalled()) if (m.Kind != "runtime") models.Add(m);
                bytes = store.GetDiskUsage();
                scanned = new List<LocalModelInfo>(LocalModels.Scan(root));
                string folder = LocalRuntime.Resolve(s.RuntimeDirectory, root);
                runtime = folder == null ? UiText.Say("engine.missing") : RuntimeSecurity.CheckDirectoryAcl(folder) == null ? null : UiText.Say("engine.openToOthers");
                try { found = store.LoadCatalog(); } catch (Exception error) { problem = UiText.Say("models.noCatalogue", "why", error.Message); }
            }, delegate(Exception error)
            {
                if (mine != look) return;
                catalog = found;
                usable = scanned ?? new List<LocalModelInfo>();
                installed.Fill(models, error == null ? UiText.Say("models.none") : UiText.Say("models.unreadable", "why", error.Message));
                Tell(usage, bytes > 0 ? UiText.Say("models.usage", "size", ModelInstall.FormatSize(bytes)) : null, "Mut");
                advice.Text = problem ?? (advice.Text.Length == 0 ? UiText.Say("models.advice") : advice.Text);
                Tell(runtimeProblem, runtime, "Err");
                ShowModelChoice();
                if (catalogue.Visibility == Visibility.Visible) ShowCatalogue(true);
                ShowModelButtons();
            });
        }

        // Which model would be used now. The graphics card is not asked for that: it takes seconds.
        private void ShowModelChoice()
        {
            AppSettings s = Store.Current;
            Loading = true;
            modelIds.Clear();
            model.Items.Clear();
            int at = -1;
            foreach (LocalModelInfo m in usable)
            {
                if (String.Equals(m.Id, s.LocalModelId, StringComparison.OrdinalIgnoreCase)) at = modelIds.Count;
                modelIds.Add(m.Id);
                model.Items.Add(LocalModels.Describe(m));
            }
            if (!String.IsNullOrEmpty(s.LocalModelId) && at < 0)
            {
                at = modelIds.Count;
                modelIds.Add(s.LocalModelId);
                model.Items.Add(UiText.Say("models.notFound", "model", s.LocalModelId));
            }
            model.SelectedIndex = at;
            Loading = false;
            Make.Visible(modelRow, s.LocalModelMode == LocalModelMode.Specific);
            ulong total, free;
            LocalMemory.TryGetSystem(out total, out free);
            LocalPlan plan = usable.Count == 0 ? null : LocalModelResolver.Resolve(usable, s.LocalModelId, EngineSetup.ForcedBackend(s), LocalHardwareFacts.Unknown(), null, EngineSetup.ToLocalModelPreset(s.LocalModelMode), free, total);
            Tell(inUse, EngineSetup.DescribeResolved(plan), "Mut");
            // The new model is the chosen one already, so there is nothing left to press. Only then: in the other
            // modes the tray also looks at the graphics card and may take another model.
            ModelInstall.ModelActivation ready = Host.Work.Ready;
            if (s.LocalModelMode == LocalModelMode.Specific && plan != null && plan.Model != null && ready != null && ready.RuntimeOverride == null && String.Equals(plan.Model.Id, ready.Id, StringComparison.OrdinalIgnoreCase))
                Host.Work.Used(UiText.Say("models.installedInUse", "model", ready.Id));
        }

        private void ShowCatalogue(bool show)
        {
            Make.Visible(catalogue, show);
            all.Content = UiText.Say(show ? "models.hideAll" : "models.showAll");
            catalogue.Children.Clear();
            if (!show || catalog == null) return;
            foreach (ModelEntry each in catalog.Entries)
            {
                if (!ModelInstall.IsDownloadable(each)) continue;
                ModelEntry entry = each;
                bool here = false;
                foreach (InstalledModel m in installed.List.Items) here |= m.Id == entry.Id;
                string verb = UiText.Say(here ? "models.downloadAgain" : "models.download");
                Button get = Make.Button(verb, delegate { Download(entry); });
                get.Named(verb + ", " + entry.DisplayName);
                get.IsEnabled = !Host.Work.Busy;
                Button licence = Make.Button(UiText.Say("models.licence"), delegate { Host.OpenUrl(entry.LicenseUrl); }, "Quiet");
                licence.Named(UiText.Say("models.licence") + ", " + entry.DisplayName);
                string about = entry.Kind == DiarizationModelPin.Kind ? "models.forSpeakers" : entry.Kind == VadModelPin.Kind ? "models.forSilence" : null;
                string detail = ModelInstall.FormatSize(entry.SizeBytes) + "  \u00B7  " + entry.License + (about == null ? "" : "  \u00B7  " + UiText.Say(about));
                if (here) detail += "  \u00B7  " + UiText.Say("models.alreadyHere");
                FrameworkElement row = ListPanel.Row(entry.DisplayName, detail, Make.Line(licence, get));
                catalogue.Children.Add(new Border { Child = row, Padding = new Thickness(0, 8, 0, 8), BorderThickness = new Thickness(0, 1, 0, 0) }.Colour(Border.BorderBrushProperty, "Line"));
            }
        }

        private void ShowModelButtons()
        {
            bool idle = !Host.Work.Busy;
            import.IsEnabled = idle;
            delete.IsEnabled = idle && installed.Selected != null;
            recommended.IsEnabled = idle && catalog != null;
            all.IsEnabled = catalog != null;
            catalogue.IsEnabled = idle;
            ((UIElement)folderButtons.Children[0]).IsEnabled = idle;
            Make.Visible(use, idle && Host.Work.Ready != null);
        }

        private void WorkChanged()
        {
            bool busy = Host.Work.Busy;
            if (busy == wasBusy && Host.Work.Ready == null) return;
            if (wasBusy && !busy) LookAtModels();
            wasBusy = busy;
            ShowModelButtons();
        }

        private void ChangeModelsFolder()
        {
            string picked = Host.PickFolder(UiText.Say("models.chooseFolder"), ModelInstall.StoreRoot(Store.Current), true), root = null;
            if (picked == null) return;
            Later(delegate { root = new ModelStore(picked).Root; }, delegate(Exception error)
            {
                if (error != null) Host.Alert(UiText.Say("folder.notUsed"), UiText.Say("models.badFolder", "why", error.Message));
                else if (Host.Save(delegate(AppSettings s) { s.ModelsDirectory = root; })) Reload();
            });
        }

        private void Delete()
        {
            InstalledModel chosen = (InstalledModel)installed.Selected;
            if (chosen == null || Host.Work.Busy) return;
            string root = ModelInstall.StoreRoot(Store.Current);
            Host.Confirm(UiText.Say("models.deleteTitle", "model", NameOf(chosen)), UiText.Say(installed.List.Items.Count == 1 ? "models.deleteLast" : "models.deleteText", "size", ModelInstall.FormatSize(chosen.SizeBytes)), UiText.Say("models.delete"), "Cancel", delegate
            {
                Host.Work.Run(Downloads, UiText.Say("models.deleting"), UiText.Say("models.deleted"), false, delegate { new ModelStore(root).DeleteModel(chosen.Id); return null; }, null);
            });
        }

        private void Import()
        {
            string file = Host.PickFile(UiText.Say("models.importTitle"), "GGUF models (*.gguf)|*.gguf");
            if (file == null) return;
            string root = ModelInstall.StoreRoot(Store.Current), text = UiText.Say("models.importing", "file", Path.GetFileName(file));
            Host.Work.Run(Downloads, text, UiText.Say("models.imported"), true, delegate(CancellationToken token)
            {
                int last = -1;
                new ModelStore(root).ImportGguf(file, false, delegate(long done, long total)
                {
                    int part = ModelInstall.Permille(done, total);
                    if (part == last) return;
                    last = part;
                    Host.Work.Report(text, part);
                }, token);
                return null;
            }, UiText.Say("models.importStopped"));
        }

        // requested null: the one that suits this PC.
        private void Download(ModelEntry requested)
        {
            ModelCatalog from = catalog;
            if (from == null) return;
            AppSettings s = Store.Current;
            string root = ModelInstall.StoreRoot(s);
            string started = requested == null ? UiText.Say("models.choosing") : UiText.Say("models.starting", "model", requested.DisplayName), stopped = UiText.Say("work.cancelled");
            if (requested != null && requested.Kind == DiarizationModelPin.Kind)
                Host.Work.Run(Downloads, started, UiText.Say("meetings.speakersReady"), true, delegate(CancellationToken token) { MeetingDiarization.Download(root, Host.Work.Report, token); return null; }, stopped);
            else if (requested != null && requested.Kind == VadModelPin.Kind)
                Host.Work.Run(Downloads, started, UiText.Say("models.installed", "model", requested.DisplayName), true, delegate(CancellationToken token)
                {
                    ModelDownloader downloader = new ModelDownloader(new ModelStore(root));
                    downloader.Progress += Host.Work.Report;
                    downloader.Download(requested, from.Version, token);
                    return null;
                }, stopped);
            else
                Host.Work.Run(Downloads, started, UiText.Say("models.readyToUse"), true, delegate(CancellationToken token)
                {
                    return ModelInstall.InstallModel(from, requested, root, s.ModelsDirectory, s.RuntimeDirectory, Store.ExecutablePath, Store.DataDirectory, Host.Work.Say,
                        delegate(string text) { Dispatcher.BeginInvoke(new Action(delegate { advice.Text = text; })); }, Host.Work.Report, token);
                }, stopped);
        }

        private void UseDownloaded()
        {
            ModelInstall.ModelActivation ready = Host.Work.Ready;
            if (ready == null) return;
            bool saved = Host.Save(delegate(AppSettings s)
            {
                if (!ModelInstall.SamePath(ModelInstall.StoreRoot(s), ready.Root) || !ModelInstall.SamePath(s.RuntimeDirectory, ready.ConfiguredRuntime)) throw new InvalidOperationException(UiText.Say("models.folderChanged"));
                s.LocalModelId = ready.Id;
                s.LocalModelMode = LocalModelMode.Specific;
                if (ready.RuntimeOverride != null) s.RuntimeDirectory = ready.RuntimeOverride;
            });
            if (!saved) return;
            Host.Work.Used(UiText.Say("models.using", "model", ready.Id));
            Reload();
            ShowModelButtons();
        }

        // Engine.

        private string RuntimeText()
        {
            AppSettings s = Store.Current;
            if (!String.IsNullOrEmpty(s.RuntimeDirectory)) return s.RuntimeDirectory;
            return UiText.Say("engine.standard", "folder", LocalRuntime.Resolve(null, ModelInstall.StoreRoot(s)) ?? EngineSetup.DefaultInstallFolder(s));
        }

        private void ChangeRuntime()
        {
            AppSettings s = Store.Current;
            string picked = Host.PickFolder(UiText.Say("engine.chooseFolder"), s.RuntimeDirectory ?? EngineSetup.DefaultInstallFolder(s), false);
            if (picked == null) return;
            if (LocalRuntime.Resolve(picked, null) == null) { Host.Alert(UiText.Say("folder.notUsed"), UiText.Say("engine.badFolder")); return; }
            if (Host.Save(delegate(AppSettings x) { x.RuntimeDirectory = picked; })) Reload();
        }

        // Loads the model and gives it one second of a tone, in a process of its own.
        private void RunTest()
        {
            if (testing) return;
            testing = true;
            test.IsEnabled = false;
            test.Content = Make.Line(new Spinner(15), Make.Text(UiText.Say("engine.testing")));
            Tell(testResult, UiText.Say("engine.testWait"), "Mut");
            AppSettings s = Store.Current;
            LocalEngineConfig config = new LocalEngineConfig
            {
                WorkerPath = Store.ExecutablePath, ModelsRoot = ModelInstall.StoreRoot(s), RuntimeDirectory = s.RuntimeDirectory, ModelId = s.LocalModelId,
                Preset = EngineSetup.ToLocalModelPreset(s.LocalModelMode), Backend = EngineSetup.ForcedBackend(s),
                Style = s.LocalStyle == LocalStyleMode.Verbatim ? AsrStyle.Verbatim : AsrStyle.Clean, IdleMinutes = 1
            };
            LocalOutcome outcome = null;
            Later(delegate { outcome = SelfTest(config, Store.DataDirectory); }, delegate(Exception error)
            {
                testing = false;
                test.IsEnabled = true;
                test.Content = UiText.Say("engine.test");
                bool ok = error == null && outcome.Ok;
                Tell(testResult, error == null ? EngineSetup.DescribeTest(outcome) : UiText.Say("engine.testFailed", "why", error.Message), ok ? "Ok" : "Err");
            });
        }

        private void ShowBackups() { Enable(backupDays, Store.Current.TakeBackupPolicy != TakeBackupPolicy.Off); }

        // Problems and updates.

        private string ProblemsPath { get { return ProblemLog.PathIn(Store.DataDirectory); } }
        private string UpdateIni { get { return Path.Combine(Store.DataDirectory, "update.ini"); } }

        private void ShowProblems()
        {
            List<Problem> found = ProblemLog.Read(ProblemsPath);
            problems.Fill(found, UiText.Say("problems.none"));
            copyProblems.IsEnabled = clearProblems.IsEnabled = found.Count > 0;
        }

        private static FrameworkElement DrawProblem(Problem problem)
        {
            StackPanel row = new StackPanel();
            row.Children.Add(Make.Text(problem.Text));
            row.Children.Add(Make.Text(When(problem), "Mut", 13));
            return row;
        }

        private static string When(Problem problem) { return problem.TimeUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture); }

        internal static string ProblemsText(IEnumerable<Problem> list)
        {
            StringBuilder text = new StringBuilder();
            foreach (Problem problem in list) text.AppendLine(When(problem) + "\t" + problem.Text);
            return text.ToString();
        }
    }
}
