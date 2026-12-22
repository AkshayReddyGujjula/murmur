// Pictures of the WPF Settings window in every state, with invented data only.
// Built and run by scripts/ui-shots.mjs --settings. The window is shown far outside the screen and never
// activated; the pictures are drawn by WPF itself, so 150 % and 200 % need no second monitor. No microphone,
// no speech model, no tray (SettingsIpc.TrayOverride), no registry.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Local;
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
        public void Start(int mostMs, int quietMs) { if (Fail != null) Failed(Fail); }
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
        internal override string Prepare() { return Missing; }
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

        [STAThread]
        public static int Main(string[] args)
        {
            if (StartupArguments.IsAsrWorker(args) || StartupArguments.IsHardwareFacts(args) || StartupArguments.IsHardwareSummary(args)) return 1;
            output = Path.GetFullPath(args[0]);
            only = args.Length > 1 ? args[1] : null;
            Directory.CreateDirectory(output);
            SettingsIpc.TrayOverride = delegate { return new IntPtr(-1); };   // "running", but nothing receives
            HomePage.FakeAutostart(true);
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
            Pump(100); speech.Answer = "Can you ask more about it"; view.Speak.Press(); speech.Take.Flow(); view.Speak.Press(); Pump(400); Shot("teach-3-tested");
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("teach.step3.saveButton")) { Press(button); break; }
            Shot("teach-3-warning"); Press(All<Button>(window).Find(delegate(Button b) { return (b.Content as string) == UiText.Say("teach.step3.commonWordConfirmNo"); }));
            view.Model.Spellings[0].On = false; TeachSave(view); Shot("teach-saved");
            window.CloseOverlay();
            view = TeachView.Open(window, "Murmur"); speech.Answer = "Murmur"; for (int i = 0; i < 3; i++) Say(view); Shot("teach-2-always-right"); view.Draw(2); Shot("teach-3-spelling-only"); window.CloseOverlay();
            view = TeachView.Open(window, "Kubernetes"); view.Model.Phrase = "open Kubernetes"; view.Draw(1); Shot("teach-2-phrase"); window.CloseOverlay();
            speech.Missing = "teach.errors.modelMissing"; view = TeachView.Open(window, "Claude"); Pump(100); Shot("teach-2-no-model"); window.CloseOverlay(); speech.Missing = null;
            speech.Fail = "teach.errors.micBlocked"; view = TeachView.Open(window, "Donaudampfschifffahrtsgesellschaft and a very long company name"); Pump(100); view.Speak.Press(); Shot("teach-2-microphone-blocked");
            Size(700, 460); Shot("teach-2-smallest"); window.CloseOverlay();
        }

        private static void TeachSave(TeachView view)
        {
            view.Draw(2); Pump(80);
            foreach (Button button in All<Button>(window)) if ((button.Content as string) == UiText.Say("teach.step3.saveButton")) { Press(button); return; }
        }

        private static void Say(TeachView view) { view.Speak.Press(); speech.Take.Flow(); view.Speak.Press(); Pump(350); }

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
            speech.Answer = "This is a short test and it works fine."; panel.Press(); speech.Take.Flow(); Shot("try-listening"); panel.Press(); Pump(400); Shot("try-result"); window.CloseOverlay();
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
            page.Said.Text = "I asked cloud about the murmur app. New line. My signature."; Go("Text"); window.Go(SettingsPages.Words, "commands"); Shot("words-test");
            window.Go(SettingsPages.Words, "lists"); page.Of(WordKind.Vocabulary).List.SelectedIndex = 0; Shot("words-chosen");
            WordEntryView view = WordEntryView.Open(window, WordKind.Vocabulary, window.Rules.Current.Vocabulary[0]); view.Second.Text = "cloud; more"; Shot("words-edit-warning"); window.CloseOverlay();
            view = WordEntryView.Open(window, WordKind.Vocabulary, null); Shot("words-add");
            Press(All<Button>(window).FindLast(delegate(Button b) { return (b.Content as string) == UiText.Say("words.addButton"); })); Shot("words-add-error"); window.CloseOverlay();
            WordEntryView.Open(window, WordKind.Snippet, window.Rules.Current.Snippets[1]); Shot("words-snippet"); window.CloseOverlay();
            WordEntryView.Open(window, WordKind.Command, window.Rules.Current.VoiceCommands[3]); Shot("words-command"); window.CloseOverlay();
            File.WriteAllText(store.TextRulesPath, "{ broken"); window.WordsChanged(); Top(); Shot("words-unreadable");
        }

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
