using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Meetings;

namespace Murmur.Tests.App
{
    internal static class AppLoopbackTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                CheckStructLayouts();
                CheckActivationParams();
                CheckTargetResolution();
                CheckPickerChoices();
                CheckPlanner();
                CheckWatchdog();
                CheckControllerFallbacks();
                CheckMissingAppNeverWidens();
                CheckSettingsRoundTrip();
                CheckManifestField();
                CheckSessionRecordsCaptureSource();
                string live = Environment.GetEnvironmentVariable("MURMUR_LIVE_APPLOOP");
                if (live == "1") CheckLiveToneCapture();
                else Console.WriteLine("SKIP: live app capture (set MURMUR_LIVE_APPLOOP=1).");
                Console.WriteLine("PASS: App loopback layouts, activation params, target resolution, picker, planner, watchdog, fallbacks, settings and manifest (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void CheckStructLayouts()
        {
            Check(IntPtr.Size == 8, "tests run as x64");
            Check(Marshal.SizeOf(typeof(ProcessLoopbackNative.AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS)) == 8, "process loopback params are 8 bytes");
            Check(Marshal.SizeOf(typeof(ProcessLoopbackNative.AUDIOCLIENT_ACTIVATION_PARAMS)) == 12, "activation params are 12 bytes");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.AUDIOCLIENT_ACTIVATION_PARAMS), "ProcessLoopbackParams").ToInt32() == 4, "loopback params at offset 4");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS), "ProcessLoopbackMode").ToInt32() == 4, "loopback mode at offset 4");
            Check(Marshal.SizeOf(typeof(ProcessLoopbackNative.PROPVARIANT_BLOB)) == 24, "PROPVARIANT is 24 bytes");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.PROPVARIANT_BLOB), "vt").ToInt32() == 0, "vt at 0");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.PROPVARIANT_BLOB), "cbSize").ToInt32() == 8, "blob size at 8");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.PROPVARIANT_BLOB), "pBlobData").ToInt32() == 16, "blob pointer at 16");
            Check(Marshal.SizeOf(typeof(ProcessLoopbackNative.WAVEFORMATEX)) == 18, "WAVEFORMATEX is 18 bytes (Pack=1)");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.WAVEFORMATEX), "nSamplesPerSec").ToInt32() == 4, "sample rate at 4");
            Check(Marshal.OffsetOf(typeof(ProcessLoopbackNative.WAVEFORMATEX), "cbSize").ToInt32() == 16, "cbSize at 16");
        }

        private static void CheckActivationParams()
        {
            ProcessLoopbackNative.AUDIOCLIENT_ACTIVATION_PARAMS p = ProcessLoopbackNative.BuildActivationParams(4321);
            Check(p.ActivationType == 1, "activation type is process loopback");
            Check(p.ProcessLoopbackParams.TargetProcessId == 4321, "target pid stored");
            Check(p.ProcessLoopbackParams.ProcessLoopbackMode == 0, "include-tree mode");

            IntPtr paramsPtr = Marshal.AllocHGlobal(12);
            IntPtr blobPtr = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.StructureToPtr(p, paramsPtr, false);
                byte[] raw = new byte[12];
                Marshal.Copy(paramsPtr, raw, 0, 12);
                Check(BitConverter.ToInt32(raw, 0) == 1 && BitConverter.ToUInt32(raw, 4) == 4321 && BitConverter.ToInt32(raw, 8) == 0, "activation params bytes");

                ProcessLoopbackNative.PROPVARIANT_BLOB blob = ProcessLoopbackNative.BuildBlob(paramsPtr);
                Marshal.StructureToPtr(blob, blobPtr, false);
                byte[] pv = new byte[24];
                Marshal.Copy(blobPtr, pv, 0, 24);
                Check(BitConverter.ToUInt16(pv, 0) == 65, "VT_BLOB");
                Check(BitConverter.ToUInt32(pv, 8) == 12, "blob cbSize = 12");
                Check(BitConverter.ToInt64(pv, 16) == paramsPtr.ToInt64(), "blob points at params");
            }
            finally
            {
                Marshal.FreeHGlobal(paramsPtr);
                Marshal.FreeHGlobal(blobPtr);
            }

            AudioFormat fmt;
            string err;
            Check(AudioFormat.TryParse(ProcessLoopbackNative.CaptureFormatBytes(), out fmt, out err), "capture format parses: " + err);
            Check(fmt.SampleRate == 44100 && fmt.Channels == 2 && fmt.BlockAlign == 4, "44.1 kHz 16-bit stereo");

            string exe;
            Check(ProcessLoopbackNative.TryParseDeviceId(ProcessLoopbackNative.DeviceIdFor("Zoom.exe", 77), out exe) && exe == "Zoom.exe", "device id round-trip");
            Check(!ProcessLoopbackNative.TryParseDeviceId("{0.0.0.00000000}.{abc}", out exe), "endpoint ids are not app ids");

            Check(ProcessLoopbackSupport.ForBuild(18363) == LoopbackSupportLevel.Unsupported, "1909 unsupported");
            Check(ProcessLoopbackSupport.ForBuild(19045) == LoopbackSupportLevel.Experimental, "22H2 Win10 experimental");
            Check(ProcessLoopbackSupport.ForBuild(20348) == LoopbackSupportLevel.Supported, "20348 supported");
            Check(ProcessLoopbackSupport.CurrentBuild() > 0, "current build readable");
        }

        private static List<ProcessEntry> SampleProcesses()
        {
            List<ProcessEntry> list = new List<ProcessEntry>();
            list.Add(new ProcessEntry(4, 0, "System"));
            list.Add(new ProcessEntry(100, 4, "explorer.exe"));
            list.Add(new ProcessEntry(200, 100, "chrome.exe"));      // browser root
            list.Add(new ProcessEntry(201, 200, "chrome.exe"));      // gpu
            list.Add(new ProcessEntry(202, 200, "chrome.exe"));      // audio service (session owner)
            list.Add(new ProcessEntry(203, 202, "chrome.exe"));
            list.Add(new ProcessEntry(300, 100, "chrome.exe"));      // second, idle browser instance
            list.Add(new ProcessEntry(400, 100, "ms-teams.exe"));
            list.Add(new ProcessEntry(401, 400, "msedgewebview2.exe"));
            list.Add(new ProcessEntry(402, 401, "msedgewebview2.exe"));
            list.Add(new ProcessEntry(500, 100, "msedgewebview2.exe"));
            list.Add(new ProcessEntry(600, 100, "Murmur.exe"));
            list.Add(new ProcessEntry(601, 600, "claude.exe"));
            list.Add(new ProcessEntry(700, 700, "loop.exe"));         // self-parented
            list.Add(new ProcessEntry(800, 801, "cyc.exe"));
            list.Add(new ProcessEntry(801, 800, "cyc.exe"));          // parent cycle
            return list;
        }

        private static void CheckTargetResolution()
        {
            List<ProcessEntry> p = SampleProcesses();
            Check(ProcessTree.ResolveAppRoot(p, 202) == 200, "chrome audio service maps to browser root");
            Check(ProcessTree.ResolveAppRoot(p, 203) == 200, "deep chrome child maps to root");
            Check(ProcessTree.ResolveAppRoot(p, 402) == 400, "WebView2 audio maps to ms-teams host");
            Check(ProcessTree.ResolveAppRoot(p, 500) == 500, "stand-alone WebView2 stays itself");
            Check(ProcessTree.ResolveAppRoot(p, 9999) == 9999, "unknown pid unchanged");
            Check(ProcessTree.ResolveAppRoot(p, 700) == 700, "self-parented process terminates");
            int cyc = ProcessTree.ResolveAppRoot(p, 800);
            Check(cyc == 800 || cyc == 801, "parent cycle terminates");

            Check(ProcessTree.FindRootForExe(p, "CHROME.EXE", new int[] { 202 }) == 200, "exe resolution prefers the tree owning audio");
            Check(ProcessTree.FindRootForExe(p, "chrome.exe", null) == 200, "without audio prefer the largest tree");
            List<ProcessEntry> swapped = new List<ProcessEntry>(p);
            swapped.Add(new ProcessEntry(301, 300, "chrome.exe"));
            swapped.Add(new ProcessEntry(302, 300, "chrome.exe"));
            swapped.Add(new ProcessEntry(303, 300, "chrome.exe"));
            Check(ProcessTree.FindRootForExe(swapped, "chrome.exe", new int[] { 202 }) == 200, "audio beats size");
            Check(ProcessTree.FindRootForExe(swapped, "chrome.exe", new int[] { 303 }) == 300, "audio picks other tree");
            Check(ProcessTree.FindRootForExe(p, "ms-teams.exe", null) == 400, "teams root");
            Check(ProcessTree.FindRootForExe(p, "Zoom.exe", null) == 0, "missing app resolves to 0");

            HashSet<int> tree = ProcessTree.TreeOf(p, 200);
            Check(tree.Count == 4 && tree.Contains(203) && !tree.Contains(300), "include-tree set for chrome root");
        }

        private static void CheckPickerChoices()
        {
            List<ProcessEntry> p = SampleProcesses();
            List<AudioSessionInfo> s = new List<AudioSessionInfo>();
            s.Add(Session(202, "", true, 0.2f));
            s.Add(Session(402, "@%SystemRoot%\\foo.dll,-1", false, 0f));
            s.Add(Session(601, "", true, 0.5f));               // Murmur's own child: excluded
            AudioSessionInfo sys = Session(0, "System Sounds", false, 0f);
            sys.SystemSounds = true;
            s.Add(sys);
            List<CaptureAppChoice> choices = AudioSessionApps.BuildChoices(p, s, "Custom.exe", 600);
            Check(choices.Count >= 3, "choices listed");
            Check(choices[0].ExeName == "chrome.exe" && choices[0].PlayingAudio && choices[0].Running, "playing app first");
            Check(choices[0].Label.IndexOf("all tabs", StringComparison.Ordinal) >= 0, "browser labelled all tabs");
            Check(choices[1].ExeName == "ms-teams.exe" && !choices[1].PlayingAudio, "session app second");
            Check(choices[1].Label.IndexOf("experimental", StringComparison.Ordinal) >= 0, "teams labelled experimental");
            int zoom = -1, custom = -1, chromeCount = 0;
            for (int i = 0; i < choices.Count; i++)
            {
                if (choices[i].ExeName == "Zoom.exe") zoom = i;
                if (choices[i].ExeName == "Custom.exe") custom = i;
                if (string.Equals(choices[i].ExeName, "chrome.exe", StringComparison.OrdinalIgnoreCase)) chromeCount++;
                Check(!string.Equals(choices[i].ExeName, "claude.exe", StringComparison.OrdinalIgnoreCase), "claude never offered");
            }
            Check(zoom > 1 && !choices[zoom].Running && choices[zoom].Label.IndexOf("not running", StringComparison.Ordinal) >= 0, "known app listed when not running");
            Check(custom == choices.Count - 1, "saved custom app kept");
            Check(chromeCount == 1, "no duplicate entries");
            Check(AudioSessionApps.CleanExeName("C:\\Apps\\Zoom.exe") == "" && AudioSessionApps.CleanExeName(" Zoom.exe ") == "Zoom.exe" && AudioSessionApps.CleanExeName("zoom") == "", "exe names cleaned");
        }

        private static AudioSessionInfo Session(int pid, string name, bool active, float peak)
        {
            AudioSessionInfo i = new AudioSessionInfo();
            i.Pid = pid;
            i.DisplayName = name;
            i.Active = active;
            i.Peak = peak;
            return i;
        }

        private static void CheckPlanner()
        {
            List<ProcessEntry> p = SampleProcesses();
            Check(AppCapturePlanner.Plan(false, "chrome.exe", 26100, p).Decision == AppCaptureDecision.SystemAudio, "system mode stays system");
            Check(AppCapturePlanner.Plan(true, "", 26100, p).Decision == AppCaptureDecision.SystemAudio, "no app chosen stays system");
            Check(AppCapturePlanner.Plan(true, "C:\\x\\chrome.exe", 26100, p).Decision == AppCaptureDecision.SystemAudio, "invalid exe stays system");
            AppCapturePlan old = AppCapturePlanner.Plan(true, "chrome.exe", 18363, p);
            Check(old.Decision == AppCaptureDecision.BuildTooOld && old.Message.IndexOf("18363", StringComparison.Ordinal) >= 0, "build too old");
            AppCapturePlan missing = AppCapturePlanner.Plan(true, "Zoom.exe", 26100, p);
            Check(missing.Decision == AppCaptureDecision.AppNotRunning && missing.Message.IndexOf("Zoom isn't running", StringComparison.Ordinal) >= 0, "app not running");
            AppCapturePlan ok = AppCapturePlanner.Plan(true, "chrome.exe", 26100, p);
            Check(ok.Decision == AppCaptureDecision.AppAudio && !ok.Experimental && ok.DisplayName == "Google Chrome", "supported app plan");
            Check(AppCapturePlanner.Plan(true, "chrome.exe", 19045, p).Experimental, "19041..20347 experimental");
            AppCapturePlan teams = AppCapturePlanner.Plan(true, "ms-teams.exe", 26100, p);
            Check(teams.Decision == AppCaptureDecision.AppAudio && teams.Experimental && teams.Message.Length > 0, "teams experimental warning");
        }

        private static void CheckWatchdog()
        {
            SilentCaptureWatchdog w = new SilentCaptureWatchdog();
            int probes = 0;
            bool fired = false;
            for (double t = 0; t <= 25000; t += 10)
            {
                if (w.NotePacket(t, true)) { probes++; if (w.NoteProbe(t, true)) { Check(!fired, "fires once"); fired = true; } }
            }
            Check(fired && w.Fired, "zeros for 20 s while audible fires");
            Check(probes <= 9, "probes are rate limited (" + probes + ")");

            SilentCaptureWatchdog quiet = new SilentCaptureWatchdog();
            for (double t = 0; t <= 60000; t += 10)
                if (quiet.NotePacket(t, true)) Check(!quiet.NoteProbe(t, false), "silent app never fires");

            SilentCaptureWatchdog reset = new SilentCaptureWatchdog();
            bool resetFired = false;
            for (double t = 0; t <= 60000; t += 10)
            {
                bool zero = ((long)t % 15000) != 0; // real sound every 15 s
                if (reset.NotePacket(t, zero) && reset.NoteProbe(t, true)) resetFired = true;
            }
            Check(!resetFired, "real audio resets the silence window");
        }

        private sealed class FakeProcesses : IProcessSnapshotSource
        {
            public List<ProcessEntry> List;
            public int Calls;
            public List<ProcessEntry> Snapshot() { Calls++; return new List<ProcessEntry>(List); }
        }

        private sealed class FakeSessions : IAudioSessionSource
        {
            public List<AudioSessionInfo> List = new List<AudioSessionInfo>();
            public List<AudioSessionInfo> Sessions() { return new List<AudioSessionInfo>(List); }
        }

        private sealed class MarkerBackend : IAudioStreamBackend
        {
            public int Open(bool loopback, AutoResetEvent callbackEvent, out AudioEndpointInfo info, out string error)
            {
                info = new AudioEndpointInfo();
                info.DeviceId = "{0.0.0.00000000}.{system}";
                info.FriendlyName = "Speakers";
                info.Format = new AudioFormat(AudioSampleEncoding.Pcm, 16000, 1, 16, 16, 2, false);
                error = null;
                return 0;
            }
            public int Start() { return 0; }
            public WasapiPacketStatus ReadNextPacket(ref byte[] buffer, out int byteCount, out int frameCount, out bool silent, out bool discontinuity, out ulong qpc, out bool tsError, out int hr)
            {
                byteCount = 0; frameCount = 0; silent = false; discontinuity = false; qpc = 0; tsError = true; hr = 0;
                return WasapiPacketStatus.Empty;
            }
            public void Stop() { }
            public void Close() { }
        }

        private static void CheckControllerFallbacks()
        {
            double now = 0;
            FakeProcesses procs = new FakeProcesses();
            procs.List = SampleProcesses();
            FakeSessions sessions = new FakeSessions();
            sessions.List.Add(Session(202, "", true, 0.3f));
            int systemCreated = 0;
            AppCaptureController c = new AppCaptureController("chrome.exe", null, procs, sessions, delegate { return now; },
                delegate { systemCreated++; return new MarkerBackend(); }, new SilentCaptureWatchdog());
            List<string> cannot = new List<string>();
            List<string> notices = new List<string>();
            c.CannotCaptureSeparately += delegate(string m) { cannot.Add(m); };
            c.Notice += delegate(string m) { notices.Add(m); };

            int pid;
            string error;
            Check(c.ResolveTarget(out pid, out error) && pid == 200 && c.LastTargetPid == 200, "controller resolves browser root");

            // App restarted with a new PID: re-resolved by exe name.
            List<ProcessEntry> restarted = new List<ProcessEntry>();
            restarted.Add(new ProcessEntry(100, 4, "explorer.exe"));
            restarted.Add(new ProcessEntry(900, 100, "chrome.exe"));
            restarted.Add(new ProcessEntry(901, 900, "chrome.exe"));
            procs.List = restarted;
            Check(c.ResolveTarget(out pid, out error) && pid == 900, "restarted app re-resolved to new root");

            // App gone: fails with a clear reason, one notice, still never system.
            procs.List = new List<ProcessEntry>();
            Check(!c.ResolveTarget(out pid, out error) && error.IndexOf("not running", StringComparison.Ordinal) >= 0, "missing app reported");
            c.ResolveTarget(out pid, out error);
            Check(notices.Count == 1, "missing-app notice raised once");
            for (int i = 0; i < 5; i++) Check(c.CreateBackend() is ProcessLoopbackBackend, "factory stays app-only");
            Check(systemCreated == 0, "never widened silently");
            procs.List = restarted;
            Check(c.ResolveTarget(out pid, out error), "app back");

            // Activation keeps failing: one consent request.
            c.ReportActivation(false, "x");
            c.ReportActivation(false, "x");
            Check(cannot.Count == 0, "no warning before 3 failures");
            c.ReportActivation(false, "x");
            c.ReportActivation(false, "x");
            Check(cannot.Count == 1, "activation failures warn once");

            // Zeros while the app is audible (fresh controller so the warning can fire).
            procs.List = SampleProcesses();
            AppCaptureController z = new AppCaptureController("chrome.exe", "Chrome", procs, sessions, delegate { return now; }, null, new SilentCaptureWatchdog());
            int zeroWarn = 0;
            z.CannotCaptureSeparately += delegate { zeroWarn++; };
            Check(z.ResolveTarget(out pid, out error), "zero test target");
            Check(z.AppAudible(), "app session in tree is audible");
            for (now = 0; now <= 25000; now += 10) z.NotePacket(true);
            Check(zeroWarn == 1, "zeros for 20 s while audible warns once");

            sessions.List.Clear();
            sessions.List.Add(Session(202, "", true, 0f));
            AppCaptureController q = new AppCaptureController("chrome.exe", "Chrome", procs, sessions, delegate { return now; }, null, new SilentCaptureWatchdog());
            int quietWarn = 0;
            q.CannotCaptureSeparately += delegate { quietWarn++; };
            q.ResolveTarget(out pid, out error);
            double start = now;
            for (; now <= start + 60000; now += 10) q.NotePacket(true);
            Check(quietWarn == 0, "silent app (nobody talking) does not warn");

            // Consent given: next backend is the system one.
            q.SwitchToSystem();
            Check(q.SwitchedToSystem && !(q.CreateBackend() is ProcessLoopbackBackend), "switch only after consent");
            Check(c.CreateBackend() is ProcessLoopbackBackend && systemCreated == 0, "other controller unaffected");
        }

        private static void CheckMissingAppNeverWidens()
        {
            FakeProcesses procs = new FakeProcesses();
            procs.List = new List<ProcessEntry>();
            AppCaptureController c = new AppCaptureController("Zoom.exe", null, procs, new FakeSessions(), delegate { return 0.0; }, null, null);
            long written = 0;
            List<string> reasons = new List<string>();
            AudioEndpointInfo opened = null;
            double clock = 0;
            using (MeetingAudioStream stream = new MeetingAudioStream(true, "Them", c.CreateBackend, delegate { clock += 50; return clock; }, 0,
                delegate(short[] s, int o, int n) { Interlocked.Add(ref written, n); }))
            {
                stream.GapRecorded += delegate(long a, long b, string r) { lock (reasons) reasons.Add(r); };
                stream.DeviceOpened += delegate(AudioEndpointInfo i) { opened = i; };
                stream.Start();
                Thread.Sleep(700);
                stream.Stop(3000);
            }
            Check(opened == null, "no device opened while app missing");
            Check(procs.Calls >= 2, "target re-resolved on retry (" + procs.Calls + ")");
            Check(written > 0, "timeline zero-filled while app missing");
            Check(reasons.Count >= 1 && reasons[0].IndexOf("Zoom is not running", StringComparison.Ordinal) >= 0, "gap reason names the app");
        }

        private static void CheckSettingsRoundTrip()
        {
            string dir = Path.Combine(Path.GetTempPath(), "murmur-apploop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                AppSettings defaults = new AppSettings();
                Check(!defaults.MeetingCaptureAppOnly && defaults.MeetingCaptureApp == "", "defaults: all system audio");
                string path = Path.Combine(dir, "settings.ini");
                AppSettings s = new AppSettings();
                s.MeetingCaptureAppOnly = true;
                s.MeetingCaptureApp = "Zoom.exe";
                s.Save(path);
                AppSettings loaded = AppSettings.Load(path);
                Check(loaded.MeetingCaptureAppOnly && loaded.MeetingCaptureApp == "Zoom.exe", "app-only choice round-trips");

                s.MeetingCaptureAppOnly = false;
                s.Save(path);
                loaded = AppSettings.Load(path);
                Check(!loaded.MeetingCaptureAppOnly && loaded.MeetingCaptureApp == "Zoom.exe", "app remembered while system mode");

                File.WriteAllText(path, "MeetingCaptureAppOnly=True\r\nMeetingCaptureApp=C:\\evil\\x.exe\r\n");
                loaded = AppSettings.Load(path);
                Check(loaded.MeetingCaptureApp == "", "path-like exe rejected");
                File.WriteAllText(path, "MeetingCaptureApp=notes.txt\r\n");
                Check(AppSettings.Load(path).MeetingCaptureApp == "", "non-exe rejected");
            }
            finally
            {
                try { Directory.Delete(dir, true); }
                catch (Exception) { }
            }
        }

        private static void CheckManifestField()
        {
            string dir = Path.Combine(Path.GetTempPath(), "murmur-apploop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "manifest.json");
                MeetingManifest m = new MeetingManifest();
                m.StartUtc = DateTime.UtcNow;
                m.Save(path);
                string json = File.ReadAllText(path);
                Check(json.IndexOf("\"capture_source\": {\"mode\": \"system\"", StringComparison.Ordinal) >= 0, "default capture source is system");
                MeetingManifest back = MeetingManifest.Load(path);
                Check(back.CaptureMode == "system" && back.CaptureSwitchedMs == -1, "system round-trip");

                m.CaptureMode = MeetingManifest.CaptureAppOnly;
                m.CaptureApp = "Zoom.exe";
                m.CaptureAppName = "Zoom";
                m.CaptureSwitchedMs = 12345;
                m.Save(path);
                back = MeetingManifest.Load(path);
                Check(back.CaptureMode == "app" && back.CaptureApp == "Zoom.exe" && back.CaptureAppName == "Zoom" && back.CaptureSwitchedMs == 12345, "app capture round-trip");

                File.WriteAllText(path, "{\"version\": 1, \"id\": \"x\", \"status\": \"finished\"}");
                back = MeetingManifest.Load(path);
                Check(back != null && back.CaptureMode == "system" && back.CaptureSwitchedMs == -1, "older manifests read as system");
            }
            finally
            {
                try { Directory.Delete(dir, true); }
                catch (Exception) { }
            }
        }

        private sealed class NullTranscriber : IMeetingTranscriber
        {
            public bool IsReady(out string reason) { reason = null; return true; }
            public void Prewarm() { }
            public MeetingTranscribeOutcome Transcribe(float[] pcm16k, string[] vocabulary)
            {
                MeetingTranscribeOutcome o = new MeetingTranscribeOutcome();
                o.Ok = true;
                return o;
            }
        }

        private sealed class AppMarkerBackend : IAudioStreamBackend
        {
            private readonly bool invalidate;
            private bool done;
            public AppMarkerBackend(bool invalidate) { this.invalidate = invalidate; }
            public int Open(bool loopback, AutoResetEvent callbackEvent, out AudioEndpointInfo info, out string error)
            {
                info = new AudioEndpointInfo();
                info.DeviceId = ProcessLoopbackNative.DeviceIdFor("Zoom.exe", 42);
                info.FriendlyName = "Zoom";
                info.Format = new AudioFormat(AudioSampleEncoding.Pcm, 16000, 1, 16, 16, 2, false);
                error = null;
                return 0;
            }
            public int Start() { return 0; }
            public WasapiPacketStatus ReadNextPacket(ref byte[] buffer, out int byteCount, out int frameCount, out bool silent, out bool discontinuity, out ulong qpc, out bool tsError, out int hr)
            {
                byteCount = 0; frameCount = 0; silent = false; discontinuity = false; qpc = 0; tsError = true; hr = 0;
                if (invalidate && !done) { done = true; hr = WasapiNative.AudclntEDeviceInvalidated; return WasapiPacketStatus.DeviceInvalidated; }
                return WasapiPacketStatus.Empty;
            }
            public void Stop() { }
            public void Close() { }
        }

        private static void CheckSessionRecordsCaptureSource()
        {
            string dir = Path.Combine(Path.GetTempPath(), "murmur-apploop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                int opens = 0;
                MeetingOptions options = new MeetingOptions();
                options.MeetingsDirectory = dir;
                options.MicBackendFactory = delegate { return new MarkerBackend(); };
                options.LoopbackBackendFactory = delegate
                {
                    // First open is the app; after the simulated consent switch it is the system endpoint.
                    return Interlocked.Increment(ref opens) == 1 ? (IAudioStreamBackend)new AppMarkerBackend(true) : new MarkerBackend();
                };
                options.CaptureApp = "Zoom.exe";
                options.CaptureAppName = "Zoom";
                MeetingSession session = new MeetingSession(options, new NullTranscriber());
                session.Start();
                Thread.Sleep(900);
                Check(session.StopAndWait(10000), "session finished");
                MeetingManifest m = MeetingManifest.Load(Path.Combine(session.FolderPath, MeetingPaths.ManifestName));
                session.Dispose();
                Check(m.CaptureMode == "app" && m.CaptureApp == "Zoom.exe" && m.CaptureAppName == "Zoom", "session records app capture source");
                Check(opens >= 2 && m.CaptureSwitchedMs >= 0, "switch to system audio recorded (" + opens + ", " + m.CaptureSwitchedMs + ")");
            }
            finally
            {
                try { Directory.Delete(dir, true); }
                catch (Exception) { }
            }
        }

        // ---- Live (MURMUR_LIVE_APPLOOP=1): capture only a spawned quiet tone player ----

        private sealed class SinglePidSource : IProcessSnapshotSource
        {
            private readonly int pid;
            public SinglePidSource(int pid) { this.pid = pid; }
            public List<ProcessEntry> Snapshot()
            {
                List<ProcessEntry> l = new List<ProcessEntry>();
                try { Process.GetProcessById(pid); l.Add(new ProcessEntry(pid, 0, "powershell.exe")); }
                catch (ArgumentException) { }
                return l;
            }
        }

        private static void CheckLiveToneCapture()
        {
            const double toneHz = 1000.0;
            const double amplitude = 0.03; // about -30 dBFS: quiet
            string dir = "D:\\murmur-dev\\tmp\\apploop";
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "tone-" + Guid.NewGuid().ToString("N") + ".wav");
            WriteToneWav(wav, 44100, toneHz, amplitude, 2.5);
            Process player = null;
            List<short> captured = new List<short>();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"(New-Object System.Media.SoundPlayer '" + wav + "').PlaySync()\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                player = Process.Start(psi);

                AppCaptureController c = new AppCaptureController("powershell.exe", "Tone player", new SinglePidSource(player.Id), new WasapiAudioSessionSource(),
                    delegate { return 0.0; }, null, null);
                string firstOpen = null;
                List<string> diag = new List<string>();
                c.Diagnostic += delegate(string l) { lock (diag) diag.Add(l); };
                long anchor = Stopwatch.GetTimestamp();
                double freqMs = Stopwatch.Frequency / 1000.0;
                using (MeetingAudioStream stream = new MeetingAudioStream(true, "Them", c.CreateBackend,
                    delegate { return (Stopwatch.GetTimestamp() - anchor) / freqMs; }, MeetingAudioStream.StopwatchTicksToHns(anchor),
                    delegate(short[] s, int o, int n) { lock (captured) for (int i = 0; i < n; i++) captured.Add(s[o + i]); }))
                {
                    stream.DeviceOpened += delegate(AudioEndpointInfo i) { if (firstOpen == null) firstOpen = i.DeviceId; };
                    stream.Diagnostic += delegate(string l) { lock (diag) diag.Add(l); };
                    stream.Start();
                    bool sessionSeen = false, audible = false;
                    for (int i = 0; i < 20 && !player.HasExited && !(sessionSeen && audible); i++)
                    {
                        Thread.Sleep(100);
                        List<AudioSessionInfo> live = AudioSessionApps.RunOnMta(delegate { return new WasapiAudioSessionSource().Sessions(); }, 3000);
                        if (live == null) continue;
                        foreach (AudioSessionInfo s in live)
                        {
                            if (s.Pid != player.Id) continue;
                            sessionSeen = true;
                            if (s.Active && s.Peak >= AppCaptureController.AudiblePeak) audible = true;
                        }
                    }
                    Check(sessionSeen, "live: tone player's render session enumerated");
                    Check(audible, "live: session peak meter shows the tone");
                    player.WaitForExit(8000);
                    Thread.Sleep(300);
                    stream.Stop(4000);
                }
                Check(firstOpen != null && firstOpen.StartsWith("process:powershell.exe:", StringComparison.Ordinal), "live: process loopback opened (" + (firstOpen ?? string.Join(" | ", diag.ToArray())) + ")");

                short[] pcm;
                lock (captured) pcm = captured.ToArray();
                // Analyse the loudest 1 s window.
                int win = 16000;
                int bestStart = 0;
                double bestEnergy = -1;
                for (int start = 0; start + win <= pcm.Length; start += 1600)
                {
                    double e = 0;
                    for (int i = start; i < start + win; i++) e += (double)pcm[i] * pcm[i];
                    if (e > bestEnergy) { bestEnergy = e; bestStart = start; }
                }
                Check(pcm.Length >= win, "live: captured at least 1 s (" + pcm.Length + " samples)");
                double rms = Math.Sqrt(bestEnergy / win) / 32768.0;
                double at = Goertzel(pcm, bestStart, win, toneHz);
                double off1 = Goertzel(pcm, bestStart, win, 700.0);
                double off2 = Goertzel(pcm, bestStart, win, 1500.0);
                Console.WriteLine("LIVE: build " + ProcessLoopbackSupport.CurrentBuild() + ", " + pcm.Length + " samples, rms " + rms.ToString("0.0000")
                    + " (expected ~" + (amplitude / Math.Sqrt(2)).ToString("0.0000") + "), 1 kHz/700 Hz power ratio " + (at / Math.Max(off1, 1e-9)).ToString("0") + ", 1 kHz/1.5 kHz " + (at / Math.Max(off2, 1e-9)).ToString("0"));
                Check(rms > 0.003 && rms < 0.06, "live: tone level plausible (" + rms + ")");
                Check(at > 100 * off1 && at > 100 * off2, "live: dominant frequency is 1 kHz");
            }
            finally
            {
                if (player != null)
                {
                    try { if (!player.HasExited) player.Kill(); }
                    catch (Exception) { }
                    player.Dispose();
                }
                try { File.Delete(wav); }
                catch (Exception) { }
                captured.Clear();
            }
        }

        private static double Goertzel(short[] pcm, int start, int count, double hz)
        {
            double k = 2.0 * Math.Cos(2.0 * Math.PI * hz / 16000.0);
            double s1 = 0, s2 = 0;
            for (int i = start; i < start + count; i++)
            {
                double s0 = pcm[i] / 32768.0 + k * s1 - s2;
                s2 = s1;
                s1 = s0;
            }
            return s1 * s1 + s2 * s2 - k * s1 * s2;
        }

        private static void WriteToneWav(string path, int rate, double hz, double amplitude, double seconds)
        {
            int n = (int)(rate * seconds);
            using (BinaryWriter w = new BinaryWriter(File.Create(path)))
            {
                w.Write(Encoding.ASCII.GetBytes("RIFF"));
                w.Write(36 + n * 2);
                w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(rate);
                w.Write(rate * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(Encoding.ASCII.GetBytes("data"));
                w.Write(n * 2);
                for (int i = 0; i < n; i++)
                {
                    double fade = Math.Min(1.0, Math.Min(i, n - i) / (rate * 0.02));
                    w.Write((short)Math.Round(amplitude * fade * 32767.0 * Math.Sin(2.0 * Math.PI * hz * i / rate)));
                }
            }
        }
    }
}
