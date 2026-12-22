// Pictures of the WPF Settings window in every state, with invented data only.
// Built and run by scripts/ui-shots.mjs --settings. The window is shown far outside the screen and never
// activated; the pictures are drawn by WPF itself, so 150 % and 200 % need no second monitor. No microphone,
// no speech model, no tray (SettingsIpc.TrayOverride), no registry.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Murmur.App;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Models;
using Murmur.App.Settings;
using Murmur.App.SettingsUi;

namespace Murmur.UiShots
{
    internal sealed class FakeTake : ITake
    {
        public event Action Started;
        public event Action<float> Level;
        public event Action<float[]> Finished;
        public event Action<string> Failed;
        internal string Fail;
        public void Start(int recording, int mostMs, int quietMs) { if (Fail != null) Failed(Fail); }
        internal void Flow() { Started(); foreach (float level in new float[] { 0.5f, 0.8f }) Level(level); }
        public void Stop() { Finished(new float[] { 0.5f, -0.5f, 0.5f, -0.5f }); }
        public void Dispose() { }
    }

    internal sealed class FakeSpeech : SpeechSource
    {
        internal FakeTake Take;
        internal string Missing, Answer = "Claude", Mic = "Desk Microphone (USB)", Fail;
        internal bool Model = true, NoMic;
        internal readonly ManualResetEvent Go = new ManualResetEvent(true), Look = new ManualResetEvent(true);
        internal FakeSpeech(SettingsStore store) : base(store) { }
        internal override string Microphone(out bool missing) { Look.WaitOne(); missing = NoMic; return Mic; }
        internal override bool HasModel() { return Model; }
        internal override ITake NewTake() { return Take = new FakeTake { Fail = Fail }; }
        internal override string Prepare(int recording) { return Missing; }
        internal override LocalOutcome Transcribe(float[] sound) { Go.WaitOne(); return new LocalOutcome { Ok = Answer != null, Text = Answer ?? "", Message = Answer == null ? UiText.Say("teach.errors.transcriptionFailed") : "" }; }
        public override void Dispose() { }
    }

    internal static class SettingsShotProgram
    {
        private static string output, only;
        private static SettingsWindow window;
        private static FakeSpeech speech;
        private static SettingsStore store;
        private static int count;
        private static readonly ManualResetEvent hold = new ManualResetEvent(true);
        private static LocalOutcome tested;
        private static bool noMemory;

        private sealed class FakeFiles : IFileTranscriber
        {
            private int calls;
            private bool stopped;
            public bool IsReady(out string reason) { reason = ""; return true; }
            public FileTranscribeOutcome Transcribe(short[] sound, string[] vocabulary)
            {
                if (++calls == 2) hold.WaitOne();
                return stopped ? new FileTranscribeOutcome { Cancelled = true } : new FileTranscribeOutcome { Ok = true, Text = "This is an invented recording about nothing in particular.", RunMs = 200 };
            }
            public void Cancel() { stopped = true; }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (StartupArguments.IsAsrWorker(args) || StartupArguments.IsHardwareFacts(args) || StartupArguments.IsHardwareSummary(args)) return 1;
            output = Path.GetFullPath(args[0]);
            only = args.Length > 1 ? args[1] : null;
            Directory.CreateDirectory(output);
            SettingsIpc.TrayOverride = delegate { return new IntPtr(-1); };   // "running", but nothing receives
            HomePage.FakeAutostart(true);
            MeetingsPage.SkillPath = delegate { return Path.Combine(AppDataLocation.Root, "skills", "murmur-meetings", "SKILL.md"); };
            MeetingsPage.ListApps = delegate { return new List<CaptureAppChoice> { new CaptureAppChoice { ExeName = "zoom.exe", DisplayName = "Zoom", Running = true, PlayingAudio = true }, new CaptureAppChoice { ExeName = "chrome.exe", DisplayName = "Chrome", Running = true }, new CaptureAppChoice { ExeName = "ms-teams.exe", DisplayName = "Teams" } }; };
            MeetingsPage.Support = LoopbackSupportLevel.Supported;
            SettingsWindow.Clipboard = delegate { return null; };
            AdvancedPage.Hardware = delegate { hold.WaitOne(); return "Processor: Example Ryzen 7 (8 cores, 16 threads), AVX2\r\nMemory: 16 GB (7.4 GB free)\r\nGraphics: Example RTX 4060, 8.0 GB video memory (Vulkan, CUDA)\r\nNPU: none"; };
            AdvancedPage.SelfTest = delegate { hold.WaitOne(); return tested; };
            FileWork.OpenEngine = delegate { return noMemory ? new FileWork.Engine { Problem = "There is not enough free memory for this model: it needs about 2.1 GB and 0.9 GB is free. Close some programs, then try again." } : new FileWork.Engine { Transcriber = new FakeFiles() }; };
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
            try
            {
                foreach (KeyValuePair<string, Action> part in Parts())
                    if (only == null || part.Key.StartsWith(only, StringComparison.Ordinal)) { Look.Animate = false; Open(980, 690); part.Value(); window.Close(); }
                Console.WriteLine(count + " pictures in " + output);
                return 0;
            }
            catch (Exception error) { Console.WriteLine(error); return 1; }
        }

        private static IEnumerable<KeyValuePair<string, Action>> Parts()
        {
            yield return Part("home", Home);
            yield return Part("teach", Teach);
            yield return Part("fix", Fix);
            yield return Part("try", TryIt);
            yield return Part("dictation", Dictation);
            yield return Part("words", Words);
            yield return Part("meetings", Meetings);
            yield return Part("files", Files);
            yield return Part("history", History);
            yield return Part("advanced", Advanced);
        }

        private static KeyValuePair<string, Action> Part(string name, Action run) { return new KeyValuePair<string, Action>(name, run); }

        private static void Home()
        {
            speech.Look.Reset(); Go("Home"); Shot("home-checking"); speech.Look.Set(); Pump(300);
            Shot("home"); Shot("home", 1.5); Shot("home", 2);
            List<InfoIcon> icons = All<InfoIcon>(window);
            for (int i = 0; i < icons.Count; i++) { window.Bubble.Pin(icons[i]); if (i == 0 || i == 2 || i == icons.Count - 1) Shot("home-bubble-" + (i + 1)); }
            window.Bubble.Close();
            speech.Model = false; window.CurrentPage.Reload(); Pump(200); Shot("home-no-model");
            speech.Model = true; speech.NoMic = true; window.CurrentPage.Reload(); Pump(200); Shot("home-no-microphone");
            speech.NoMic = false;
            SettingsIpc.TrayOverride = delegate { return IntPtr.Zero; }; window.CurrentPage.Reload(); Pump(200); Shot("home-not-running");
            HomePage.Patience = 1; ((HomePage)window.CurrentPage).WaitForMurmur(); Shot("home-starting"); Pump(1300); Shot("home-not-started"); HomePage.Patience = 25;
            SettingsIpc.TrayOverride = delegate { return new IntPtr(-1); }; window.CurrentPage.Reload(); Pump(200);
            window.Saved(); Shot("home-saved");
            window.Alert("That was not saved", "Couldn't save settings: the disk is full."); Shot("home-alert"); window.CloseOverlay();
            TitleBar("home-title-bar-inactive");
            typeof(KeyboardNavigation).GetProperty("AlwaysShowFocusVisual", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).SetValue(null, true, null);
            All<CheckBox>(window)[0].Focus(); Pump(60); All<CheckBox>(window)[0].Focus(); Shot("home-focus-switch"); All<ShortcutBox>(window)[0].Focus(); Shot("home-focus-shortcut");
            typeof(KeyboardNavigation).GetProperty("AlwaysShowFocusVisual", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).SetValue(null, false, null);
            Size(1093, 577); Shot("home-laptop", 1.25);   // 1366 x 768 at 125 %
            Size(700, 460); Shot("home-smallest");
            window.Bubble.Pin(icons[icons.Count - 1]); Shot("home-smallest-bubble"); window.Bubble.Close();
            Look.Paint(window.Resources, true); Shot("home-high-contrast"); Look.Paint(window.Resources, false);
        }

        private static void Teach()
        {
            Go("Home");
            TeachView view = TeachView.Open(window, null); Shot("teach-1-empty"); Shot("teach-1-empty", 2);
            view.Model.SetWord("Claude"); view.Draw(0); Shot("teach-1-typed");
            view.Draw(1); Shot("teach-2-start");
            view.Speak.Press(); Shot("teach-2-starting");
            speech.Take.Flow(); Shot("teach-2-listening");
            speech.Go.Reset(); view.Speak.Press(); Pump(400); Shot("teach-2-checking");
            speech.Answer = "More"; speech.Go.Set(); Pump(400); Shot("teach-2-heard-one");
            speech.Answer = "Claude"; Say(view); speech.Answer = null; Say(view); Shot("teach-2-problem");
            speech.Answer = "Claud"; Say(view); Shot("teach-2-enough"); Shot("teach-2-enough", 1.5);
            view.Draw(2); Shot("teach-3"); Shot("teach-3", 1.5);
            view.Model.Spellings[0].On = true; view.Draw(2); Shot("teach-3-common-on");
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("teach.step3.typeButton")) { Press(button); break; }
            Pump(100); Shot("teach-3-type");
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("teach.step3.testSentenceButton")) { Press(button); break; }
            Pump(100); speech.Answer = "Can you ask more about it"; Begin(view.Speak); view.Speak.Press(); Pump(400); Shot("teach-3-tested");
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("teach.step3.saveButton")) { Press(button); break; }
            Shot("teach-3-warning"); Press(All<Button>(window).Find(delegate(Button b) { return (b.Content as string) == UiText.Say("teach.step3.commonWordConfirmNo"); }));
            view.Model.Spellings[0].On = false; TeachSave(view); Shot("teach-saved");
            window.CloseOverlay();
            view = TeachView.Open(window, "Murmur"); speech.Answer = "Murmur"; for (int i = 0; i < 3; i++) Say(view); Shot("teach-2-always-right"); view.Draw(2); Shot("teach-3-spelling-only"); window.CloseOverlay();
            view = TeachView.Open(window, "Kubernetes"); view.Model.Phrase = "open Kubernetes"; view.Draw(1); Shot("teach-2-phrase"); window.CloseOverlay();
            speech.Missing = "teach.errors.modelMissing"; view = TeachView.Open(window, "Claude"); Pump(100); Shot("teach-2-no-model"); window.CloseOverlay(); speech.Missing = null;
            speech.Missing = "teach.errors.busy"; view = TeachView.Open(window, "Claude"); Pump(100); Shot("teach-2-busy"); window.CloseOverlay(); speech.Missing = null;
            speech.Fail = "teach.errors.micBlocked"; view = TeachView.Open(window, "Donaudampfschifffahrtsgesellschaft and a very long company name"); Pump(100); view.Speak.Press(); Shot("teach-2-microphone-blocked");
            Size(700, 460); Shot("teach-2-smallest"); window.CloseOverlay();
        }

        private static void TeachSave(TeachView view)
        {
            view.Draw(2); Pump(80);
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("teach.step3.saveButton")) { Press(button); return; }
        }

        private static void Say(TeachView view) { Begin(view.Speak); view.Speak.Press(); Pump(350); }

        // The panel asks Murmur first whether it may record.
        private static void Begin(SpeakPanel panel) { panel.Press(); Pump(80); speech.Take.Flow(); }

        private static void Fix()
        {
            Go("Home");
            FixWordView view = FixWordView.Open(window, "Can you ask cloud about the plan? We could use Kuber Netties for it, and post it on git hub this week.");
            Shot("fix-start"); Shot("fix-start", 1.5);
            view.Pick(3); Shot("fix-picked");
            view.Pick(10); view.Pick(11); view.Right.Text = "Kubernetes"; Shot("fix-two-words");
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("fix.fixButton")) { Press(button); break; }
            Shot("fix-saved"); window.CloseOverlay();
            FixWordView.Open(window, ""); Shot("fix-nothing"); window.CloseOverlay();
            string words = "";
            for (int i = 0; i < 40; i++) words += "We reviewed the budget numbers and agreed to look at the plan again. ";
            FixWordView.Open(window, words); Shot("fix-long"); window.CloseOverlay();
        }

        private static void TryIt()
        {
            Go("Home");
            SpeakPanel panel = TryItView.Open(window); Shot("try-start");
            speech.Answer = "This is a short test and it works fine."; Begin(panel); Shot("try-listening"); panel.Press(); Pump(400); Shot("try-result"); window.CloseOverlay();
        }

        private static void Dictation()
        {
            Go("Dictation"); Scroll("dictation");
            store.Update(delegate(AppSettings s) { s.AutoPaste = true; s.LivePreview = LivePreviewMode.TypeLive; s.ShortcutMode = ShortcutMode.Toggle; s.DictationShortcut = ShortcutBinding.Parse("Ctrl+Shift+D"); s.MeetingShortcut = ShortcutBinding.None; });
            window.CurrentPage.Reload(); Scroll("dictation-other");
            Press(All<ShortcutBox>(window)[1]); All<ShortcutBox>(window)[1].Key(0x11, false, 0, true); All<ShortcutBox>(window)[1].Key(0x10, false, 0, true); All<ShortcutBox>(window)[1].Key(0x44, false, 0, true); Top(); Pump(50); Shot("dictation-clash");
            Size(700, 460); Top(); Shot("dictation-smallest"); Shot("dictation-smallest", 1.5);
        }

        private static void Words()
        {
            Go("MyWords"); Scroll("words-empty");
            TextRules rules = new TextRules { UseVoiceCommands = true };
            foreach (string word in "Claude;Kubernetes;Murmur;PyTorch;Anneliese Brandt;Vercel;GitHub;Tailwind;Postgres;Supabase;Figma".Split(';')) rules.Vocabulary.Add(new VocabularyRule { Term = word, SoundsLike = word == "Claude" ? new string[] { "cloud", "clawed", "clod" } : word == "Murmur" ? new string[0] : new string[] { word.ToLower() + "e" }, Enabled = word != "Vercel" });
            rules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur", Enabled = true });
            rules.Replacements.Add(new ReplacementRule { From = "best wishes line", To = "Best wishes,\nAlex Example, Example Company, 12 Example Street, a rather long line that does not fit into the row", Enabled = true });
            rules.Snippets.Add(new SnippetRule { Trigger = "my signature", Text = "Thanks,\nAlex" });
            rules.Snippets.Add(new SnippetRule { Trigger = "my address", Text = "12 Example Street", Anywhere = true });
            rules.Save(store.TextRulesPath); window.WordsChanged(); Scroll("words"); Shot("words", 1.5);
            WordsPage page = (WordsPage)window.CurrentPage;
            page.Said.Text = "I asked cloud about the murmur app. New line. My signature."; Go("Text"); window.Go(SettingsPages.Words, "commands"); Pump(150); page.Said.BringIntoView(); Shot("words-test");
            window.Go(SettingsPages.Words, "lists"); page.Of(WordKind.Vocabulary).List.SelectedIndex = 0; Shot("words-chosen");
            WordEntryView view = WordEntryView.Open(window, WordKind.Vocabulary, window.Rules.Current.Vocabulary[0]); view.Second.Text = "cloud; more"; Shot("words-edit-warning"); window.CloseOverlay();
            view = WordEntryView.Open(window, WordKind.Vocabulary, null); Shot("words-add");
            Press(All<Button>(window).FindLast(delegate(Button b) { return (b.Content as string) == UiText.Say("words.addButton"); })); Shot("words-add-error"); window.CloseOverlay();
            WordEntryView.Open(window, WordKind.Snippet, window.Rules.Current.Snippets[1]); Shot("words-snippet"); window.CloseOverlay();
            WordEntryView.Open(window, WordKind.Command, window.Rules.Current.VoiceCommands[3]); Shot("words-command"); window.CloseOverlay();
            File.WriteAllText(store.TextRulesPath, "{ broken"); window.WordsChanged(); Top(); Shot("words-unreadable");
        }

        private static void Meetings()
        {
            string folder = Path.Combine(AppDataLocation.Root, "meetings");
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            store.Update(delegate(AppSettings s) { s.MeetingsDirectory = folder; s.ModelsDirectory = Models(false); });
            Go("Meetings"); Scroll("meetings-empty");
            string[] states = { MeetingManifest.StatusRecording, MeetingManifest.StatusFinished, MeetingManifest.StatusInterrupted, MeetingManifest.StatusFinished, MeetingManifest.StatusFinished, MeetingManifest.StatusFinished };
            for (int i = 0; i < states.Length; i++)
            {
                string one = Path.Combine(folder, "2026-07-" + (20 - i * 2) + "_10-0" + i); Directory.CreateDirectory(one);
                new MeetingManifest { Id = i.ToString(), Status = states[i], StartUtc = new DateTime(2026, 7, 20 - i * 2, 9, 3 * i, 0, DateTimeKind.Utc), DurationMs = 1000L * (735 + i * 1613) }.Save(Path.Combine(one, MeetingPaths.ManifestName));
                if (i > 0 && i != 3) File.WriteAllText(Path.Combine(one, MeetingPaths.MarkdownName), "# Invented meeting");
                File.WriteAllText(Path.Combine(one, MeetingPaths.SystemWavName), ""); File.WriteAllText(Path.Combine(one, MeetingPaths.TranscriptJsonlName), "");
            }
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = Models(true); s.MeetingCaptureAppOnly = true; s.MeetingCaptureApp = "chrome.exe"; s.MeetingDetection = true; });
            MeetingsPage page = (MeetingsPage)window.CurrentPage; page.Reload(); Pump(500);
            page.List.Loading(UiText.Say("meetings.loading")); Shot("meetings-loading"); page.Reload(); Pump(500);
            page.List.List.SelectedIndex = 1;
            Press(Find("meetings.allowClaude")); Scroll("meetings"); Shot("meetings", 1.5); Shot("meetings", 2);
            Press(Find("meetings.delete")); Shot("meetings-delete"); window.CloseOverlay();
            Size(700, 460); Shot("meetings-smallest"); Size(980, 690);
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = Models(false); }); window.CurrentPage.Reload(); Pump(400);
            window.Work.Run("meeting-speaker-model", "Starting the download", "The speaker labels model is checked and installed.", true, delegate(CancellationToken token) { window.Work.Report(new ModelDownloadProgress(DiarizationModelPin.Id, "", 71000000, 199000000, 11000000)); WaitHandle.WaitAny(new WaitHandle[] { token.WaitHandle }); token.ThrowIfCancellationRequested(); return null; }, UiText.Say("work.cancelled"));
            Pump(500); window.Go(SettingsPages.Meetings, "speakers"); Shot("meetings-download"); window.Go(SettingsPages.Home); Shot("home-download"); window.Go(SettingsPages.Meetings, "speakers");
            window.Work.Cancel(); Pump(500); Shot("meetings-download-stopped");
        }

        private static void Files()
        {
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = Path.Combine(AppDataLocation.Root, "nothing"); });
            Go("Files"); Pump(300); Shot("files-no-model");
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = Models(false); s.RuntimeDirectory = Runtime(); });
            window.CurrentPage.Reload(); Pump(300); Shot("files-empty");
            string folder = Path.Combine(AppDataLocation.Root, "recordings");
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            foreach (string name in new[] { "Interview with Alex.wav", "Lecture 3.wav", "Voice note.wav" }) Sound(Path.Combine(folder, name), name[0] == 'V' ? 4 : 75);
            File.WriteAllText(Path.Combine(folder, "Holiday.mp4"), "not a film");
            FilesPage page = (FilesPage)window.CurrentPage;
            page.Work.Add(new[] { "Interview with Alex.wav", "Holiday.mp4", "Lecture 3.wav", "Voice note.wav" }.Select(delegate(string n) { return Path.Combine(folder, n); })); page.List.List.SelectedIndex = 0; Shot("files-ready");
            hold.Reset(); Press(Find("files.start")); Shot("files-preparing"); Pump(1500); Shot("files-working"); Shot("files-working", 1.5);
            hold.Set(); for (int i = 0; i < 100 && page.Work.Running; i++) Pump(100); Scroll("files-done"); Shot("files-done");
            hold.Reset(); page.Work.Start(FileOutputFormats.Default, null); Pump(1000); page.Work.Cancel(); Shot("files-stopping"); hold.Set(); for (int i = 0; i < 100 && page.Work.Running; i++) Pump(100); Shot("files-stopped"); hold.Set();
            noMemory = true; page.Work.Start(FileOutputFormats.Default, null); Pump(500); Shot("files-no-memory"); noMemory = false;
            Size(700, 460); Shot("files-smallest");
        }

        private static void History()
        {
            Go("History"); Scroll("history-empty");
            TranscriptHistory history = new TranscriptHistory(store.HistoryPath, 200);
            foreach (string text in new[] { "Please send the notes to everyone before lunch.", "The new layout is ready for a first look. I moved the search box to the top and made the buttons larger.", "Dear Alex,\r\n\r\nthank you for the call this morning. I will come back to you with the numbers by Friday.\r\n\r\nBest wishes", "Can you ask cloud about the plan for next week?", "Remind me to water the plants.", "Let us use Kuber Netties for the test and keep the rest as it is.", "One more thing about the invoice: the address is still the old one." }) { history.Add(text); Pump(15); }
            using (UsageStats stats = new UsageStats(store.StatsPath)) { int[] words = { 320, 0, 540, 812, 95, 0, 0, 410, 388, 1240, 640, 120, 0, 0, 530, 720, 910, 300, 460, 0, 60, 880, 1010, 430, 390, 505, 0, 90, 640, 372 }; for (int i = 0; i < 30; i++) if (words[i] > 0) for (int part = 0; part < 4; part++) stats.Record(DateTime.Now.AddDays(i - 29), words[i] / 4, words[i], words[i] * 100); }
            window.CurrentPage.Reload(); Pump(200); Scroll("history"); Shot("history", 1.5); Shot("history", 2);
            HistoryPage page = (HistoryPage)window.CurrentPage;
            page.Search.Text = "plan"; Shot("history-search"); page.Search.Text = "zebra"; Shot("history-no-match"); page.Search.Text = "";
            page.List.List.SelectedIndex = 3; page.Preview.Select(12, 5); Press(Find("home.teachButton")); Shot("history-teach"); window.CloseOverlay();
            page.Preview.Select(12, 5); Press(Find("history.addWord")); Shot("history-add-word"); window.CloseOverlay();
            Press(Find("history.clear")); Shot("history-clear"); window.CloseOverlay();
            CheckBox keep = All<CheckBox>(window.CurrentPage)[0]; keep.IsChecked = false; Shot("history-turn-off"); window.CloseOverlay(); window.CurrentPage.Reload();
            Size(700, 460); Shot("history-smallest"); Size(980, 690);
            store.Update(delegate(AppSettings s) { s.KeepHistory = false; s.KeepStats = false; }); window.CurrentPage.Reload(); Scroll("history-off");
        }

        private static void Advanced()
        {
            hold.Reset();
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = Path.Combine(AppDataLocation.Root, "nothing"); });
            Go("Advanced"); Pump(400); Scroll("advanced-empty"); hold.Set();
            ProblemLog.Add(ProblemLog.PathIn(store.DataDirectory), new DateTime(2026, 7, 19, 8, 12, 0, DateTimeKind.Utc), "The microphone was in use by another program.");
            ProblemLog.Add(ProblemLog.PathIn(store.DataDirectory), new DateTime(2026, 7, 20, 14, 40, 0, DateTimeKind.Utc), "The speech engine stopped while it loaded the model, so it was started again. If this happens often, choose a smaller model.");
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = Models(true); s.RuntimeDirectory = Runtime(); s.LocalModelMode = LocalModelMode.Specific; s.LocalModelId = "gone-model"; });
            window.CurrentPage.Reload(); Pump(500); Scroll("advanced"); Shot("advanced", 1.5); Shot("advanced", 2);
            AdvancedPage page = (AdvancedPage)window.CurrentPage; page.Installed.List.SelectedIndex = 0;
            Press(Find("models.showAll")); Size(980, 1000); Top(); Shot("advanced-all-models"); Size(980, 690);
            Press(Find("models.delete")); Shot("advanced-delete"); window.CloseOverlay(); Press(Find("models.hideAll"));
            hold.Reset(); window.Work.Run("download-models", UiText.Say("models.choosing"), UiText.Say("models.readyToUse"), true, delegate(CancellationToken token) { hold.WaitOne(); return new ModelInstall.ModelActivation { Id = "example-model", Root = store.Current.ModelsDirectory }; }, "");
            Pump(200); Shot("advanced-choosing"); window.Work.Report(new ModelDownloadProgress(EmbeddedModelCatalog.Create().Entries.First(delegate(ModelEntry e) { return e.Kind == "model"; }).Id, "", 612000000, 1420000000, 23000000)); Pump(200); Shot("advanced-download"); hold.Set(); Pump(500); Shot("advanced-ready");
            window.Work.Run("download-models", "x", "x", false, delegate { throw new IOException("There is not enough space on the disk: the model needs 1.42 GB and 0.80 GB is free."); }, ""); Pump(400); Shot("advanced-failed");
            hold.Reset(); window.Go(SettingsPages.Advanced, "engine"); Press(Find("engine.test")); Shot("advanced-testing"); tested = new LocalOutcome { Ok = true, ModelId = "example-model", Backend = "vulkan", LoadMs = 1240, RunMs = 86 }; hold.Set(); Pump(300); Shot("advanced-tested");
            tested = new LocalOutcome { ModelId = "example-model", Error = AsrError.InsufficientMemory, Message = "The graphics card has too little free memory." }; Press(Find("engine.test")); Pump(300); Shot("advanced-test-failed");
            Size(700, 460); Top(); Shot("advanced-smallest");
        }

        private static Button Find(string text) { return All<Button>(window).Find(delegate(Button b) { return b.IsVisible && (b.Content as string) == UiText.Say(text); }); }

        // Model files of the right length that hold nothing and take no room on the disk.
        private static string Models(bool speakers)
        {
            string root = Path.Combine(AppDataLocation.Root, speakers ? "models-with-speakers" : "models");
            if (Directory.Exists(root)) return root;
            ModelStore models = new ModelStore(root);
            List<ModelEntry> entries = EmbeddedModelCatalog.Create().Entries.Where(ModelInstall.IsDownloadable).Where(delegate(ModelEntry e) { return e.Kind != DiarizationModelPin.Kind && e.Kind != VadModelPin.Kind; }).Take(2).ToList();
            if (speakers) entries.Add(EmbeddedModelCatalog.CreateDiarization());
            foreach (ModelEntry entry in entries)
            {
                string folder = models.ModelDirectory(entry.Id);
                RuntimeInstaller.CreatePrivateDirectory(folder, "model folder");
                ModelFile file = entry.Files[0];
                using (FileStream empty = File.Create(Path.Combine(folder, file.FileName)))
                {
                    int got;
                    if (!DeviceIoControl(empty.SafeFileHandle, 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out got, IntPtr.Zero)) throw new IOException("no sparse files here");
                    empty.SetLength(file.SizeBytes);
                }
                ModelStore.WriteMarker(folder, new InstallRecord { id = entry.Id, kind = entry.Kind, displayName = entry.DisplayName, family = entry.Family, runtime = entry.Runtime, catalogVersion = 2, installedUtc = new DateTime(2026, 7, 2, 9, 0, 0, DateTimeKind.Utc).ToString("o"), files = new[] { new InstalledFile { fileName = file.FileName, sizeBytes = file.SizeBytes, sha256 = file.Sha256 } } });
            }
            return root;
        }

        private static string Runtime()
        {
            string folder = Path.Combine(AppDataLocation.Root, "runtime");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "transcribe.dll"), "");
            return folder;
        }

        private static void Sound(string path, int seconds)
        {
            using (BinaryWriter wav = new BinaryWriter(File.Create(path)))
            {
                int bytes = seconds * 32000;
                wav.Write("RIFF".ToCharArray()); wav.Write(36 + bytes); wav.Write("WAVEfmt ".ToCharArray()); wav.Write(16); wav.Write((short)1); wav.Write((short)1); wav.Write(16000); wav.Write(32000); wav.Write((short)2); wav.Write((short)16); wav.Write("data".ToCharArray()); wav.Write(bytes);
                for (int i = 0; i < bytes / 2; i++) wav.Write((short)(9000 * Math.Sin(i * 0.08) * Math.Sin(i * 0.0007)));
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint code, IntPtr input, int inputSize, IntPtr result, int resultSize, out int got, IntPtr overlapped);

        private static ScrollViewer View() { return (ScrollViewer)window.CurrentPage.Parent; }

        private static void Top() { View().ScrollToTop(); Pump(60); }

        // The whole page, one picture for each window height.
        private static void Scroll(string name)
        {
            Size(980, 1000); Top();
            for (int i = 1; ; i++)
            {
                Shot(name + "-" + i);
                if (View().VerticalOffset >= View().ScrollableHeight - 1) break;
                View().ScrollToVerticalOffset(View().VerticalOffset + View().ViewportHeight - 40); Pump(60);
            }
            Size(980, 690); Top();
        }

        // The window and its data.

        private static void Open(double width, double height)
        {
            string data = Path.Combine(AppDataLocation.Root, "app");
            Directory.CreateDirectory(data);
            foreach (string file in Directory.GetFiles(data)) File.Delete(file);
            File.Delete(AppDataLocation.TextRulesPath);
            store = new SettingsStore(data);
            speech = new FakeSpeech(store);
            window = new SettingsWindow(store, speech) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false };
        }

        private static void Go(string name) { window.Go(SettingsPages.Get(SettingsPages.Find(name))); if (!window.IsVisible) window.Show(); Pump(150); }

        private static void Size(double width, double height) { window.Width = width; window.Height = height; Pump(100); }

        private static void Press(Button button) { button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); Pump(80); }

        internal static List<T> All<T>(DependencyObject root) where T : DependencyObject
        {
            List<T> found = new List<T>();
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T) found.Add((T)child);
                found.AddRange(All<T>(child));
            }
            return found;
        }

        private static void Shot(string name, double scale = 1)
        {
            Pump(60);
            FrameworkElement content = (FrameworkElement)window.Content;
            int width = (int)Math.Round(content.ActualWidth * scale), height = (int)Math.Round(content.ActualHeight * scale);
            TextOptions.SetTextFormattingMode(window, scale < 1.25 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
            Pump(30);
            RenderTargetBitmap picture = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            DrawingVisual back = new DrawingVisual();
            using (DrawingContext drawing = back.RenderOpen()) drawing.DrawRectangle(window.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            picture.Render(back);
            picture.Render(content);
            PngBitmapEncoder png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(picture));
            using (FileStream file = File.Create(Path.Combine(output, name + (scale == 1 ? "" : "@" + (int)(scale * 100)) + ".png"))) png.Save(file);
            count++;
        }

        // The frame is drawn by Windows, so this one comes from PrintWindow.
        private static void TitleBar(string name)
        {
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            using (System.Drawing.Bitmap picture = new System.Drawing.Bitmap((int)(window.ActualWidth * scale), (int)(window.ActualHeight * scale)))
            {
                using (System.Drawing.Graphics graphics = System.Drawing.Graphics.FromImage(picture))
                {
                    IntPtr target = graphics.GetHdc();
                    PrintWindow(handle, target, 2);
                    graphics.ReleaseHdc(target);
                }
                picture.Save(Path.Combine(output, name + ".png"));
            }
            count++;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);

        internal static void Pump(int milliseconds)
        {
            DispatcherFrame frame = new DispatcherFrame();
            DispatcherTimer timer = new DispatcherTimer(TimeSpan.FromMilliseconds(milliseconds), DispatcherPriority.Background, delegate { frame.Continue = false; }, Dispatcher.CurrentDispatcher);
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }
}
