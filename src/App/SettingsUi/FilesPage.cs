using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Local;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // Audio and video files in, text files out. What is chosen here lasts as long as the window.
    internal sealed class FilesPage : Page
    {
        internal readonly FileWork Work;
        private readonly ListPanel queue;
        private readonly TextBlock ready = Make.Live("Ok"), notReady, folderText = Make.Text(""), text = Make.Live("Ink"), percent = Make.Text("", "Ink", 14, true), problem = Make.Live("Err");
        private readonly Spinner checking = new Spinner(16), busy = new Spinner(16);
        private readonly Button getModel, browse, remove, start, cancel, open, change;
        private readonly CheckBox nextTo;
        private static readonly FileOutputFormats[] kinds = { FileOutputFormats.Txt, FileOutputFormats.Markdown, FileOutputFormats.Srt, FileOutputFormats.Vtt };
        private readonly WrapPanel formatBox = new WrapPanel { Margin = new Thickness(0, 12, 0, -10) };
        private readonly StackPanel progress = new StackPanel(), folderBox = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        private readonly ProgressBar bar = new ProgressBar { Maximum = 1000 };
        private FileOutputFormats chosen = FileOutputFormats.Default;
        private bool beside = true, modelReady;
        private string folder;
        private int look;

        internal FilesPage(SettingsWindow host) : base(host)
        {
            Work = new FileWork(Store);
            Group("Turn recordings into text", "files");
            getModel = Make.Button(UiText.Say("home.noModelButton"), delegate { Host.Go(SettingsPages.Advanced, "models"); });
            ready.VerticalAlignment = VerticalAlignment.Center;
            StackPanel state = Make.Line(checking, ready.At(0, 0, 0, 0), getModel.At(0, 0, 0, 0));
            Row("files-model-status", state);
            notReady = Below(state, "Warn");
            Make.Visible(ready, false);
            Make.Visible(getModel, false);

            queue = new ListPanel(UiText.Of("files-queue").Label, DrawFile, delegate(object item) { return ((FileItem)item).Name + ", " + StateText((FileItem)item); }, 230, true);
            queue.Main = delegate(object item) { if (((FileItem)item).Result != null) Host.OpenFile(((FileItem)item).Result); };
            queue.Remove = Remove;
            queue.Chosen += ShowState;
            browse = queue.Button(UiText.Say("files.browse"), Browse, 0);
            remove = queue.Button(UiText.Say("files.remove"), Remove, 0);
            Row("files-queue", queue, true);

            start = Make.Button(UiText.Say("files.start"), Start, "Primary");
            cancel = Make.Button(UiText.Say("work.cancel"), Work.Cancel);
            open = Make.Button(UiText.Say("files.open"), delegate { Host.OpenFile(Work.LastResult); });
            Row("files-transcribe-action", Make.Line(open.At(0, 0, 8, 0), cancel.At(0, 0, 0, 0), start.At(0, 0, 0, 0)));
            DockPanel line = new DockPanel();
            DockPanel.SetDock(busy, Dock.Left);
            DockPanel.SetDock(percent, Dock.Right);
            percent.VerticalAlignment = VerticalAlignment.Bottom;
            line.Children.Add(busy.At(0, 0, 10, 0));
            line.Children.Add(percent.At(14, 0, 0, 0));
            line.Children.Add(text);
            bar.Named(UiText.Say("work.progress"));
            progress.Children.Add(line);
            progress.Children.Add(bar.At(0, 10, 0, 0));
            progress.Children.Add(problem.At(0, 4, 0, 0));
            Inside(progress);

            Group("Where the text goes", "output");
            nextTo = Switch("files-save-next-to-source", delegate { return beside; }, delegate(bool on) { beside = on; ShowState(); });
            change = Make.Button(UiText.Say("folder.choose"), ChooseFolder);
            change.HorizontalAlignment = HorizontalAlignment.Left;
            folderBox.Children.Add(folderText);
            folderBox.Children.Add(change.At(0, 10, 0, 0));
            Row("files-output-folder", folderBox, true);
            for (int i = 0; i < kinds.Length; i++)
            {
                FileOutputFormats kind = kinds[i];
                CheckBox box = SmallSwitch(UiText.Say("files.format." + kind), delegate { return (chosen & kind) != 0; }, delegate(bool on) { chosen = on ? chosen | kind : chosen & ~kind; });
                box.MinWidth = 208;
                formatBox.Children.Add(box.At(0, 0, 8, 12));
            }
            Row("files-output-formats", formatBox, true);

            Work.Changed += Draw;
            Loaded += delegate { AcceptDrops((FrameworkElement)Parent); };
            Draw(true);
        }

        internal ListPanel List { get { return queue; } }
        internal string Message { get { return problem.Visibility == Visibility.Visible ? problem.Text : null; } }

        internal override void Reload()
        {
            base.Reload();
            LookForModel();
        }

        internal override void Closed() { Work.Close(); }

        // The whole page takes files that are dropped on it.
        private bool accepts;
        private void AcceptDrops(FrameworkElement view)
        {
            if (accepts) return;
            accepts = true;
            ((Control)view).Background = Brushes.Transparent;
            view.AllowDrop = true;
            DragEventHandler over = delegate(object sender, DragEventArgs e)
            {
                bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
                e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
                queue.Hot = files;
                e.Handled = true;
            };
            view.PreviewDragEnter += over;
            view.PreviewDragOver += over;
            view.PreviewDragLeave += delegate { queue.Hot = false; };
            view.Drop += delegate(object sender, DragEventArgs e)
            {
                queue.Hot = false;
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null) Work.Add(files);   // also during a run: they wait for the next one
            };
        }

        private void LookForModel()
        {
            int mine = ++look;
            AppSettings s = Store.Current;
            bool model = false, runtime = false;
            Later(delegate
            {
                string root = ModelInstall.StoreRoot(s);
                model = LocalModels.Scan(root).Count > 0;
                runtime = LocalRuntime.Resolve(s.RuntimeDirectory, root) != null;
            }, delegate
            {
                if (mine != look) return;
                modelReady = model && runtime;
                Make.Visible(checking, false);
                Make.Visible(ready, modelReady);
                Make.Visible(getModel, !modelReady);
                Tell(notReady, modelReady ? null : UiText.Say(model ? "files.noEngine" : "files.noModel"), "Warn");
                ShowState();
            });
        }

        private static string StateText(FileItem item) { return UiText.Say("files.state." + item.State) + (item.Problem == null ? "" : ". " + item.Problem); }

        private static FrameworkElement DrawFile(object row)
        {
            FileItem item = (FileItem)row;
            FrameworkElement right = item.State == "working" ? new Spinner(18)
                : item.State == "done" ? Look.Icon("\uE73E", 16, "Ok")
                : item.State == "failed" ? Look.Icon("\uE7BA", 16, "Err") : (FrameworkElement)null;
            FrameworkElement drawn = ListPanel.Row(item.Name, StateText(item), right, false, item.Problem != null);
            drawn.ToolTip = item.Path;
            return drawn;
        }

        private void Browse()
        {
            string[] files = Host.PickFiles(UiText.Say("files.browseTitle"), "Media files (*.wav;*.mp3;*.m4a;*.aac;*.flac;*.wma;*.mp4;*.mov;*.mkv;*.webm)|*.wav;*.mp3;*.m4a;*.aac;*.flac;*.wma;*.mp4;*.mov;*.mkv;*.webm|All files (*.*)|*.*");
            if (files != null) Work.Add(files);
        }

        private void Remove() { Work.Remove(queue.SelectedAll); }

        private void ChooseFolder()
        {
            string picked = Host.PickFolder(UiText.Say("files.chooseFolder"), folder, true);
            if (picked == null) return;
            if (!Path.IsPathRooted(picked)) { Host.Alert(UiText.Say("folder.notUsed"), UiText.Say("folder.invalid")); return; }
            folder = picked;
            ShowState();
        }

        private void Start()
        {
            string missing = chosen == FileOutputFormats.None ? UiText.Say("files.needFormat") : !beside && folder == null ? UiText.Say("files.needFolder") : null;
            Tell(problem, missing, "Err");
            Make.Visible(progress, true);
            if (missing == null) Work.Start(chosen, beside ? null : folder);
        }

        private int last;
        private bool wasRunning;

        private void Draw(bool rows)
        {
            if (rows) queue.Fill(Work.Items, UiText.Say("files.empty"));
            bool bars = Work.Running && Work.Part >= 0;
            Make.Visible(progress, Work.Text != null || Work.Problem != null);
            Make.Visible(bar, bars);
            Make.Visible(percent, bars);
            Make.Visible(busy, Work.Running && !bars);
            Make.Visible(text, Work.Text != null);
            Make.Say(text, Work.Text ?? "", Work.Running ? "Ink" : "Mut", !(Work.Running && wasRunning));
            wasRunning = Work.Running;
            Tell(problem, Work.Problem, "Err");
            if (bars) { percent.Text = Work.Part / 10 + " %"; Look.Glide(bar, Work.Part, last <= 0); }
            last = Work.Part;
            ShowState();
        }

        private void ShowState()
        {
            bool idle = !Work.Running;
            Make.Say(ready, Work.Problem == null ? "\u2713  " + UiText.Say("files.ready") : UiText.Say("files.notStarted"), Work.Problem == null ? "Ok" : "Warn");
            start.IsEnabled = modelReady && Work.Items.Count > 0;
            Make.Visible(start, idle);
            Make.Visible(cancel, !idle);
            cancel.IsEnabled = Work.MayCancel;
            Make.Visible(open, idle && Work.LastResult != null);
            browse.IsEnabled = idle;
            remove.IsEnabled = idle && queue.SelectedAll.Count > 0;
            Enable(nextTo, idle);
            Enable(formatBox, idle);
            Enable(folderBox, idle && !beside);
            folderText.Text = beside ? UiText.Say("files.beside") : folder ?? UiText.Say("files.noFolder");
        }
    }
}
