using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Ui;

namespace Murmur.Tests.App
{
    internal static class StartupTests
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
                CheckArguments();
                CheckDataLocation();
                CheckInstanceSignal();
                CheckFailureFormatting();
                CheckReportWriting();
                CheckSelfInstall();
                CheckMicReadiness();
                CheckBackupLifecycle();
                CheckCancelledDeliveryKeepsBackup();
                CheckMicFailure();
                CheckTeachTerm();
                Console.WriteLine("PASS: Startup argument boundaries, duplicate signaling, error reporting, honest mic readiness and failure, and the take backup lifecycle (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static void Set(TrayApp app, string field, object value)
        {
            typeof(TrayApp).GetField(field, Private).SetValue(app, value);
        }

        // The pill says "Recording" only after the microphone delivered audio for this very take.
        private static void CheckMicReadiness()
        {
            Check(MicReadiness.PromoteToRecording(4, 4, true, false), "captured audio promotes the local take");
            Check(!MicReadiness.PromoteToRecording(3, 4, true, false), "audio of an older take promotes nothing");
            Check(!MicReadiness.PromoteToRecording(0, 0, true, false), "audio without a take promotes nothing");
            Check(!MicReadiness.PromoteToRecording(4, 4, false, false), "a Claude take waits for Claude to listen");
            Check(!MicReadiness.PromoteToRecording(4, 4, true, true), "a take that is finishing stays in Working");

            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            using (OverlayWindow overlay = new OverlayWindow())
            {
                Set(app, "_overlay", overlay);
                Set(app, "_takeId", 4);
                Set(app, "_takeLocal", true);
                overlay.ShowMode(OverlayMode.Starting, "");
                MethodInfo started = typeof(TrayApp).GetMethod("OnMicCaptureStarted", Private);
                started.Invoke(app, new object[] { 3 });
                Check(overlay.Mode == OverlayMode.Starting, "a stale capture event leaves the pill on Starting");
                started.Invoke(app, new object[] { 4 });
                Check(overlay.Mode == OverlayMode.Recording, "CaptureStarted moves the pill from Starting to Recording");
            }
        }

        private static TakeBackupState? StateOf(TakeBackupRecorder recorder, string root, int takeId)
        {
            foreach (TakeBackupRecord record in recorder.ListBackups(root))
                if (record.Id == ids[takeId]) return record.State;
            return null;
        }

        private static readonly Dictionary<int, string> ids = new Dictionary<int, string>();

        private static void Record(TakeBackupLifecycle backups, int takeId, int samples)
        {
            Check(backups.Begin(takeId), "backup " + takeId + " starts");
            if (samples > 0) backups.Enqueue(new short[samples], samples);
        }

        private static int FilesIn(string root)
        {
            return Directory.Exists(root) ? Directory.GetFiles(root).Length : 0;
        }

        private static void CheckBackupLifecycle()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-backups-" + Guid.NewGuid().ToString("N"));
            TakeBackupRecorder recorder = new TakeBackupRecorder();
            List<string> settled = new List<string>();
            TakeBackupLifecycle backups = new TakeBackupLifecycle(recorder, root, null, delegate(TakeBackupRecord record, bool clean)
            {
                ids[record.TakeId] = record.Id;
                lock (settled) settled.Add(record.TakeId + ":" + clean);
            });
            try
            {
                // Esc while recording, and Esc after the recording was sealed: gone for good.
                Record(backups, 1, 1600);
                backups.Cancel(1);
                Record(backups, 2, 1600);
                backups.Seal(2);
                backups.Cancel(2);
                backups.Complete(2, false, TakeBackupPolicy.ArchiveAll);
                Check(backups.WaitIdle(8000) && FilesIn(root) == 0, "cancelling deletes the recording and its metadata");

                // Archive all: kept, marked Completed. Samples after the seal belong to no take.
                Record(backups, 3, 1600);
                backups.Seal(3);
                backups.Enqueue(new short[1600], 1600);
                backups.Complete(3, true, TakeBackupPolicy.ArchiveAll);
                Check(backups.WaitIdle(8000) && StateOf(recorder, root, 3) == TakeBackupState.Completed, "ArchiveAll keeps a delivered take as Completed");
                Check(recorder.ListBackups(root)[0].SampleCount == 1600, "the sealed recording holds exactly the take's audio");
                Check(!backups.Complete(3, false, TakeBackupPolicy.ArchiveAll), "a take without a recording of its own says so");
                Check(backups.WaitIdle(8000) && StateOf(recorder, root, 3) == TakeBackupState.Completed, "only the first outcome of a take counts");

                // Failures only: deleted after a clean delivery, kept after anything else.
                Record(backups, 4, 1600);
                backups.Complete(4, true, TakeBackupPolicy.FailuresOnly);
                Check(backups.WaitIdle(8000) && StateOf(recorder, root, 4) == null && FilesIn(root) == 2, "FailuresOnly deletes a delivered take");
                Record(backups, 5, 1600);
                Check(backups.Complete(5, false, TakeBackupPolicy.FailuresOnly), "a failed take has a recording to retry");
                Check(TrayNotices.TakeFailed("Model not loaded.", true) == "Model not loaded. To try again, choose Retry last take in the Murmur menu."
                    && TrayNotices.TakeFailed("Model not loaded.", false) == "Model not loaded.", "the failure notice offers a retry only when there is one");
                Check(TrayNotices.Microphone("Microphone could not be opened.").StartsWith("Microphone could not be opened. Check ", StringComparison.Ordinal)
                    && !TrayNotices.Microphone("It failed; restart Murmur before trying again.").Contains("Check "), "a microphone notice has one next step");
                Record(backups, 6, 1600);
                backups.MarkUncertain(6);
                backups.Complete(6, true, TakeBackupPolicy.FailuresOnly);
                Record(backups, 7, 0);
                backups.Complete(7, false, TakeBackupPolicy.FailuresOnly);
                Check(backups.WaitIdle(8000), "the background lane finishes");
                Check(StateOf(recorder, root, 5) == TakeBackupState.Failed, "FailuresOnly keeps a failed take");
                Check(StateOf(recorder, root, 6) == TakeBackupState.Failed, "a suspect transcript keeps its recording even when it was delivered");
                Check(FilesIn(root) == 6, "a take without any audio leaves no file");
                Check(String.Join(",", settled.ToArray()) == "3:True,4:True,5:False,6:False", "outcomes are reported in order (got " + String.Join(",", settled.ToArray()) + ")");

                // Reading a recording back in blocks gives every sample once, and may be replayed.
                BackupAudioReader reader = new BackupAudioReader(Path.Combine(root, ids[5] + ".wav"));
                for (int pass = 0; pass < 2; pass++)
                {
                    int total = 0;
                    reader.Emit(delegate(short[] block, int offset, int count) { total += count; });
                    Check(total == 1600 && reader.SampleCount == 1600 && !reader.Incomplete, "a backup replays completely");
                }

                backups.Prune(3);
                Check(backups.WaitIdle(8000) && FilesIn(root) == 6, "recordings inside the retention time stay");
            }
            finally
            {
                backups.WaitIdle(8000);
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        // A paste that never happened must not count as delivered.
        private static void CheckCancelledDeliveryKeepsBackup()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-backups-" + Guid.NewGuid().ToString("N"));
            TakeBackupRecorder recorder = new TakeBackupRecorder();
            TakeBackupLifecycle backups = new TakeBackupLifecycle(recorder, root, null, delegate(TakeBackupRecord record, bool clean) { ids[record.TakeId] = record.Id; });
            try
            {
                AppSettings settings = new AppSettings();
                settings.TakeBackupPolicy = TakeBackupPolicy.FailuresOnly;
                TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
                Set(app, "_backups", backups);
                Set(app, "_settings", settings);
                Set(app, "_clipboardRestore", new ClipboardRestore());
                Record(backups, 21, 1600);
                Set(app, "_pendingDeliveryTakeId", 21);
                typeof(TrayApp).GetMethod("CancelPendingPaste", Private).Invoke(app, null); // the next take starts
                typeof(TrayApp).GetMethod("CancelPendingPaste", Private).Invoke(app, null);
                Check(backups.WaitIdle(8000) && StateOf(recorder, root, 21) == TakeBackupState.Failed, "a cancelled paste keeps the recording as Failed");
            }
            finally
            {
                backups.WaitIdle(8000);
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        // A microphone that fails during a take: what was said is transcribed and its recording kept;
        // one that never delivered anything ends the take with the reason.
        private static void CheckMicFailure()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-mic-" + Guid.NewGuid().ToString("N"));
            TakeBackupRecorder recorder = new TakeBackupRecorder();
            TakeBackupLifecycle backups = new TakeBackupLifecycle(recorder, Path.Combine(root, "backups"), null, delegate(TakeBackupRecord record, bool clean)
            {
                ids[record.TakeId] = record.Id;
            });
            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { });
            try
            {
                using (OverlayWindow overlay = new OverlayWindow())
                using (MicLevelMeter mic = new MicLevelMeter(new TakeAudioBuffer()))
                using (LocalTranscriber local = new LocalTranscriber(delegate { return LocalHardwareFacts.Unknown(); }))
                using (Control ui = new Control())
                {
                    ui.CreateControl();
                    AppSettings settings = new AppSettings();
                    settings.ModelsDirectory = Path.Combine(root, "models");
                    settings.TakeBackupPolicy = TakeBackupPolicy.FailuresOnly;
                    settings.PillAlerts = false; // the full messages; WiringTests covers the alerts
                    TakeAudioBuffer audio = new TakeAudioBuffer();
                    TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
                    Set(app, "_log", new AppLog(Path.Combine(root, "log.txt")));
                    Set(app, "_overlay", overlay);
                    Set(app, "_mic", mic);
                    Set(app, "_local", local);
                    Set(app, "_localLock", new object());
                    Set(app, "_cachedChunkLock", new object());
                    Set(app, "_liveTypeQueue", new Queue<string>());
                    Set(app, "_liveHeldPrefixWords", new List<string>());
                    Set(app, "_liveTypedBuilder", new StringBuilder());
                    Set(app, "_ui", ui);
                    Set(app, "_settings", settings);
                    Set(app, "_textRulesPath", Path.Combine(root, "missing-rules.json"));
                    Set(app, "_backups", backups);
                    Set(app, "_takeAudio", audio);
                    Set(app, "_input", hook);
                    Set(app, "_clipboardRestore", new ClipboardRestore());
                    MethodInfo failed = typeof(TrayApp).GetMethod("OnMicError", Private);

                    Set(app, "_takeId", 31);
                    Set(app, "_takeLocal", true);
                    audio.Begin(31);
                    Record(backups, 31, 1600);
                    short[] speech = new short[16000];
                    for (int i = 0; i < speech.Length; i++) speech[i] = (short)(8000 * Math.Sin(i * 0.2));
                    audio.Append(speech, 0, speech.Length);
                    failed.Invoke(app, new object[] { 30, "Microphone disconnected or changed." });
                    Check(!(bool)Value(app, "_stopping"), "an older take's microphone error ends nothing");
                    failed.Invoke(app, new object[] { 31, "Microphone disconnected or changed." });
                    Check((bool)Value(app, "_stopping") && (string)Value(app, "_resultNote") == " \u00B7 microphone stopped", "a lost microphone finishes the take with a notice");
                    failed.Invoke(app, new object[] { 31, "Microphone stopped delivering audio." });
                    Check((string)Value(app, "_resultNote") == " \u00B7 microphone stopped", "a second error while finishing changes nothing");
                    for (int i = 0; i < 500 && (int)Value(app, "_takeId") != 0; i++)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    Check((int)Value(app, "_takeId") == 0 && overlay.AccessibleName.StartsWith("Local transcription failed", StringComparison.Ordinal), "the partial audio went to the transcriber");
                    Check(backups.WaitIdle(8000) && StateOf(recorder, Path.Combine(root, "backups"), 31) == TakeBackupState.Failed, "its recording is kept");

                    // Even a clean delivery keeps the recording: the end is missing.
                    Record(backups, 32, 1600);
                    Set(app, "_takeId", 32);
                    Set(app, "_takeLocal", true);
                    audio.Begin(32);
                    audio.Append(speech, 0, speech.Length);
                    failed.Invoke(app, new object[] { 32, "Microphone disconnected or changed." });
                    backups.Complete(32, true, TakeBackupPolicy.FailuresOnly);
                    Check(backups.WaitIdle(8000) && StateOf(recorder, Path.Combine(root, "backups"), 32) == TakeBackupState.Failed, "a cut-off take counts as uncertain");
                    for (int i = 0; i < 500 && (int)Value(app, "_takeId") != 0; i++)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }

                    int files = FilesIn(Path.Combine(root, "backups"));
                    Record(backups, 33, 0);
                    Set(app, "_takeId", 33);
                    Set(app, "_takeLocal", true);
                    Set(app, "_resultNote", null);
                    audio.Begin(33);
                    overlay.ShowMode(OverlayMode.Starting, "");
                    failed.Invoke(app, new object[] { 33, "Microphone did not start (no audio received)." });
                    Check((int)Value(app, "_takeId") == 0 && overlay.Mode == OverlayMode.Error
                        && overlay.AccessibleName == "Microphone did not start (no audio received).", "a microphone without any audio ends the take with the reason");
                    Check((string)Value(app, "_resultNote") == null && !audio.HasRescueAudio, "no empty audio is transcribed or kept");
                    Check(backups.WaitIdle(8000) && FilesIn(Path.Combine(root, "backups")) == files, "and no empty recording is left");

                    // Claude records with its own microphone.
                    Set(app, "_takeId", 7);
                    Set(app, "_takeLocal", false);
                    audio.Begin(7);
                    failed.Invoke(app, new object[] { 7, "Microphone could not be opened." });
                    Check((int)Value(app, "_takeId") == 7 && !(bool)Value(app, "_stopping"), "a Claude take goes on without Murmur's own microphone");

                    System.Windows.Forms.Timer idle = (System.Windows.Forms.Timer)Value(app, "_idleTimer");
                    if (idle != null) idle.Dispose();
                }
            }
            finally
            {
                hook.Dispose();
                backups.WaitIdle(8000);
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static object Value(TrayApp app, string field)
        {
            return typeof(TrayApp).GetField(field, Private).GetValue(app);
        }

        // The starting word for Teach a word comes from another process's message.
        private static void CheckTeachTerm()
        {
            Check(TrayApp.SanitizeTeachTerm(null) == "" && TrayApp.SanitizeTeachTerm(" \r\n\t ") == "", "nothing to teach is an empty field");
            Check(TrayApp.SanitizeTeachTerm("  Kuber\r\nnetes\0 ") == "Kuber  netes", "control characters become spaces");
            string longest = new string('a', TextRules.MaxPhraseLength);
            Check(TrayApp.SanitizeTeachTerm(longest + "bc") == longest, "the term is capped");
            string cut = new string('a', TextRules.MaxPhraseLength - 1);
            Check(TrayApp.SanitizeTeachTerm(cut + "\U0001F600") == cut, "the cap never leaves half a character");
        }

        private static void CheckSelfInstall()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-selfinstall-" + Guid.NewGuid().ToString("N"));
            try
            {
                string install = Path.Combine(root, "Local", "Murmur");
                string downloads = Path.Combine(root, "Downloads");
                string portable = Path.Combine(root, "Portable");
                string linked = Path.Combine(root, "Linked");
                Directory.CreateDirectory(install); Directory.CreateDirectory(downloads);
                Directory.CreateDirectory(Path.Combine(portable, "data")); Directory.CreateDirectory(linked);
                File.WriteAllText(Path.Combine(linked, "data-location.txt"), @"C:\data");
                Check(SelfInstall.ShouldInstall(Path.Combine(downloads, "Murmur-Setup.exe"), install), "download folder copy installs itself");
                Check(!SelfInstall.ShouldInstall(Path.Combine(install, "Murmur.exe"), install), "installed copy runs in place");
                Check(!SelfInstall.ShouldInstall(Path.Combine(install.ToUpperInvariant(), "Murmur.exe"), install + "\\"), "install folder match ignores case and trailing slash");
                Check(!SelfInstall.ShouldInstall(Path.Combine(portable, "Murmur.exe"), install), "portable copy beside data runs in place");
                Check(!SelfInstall.ShouldInstall(Path.Combine(linked, "Murmur.exe"), install), "copy with data-location.txt runs in place");
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        private static void CheckDataLocation()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-path-test");
            Check(AppDataLocation.Resolve(folder, null) == Path.Combine(folder, "data"), "portable data stays beside executable");
            string original = Path.Combine(folder, "original-data");
            Check(AppDataLocation.Resolve(folder, original + "\r\n") == original, "installed binary preserves original owned data path");
            bool rejected = false;
            try { AppDataLocation.Resolve(folder, "relative-data"); } catch (IOException) { rejected = true; }
            Check(rejected, "relative data location rejected");
            rejected = false;
            try { AppDataLocation.Resolve(folder, original + "\nother"); } catch (IOException) { rejected = true; }
            Check(rejected, "multiple data location lines rejected");
            Check(DesktopAccess.IntegrityLevel() > 0, "process integrity can be read without shell registration");
        }

        private static void CheckArguments()
        {
            Check(!StartupArguments.IsPromptExport(null), "prompt export rejects null args");
            Check(!StartupArguments.IsPromptExport(new string[0]), "prompt export rejects no args");
            Check(!StartupArguments.IsPromptExport(new string[] { "--export-prompt" }), "prompt export needs a path");
            Check(StartupArguments.IsPromptExport(new string[] { "--export-prompt", "C:\\session\\prompt.txt" }), "prompt export accepts switch and path");
            Check(StartupArguments.IsPromptExport(new string[] { "--export-prompt", "--background" }), "prompt export accepts a flag-looking path");
            Check(!StartupArguments.IsPromptExport(new string[] { "--export-prompt", "a", "b" }), "prompt export rejects extra args");
            Check(!StartupArguments.IsPromptExport(new string[] { "x", "--export-prompt" }), "prompt export switch must be first");

            Check(!StartupArguments.IsBackground(null), "background rejects null args");
            Check(!StartupArguments.IsBackground(new string[0]), "background is off with no args");
            Check(StartupArguments.IsBackground(new string[] { "--background" }), "background switch is recognized");
            Check(!StartupArguments.IsBackground(new string[] { "--other", "--background", "x" }), "background rejects unrelated arguments");
            Check(!StartupArguments.IsBackground(new string[] { "--Background" }), "background is case-sensitive");
            Check(!StartupArguments.IsPromptExport(new string[] { "--background", "--export-prompt", "x" }), "prompt export stays inert when not first");
            Check(StartupArguments.IsValidLaunch(new string[0]), "explicit launch accepted");
            Check(StartupArguments.IsValidLaunch(new string[] { "--background" }), "quiet launch accepted");
            Check(!StartupArguments.IsValidLaunch(new string[] { "--other" }), "unknown switches rejected before startup");
            Check(!StartupArguments.IsValidLaunch(new string[] { "--export-prompt" }), "malformed export cannot launch app");

            // --asr-worker <pipe>: handled first in Main, never reaches the tray.
            Check(StartupArguments.IsAsrWorker(new string[] { "--asr-worker", "murmur-asr-0123abcd" }), "worker switch with a pipe name");
            Check(!StartupArguments.IsAsrWorker(null) && !StartupArguments.IsAsrWorker(new string[0]), "worker rejects no args");
            Check(!StartupArguments.IsAsrWorker(new string[] { "--asr-worker" }), "worker needs a pipe name");
            Check(!StartupArguments.IsAsrWorker(new string[] { "--asr-worker", "" }), "worker rejects an empty pipe name");
            Check(!StartupArguments.IsAsrWorker(new string[] { "--asr-worker", "a", "b" }), "worker rejects extra args");
            Check(!StartupArguments.IsAsrWorker(new string[] { "--ASR-worker", "pipe" }), "worker switch is case-sensitive");
            Check(!StartupArguments.IsAsrWorker(new string[] { "pipe", "--asr-worker" }), "worker switch must be first");
            Check(!StartupArguments.IsValidLaunch(new string[] { "--asr-worker", "pipe" }), "worker never starts the tray");
            Check(!StartupArguments.IsPromptExport(new string[] { "--asr-worker", "pipe" }) && !StartupArguments.IsSettings(new string[] { "--asr-worker" }), "worker is distinct from the other switches");
            Check(StartupArguments.IsHardwareFacts(new string[] { "--hardware-facts" }), "hardware facts child switch");
            Check(!StartupArguments.IsHardwareFacts(new string[] { "--hardware-facts", "x" }) && !StartupArguments.IsHardwareFacts(new string[] { "--hardware-summary" }), "hardware facts is exact");
            Check(!StartupArguments.IsValidLaunch(new string[] { "--hardware-facts" }), "hardware facts never starts the tray");
        }

        private static void CheckInstanceSignal()
        {
            string key = "test-" + Guid.NewGuid().ToString("N");
            Check(!InstanceSignal.TryReveal(key), "reveal without an owner is a no-op");

            InstanceSignal owner = InstanceSignal.CreateOwner(key);
            Check(owner != null, "signal owner is created");
            try
            {
                Check(!owner.Consume(), "signal starts clear");
                Check(InstanceSignal.TryReveal(key), "duplicate launch reaches the owner");
                Check(owner.Consume(), "owner observes the duplicate launch");
                Check(!owner.Consume(), "signal auto-resets after handling");
                Check(InstanceSignal.TryReveal(key), "a second duplicate launch is still delivered");
                Check(owner.Consume(), "owner observes the second launch");
                using (ManualResetEvent callback = new ManualResetEvent(false))
                {
                    Check(InstanceSignal.TryReveal(key), "early duplicate queues before UI registration");
                    RegisteredWaitHandle registration = owner.Register(delegate { callback.Set(); });
                    try
                    {
                        Check(callback.WaitOne(2000), "event-driven reveal callback runs without polling");
                    }
                    finally
                    {
                        using (ManualResetEvent complete = new ManualResetEvent(false))
                        {
                            registration.Unregister(complete);
                            Check(complete.WaitOne(2000), "reveal registration tears down cleanly");
                        }
                    }
                }
            }
            finally
            {
                owner.Dispose();
            }
            Check(!InstanceSignal.TryReveal(key), "reveal after the owner closes is a no-op");
            Check(!owner.Consume(), "disposed signal stays empty");
        }

        private static void CheckFailureFormatting()
        {
            Check(StartupFailure.FormatSummary(null) == "Unknown error.", "null error has a safe summary");

            Exception messy = new InvalidOperationException("line one\r\nline two\nline three");
            string summary = StartupFailure.FormatSummary(messy);
            Check(summary.Contains("System.InvalidOperationException"), "summary includes the exception type");
            Check(summary.Contains("line one line two line three"), "summary flattens line breaks");
            Check(summary.IndexOf('\r') < 0 && summary.IndexOf('\n') < 0, "summary is a single line");

            StringBuilder longMessage = new StringBuilder();
            for (int index = 0; index < 800; index++) longMessage.Append('x');
            string shortened = StartupFailure.FormatSummary(new Exception(longMessage.ToString()));
            Check(shortened.Length <= StartupFailure.SummaryLimit + 64, "summary is bounded");
            Check(shortened.EndsWith("..."), "summary marks truncation");

            string withReport = StartupFailure.FormatMessage(messy, "C:\\logs\\startup-error.txt");
            Check(withReport.Contains("Murmur could not start"), "message explains the failure");
            Check(withReport.Contains("start Murmur again"), "message says what to do next");
            Check(withReport.Contains("C:\\logs\\startup-error.txt"), "message points at the report");

            string withoutReport = StartupFailure.FormatMessage(messy, null);
            Check(withoutReport.Contains("could not write a details file"), "message handles an unwritable report path");
            string stopped = StartupFailure.FormatMessage(messy, "C:\\logs\\startup-error.txt", "Murmur stopped unexpectedly.");
            Check(stopped.Contains("Murmur stopped unexpectedly"), "message supports a UI-crash headline");
        }

        private static void CheckReportWriting()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-startup-" + Guid.NewGuid().ToString("N"));
            string preferred = Path.Combine(root, "preferred");
            string fallback = Path.Combine(root, "fallback");
            DateTime when = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            try
            {
                Directory.CreateDirectory(root);
                Exception error = new InvalidOperationException("startup failed\r\nwhile loading");
                string path = StartupFailure.WriteReport(preferred, fallback, error, "test stage", when);
                string expected = Path.Combine(preferred, StartupFailure.ReportFileName);
                Check(path == expected, "report uses the writable preferred folder");
                Check(File.Exists(path), "report file is created");
                string content = File.ReadAllText(path);
                Check(content.Contains("Stage: test stage"), "report records the stage");
                Check(content.Contains("Type: System.InvalidOperationException"), "report records the exception type");
                Check(content.Contains("Message: startup failed while loading"), "report flattens the message");
                Check(!content.Contains("\r\nwhile"), "report does not keep raw message line breaks");

                Exception thrown = null;
                try { throw new InvalidOperationException("thrown"); }
                catch (Exception caught) { thrown = caught; }
                string stackPath = StartupFailure.WriteReport(preferred, fallback, thrown, "thrown stage", when);
                Check(File.ReadAllText(stackPath).Contains("Stack:"), "report keeps a bounded stack trace");

                Exception privateData = new InvalidOperationException("safe message");
                privateData.Data["token"] = "SECRET-TRANSCRIPT-CONTENT";
                string dataPath = StartupFailure.WriteReport(preferred, fallback, privateData, "data stage", when);
                string dataContent = File.ReadAllText(dataPath);
                Check(dataContent.Contains("safe message"), "report keeps the safe message");
                Check(!dataContent.Contains("SECRET-TRANSCRIPT-CONTENT"), "report never dumps exception data or transcript content");

                string blocker = Path.Combine(root, "blocked");
                File.WriteAllText(blocker, "not a directory");
                string blockedPreferred = Path.Combine(blocker, "nested");
                string fallbackPath = StartupFailure.WriteReport(blockedPreferred, fallback, error, "fallback stage", when);
                Check(fallbackPath == Path.Combine(fallback, StartupFailure.ReportFileName), "report falls back when the exe folder is denied");
                Check(File.Exists(fallbackPath), "fallback report is created");
                Check(File.ReadAllText(fallbackPath).Contains("Stage: fallback stage"), "fallback report keeps the stage");

                string secondBlocker = Path.Combine(root, "blocked-two");
                File.WriteAllText(secondBlocker, "not a directory");
                string unwritable = StartupFailure.WriteReport(blockedPreferred, Path.Combine(secondBlocker, "nested"), error, "none", when);
                Check(unwritable == null, "report returns null when both folders are unavailable");
                Check(StartupFailure.WriteReport(null, null, error, "none", when) == null, "report tolerates missing folders");
                Check(!String.IsNullOrEmpty(StartupFailure.FallbackDirectory()), "fallback directory is available for diagnostics");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
