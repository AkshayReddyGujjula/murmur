using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Murmur.App;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Update;
using Murmur.App.Settings;
using Murmur.App.SettingsUi;
using Murmur.App.Ui;
using Page = Murmur.App.SettingsUi.Page;

namespace Murmur.Tests.App
{
    // The WPF Settings window. Shown far off the screen and never activated; no microphone, model, tray or registry.
    internal static class SettingsUiTests
    {
        private static int checks;
        private static string root, copied;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        private sealed class Take : ITake
        {
            public event Action Started;
            public event Action<float> Level;
            public event Action<float[]> Finished;
            public event Action<string> Failed;
            internal float[] Sound;
            internal string Problem;
            public void Start(int recording, int mostMs, int quietMs) { if (Problem != null) { Failed(Problem); return; } Started(); Level(0.6f); }
            public void Stop() { Sound = Enumerable.Repeat(0.4f, 3200).ToArray(); Finished(Sound); }
            public void Dispose() { }
        }

        private sealed class Speech : SpeechSource
        {
            internal readonly List<string> Answers = new List<string>();
            internal Take Last;
            internal string Missing, Problem;
            internal bool Model = true, NoMic;
            internal int Asked;
            internal Speech(SettingsStore store) : base(store) { }
            internal override string Microphone(out bool missing) { missing = NoMic; return "Desk Microphone"; }
            internal override bool HasModel() { return Model; }
            internal override ITake NewTake() { return Last = new Take { Problem = Problem }; }
            internal override string Prepare(int recording) { if (recording != 0) Interlocked.Increment(ref Asked); return Missing; }
            internal override LocalOutcome Transcribe(float[] sound)
            {
                string answer = Answers[0];
                Answers.RemoveAt(0);
                return new LocalOutcome { Ok = answer.Length > 0, Text = answer, Message = answer.Length > 0 ? "" : "Murmur is busy with a dictation or meeting. Try again when it's done" };
            }
            public override void Dispose() { }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--tray-peer") return TrayPeer();
            root = Path.Combine(Path.GetTempPath(), "murmur-settings-ui-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            SettingsIpc.TrayOverride = delegate { return IntPtr.Zero; };
            HomePage.FakeAutostart(false);
            MeetingsPage.SkillPath = delegate { return Path.Combine(root, "skills", "murmur-meetings", "SKILL.md"); };
            MeetingsPage.ListApps = delegate { return new List<CaptureAppChoice> { new CaptureAppChoice { ExeName = "zoom.exe", DisplayName = "Zoom" }, new CaptureAppChoice { ExeName = "chrome.exe", DisplayName = "Chrome" } }; };
            MeetingsPage.Support = LoopbackSupportLevel.Supported;
            AdvancedPage.Hardware = delegate { return "Processor: Example"; };
            SettingsWindow.Clipboard = delegate(string text, bool secret) { copied = text; return null; };
            Look.Animate = false;
            try
            {
                Texts();
                Colours();
                Places();
                TeachingWithoutAWindow();
                SpeechThroughTheTray();
                SpeechFromAnotherProcess();
                AFreshStart();
                QuestionsKeepTheKeys();
                TheWindow();
                TeachAWord();
                FixAWord();
                TheBubbleStaysInside();
                EverySettingIsThere();
                EverySwitchIsSaved();
                TheWords();
                TheHistory();
                TheFiles();
                TheMeetings();
                TheAdvancedPage();
                Console.WriteLine("PASS: Settings window: texts, places, all seven pages, Teach a word, Fix a word, info bubble and speech messages (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
            }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }

        private static void Texts()
        {
            int settings = 0;
            foreach (string id in UiText.Ids)
            {
                settings++;
                SettingText text = UiText.Of(id);
                Check(text.Label.Length > 0 && text.What.Length > 0, id + " has a label and says what it does");
            }
            Check(settings >= 90, "every setting has its texts");
            string all = UiText.Read("Murmur.Texts");
            Check(all.IndexOf('\u2014') < 0 && all.IndexOf('!') < 0, "no em dashes and no exclamation marks");
            Check(UiText.Say("teach.step2.title", "word", "Claude") == "Say \"Claude\"", "names are filled in");
        }

        private static void Colours()
        {
            KeyValuePair<string, System.Drawing.Color>[] same = {
                Pair("Win", Theme.Window), Pair("Side", Theme.Sidebar), Pair("Card", Theme.Card), Pair("Raised", Theme.Raised), Pair("Line", Theme.Line), Pair("Line2", Theme.LineStrong),
                Pair("Ink", Theme.Text), Pair("Mut", Theme.Muted), Pair("On", Theme.OnText), Pair("Sel", Theme.Selection), Pair("Link", Theme.Link), Pair("Err", Theme.Error), Pair("Ok", Theme.Saved), Pair("Warn", Theme.Warning) };
            foreach (KeyValuePair<string, System.Drawing.Color> pair in same)
                Check(Look.Dark[pair.Key] == Color.FromRgb(pair.Value.R, pair.Value.G, pair.Value.B), pair.Key + " is the colour of the other windows");
        }

        private static KeyValuePair<string, System.Drawing.Color> Pair(string key, System.Drawing.Color colour) { return new KeyValuePair<string, System.Drawing.Color>(key, colour); }

        private static void Places()
        {
            foreach (string old in new string[] { "General", "Shortcuts", "Paste", "Engine", "Text", "Models", "Meetings", "Files", "History", "Stats", "About" })
                Check(SettingsPages.Get(SettingsPages.Find(old)) != null && StartupArguments.IsSettings(new string[] { "--settings", old }), "the old page name " + old + " still opens a page");
            Check(SettingsPages.Get(SettingsPages.Find("Models")).Page == SettingsPages.Advanced && SettingsPages.Get(SettingsPages.Find("Stats")).Page == SettingsPages.History, "old names lead to the new pages");
            Check(SettingsPages.Get(-1) == null && SettingsPages.Get(999) == null && SettingsPages.Find("nonsense") < 0, "anything else leads nowhere");
        }

        private static void TeachingWithoutAWindow()
        {
            TeachModel model = new TeachModel();
            model.SetWord("  Claude ");
            Check(model.Word == "Claude", "the word is trimmed");
            Check(!model.AddHeard("cloudy").Right && model.AddHeard("claude").Right && model.Spellings.Count == 1, "only mishearings are kept");
            model.AddHeard("cloudy");
            Check(model.Spellings.Count == 1 && model.MayTry, "the same mishearing counts once");
            model.AddHeard("more"); model.AddHeard("claud");
            Check(!model.MayTry, "five tries are the most");
            Check(!model.Spellings.Find(delegate(TeachModel.Spelling s) { return s.Text == "more"; }).On && model.Chosen().Count == 2, "a normal word starts off");
            string spelling;
            Check(model.AddTyped("  ", out spelling) == "teach.errors.emptyVariant" && model.AddTyped("CLAUDE.", out spelling) == "teach.errors.sameAsWord"
                && model.AddTyped("Claud", out spelling) == "teach.errors.duplicateVariant" && model.AddTyped("Klaud", out spelling) == null, "typed mishearings are checked");
            foreach (string key in new string[] { "teach.errors.emptyVariant", "teach.errors.sameAsWord", "teach.errors.duplicateVariant", "teach.errors.listFull" }) Check(UiText.Say(key).Length > 0, key);

            TeachModel phrase = new TeachModel();
            phrase.SetWord("Murmur");
            phrase.Phrase = "open Murmur";
            Check(phrase.AddHeard("open momo").Spelling == "momo" && phrase.Spellings[0].On, "in a phrase only the misheard word is taken");
            phrase.AddHeard("close the momo");
            Check(phrase.Spellings.Count == 2 && !phrase.Spellings[1].On, "a phrase that does not line up starts off");
            phrase.SetWord("Other");
            Check(phrase.Tries.Count == 0 && phrase.Spellings.Count == 0 && phrase.Phrase == null, "another word starts over");

            string rules = Path.Combine(root, "model-rules.json");
            int added;
            Check(model.Preview("ask cloudy about it", rules, new AppSettings()).Contains("Claude") && !File.Exists(rules), "the test shows the fix and writes nothing");
            Check(TeachModel.Save(rules, model.Word, model.Chosen(), "teach", out added) == null && added == 3, "saved");
            TextRules saved;
            Check(TextRules.TryLoad(rules, null, out saved) && saved.Vocabulary.Single().Term == "Claude" && saved.Vocabulary.Single().SoundsLike.Length == 3, "the rules file has the word");
            File.WriteAllText(rules, "{ broken");
            Check(TeachModel.Save(rules, "Claude", new string[] { "cloudy" }, "teach", out added) == UiText.Say("teach.errors.rulesUnreadable") && File.ReadAllText(rules) == "{ broken", "an unreadable file is never overwritten");
        }

        // The recording and its text, through real windows of this process.
        private static void SpeechThroughTheTray()
        {
            using (TrayMessageWindow tray = new TrayMessageWindow())
            using (HwndSource here = new HwndSource(new HwndSourceParameters("test") { ParentWindow = new IntPtr(-3), WindowStyle = 0 }))
            {
                short[] sound = { 1, -2, 32767, -32768 };
                int calls = 0;
                SettingsIpc.TrayOverride = delegate { return tray.Handle; };
                Check(SettingsIpc.AskPrepareSpeech(0) == SettingsIpc.SpeechMissing, "a tray without a model says so");
                int recorder = -1;
                tray.PrepareSpeech = delegate(int process, int recording) { recorder = recording; return SettingsIpc.SpeechReady; };
                int ended = -1;
                tray.ResumeShortcuts = delegate(int recording) { ended = recording; };
                SettingsIpc.Post(SettingsIpc.ResumeShortcuts, new IntPtr(77)); Pump(30);
                Check(ended == 77, "the end of a recording carries its number");
                Check(SettingsIpc.AskPrepareSpeech(77) == SettingsIpc.SpeechReady && recorder == 77, "a tray with a model says so and learns which recording comes");
                tray.Transcribe = delegate(IntPtr window, int number, short[] pcm) { calls++; };
                Check(!SettingsIpc.IsOurWindow(here.Handle) && !SettingsIpc.IsOurWindow(IntPtr.Zero), "a window of this very process is not another Murmur");
                Check(!SettingsIpc.SendSpeech(tray.Handle, here.Handle, 7, sound) && calls == 0, "audio is only taken from another Murmur process");
                using (SpeechSource source = new SpeechSource(new SettingsStore(root)))
                    Check(source.Prepare(0) == "teach.errors.modelMissing", "and only given to one: a window with the tray's title is not enough");
                Check(!SettingsIpc.SendSpeech(tray.Handle, here.Handle, 7, new short[16000 * 31]), "too long a recording is not sent");

                int gotNumber = 0; bool gotOk = false; string gotText = null; short[] gotSound = null;
                here.AddHook(delegate(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
                {
                    if (message != 0x004A) return IntPtr.Zero;
                    handled = true;
                    bool read = SettingsIpc.ReadSpeechReply(lParam, out gotNumber, out gotOk, out gotText) || SettingsIpc.ReadSpeech(lParam, out gotNumber, out gotSound);
                    return new IntPtr(read ? 1 : 0);
                });
                Check(SettingsIpc.SendSpeechReply(here.Handle, 8, true, "Zo\u00EB \U0001F600") && gotNumber == 8 && gotOk && gotText == "Zo\u00EB \U0001F600", "the text arrives whole");
                Check(SettingsIpc.SendSpeechReply(here.Handle, 9, false, null) && gotNumber == 9 && !gotOk && gotText == "", "a problem arrives too");
                Check(SettingsIpc.SendSpeech(here.Handle, IntPtr.Zero, 10, sound) && gotNumber == 10 && gotSound.SequenceEqual(sound), "the sound arrives whole");
                Check(!SettingsIpc.SendCopyData(here.Handle, new UIntPtr(0x4D525733u), new byte[6]), "a short answer is refused");
                SettingsIpc.TrayOverride = delegate { return IntPtr.Zero; };
                Check(SettingsIpc.AskPrepareSpeech(0) == 0, "no tray, no answer");
            }
        }

        // Another process of this exe plays the tray: the whole way there and back.
        private static int TrayPeer()
        {
            using (TrayMessageWindow tray = new TrayMessageWindow())
            {
                int answer = SettingsIpc.SpeechReady, recorder = 0;
                tray.PrepareSpeech = delegate(int process, int recording) { recorder = process; return answer; };
                tray.Transcribe = delegate(IntPtr window, int number, short[] pcm)
                {
                    ThreadPool.QueueUserWorkItem(delegate { SettingsIpc.SendSpeechReply(window, number, true, pcm.Length + " samples, " + pcm[1] + ", " + recorder); });
                };
                Console.WriteLine(tray.Handle.ToInt64());
                ThreadPool.QueueUserWorkItem(delegate
                {
                    for (string line; (line = Console.ReadLine()) != null; Console.WriteLine("ok")) answer = Int32.Parse(line);
                    Environment.Exit(0);   // with the test
                });
                Dispatcher.Run();
            }
            return 0;
        }

        private static void SpeechFromAnotherProcess()
        {
            System.Diagnostics.ProcessStartInfo info = new System.Diagnostics.ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "--tray-peer")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true };
            using (System.Diagnostics.Process peer = System.Diagnostics.Process.Start(info))
            try
            {
                IntPtr tray = new IntPtr(Int64.Parse(peer.StandardOutput.ReadLine()));
                SettingsIpc.TrayOverride = delegate { return tray; };
                using (SpeechSource source = new SpeechSource(new SettingsStore(root)))
                {
                    Check(source.Prepare(1) == null, "the tray's model is used");
                    int me = System.Diagnostics.Process.GetCurrentProcess().Id;
                    for (int i = 1; i <= 2; i++)
                    {
                        LocalOutcome outcome = null;
                        int length = i * 1600;
                        ThreadPool.QueueUserWorkItem(delegate { outcome = source.Transcribe(Enumerable.Repeat(0.5f, length).ToArray()); });
                        for (int wait = 0; wait < 250 && outcome == null; wait++) Pump(20);
                        Check(outcome != null && outcome.Ok && outcome.Text == length + " samples, 16384, " + me, "the text of recording " + i + " comes back");
                    }
                    string[] answers = { "teach.errors.noAnswer", null, "teach.errors.modelMissing", "teach.errors.busy" };
                    for (int i = 3; i >= 0; i--)
                    {
                        peer.StandardInput.WriteLine(i); peer.StandardOutput.ReadLine();
                        Check(source.Prepare(1) == answers[i], "answer " + i + " of the tray; a silent one is busy and no second model is loaded");
                    }
                }
            }
            finally { SettingsIpc.TrayOverride = delegate { return IntPtr.Zero; }; peer.StandardInput.Close(); if (!peer.WaitForExit(3000)) peer.Kill(); }
        }

        private static SettingsWindow Open(out Speech speech, double width = 980, double height = 690)
        {
            string data = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(data);
            SettingsStore store = new SettingsStore(data) { TextRulesPath = Path.Combine(data, "text-rules.json") };
            speech = new Speech(store);
            SettingsWindow window = new SettingsWindow(store, speech) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false };
            SettingsUiProgram.Open(window, 0);
            Pump(120);
            return window;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr window, string name);

        private static bool Busy(SettingsWindow window) { return GetProp(new WindowInteropHelper(window).Handle, SettingsIpc.BusyProperty) != IntPtr.Zero; }

        // Murmur.exe --settings <name> with no window open yet.
        private static void AFreshStart()
        {
            foreach (string name in SettingsPages.Names)
            {
                string data = Path.Combine(root, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(data);
                SettingsStore store = new SettingsStore(data) { TextRulesPath = Path.Combine(data, "text-rules.json") };
                SettingsWindow window = new SettingsWindow(store, new Speech(store)) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false, ShowInTaskbar = false };
                SettingsPages.Place place = SettingsPages.Get(SettingsPages.Find(name));
                SettingsUiProgram.Open(window, SettingsPages.Find(name)); Pump(60);
                bool view = place.Group == SettingsPages.TeachWord || place.Group == SettingsPages.FixWord;
                Check(window.CurrentPage != null && Texts(window).Contains(SettingsPages.Titles[place.Page]) && window.HasOverlay == view, "a fresh start with " + name);
                Check(Busy(window) == view, name + ": an update waits exactly while a view is open");
                if (view) { window.CloseOverlay(); Check(!Busy(window), "and no longer"); }
                window.Close();
            }
        }

        // The arrow keys must not reach the page behind a question.
        private static void QuestionsKeepTheKeys()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            window.Saved();
            TextBlock saved = All<TextBlock>(window).Single(delegate(TextBlock t) { return t.Text == "\u2713  Saved"; });
            Check(saved.Opacity == 1, "Saved is shown");
            window.Alert("That was not saved", "The disk is full."); Pump(30);
            Check(saved.Opacity == 0, "a failure never stands beside Saved");
            window.CloseOverlay();
            window.Confirm("Delete all?", "This cannot be undone.", "Delete", "Cancel", delegate { }); Pump(60);
            Button[] own = { Find(window, "Delete"), Find(window, "Cancel") };
            foreach (Button button in own)
                foreach (FocusNavigationDirection way in new FocusNavigationDirection[] { FocusNavigationDirection.Left, FocusNavigationDirection.Right, FocusNavigationDirection.Up, FocusNavigationDirection.Down })
                {
                    DependencyObject next = button.PredictFocus(way);
                    Check(next == null || own.Contains(next), way + " stays in the question");
                }
            window.FitTo(683, 344);
            Check(window.MinWidth == 683 && window.MinHeight == 344, "the smallest size fits a small screen");
            window.FitTo(1366, 720);
            Check(window.MinWidth == 700 && window.MinHeight == 460, "and is the usual one elsewhere");
            window.Close();
        }

        private static void TheWindow()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            SettingsStore store = window.Store;
            Check(window.Title == SettingsProgram.WindowTitle, "the title other parts look for");
            Check(Texts(window).Contains(UiText.Say("home.notRunning")), "without a tray Home says so");
            HomePage home = (HomePage)window.CurrentPage;
            HomePage.Patience = 2;
            home.WaitForMurmur(); home.Reload(); Pump(300);
            Check(Texts(window).Contains(UiText.Say("home.starting")), "Murmur is starting");
            Pump(2200);
            Check(Texts(window).Contains(UiText.Say("home.notStarted")) && Find(window, UiText.Say("home.notRunningButton")).IsVisible, "after a while it says what to do");
            HomePage.Patience = 25;
            home.WaitForMurmur();
            SettingsIpc.TrayOverride = delegate { return new IntPtr(-1); };
            Pump(1300);
            Check(Texts(window).Contains("Murmur is ready") && Texts(window).Any(delegate(string t) { return t.Contains("Desk Microphone"); }), "ready, with the microphone's name");
            speech.NoMic = true; window.CurrentPage.Reload(); Pump(120);
            Check(Texts(window).Contains(UiText.Say("home.noMicrophone")), "no microphone");
            speech.Model = false; window.CurrentPage.Reload(); Pump(120);
            Check(Texts(window).Contains(UiText.Say("home.noModel")), "no model");

            // Every setting has an info icon and a name for screen readers; every control can be reached.
            List<CheckBox> switches = All<CheckBox>(window);
            Check(switches.Count == 3 && All<InfoIcon>(window).Count == 6, "three switches, an info icon for each row");
            foreach (Control control in All<Control>(window).Where(delegate(Control c) { return c.Focusable && c.IsVisible && !(c is Window); }))
                Check(!String.IsNullOrEmpty(AutomationProperties.GetName(control)) || !String.IsNullOrEmpty(UIElementAutomationPeer.CreatePeerForElement(control) == null ? "" : UIElementAutomationPeer.CreatePeerForElement(control).GetName()), "a name for " + control.GetType().Name);

            CheckBox typing = switches[0], paste = switches[1];
            Check(typing.IsChecked == false && paste.IsChecked == false, "the defaults");
            typing.IsChecked = true;
            Check(AppSettings.Load(store.SettingsPath).LivePreview == LivePreviewMode.Both, "typing on keeps the words on the pill");
            typing.IsChecked = false;
            Check(AppSettings.Load(store.SettingsPath).LivePreview == LivePreviewMode.CaptionPill, "and off again");
            paste.IsChecked = true;
            Check(AppSettings.Load(store.SettingsPath).AutoPaste, "paste is saved at once");

            // The tray changes something meanwhile: it is neither lost nor hidden.
            AppSettings tray = AppSettings.Load(store.SettingsPath);
            tray.AutoPaste = false; tray.PillAlerts = false; tray.Save(store.SettingsPath);
            File.SetLastWriteTimeUtc(store.SettingsPath, DateTime.UtcNow.AddSeconds(3));
            typing.IsChecked = true;
            AppSettings now = AppSettings.Load(store.SettingsPath);
            Check(!now.AutoPaste && !now.PillAlerts && now.LivePreview == LivePreviewMode.Both, "one change is written, the tray's stay");
            window.CurrentPage.Reload();
            Check(paste.IsChecked == false, "the page shows the tray's change");

            ShortcutBox keys = All<ShortcutBox>(window).Single();
            Click(keys);
            Check(keys.IsRecording, "waiting for keys");
            keys.Key(0x11, false, 0x1D, true); keys.Key(0x4A, false, 0x24, true);
            Check(!keys.IsRecording && AppSettings.Load(store.SettingsPath).DictationShortcut.Label == "Ctrl+J", "Ctrl+J is saved");
            Click(keys); keys.Key(0x1B, false, 1, true);
            Check(!keys.IsRecording && keys.Binding.Label == "Ctrl+J", "Esc keeps the old keys");
            Click(keys); keys.Key(0x11, false, 0x1D, true); keys.Key(0x12, false, 0x38, true); keys.Key(0x4D, false, 0x32, true);
            Check(keys.Binding.Label == "Ctrl+J" && Texts(window).Any(delegate(string t) { return t.Contains("already"); }), "keys in use are refused with the reason");

            // A file that cannot be written: the switch goes back and the reason is shown.
            using (new FileStream(store.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read)) paste.IsChecked = true;
            Check(window.HasOverlay && paste.IsChecked == false, "a failed save is shown and undone");
            window.CloseOverlay();
            Check(!window.HasOverlay, "the message closes");
            SettingsIpc.TrayOverride = delegate { return IntPtr.Zero; };
            window.Width = 800; window.Height = 520; Pump(30);
            string data = store.DataDirectory;
            window.Close();
            SettingsWindow again = new SettingsWindow(new SettingsStore(data), new Speech(store));
            Check(again.Width == 800 && again.Height == 520, "the size is remembered");
            again.Close();
        }

        private static void TeachAWord()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            TeachView view = TeachView.Open(window, null);
            Pump(60);
            TextBox word = All<TextBox>(view)[0];
            Button next = Find(window, UiText.Say("teach.step1.nextButton"));
            Check(!next.IsEnabled, "Next waits for a word");
            word.Text = "Claude"; Check(next.IsEnabled, "Next is ready"); Click(next); Pump(30);
            speech.Answers.AddRange(new string[] { "Cloudy.", "", "More", "Claude" });
            Record(view, speech);
            Check(view.Model.Tries.Count == 1 && view.Model.Tries[0].Heard == "cloudy", "the first try is heard");
            Check(speech.Last.Sound.All(delegate(float s) { return s == 0; }), "the recording is wiped");
            Record(view, speech);
            Check(view.Model.Tries.Count == 1 && view.Speak.Status.StartsWith("Murmur is busy", StringComparison.Ordinal), "a failed try does not count and says why");
            Record(view, speech); Record(view, speech);
            Check(view.Model.Tries.Count == 3 && Texts(view).Contains(UiText.Say("teach.step2.doneTitle")), "three tries are enough");
            Click(Find(window, UiText.Say("teach.step2.nextButton"))); Pump(30);
            Check(view.Step == 2 && All<CheckBox>(view).Count == 2 && All<CheckBox>(view)[1].IsChecked == false, "the normal word starts off");
            All<CheckBox>(view)[1].IsChecked = true; view.Model.Spellings[1].On = true;
            Click(Find(window, UiText.Say("teach.step3.saveButton"))); Pump(30);
            Check(!File.Exists(window.Store.TextRulesPath) && Find(window, UiText.Say("teach.step3.commonWordConfirmYes")) != null, "a normal word needs a yes");
            Click(Find(window, UiText.Say("teach.step3.commonWordConfirmNo"))); Pump(30);
            Check(!view.Model.Spellings[1].On, "Leave it off turns it off");
            Click(Find(window, UiText.Say("teach.step3.saveButton"))); Pump(30);
            TextRules rules;
            Check(view.Step == 3 && TextRules.TryLoad(window.Store.TextRulesPath, null, out rules) && rules.Vocabulary.Single().SoundsLike.Single() == "cloudy", "only what is on is saved");
            window.CloseOverlay();

            speech.Problem = "teach.errors.micBlocked";
            view = TeachView.Open(window, "Murmur"); Pump(60);
            view.Speak.Press(); Pump(60);
            Check(view.Speak.State == SpeakPanel.Phase.Idle && view.Speak.Status == UiText.Say("teach.errors.micBlocked"), "a blocked microphone is explained");
            window.CloseOverlay();
            speech.Problem = null; speech.Missing = "teach.errors.busy"; speech.Asked = 0;
            view = TeachView.Open(window, "Murmur"); Pump(60);
            Check(view.Speak.Status == UiText.Say("teach.errors.busy") && view.Speak.RecordButton.IsEnabled, "during a dictation or meeting it says so");
            view.Speak.Press(); Pump(60);
            Check(speech.Asked == 1 && view.Speak.State == SpeakPanel.Phase.Idle && view.Speak.Status == UiText.Say("teach.errors.busy"), "Murmur is asked before each recording, and nothing is recorded");
            speech.Missing = null; view.Speak.Press(); Pump(60);
            Check(speech.Asked == 2 && view.Speak.State == SpeakPanel.Phase.Listening, "once it is free the same button records");
            window.CloseOverlay();

            // The phrase box: leaving it changes the title and keeps the page, so a click on a button is not lost.
            view = TeachView.Open(window, "Murmur"); Pump(60);
            All<CheckBox>(view).Single().IsChecked = true; Pump(60);
            TextBox phrase = All<TextBox>(view).Single();
            Button record = view.Speak.RecordButton;
            phrase.Text = "start Murmur now";
            phrase.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, phrase, null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });
            Check(view.Speak.RecordButton == record && view.Model.Phrase == "start Murmur now" && Texts(view).Any(delegate(string t) { return t.Contains("start Murmur now"); }), "a new phrase is taken over in place");
            window.CloseOverlay();

            speech.Missing = "teach.errors.modelMissing";
            view = TeachView.Open(window, "Murmur"); Pump(60);
            Check(!view.Speak.RecordButton.IsEnabled && view.Speak.Status == UiText.Say("teach.errors.modelMissing"), "without a model there is nothing to press");
            window.Close();
        }

        private static void Record(TeachView view, Speech speech)
        {
            view.Speak.Press();
            for (int i = 0; i < 100 && view.Speak.State == SpeakPanel.Phase.Starting; i++) Pump(10);
            Check(view.Speak.State == SpeakPanel.Phase.Listening, "listening");
            view.Speak.Press();
            Check(view.Speak.State == SpeakPanel.Phase.Checking, "checking");
            SpeakPanel panel = view.Speak;
            for (int i = 0; i < 100 && panel.State == SpeakPanel.Phase.Checking; i++) Pump(20);
            Pump(20);
        }

        private static void FixAWord()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            window.Store.Update(delegate(AppSettings s) { s.KeepHistory = false; });
            FixWordView view = FixWordView.Open(window, null); Pump(30);
            Check(Texts(view).Contains(UiText.Say("fix.errors.historyOff")), "history off is explained");
            window.CloseOverlay();
            window.Store.Update(delegate(AppSettings s) { s.KeepHistory = true; });
            view = FixWordView.Open(window, null); Pump(30);
            Check(Texts(view).Contains(UiText.Say("fix.errors.noRecentDictation")), "an empty history is explained");
            window.CloseOverlay();
            new TranscriptHistory(window.Store.HistoryPath, 25).Add("We use kuber netties, and git hub.");
            view = FixWordView.Open(window, null); Pump(30);
            Check(view.Words.Count == 7, "every word of the last dictation is a button");
            view.Pick(2); view.Pick(3);
            Check(view.Right.Text == "kuber netties" && view.Words[2].IsChecked == true && view.Words[3].IsChecked == true, "neighbours are marked together, without the comma");
            Button save = Find(window, UiText.Say("fix.fixButton"));
            Click(save);
            Check(view.Status == UiText.Say("fix.errors.sameWord"), "the same word is refused");
            view.Right.Text = "Kubernetes"; Click(save); Pump(30);
            TextRules rules;
            Check(TextRules.TryLoad(window.Store.TextRulesPath, null, out rules) && rules.Vocabulary.Single().Term == "Kubernetes" && rules.Vocabulary.Single().SoundsLike.Single() == "kuber netties", "the fix is saved as a word");
            view.Pick(0); view.Right.Text = "Us"; Click(save); Pump(30);
            Check(Find(window, UiText.Say("fix.commonWordConfirmYes")) != null, "a normal word needs a yes");
            window.Close();
        }

        private static void TheBubbleStaysInside()
        {
            Speech speech;
            foreach (Size size in new Size[] { new Size(980, 690), new Size(700, 460) })
            {
                SettingsWindow window = Open(out speech, size.Width, size.Height);
                FrameworkElement content = (FrameworkElement)window.Content;
                foreach (InfoIcon icon in All<InfoIcon>(window))
                {
                    window.Bubble.Pin(icon); window.UpdateLayout();
                    Rect at = window.Bubble.TransformToAncestor(content).TransformBounds(new Rect(window.Bubble.RenderSize));
                    Check(at.Left >= 0 && at.Top >= 0 && at.Right <= content.ActualWidth && at.Bottom <= content.ActualHeight, "no edge cuts off " + icon.About.Label);
                    window.Bubble.Pin(icon);
                    Check(window.Bubble.Shown == null, "a second click closes it");
                }
                window.Close();
            }
        }

        // Pages.

        private static Page Show(SettingsWindow window, int page) { window.Go(page); Pump(150); return window.CurrentPage; }

        private static void EverySettingIsThere()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            window.Store.Update(delegate(AppSettings s) { s.LocalModelMode = LocalModelMode.Specific; s.MeetingCaptureAppOnly = true; });
            HashSet<string> shown = new HashSet<string> { "home-try-it-now" };   // in its own view
            List<string> ids = UiText.Ids.ToList();
            for (int page = 0; page < SettingsPages.Titles.Length; page++)
            {
                foreach (double width in new double[] { 980, 700 })
                {
                    window.Width = width; window.Height = width == 700 ? 460 : 690;
                    Page now = Show(window, page);
                    foreach (InfoIcon icon in All<InfoIcon>(now)) shown.Add(ids.First(delegate(string id) { return UiText.Of(id) == icon.About; }));
                    foreach (WrapLabel label in All<WrapLabel>(now).Where(delegate(WrapLabel l) { return l.IsVisible; }))
                        Check(label.ActualWidth >= 130, SettingsPages.Titles[page] + ": room for a label and its icon in " + width + ": " + label.ActualWidth);
                    foreach (FrameworkElement control in All<FrameworkElement>(now).Where(delegate(FrameworkElement c) { return c.IsVisible && c.Focusable && c is Control; }))
                    {
                        Rect at = control.TransformToAncestor(now).TransformBounds(new Rect(control.RenderSize));
                        Check(at.Left >= -4 && at.Right <= now.ActualWidth + 4, SettingsPages.Titles[page] + ": nothing is cut off at the side in " + width + ": " + AutomationProperties.GetName(control));
                        AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(control);
                        Check(!String.IsNullOrEmpty(AutomationProperties.GetName(control)) || (peer != null && !String.IsNullOrEmpty(peer.GetName())), SettingsPages.Titles[page] + ": a name for " + control.GetType().Name);
                    }
                }
            }
            string missing = String.Join(", ", ids.Where(delegate(string id) { return !shown.Contains(id); }).ToArray());
            Check(missing.Length == 0, "every setting is on a page with its info icon, but not: " + missing);
            foreach (string name in SettingsPages.Names)
            {
                SettingsPages.Place place = SettingsPages.Get(SettingsPages.Find(name));
                window.Go(place); Pump(20);
                Check(window.CurrentPage != null && (place.Group == null || window.HasOverlay || window.CurrentPage.FindGroup(place.Group) != null), "the place " + name + " is there");
                while (window.HasOverlay) window.CloseOverlay();
            }
            // A list above the group that is loaded later changes the height.
            window.Go(SettingsPages.Get(SettingsPages.Find("Engine"))); Pump(20);
            AdvancedPage advanced = (AdvancedPage)window.CurrentPage;
            FrameworkElement group = advanced.FindGroup("engine");
            Func<double> top = delegate { window.UpdateLayout(); Pump(20); return group.TransformToAncestor((Visual)advanced.Parent).Transform(new Point()).Y; };
            double before = top();
            advanced.Installed.Height = advanced.Installed.ActualHeight + 90;
            Check(Math.Abs(top() - before) < 2, "the group stays in sight when a list above it grows: " + before + ", " + top());
            ((ScrollViewer)advanced.Parent).ScrollToVerticalOffset(0); Pump(20);
            advanced.Installed.Height = Double.NaN;
            Check(top() > 100 && ((ScrollViewer)advanced.Parent).VerticalOffset == 0, "and the page is left alone once the user scrolled");
            window.Close();
        }

        // Each switch, choice and number is written at once, changes nothing else and can be put back.
        private static void EverySwitchIsSaved()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            string ini = window.Store.SettingsPath, rules = window.Store.TextRulesPath;
            window.Store.Update(delegate(AppSettings s) { s.AutoPaste = true; s.PasteInto = PasteDestination.OriginalWindow; s.LivePreview = LivePreviewMode.Both; s.MeetingDetection = true; s.MeetingCaptureAppOnly = true; s.MeetingCaptureApp = "zoom.exe"; s.LocalModelMode = LocalModelMode.Specific; });
            new TextRules { UseVoiceCommands = true }.Save(rules);
            window.WordsChanged();
            Func<string> all = delegate { return File.ReadAllText(ini) + File.ReadAllText(rules) + (File.Exists(Path.Combine(window.Store.DataDirectory, "update.ini")) ? File.ReadAllText(Path.Combine(window.Store.DataDirectory, "update.ini")) : ""); };
            int switches = 0, choices = 0, numbers = 0;
            foreach (int page in new int[] { SettingsPages.Home, SettingsPages.Dictation, SettingsPages.Words, SettingsPages.Meetings, SettingsPages.History, SettingsPages.Advanced })
            {
                Page now = Show(window, page);
                foreach (CheckBox box in All<CheckBox>(now).Where(delegate(CheckBox b) { return b.IsVisible && b.IsEnabled && b.Focusable; }))
                {
                    string name = AutomationProperties.GetName(box) + box.Content, before = all();
                    bool? was = box.IsChecked;
                    if (name == UiText.Of("home-start-with-windows").Label) continue;
                    box.IsChecked = !was; Pump(5);
                    if (window.HasOverlay) { Click(All<Button>(window).Last(delegate(Button b) { return b.IsVisible && (b.Content as string) != "Cancel" && (b.Content as string) != UiText.Say("stats.offNo") && b.IsEnabled; })); Pump(5); }
                    Check(all() != before && box.IsChecked == !was, "switching is saved: " + name);
                    box.IsChecked = was; Pump(5);
                    while (window.HasOverlay) window.CloseOverlay();
                    Check(box.IsChecked == was, "and back: " + name);
                    switches++;
                }
                foreach (ComboBox box in All<ComboBox>(now).Where(delegate(ComboBox b) { return b.IsVisible && b.IsEnabled && b.Items.Count > 1; }))
                {
                    int was = box.SelectedIndex;
                    HashSet<string> written = new HashSet<string>();
                    for (int i = 0; i < box.Items.Count; i++) { box.SelectedIndex = i; Pump(5); written.Add(File.ReadAllText(ini)); }
                    Check(written.Count == box.Items.Count - (AutomationProperties.GetName(box) == UiText.Of("shortcut-preset").Label ? 1 : 0), "each choice is saved (" + written.Count + " of " + box.Items.Count + "): " + AutomationProperties.GetName(box));
                    box.SelectedIndex = was; Pump(5);
                    Check(box.SelectedIndex == was, "and back: " + AutomationProperties.GetName(box));
                    choices++;
                }
                foreach (NumberBox box in All<NumberBox>(now).Where(delegate(NumberBox b) { return b.IsEnabled; }))
                {
                    string before = File.ReadAllText(ini);
                    int was = box.Value;
                    RepeatButton[] steps = All<RepeatButton>(box).ToArray();
                    typeof(ButtonBase).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(steps[steps.Length - 1], null);
                    Check(box.Value > was && File.ReadAllText(ini) != before, "a number is saved: " + was);
                    numbers++;
                }
            }
            Check(switches >= 24 && choices >= 10 && numbers >= 6, "all were tried: " + switches + ", " + choices + ", " + numbers);
            window.Close();
        }

        private static void TheWords()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            string path = window.Store.TextRulesPath;
            WordsPage page = (WordsPage)Show(window, SettingsPages.Words);
            ListPanel list = page.Of(WordKind.Vocabulary);
            WordEntryView view = WordEntryView.Open(window, WordKind.Vocabulary, null); Pump(20);
            view.First.Text = "Kubernetes"; view.Second.Text = "kuber netties; cooper net ease";
            Click(Find(window, UiText.Say("words.addButton"))); Pump(30);
            TextRules rules;
            Check(!window.HasOverlay && TextRules.TryLoad(path, null, out rules) && rules.Vocabulary.Single().SoundsLike.Length == 2 && list.List.Items.Count == 1, "a word is added with two spellings");
            list.List.SelectedIndex = 0; list.Toggle(list.Selected); Pump(20);
            Check(TextRules.TryLoad(path, null, out rules) && !rules.Vocabulary.Single().Enabled, "its switch is saved");
            window.UpdateLayout();
            ((System.Windows.Automation.Provider.IToggleProvider)UIElementAutomationPeer.CreatePeerForElement(All<CheckBox>(list).Single()).GetPattern(PatternInterface.Toggle)).Toggle(); Pump(20);
            Check(TextRules.TryLoad(path, null, out rules) && rules.Vocabulary.Single().Enabled && All<CheckBox>(list).Single().IsChecked == true, "also when a screen reader switches it");
            list.Remove(); Pump(20);
            while (window.HasOverlay) { Click(All<Button>(window).Last(delegate(Button b) { return b.IsVisible && (b.Content as string) != "Cancel"; })); Pump(20); }
            Check(TextRules.TryLoad(path, null, out rules) && rules.Vocabulary.Count == 0 && list.Empty != null, "and it is deleted");
            RowsAreFoundByWhatTheySay(window, page);
            File.WriteAllText(path, "{ broken"); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5)); window.WordsChanged(); Pump(20);
            Check(Texts(window).Contains(UiText.Say("words.unreadable")), "an unreadable file is explained");
            Check(!window.SaveRules(delegate(TextRules r) { r.UseVoiceCommands = true; return null; }) && File.ReadAllText(path) == "{ broken", "and never overwritten");
            window.Close();
        }

        private static int later = 10;

        // The tray or a text editor changes the file while the lists or an entry are on screen.
        private static void Outside(SettingsWindow window, Action<TextRules> change)
        {
            TextRules rules;
            Check(TextRules.TryLoad(window.Store.TextRulesPath, null, out rules), "readable");
            change(rules);
            rules.Save(window.Store.TextRulesPath);
            File.SetLastWriteTimeUtc(window.Store.TextRulesPath, DateTime.UtcNow.AddSeconds(later++));
        }

        private static string All(SettingsWindow window, WordKind kind)
        {
            TextRules rules;
            Check(TextRules.TryLoad(window.Store.TextRulesPath, null, out rules), "readable");
            return String.Join(",", WordEntry.List(rules, kind).Cast<object>().Select(delegate(object r) { return new WordEntry(kind, r).First; }));
        }

        private static void RowsAreFoundByWhatTheySay(SettingsWindow window, WordsPage page)
        {
            foreach (WordKind kind in new WordKind[] { WordKind.Vocabulary, WordKind.Replacement, WordKind.Snippet })
            {
                Outside(window, delegate(TextRules r)
                {
                    foreach (string name in new string[] { "Alpha", "Beta", "Gamma", "Delta" })
                        if (kind == WordKind.Vocabulary) r.Vocabulary.Add(new VocabularyRule { Term = name, SoundsLike = new string[0] });
                        else if (kind == WordKind.Replacement) r.Replacements.Add(new ReplacementRule { From = name, To = "x", Enabled = true });
                        else r.Snippets.Add(new SnippetRule { Trigger = name, Text = "x" });
                });
                window.WordsChanged(); Pump(20);
                ListPanel list = page.Of(kind);
                WordEntryView view = WordEntryView.Open(window, kind, list.List.Items[1]); Pump(20);
                Outside(window, delegate(TextRules r) { WordEntry.List(r, kind).RemoveAt(0); });
                window.WordsChanged();   // as after a look at another window
                view.First.Text = "Better"; Click(Find(window, UiText.Say("words.saveButton"))); Pump(20);
                Check(!window.HasOverlay && All(window, kind) == "Better,Gamma,Delta", kind + ": the edited row is changed, not the one at its old place");

                view = WordEntryView.Open(window, kind, list.List.Items[1]); Pump(20);
                Outside(window, delegate(TextRules r) { WordEntry.List(r, kind).RemoveAt(1); });
                for (int i = 0; i < 2; i++)
                {
                    view.First.Text = "Wrong"; Click(Find(window, UiText.Say("words.saveButton"))); Pump(20);
                    Check(window.HasOverlay && view.Problem == UiText.Say("words.changedMeanwhile") && All(window, kind) == "Better,Delta", kind + ": a row that is gone is refused each time");
                }
                window.CloseOverlay(); Pump(20);

                // A failed Add reads the file again; the rows on screen still work.
                view = WordEntryView.Open(window, kind, null); Pump(20);
                using (new FileStream(window.Store.TextRulesPath, FileMode.Open, FileAccess.Read, FileShare.Read)) { view.First.Text = "New"; view.Second.Text = "x"; Click(Find(window, UiText.Say("words.addButton"))); }
                Check(window.HasOverlay && view.Problem.Length > 0, kind + ": a failed Add says so");
                window.CloseOverlay(); Pump(20);
                view = WordEntryView.Open(window, kind, list.List.Items[1]); Pump(20);
                view.First.Text = "Last"; Click(Find(window, UiText.Say("words.saveButton"))); Pump(20);
                Check(!window.HasOverlay && All(window, kind) == "Better,Last", kind + ": Edit works after a failed Add");

                list.List.SelectedIndex = 1;
                Outside(window, delegate(TextRules r) { WordEntry.List(r, kind).RemoveAt(0); });
                list.Remove(); Pump(20);
                Check(!window.HasOverlay && All(window, kind) == "", kind + ": Remove takes the chosen row, wherever it is now");
            }
        }

        private static void TheHistory()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            SettingsStore store = window.Store;
            TranscriptHistory history = new TranscriptHistory(store.HistoryPath, 25);
            foreach (string text in new string[] { "Water the plants.", "Ask cloud about it.\r\nToday.", "Send the plan." }) { history.Add(text); Thread.Sleep(3); }
            HistoryPage page = (HistoryPage)Show(window, SettingsPages.History);
            Check(page.List.List.Items.Count == 3 && page.Preview.Text == "Send the plan.", "the newest is shown first");
            page.Search.Text = "PLAN"; Check(page.List.List.Items.Count == 2, "search ignores capitals");
            page.Search.Text = "zebra"; Check(page.List.Empty == UiText.Say("history.noMatch"), "nothing found is said");
            page.Search.Text = ""; page.List.List.SelectedIndex = 1;
            Click(Find(page, UiText.Say("history.copy"))); Check(copied == "Ask cloud about it.\r\nToday.", "Copy takes the whole text");
            page.Preview.Select(4, 5); System.Windows.Input.ApplicationCommands.Copy.Execute(null, page.Preview); Check(copied == "cloud", "Ctrl+C in the text goes the same way");
            Click(Find(page, UiText.Say("history.addWord"))); Pump(20);
            Check(All<TextBox>(window).Any(delegate(TextBox t) { return t.IsVisible && t.Text == "cloud" && t != page.Preview; }), "the marked word is what was heard"); window.CloseOverlay();
            page.Preview.Select(4, 5); Click(Find(page, UiText.Say("home.teachButton"))); Pump(20);
            Check(All<TeachView>(window).Single().Step == 0 && All<TextBox>(All<TeachView>(window).Single())[0].Text == "cloud", "Teach a word starts with it, still to be corrected"); window.CloseOverlay();
            history.Add("Meanwhile."); File.SetLastWriteTimeUtc(store.HistoryPath, DateTime.UtcNow.AddSeconds(3)); page.Returned();
            Check(page.List.List.Items.Count == 4 && page.Preview.Text.StartsWith("Ask cloud", StringComparison.Ordinal), "a new dictation appears and the chosen one stays");
            page.List.Remove(); Pump(20);
            Check(page.List.List.Items.Count == 3 && new TranscriptHistory(store.HistoryPath, 25).Items.Count == 3, "Delete removes one");
            CheckBox keep = All<CheckBox>(page)[0];
            keep.IsChecked = false; Pump(20); window.CloseOverlay(); Pump(20);
            Check(keep.IsChecked == true && AppSettings.Load(store.SettingsPath).KeepHistory && File.Exists(store.HistoryPath), "Esc leaves history on");
            keep.IsChecked = false; Pump(20); Click(Find(window, UiText.Say("history.offYes"))); Pump(20);
            Check(!AppSettings.Load(store.SettingsPath).KeepHistory && !File.Exists(store.HistoryPath) && page.List.Empty == UiText.Say("history.off"), "turning it off deletes what was kept");

            using (UsageStats stats = new UsageStats(store.StatsPath)) stats.Record(DateTime.Now, 120, 600, 60000);
            page.Reload();
            Check(Texts(page).Contains("120") && Texts(page).Contains("120 words/min") && Texts(page).Contains("2 min"), "the totals are shown");
            Click(Find(page, UiText.Say("stats.reset"))); Pump(20); Click(Find(window, UiText.Say("stats.reset"))); Pump(20);
            Check(!File.Exists(store.StatsPath), "Reset deletes them");
            Check(HistoryPage.Duration(59000) == "59 sec" && HistoryPage.Duration(3600000) == "1 h" && HistoryPage.Duration(5400000) == "1 h 30 min", "times read well");
            window.Close();
        }

        private sealed class Engine : IFileTranscriber
        {
            internal bool Ready = true, Stopped;
            internal readonly ManualResetEvent Go = new ManualResetEvent(true);
            public bool IsReady(out string reason) { reason = Ready ? "" : "No model"; return Ready; }
            public FileTranscribeOutcome Transcribe(short[] sound, string[] vocabulary) { Go.WaitOne(5000); return Stopped ? new FileTranscribeOutcome { Cancelled = true } : new FileTranscribeOutcome { Ok = true, Text = "Hello from a file." }; }
            public void Cancel() { Stopped = true; Go.Set(); }
        }

        private static void TheFiles()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            FilesPage page = (FilesPage)Show(window, SettingsPages.Files);
            string folder = Path.Combine(root, "files"), texts = Path.Combine(root, "texts");
            Directory.CreateDirectory(folder); Directory.CreateDirectory(texts);
            string good = Path.Combine(folder, "good.wav"), bad = Path.Combine(folder, "bad.wav");
            Tone(good); File.WriteAllText(bad, "no sound");
            page.Work.Add(new string[] { good, good.ToUpperInvariant(), Path.Combine(folder, "missing.wav"), bad });
            Check(page.Work.Items.Count == 2 && page.List.List.Items.Count == 2, "a file is only added once and only when it exists");
            Check(!Find(page, UiText.Say("files.start")).IsEnabled && Texts(page).Contains(UiText.Say("files.noModel")), "without a model it says so and does not start");
            Engine engine = new Engine();
            string problem = null; int stopped = 0;
            FileWork.OpenEngine = delegate { return new FileWork.Engine { Transcriber = engine, Problem = problem, Stop = delegate { stopped++; } }; };
            page.Work.Start(FileOutputFormats.Default | FileOutputFormats.Srt, texts); Wait(page.Work);
            Check(page.Work.Items[0].State == "done" && page.Work.Items[1].State == "failed" && page.Work.Items[1].Problem.Length > 0 && stopped == 1, "one done, one failed with its reason, the model is let go");
            Check(Directory.GetFiles(texts).Length == 3 && page.Work.LastResult.EndsWith(".md", StringComparison.Ordinal) && File.ReadAllText(page.Work.LastResult).Contains("Hello from a file"), "three formats, the readable one opens");
            Check(page.Work.Text == UiText.Say("files.someDone", "done", "1", "count", "2"), "the end says how many");
            string late = Path.Combine(folder, "late.wav"); Tone(late);
            engine.Go.Reset(); page.Work.Start(FileOutputFormats.Txt, texts); Pump(400); page.Work.Add(new string[] { late }); Check(page.List.List.Items.Count == 3, "files can be added during a run");
            engine.Go.Set(); Wait(page.Work); Check(page.Work.Items[2].State == "queued", "and wait for the next one");
            page.Work.Remove(new object[] { page.Work.Items[2] });
            engine.Go.Reset(); page.Work.Start(FileOutputFormats.Txt, texts); Pump(400); page.Work.Cancel(); Wait(page.Work);
            Check(page.Work.Items.All(delegate(FileItem i) { return i.State == "cancelled"; }) && page.Work.Text == UiText.Say("files.cancelled"), "Cancel stops all");
            engine.Stopped = false; engine.Go.Set(); engine.Ready = false; page.Work.Start(FileOutputFormats.Txt, texts); Wait(page.Work);
            Check(page.Work.Items[0].State == "failed" && page.Work.Items[1].State == "skipped", "without an engine the rest is skipped");
            problem = "Not enough memory"; page.Work.Start(FileOutputFormats.Txt, texts); Wait(page.Work);
            Check(page.Message == problem && All<TextBlock>(page).Exists(delegate(TextBlock t) { return t.Text == UiText.Say("files.notStarted"); }) && !All<TextBlock>(page).Exists(delegate(TextBlock t) { return t.Text.EndsWith(UiText.Say("files.ready"), StringComparison.Ordinal); }), "too little memory is said before anything starts, and nothing says Ready");
            Check(FileWork.PrimaryOutput(new List<string> { "a.srt", "a.txt" }) == "a.txt" && FileWork.PrimaryOutput(new List<string>()) == null, "which file is opened");
            Check(FileWork.Describe(new FileTranscriptionProgress { Stage = "Transcribing", ChunksDone = 3, ChunksTotal = 9, Eta = TimeSpan.FromSeconds(200) }) == "Turning speech into text, part 3 of 9. About 4 minutes left", "progress in words");
            page.List.List.SelectAll(); page.List.Remove(); Check(page.Work.Items.Count == 0, "Remove empties the list");
            window.Close();
        }

        private static void Wait(FileWork work) { for (int i = 0; i < 400 && work.Running; i++) Pump(25); Check(!work.Running, "the files end"); }

        private static void Tone(string path)
        {
            using (BinaryWriter wav = new BinaryWriter(File.Create(path)))
            {
                int bytes = 64000;
                wav.Write("RIFF".ToCharArray()); wav.Write(36 + bytes); wav.Write("WAVEfmt ".ToCharArray()); wav.Write(16); wav.Write((short)1); wav.Write((short)1); wav.Write(16000); wav.Write(32000); wav.Write((short)2); wav.Write((short)16); wav.Write("data".ToCharArray()); wav.Write(bytes);
                for (int i = 0; i < bytes / 2; i++) wav.Write((short)(9000 * Math.Sin(i * 0.08)));
            }
        }

        private static void TheMeetings()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            string folder = Path.Combine(root, "meetings");
            window.Store.Update(delegate(AppSettings s) { s.MeetingsDirectory = folder; });
            MeetingsPage page = (MeetingsPage)Show(window, SettingsPages.Meetings); Pump(200);
            Check(page.List.Empty != null && !page.List.IsLoading, "no meetings is said");
            string[] states = { MeetingManifest.StatusFinished, MeetingManifest.StatusRecording };
            for (int i = 0; i < 2; i++)
            {
                string one = Path.Combine(folder, "m" + i); Directory.CreateDirectory(one);
                new MeetingManifest { Id = "m" + i, Status = states[i], StartUtc = new DateTime(2026, 7, 1 + i, 9, 0, 0, DateTimeKind.Utc), DurationMs = 61000 }.Save(Path.Combine(one, MeetingPaths.ManifestName));
            }
            File.WriteAllText(Path.Combine(folder, "m0", MeetingPaths.MarkdownName), "# Test");
            page.Returned(); Pump(300);
            Check(page.List.List.Items.Count == 2, "both are listed");
            page.List.List.SelectedIndex = 0;
            Check(!Find(page, UiText.Say("meetings.delete")).IsEnabled && !Find(page, UiText.Say("meetings.openTranscript")).IsEnabled, "one that is being recorded cannot be deleted");
            page.List.List.SelectedIndex = 1;
            Check(Find(page, UiText.Say("meetings.delete")).IsEnabled && Find(page, UiText.Say("meetings.openTranscript")).IsEnabled && !Find(page, UiText.Say("meetings.label")).IsEnabled, "a finished one can, and labels need their model");
            string skill = MeetingsPage.SkillPath();
            Click(Find(page, UiText.Say("meetings.allowClaude"))); Pump(20);
            Check(ClaudeSkill.IsInstalled(skill) && File.ReadAllText(skill).Contains(folder), "Claude Code is told the folder");
            Click(Find(page, UiText.Say("meetings.removeClaude"))); Pump(20);
            Check(!File.Exists(skill), "and access is taken back");
            window.Close();
        }

        private static void TheAdvancedPage()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            SettingsStore store = window.Store;
            string models = Path.Combine(root, "models"); Directory.CreateDirectory(models);
            store.Update(delegate(AppSettings s) { s.ModelsDirectory = models; });
            string problems = ProblemLog.PathIn(store.DataDirectory), update = Path.Combine(store.DataDirectory, "update.ini");
            File.WriteAllText(update, "AutoCheck=0\r\n");
            for (int i = 0; i < 3; i++) ProblemLog.Add(problems, new DateTime(2026, 7, 1, 9, i, 0, DateTimeKind.Utc), "Problem " + i);
            AdvancedPage page = (AdvancedPage)Show(window, SettingsPages.Advanced); Pump(250);
            Check(Texts(page).Contains("Processor: Example") && page.Installed.Empty == UiText.Say("models.none"), "this PC and no models");
            Check(File.ReadAllText(update) == "AutoCheck=0\r\n", "showing the update choice writes nothing");
            Check(page.Problems.List.Items.Count == 3, "the problems are listed");
            Click(Find(page.Problems, UiText.Say("history.copy")));
            Check(copied.Split('\n').Length == 4 && copied.Contains("\tProblem 0\r\n"), "Copy takes all problems");
            Click(Find(page.Problems, UiText.Say("problems.clear"))); Check(page.Problems.Empty == UiText.Say("problems.none") && !File.Exists(problems), "Clear empties the list and the file");

            AdvancedPage.SelfTest = delegate(LocalEngineConfig config, string data) { Check(config.ModelsRoot == models, "the test uses these settings"); return new LocalOutcome { Ok = true, ModelId = "m", Backend = "cpu", LoadMs = 10, RunMs = 5 }; };
            Click(Find(page, UiText.Say("engine.test"))); Check(page.TestText == UiText.Say("engine.testWait"), "the test shows that it runs"); Pump(150);
            Check(page.TestText.StartsWith("OK: m on CPU", StringComparison.Ordinal), "and how it went");
            AdvancedPage.SelfTest = delegate { throw new IOException("broken"); };
            Click(Find(page, UiText.Say("engine.test"))); Pump(150); Check(page.TestText.Contains("broken"), "a failure too");

            // A download goes on while another page is open, and its model is only used when asked for.
            ManualResetEvent go = new ManualResetEvent(false);
            window.Work.Run("download-models", "Starting", "Ready", true, delegate { go.WaitOne(5000); return new ModelInstall.ModelActivation { Id = "new-model", Root = models }; }, "Stopped");
            Check(!Find(page, UiText.Say("models.recommended")).IsEnabled, "one download at a time");
            window.Go(SettingsPages.Home); window.Work.Report("Half", 500); Pump(60);
            Check(Texts(window).Contains("Half") && Texts(window).Contains("50 %"), "Home shows it");
            go.Set(); Pump(150);
            Check(!window.Work.Busy && !Texts(window).Contains("Half") && store.Current.LocalModelId != "new-model", "it ends there and changes no setting");
            window.Go(SettingsPages.Advanced); Click(Find(page, UiText.Say("models.use"))); Pump(50);
            Check(AppSettings.Load(store.SettingsPath).LocalModelId == "new-model" && AppSettings.Load(store.SettingsPath).LocalModelMode == LocalModelMode.Specific && window.Work.Ready == null, "Use this model chooses it");
            window.Work.Run("download-models", "Starting", "Ready", true, delegate(CancellationToken token) { token.WaitHandle.WaitOne(5000); token.ThrowIfCancellationRequested(); return null; }, "Stopped");
            window.Work.Cancel(); Pump(150); Check(window.Work.Text == "Stopped" && !window.Work.Failed, "Cancel stops it");
            window.Work.Run("download-models", "Starting", "Ready", false, delegate { return new ModelInstall.ModelActivation { Id = "other", Root = models }; }, null); Pump(150);
            string elsewhere = Path.Combine(root, "elsewhere"); Directory.CreateDirectory(elsewhere);
            store.Update(delegate(AppSettings s) { s.RuntimeDirectory = elsewhere; });
            Click(Find(page, UiText.Say("models.use"))); Pump(30);
            Check(window.HasOverlay && AppSettings.Load(store.SettingsPath).LocalModelId == "new-model", "a model for another folder is refused");
            window.CloseOverlay();
            window.Close();
        }

        private static List<string> Texts(DependencyObject root) { return All<TextBlock>(root).Where(delegate(TextBlock t) { return t.IsVisible; }).Select(delegate(TextBlock t) { return t.Text; }).ToList(); }

        private static Button Find(DependencyObject root, string text) { return All<Button>(root).LastOrDefault(delegate(Button b) { return (b.Content as string) == text; }); }

        private static void Click(Button button)
        {
            typeof(ButtonBase).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(button, null);
        }

        private static List<T> All<T>(DependencyObject root) where T : DependencyObject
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

        private static void Pump(int milliseconds)
        {
            DispatcherFrame frame = new DispatcherFrame();
            DispatcherTimer timer = new DispatcherTimer(TimeSpan.FromMilliseconds(milliseconds), DispatcherPriority.Background, delegate { frame.Continue = false; }, Dispatcher.CurrentDispatcher);
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }
    }
}
