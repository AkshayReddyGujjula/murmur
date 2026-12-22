using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // Is Murmur ready, and the few switches most people need.
    internal sealed class HomePage : Page
    {
        private static bool? autostart;   // tests: never the real registry
        private readonly Grid mark = new Grid { Width = 26, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock heading = Make.Live("Ink"), detail = Make.Text("", "Mut", 13);
        private readonly Button act = Make.Button("", delegate { });
        private Action onAct;
        private readonly FrameworkElement working;   // a download that goes on
        private int check;
        internal static int Patience = 25;   // seconds for Murmur to start; tests: shorter
        private readonly DispatcherTimer starting = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private int waited;

        internal static void FakeAutostart(bool on) { autostart = on; }

        internal HomePage(SettingsWindow host) : base(host)
        {
            Group(null);
            heading.FontSize = 18;
            heading.FontWeight = FontWeights.SemiBold;
            StackPanel words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            StackPanel first = new StackPanel { Orientation = Orientation.Horizontal };
            first.Children.Add(heading);
            first.Children.Add(new InfoIcon("home-ready-state"));
            words.Children.Add(first);
            words.Children.Add(detail.At(0, 2, 0, 0));
            act.SetResourceReference(StyleProperty, "Primary");
            act.Click += delegate { if (onAct != null) onAct(); };
            DockPanel hero = new DockPanel { MinHeight = 48 };
            DockPanel.SetDock(mark, Dock.Left);
            DockPanel.SetDock(act, Dock.Right);
            hero.Children.Add(mark.At(0, 0, 12, 0));
            hero.Children.Add(act.At(16, 0, 0, 0));
            hero.Children.Add(words);
            Put(hero);
            working = Put(new WorkView(Host.Work, null));
            Host.Work.Changed += ShowWork;
            starting.Tick += delegate { LookForMurmur(); };
            ShowWork();

            Group(null);
            Shortcut("home-shortcut", false, delegate(AppSettings s) { return s.DictationShortcut; }, delegate(AppSettings s, ShortcutBinding keys) { s.DictationShortcut = keys; });
            // Only the typing half is switched here; whether the pill shows words stays as it was.
            Switch("home-type-while-speaking",
                delegate(AppSettings s) { return s.LivePreview == LivePreviewMode.TypeLive || s.LivePreview == LivePreviewMode.Both; },
                delegate(AppSettings s, bool on)
                {
                    bool pill = s.LivePreview == LivePreviewMode.CaptionPill || s.LivePreview == LivePreviewMode.Both;
                    s.LivePreview = on ? (pill ? LivePreviewMode.Both : LivePreviewMode.TypeLive) : pill ? LivePreviewMode.CaptionPill : LivePreviewMode.Off;
                });
            Switch("home-paste-when-finished", delegate(AppSettings s) { return s.AutoPaste; }, delegate(AppSettings s, bool on) { s.AutoPaste = on; });
            Switch("home-start-with-windows", delegate { return autostart ?? Autostart.IsEnabled(); }, delegate(bool on)
            {
                if (autostart != null) { autostart = on; Host.Saved(); return; }
                Autostart.Set(on, Store.ExecutablePath);
                if (Autostart.IsEnabled() == on) Host.Saved();
                else { Host.Alert("That was not saved", "Windows didn't accept the startup change."); Reload(); }
            });

            Group(null);
            StackPanel two = Make.Line(Make.Button(UiText.Say("home.fixButton"), delegate { FixWordView.Open(Host, null); }), Make.Button(UiText.Say("home.teachButton"), delegate { TeachView.Open(Host, null); }));
            Row("home-teach-word", two);
            Show("Work", UiText.Say("home.checking"), UiText.Say("home.checkingDetail"), null, null);
        }

        internal override void Reload()
        {
            base.Reload();
            CheckReady();
        }

        internal override void Closed() { starting.Stop(); Host.Work.Changed -= ShowWork; ((WorkView)((Border)working).Child).Leave(); }

        private void ShowWork()
        {
            bool before = working.Visibility == Visibility.Visible;
            Make.Visible(working, Host.Work.Busy);
            if (before && !Host.Work.Busy) CheckReady();
        }

        // Looks for a microphone, a model and a running Murmur on another thread.
        private void CheckReady()
        {
            int mine = ++check;
            bool running = SettingsIpc.FindTray() != IntPtr.Zero;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool missing;
                string name = Host.Speech.Microphone(out missing);
                bool model = Host.Speech.HasModel();
                Dispatcher.BeginInvoke(new Action(delegate { if (mine == check) Result(running, missing, name, model); }));
            });
        }

        private void Result(bool running, bool noMicrophone, string microphone, bool model)
        {
            if (!model) Show("Warn", UiText.Say("home.noModel"), UiText.Say("home.noModelDetail"), UiText.Say("home.noModelButton"), delegate { Host.Go(SettingsPages.Advanced, "models"); });
            else if (noMicrophone) Show("Warn", UiText.Say("home.noMicrophone"), UiText.Say("home.noMicrophoneDetail"), UiText.Say("home.noMicrophoneButton"), delegate { Host.OpenUrl("ms-settings:sound"); });
            else if (!running && starting.IsEnabled) return;   // it says "Starting" and looks again soon
            else if (!running) Show("Warn", UiText.Say("home.notRunning"), UiText.Say("home.notRunningDetail"), UiText.Say("home.notRunningButton"), StartMurmur);
            else Show("Ok", UiText.Of("home-ready-state").Label, String.IsNullOrEmpty(microphone) ? UiText.Say("home.readyDetailNoName") : UiText.Say("home.readyDetail", "microphone", microphone),
                UiText.Of("home-try-it-now").Label, delegate { TryItView.Open(Host); });
        }

        private void StartMurmur() { if (Host.StartMurmur("--background")) WaitForMurmur(); }

        internal void WaitForMurmur()
        {
            waited = 0;
            starting.Start();
            Show("Work", UiText.Say("home.starting"), UiText.Say("home.startingDetail"), null, null);
        }

        private void LookForMurmur()
        {
            bool there = SettingsIpc.FindTray() != IntPtr.Zero;
            if (!there && ++waited < Patience) return;
            starting.Stop();
            if (there) CheckReady();
            else Show("Warn", UiText.Say("home.notStarted"), UiText.Say("home.notStartedDetail"), UiText.Say("home.notRunningButton"), StartMurmur);
        }

        private void Show(string state, string title, string text, string button, Action action)
        {
            mark.Children.Clear();
            if (state == "Work") mark.Children.Add(new Spinner(22));
            else if (state == "Ok") mark.Children.Add(new Ellipse { Width = 12, Height = 12 }.Colour(Shape.FillProperty, "Ok"));
            else mark.Children.Add(Warning(state));
            Make.Say(heading, title, "Ink");
            detail.Text = text;
            onAct = action;
            Make.Visible(act, button != null);
            if (button == null) return;
            act.Content = button;
            act.Named(button);
        }

        private static TextBlock Warning(string state) { return Look.Icon("\uE7BA", 20, state); }
    }

    // Try it now: speak a sentence and read what Murmur makes of it.
    internal static class TryItView
    {
        internal static SpeakPanel Open(SettingsWindow host)
        {
            StackPanel view = new StackPanel();
            StackPanel top = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            top.Children.Add(Make.Text(UiText.Of("home-try-it-now").Label, "Ink", 22, true));
            top.Children.Add(new InfoIcon("home-try-it-now"));
            view.Children.Add(top);
            SpeakPanel speak = new SpeakPanel(host, true);
            speak.Idle(UiText.Say("home.tryHint"));
            StackPanel result = new StackPanel { MinHeight = 70 };
            speak.Heard += delegate(string raw)
            {
                TextRules rules;
                if (!TextRules.TryLoad(host.Store.TextRulesPath, null, out rules)) rules = new TextRules();
                TextPipeline pipeline = new TextPipeline(rules);
                pipeline.SetPunctuationMode(host.Store.Current.PunctuationMode);
                bool pressEnter;
                result.Children.Clear();
                result.Children.Add(TeachView.Said("home.tryResult", pipeline.Apply(raw, out pressEnter)));
                speak.Idle(UiText.Say("home.tryAgain"));
                Look.Enter(result, 8);
            };
            view.Children.Add(speak);
            view.Children.Add(result);
            Button close = Make.Button(UiText.Say("teach.saved.closeButton"), host.CloseOverlay, "Quiet");
            close.HorizontalAlignment = HorizontalAlignment.Right;
            view.Children.Add(close.At(0, 16, 0, 0));
            view.Named(UiText.Of("home-try-it-now").Label);
            host.Show(view, speak.RecordButton, speak.Dispose, null, 520);
            return speak;
        }
    }
}
