using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // The big round button with its status line: press, speak, it stops by itself, wait, text.
    // Used by Teach a word, its test sentence and Try it now.
    internal sealed class SpeakPanel : StackPanel, IDisposable
    {
        internal enum Phase { Idle, Starting, Listening, Checking }

        private readonly SettingsWindow host;
        private readonly bool sentence;
        private readonly Button button = new Button { HorizontalAlignment = HorizontalAlignment.Center };
        private readonly Wave wave = new Wave();
        private readonly TextBlock status = Make.Live();
        private readonly ProgressBar bar = new ProgressBar { Width = 200, HorizontalAlignment = HorizontalAlignment.Center };
        private readonly DispatcherTimer slow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        private readonly Button help = Make.Button("", delegate { });
        private ITake take;
        private string idle = "", problem;
        private static int recordings;   // each gets its own number, over all panels
        private volatile bool closed;
        private bool blocked, asking;

        internal event Action<string> Heard;      // the text of one recording
        internal event Action PhaseChanged;
        internal Phase State { get; private set; }

        // sentence: a longer recording whose text is kept as it is; otherwise one word, normalised.
        internal SpeakPanel(SettingsWindow host, bool sentence)
        {
            this.host = host;
            this.sentence = sentence;
            button.SetResourceReference(StyleProperty, "Round");
            button.Content = wave;
            button.Click += delegate { Press(); };
            status.TextAlignment = TextAlignment.Center;
            status.MinHeight = 40;
            help.HorizontalAlignment = HorizontalAlignment.Center;
            Make.Visible(help, false);
            Children.Add(status.At(0, 4, 0, 0));
            Children.Add(button.At(0, 8, 0, 12));
            Children.Add(bar.At(0, 0, 0, 8));
            Children.Add(help.At(0, 0, 0, 8));
            slow.Tick += delegate { slow.Stop(); if (State == Phase.Checking) Make.Say(status, UiText.Say("teach.step2.checkingFirstLoad")); };
            Loaded += delegate { Ask(false); };
            Set(Phase.Idle);
        }

        internal Button RecordButton { get { return button; } }
        internal string Status { get { return status.Text; } }

        // The line shown while nothing happens.
        internal void Idle(string text) { idle = text; if (State == Phase.Idle && problem == null) Make.Say(status, idle); }

        // Is there a model, and is Murmur free? The tray can take a moment to answer, so not on this thread.
        // record: start recording when it is.
        private void Ask(bool record)
        {
            if (blocked) return;
            if (record) asking = true;
            int recording = record ? ++recordings : 0;
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (closed) return;
                string wrong;
                try { wrong = host.Speech.Prepare(recording); } catch (Exception) { wrong = "teach.errors.engineUnavailable"; }
                Dispatcher.BeginInvoke(new Action(delegate { Answer(recording, wrong); }));
            });
        }

        private void Answer(int recording, string wrong)
        {
            bool record = recording != 0;
            if (record) asking = false;
            if (record && (closed || wrong != null)) SettingsIpc.Post(SettingsIpc.ResumeShortcuts, new IntPtr(recording));   // nobody records now
            if (closed) return;
            if (!record && State != Phase.Idle) return;   // the button was pressed meanwhile and asks again
            if (wrong != null)
            {
                if (record) Set(Phase.Idle);
                if (wrong == "teach.errors.modelMissing") NoModel(); else Problem(UiText.Say(wrong));
            }
            else if (record) take.Start(recording, sentence ? RecordingStopPolicy.TestMaxMs : RecordingStopPolicy.MaxMs, sentence ? RecordingStopPolicy.TestQuietMs : RecordingStopPolicy.QuietMs);
        }

        private void NoModel()
        {
            if (blocked) return;
            blocked = true;
            button.IsEnabled = false;
            Problem(UiText.Say("teach.errors.modelMissing"));
            help.Content = UiText.Say("teach.errors.modelMissingButton");
            help.Click += delegate { while (host.HasOverlay) host.CloseOverlay(); host.Go(SettingsPages.Advanced, "models"); };
            Make.Visible(help, true);
        }

        private void Problem(string text) { problem = text; Make.Say(status, text, "Err"); }

        internal void Press()
        {
            if (blocked || asking) return;
            if (State == Phase.Listening || State == Phase.Starting) { take.Stop(); return; }
            if (State != Phase.Idle) return;
            if (take == null)
            {
                take = host.Speech.NewTake();
                take.Started += delegate { Set(Phase.Listening); };
                take.Level += delegate(float level) { wave.Show(level, true); };
                take.Failed += delegate(string key) { Set(Phase.Idle); Problem(UiText.Say(key)); };
                take.Finished += Check;
            }
            problem = null;
            Set(Phase.Starting);
            Ask(true);
        }

        private void Check(float[] sound)
        {
            Set(Phase.Checking);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null, text = null;
                WordTeacher teacher = new WordTeacher(host.Speech.Transcribe);
                try { text = sentence ? teacher.RunRaw(sound, out error) : teacher.Run(sound, out error); }
                catch (Exception) { error = UiText.Say("teach.errors.transcriptionFailed"); }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (closed) return;
                    Set(Phase.Idle);
                    if (text == null) Problem(error);
                    else if (Heard != null) Heard(text);
                }));
            });
        }

        private void Set(Phase phase)
        {
            State = phase;
            bool live = phase == Phase.Listening || phase == Phase.Starting;
            button.Colour(BackgroundProperty, live ? "Rec" : "Ink");
            button.IsEnabled = phase != Phase.Checking && !blocked;
            button.Named(UiText.Say(live ? "teach.step2.stopButton" : "teach.step2.recordButton"));
            wave.Show(-1, live);
            if (phase == Phase.Starting) Make.Say(status, UiText.Say("teach.step2.startingMic"));
            else if (phase == Phase.Listening) Make.Say(status, UiText.Say("teach.step2.listening"), "Ink");
            else if (phase == Phase.Checking) Make.Say(status, UiText.Say("teach.step2.checking"));
            else Make.Say(status, idle);
            Visible(bar, phase == Phase.Checking);
            slow.Stop();
            if (phase == Phase.Checking) { slow.Start(); Creep(); }
            if (PhaseChanged != null) PhaseChanged();
        }

        // How long it takes is not known, so the bar slows down towards the end and never claims to be done.
        private void Creep()
        {
            bar.BeginAnimation(ProgressBar.ValueProperty, null);
            if (!Look.Animate) { bar.Value = 500; return; }
            bar.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(40, 940, new Duration(TimeSpan.FromSeconds(6))) { EasingFunction = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 } });
        }

        // Keeps its space, so nothing jumps.
        private static void Visible(UIElement element, bool visible) { element.Visibility = visible ? Visibility.Visible : Visibility.Hidden; }

        public void Dispose()
        {
            closed = true;
            slow.Stop();
            if (take != null) take.Dispose();
            take = null;
        }
    }
}
