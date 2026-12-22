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
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Settings;
using Murmur.App.SettingsUi;
using Murmur.App.Ui;

namespace Murmur.Tests.App
{
    // The WPF Settings window. Shown far off the screen and never activated; no microphone, model, tray or registry.
    internal static class SettingsUiTests
    {
        private static int checks;
        private static string root;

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
            public void Start(int mostMs, int quietMs) { if (Problem != null) { Failed(Problem); return; } Started(); Level(0.6f); }
            public void Stop() { Sound = Enumerable.Repeat(0.4f, 3200).ToArray(); Finished(Sound); }
            public void Dispose() { }
        }

        private sealed class Speech : SpeechSource
        {
            internal readonly List<string> Answers = new List<string>();
            internal Take Last;
            internal string Missing, Problem;
            internal bool Model = true, NoMic;
            internal Speech(SettingsStore store) : base(store) { }
            internal override string Microphone(out bool missing) { missing = NoMic; return "Desk Microphone"; }
            internal override bool HasModel() { return Model; }
            internal override ITake NewTake() { return Last = new Take { Problem = Problem }; }
            internal override string Prepare() { return Missing; }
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
            Look.Animate = false;
            try
            {
                Texts();
                Colours();
                Places();
                TeachingWithoutAWindow();
                SpeechThroughTheTray();
                SpeechFromAnotherProcess();
                TheWindow();
                TeachAWord();
                FixAWord();
                TheBubbleStaysInside();
                Console.WriteLine("PASS: Settings window: texts, places, Home, Teach a word, Fix a word, info bubble and speech messages (" + checks + " checks).");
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
                Check(SettingsIpc.AskPrepareSpeech() == false, "a tray without a model says so");
                tray.PrepareSpeech = delegate { return true; };
                Check(SettingsIpc.AskPrepareSpeech() == true, "a tray with a model says so");
                tray.Transcribe = delegate(IntPtr window, int number, short[] pcm) { calls++; };
                Check(!SettingsIpc.IsOurWindow(here.Handle) && !SettingsIpc.IsOurWindow(IntPtr.Zero), "a window of this very process is not another Murmur");
                Check(!SettingsIpc.SendSpeech(tray.Handle, here.Handle, 7, sound) && calls == 0, "audio is only taken from another Murmur process");
                using (SpeechSource source = new SpeechSource(new SettingsStore(root)))
                    Check(source.Prepare() == "teach.errors.modelMissing", "and only given to one: a window with the tray's title is not enough");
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
                Check(SettingsIpc.AskPrepareSpeech() == null, "no tray, no answer");
            }
        }

        // Another process of this exe plays the tray: the whole way there and back.
        private static int TrayPeer()
        {
            using (TrayMessageWindow tray = new TrayMessageWindow())
            {
                tray.PrepareSpeech = delegate { return true; };
                tray.Transcribe = delegate(IntPtr window, int number, short[] pcm)
                {
                    ThreadPool.QueueUserWorkItem(delegate { SettingsIpc.SendSpeechReply(window, number, true, pcm.Length + " samples, " + pcm[1]); });
                };
                Console.WriteLine(tray.Handle.ToInt64());
                ThreadPool.QueueUserWorkItem(delegate { Console.ReadLine(); Environment.Exit(0); });   // ends with the test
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
                    Check(source.Prepare() == null, "the tray's model is used");
                    for (int i = 1; i <= 2; i++)
                    {
                        LocalOutcome outcome = null;
                        int length = i * 1600;
                        ThreadPool.QueueUserWorkItem(delegate { outcome = source.Transcribe(Enumerable.Repeat(0.5f, length).ToArray()); });
                        for (int wait = 0; wait < 250 && outcome == null; wait++) Pump(20);
                        Check(outcome != null && outcome.Ok && outcome.Text == length + " samples, 16384", "the text of recording " + i + " comes back");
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
            window.Go(SettingsPages.Get(0));
            window.Show();
            Pump(120);
            return window;
        }

        private static void TheWindow()
        {
            Speech speech;
            SettingsWindow window = Open(out speech);
            SettingsStore store = window.Store;
            Check(window.Title == SettingsProgram.WindowTitle, "the title other parts look for");
            Check(Texts(window).Contains(UiText.Say("home.notRunning")), "without a tray Home says so");
            SettingsIpc.TrayOverride = delegate { return new IntPtr(-1); };
            window.CurrentPage.Reload(); Pump(120);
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
            view.Speak.Press();
            Check(view.Speak.State == SpeakPanel.Phase.Idle && view.Speak.Status == UiText.Say("teach.errors.micBlocked"), "a blocked microphone is explained");
            window.CloseOverlay();
            speech.Missing = "teach.errors.modelMissing";
            view = TeachView.Open(window, "Murmur"); Pump(60);
            Check(!view.Speak.RecordButton.IsEnabled && view.Speak.Status == UiText.Say("teach.errors.modelMissing"), "without a model there is nothing to press");
            window.Close();
        }

        private static void Record(TeachView view, Speech speech)
        {
            view.Speak.Press();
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
