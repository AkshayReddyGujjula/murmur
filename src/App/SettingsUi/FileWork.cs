using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Threading;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Local;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    internal sealed class FileItem
    {
        internal string Path, Problem, Result;
        internal string State = "queued";   // files.state.<state> in Texts.txt
        internal string Name { get { return System.IO.Path.GetFileName(Path); } }
    }

    // The files waiting to be turned into text, and the thread that works through them. Changed comes
    // on the window's own thread.
    internal sealed class FileWork
    {
        internal sealed class Engine
        {
            internal IFileTranscriber Transcriber;
            internal string Problem;      // why it cannot start
            internal Action Stop = delegate { };
        }

        internal static Func<SettingsStore, AppSettings, TextRules, Engine> OpenEngine = OpenLocal;   // tests: no real model

        private readonly SettingsStore store;
        private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        private volatile bool cancelled;
        private volatile FileTranscriptionJob job;
        private volatile Engine engine;
        internal readonly List<FileItem> Items = new List<FileItem>();
        internal bool Running { get; private set; }
        internal int Part { get; private set; }     // of 1000, or -1 while its length is not known
        internal string Text { get; private set; }
        internal string Problem { get; private set; }
        internal string LastResult { get; private set; }
        internal event Action<bool> Changed;        // true: a row of the list too

        internal FileWork(SettingsStore store) { this.store = store; }

        internal bool MayCancel { get { return Running && !cancelled; } }

        internal void Add(IEnumerable<string> paths)
        {
            foreach (string path in paths)
            {
                string full;
                try { full = Path.GetFullPath(path); } catch (Exception) { continue; }
                if (!File.Exists(full) || Items.Exists(delegate(FileItem i) { return ModelInstall.SamePath(i.Path, full); })) continue;
                Items.Add(new FileItem { Path = full });
            }
            Problem = null;
            Changed(true);
        }

        internal void Remove(System.Collections.IEnumerable items)
        {
            if (Running) return;
            foreach (FileItem item in items) Items.Remove(item);
            Changed(true);
        }

        // folder null: next to each file.
        internal void Start(FileOutputFormats formats, string folder)
        {
            if (Running || Items.Count == 0) return;
            Running = true;
            cancelled = false;
            Problem = LastResult = null;
            foreach (FileItem item in Items) { item.State = "queued"; item.Problem = item.Result = null; }
            Text = UiText.Say("files.preparing");
            Part = -1;
            Changed(true);
            FileItem[] files = Items.ToArray();
            AppSettings settings = store.Current;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string failure = null;
                try { using (UpdateBusy.Hold(UpdateBusy.Files)) Run(files, formats, folder, settings); }
                catch (Exception error) { failure = error.Message; }
                // The model leaves memory when the list is done.
                try { if (engine != null) engine.Stop(); } catch (Exception) { }
                engine = null;
                Post(true, delegate
                {
                    Running = false;
                    if (failure != null) Problem = failure;
                    int done = 0;
                    foreach (FileItem item in files) if (item.Result != null) done++;
                    Text = cancelled ? UiText.Say("files.cancelled") : done == 0 ? null
                        : done == files.Length ? UiText.Say(done == 1 ? "files.allDoneOne" : "files.allDone", "count", done.ToString())
                        : UiText.Say("files.someDone", "done", done.ToString(), "count", files.Length.ToString());
                });
            });
        }

        internal void Cancel()
        {
            if (!MayCancel) return;
            cancelled = true;
            FileTranscriptionJob running = job;
            if (running != null) running.Cancel();
            Text = UiText.Say("files.cancelling");
            Part = -1;
            Changed(false);
        }

        internal void Close()
        {
            Cancel();
            Engine used = engine;
            if (used != null) try { used.Stop(); } catch (Exception) { }
        }

        private void Run(FileItem[] files, FileOutputFormats formats, string folder, AppSettings settings)
        {
            TextRules rules;
            if (TextRulesReader.Read(store.TextRulesPath, null, out rules) == TextRulesReadStatus.Busy || rules == null) rules = new TextRules();
            TextPipeline pipeline = FileTranscriptionEngine.CreateFaithfulPipeline(rules, settings.PunctuationMode);
            string[] vocabulary = FileTranscriptionEngine.VocabularyTerms(rules);
            engine = OpenEngine(store, settings, rules);
            if (engine.Problem != null) throw new InvalidOperationException(engine.Problem);
            bool stop = false;
            for (int i = 0; i < files.Length; i++)
            {
                FileItem item = files[i];
                if (stop || cancelled) { Set(item, cancelled ? "cancelled" : "skipped", null, null); continue; }
                string where = files.Length == 1 ? item.Name : UiText.Say("files.fileOf", "number", (i + 1).ToString(), "count", files.Length.ToString(), "name", item.Name);
                Post(true, delegate { item.State = "working"; Text = where; Part = -1; });
                FileTranscriptionJob next = new FileTranscriptionJob();
                job = next;
                if (cancelled) next.Cancel();
                FileTranscriptionOptions options = new FileTranscriptionOptions
                {
                    SourcePath = item.Path, OutputDirectory = folder, Formats = formats, Vocabulary = vocabulary,
                    PostProcessText = delegate(string text) { return pipeline.Apply(text); }
                };
                FileTranscriptionResult result = next.Run(engine.Transcriber, options, delegate(FileTranscriptionProgress p)
                {
                    int part = Math.Min(1000, Math.Max(0, (int)Math.Round(p.Fraction * 1000)));
                    string text = where + "\n" + Describe(p);
                    Post(false, delegate { if (cancelled) return; Part = part; Text = text; });
                });
                job = null;
                if (result.Ok) Set(item, result.Segments.Count == 0 ? "silent" : "done", null, PrimaryOutput(result.OutputPaths));
                else if (result.Status == FileTranscriptionStatus.Cancelled) Set(item, "cancelled", null, null);
                else Set(item, "failed", result.Error, null);
                stop = result.Status == FileTranscriptionStatus.Cancelled || result.Status == FileTranscriptionStatus.EngineNotReady;
            }
        }

        private void Set(FileItem item, string state, string problem, string result)
        {
            Post(true, delegate { item.State = state; item.Problem = problem; item.Result = result; if (result != null) LastResult = result; });
        }

        private void Post(bool rows, Action change)
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { change(); if (Changed != null) Changed(rows); }));
        }

        internal static string Describe(FileTranscriptionProgress p)
        {
            string text = UiText.Say("files.stage." + p.Stage);
            if (p.ChunksTotal > 1) text += ", " + UiText.Say("files.part", "number", p.ChunksDone.ToString(), "count", p.ChunksTotal.ToString());
            if (!p.Eta.HasValue) return text;
            double seconds = Math.Max(1, Math.Ceiling(p.Eta.Value.TotalSeconds));
            return text + ". " + (seconds < 5 ? UiText.Say("files.almostDone") : seconds < 90 ? UiText.Say("files.secondsLeft", "count", seconds.ToString()) : UiText.Say("files.minutesLeft", "count", Math.Ceiling(seconds / 60).ToString()));
        }

        internal static string PrimaryOutput(List<string> paths)
        {
            if (paths == null || paths.Count == 0) return null;
            foreach (string end in new[] { ".md", ".txt" })
                foreach (string path in paths) if (path != null && path.EndsWith(end, StringComparison.OrdinalIgnoreCase)) return path;
            return paths[0];
        }

        private static Engine OpenLocal(SettingsStore store, AppSettings settings, TextRules rules)
        {
            LocalHardwareFacts facts = HardwareFactsMapping.ProbeChild(store.ExecutablePath, store.DataDirectory);
            LocalEngineConfig config = FileTranscriptionEngine.BuildConfig(settings, rules, store.ExecutablePath);
            string memory, model;
            if (!FileTranscriptionEngine.CheckMemory(config, facts, out memory, out model)) return new Engine { Problem = memory };
            LocalTranscriber local = new LocalTranscriber(delegate { return facts; });
            local.Configure(config);
            return new Engine { Transcriber = new LocalFileTranscriber(local), Stop = local.Dispose };
        }
    }
}
