using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Meetings;

namespace Murmur.Tests.App
{
    internal static class DetectionTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--hold-mic") return HoldMic(int.Parse(args[1]));
            try
            {
                CheckAppTableAndOffList();
                CheckSettingsRoundTrip();
                CheckClassification();
                CheckBrowserCallTitles();
                CheckDebounce();
                CheckOnePromptPerSessionAndCooldown();
                CheckSuppressionWhileRecording();
                CheckNeverForAppPersists();
                CheckBrowserRecheckIsBounded();
                CheckDetectorLifecycleWithFakeSource();
                CheckFailingSourceIsSkipped();
                CheckRealWatchersRegisterAndRelease();
                CheckPromptTextAndWindowStyle();
                if (Environment.GetEnvironmentVariable("MURMUR_LIVE_DETECT") == "1") CheckLiveCaptureSession();
                else Console.WriteLine("SKIP: live capture-session check (set MURMUR_LIVE_DETECT=1).");
                Console.WriteLine("PASS: Meeting detection classification, debounce, one prompt per session, suppression, never-for-app, settings, idle timers, lifecycle and prompt (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        // ---- fakes ----

        private sealed class FakeView : IProcessView
        {
            public readonly Dictionary<int, ProcessFacts> Processes = new Dictionary<int, ProcessFacts>();
            public readonly Dictionary<int, List<string>> Titles = new Dictionary<int, List<string>>();

            public FakeView Add(int pid, int parent, string name, long created)
            {
                ProcessFacts f = new ProcessFacts();
                f.Pid = pid; f.ParentPid = parent; f.Name = name; f.CreatedTicks = created;
                Processes[pid] = f;
                return this;
            }

            public FakeView Title(int pid, string title)
            {
                List<string> list;
                if (!Titles.TryGetValue(pid, out list)) Titles[pid] = list = new List<string>();
                list.Add(title);
                return this;
            }

            public bool TryGet(int pid, out ProcessFacts facts) { return Processes.TryGetValue(pid, out facts); }

            public IList<int> FindByName(string exe)
            {
                List<int> pids = new List<int>();
                foreach (ProcessFacts f in Processes.Values) if (String.Equals(f.Name, exe, StringComparison.OrdinalIgnoreCase)) pids.Add(f.Pid);
                pids.Sort();
                return pids;
            }

            public IList<string> WindowTitles(int pid)
            {
                List<string> list;
                return Titles.TryGetValue(pid, out list) ? list : new List<string>();
            }
        }

        private sealed class FakeClock
        {
            public long Now;
        }

        private static MeetingMatch Match(string appKey)
        {
            MeetingMatch m = new MeetingMatch();
            m.App = MeetingApps.FindByKey(appKey);
            m.Service = m.App.ShortName;
            m.Pid = 42;
            m.RootPid = 42;
            m.ExeName = m.App.ProcessNames[0];
            return m;
        }

        // Classifies every pid as a Zoom meeting.
        private static DetectVerdict Zoom(int pid, string exe, out MeetingMatch match)
        {
            match = Match("zoom");
            return DetectVerdict.Meeting;
        }

        // ---- settings ----

        private static void CheckAppTableAndOffList()
        {
            Check(MeetingApps.FindByProcess("Zoom.exe").Key == "zoom", "zoom.exe maps to zoom");
            Check(MeetingApps.FindByProcess("ms-teams.exe").Key == "teams" && MeetingApps.FindByProcess("Teams.exe").Key == "teams", "both Teams exes map to teams");
            Check(MeetingApps.FindByProcess("msedge.exe").Key == MeetingApps.BrowserKey, "Edge is a browser app");
            Check(MeetingApps.FindByProcess("claude.exe") == null && MeetingApps.FindByProcess("notepad.exe") == null, "non-meeting apps are not on the allowlist");
            Check(MeetingApps.FindByPackage("MSTeams_8wekyb3d8bbwe").Key == "teams", "packaged Teams maps to teams");
            for (int i = 0; i < MeetingApps.Known.Length; i++)
                Check(MeetingApps.IsAppOn("", MeetingApps.Known[i].Key), "all known apps are on by default");
            string off = MeetingApps.WithApp("", "zoom", false);
            Check(off == "zoom" && !MeetingApps.IsAppOn(off, "zoom") && MeetingApps.IsAppOn(off, "teams"), "turning one app off");
            off = MeetingApps.WithApp(off, "discord", false);
            off = MeetingApps.WithApp(off, "zoom", false);
            Check(off == "zoom,discord", "off list is normalized, deduplicated and in table order");
            Check(MeetingApps.WithApp(off, "zoom", true) == "discord", "turning an app back on");
            Check(MeetingApps.NormalizeOffList(" Zoom ; bogus,,TEAMS") == "zoom,teams", "unknown keys are dropped");
        }

        private static void CheckSettingsRoundTrip()
        {
            AppSettings defaults = new AppSettings();
            Check(!defaults.MeetingDetection, "meeting detection is off by default");
            Check(defaults.MeetingDetectionOffApps == "", "no app is off by default");
            string dir = Path.Combine(Path.GetTempPath(), "murmur-detect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "settings.ini");
                AppSettings missing = AppSettings.Load(path);
                Check(!missing.MeetingDetection && missing.MeetingDetectionOffApps == "", "missing file keeps detection off");
                AppSettings s = new AppSettings();
                s.MeetingDetection = true;
                s.MeetingDetectionOffApps = "zoom,discord";
                s.Save(path);
                AppSettings loaded = AppSettings.Load(path);
                Check(loaded.MeetingDetection, "detection on round-trips");
                Check(loaded.MeetingDetectionOffApps == "zoom,discord", "off apps round-trip");
                File.WriteAllText(path, "MeetingDetection=maybe\r\nMeetingDetectionOffApps=Zoom, ../evil,  TEAMS ,zoom\r\n");
                AppSettings dirty = AppSettings.Load(path);
                Check(!dirty.MeetingDetection, "an unparsable flag stays off");
                Check(dirty.MeetingDetectionOffApps == "zoom,teams", "off list is cleaned on load");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        // ---- classification ----

        private static void CheckClassification()
        {
            const int own = 500;
            FakeView view = new FakeView()
                .Add(4, 0, "system", 1)
                .Add(10, 4, "explorer.exe", 10)
                .Add(100, 10, "zoom.exe", 100)
                .Add(200, 10, "ms-teams.exe", 200)
                .Add(201, 200, "msedgewebview2.exe", 201)
                .Add(202, 201, "msedgewebview2.exe", 202)
                .Add(300, 10, "notepad.exe", 300)
                .Add(400, 4, "svchost.exe", 5)
                .Add(own, 10, "murmur.exe", 500)
                .Add(501, own, "murmur-asr.exe", 501)
                .Add(600, own, "claude.exe", 600)
                .Add(601, 600, "zoom.exe", 601)
                .Add(700, 10, "claude.exe", 700)
                .Add(800, own, "zoom.exe", 50);   // parent PID reused by Murmur after zoom started
            MeetingClassifier classifier = new MeetingClassifier(own);
            MeetingMatch match;
            Check(classifier.Classify(view, 100, null, out match) == DetectVerdict.Meeting && match.App.Key == "zoom" && match.DisplayName == "Zoom", "Zoom holding the mic is a meeting");
            Check(classifier.Classify(view, 202, null, out match) == DetectVerdict.Meeting && match.App.Key == "teams" && match.RootPid == 200, "a Teams WebView2 child resolves to Teams");
            Check(classifier.Classify(view, 300, null, out match) == DetectVerdict.NotMeetingApp && match == null, "other apps are ignored");
            Check(classifier.Classify(view, 400, null, out match) == DetectVerdict.SystemSession, "svchost is a system session");
            Check(classifier.Classify(view, 0, null, out match) == DetectVerdict.SystemSession, "PID 0 is a system session");
            Check(classifier.Classify(view, 9999, null, out match) == DetectVerdict.ProcessGone, "an exited process is ignored");
            Check(classifier.Classify(view, own, null, out match) == DetectVerdict.OwnProcess, "Murmur itself is ignored");
            Check(classifier.Classify(view, 501, null, out match) == DetectVerdict.OwnProcess, "Murmur's ASR worker is ignored");
            Check(classifier.Classify(view, 600, null, out match) == DetectVerdict.OwnProcess, "claude.exe is ignored inside Murmur's tree");
            Check(classifier.Classify(view, 601, null, out match) == DetectVerdict.OwnProcess, "a meeting app launched under Murmur's tree is ignored");
            Check(classifier.Classify(view, 700, null, out match) == DetectVerdict.OwnProcess, "claude.exe is ignored even outside Murmur's tree");
            Check(classifier.Classify(view, 800, null, out match) == DetectVerdict.Meeting, "a reused parent PID is not treated as Murmur");
            // ConsentStore candidates carry only an exe name.
            Check(classifier.Classify(view, 0, "zoom.exe", out match) == DetectVerdict.Meeting && match.App.Key == "zoom", "consent entry for a running Zoom");
            Check(classifier.Classify(new FakeView().Add(10, 0, "explorer.exe", 1), 0, "zoom.exe", out match) == DetectVerdict.ProcessGone, "stale consent entry with no running process");
            Check(classifier.Classify(view, 0, "claude.exe", out match) == DetectVerdict.OwnProcess, "consent entry for claude.exe is ignored");
            Check(classifier.Classify(view, 0, "notepad.exe", out match) == DetectVerdict.NotMeetingApp, "consent entry for another app");
        }

        private static void CheckBrowserCallTitles()
        {
            MeetingClassifier classifier = new MeetingClassifier(500);
            FakeView view = new FakeView()
                .Add(10, 0, "explorer.exe", 1)
                .Add(300, 10, "chrome.exe", 300)
                .Add(301, 300, "chrome.exe", 301)          // audio service utility process
                .Add(400, 10, "msedge.exe", 400)
                .Add(401, 400, "msedge.exe", 401)
                .Add(450, 10, "firefox.exe", 450);
            MeetingMatch match;
            Check(classifier.Classify(view, 301, null, out match) == DetectVerdict.BrowserNoCall, "a browser with no windows is not a call");
            view.Title(300, "Google Meet - Google Chrome").Title(300, "Inbox (3) - Gmail - Google Chrome");
            Check(classifier.Classify(view, 301, null, out match) == DetectVerdict.BrowserNoCall, "the Meet landing page is not a call");
            view.Title(300, "Meet - abc-defg-hij - Google Chrome");
            Check(classifier.Classify(view, 301, null, out match) == DetectVerdict.Meeting && match.Service == "Google Meet" && match.RootPid == 300, "a Meet call title in Chrome");
            Check(match.DisplayName == "Google Meet in Chrome" && match.App.Key == MeetingApps.BrowserKey, "browser display name");
            view.Title(400, "Chat | Microsoft Teams - Microsoft Edge");
            Check(classifier.Classify(view, 401, null, out match) == DetectVerdict.BrowserNoCall, "Teams chat is not a call");
            view.Title(400, "Meeting with Alex | Microsoft Teams - Microsoft Edge");
            Check(classifier.Classify(view, 401, null, out match) == DetectVerdict.Meeting && match.Service == "Microsoft Teams" && match.DisplayName == "Microsoft Teams in Edge", "a Teams web call in Edge");
            view.Title(450, "Zoom Meeting — Mozilla Firefox");
            Check(classifier.Classify(view, 450, null, out match) == DetectVerdict.Meeting && match.Service == "Zoom", "a Zoom web call in Firefox");
            Check(MeetingClassifier.CallService("Meet – xyz") == "Google Meet", "en dash Meet title");
            Check(MeetingClassifier.CallService("Webex Meeting - Edge") == "Webex", "Webex web call");
            Check(MeetingClassifier.CallService("Calls | Microsoft Teams") == null, "Teams calls page is not a call");
            Check(MeetingClassifier.CallService("Calendar | Microsoft Teams") == null, "Teams calendar is not a call");
            Check(MeetingClassifier.CallService("YouTube - Google Chrome") == null && MeetingClassifier.CallService(null) == null, "other titles");
        }

        // ---- coordinator ----

        private static void CheckDebounce()
        {
            FakeClock clock = new FakeClock();
            List<MeetingMatch> prompts = new List<MeetingMatch>();
            DetectionCoordinator c = new DetectionCoordinator(delegate { return clock.Now; }, Zoom, null, null, 2000);
            c.Prompt += delegate(MeetingMatch m) { prompts.Add(m); };
            Check(c.NextDueMs() == Timeout.Infinite, "idle coordinator has no deadline");
            c.Active("s1", 42, null);
            Check(c.NextDueMs() == 2000, "debounce deadline is 2 s");
            clock.Now = 1500;
            c.Tick();
            Check(prompts.Count == 0 && c.NextDueMs() == 500, "no prompt before 2 s");
            c.Inactive("s1");
            Check(c.NextDueMs() == Timeout.Infinite && c.PendingCount == 0, "a blip shorter than the debounce is dropped and disarms");
            clock.Now = 2500;
            c.Tick();
            Check(prompts.Count == 0, "no prompt for a short blip");
            c.Active("s1", 42, null);
            clock.Now = 4499;
            c.Tick();
            Check(prompts.Count == 0, "still debouncing");
            clock.Now = 4500;
            c.Tick();
            Check(prompts.Count == 1 && prompts[0].App.Key == "zoom", "prompt after 2 s of continuous activity");
            Check(c.NextDueMs() == Timeout.Infinite, "no deadline once the prompt is raised");
        }

        private static void CheckOnePromptPerSessionAndCooldown()
        {
            FakeClock clock = new FakeClock();
            int prompts = 0;
            DetectionCoordinator c = new DetectionCoordinator(delegate { return clock.Now; }, Zoom, null, null, 2000);
            c.Prompt += delegate { prompts++; };
            c.Active("s1", 42, null);
            clock.Now = 2000; c.Tick();
            Check(prompts == 1, "first prompt");
            c.Active("s1", 42, null);           // duplicate edge for the same session
            clock.Now = 5000; c.Tick();
            Check(prompts == 1 && c.NextDueMs() == Timeout.Infinite, "the same active session is never re-prompted");
            c.Active("s2", 43, null);           // a second capture session of the same app
            clock.Now = 8000; c.Tick();
            Check(prompts == 1, "a second session of the same meeting app does not prompt again");
            c.Active("consent:zoom", 0, "zoom.exe"); // the registry fallback reporting the same meeting
            clock.Now = 11000; c.Tick();
            Check(prompts == 1, "a duplicate signal from the consent store does not prompt again");
            c.Inactive("s1"); c.Inactive("s2"); c.Inactive("consent:zoom");
            Check(c.HandledCount == 0 && c.NextDueMs() == Timeout.Infinite, "meeting over: nothing armed");
            c.Active("s3", 44, null);           // rejoin within the cooldown
            clock.Now += 2000; c.Tick();
            Check(prompts == 1, "no prompt within the cooldown after the meeting ended");
            c.Inactive("s3");
            clock.Now += DetectionCoordinator.CooldownMs + 1;
            c.Active("s4", 45, null);
            clock.Now += 2000; c.Tick();
            Check(prompts == 2, "a new meeting after the cooldown prompts again");
        }

        private static void CheckSuppressionWhileRecording()
        {
            FakeClock clock = new FakeClock();
            bool busy = true;
            int prompts = 0;
            DetectionCoordinator c = new DetectionCoordinator(delegate { return clock.Now; }, Zoom, null, delegate { return busy; }, 2000);
            c.Prompt += delegate { prompts++; };
            c.Active("s1", 42, null);
            clock.Now = 2000; c.Tick();
            Check(prompts == 0, "no prompt while Murmur records a meeting or a dictation");
            busy = false;
            c.Active("s1", 42, null);
            clock.Now = 9000; c.Tick();
            Check(prompts == 0, "the meeting that was suppressed is not prompted later");
        }

        private static void CheckNeverForAppPersists()
        {
            string dir = Path.Combine(Path.GetTempPath(), "murmur-detect-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "settings.ini");
                AppSettings s = new AppSettings();
                s.MeetingDetection = true;
                s.MeetingDetectionOffApps = MeetingApps.WithApp(s.MeetingDetectionOffApps, "zoom", false); // "Never for Zoom"
                s.Save(path);
                AppSettings reloaded = AppSettings.Load(path);
                Check(!MeetingApps.IsAppOn(reloaded.MeetingDetectionOffApps, "zoom") && MeetingApps.IsAppOn(reloaded.MeetingDetectionOffApps, "teams"), "Never for Zoom persists across a restart");
                FakeClock clock = new FakeClock();
                int prompts = 0;
                DetectionCoordinator c = new DetectionCoordinator(delegate { return clock.Now; }, Zoom,
                    delegate(string key) { return MeetingApps.IsAppOn(reloaded.MeetingDetectionOffApps, key); }, null, 2000);
                c.Prompt += delegate { prompts++; };
                c.Active("s1", 42, null);
                clock.Now = 2000; c.Tick();
                Check(prompts == 0, "no prompt for an app the user turned off");
                Check(c.NextDueMs() == Timeout.Infinite, "nothing stays armed for a turned-off app");
            }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        private static void CheckBrowserRecheckIsBounded()
        {
            FakeClock clock = new FakeClock();
            bool inCall = false;
            int prompts = 0, classifications = 0;
            MeetingClassify browser = delegate(int pid, string exe, out MeetingMatch match)
            {
                classifications++;
                match = null;
                if (!inCall) return DetectVerdict.BrowserNoCall;
                match = Match(MeetingApps.BrowserKey);
                match.Service = "Google Meet";
                return DetectVerdict.Meeting;
            };
            DetectionCoordinator c = new DetectionCoordinator(delegate { return clock.Now; }, browser, null, null, 2000);
            c.Prompt += delegate { prompts++; };
            c.Active("b1", 301, null);
            clock.Now = 2000; c.Tick();
            Check(prompts == 0 && c.NextDueMs() == DetectionCoordinator.BrowserRecheckMs, "browser without a call title re-checks in 3 s");
            inCall = true;
            clock.Now = 5000; c.Tick();
            Check(prompts == 1, "prompt once the call title appears");
            // Without a call: re-checks stop after the window.
            inCall = false;
            c.Active("b2", 302, null);
            int before = classifications;
            for (clock.Now += 2000; c.NextDueMs() != Timeout.Infinite; clock.Now += c.NextDueMs()) c.Tick();
            int rechecks = classifications - before;
            Check(rechecks >= 20 && rechecks <= 22, "browser re-checks are bounded to about 60 s at 3 s (" + rechecks + ")");
            Check(c.NextDueMs() == Timeout.Infinite, "no deadline after giving up");
        }

        // ---- detector ----

        private sealed class FakeSource : IMicActivitySource
        {
            private readonly AutoResetEvent _wake = new AutoResetEvent(false);
            private readonly Queue<Action<IMicActivitySink>> _work = new Queue<Action<IMicActivitySink>>();
            private IMicActivitySink _sink;
            private int _live;
            public bool Disposed;
            public ApartmentState DisposeApartment;
            public bool ThrowOnStart;

            public string Name { get { return "fake"; } }
            public WaitHandle WakeHandle { get { return _wake; } }
            public int LiveRegistrations { get { return Volatile.Read(ref _live); } }

            public void Start(IMicActivitySink sink)
            {
                if (ThrowOnStart) throw new InvalidOperationException("no device");
                _sink = sink;
                Interlocked.Add(ref _live, 2); // e.g. endpoint callback + one session
            }

            public void Push(Action<IMicActivitySink> work)
            {
                lock (_work) _work.Enqueue(work);
                _wake.Set();
            }

            public void Service()
            {
                while (true)
                {
                    Action<IMicActivitySink> work;
                    lock (_work)
                    {
                        if (_work.Count == 0) return;
                        work = _work.Dequeue();
                    }
                    work(_sink);
                }
            }

            public void Dispose()
            {
                Disposed = true;
                DisposeApartment = Thread.CurrentThread.GetApartmentState();
                Interlocked.Exchange(ref _live, 0);
            }
        }

        private static void CheckDetectorLifecycleWithFakeSource()
        {
            FakeSource source = new FakeSource();
            FakeView view = new FakeView().Add(10, 0, "explorer.exe", 1).Add(100, 10, "zoom.exe", 100);
            MeetingDetectorOptions options = new MeetingDetectorOptions();
            options.OwnPid = 500;
            options.DebounceMs = 100;
            options.AppAllowed = delegate { return true; };
            options.Sources = delegate { return new IMicActivitySource[] { source }; };
            options.ProcessViews = delegate { return view; };
            MeetingDetector detector = new MeetingDetector(options);
            ManualResetEvent prompted = new ManualResetEvent(false);
            MeetingMatch seen = null;
            detector.PromptRequested += delegate(MeetingMatch m) { seen = m; prompted.Set(); };
            Check(!detector.IsRunning && !detector.IsTimerArmed, "not running before Start");
            detector.Start();
            Check(detector.WaitStarted(5000) && detector.IsRunning, "detector thread started");
            Check(detector.LiveRegistrations == 2, "source registrations are live");
            Thread.Sleep(50);
            Check(!detector.IsTimerArmed, "no timer armed while idle");
            source.Push(delegate(IMicActivitySink sink) { sink.Active("s1", 100, null); });
            Check(prompted.WaitOne(5000) && seen != null && seen.App.Key == "zoom", "a Zoom session prompts through the detector");
            Thread.Sleep(50);
            Check(!detector.IsTimerArmed, "nothing armed after the prompt");
            source.Push(delegate(IMicActivitySink sink) { sink.Inactive("s1"); });
            Thread.Sleep(50);
            Check(!detector.IsTimerArmed, "nothing armed after the session ends (cooldown is lazy)");
            detector.Dispose();
            Check(!detector.IsRunning, "detector thread stops on Dispose");
            Check(source.Disposed && source.DisposeApartment == ApartmentState.MTA, "sources are released on the MTA detector thread");
            Check(detector.LiveRegistrations == 0, "no registrations left after Dispose");
            detector.Dispose(); // idempotent
        }

        private static void CheckFailingSourceIsSkipped()
        {
            FakeSource broken = new FakeSource();
            broken.ThrowOnStart = true;
            FakeSource good = new FakeSource();
            MeetingDetectorOptions options = new MeetingDetectorOptions();
            options.Sources = delegate { return new IMicActivitySource[] { broken, good }; };
            options.ProcessViews = delegate { return new FakeView(); };
            MeetingDetector detector = new MeetingDetector(options);
            detector.Start();
            Check(detector.WaitStarted(5000) && detector.IsRunning, "detector runs when one source fails");
            Check(broken.Disposed && detector.LiveRegistrations == 2, "the failed source is disposed; the other stays");
            detector.Dispose();
            Check(good.Disposed && detector.LiveRegistrations == 0, "the good source is released on Dispose");
        }

        // Real WASAPI session notifications + ConsentStore watch. Registering does not open the
        // microphone; every app is turned off so nothing can prompt.
        private static void CheckRealWatchersRegisterAndRelease()
        {
            MeetingDetectorOptions options = new MeetingDetectorOptions();
            options.AppAllowed = delegate { return false; };
            List<string> log = new List<string>();
            MeetingDetector detector = new MeetingDetector(options);
            detector.Diagnostic += delegate(string line) { lock (log) log.Add(line); };
            detector.Start();
            Check(detector.WaitStarted(10000), "real detector started");
            int live = detector.LiveRegistrations;
            detector.Dispose();
            Check(!detector.IsRunning, "real detector stopped");
            Check(detector.LiveRegistrations == 0, "every COM/registry registration is released on Dispose (was " + live + ")");
            lock (log) Console.WriteLine("INFO: real watchers held " + live + " registrations; " + (log.Count > 0 ? log[0] : "no log"));
        }

        // ---- prompt ----

        private static void CheckPromptColour(string field, Color expected, string name)
        {
            FieldInfo colour = typeof(MeetingPromptWindow).GetField(field, BindingFlags.Static | BindingFlags.NonPublic);
            Check(colour != null && (Color)colour.GetValue(null) == expected, name);
        }

        private static void CheckPromptTextAndWindowStyle()
        {
            MeetingPromptText zoom = MeetingPromptText.For(Match("zoom"));
            Check(zoom.Title == "Zoom is using your microphone." && zoom.Question == "Record this meeting?", "prompt wording");
            Check(zoom.Buttons.Length == 3 && zoom.Buttons[0] == "Record" && zoom.Buttons[1] == "Not now" && zoom.Buttons[2] == "Never for Zoom", "prompt buttons");
            MeetingMatch meet = Match(MeetingApps.BrowserKey);
            meet.Service = "Google Meet";
            meet.ExeName = "chrome.exe";
            MeetingPromptText browser = MeetingPromptText.For(meet);
            Check(browser.Title == "Google Meet in Chrome is using your microphone." && browser.Buttons[2] == "Never for browser meetings", "browser prompt wording");
            Check(MeetingPromptWindow.AutoDismissMs == 15000, "auto-dismiss after 15 s");
            CheckPromptColour("Surface", Color.FromArgb(0x0B, 0x0B, 0x0D), "prompt surface matches Theme.Window");
            CheckPromptColour("SecondaryFill", Color.FromArgb(0x16, 0x16, 0x1A), "prompt secondary fill matches Theme.Card");
            CheckPromptColour("Line", Color.FromArgb(0x5C, 0x5C, 0x68), "prompt border matches Theme.LineStrong");
            CheckPromptColour("Hover", Color.FromArgb(0x1F, 0x1F, 0x26), "prompt hover matches Theme.Raised");
            CheckPromptColour("Dim", Color.FromArgb(0x93, 0x93, 0x9E), "prompt subtext matches Theme.Muted");

            using (MeetingPromptWindow window = new MeetingPromptWindow(Match("zoom")))
            {
                // Never shown: only the handle and an off-screen render.
                PropertyInfo create = typeof(Form).GetProperty("CreateParams", BindingFlags.Instance | BindingFlags.NonPublic);
                CreateParams p = (CreateParams)create.GetValue(window, null);
                Check((p.ExStyle & 0x08000000) != 0 && (p.ExStyle & 0x80) != 0 && (p.ExStyle & 0x8) != 0, "WS_EX_NOACTIVATE | TOOLWINDOW | TOPMOST");
                PropertyInfo noActivate = typeof(Form).GetProperty("ShowWithoutActivation", BindingFlags.Instance | BindingFlags.NonPublic);
                Check((bool)noActivate.GetValue(window, null), "ShowWithoutActivation");
                Check(!window.ShowInTaskbar && !window.Visible, "not in the taskbar and not shown by the test");
                using (Bitmap bitmap = new Bitmap(window.Width, window.Height))
                {
                    window.DrawToBitmap(bitmap, new Rectangle(0, 0, window.Width, window.Height));
                    string snapshot = Environment.GetEnvironmentVariable("MURMUR_DETECT_SNAPSHOT");
                    if (!String.IsNullOrEmpty(snapshot)) bitmap.Save(snapshot, ImageFormat.Png);
                    Check(bitmap.GetPixel(window.Width / 2, window.Height / 2).R < 40, "dark surface");
                }
                Check(!window.Visible, "rendering did not show the window");
            }
        }

        // ---- opt-in live check (MURMUR_LIVE_DETECT=1) ----

        // Helper process: opens the default mic through the normal level meter (levels only,
        // nothing is buffered to disk) and holds it for the given time.
        private static int HoldMic(int milliseconds)
        {
            MicLevelMeter meter = new MicLevelMeter();
            meter.Start();
            Thread.Sleep(milliseconds);
            meter.Dispose();
            return 0;
        }

        private sealed class RecordingSink : IMicActivitySink
        {
            public readonly List<int> ActivePids = new List<int>();
            public readonly List<string> Keys = new List<string>();
            public int Inactive;
            public void Active(string key, int pid, string exe) { lock (ActivePids) { ActivePids.Add(pid); Keys.Add(key); } }
            void IMicActivitySink.Inactive(string key) { Interlocked.Increment(ref Inactive); }
            public void Note(string line) { }
        }

        private static void CheckLiveCaptureSession()
        {
            // 1. Idle cost of the real detector with everything closed.
            MeetingDetectorOptions options = new MeetingDetectorOptions();
            options.AppAllowed = delegate { return false; };
            MeetingDetector idle = new MeetingDetector(options);
            idle.Start();
            Check(idle.WaitStarted(10000), "live: detector started");
            Thread.Sleep(2000);
            Process self = Process.GetCurrentProcess();
            self.Refresh();
            TimeSpan cpuBefore = self.TotalProcessorTime;
            Stopwatch wall = Stopwatch.StartNew();
            int seconds = 30;
            string idleSeconds = Environment.GetEnvironmentVariable("MURMUR_LIVE_DETECT_IDLE_SECONDS");
            if (!String.IsNullOrEmpty(idleSeconds)) seconds = int.Parse(idleSeconds);
            Thread.Sleep(seconds * 1000);
            self.Refresh();
            double cpuMs = (self.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            bool armed = idle.IsTimerArmed;
            idle.Dispose();
            Console.WriteLine("INFO: live idle cost over " + wall.Elapsed.TotalSeconds.ToString("0.0") + " s: " + cpuMs.ToString("0.0") + " ms CPU (whole test process), timer armed at end: " + armed);

            // 2. A spawned helper opens a capture stream; the session watcher must see its PID,
            //    and the classifier must ignore it because it is in this process's tree.
            RecordingSink sink = new RecordingSink();
            Exception failure = null;
            ManualResetEvent ready = new ManualResetEvent(false), done = new ManualResetEvent(false);
            int helperPid = 0;
            Thread mta = new Thread(delegate()
            {
                AudioSessionWatcher watcher = new AudioSessionWatcher();
                try
                {
                    watcher.Start(sink);
                    ready.Set();
                    Stopwatch waited = Stopwatch.StartNew();
                    while (waited.ElapsedMilliseconds < 15000)
                    {
                        if (watcher.WakeHandle.WaitOne(250)) watcher.Service();
                        bool seen;
                        lock (sink.ActivePids) seen = helperPid != 0 && sink.ActivePids.Contains(helperPid);
                        if (seen && Volatile.Read(ref sink.Inactive) > 0) break;
                    }
                }
                catch (Exception error) { failure = error; }
                finally { watcher.Dispose(); done.Set(); }
            });
            mta.SetApartmentState(ApartmentState.MTA);
            mta.IsBackground = true;
            mta.Start();
            Check(ready.WaitOne(10000), "live: session watcher started");
            ProcessStartInfo info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--hold-mic 4000");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            using (Process helper = Process.Start(info))
            {
                Volatile.Write(ref helperPid, helper.Id);
                Thread.Sleep(1500);
                MeetingMatch ownMatch;
                DetectVerdict ownVerdict = new MeetingClassifier(Process.GetCurrentProcess().Id).Classify(ProcessView.Snapshot(), helper.Id, null, out ownMatch);
                Check(ownVerdict == DetectVerdict.OwnProcess, "live: the running helper (a child of this process) is ignored as Murmur's own tree (" + ownVerdict + ")");
                helper.WaitForExit(20000);
            }
            done.WaitOne(20000);
            if (failure != null) throw new Exception("live: watcher failed: " + failure.Message);
            bool sawHelper;
            lock (sink.ActivePids) sawHelper = sink.ActivePids.Contains(helperPid);
            Check(sawHelper, "live: the session watcher saw the helper's capture session (pid " + helperPid + ")");
            Check(Volatile.Read(ref sink.Inactive) > 0, "live: the session went inactive when the helper closed the mic");
            Console.WriteLine("INFO: live capture session observed for helper pid " + helperPid + ".");
        }
    }
}
