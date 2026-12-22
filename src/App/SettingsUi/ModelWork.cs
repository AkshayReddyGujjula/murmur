using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Murmur.App.Models;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // The one download, import or deletion of a model that may be running. It belongs to the window, so
    // it goes on while the user looks at another page, and ends with the window.
    internal sealed class ModelWork
    {
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private CancellationTokenSource cancel;
        internal string Area { get; private set; }   // the row that started it
        internal bool Busy { get; private set; }
        internal bool Failed { get; private set; }
        internal int Part { get; private set; }      // of 1000, or -1 while its length is not known
        internal string Text { get; private set; }
        internal ModelInstall.ModelActivation Ready { get; private set; }   // installed, not yet chosen
        internal event Action Changed;

        internal bool MayCancel { get { return Busy && cancel != null && !cancel.IsCancellationRequested; } }

        internal void Run(string area, string starting, string finished, bool cancellable, Func<CancellationToken, ModelInstall.ModelActivation> work, string cancelled)
        {
            if (Busy) return;
            cancel = cancellable ? new CancellationTokenSource() : null;
            CancellationToken token = cancel == null ? CancellationToken.None : cancel.Token;
            Area = area;
            Busy = true;
            Ready = null;
            Show(starting, -1);
            ThreadPool.QueueUserWorkItem(delegate
            {
                ModelInstall.ModelActivation result = null;
                string text = finished;
                bool failed = false;
                try { using (UpdateBusy.Hold(UpdateBusy.Models)) result = work(token); }
                catch (OperationCanceledException) { text = cancelled; }
                catch (Exception error) { text = ModelDownloader.Describe(error); failed = true; }
                dispatcher.BeginInvoke(new Action(delegate
                {
                    if (cancel != null) cancel.Dispose();
                    cancel = null;
                    Busy = false;
                    Ready = result;
                    Show(result == null ? text : text.Replace("{model}", result.Id), 0, failed);
                }));
            });
        }

        internal void Cancel()
        {
            if (!MayCancel) return;
            cancel.Cancel();
            Show(Text, Part);
        }

        internal void Used(string text) { Ready = null; Show(text, 0); }

        // From any thread.
        internal void Say(string text) { dispatcher.BeginInvoke(new Action(delegate { if (Busy) Show(text, -1); })); }

        internal void Report(ModelDownloadProgress progress)
        {
            int part = ModelInstall.Permille(progress.Bytes, progress.TotalBytes);
            string text = Describe(progress);
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { if (Busy) Show(text, part >= 1000 ? -1 : part); }));
        }

        private static ModelCatalog known;

        private static string Describe(ModelDownloadProgress progress)
        {
            if (progress.Bytes >= progress.TotalBytes) return ModelInstall.DescribeProgress(progress);
            if (known == null) known = EmbeddedModelCatalog.Create();
            ModelEntry entry = Array.Find(known.Entries, delegate(ModelEntry e) { return e.Id == progress.ModelId; });
            string what = progress.ModelId == EmbeddedModelCatalog.RuntimeId ? UiText.Say("work.engine") : progress.ModelId == DiarizationModelPin.Id ? UiText.Say("work.speakers")
                : UiText.Say("work.model", "model", entry == null ? progress.ModelId : entry.DisplayName);
            return what + "  \u00B7  " + ModelInstall.DescribeAmount(progress);
        }

        internal void Report(string text, int part) { dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { if (Busy) Show(text, part); })); }

        private void Show(string text, int part, bool failed = false)
        {
            Text = text;
            Part = part;
            Failed = failed;
            if (Changed != null) Changed();
        }
    }

    // That work as a bar, a line of text and Cancel. area null: whatever is running (Home).
    internal sealed class WorkView : StackPanel
    {
        private readonly ModelWork work;
        private readonly string area;
        private readonly ProgressBar bar = new ProgressBar { Maximum = 1000 };
        private readonly TextBlock text = Make.Live(), percent = Make.Text("", "Ink", 14, true);
        private readonly Button cancel;
        private readonly Spinner busy = new Spinner(16);
        private int last = -2;
        private bool wasBusy;

        internal WorkView(ModelWork work, string area)
        {
            this.work = work;
            this.area = area;
            DockPanel line = new DockPanel();
            cancel = Make.Button(UiText.Say("work.cancel"), work.Cancel);
            DockPanel.SetDock(cancel, Dock.Right);
            DockPanel.SetDock(percent, Dock.Right);
            DockPanel.SetDock(busy, Dock.Left);
            percent.VerticalAlignment = text.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(cancel.At(14, 0, 0, 0));
            line.Children.Add(percent.At(14, 0, 0, 0));
            line.Children.Add(busy.At(0, 0, 10, 0));
            line.Children.Add(text);
            bar.Named(UiText.Say("work.progress"));
            Children.Add(line);
            Children.Add(bar.At(0, 10, 0, 0));
            work.Changed += Draw;
            Draw();
        }

        internal string Text { get { return Visibility == Visibility.Visible ? text.Text : null; } }

        internal void Leave() { work.Changed -= Draw; }

        private void Draw()
        {
            bool mine = work.Text != null && (area == null ? work.Busy : work.Area == area);
            Make.Visible(this, mine);
            if (!mine) { last = -2; wasBusy = false; return; }
            Make.Visible(bar, work.Busy && work.Part >= 0);
            Make.Visible(percent, work.Busy && work.Part >= 0);
            Make.Visible(busy, work.Busy && work.Part < 0);
            Make.Visible(cancel, work.MayCancel);
            Make.Say(text, work.Text, work.Failed ? "Err" : work.Busy ? "Ink" : "Mut", !(work.Busy && wasBusy));   // aloud: only the start, the end and errors
            wasBusy = work.Busy;
            if (work.Part >= 0) percent.Text = work.Part / 10 + " %";
            if (work.Part >= 0 && last >= 0 && work.Part > last) Look.Glide(bar, work.Part); else Look.Glide(bar, Math.Max(0, work.Part), true);
            last = work.Part;
        }
    }
}
