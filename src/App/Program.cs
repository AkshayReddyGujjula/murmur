using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Engine;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Ui;
using Murmur.Handoff;

namespace Murmur.App
{
    internal static class Program
    {
        [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args)
        {
            // The local speech worker child: no tray, mutex, self-install, window or COM UI.
            if (StartupArguments.IsAsrWorker(args)) return AsrWorkerMain.Run(args);
            if (StartupArguments.IsHardwareFacts(args)) return PrintHardwareFacts();
            // Invoked by the owned Claude child as VISUAL/EDITOR on Ctrl+G. Copies the unsent
            // prompt to the session handoff file, then empties the prompt so the composer is
            // clean for the next take. Must run before any single-instance or UI logic.
            if (StartupArguments.IsPromptExport(args)) return ExportPrompt(args[1]);
            // The settings window is its own process: no tray mutex, self-install or Claude.
            if (StartupArguments.IsSettings(args)) return Murmur.App.Settings.SettingsProgram.Run();
            if (StartupArguments.IsSetup(args)) return Murmur.App.Setup.SetupProgram.Run();
            if (StartupArguments.IsSettingsFiles(args)) return Murmur.App.Settings.SettingsProgram.RunPane("Files");
            if (StartupArguments.IsHardwareSummary(args)) return Murmur.App.Settings.SettingsProgram.HardwareSummary();
            // Offline file transcription CLI: no tray, mutex, self-install or Claude.
            if (StartupArguments.IsTranscribe(args))
                using (UpdateBusy.Hold(UpdateBusy.Files)) return Murmur.App.Files.FileTranscriptionCli.Run(args);

            try
            {
                if (!StartupArguments.IsValidLaunch(args))
                    throw new ArgumentException("Use Murmur.exe with no arguments, or --background for a quiet launch.");
                return Start(args);
            }
            catch (Exception error)
            {
                ReportFatal(error, "starting Murmur");
                return 2;
            }
            finally { UpdateRestart.Finish(); } // starts the new version after an update
        }

        private static int Start(string[] args)
        {
            DesktopAccess.RequireDesktopAccess();
            if (SelfInstall.Run(args, UserKey())) return 0;
            // Install the desktop binary separately while retaining the existing
            // owned profile/workspace path and its completed Claude setup.
            Murmur.Probe.IsolatedProfile.RootOverride = delegate { return Path.Combine(AppDataLocation.Root, "feasibility-v1"); };
            // Global + per-user names: one Murmur per Windows user across RDP/fast-user-switching
            // sessions, because all of them would share the same data folder and Claude profile.
            string user = UserKey();
            bool owned;
            using (Mutex app = new Mutex(true, "Global\\Murmur.App." + user, out owned))
            {
                if (!owned)
                {
                    // Ask the running tray to show its status. Never wait, enumerate processes or
                    // use window messages that could steal focus from the current app.
                    if (args.Length == 0 && !InstanceSignal.TryReveal(user))
                        StartupFailure.ShowMessage("Murmur is already running. Look for its waveform icon in the notification area (including hidden icons).");
                    return 0;
                }
                using (InstanceSignal reveal = InstanceSignal.CreateOwner(user))
                using (Mutex probe = new Mutex(false, "Global\\Murmur.Feasibility.v1." + user))
                {
                    bool probeFree;
                    try { probeFree = probe.WaitOne(0); } catch (AbandonedMutexException) { probeFree = true; }
                    if (!probeFree)
                    {
                        StartupFailure.ShowMessage("Close the Murmur probe first; it shares the same Claude profile.");
                        return 1;
                    }
                    try
                    {
                        EnableDpiAwareness();
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        // Explicit launches confirm the shortcut; login/autostart launches stay quiet.
                        bool background = StartupArguments.IsBackground(args) || StartupArguments.IsAfterUpdate(args);
                        return RunTray(args, background, reveal);
                    }
                    finally { probe.ReleaseMutex(); }
                }
            }
        }

        private static int RunTray(string[] args, bool background, InstanceSignal reveal)
        {
            bool fatal = false;
            string dataDirectory = DataDirectory();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                if (fatal) return;
                fatal = true;
                string report = StartupFailure.WriteReport(dataDirectory,
                    StartupFailure.FallbackDirectory(), e.Exception, "UI thread", DateTime.UtcNow);
                StartupFailure.ShowMessage(StartupFailure.FormatMessage(e.Exception, report, "Murmur stopped unexpectedly."));
                // Unknown UI state is not safe to continue; leave the message loop after reporting.
                Application.ExitThread();
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                StartupFailure.WriteReport(dataDirectory, StartupFailure.FallbackDirectory(),
                    e.ExceptionObject as Exception, "background thread", DateTime.UtcNow);
            };

            using (TrayApp tray = new TrayApp())
            {
                tray.Start(args, background, reveal);
                Application.Run();
            }
            return fatal ? 2 : 0;
        }

        private static void ReportFatal(Exception error, string stage)
        {
            string report = StartupFailure.WriteReport(DataDirectory(),
                StartupFailure.FallbackDirectory(), error, stage, DateTime.UtcNow);
            StartupFailure.ShowMessage(StartupFailure.FormatMessage(error, report));
        }

        private static string CurrentExecutable()
        {
            try { return Assembly.GetExecutingAssembly().Location; }
            catch (Exception) { return null; }
        }

        private static string DataDirectory()
        {
            try
            {
                string executable = CurrentExecutable();
                if (String.IsNullOrEmpty(executable)) return null;
                string folder = Path.GetDirectoryName(executable);
                if (String.IsNullOrEmpty(folder)) return null;
                return Path.Combine(AppDataLocation.Root, "app");
            }
            catch (Exception) { return null; }
        }

        internal static string UserKey()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    if (identity.User != null) return identity.User.Value;
            }
            catch (System.Security.SecurityException) { }
            return Environment.UserName;
        }

        // System DPI awareness keeps the overlay crisp at 125%/150% scaling while WinForms
        // menus still scale their point-sized fonts.
        private static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwareness(1) == 0) return; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        // Murmur.exe --hardware-facts: the tray's model resolver runs this as a short-lived child so
        // WMI and GPU driver libraries never load in the tray.
        private static int PrintHardwareFacts()
        {
            try
            {
                string facts = HardwareFactsMapping.From(Murmur.App.Hardware.HardwareProbe.Run()).Format();
                using (Stream output = Console.OpenStandardOutput())
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(facts);
                    output.Write(bytes, 0, bytes.Length);
                }
                return 0;
            }
            catch (Exception) { return 1; }
        }

        private static int ExportPrompt(string promptPath)
        {
            int code = PromptHandoff.Export(promptPath,
                Environment.GetEnvironmentVariable("MURMUR_SESSION_DIRECTORY"),
                Environment.GetEnvironmentVariable("MURMUR_HANDOFF_PATH"));
            if (code == 0 && Environment.GetEnvironmentVariable("MURMUR_CLEAR_PROMPT") == "1")
            {
                try { File.WriteAllText(promptPath, "", new UTF8Encoding(false)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return code;
        }
    }

    // Paste-last is an explicit request to paste, so it pastes even with auto paste off (same
    // password, elevation, terminal and clipboard guards). Takes paste only with auto paste on.
    internal static class DeliveryRules
    {
        public static bool ShouldPaste(bool autoPaste, bool explicitPaste)
        {
            return autoPaste || explicitPaste;
        }

        // Enter-after-paste runs when paste is active, never in terminals, and either
        // the auto-paste Enter setting is on (with autoPaste) or the user spoke a press-Enter
        // voice command (including explicit paste paths like PasteRemainder).
        public static bool ShouldSendEnter(bool autoPaste, bool explicitPaste, bool sendEnterSetting, bool voiceEnter, bool isTerminal)
        {
            if (isTerminal || !ShouldPaste(autoPaste, explicitPaste)) return false;
            return (autoPaste && sendEnterSetting) || voiceEnter;
        }

        // Whitespace from fillers or an empty snippet stays "No text"; a take whose only output is
        // a new-line/new-paragraph command is a real (non-empty) break.
        public static bool HasDeliverableText(string text, bool hasLineBreakCommand)
        {
            if (!String.IsNullOrWhiteSpace(text)) return true;
            return hasLineBreakCommand && !String.IsNullOrEmpty(text);
        }
    }

    internal static class HardwareFactsMapping
    {
        // Runs `Murmur.exe --hardware-facts` and parses its output; Unknown on any failure.
        public static LocalHardwareFacts ProbeChild(string executable, string workingDirectory)
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(executable, StartupArguments.HardwareFactsSwitch);
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                if (!String.IsNullOrEmpty(workingDirectory)) info.WorkingDirectory = workingDirectory;
                using (Process child = Process.Start(info))
                {
                    System.Threading.Tasks.Task<string> output = child.StandardOutput.ReadToEndAsync();
                    if (!child.WaitForExit(15000)) { try { child.Kill(); } catch (Exception) { } return LocalHardwareFacts.Unknown(); }
                    return output.Wait(2000) ? LocalHardwareFacts.Parse(output.Result) : LocalHardwareFacts.Unknown();
                }
            }
            catch (Exception) { return LocalHardwareFacts.Unknown(); }
        }

        // The Vulkan GPU the local engine would use (discrete first, then the most memory).
        // Integrated GPUs report less than the 2B threshold so they get Nano, per the tiers.
        public static LocalHardwareFacts From(Murmur.App.Hardware.HardwareProfile profile)
        {
            LocalHardwareFacts facts = new LocalHardwareFacts();
            facts.Known = true;
            Murmur.App.Hardware.GpuProfile best = null;
            if (profile != null)
                foreach (Murmur.App.Hardware.GpuProfile gpu in profile.Gpus)
                {
                    if (gpu == null || !gpu.VulkanUsable) continue;
                    if (best == null || (best.Integrated && !gpu.Integrated)
                        || (best.Integrated == gpu.Integrated && gpu.DedicatedVideoMiB > best.DedicatedVideoMiB)) best = gpu;
                }
            facts.VulkanUsable = profile != null && profile.Backends.VulkanUsable && best != null;
            if (best == null)
            {
                facts.FreeVramMiB = -1;
                string cpu = profile == null || profile.Cpu == null ? null : profile.Cpu.Name;
                facts.Key = "cpu|" + (String.IsNullOrEmpty(cpu) ? "unknown" : cpu.Trim());
                return facts;
            }
            long budget = Murmur.App.Hardware.ModelRecommender.GpuMemoryBudgetMiB(profile.Ram, best);
            facts.IntegratedGpu = best.Integrated;
            facts.FreeVramMiB = best.Integrated ? Math.Min(budget, LocalModelResolver.Min2BVramMiB - 1) : budget;
            facts.Key = (best.Name ?? "gpu").Trim() + "|" + best.VendorId.ToString("x4") + ":" + best.DeviceId.ToString("x4");
            return facts;
        }
    }

    // "Recording" is shown only once the microphone really delivers audio for this take.
    internal static class MicReadiness
    {
        public static bool PromoteToRecording(int capturedTakeId, int currentTakeId, bool localTake, bool stopping)
        {
            return capturedTakeId != 0 && capturedTakeId == currentTakeId && localTake && !stopping;
        }
    }

    internal static class TakeBackupRules
    {
        // A clean delivery keeps its recording only when every take is archived. Anything else
        // (failed, partial, refused or suspect) always stays recoverable.
        public static TakeBackupState Outcome(bool deliveredCleanly, TakeBackupPolicy policy, out bool deleteNow)
        {
            deleteNow = deliveredCleanly && policy != TakeBackupPolicy.ArchiveAll;
            return deliveredCleanly ? TakeBackupState.Completed : TakeBackupState.Failed;
        }
    }

    // Runs work in order on pool threads, one item at a time, without keeping a thread while idle.
    internal sealed class OrderedWorkLane
    {
        private readonly object _sync = new object();
        private readonly Queue<Action> _queue = new Queue<Action>();
        private readonly Action<Exception> _onError;
        private bool _running;

        public OrderedWorkLane(Action<Exception> onError)
        {
            _onError = onError;
        }

        public void Enqueue(Action work)
        {
            lock (_sync)
            {
                _queue.Enqueue(work);
                if (_running) return;
                _running = true;
            }
            ThreadPool.QueueUserWorkItem(delegate { Drain(); });
        }

        private void Drain()
        {
            while (true)
            {
                Action work;
                lock (_sync)
                {
                    if (_queue.Count == 0)
                    {
                        _running = false;
                        Monitor.PulseAll(_sync);
                        return;
                    }
                    work = _queue.Dequeue();
                }
                try { work(); }
                catch (Exception error) { if (_onError != null) _onError(error); }
            }
        }

        public bool WaitIdle(int timeoutMs)
        {
            Stopwatch waited = Stopwatch.StartNew();
            lock (_sync)
            {
                while (_running)
                {
                    int left = timeoutMs - (int)waited.ElapsedMilliseconds;
                    if (left <= 0) return false;
                    Monitor.Wait(_sync, left);
                }
                return true;
            }
        }
    }

    // Wording of the tray notices that add a next step to a reason.
    internal static class TrayNotices
    {
        internal const string SaveFailed = "Murmur couldn't save a settings change, so it may be lost when Murmur closes. Details are in the logs folder.";

        internal static string Microphone(string reason)
        {
            // One reason already tells the user to restart Murmur.
            return reason.IndexOf("restart Murmur", StringComparison.Ordinal) >= 0 ? reason
                : reason + " Check that it is connected and that Windows lets desktop apps use it.";
        }

        internal static string TakeFailed(string reason, bool canRetry)
        {
            return canRetry ? reason.TrimEnd('.') + ". To try again, choose Retry last take in the Murmur menu." : reason;
        }
    }

    // One crash-safe recording per take, from the press until its text is delivered. Sealing,
    // marking and deleting wait on the disk, so they run in order on a background lane; the UI
    // thread and the capture thread never wait for it.
    internal sealed class TakeBackupLifecycle
    {
        private const int SealTimeoutMs = 2000;

        private sealed class Ticket
        {
            public int TakeId;
            public TakeBackupRecord Record;
            public TakeBackupRecord Sealed;   // lane only
            public bool SealQueued;
            public bool Uncertain;
        }

        private readonly TakeBackupRecorder _recorder;
        private readonly string _directory;
        private readonly Action<string> _log;
        private readonly Action<TakeBackupRecord, bool> _settled;
        private readonly OrderedWorkLane _lane;
        private readonly object _sync = new object();
        private readonly Dictionary<int, Ticket> _tickets = new Dictionary<int, Ticket>();
        private volatile int _capturingTakeId;

        // settled (background thread): a take's backup got its final state; true = delivered cleanly.
        public TakeBackupLifecycle(TakeBackupRecorder recorder, string directory, Action<string> log, Action<TakeBackupRecord, bool> settled)
        {
            _recorder = recorder;
            _directory = directory;
            _log = log;
            _settled = settled;
            _lane = new OrderedWorkLane(delegate(Exception error) { Log("Dictation backup work failed (" + error.GetType().Name + ")."); });
        }

        private void Log(string line)
        {
            if (_log != null) _log(line);
        }

        // Before the microphone starts. A backup problem never stops the dictation itself.
        public bool Begin(int takeId)
        {
            if (takeId <= 0) return false;
            Ticket ticket = new Ticket();
            ticket.TakeId = takeId;
            try { ticket.Record = _recorder.BeginTake(takeId, _directory); }
            catch (Exception error)
            {
                Log("Dictation backup could not start (" + error.GetType().Name + ").");
                return false;
            }
            lock (_sync) _tickets[takeId] = ticket;
            _capturingTakeId = takeId;
            return true;
        }

        // Capture thread. Uses its own take id: the microphone's last packets arrive after the
        // tray has already cleared the active take.
        public void Enqueue(short[] samples, int count)
        {
            int takeId = _capturingTakeId;
            if (takeId != 0) _recorder.EnqueueSamples(takeId, samples, 0, count);
        }

        // After the microphone has stopped.
        public void Seal(int takeId)
        {
            if (_capturingTakeId == takeId) _capturingTakeId = 0;
            Ticket ticket;
            lock (_sync)
            {
                if (!_tickets.TryGetValue(takeId, out ticket) || ticket.SealQueued) return;
                ticket.SealQueued = true;
            }
            _lane.Enqueue(delegate { SealNow(ticket); });
        }

        private void SealNow(Ticket ticket)
        {
            if (ticket.Sealed == null) ticket.Sealed = _recorder.EndTakeAndSeal(ticket.TakeId, SealTimeoutMs);
        }

        // The transcript may be incomplete (repetition guard, truncation), so even a successful
        // delivery keeps the recording.
        public void MarkUncertain(int takeId)
        {
            Ticket ticket;
            lock (_sync) if (_tickets.TryGetValue(takeId, out ticket)) ticket.Uncertain = true;
        }

        private Ticket Claim(int takeId)
        {
            if (_capturingTakeId == takeId) _capturingTakeId = 0;
            lock (_sync)
            {
                Ticket ticket;
                if (!_tickets.TryGetValue(takeId, out ticket)) return null;
                _tickets.Remove(takeId);
                return ticket;
            }
        }

        // The take's explicit end. Only the first call for a take counts. False: the take has no recording.
        public bool Complete(int takeId, bool deliveredCleanly, TakeBackupPolicy policy)
        {
            Ticket ticket = Claim(takeId);
            if (ticket == null) return false;
            bool clean = deliveredCleanly && !ticket.Uncertain;
            _lane.Enqueue(delegate
            {
                SealNow(ticket);
                TakeBackupRecord record = ticket.Sealed;
                if (record == null) return;
                if (record.SampleCount <= 0 && String.IsNullOrEmpty(record.Error))
                {
                    _recorder.MarkOutcome(record.Id, record.BackupRoot, TakeBackupState.Cancelled, true); // nothing was captured
                    return;
                }
                bool deleteNow;
                record.State = TakeBackupRules.Outcome(clean, policy, out deleteNow);
                if (!_recorder.MarkOutcome(record.Id, record.BackupRoot, record.State, deleteNow))
                    Log("Dictation backup for take " + takeId + " could not be " + (deleteNow ? "deleted" : "marked " + record.State) + ".");
                if (_settled != null) _settled(record, clean);
            });
            return true;
        }

        // The user cancelled: the recording is gone for good, sealed or not.
        public void Cancel(int takeId)
        {
            Ticket ticket = Claim(takeId);
            if (ticket == null) return;
            _lane.Enqueue(delegate
            {
                if (ticket.Sealed == null && _recorder.CancelAndDelete(takeId)) return;
                if (!_recorder.MarkOutcome(ticket.Record.Id, ticket.Record.BackupRoot, TakeBackupState.Cancelled, true))
                    Log("Cancelled dictation backup for take " + takeId + " could not be deleted.");
            });
        }

        public void SetOutcome(TakeBackupRecord record, TakeBackupState state, bool deleteNow)
        {
            _lane.Enqueue(delegate { _recorder.MarkOutcome(record.Id, record.BackupRoot, state, deleteNow); });
        }

        // recovered (background thread): how many recordings an earlier crash had interrupted.
        public void RecoverInterrupted(Action<int> recovered)
        {
            _lane.Enqueue(delegate
            {
                int count = _recorder.RecoverInterrupted(_directory).Count;
                if (count > 0) recovered(count);
            });
        }

        public void Prune(int retentionDays)
        {
            _lane.Enqueue(delegate
            {
                string activeId = null;
                Ticket active;
                lock (_sync) if (_tickets.TryGetValue(_capturingTakeId, out active)) activeId = active.Record.Id;
                TakeBackupPruneResult result = _recorder.PruneExpired(_directory, retentionDays, DateTime.UtcNow, activeId);
                if (result.Deleted > 0 || result.Failed > 0)
                    Log("Dictation backups past retention: " + result.Deleted + " deleted" + (result.Failed > 0 ? ", " + result.Failed + " could not be deleted." : "."));
            });
        }

        public bool WaitIdle(int timeoutMs)
        {
            return _lane.WaitIdle(timeoutMs);
        }
    }

    // Reads a backup recording in bounded blocks, so a 15-minute take is never held in memory.
    internal sealed class BackupAudioReader
    {
        private const int BlockSamples = 4 * TranscribeRequest.SampleRate;
        private readonly string _wavPath;
        public readonly int SampleCount;
        public bool Incomplete;   // part of the file could not be read

        public BackupAudioReader(string wavPath)
        {
            _wavPath = wavPath;
            SampleCount = (int)Math.Min(Int32.MaxValue, Math.Max(0, Murmur.App.Audio.CrashSafeWavWriter.GetSampleCountFromFile(wavPath)));
        }

        // May be replayed. The engine was promised SampleCount samples, so an unreadable part is
        // sent as silence and reported instead of breaking the stream to the worker.
        public void Emit(Action<short[], int, int> emit)
        {
            short[] block = new short[BlockSamples];
            int position = 0;
            while (position < SampleCount)
            {
                int wanted = Math.Min(BlockSamples, SampleCount - position);
                int read;
                try { read = Murmur.App.Audio.CrashSafeWavWriter.ReadInt16Range(_wavPath, position, block, 0, wanted); }
                catch (IOException) { read = 0; }
                catch (UnauthorizedAccessException) { read = 0; }
                if (read < wanted)
                {
                    Incomplete = true;
                    Array.Clear(block, Math.Max(0, read), wanted - Math.Max(0, read));
                }
                emit(block, 0, wanted);
                position += wanted;
            }
        }
    }

    // Finds the delivered dictation inside the text before the caret, so a correction check only
    // ever compares the user's edit with Murmur's own words, never with the surrounding document.
    internal static class CorrectionAlignment
    {
        private const int MaxDeliveredChars = 400;   // leaves room in the 512-char tail for text typed afterwards

        internal struct Region
        {
            public string Delivered;
            public string Edited;          // null: unchanged, or no safe match
            public bool StartAnchored;
            public bool EndAnchored;
        }

        public static Region Align(string deliveredText, string tailText)
        {
            Region region = new Region();
            bool wholeDelivery;
            string[] delivered = Words(BoundedSuffix(deliveredText ?? "", out wholeDelivery));
            string[] tail = Words(tailText ?? "");
            region.Delivered = String.Join(" ", delivered);
            int count = delivered.Length;
            if (count < 2 || tail.Length == 0) return region;

            for (int start = tail.Length - count; start >= 0; start--)
                if (CommonPrefix(delivered, tail, start, count) == count) return region; // still as delivered

            // Nearest the caret first. A changed span is 1-2 words on both sides, as the learner accepts.
            int[] lengths = { count, count + 1, count - 1 };
            for (int end = tail.Length; end > 0; end--)
                foreach (int length in lengths)
                {
                    int start = end - length;
                    if (length <= 0 || start < 0) continue;
                    int prefix = CommonPrefix(delivered, tail, start, length);
                    int suffix = CommonSuffix(delivered, tail, start, length, prefix);
                    int oldWords = count - prefix - suffix, newWords = length - prefix - suffix;
                    if (oldWords < 1 || oldWords > 2 || newWords < 1 || newWords > 2) continue;
                    bool atCaret = end == tail.Length;
                    bool accepted = false;
                    if (prefix >= 1 && suffix >= 1) accepted = prefix + suffix >= 3 || atCaret;
                    else if (length == count && oldWords == 1 && newWords == 1 && count >= 3)
                    {
                        // One-sided: only where the delivery itself ends or starts cleanly.
                        if (suffix == 0 && (atCaret || EndsSentence(tail[end - 1])))
                            accepted = region.EndAnchored = true;
                        else if (prefix == 0 && wholeDelivery && (start == 0 || EndsSentence(tail[start - 1])))
                            accepted = region.StartAnchored = true;
                    }
                    if (!accepted) continue;
                    region.Edited = String.Join(" ", tail, start, length);
                    return region;
                }
            return region;
        }

        private static string BoundedSuffix(string text, out bool whole)
        {
            whole = text.Length <= MaxDeliveredChars;
            if (whole) return text;
            int start = text.Length - MaxDeliveredChars;
            while (start < text.Length && !Char.IsWhiteSpace(text[start])) start++;
            return text.Substring(start);
        }

        private static string[] Words(string text)
        {
            return text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        }

        private static int CommonPrefix(string[] delivered, string[] tail, int start, int length)
        {
            int limit = Math.Min(delivered.Length, length), n = 0;
            while (n < limit && SameWord(delivered[n], tail[start + n])) n++;
            return n;
        }

        private static int CommonSuffix(string[] delivered, string[] tail, int start, int length, int prefix)
        {
            int limit = Math.Min(delivered.Length, length) - prefix, n = 0;
            while (n < limit && SameWord(delivered[delivered.Length - 1 - n], tail[start + length - 1 - n])) n++;
            return n;
        }

        private static bool SameWord(string a, string b)
        {
            return String.Equals(Core(a), Core(b), StringComparison.Ordinal);
        }

        // Punctuation edits are not word corrections.
        private static string Core(string word)
        {
            int start = 0, end = word.Length;
            while (start < end && !Char.IsLetterOrDigit(word[start])) start++;
            while (end > start && !Char.IsLetterOrDigit(word[end - 1])) end--;
            return start == end ? word : word.Substring(start, end - start);
        }

        private static bool EndsSentence(string word)
        {
            char last = word[word.Length - 1];
            return last == '.' || last == '!' || last == '?';
        }
    }

    internal static class CorrectionPolls
    {
        private const int GiveUpSeconds = 120;   // a check that could not run for this long is stale

        public static bool IsDue(PendingCorrectionCheck check, DateTime utcNow)
        {
            return check != null && !check.Expired && utcNow >= check.NextPollUtc;
        }

        public static bool IsStale(PendingCorrectionCheck check, DateTime utcNow)
        {
            return !check.Expired && (utcNow - check.DeliveredUtc).TotalSeconds > GiveUpSeconds;
        }

        // Only a read that is certainly of the same logical editor may be learned from.
        public static bool IsUsable(UiaTextTailResult tail, string editorRuntimeId)
        {
            return tail.Supported && !tail.TimedOut && !tail.IsPassword && !tail.HasSelection && tail.IdentityVerified
                && !String.IsNullOrEmpty(editorRuntimeId)
                && UiaPasswordCheck.EditorIdentityMatches(editorRuntimeId, tail.ElementRuntimeId);
        }
    }

    internal sealed partial class TrayApp : IDisposable
    {
        private readonly string _dataDir, _settingsPath, _historyPath, _claudePath, _textRulesPath;
        private readonly AppLog _log;
        private AppSettings _settings;    // replaced when the settings window saves
        private TextRules _textRules;
        private TextPipeline _textPipeline;
        private bool _voiceEnter;          // set only while DeliverTake delivers a take that ended with "press Enter"
        private DateTime? _textRulesWriteTimeUtc;
        private TranscriptHistory _history;
        private readonly Control _ui;
        private readonly OverlayWindow _overlay;
        private readonly TakeAudioBuffer _takeAudio;
        private readonly MicLevelMeter _mic;
        private readonly GlobalHotkeys _hotkeys;
        private ShortcutHook _input;      // null when the keyboard hook is unavailable
        private bool _hookFallback;       // RegisterHotKey in Toggle mode instead of the hook
        private System.Windows.Forms.Timer _idleTimer;
        private DateTime? _rescueExpiresUtc;
        private TrayIcon _tray;
        private DictationEngine _engine;
        private InstanceSignal _reveal;
        private RegisteredWaitHandle _signalWait;
        private Murmur.App.Settings.TrayMessageWindow _messages; // settings-window messages
        private bool _shortcutsSuspended;                         // a shortcut is being recorded
        private int _suspendGeneration;
        private Process _suspendedBy;
        private bool _hotkeyReady;
        private bool _overlayFailed;
        private System.Windows.Forms.Timer _trayRetry;
        private System.Windows.Forms.Timer _pasteTimer;
        private System.Windows.Forms.Timer _returnTimer;
        private readonly ClipboardRestore _clipboardRestore = new ClipboardRestore();
        private TakeTarget _takeTarget;   // the window a take started in (paste into the original window)
        // _takeId: engine id of the take in progress (0 = none), from the start press until it is
        // copied, failed, cancelled or discarded. _takeRecording: Claude confirmed listening.
        private int _takeId;
        private bool _takeRecording, _stopping, _unloadWhenReady, _disposed;
        // A press while a take finishes or its text is still being delivered: the next take starts
        // as soon as that has settled.
        private bool _queuedStart;
        private bool _queuedByCap;         // queued at the 15-minute cap, not by a press
        private TakeTarget _continueTarget; // the window the capped take started in, for the take that continues it
        private bool _startingQueuedTake;  // the take that begins now was queued, so the last text has only just been pasted
        private bool _triggerPressOpen;    // Hold/Hybrid: the press that started a take was not reported released yet
        private bool _takeApproachingCapWarning;
        private bool _sessionLocked;       // locked or asleep
        private bool _takeStoppedByLock;   // a lock or sleep ended a take and the user has not been told yet
        private System.Windows.Forms.Timer _sessionUnlockTimer;
        private bool _recycleLocalAfterTake;
        private long _lastPowerResumeTick; // PowerClock time; 0 = no resume since the last sleep
        private string _lastTakeFailure;
        private string _lastResultNotice;
        private Stopwatch _takeWatch;      // press -> stop, for usage stats speaking time
        private long _takeSpokenMs;
        private UsageStats _stats;         // local aggregate totals; see UsageStats.cs
        private bool _accountPending, _accountLogin;
        // First-run guidance: open each account window automatically at most once per launch.
        private bool _background, _autoSignInTried, _autoSetupTried, _welcomePending;
        private Process _installProcess;
        private DateTime _lastActivityUtc = DateTime.UtcNow;
        private Process _accountProcess;
        private string _takeWholeText;   // everything said in a take the user edited, for Recent and the statistics; else null
        // What "Paste last" pastes instead of the newest take in Recent (_lastTakeWhole): the part that is
        // not in the document, or after an edit or a sent message what was said since. Null: the whole take.
        private string _lastTakeWhole, _editedTakeRest, _unplacedText;
        private string _lastTranscript; // in-memory fallback when copying fails and history is off
        // Local engine (Phase 5). Local takes get ids from LocalTakeIdBase so they never match an
        // engine id. _takeLocal: the active take runs (or now continues) on the local engine;
        // _takeRescued: Auto fell back from Claude, so the result says "transcribed locally".
        private const int LocalTakeIdBase = 1000000000;
        private readonly object _localLock = new object();
        private LocalTranscriber _local;
        private bool _localConfigured;
        private readonly ClaudeHealth _claudeHealth = new ClaudeHealth();
        private readonly ShortcutDeduper _dedup = new ShortcutDeduper();
        private readonly object _factsLock = new object();
        private LocalHardwareFacts _facts;
        private DateTime _factsAtUtc;
        private int _factsRefreshInFlight;
        private int _nextLocalTakeId = LocalTakeIdBase;
        private bool _takeLocal, _takeRescued, _rescueNoticeShown;
        private string _rescueReason;
        private string _resultNote;     // appended to "Copied"/"Pasted" for a rescued take
        // Per-take immutable snapshots (Wave-2): vocabulary/context/caret are captured once at
        // take start and never logged or persisted. _takeVocabulary is the merged snapshot
        // (context terms ahead of global terms) used by every preview/final for this take.
        private string[] _takeVocabulary;
        private string[] _takeGlobalVocabulary;
        private string[] _takeContextTerms;
        private string _takeTextBeforeCaret;
        private IntPtr _takeContextWindow;
        private IntPtr _takeContextFocus;
        private string _takeEditorRuntimeId;   // the logical editor the take started in; memory only
        private bool _takeCaptureStarted;      // the microphone delivered audio for this take
        private bool _takeClippingNotified;
        private int _prewarmAfterProbePending;
        // Post-dictation correction learning: in-memory only, candidates never logged.
        private readonly CorrectionLearner _correctionLearner = new CorrectionLearner();
        private CorrectionSuggestion _pendingLearnSuggestion;
        private System.Windows.Forms.Timer _correctionTimer;   // runs only while a check is pending
        private bool _correctionReadRunning;
        private long _nextDeliveryId;
        private int _readyCorrections;
        // Crash-safe recordings of takes, kept locally until the text is delivered (or archived).
        private readonly string _backupDir;
        private readonly TakeBackupRecorder _backupRecorder;
        private readonly TakeBackupLifecycle _backups;
        private System.Windows.Forms.Timer _backupPruneTimer;
        private TakeBackupRecord _lastFailedBackup;
        private int _pendingDeliveryTakeId;   // a paste or tail patch of this take has not finished yet
        private int _backupWarnedTake;
        private bool _backupWarningShown, _saveWarningShown, _retryRunning;
        private int _extraTranscriptions;     // Teach a word / backup recovery runs on _local
        private Form _trayDialog;
        private bool _dialogPausesShortcuts;  // a word is being taught
        private MeetingSession _meeting;
        private bool _meetingLabelsSpeakers;            // this meeting runs a speaker-labelling pass while Finishing
        private System.Windows.Forms.Timer _meetingUiTimer;
        private string _meetingWarning;
        private DateTime _meetingWarningUntilUtc;
        private string _lastMeetingCaption;
        private string _lastMeetingTooltip;
        private MeetingDetector _meetingDetector;      // only while "Ask to record when a meeting starts" is on
        private MeetingPromptWindow _meetingPrompt;

        public TrayApp()
        {
            _dataDir = Path.Combine(AppDataLocation.Root, "app");
            Directory.CreateDirectory(_dataDir);
            _settingsPath = Path.Combine(_dataDir, "settings.ini");
            _historyPath = Path.Combine(_dataDir, "history.dat");
            _settingsFileExisted = File.Exists(_settingsPath);                      // first-run setup
            _usedBefore = File.Exists(Path.Combine(_dataDir, "murmur.log"));
            _log = new AppLog(Path.Combine(_dataDir, "murmur.log"));
            _settings = AppSettings.Load(_settingsPath);
            SyncClaudeSkillFile();
            _stats = new UsageStats(Path.Combine(_dataDir, "stats.dat"));
            _stats.Enabled = _settings.KeepStats;
            _textRulesPath = AppDataLocation.TextRulesPath;
            // TextRules/TextPipeline, TranscriptHistory (DPAPI) and LocalTranscriber are initialized
            // lazily on first use so the idle resident tray stays fast and avoids loading extra assemblies.
            if (!_settings.KeepHistory) DeleteFileQuietly(_historyPath);
            _claudePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
            PruneStaleHandoffs(Path.Combine(AppDataLocation.Root, "feasibility-v1", "sessions"));
            _ui = new Control();
            _ui.CreateControl();
            IntPtr force = _ui.Handle; // ensure the marshalling handle exists on the UI thread
            GC.KeepAlive(force);
            _overlay = new OverlayWindow();
            _overlay.Fault += OnOverlayFault;
            _overlay.Explain = ExplainResult;
            _overlay.PlaceAtTop = _settings.Placement == OverlayPlacement.TopCenter;
            _takeAudio = new TakeAudioBuffer();
            _takeAudio.Diagnostic += delegate(string message) { _log.Info(message); };
            // Raised on the capture thread: remember the take here, act on the UI thread.
            _takeAudio.ApproachingCap += delegate { int take = Volatile.Read(ref _takeId); Post(delegate { OnTakeApproachingCap(take); }); };
            _takeAudio.ReachedCap += delegate { int take = Volatile.Read(ref _takeId); Post(delegate { OnTakeReachedCap(take); }); };
            _backupDir = Path.Combine(_dataDir, "backups");
            _backupRecorder = new TakeBackupRecorder();
            _backupRecorder.BackupWarning += OnBackupWarning;
            _backups = new TakeBackupLifecycle(_backupRecorder, _backupDir, delegate(string line) { _log.Info(line); }, OnBackupSettled);
            _mic = new MicLevelMeter(_takeAudio);
            _mic.EnableDsp = _settings.AdaptiveMicDsp;
            _mic.BackupSink = _backups.Enqueue;
            _mic.CaptureStarted += delegate { int take = Volatile.Read(ref _takeId); Post(delegate { OnMicCaptureStarted(take); }); };
            _mic.ClippingDetected += delegate
            {
                int clippedTake = Volatile.Read(ref _takeId);
                Post(delegate
                {
                    if (_disposed || clippedTake == 0 || clippedTake != _takeId || _takeClippingNotified) return;
                    _takeClippingNotified = true;
                    _log.Info("Microphone input clipped during capture.");
                    if (_resultNote == null || _resultNote.IndexOf("input clipped", StringComparison.Ordinal) < 0)
                        _resultNote = (_resultNote ?? "") + " · input clipped";
                });
            };
            _mic.Diagnostic += delegate(string message) { _log.Info(message); };
            _mic.Level += delegate(float level) { _overlay.PushLevel(level); };
            _mic.NoSound += delegate(bool muted) { int take = Volatile.Read(ref _takeId); Post(delegate { OnNoMicSound(take, muted); }); };
            _mic.Error += delegate(string message)
            {
                int take = Volatile.Read(ref _takeId);
                Post(delegate { OnMicError(take, message); });
            };
            _hotkeys = new GlobalHotkeys();
            // Beside the hook these only fire where the hook is blind (elevated windows): toggle only.
            _hotkeys.Pressed += delegate {
                if (_dedup.Accept(ShortcutSource.HotKey, _takeId == 0 ? ShortcutAction.Start : ShortcutAction.Stop, Environment.TickCount)) OnHotkey();
            };
            _hotkeys.CancelPressed += OnCancel;
            _hotkeys.PasteLastPressed += delegate {
                if (_dedup.Accept(ShortcutSource.HotKey, ShortcutAction.PasteLast, Environment.TickCount)) PasteLast();
            };
            _hotkeys.MeetingPressed += delegate {
                if (_dedup.Accept(ShortcutSource.HotKey, ShortcutAction.Meeting, Environment.TickCount)) ToggleMeeting();
            };
        }

        private static void DeleteFileQuietly(string path)
        {
            try
            {
                if (!String.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch (Exception) { }
        }

        private TranscriptHistory EnsureHistory()
        {
            if (_history == null) _history = new TranscriptHistory(_historyPath, _settings.HistoryLimit);
            return _history;
        }

        private LocalTranscriber EnsureLocal()
        {
            LocalTranscriber inst;
            lock (_localLock)
            {
                if (_local == null)
                {
                    _local = new LocalTranscriber(HardwareFacts);
                    _local.Diagnostic += delegate(string line) { _log.Info(line); };
                    _localConfigured = false;
                }
                inst = _local;
            }
            if (!_localConfigured) ConfigureLocal();
            return inst;
        }

        private EngineState CurrentEngineState()
        {
            return _engine == null ? EngineState.Stopped : _engine.State;
        }

        public void Start(string[] args, bool background, InstanceSignal reveal)
        {
            _log.Info("Murmur started.");
            _background = background;
            _log.Info("Desktop integrity level: " + DesktopAccess.IntegrityLevel() + ".");
            // Program creates the event immediately after acquiring the mutex, before
            // constructing TrayApp. Early reopens stay queued until this wait is attached.
            _reveal = reveal;
            if (_reveal != null)
            {
                _signalWait = _reveal.Register(delegate { Post(CheckReveal); });
            }
            if (ClaudeAllowed) CreateEngine(); // Local-only mode never spawns the Claude engine thread
            // Pre-warm hardware facts off the UI thread so the first local take never blocks on
            // the hardware-facts child probe (15 s timeout) at key-down. After the probe
            // publishes real facts, MaybePrewarmLocalAfterStartupProbe warms the model and
            // Vulkan shaders before take #1 (Astra E2: never with Unknown facts).
            if (LocalAllowed) KickHardwareFactsRefresh(true);
            StartFrontWindow();
            RefreshMicName();
            _tray = new TrayIcon(BuildMenu);
            _tray.SetState(false, "Murmur");
            _trayRetry = new System.Windows.Forms.Timer();
            _trayRetry.Interval = 1500;
            _trayRetry.Tick += delegate {
                _trayRetry.Stop(); _trayRetry.Dispose(); _trayRetry = null;
                _tray.RefreshRegistration();
                _log.Info("Refreshed notification icon registration after startup.");
            };
            _trayRetry.Start();
            StartShortcuts(background);
            StartSettingsMessages();
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
            bool setup = OfferSetupOnStart(); // the wizard then guides the Claude install and sign-in
            if (_settings.LocalSwitchNotice)
            {
                if (setup) { _settings.LocalSwitchNotice = false; Save(); } // the wizard explains Local itself
                else Post(ShowLocalSwitchNotice);
            }
            if (!ClaudeAllowed) _log.Info("Transcriber: local only; Claude is not started.");
            else if (!File.Exists(_claudePath))
            {
                if (background) _tray.Notify("Claude Code not found", "Expected " + _claudePath);
                _log.Info("claude.exe not found at the default path.");
                if (!background && !setup) Post(OfferClaudeInstall);
            }
            else if (!background && !setup) CheckSignIn();
            if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
            ScheduleIdleCheck();
            StartMeetingMaintenance();
            StartBackupMaintenance();
            ThreadPool.QueueUserWorkItem(delegate { Murmur.App.Files.FileTranscriptionEngine.SweepStaleScratch(Murmur.App.Files.FileTranscriptionEngine.LegacyScratchDirectory()); });
            ApplyMeetingDetection();
            // Login/autostart launches stay quiet; an explicit launch confirms the shortcut without
            // activating or touching the microphone.
            if (!background && !setup) AnnounceLaunch();
            StartUpdates(args);
        }

        // 0.3 made Claude opt-in. An install that was on Claude or Auto was moved to Local when
        // settings.ini loaded (AppSettings.Load); explain that once, and offer the offline model
        // when none is installed yet, because dictation needs it now.
        private void ShowLocalSwitchNotice()
        {
            if (_disposed || !_settings.LocalSwitchNotice) return;
            _settings.LocalSwitchNotice = false;
            Save();
            _log.Info("Showing the one-time notice: Claude is now opt-in and this install uses the local engine.");
            string why;
            bool modelReady = LocalAllowed && EnsureLocal().IsReady(out why);
            string text = "Murmur now transcribes on this PC by default.\r\n\r\n" +
                "Dictating through Claude runs Claude Code with your Claude.ai account in a way Anthropic's terms may not allow, " +
                "which could put your account at risk. So Murmur no longer uses Claude unless you turn it on yourself in Settings > Engine.\r\n\r\n";
            if (modelReady)
            {
                StartupFailure.ShowMessage(text + "Your offline speech model is installed, so dictation keeps working, and your voice stays on this PC.");
                return;
            }
            if (StartupFailure.Ask(text + "Dictation needs the offline speech model first. It's a one-time download, and afterwards your voice stays on this PC.\r\n\r\nGet it now?",
                "Get the offline model", "Later"))
                OpenSetup();
            else if (_tray != null) _tray.Notify("Offline model needed", "Choose Run setup… in the Murmur menu to get it.");
        }

        private void AnnounceLaunch()
        {
            if (_tray == null) return;
            string hint = LaunchHint();
            _tray.Notify("Murmur is running", hint);
            ShowLaunchPill(hint);
        }

        private string LaunchHint()
        {
            if (!CanDictate()) return ClaudeAllowed ? "Claude Code not found - open tray menu" : "No local model - open Settings";
            return _hotkeyReady ? ShortcutLabel() + " to dictate" : "Shortcut unavailable - use tray menu";
        }

        // The keyboard hook gives Toggle, Hold and Hybrid with any binding. If Windows refuses
        // the hook, RegisterHotKey keeps today's Toggle behaviour for representable bindings.
        private void StartShortcuts(bool background)
        {
            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { Post(delegate { OnShortcut(action); }); });
            hook.Diagnostic += delegate(string line) { _log.Info(line); };
            if (hook.Start(ShortcutConfig.From(_settings), 2000))
            {
                _input = hook;
                _input.ForeignInputDetail += OnForeignInputDetailDuringTake;
                _hotkeyReady = true;
                _log.Info("Keyboard hook installed (" + _settings.ShortcutMode + ", " + _settings.DictationShortcut + ").");
                RegisterHotKeysBesideHook();
                return;
            }
            hook.Dispose();
            _hookFallback = true;
            _log.Info("Keyboard hook unavailable; using RegisterHotKey in toggle mode.");
            _hotkeyReady = _hotkeys.Register(FallbackBinding());
            if (!_hotkeyReady)
            {
                _log.Info("Shortcut unavailable: " + ShortcutLabel());
                if (background) _tray.Notify("Shortcut unavailable", ShortcutLabel() + " is used by another app. Pick another in Settings > Shortcuts.");
            }
            else if (background) _tray.Notify("Hold-to-talk unavailable", "Using " + ShortcutLabel() + " to start and stop.");
            if (!_settings.PasteLastShortcut.IsEmpty && !_hotkeys.RegisterPasteLast(_settings.PasteLastShortcut))
                _log.Info("Paste-last shortcut unavailable: " + _settings.PasteLastShortcut.Label);
            if (!_settings.MeetingShortcut.IsEmpty && !_hotkeys.RegisterMeeting(_settings.MeetingShortcut))
                _log.Info("Meeting shortcut unavailable: " + _settings.MeetingShortcut.Label);
        }

        // A non-elevated hook sees no input while an elevated window is focused (UIPI), but
        // RegisterHotKey still fires there. Keep the dictation (toggle only) and paste-last keys
        // registered too; the hook swallows the key when it sees it, and ShortcutDeduper drops a
        // second report of the same action from the other source.
        private void RegisterHotKeysBesideHook()
        {
            _hotkeys.Unregister();
            if (!_settings.DictationShortcut.IsModifierOnly && !_hotkeys.Register(_settings.DictationShortcut))
                _log.Info("RegisterHotKey unavailable for " + _settings.DictationShortcut.Label + "; it won't work while an administrator window is focused.");
            if (!_settings.PasteLastShortcut.IsEmpty && !_hotkeys.RegisterPasteLast(_settings.PasteLastShortcut))
                _log.Info("RegisterHotKey unavailable for paste-last " + _settings.PasteLastShortcut.Label + ".");
            if (!_settings.MeetingShortcut.IsEmpty && !_hotkeys.RegisterMeeting(_settings.MeetingShortcut))
                _log.Info("RegisterHotKey unavailable for meeting " + _settings.MeetingShortcut.Label + ".");
        }

        // RegisterHotKey cannot express modifier-only bindings; those fall back to Ctrl+Space.
        private ShortcutBinding FallbackBinding()
        {
            uint modifiers, key;
            return _settings.DictationShortcut.TryDescribeHotKey(out modifiers, out key) ? _settings.DictationShortcut : AppSettings.DefaultDictation;
        }

        private string ShortcutLabel()
        {
            return (_hookFallback ? FallbackBinding() : _settings.DictationShortcut).Label;
        }

        private string UsageHint()
        {
            string label = ShortcutLabel();
            if (_hookFallback || _settings.ShortcutMode == ShortcutMode.Toggle) return "press " + label + ", speak, then press it again";
            if (_settings.ShortcutMode == ShortcutMode.Hold) return "hold " + label + " while you speak";
            return "hold " + label + " while you speak, or tap it to start and tap again to stop";
        }

        // Runs on the UI thread, posted from the hook thread. Start/Stop are ignored when
        // they no longer fit the take state (e.g. the take already ended).
        private void OnShortcut(ShortcutAction action)
        {
            if (_disposed) return;
            if (!_dedup.Accept(ShortcutSource.Hook, action, Environment.TickCount)) return;
            switch (action)
            {
                case ShortcutAction.Start:
                    _triggerPressOpen = _settings.ShortcutMode != ShortcutMode.Toggle;
                    if (_takeId == 0) OnHotkey();
                    if (_takeId == 0 && !_queuedStart) // start was refused
                    {
                        _triggerPressOpen = false;
                        if (_input != null) _input.SetTakeActive(false);
                    }
                    break;
                case ShortcutAction.Stop:
                    OnStopShortcut();
                    break;
                case ShortcutAction.Lock:
                    _triggerPressOpen = false; // a tap: hands-free, also when the take is still queued
                    if (_takeId != 0) _log.Info("Take " + _takeId + " locked on (hands-free).");
                    break;
                case ShortcutAction.Discard:
                    _triggerPressOpen = false;
                    ClearQueuedStart();
                    if (_takeId != 0)
                    {
                        _log.Info("Take " + _takeId + " discarded: the shortcut key was part of a key combination.");
                        OnCancel();
                    }
                    break;
                case ShortcutAction.Cancel:
                    OnCancel();
                    break;
                case ShortcutAction.PasteLast:
                    PasteLast();
                    break;
                case ShortcutAction.Meeting:
                    ToggleMeeting();
                    break;
            }
        }

        // The hook reports Stop for a press during a take, and in Hold and Hybrid also when the press
        // that started the take is released. Once the take is finishing, only a Toggle press asks for another one.
        private void OnStopShortcut()
        {
            bool released = _triggerPressOpen;
            _triggerPressOpen = false;
            if (_takeId != 0 && !_stopping) OnHotkey();
            else if (released || _queuedByCap) ClearQueuedStart(); // at the cap a press means "stop"
            else if (_settings.ShortcutMode != ShortcutMode.Toggle)
            {
                // The hook does not report the release of a press made during a take, so in Hold and
                // Hybrid a take started for it would go on recording after the key was let go.
                _log.Info("Shortcut ignored: the previous dictation is still finishing.");
            }
            else if (_takeId != 0) OnHotkey();
            else if (DeliveryPending) QueueNextTake();
        }

        // ---- The next take, waiting for this one to settle ----

        private bool DeliveryPending { get { return _pasteTimer != null || _livePatchTimer != null; } }

        private void QueueNextTake()
        {
            // At the cap the next take is queued already, so a press there means "stop".
            if (_queuedByCap) { ClearQueuedStart(); return; }
            _queuedStart = true;
        }

        private void ClearQueuedStart()
        {
            _queuedByCap = false;
            _continueTarget = null;
            if (!_queuedStart) return;
            _queuedStart = false;
            if (_takeId == 0 && _input != null) _input.SetTakeActive(false); // the hook expected a take
        }

        private bool CanStartQueuedTake()
        {
            return _queuedStart && !_disposed && _takeId == 0 && !_stopping && !DeliveryPending && _returnTimer == null && !_sessionLocked;
        }

        // Called whenever a take or its delivery may have settled. The request stays queued until the
        // take really begins: EndTakeUi runs before the paste starts, and Esc must still cancel it.
        private void TryStartQueuedTake()
        {
            if (!CanStartQueuedTake()) return;
            Post(delegate
            {
                if (!CanStartQueuedTake()) return;
                _queuedStart = false;
                _queuedByCap = false;
                _startingQueuedTake = true;
                try { OnHotkey(); }
                finally
                {
                    _startingQueuedTake = false;
                    _continueTarget = null;
                }
                if (_takeId != 0) return;
                _triggerPressOpen = false;
                if (_input != null) _input.SetTakeActive(false); // start was refused
            });
        }

        // ---- Sleep and session lock: no keys arrive and nothing can be typed, so a take ends with what was said ----

        private const int PowerResumeDebounceMs = 5000;
        private const int UnlockRetryMs = 500, MaxUnlockRetries = 10;
        private static readonly Stopwatch PowerClock = Stopwatch.StartNew();

        private void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            Microsoft.Win32.SessionSwitchReason reason = e.Reason;
            Post(delegate
            {
                if (reason == Microsoft.Win32.SessionSwitchReason.SessionLock) OnSessionInterrupted(true);
                else if (reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) OnSessionReturned(true);
            });
        }

        // Inside the suspend broadcast: the PC sleeps soon after this returns.
        private void OnPowerSuspended()
        {
            _lastPowerResumeTick = 0;
            OnSessionInterrupted(false);
        }

        private void OnSessionInterrupted(bool isLock)
        {
            if (_disposed) return;
            _sessionLocked = true;
            StopSessionUnlockTimer();
            if (_input != null)
            {
                _input.SetSessionLocked(true);
                _input.ResetHeldKeys();
            }
            ClearQueuedStart();
            if (_takeId == 0 || _stopping) return;
            _takeStoppedByLock = true;
            _log.Info("Take " + _takeId + " stopped: " + (isLock ? "the session was locked." : "the PC is going to sleep."));
            if (_backups != null) _backups.MarkUncertain(_takeId);
            _resultNote = (_resultNote ?? "") + (isLock ? " · stopped on lock" : " · stopped on sleep");
            SuspendLiveTypingInput();
            PauseGate.EnterPausedAway(true);
            StopTake();
        }

        // unlocked: Windows reported the unlock. A resume says nothing about the lock screen.
        private void OnSessionReturned(bool unlocked)
        {
            if (_disposed || !_sessionLocked) return;
            if (DesktopGuard.IsDefaultInputDesktop()) { EndSessionLock(); return; }
            // The desktop can come back a moment after the event.
            StopSessionUnlockTimer();
            int retries = 0;
            _sessionUnlockTimer = new System.Windows.Forms.Timer();
            _sessionUnlockTimer.Interval = UnlockRetryMs;
            _sessionUnlockTimer.Tick += delegate
            {
                bool giveUp = ++retries >= MaxUnlockRetries;
                if (DesktopGuard.IsDefaultInputDesktop() || (giveUp && unlocked)) EndSessionLock();
                else if (giveUp) StopSessionUnlockTimer(); // the lock screen is up; its unlock event follows
            };
            _sessionUnlockTimer.Start();
        }

        private void EndSessionLock()
        {
            StopSessionUnlockTimer();
            _sessionLocked = false;
            if (_takeStoppedByLock)
            {
                // The pill's own notice was probably shown behind the lock screen.
                _takeStoppedByLock = false;
                if (_tray != null) _tray.Notify("Dictation stopped", "The PC locked or went to sleep while you were dictating. Check Recent for your text.");
            }
            if (_input == null) return;
            _input.SetSessionLocked(false); // reinstalls the hooks
            _input.ResetHeldKeys();
        }

        private void StopSessionUnlockTimer()
        {
            if (_sessionUnlockTimer == null) return;
            _sessionUnlockTimer.Stop();
            _sessionUnlockTimer.Dispose();
            _sessionUnlockTimer = null;
        }

        private void OnPowerResumed()
        {
            HandlePowerResumed(PowerClock.ElapsedMilliseconds + 1);
        }

        // Windows reports one wake-up twice: the automatic resume, then the user's.
        private void HandlePowerResumed(long nowMs)
        {
            if (_disposed) return;
            OnSessionReturned(false);
            if (_lastPowerResumeTick != 0 && nowMs - _lastPowerResumeTick < PowerResumeDebounceMs) return;
            _lastPowerResumeTick = nowMs;
            if (_takeId != 0 || _stopping) _recycleLocalAfterTake = true;
            else RecycleLocalAfterResumeIfWarm();
        }

        // Never creates an engine: one that was not in use has nothing to recover.
        private void RecycleLocalAfterResumeIfWarm()
        {
            LocalTranscriber local;
            lock (_localLock) local = _local;
            if (local == null) return;
            local.RecycleAfterResume();
            _log.Info("Recycled local ASR worker after system resume.");
        }

        private void ApplyShortcutSettings()
        {
            _settings.NormalizeShortcuts();
            if (_input != null && !_shortcutsSuspended && !_dialogPausesShortcuts)
            {
                _input.Configure(ShortcutConfig.From(_settings));
                RegisterHotKeysBesideHook();
            }
        }

        // ---- Settings window: Murmur.exe --settings runs as its own short-lived process. ----

        private void StartSettingsMessages()
        {
            try
            {
                _messages = new Murmur.App.Settings.TrayMessageWindow();
                _messages.SettingsChanged = OnSettingsFileChanged;
                _messages.SuspendShortcuts = SuspendShortcuts;
                _messages.ResumeShortcuts = ResumeShortcuts;
                _messages.SetupRequest = OnSetupRequest;
                _messages.DeleteHistory = delegate(long ticks)
                {
                    bool removed = EnsureHistory().Remove(ticks);
                    if (removed) _log.Info("History entry deleted from settings.");
                    return removed;
                };
                _messages.ClearHistory = delegate
                {
                    if (_history != null) _history.Clear();
                    else DeleteFileQuietly(_historyPath);
                    _log.Info("History cleared from settings.");
                    return true;
                };
                _messages.ResetStats = delegate
                {
                    if (_stats != null) _stats.Reset();
                    _log.Info("Usage stats reset from settings.");
                    return true;
                };
                // Posted: the Settings process is waiting for this message to return.
                _messages.OpenTeachWord = delegate { Post(delegate { ShowTeachWordDialog(); }); };
                _messages.OpenTeachWordPrefill = delegate(string term) { Post(delegate { ShowTeachWordDialog(term); }); };
                _messages.OpenCorrectionReview = delegate { Post(ShowCorrectionReviewDialog); };
                _messages.OpenBackupRecovery = delegate { Post(ShowBackupRecoveryDialog); };
                _messages.PowerSuspended = delegate { OnPowerSuspended(); };
                _messages.PowerResumed = delegate { OnPowerResumed(); };
            }
            catch (Exception error)
            {
                _messages = null;
                _log.Error("Settings window messages unavailable.", error);
            }
        }

        private void OpenTranscribeFiles()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, StartupArguments.SettingsFilesSwitch);
                info.UseShellExecute = false;
                info.WorkingDirectory = _dataDir;
                using (Process.Start(info)) { }
            }
            catch (Exception error)
            {
                _log.Error("Could not open file transcription.", error);
                if (_tray != null) _tray.Notify("Murmur", "Could not open file transcription.");
            }
        }

        private void OpenSettings()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, StartupArguments.SettingsSwitch);
                info.UseShellExecute = false;
                info.WorkingDirectory = _dataDir;
                using (Process.Start(info)) { }
            }
            catch (Exception error)
            {
                _log.Error("Could not open settings.", error);
                if (_tray != null) _tray.Notify("Murmur", "Could not open settings.");
            }
        }

        // The settings window saved settings.ini or text-rules.json. Reload and re-apply only
        // what changed; paste options and the idle minutes are read live where they are used.
        private void OnSettingsFileChanged()
        {
            if (_disposed) return;
            _textRulesWriteTimeUtc = null;
            _textPipeline = null;
            _localConfigured = false;
            AppSettings fresh = AppSettings.Load(_settingsPath);
            if (_stats != null) _stats.Enabled = fresh.KeepStats;
            if (!fresh.AutoLearnCorrections) ClearCorrectionLearning();
            Murmur.App.Settings.SettingsChange change = Murmur.App.Settings.SettingsDiff.Compare(_settings, fresh);
            if (change == Murmur.App.Settings.SettingsChange.None)
            {
                _settings = fresh;
                ApplyMicDspSetting();
                ScheduleIdleCheck();
                return;
            }
            bool transcriberChanged = _settings.Transcriber != fresh.Transcriber || _settings.ClaudeOptIn != fresh.ClaudeOptIn;
            _settings = fresh;
            ApplyMicDspSetting();
            _log.Info("Settings changed in the settings window (" + change + ").");
            if ((change & Murmur.App.Settings.SettingsChange.Meetings) != 0) { SyncClaudeSkillFile(); ApplyMeetingDetection(); }
            if ((change & Murmur.App.Settings.SettingsChange.Backups) != 0) PruneBackups();
            if ((change & Murmur.App.Settings.SettingsChange.Paste) != 0) CancelPendingPasteFromSettings();
            if ((change & Murmur.App.Settings.SettingsChange.Overlay) != 0) _overlay.PlaceAtTop = _settings.Placement == OverlayPlacement.TopCenter;
            if ((change & Murmur.App.Settings.SettingsChange.KeepHistory) != 0 && !_settings.KeepHistory)
            {
                if (_history != null) _history.Clear();
                DeleteFileQuietly(_historyPath);
            }
            if ((change & Murmur.App.Settings.SettingsChange.HistoryLimit) != 0 && _history != null) _history.Limit = _settings.HistoryLimit;
            if ((change & Murmur.App.Settings.SettingsChange.Engine) != 0) ApplyEngineMode();
            if ((change & Murmur.App.Settings.SettingsChange.Shortcuts) != 0) ReapplyShortcuts();
            if ((change & (Murmur.App.Settings.SettingsChange.Local | Murmur.App.Settings.SettingsChange.Models)) != 0) ApplyTranscriber(transcriberChanged);
            ScheduleIdleCheck();
        }

        // If Murmur's Claude Code skill file is installed, keep its meetings root matching
        // the current setting. No file (or a foreign file) means no access and no write.
        private void SyncClaudeSkillFile()
        {
            try
            {
                ClaudeSkill.SyncIfInstalled(ClaudeSkill.DefaultSkillPath(), MeetingPaths.ResolveDirectory(_settings.MeetingsDirectory));
            }
            catch (Exception error)
            {
                _log.Error("Couldn't update the Claude Code skill file.", error);
            }
        }

        // Local options are re-read on every local take; the transcriber choice also decides
        // whether Claude may run (Local only unloads it) and whether the local worker may.
        private void ApplyTranscriber(bool transcriberChanged)
        {
            if (_local != null) ConfigureLocal();
            else _localConfigured = false;
            if (!transcriberChanged) return;
            _log.Info("Transcriber: " + _settings.Transcriber + ".");
            bool claudeTake = _takeId != 0 && !_takeLocal;
            if (!ClaudeAllowed) { if (!claudeTake && _engine != null) _engine.Unload(); }
            else if (_settings.Engine != EngineMode.OnDemand) WarmEngine();   // as at startup
            if (!LocalAllowed && !(_takeId != 0 && _takeLocal) && !IsMeetingActive && _local != null) _local.Stop();
        }

        private void ReapplyShortcuts()
        {
            if (_shortcutsSuspended || _dialogPausesShortcuts) return; // resuming applies the newest settings
            if (_input != null) ApplyShortcutSettings();
            else
            {
                _settings.NormalizeShortcuts();
                _hotkeys.Unregister();
                _hotkeyReady = _hotkeys.Register(FallbackBinding());
                if (_settings.DictationShortcut.IsModifierOnly && _tray != null)
                    _tray.Notify("Hold-to-talk unavailable", _settings.DictationShortcut.Label + " needs hold-to-talk. Using " + FallbackBinding().Label + " instead.");
                if (!_hotkeyReady && _tray != null) _tray.Notify("Shortcut unavailable", ShortcutLabel() + " is used by another app. Pick another in Settings > Shortcuts.");
                if (!_settings.PasteLastShortcut.IsEmpty && !_hotkeys.RegisterPasteLast(_settings.PasteLastShortcut))
                    _log.Info("Paste-last shortcut unavailable: " + _settings.PasteLastShortcut.Label);
                if (!_settings.MeetingShortcut.IsEmpty && !_hotkeys.RegisterMeeting(_settings.MeetingShortcut))
                    _log.Info("Meeting shortcut unavailable: " + _settings.MeetingShortcut.Label);
            }
            SetCancelKey(_takeId != 0);
        }

        // The settings window is recording a shortcut, so Murmur must not react to (or swallow)
        // it. Resumes on request, when that process exits, or after a timeout, whichever is first.
        private void SuspendShortcuts(int processId)
        {
            Process owner = null;
            try
            {
                // Only another process running this same Murmur.exe (never the tray itself).
                if (!IpcPeer.IsSiblingProcess(processId)) return;
                owner = Process.GetProcessById(processId);
            }
            catch (Exception)
            {
                if (owner != null) owner.Dispose();
                return;
            }
            if (_suspendedBy != null) _suspendedBy.Dispose();
            _suspendedBy = owner;
            int generation = ++_suspendGeneration;
            owner.Exited += delegate { Post(delegate { if (generation == _suspendGeneration) ResumeShortcuts(); }); };
            try { owner.EnableRaisingEvents = true; }
            catch (Exception) { }
            System.Windows.Forms.Timer timeout = new System.Windows.Forms.Timer();
            timeout.Interval = Murmur.App.Settings.SettingsIpc.SuspendTimeoutMs;
            timeout.Tick += delegate {
                timeout.Stop(); timeout.Dispose();
                if (generation == _suspendGeneration && !_disposed) ResumeShortcuts();
            };
            timeout.Start();
            if (_shortcutsSuspended) return;
            _shortcutsSuspended = true;
            if (!_dialogPausesShortcuts) PauseShortcutInput();
            _log.Info("Shortcuts paused while Settings records a shortcut.");
        }

        private void PauseShortcutInput()
        {
            if (_input != null)
            {
                ShortcutConfig paused = ShortcutConfig.From(_settings);
                paused.Dictation = ShortcutBinding.None;
                paused.PasteLast = ShortcutBinding.None;
                paused.Meeting = ShortcutBinding.None;
                paused.Mouse = MouseTrigger.None;
                _input.Configure(paused);
            }
            _hotkeys.Unregister();
        }

        private void ResumeShortcuts()
        {
            _suspendGeneration++;
            if (_suspendedBy != null) { _suspendedBy.Dispose(); _suspendedBy = null; }
            if (!_shortcutsSuspended || _disposed) return;
            _shortcutsSuspended = false;
            ReapplyShortcuts();
            _log.Info("Shortcuts resumed.");
        }

        private void ShowLaunchPill(string hint)
        {
            // Notification banners can be disabled in Windows. The tiny no-activate
            // pill still confirms an explicit launch without opening the microphone.
            if (!_overlayFailed && _takeId == 0 && !_overlay.IsShowing)
                _overlay.ShowMode(_hotkeyReady && CanDictate() ? OverlayMode.Done : OverlayMode.Error, hint);
        }

        private void CheckReveal()
        {
            if (_disposed || _tray == null) return;
            _tray.RefreshRegistration();
            _log.Info("Another launch asked for tray status.");
            string status = _engine == null ? "Murmur" : StatusText(_engine.State);
            _tray.Notify("Murmur is already running",
                (_hotkeyReady ? ShortcutLabel() : "Shortcut unavailable") + " · " + status);
            ShowLaunchPill(LaunchHint());
        }

        private DictationEngine EnsureEngine()
        {
            if (_engine == null) CreateEngine();
            return _engine;
        }

        private void CreateEngine()
        {
            if (_engine != null) return;
            EngineOptions options = new EngineOptions();
            options.ClaudePath = _claudePath;
            _engine = new DictationEngine(options,
                delegate { return (ITerminalHost)new OwnedTerminalHost(); },
                delegate { return (IEngineSession)new ProfileSession(); });
            _engine.StateChanged += delegate(EngineState state) { Post(delegate { OnEngineState(state); }); };
            _engine.TakeRecording += delegate(int id) { Post(delegate { OnTakeRecording(id); }); };
            _engine.TakeTranscript += delegate(int id, string text) { Post(delegate { OnTakeTranscript(id, text); }); };
            _engine.TakeFailed += delegate(int id, string message) { Post(delegate { OnTakeFailed(id, message); }); };
            _engine.TakeDiscarded += delegate(int id) { Post(delegate { OnTakeDiscarded(id); }); };
            _engine.Failed += delegate(string message) { Post(delegate { OnEngineFailed(message); }); };
            _engine.Suspended += delegate { Post(delegate { OnSuspended(); }); };
            _engine.Diagnostic += delegate(string line) { _log.Info(line); };
            _engine.Warning += delegate(string message) { Post(delegate {
                _log.Info(message);
                if (_tray != null) _tray.Notify("Murmur", message);
            }); };
        }

        private void Post(MethodInvoker action)
        {
            if (_disposed) return;
            try { _ui.BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        private void WarmEngine()
        {
            if (AccountBusy() || !ClaudeAllowed) return;
            _lastActivityUtc = DateTime.UtcNow;
            EnsureEngine().Warm();
        }

        private bool AccountBusy()
        {
            return _accountPending || (_accountProcess != null && !_accountProcess.HasExited);
        }

        // ---- Take flow: press = start, press again = stop; Esc cancels at any point. ----
        // Every take has an engine-issued id; events for any other id are stale and ignored,
        // so a late event from a cancelled or older take can never end the current one.

        private void OnHotkey()
        {
            // A refused press must leave the last take's pending delivery alone, so these come first.
            if (RefusedForUpdate()) return;
            if (_overlayFailed)
            {
                if (_tray != null) _tray.Notify("Recording pill unavailable", "Restart Murmur before dictating again. Details are in the logs folder.");
                return;
            }
            if (_dialogPausesShortcuts && _takeId == 0)
            {
                if (_tray != null) _tray.Notify("Teach a word is open", "Close it before dictating.");
                return;
            }
            if (IsMeetingRecording)
            {
                if (_tray != null) _tray.Notify("Dictation paused during meeting", "Stop the meeting recording (" + _settings.MeetingShortcut.Label + ") before dictating.");
                return;
            }
            if (MeetingDictationGate.BlocksDictation(IsMeetingFinishing, _meetingLabelsSpeakers, _takeId != 0))
            {
                _overlay.ShowMode(OverlayMode.Error, MeetingDictationGate.FinishingMessage);
                return;
            }
            if (_takeId != 0 ? _stopping : DeliveryPending) { QueueNextTake(); return; } // Esc still cancels
            if (_sessionLocked) OnSessionReturned(false); // a press proves the desktop is back
            CancelPendingPaste();
            _lastActivityUtc = DateTime.UtcNow;
            if (_takeId == 0)
            {
                string localWhy = null, claudeWhy;
                bool claudeUsable = ClaudeUsable(out claudeWhy);
                bool localReady = LocalAllowed && (!claudeUsable || !ClaudeAllowed) && EnsureLocal().IsReady(out localWhy);
                TakeRoute route = TranscriberPolicy.RouteAtStart(ClaudeAllowed, LocalAllowed, claudeUsable, localReady);
                if (route == TakeRoute.None) { _overlay.ShowMode(OverlayMode.Error, localWhy ?? "Local engine unavailable"); return; }
                if (route == TakeRoute.Claude)
                {
                    if (AccountBusy()) { _overlay.ShowMode(OverlayMode.Error, "Finish the Claude sign-in window first"); return; }
                    if (!File.Exists(_claudePath)) { _overlay.ShowMode(OverlayMode.Error, "Claude Code not found"); return; }
                }
                // A start by hand also takes the place of one that was still queued.
                TakeTarget continued = _startingQueuedTake ? _continueTarget : null;
                _queuedStart = false;
                _queuedByCap = false;
                _continueTarget = null;
                _takeRecording = false;
                _lastResultNotice = null;
                _resultNote = null;
                _stopping = false;
                _takeLocal = route == TakeRoute.Local;
                _takeRescued = _takeLocal && ClaudeAllowed;
                _rescueReason = claudeWhy;
                _takeTarget = continued ?? TargetRestore.Capture(TargetRestore.Native, AutoPaste.CaptureTarget().WindowHandle);
                // Recording is shown only when the microphone (or Claude) really listens.
                _overlay.ShowMode(OverlayMode.Starting, "");
                if (_overlayFailed) return;
                SetCancelKey(true);
                _takeCaptureStarted = false;
                _takeClippingNotified = false;
                bool audioStarted = false;
                if (_takeLocal)
                {
                    _takeId = ++_nextLocalTakeId;
                    _takeRecording = true;
                    // Faster key-down: capture starts BEFORE ConfigureLocal/Prewarm so audio
                    // capture is immediate and the first phoneme is never dropped while the
                    // local engine (re)configures or warms.
                    _takeAudio.Begin(_takeId);
                    BeginTakeBackup(_takeId);
                    _mic.Start();
                    audioStarted = true;
                    CancelExtraTranscriptions();
                    LocalTranscriber local = EnsureLocal();
                    ConfigureLocal();
                    local.Prewarm();
                    if (_tray != null) _tray.SetState(true, "Murmur - Listening (local engine)");
                    _log.Info("Take " + _takeId + " runs on the local engine" + (claudeWhy != null && ClaudeAllowed ? " (Claude: " + claudeWhy + ")." : "."));
                }
                else
                {
                    DictationEngine eng = EnsureEngine();
                    _takeId = eng.BeginTake();
                    _log.Info("Take " + _takeId + " requested (engine " + eng.State + ").");
                }
                BeginTakeContextSnapshot(_takeId);
                // Murmur's own capture runs from the press, so a rescue copy has the whole take.
                _rescueExpiresUtc = null;
                _takeSpokenMs = 0;
                _takeWatch = Stopwatch.StartNew();
                if (!audioStarted)
                {
                    _takeAudio.Begin(_takeId);
                    BeginTakeBackup(_takeId);
                    _mic.Start();
                    CancelExtraTranscriptions();
                }
                if (_takeLocal) StartLocalLivePreview(_takeId);
                ScheduleIdleCheck();
                return;
            }
            StopTake();
        }

        // Ends the recording of the active take and starts its final transcription.
        private void StopTake()
        {
            if (_takeLocal) { FinishLocalTake(null); return; }
            EngineState state = CurrentEngineState();
            if (!_takeRecording && (state == EngineState.Starting || state == EngineState.Stopped || state == EngineState.Faulted))
            {
                // Claude never started listening. In Auto, what Murmur's mic heard still counts.
                if (RescueBeforeClaudeListened(state)) return;
                CancelTake(true);
                return;
            }
            // Recording, or hold already started but "listening" not yet seen: finalize normally.
            _stopping = true;
            _mic.Stop();
            SealTakeBackup(_takeId);
            _takeAudio.End();
            StopTakeClock();
            _overlay.ShowMode(OverlayMode.Working, "");
            if (_overlayFailed) return;
            EnsureEngine().EndTake(_takeId);
            _log.Info("Take " + _takeId + " stopped.");
        }

        private void OnMicCaptureStarted(int capturedTakeId)
        {
            if (_disposed || capturedTakeId == 0 || capturedTakeId != _takeId) return;
            _takeCaptureStarted = true;
            if (MicReadiness.PromoteToRecording(capturedTakeId, _takeId, _takeLocal, _stopping) && !_overlayFailed)
                ShowRecordingPill();
        }

        // Entering a mode clears the pill's warning, so it is put back.
        private void ShowRecordingPill()
        {
            _overlay.ShowMode(OverlayMode.Recording, "");
            if (_takeApproachingCapWarning && !AlertOnPill(PillAlert.OneMinuteLeft, true)) _overlay.SetRecordingWarning(CapWarning);
            PutBackLiveTypingSigns();
        }

        // The microphone failed, disconnected or never delivered audio. What was said until then is
        // transcribed; without any audio the take ends with the reason instead of an empty result.
        private void OnMicError(int take, string message)
        {
            if (_disposed) return;
            _log.Info("Mic level meter unavailable: " + message);
            if (take == 0 || take != _takeId) return;
            // Without any audio the take ends below, and its result explains why.
            bool ends = !_stopping && _takeLocal && _takeAudio.SampleCount == 0;
            PillAlertText problem = PillAlerts.ForMessage(false, message);
            if (!ends && !AlertOnPill(problem == null ? PillAlert.MicStopped : problem.Alert))
                NotifyTray("Microphone problem", TrayNotices.Microphone(message));
            if (_stopping) return;
            if (_takeAudio.SampleCount > 0)
            {
                if (_backups != null) _backups.MarkUncertain(take);
                _resultNote = (_resultNote ?? "") + " · microphone stopped";
                StopTake();
                return;
            }
            if (!_takeLocal) return; // Claude listens through its own microphone and may hear the user
            if (_backups != null) _backups.MarkUncertain(take);
            CancelTakeEngines(take);
            EndTakeUi(false);
            CompleteTakeBackupDelivery(take, false);
            _takeAudio.Discard();
            _rescueExpiresUtc = null;
            _lastResultNotice = message;
            _overlay.ShowMode(OverlayMode.Error, message);
            NotifyUnlessOnPill("Microphone problem", TrayNotices.Microphone(message));
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        private const string CapWarning = "1 min left";
        private const int CapContinueSilenceMs = 10000;

        private void OnTakeApproachingCap(int takeId)
        {
            if (_disposed || takeId == 0 || takeId != _takeId || _stopping) return;
            _log.Info("Take " + takeId + " passed 14 minutes.");
            _takeApproachingCapWarning = true;
            if (AlertOnPill(PillAlert.OneMinuteLeft)) return;
            if (!_overlayFailed) _overlay.SetRecordingWarning(CapWarning);
            if (_tray != null) _tray.Notify("Murmur", "14 min reached. At 15 min Murmur saves this take and starts a new one if you're still speaking. Pause until it shows recording again.");
        }

        private bool IsSpeakingAtCap()
        {
            TakeActivitySnapshot activity = _takeAudio.GetActivitySnapshot();
            if (activity != null && activity.LastSpeechFrame >= 0 && activity.TrailingSilenceMs < CapContinueSilenceMs) return true;
            // Silero also hears quiet speech, but only a verdict from previews that still run counts:
            // an old one would keep a forgotten microphone recording.
            return _liveVadUsed && _liveVadHasSpeech && _liveVadTrailingSilenceMs < CapContinueSilenceMs
                && _liveScheduler != null && !_liveScheduler.DisabledForTake;
        }

        // The take buffer is full: finish with everything that was said instead of dropping
        // words silently from here on. Someone still speaking goes on in a fresh take; a forgotten
        // microphone does not.
        private void OnTakeReachedCap(int takeId)
        {
            if (_disposed || takeId == 0 || takeId != _takeId || _stopping) return;
            if (IsSpeakingAtCap() && !_sessionLocked && DesktopGuard.IsDefaultInputDesktop())
            {
                _log.Info("Take reached 15-minute cap while speaking; continuing in a fresh take.");
                _resultNote = (_resultNote ?? "") + " · continued at 15 min";
                _queuedStart = true;
                _queuedByCap = true;
                _continueTarget = _takeTarget; // the continued take keeps this window even if another one is in front when it starts
                if (_takeTarget != null) _takeTarget.EditUnfinished = _liveTypingDiverged || LiveCaretMayHaveMoved;
            }
            else
            {
                _log.Info("Take reached 15-minute cap; auto-finalizing cleanly.");
                _resultNote = (_resultNote ?? "") + " · auto-finished at 15 min";
            }
            StopTake();
        }

        private void StopTakeClock()
        {
            if (_takeWatch == null) return;
            _takeWatch.Stop();
            long elapsed = _takeWatch.ElapsedMilliseconds;
            _takeSpokenMs = elapsed < 0 ? 0 : elapsed;
        }

        // The user threw the take away, so its recording is deleted for good.
        private void OnCancel()
        {
            _triggerPressOpen = false;
            ClearQueuedStart();
            CancelTake(false);
        }

        // keepBackup: Murmur gave up on the take, not the user, so its recording stays recoverable.
        private void CancelTake(bool keepBackup)
        {
            if (_takeId == 0) return;
            int id = _takeId;
            CancelTakeEngines(id);
            EndTakeUi(true);
            if (keepBackup) CompleteTakeBackupDelivery(id, false);
            else if (_backups != null) _backups.Cancel(id);
            _takeAudio.Discard();
            _rescueExpiresUtc = null;
            _log.Info("Take " + id + " cancelled.");
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        // keepDeliveryWatch: a final tail patch follows at once and the caller has already switched
        // foreign-input detection to the delivery watch, which must not be interrupted.
        private void EndTakeUi(bool hideOverlay, bool keepDeliveryWatch = false)
        {
            int endedTakeId = _takeId;
            CancelPendingPasteCore(keepDeliveryWatch);
            ResetLocalLivePreviewUi();
            _takeVocabulary = null;
            _takeGlobalVocabulary = null;
            _takeContextTerms = null;
            _takeTextBeforeCaret = null;
            _takeContextWindow = IntPtr.Zero;
            _takeContextFocus = IntPtr.Zero;
            _takeEditorRuntimeId = null;
            _takeTarget = null;
            _takeId = 0;
            _takeRecording = false;
            _stopping = false;
            _takeWatch = null;
            _takeSpokenMs = 0;
            _takeApproachingCapWarning = false;
            bool wasLocal = _takeLocal;
            _takeLocal = false;
            _takeRescued = false;
            _mic.Stop();
            SealTakeBackup(endedTakeId);
            // At the cap with the trigger still held, the hook goes on watching that press: its release
            // must end the next take, or cancel it when it has not started yet.
            if (!_queuedStart || !_triggerPressOpen || _input == null) SetCancelKey(false);
            if (hideOverlay) _overlay.ShowMode(OverlayMode.Hidden, "");
            if (wasLocal && _tray != null)
            {
                EngineState st = CurrentEngineState();
                _tray.SetState(st == EngineState.Recording, "Murmur - " + StatusText(st));
            }
            if (_recycleLocalAfterTake)
            {
                _recycleLocalAfterTake = false;
                RecycleLocalAfterResumeIfWarm();
            }
            TryStartQueuedTake();
        }

        // Cancels whichever engine owns the take: the local run in flight and/or the Claude take.
        private void CancelTakeEngines(int id)
        {
            CancelLocalLivePreview();
            if (_takeLocal && _local != null) _local.Cancel();
            if (id < LocalTakeIdBase && _engine != null) _engine.CancelTake(id);
        }

        private void SetCancelKey(bool active)
        {
            // With the hook, Esc is handled by the shortcut machine only while a take is active.
            if (_input != null) { _input.SetTakeActive(active); return; }
            if (!_hotkeys.SetCancelActive(active && _settings.EscapeCancels) && active && _settings.EscapeCancels)
            {
                _log.Info("Esc cancel shortcut unavailable.");
                if (_tray != null) _tray.Notify("Esc unavailable", "Use Cancel dictation in the Murmur tray menu to discard this take.");
            }
        }

        private void UnloadIfOnDemand()
        {
            if (_settings.Engine == EngineMode.OnDemand && _takeId == 0 && _engine != null) _engine.Unload();
        }

        private void OnEngineState(EngineState state)
        {
            _log.Info("Engine " + state + ".");
            if (_tray != null && !_takeLocal && !IsMeetingRecording) _tray.SetState(state == EngineState.Recording, "Murmur - " + StatusText(state));
            if (state != EngineState.Recording && _takeId == 0) _mic.Stop(); // a take's capture runs from press to stop
            if (state == EngineState.Ready && _welcomePending && _tray != null)
            {
                _welcomePending = false;
                _tray.Notify("You're all set!", "Click into any text box, " + UsageHint() + ". Ctrl+V pastes your words.");
            }
            if (state == EngineState.Ready && _takeId == 0 && _settings.Engine == EngineMode.OnDemand && _unloadWhenReady)
            {
                _unloadWhenReady = false;
                if (_engine != null) _engine.Unload();
            }
            ScheduleIdleCheck();
        }

        private void OnTakeRecording(int id)
        {
            if (id != _takeId || _stopping || _takeLocal) return;
            _takeRecording = true;
            ShowRecordingPill(); // the mic already runs since the press
        }

        private void OnOverlayFault(string message)
        {
            _overlayFailed = true;
            bool cancelled = _takeId != 0;
            _log.Info("Voice indicator unavailable: " + message);
            ClearQueuedStart();
            if (cancelled) CancelTake(true);
            if (_tray != null) _tray.Notify("Recording pill unavailable", "Restart Murmur before dictating again.");
            StartupFailure.ShowMessage("Murmur could not display the recording pill.\r\n\r\n" +
                (cancelled ? "The current take was cancelled.\r\n" : "") +
                "Restart Murmur before dictating again.\r\n\r\n" + message);
        }

        private void OnTakeTranscript(int id, string text)
        {
            // A completion can already be queued on the UI thread when Esc or
            // Restart cancels the take. Reject it before history/clipboard work.
            if (id <= 0 || id != _takeId) return;
            if (_takeLocal) return; // the take already moved to the local engine
            if (String.IsNullOrWhiteSpace(text) && RescueAfterClaude(id, "Claude returned no text", false)) return;
            if (!String.IsNullOrWhiteSpace(text)) _claudeHealth.Clear();
            DeliverTake(id, text);
        }

        // The shared delivery path for Claude and local transcripts: text rules, clipboard,
        // auto paste, history, then the take's audio is discarded.
        private void DeliverTake(int id, string text)
        {
            TakeTarget origin = _takeTarget;
            string editorRuntimeId = _takeEditorRuntimeId;
            bool rescued = _takeLocal && _takeRescued;
            bool pressEnter = false;
            bool hasLineBreakCommand = false;
            _lastActivityUtc = DateTime.UtcNow;
            string rest;
            bool edited = TryCutEditedTake(id, text, out rest);
            _takeWholeText = edited ? text ?? "" : null;
            if (edited) text = rest ?? "";
            try
            {
                ReloadTextRules(true);
                if (edited) _takeWholeText = _textPipeline.Apply(_takeWholeText);
                string[] contextTerms = _settings != null && _settings.ContextVocabulary
                    && _takeContextTerms != null && _takeContextTerms.Length > 0 ? _takeContextTerms : null;
                if (contextTerms != null)
                    text = _textPipeline.ApplyWithContext(text, contextTerms, out pressEnter, out hasLineBreakCommand);
                else
                    text = _textPipeline.Apply(text, out pressEnter, out hasLineBreakCommand);
            }
            catch (Exception error) { LogTextRulesError("Could not process transcript", error); }
            // Caret-aware formatting (Astra Q10): the same formatting live typing applied to
            // everything it typed, so the live prefix and this final text stay aligned.
            text = FormatDeliveryTextForCaret(text, hasLineBreakCommand);
            _lastTakeWhole = _takeWholeText ?? text;
            _editedTakeRest = edited && text.Length > 0 ? WithoutLeadingStop(text) : null;
            _unplacedText = null;
            if (edited && (rest == null || (_liveTypedBuilder.Length == 0 && !DeliveryRules.HasDeliverableText(text, hasLineBreakCommand))))
            {
                FinishEditedTake(id, rest != null);
                return;
            }
            // A bare line-break command is delivered to normal targets, but terminals flatten
            // newlines, so there it is "No text" rather than an Enter.
            string deliveryText = text;
            if (String.IsNullOrWhiteSpace(text) && DeliveryRules.ShouldPaste(_settings.AutoPaste, false))
            {
                IntPtr foreground = AutoPaste.CaptureTarget().WindowHandle;
                IntPtr target;
                TargetRestore.Choose(_settings.PasteInto, origin, foreground, AutoPaste.FocusOf(foreground), out target);
                if (AutoPaste.Decide(AutoPaste.Inspect(target)).IsTerminal)
                    deliveryText = AutoPaste.FlattenForTerminal(text);
            }
            if (!DeliveryRules.HasDeliverableText(deliveryText, hasLineBreakCommand))
            {
                // Text rules removed everything (e.g. only "um", "scratch that", or an empty snippet):
                // if live typing already typed words, reconcile against "" before showing "No text".
                if (id != _takeId) return;
                if (TryDeliverLiveTypedTake(id, "", origin, rescued, false, false)) return;
                _log.Info("Take " + id + " has no text after text rules.");
                _lastResultNotice = "No text";
                EndTakeUi(false);
                CompleteTakeBackupDelivery(id, true); // the rules removed it on purpose
                _takeAudio.Discard();
                _rescueExpiresUtc = null;
                _overlay.ShowResult(false, "No text");
                UnloadIfOnDemand();
                ScheduleIdleCheck();
                return;
            }
            RecordTakeStats(_takeWholeText ?? text);
            if (TryDeliverLiveTypedTake(id, text, origin, rescued, pressEnter, hasLineBreakCommand)) return;
            string finalCaption = HasLiveCaptionForTake(id) ? text : null;
            // Nothing is on screen since the edit: the caret must still be where the edit left it.
            string expectedBefore = edited ? _takeTextBeforeCaret ?? "" : null;
            if (edited) editorRuntimeId = _liveTarget.EditorRuntimeId;
            EndTakeUi(false);
            string priorResultNote = _resultNote;
            _resultNote = (rescued ? " · transcribed locally" : "") + (priorResultNote ?? "");
            if (_resultNote.Length == 0) _resultNote = null;
            if (rescued) NoteRescue();
            // Keep the in-memory recovery text immediately. Persist encrypted
            // history only after copying and the initial auto-paste attempt.
            string transcript = _takeWholeText ?? text;
            if (!_settings.KeepHistory) _lastTranscript = transcript;
            _voiceEnter = pressEnter; // a "press Enter" voice command: Enter after this paste only
            try
            {
                if (edited) _unplacedText = ForClipboard(text);
                Deliver(text, origin, "take " + id, false, hasLineBreakCommand, finalCaption, id, editorRuntimeId, expectedBefore);
            }
            finally
            {
                _voiceEnter = false;
                // Clipboard failure still leaves the take available in Recent.
                if (_settings.KeepHistory) EnsureHistory().Add(transcript);
                _takeAudio.Discard();
                _rescueExpiresUtc = null;
            }
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        private void RecordTakeStats(string text)
        {
            long spokenMs = _takeSpokenMs;
            if (spokenMs <= 0 && _takeWatch != null) spokenMs = _takeWatch.ElapsedMilliseconds;
            if (_stats != null)
                _stats.Record(DateTime.Now, UsageStats.CountWords(text), text.Length, spokenMs,
                    _takeLocal ? StatsEngine.Local : StatsEngine.Claude);
        }

        // The user edited the take and the document stays exactly as it is: nothing was said after the
        // edit (placed), or the words said after it cannot be told from the ones before.
        private void FinishEditedTake(int id, bool placed)
        {
            _log.Info("Take " + id + (placed ? " ended with an edit; nothing to add." : ": the words after the edit could not be told apart."));
            string transcript = _takeWholeText;
            RecordTakeStats(transcript);
            EndTakeUi(false);
            _lastResultNotice = null;
            if (placed)
            {
                CompleteTakeBackupDelivery(id, true);
                _overlay.ShowResult(true, "Typed");
            }
            else LeaveTextToUser(id, transcript, true, "Edited", 0);
            if (_settings.KeepHistory) EnsureHistory().Add(transcript);
            else _lastTranscript = transcript;
            _takeAudio.Discard();
            _rescueExpiresUtc = null;
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        // Paste-last: the newest Recent entry (or the in-memory last transcript when
        // history is off) goes through the same copy and auto-paste rules as a take.
        private void PasteLast()
        {
            if (RefusedForUpdate()) return;
            if (_takeId != 0 || _overlayFailed) return;
            CancelPendingPaste();
            string text = PasteLastText();
            if (string.IsNullOrEmpty(text)) { _overlay.ShowResult(false, "Nothing to paste yet"); return; }
            _resultNote = null;
            Deliver(text, null, "last transcript", true); // always the current window
        }

        private string PasteLastText()
        {
            string text = null;
            if (_settings.KeepHistory)
            {
                IList<HistoryEntry> items = EnsureHistory().Items;
                if (items.Count > 0) text = items[0].Text;
            }
            else text = _lastTranscript;
            return text != null && text == _lastTakeWhole ? _unplacedText ?? _editedTakeRest ?? text : text;
        }

        // explicitPaste: paste-last pastes even with auto paste off (DeliveryRules).
        // origin: where the take started (TargetRestore), or null for the current window.
        // takeId: the take this text belongs to (0 = none); its backup is settled when the
        // delivery has really ended, which for a paste is later than this call.
        // expectedTypedTail: text typed live that this text continues. A paste into the original
        // window is sent only while the caret there still follows it; otherwise the text stays on the
        // clipboard for the user.
        private void Deliver(string text, TakeTarget origin, string what, bool explicitPaste, bool hasLineBreakCommand = false, string finalCaption = null,
            int takeId = 0, string editorRuntimeId = null, string expectedTypedTail = null)
        {
            CancelPendingPaste();
            string error;
            Guid marker;
            uint sequence;
            // With auto paste the destination is known before copying, so a
            // password field is refused before the clipboard is written and
            // terminals receive single-line text. History keeps the original.
            IntPtr window = IntPtr.Zero;
            PasteDecision decision = null;
            TakeTarget restore = null;
            bool switchedCopy = false;
            string clipboardText = text;
            if (DeliveryRules.ShouldPaste(_settings.AutoPaste, explicitPaste))
            {
                IntPtr foreground = AutoPaste.CaptureTarget().WindowHandle;
                TargetChoice choice = TargetRestore.Choose(_settings.PasteInto, origin, foreground, AutoPaste.FocusOf(foreground), out window);
                string why;
                if (choice == TargetChoice.Restore && !TargetRestore.Validate(TargetRestore.Native, origin, _settings.RestoreMinimizedTarget, out why))
                {
                    _log.Info("Not switching back to paste: " + why);
                    choice = TargetChoice.CopyOnly;
                }
                if (choice == TargetChoice.CopyOnly)
                {
                    window = IntPtr.Zero;
                    switchedCopy = true;
                }
                else
                {
                    if (choice == TargetChoice.Restore) restore = origin;
                    decision = AutoPaste.Decide(AutoPaste.Inspect(window));
                    if (decision.IsTerminal)
                    {
                        clipboardText = AutoPaste.FlattenForTerminal(text);
                        if (!DeliveryRules.HasDeliverableText(clipboardText, hasLineBreakCommand))
                        {
                            _lastResultNotice = "No text";
                            _overlay.ShowResult(false, "No text");
                            CompleteTakeBackupDelivery(takeId, true);
                            return;
                        }
                    }
                }
            }
            if (decision == null || origin == null || window != origin.Window) clipboardText = ForClipboard(clipboardText);
            if (decision != null && decision.Route == PasteRoute.RefusePassword)
            {
                _log.Info("The " + what + " was not copied or pasted: the focused field is a password box.");
                _lastResultNotice = _unplacedText != null ? LiveTypingMessages.PasswordField : "Not pasted into a password field - copy it from Recent";
                _overlay.ShowResult(false, _unplacedText != null ? _lastResultNotice : "Not pasted into a password field");
                if (_overlayFailed && _tray != null) _tray.Notify("Not pasted", "The focused field is a password box. Copy the transcript from Recent in the Murmur tray menu.");
                CompleteTakeBackupDelivery(takeId, false);
            }
            else if (_clipboardRestore.TryWrite(clipboardText, _settings.PrivateClipboard, _settings.RestoreClipboardAfterPaste,
                decision == null || window == IntPtr.Zero ? (PasteRoute?)null : decision.Route,
                _ui.Handle, _log, out marker, out sequence, out error))
            {
                _log.Info("Copied " + what + " (" + clipboardText.Length + " chars).");
                _lastResultNotice = null;
                // The sequence baseline is read after the write; the marker proves the
                // clipboard still holds this write when the paste is sent.
                if (decision != null)
                {
                    // The editor id describes the window the take started in, no other one.
                    if (origin == null || window != origin.Window)
                    {
                        editorRuntimeId = null;
                        expectedTypedTail = null;
                    }
                    BeginAutoPaste(new AutoPasteTarget(window, sequence, marker), decision, explicitPaste, restore, finalCaption,
                        takeId != 0 ? clipboardText : null, takeId, editorRuntimeId, expectedTypedTail);
                }
                else
                {
                    if (switchedCopy || _unplacedText != null)
                    {
                        _lastResultNotice = CopiedNotice("Ctrl+V");
                        _overlay.ShowResult(true, _lastResultNotice);
                    }
                    else _overlay.ShowResult(true, "Copied" + _resultNote, finalCaption);
                    CompleteTakeBackupDelivery(takeId, true);
                }
            }
            else
            {
                _log.Info("Clipboard write failed: " + error);
                bool part = _unplacedText != null;
                _lastResultNotice = part ? LiveTypingMessages.CopyFailed : "Couldn't copy - open Recent to try again";
                _overlay.ShowResult(false, part ? _lastResultNotice : "Couldn't copy - open Recent in the tray menu");
                if (!part) NotifyUnlessOnPill("Couldn't copy", "Open Recent in the Murmur tray menu to copy the transcript again.");
                CompleteTakeBackupDelivery(takeId, false);
            }
        }

        private string CopiedNotice(string chord)
        {
            return _unplacedText != null ? LiveTypingMessages.MissingPartCopied : "Copied - press " + chord + " to paste";
        }

        private void CancelPendingPaste()
        {
            CancelPendingPasteCore(false);
        }

        private void CancelPendingPasteCore(bool keepDeliveryWatch)
        {
            _clipboardRestore.CancelUnsent();
            System.Windows.Forms.Timer timer = _pasteTimer;
            _pasteTimer = null;
            if (timer != null) { timer.Stop(); timer.Dispose(); }
            CancelPendingReturn();
            CancelPendingLivePatchCore(keepDeliveryWatch); // also settles a delivery that was still waiting
            TryStartQueuedTake();
        }

        private void CancelPendingReturn()
        {
            System.Windows.Forms.Timer back = _returnTimer;
            _returnTimer = null;
            if (back != null) { back.Stop(); back.Dispose(); }
        }

        // Every dictation pipeline carries the punctuation choice from Settings.
        private TextPipeline NewTextPipeline(TextRules rules)
        {
            TextPipeline pipeline = new TextPipeline(rules);
            if (_settings != null) pipeline.SetPunctuationMode(_settings.PunctuationMode);
            return pipeline;
        }

        private void ReloadTextRules(bool buildPipeline)
        {
            DateTime lastWrite = File.GetLastWriteTimeUtc(_textRulesPath);
            if (_textRulesWriteTimeUtc == lastWrite && _textRules != null)
            {
                if (buildPipeline && _textPipeline == null) _textPipeline = NewTextPipeline(_textRules);
                return;
            }
            TextRules rules;
            if (TextRulesReader.Read(_textRulesPath, _log, out rules) == TextRulesReadStatus.Busy)
            {
                // Editor lock or save in progress: keep the last good rules and leave the
                // write time uncached so the next take retries.
                _log.Info("Word rules are busy; keeping the previous rules.");
                if (_textRules == null) _textRules = new TextRules();
                if (buildPipeline && _textPipeline == null) _textPipeline = NewTextPipeline(_textRules);
                return;
            }
            _textRules = rules;
            _textPipeline = buildPipeline ? NewTextPipeline(rules) : null;
            _textRulesWriteTimeUtc = lastWrite;
        }

        private void LogTextRulesError(string message, Exception error)
        {
            _log.Error(message + " (" + error.GetType().Name + ").", null);
        }

        private void CancelPendingPasteFromSettings()
        {
            bool pending = _pasteTimer != null;
            CancelPendingPaste();
            if (pending && !_overlayFailed) _overlay.ShowResult(true, "Copied");
        }

        // An editor that was just brought back may need a moment before UI Automation can read it.
        private const int MaxUnreadableCarets = 4;

        private void BeginAutoPaste(AutoPasteTarget target, PasteDecision decision, bool explicitPaste, TakeTarget restore, string finalCaption, string deliveredText = null,
            int takeId = 0, string editorRuntimeId = null, string expectedTypedTail = null)
        {
            string chord = AutoPaste.ChordLabel(decision.Chord);
            if (decision.Route == PasteRoute.ClipboardOnlyElevated)
            {
                // Windows (UIPI) silently drops input sent to a higher-integrity app.
                _log.Info("Auto-paste skipped: the target app runs at a higher integrity level.");
                _lastResultNotice = "Copied - this app runs as administrator; press " + chord;
                _overlay.ShowResult(true, _lastResultNotice);
                NotifyUnlessOnPill("Transcript copied", "Windows blocks automatic paste into apps running as administrator. Press " + chord + " to paste.");
                CompleteTakeBackupDelivery(takeId, true);
                return;
            }
            if (decision.Route == PasteRoute.ClipboardOnlyUnknown)
            {
                // Integrity unreadable (often elevated or protected): input could be dropped silently.
                _log.Info("Auto-paste skipped: the target app's integrity level is unknown.");
                _lastResultNotice = CopiedNotice(chord);
                _overlay.ShowResult(true, _lastResultNotice);
                NotifyUnlessOnPill("Transcript copied", "Murmur could not check this app, so it did not paste. Press " + chord + " to paste.");
                CompleteTakeBackupDelivery(takeId, true);
                return;
            }
            TakeTarget previous = null;
            if (restore != null)
            {
                if (_settings.ReturnToPreviousWindow) previous = TargetRestore.Capture(TargetRestore.Native, AutoPaste.CaptureTarget().WindowHandle);
                bool refusedPassword;
                if (!SwitchBack(restore, target, decision, chord, previous, out refusedPassword))
                {
                    CompleteTakeBackupDelivery(takeId, !refusedPassword); // still copied, but never into a password field
                    return;
                }
            }
            System.Windows.Forms.Timer paste = new System.Windows.Forms.Timer();
            _pasteTimer = paste;
            _pendingDeliveryTakeId = takeId;
            paste.Interval = 25;
            Stopwatch elapsed = Stopwatch.StartNew();
            AutoPasteDelivery delivery = new AutoPasteDelivery();
            bool voiceEnter = _voiceEnter;
            int unreadableCarets = 0;
            EventHandler attempt = delegate {
                if (_disposed || _pasteTimer != paste) return;
                if (_takeId != 0 || !DeliveryRules.ShouldPaste(_settings.AutoPaste, explicitPaste)) { CancelPendingPaste(); return; }
                if (expectedTypedTail != null)
                {
                    // The check belongs to the attempt that sends, so the stop shortcut's keys come first.
                    if (UnicodeTextInjector.IsModifierHeld() && elapsed.ElapsedMilliseconds < AutoPasteDelivery.ReleaseAfterMilliseconds) return;
                    UiaTextTailResult tail;
                    LiveRemainderCheck caret = CheckLiveRemainderTarget(target.WindowHandle, AutoPaste.FocusOf(target.WindowHandle),
                        expectedTypedTail, editorRuntimeId, out tail);
                    if (caret != LiveRemainderCheck.Verified)
                    {
                        if (caret == LiveRemainderCheck.Unknown && ++unreadableCarets < MaxUnreadableCarets) return;
                        RefuseUnverifiedRemainder(takeId, WithLostWords(deliveredText, expectedTypedTail, editorRuntimeId, tail),
                            previous, target.WindowHandle, caret, expectedTypedTail.Length);
                        return;
                    }
                }
                string error;
                PasteProgress progress = delivery.Attempt(elapsed.ElapsedMilliseconds,
                    delegate(out string message) { return AutoPaste.TrySendPaste(target, decision.Chord, false, out message); },
                    delegate(out string message) { return AutoPaste.TrySendPaste(target, decision.Chord, true, out message); }, out error);
                if (progress == PasteProgress.WaitingForKeys) return;
                _clipboardRestore.FinishPaste(progress, _log);
                _pendingDeliveryTakeId = 0; // it has ended; the outcome is settled below
                CancelPendingPaste();
                if (progress == PasteProgress.Sent)
                {
                    if (takeId != 0) _unplacedText = null;
                    _overlay.ShowResult(true, "Pasted" + _resultNote, finalCaption);
                    CompleteTakeBackupDelivery(takeId, true);
                    if (!decision.IsTerminal && !String.IsNullOrEmpty(deliveredText))
                        TrackCorrectionDelivery(target.WindowHandle, AutoPaste.FocusOf(target.WindowHandle), deliveredText, editorRuntimeId);
                    // Never into terminals: Enter there runs the pasted text as a command.
                    if (DeliveryRules.ShouldSendEnter(_settings.AutoPaste, explicitPaste, _settings.SendEnterAfterPaste, voiceEnter, decision.IsTerminal))
                        BeginEnterAfterPaste(target, AutoPaste.FocusOf(target.WindowHandle), explicitPaste, voiceEnter, decision.IsTerminal, previous);
                    else
                        ScheduleReturn(previous, target.WindowHandle);
                }
                else
                {
                    ScheduleReturn(previous, target.WindowHandle);
                    _log.Info(error);
                    // Focus rejection can precede the clipboard guard. Check Murmur's
                    // marker before telling the user Ctrl+V is available.
                    bool stillCopied = ClipboardWriter.HasMarker(target.ClipboardMarker);
                    bool password = error == AutoPaste.PasswordError;
                    CompleteTakeBackupDelivery(takeId, stillCopied && !password);
                    _lastResultNotice = !stillCopied ? (_unplacedText != null ? LiveTypingMessages.ClipboardChanged : "Clipboard changed - copy the transcript from Recent")
                        : password ? "Copied - not pasted into a password field" : CopiedNotice(chord);
                    _overlay.ShowResult(stillCopied, _lastResultNotice);
                    if (_tray != null && !_overlay.AlertShowing)
                    {
                        if (!stillCopied)
                            _tray.Notify("Clipboard changed", _unplacedText != null ? "Paste last gives the missing part again." : "The transcript is in Recent. Copy it again before pasting.");
                        else if (password)
                            _tray.Notify("Not pasted", "Automatic paste was skipped because the focused field is a password box.");
                        else
                            _tray.Notify("Transcript copied", "Automatic paste was skipped. Press " + chord + " to paste.");
                    }
                }
            };
            paste.Tick += attempt;
            // No fixed delay: send immediately when possible; briefly wait for the
            // stop shortcut's keys to be released, while retaining all target guards.
            attempt(null, EventArgs.Empty);
            if (_pasteTimer == paste) paste.Start();
        }

        // The user switched windows while the take finished: bring the start window and
        // its focused control back, then run the delivery guards again against it. Any
        // failure leaves the transcript copied and never pastes elsewhere.
        private bool SwitchBack(TakeTarget restore, AutoPasteTarget target, PasteDecision decision, string chord, TakeTarget previous, out bool password)
        {
            string why;
            if (TargetRestore.TrySwitchBack(TargetRestore.Native, restore, _settings.RestoreMinimizedTarget, decision.Chord,
                delegate(IntPtr window) { return AutoPaste.Decide(AutoPaste.Inspect(window)); }, out password, out why)) return true;
            _log.Info("Auto-paste skipped after switching back: " + why);
            _clipboardRestore.FinishPaste(PasteProgress.Skipped, _log);
            ScheduleReturn(previous, target.WindowHandle);
            _lastResultNotice = password ? "Copied - not pasted into a password field" : CopiedNotice(chord);
            _overlay.ShowResult(true, _lastResultNotice);
            NotifyUnlessOnPill(password ? "Not pasted" : "Transcript copied",
                password ? "Automatic paste was skipped because the focused field is a password box."
                    : "Automatic paste was skipped. Press " + chord + " to paste.");
            return false;
        }

        // After a switch back, return the user to the window they were in once the
        // paste (and any Enter) has been routed to the start window.
        private void ScheduleReturn(TakeTarget previous, IntPtr restored)
        {
            CancelPendingReturn();
            if (previous == null || !_settings.ReturnToPreviousWindow) return;
            System.Windows.Forms.Timer back = new System.Windows.Forms.Timer();
            _returnTimer = back;
            back.Interval = TargetRestore.ReturnDelayMilliseconds;
            back.Tick += delegate {
                if (_returnTimer == back) _returnTimer = null;
                back.Stop();
                back.Dispose();
                // A new take or a pending paste owns the foreground now, or the user turned off return.
                string error;
                if (!_disposed && _takeId == 0 && _pasteTimer == null && _settings.ReturnToPreviousWindow
                    && !TargetRestore.TryReturn(TargetRestore.Native, previous, restored, out error)) _log.Info("Stayed in the original window: " + error);
                TryStartQueuedTake(); // a take queued by a press belongs to the window the user is back in
            };
            back.Start();
        }

        // Some targets (browsers) paste asynchronously, so Enter follows after a short
        // delay and only into the same window and focused control (pastedFocus).
        private void BeginEnterAfterPaste(AutoPasteTarget target, IntPtr pastedFocus, bool explicitPaste, bool voiceEnter, bool isTerminal, TakeTarget previous)
        {
            System.Windows.Forms.Timer enter = new System.Windows.Forms.Timer();
            _pasteTimer = enter;
            enter.Interval = 150;
            enter.Tick += delegate {
                if (_disposed || _pasteTimer != enter) return;
                CancelPendingPaste();
                if (_takeId != 0) return;
                if (DeliveryRules.ShouldSendEnter(_settings.AutoPaste, explicitPaste, _settings.SendEnterAfterPaste, voiceEnter, isTerminal))
                {
                    string error;
                    if (!AutoPaste.TrySendEnter(target, pastedFocus, out error)) _log.Info("Enter after paste skipped: " + error);
                }
                ScheduleReturn(previous, target.WindowHandle);
            };
            enter.Start();
        }

        private void OnTakeFailed(int id, string message)
        {
            TakeFailed(id, message, true);
        }

        private void TakeFailed(int id, string message, bool allowRescue)
        {
            _lastTakeFailure = message;
            _log.Info("Take " + id + " failed: " + message);
            if (id != _takeId || _takeLocal) return;
            if (message == DictationEngine.SignInMessage || message == DictationEngine.SetupMessage) _claudeHealth.Block(message);
            if (allowRescue && RescueAfterClaude(id, message, true)) return;
            _lastResultNotice = message;
            EndTakeUi(false);
            CompleteTakeBackupDelivery(id, false);
            _takeAudio.KeepForRescue(id);
            if (_takeAudio.HasRescueAudio)
            {
                _rescueExpiresUtc = DateTime.UtcNow + TakeAudioBuffer.DefaultRescueRetention;
                _log.Info("Retained take " + id + " audio for rescue (" + _takeAudio.SampleCount + " samples).");
            }
            _overlay.ShowResult(false, message);
            NotifyUnlessOnPill("Dictation failed", message);
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        private void OnTakeDiscarded(int id)
        {
            _log.Info("Take " + id + " discarded.");
            if (id != _takeId || _takeLocal) return;
            // Claude heard nothing after the stop; Murmur's own copy may still hold speech.
            if (_stopping && RescueAfterClaude(id, "Claude heard no speech", false)) return;
            EndTakeUi(true);
            CompleteTakeBackupDelivery(id, false);
            _takeAudio.Discard();
            _rescueExpiresUtc = null;
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        // Engine failures not tied to a take (e.g. sign-in needed during warm-up).
        private void OnEngineFailed(string message)
        {
            if (message == DictationEngine.SignInMessage || message == DictationEngine.SetupMessage) _claudeHealth.Block(message);
            if (_takeId != 0) return; // reported through TakeFailed
            if (_lastTakeFailure == message) { _lastTakeFailure = null; return; }
            _log.Info("Engine failed: " + message);
            if (GuideAccountStep(message)) return;
            if (_tray != null) _tray.Notify("Murmur", message);
        }

        // Arms _idleTimer as a single one-shot for the earliest real deadline (rescue-audio expiry
        // or Claude idle-unload). When neither deadline exists, the timer stays stopped (0 wakeups).
        private void ScheduleIdleCheck()
        {
            if (_disposed) return;
            DateTime now = DateTime.UtcNow;
            DateTime? next = null;
            if (_takeAudio.HasRescueAudio)
            {
                if (!_rescueExpiresUtc.HasValue) _rescueExpiresUtc = now + TakeAudioBuffer.DefaultRescueRetention;
                next = _rescueExpiresUtc.Value;
            }
            else
            {
                _rescueExpiresUtc = null;
            }
            if (_takeId == 0 && _settings.Engine == EngineMode.UnloadWhenIdle && _engine != null && _engine.State == EngineState.Ready)
            {
                DateTime unloadAt = _lastActivityUtc.AddMinutes(_settings.IdleUnloadMinutes);
                if (!next.HasValue || unloadAt < next.Value) next = unloadAt;
            }
            if (!next.HasValue)
            {
                if (_idleTimer != null) _idleTimer.Stop();
                return;
            }
            double ms = (next.Value - now).TotalMilliseconds;
            int interval = ms <= 1000.0 ? 1000 : (ms > int.MaxValue ? int.MaxValue : (int)Math.Ceiling(ms));
            if (_idleTimer == null)
            {
                _idleTimer = new System.Windows.Forms.Timer();
                _idleTimer.Tick += delegate { CheckIdle(); };
            }
            _idleTimer.Stop();
            _idleTimer.Interval = interval;
            _idleTimer.Start();
        }

        private void CheckIdle()
        {
            if (_idleTimer != null) _idleTimer.Stop();
            if (_takeAudio.ExpireRescue())
            {
                _rescueExpiresUtc = null;
                _log.Info("Discarded expired rescue audio.");
            }
            else if (!_takeAudio.HasRescueAudio)
            {
                _rescueExpiresUtc = null;
            }
            if (_takeId == 0 && _settings.Engine == EngineMode.UnloadWhenIdle && _engine != null && _engine.State == EngineState.Ready)
            {
                if ((DateTime.UtcNow - _lastActivityUtc).TotalMinutes >= _settings.IdleUnloadMinutes)
                {
                    _log.Info("Unloading Claude after idle period.");
                    _engine.Unload();
                }
            }
            ScheduleIdleCheck();
        }

        internal bool TryGetRescueAudio(out TakeAudioSnapshot snapshot)
        {
            if (_takeAudio == null) { snapshot = null; return false; }
            return _takeAudio.TryGetRescueAudio(out snapshot);
        }

        // ---- Local engine: Local takes, Auto fallback and failed-take rescue ----

        // Claude is opt-in only: Claude or Auto counts only with the user's explicit ClaudeOptIn
        // (AppSettings.Load already moves anything else to Local). Without it, Claude never starts.
        private bool ClaudeAllowed { get { return _settings.Transcriber != TranscriberMode.Local && _settings.ClaudeOptIn; } }
        private bool LocalAllowed { get { return _settings.Transcriber != TranscriberMode.Claude || !_settings.ClaudeOptIn; } }

        private bool CanDictate()
        {
            string why;
            return (ClaudeAllowed && File.Exists(_claudePath)) || (LocalAllowed && EnsureLocal().IsReady(out why));
        }

        // Whether a new take should try Claude first. Auto routes known-unavailable cases to the
        // local engine at the press, so the whole take is recorded locally from the start.
        private bool ClaudeUsable(out string why)
        {
            why = null;
            if (!ClaudeAllowed) { why = "not used"; return false; }
            if (!File.Exists(_claudePath)) { why = "Claude Code not found"; return false; }
            if (AccountBusy()) { why = "Claude sign-in window is open"; return false; }
            bool online = true;
            try { online = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable(); }
            catch (Exception) { }
            if (!online) { why = "offline"; return false; }
            return _claudeHealth.IsUsable(DateTime.UtcNow, out why);
        }

        private string ModelsRoot()
        {
            return String.IsNullOrEmpty(_settings.ModelsDirectory)
                ? Murmur.App.Models.ModelPaths.DefaultRoot(AppDataLocation.Root) : _settings.ModelsDirectory;
        }

        // Adaptive mic DSP is read live: applied at startup and on every settings reload.
        private void ApplyMicDspSetting()
        {
            try
            {
                if (_mic != null && _settings != null) _mic.EnableDsp = _settings.AdaptiveMicDsp;
            }
            catch (Exception) { }
        }

        private void ConfigureLocal()
        {
            try { ReloadTextRules(false); }
            catch (Exception error) { LogTextRulesError("Could not check word rules", error); }
            LocalEngineConfig config = BuildLocalConfig(_settings, _textRules);
            LocalTranscriber inst;
            lock (_localLock)
            {
                if (_local == null)
                {
                    _local = new LocalTranscriber(HardwareFacts);
                    _local.Diagnostic += delegate(string line) { _log.Info(line); };
                }
                inst = _local;
                _localConfigured = true;
            }
            inst.Configure(config);
        }

        private static LocalEngineConfig BuildLocalConfig(AppSettings settings, TextRules rules)
        {
            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = Assembly.GetExecutingAssembly().Location;
            config.ModelsRoot = String.IsNullOrEmpty(settings.ModelsDirectory)
                ? Murmur.App.Models.ModelPaths.DefaultRoot(AppDataLocation.Root) : settings.ModelsDirectory;
            config.RuntimeDirectory = settings.RuntimeDirectory;
            config.ModelId = settings.LocalModelId;
            config.Preset = Murmur.App.Settings.EnginePane.ToLocalModelPreset(settings.LocalModelMode);
            config.Backend = settings.LocalBackend == LocalBackendMode.Vulkan ? AsrBackend.Vulkan
                : settings.LocalBackend == LocalBackendMode.Cpu ? AsrBackend.Cpu : (AsrBackend?)null;
            config.Style = settings.LocalStyle == LocalStyleMode.Verbatim || (rules != null && rules.Verbatim) ? AsrStyle.Verbatim : AsrStyle.Clean;
            config.IdleMinutes = settings.LocalIdleMinutes;
            return config;
        }

        // Never blocks the caller (UI thread included): fresh cache returns immediately, and a
        // stale/missing cache kicks a single-flight background probe and returns the stale
        // value (or Unknown while the first probe is still running).
        private LocalHardwareFacts HardwareFacts()
        {
            LocalHardwareFacts cached;
            bool fresh;
            lock (_factsLock)
            {
                cached = _facts;
                fresh = cached != null && DateTime.UtcNow - _factsAtUtc < TimeSpan.FromMinutes(30);
            }
            if (fresh) return cached;
            KickHardwareFactsRefresh();
            return cached ?? LocalHardwareFacts.Unknown();
        }

        private void KickHardwareFactsRefresh()
        {
            KickHardwareFactsRefresh(false);
        }

        private void KickHardwareFactsRefresh(bool prewarmAfterProbe)
        {
            if (Interlocked.CompareExchange(ref _factsRefreshInFlight, 1, 0) != 0)
            {
                // A probe is already running: remember the prewarm request so its completion
                // callback still warms the engine with the facts it publishes.
                if (prewarmAfterProbe) Interlocked.Exchange(ref _prewarmAfterProbePending, 1);
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    LocalHardwareFacts probed = ProbeHardwareFacts();
                    lock (_factsLock)
                    {
                        _facts = probed;
                        _factsAtUtc = DateTime.UtcNow;
                    }
                    bool wantPrewarm = prewarmAfterProbe
                        || Interlocked.Exchange(ref _prewarmAfterProbePending, 0) == 1;
                    if (wantPrewarm) MaybePrewarmLocalAfterStartupProbe();
                }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref _factsRefreshInFlight, 0); }
            });
        }

        // Astra E2: runs only from the probe completion callback, after ProbeHardwareFacts
        // has published real _facts. Never warms with Unknown facts, never during a take,
        // and never in OnDemand engine mode (the user asked for on-demand startup).
        private void MaybePrewarmLocalAfterStartupProbe()
        {
            try
            {
                if (_disposed || _takeId != 0) return;
                if (_settings == null || !LocalAllowed) return;
                if (_settings.Engine == EngineMode.OnDemand) return;
                LocalHardwareFacts facts = null;
                object factsLock = _factsLock;
                if (factsLock != null)
                {
                    lock (factsLock) facts = _facts;
                }
                if (facts == null || !facts.Known) return;
                EnsureLocal().Prewarm();
                _log.Info("Local engine pre-warmed after startup hardware probe.");
            }
            catch (Exception) { }
        }

        private LocalHardwareFacts ProbeHardwareFacts()
        {
            LocalHardwareFacts facts = HardwareFactsMapping.ProbeChild(Assembly.GetExecutingAssembly().Location, _dataDir);
            _log.Info("Hardware for the local engine: " + (facts.Known ? "" : "probe failed; ") + "vulkan=" + facts.VulkanUsable
                + ", free VRAM " + facts.FreeVramMiB + " MiB, key " + facts.Key + ".");
            return facts;
        }

        private string[] VocabularyTerms()
        {
            List<string> terms = new List<string>();
            TextRules rules = _textRules;
            if (rules != null && rules.Vocabulary != null)
                foreach (VocabularyRule rule in rules.Vocabulary)
                    if (rule != null && rule.Enabled && !String.IsNullOrWhiteSpace(rule.Term) && terms.Count < 1024) terms.Add(rule.Term.Trim());
            return terms.ToArray();
        }

        private bool IsVerbatimTake()
        {
            try
            {
                if (_settings != null && _settings.LocalStyle == LocalStyleMode.Verbatim) return true;
                if (_textRules != null && _textRules.Verbatim) return true;
            }
            catch (Exception) { }
            return false;
        }

        // The per-take vocabulary snapshot: captured once at take start (plus ephemeral
        // context terms when the probe lands), so previews never rebuild the list per tick.
        private string[] TakeVocabularyTerms()
        {
            string[] snapshot = _takeVocabulary;
            if (snapshot != null) return snapshot;
            return VocabularyTerms();
        }

        // Context terms merge ahead of global vocabulary, de-duplicated case-insensitively
        // and capped at the same 1024 terms the global list uses.
        private static string[] MergeTakeVocabulary(string[] contextTerms, string[] globalTerms)
        {
            List<string> merged = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (contextTerms != null)
                foreach (string term in contextTerms)
                {
                    if (String.IsNullOrWhiteSpace(term)) continue;
                    string trimmed = term.Trim();
                    if (seen.Add(trimmed)) merged.Add(trimmed);
                    if (merged.Count >= 1024) return merged.ToArray();
                }
            if (globalTerms != null)
                foreach (string term in globalTerms)
                {
                    if (String.IsNullOrWhiteSpace(term)) continue;
                    string trimmed = term.Trim();
                    if (seen.Add(trimmed)) merged.Add(trimmed);
                    if (merged.Count >= 1024) break;
                }
            return merged.ToArray();
        }

        // Per-take snapshot + bounded non-blocking context/caret probe (pool thread, 60 ms for
        // the password check, 180 ms for the tail). The UI thread never waits: whatever has landed by the first preview
        // (at least ~400 ms after key-down) is used, and the probe is long done by then. Only a
        // queued take waits before it reads: the app may not have handled the last paste yet.
        // Privacy: tail/title stay in memory for this take only and are never logged.
        private const int QueuedTakeContextDelayMs = 300;

        private void BeginTakeContextSnapshot(int takeId)
        {
            bool afterPaste = _startingQueuedTake;
            try { ReloadTextRules(false); }
            catch (Exception) { }
            _takeGlobalVocabulary = VocabularyTerms();
            _takeVocabulary = _takeGlobalVocabulary;
            _takeContextTerms = null;
            _takeTextBeforeCaret = null;
            _takeEditorRuntimeId = null;
            _takeContextWindow = _takeTarget != null ? _takeTarget.Window : IntPtr.Zero;
            _takeContextFocus = _takeTarget != null ? _takeTarget.Focus : IntPtr.Zero;
            if (_settings == null || takeId == 0) return;
            bool verbatim = IsVerbatimTake();
            bool caretAware = _settings.CaretAwareInsertion;
            bool contextVocabulary = _settings.ContextVocabulary;
            if (verbatim && !caretAware && !contextVocabulary) return;
            IntPtr window = _takeContextWindow;
            IntPtr focus = _takeContextFocus;
            string[] globalSnapshot = _takeGlobalVocabulary;
            PendingCorrectionCheck dueCorrection = DueCorrectionFor(window, focus);
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (window == IntPtr.Zero) return;
                    if (afterPaste)
                    {
                        Thread.Sleep(QueuedTakeContextDelayMs);
                        if (Volatile.Read(ref _takeId) != takeId) return;
                    }
                    // Definitive non-password only (Astra Q4): Unknown (no foreground
                    // window, UIA timeout, exception) discards ALL context, exactly
                    // like a password field. Checked BEFORE the window title or any
                    // surrounding document text is extracted.
                    PasswordCheckResult passwordCheck = PasswordCheckResult.Unknown;
                    try
                    {
                        passwordCheck = AutoPaste.CheckFocusPassword(window, focus, false, 60,
                            UiaPasswordCheck.LiveBurstCacheMilliseconds);
                    }
                    catch (Exception) { passwordCheck = PasswordCheckResult.Unknown; }
                    if (Volatile.Read(ref _takeId) != takeId) return;
                    if (passwordCheck != PasswordCheckResult.NotPassword)
                    {
                        Post(delegate
                        {
                            if (takeId == _takeId && !_stopping && !_liveCaretContextLocked)
                            {
                                _takeTextBeforeCaret = null;
                                _takeContextTerms = null;
                            }
                        });
                        return;
                    }
                    UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(
                        window, focus, UiaPasswordCheck.MaxTailChars, 180, false, true);
                    // A heavy Chromium app takes up to half a second to build its text after the first look.
                    if ((tail.TimedOut || IsBarePane(tail)) && IsChromium(AutoPaste.Inspect(window).ClassName))
                    {
                        Stopwatch waking = Stopwatch.StartNew();
                        do
                        {
                            Thread.Sleep(100);
                            if (Volatile.Read(ref _takeId) != takeId) return;
                            tail = UiaPasswordCheck.TryReadTailBeforeCaret(window, focus, UiaPasswordCheck.MaxTailChars, 180, false, true);
                        }
                        while ((tail.TimedOut || IsBarePane(tail)) && waking.ElapsedMilliseconds < 900);
                    }
                    if (Volatile.Read(ref _takeId) != takeId) return;
                    if (tail.IsPassword)
                    {
                        Post(delegate
                        {
                            if (takeId == _takeId && !_stopping && !_liveCaretContextLocked)
                            {
                                _takeTextBeforeCaret = null;
                                _takeContextTerms = null;
                            }
                        });
                        return;
                    }
                    if (dueCorrection != null && CorrectionPolls.IsUsable(tail, dueCorrection.EditorRuntimeId))
                        Post(delegate { OnCorrectionTailRead(dueCorrection, tail); });
                    string title = UiaPasswordCheck.GetWindowTitleSafe(window);
                    if (Volatile.Read(ref _takeId) != takeId) return;
                    // The tail text may be used (caret formatting or context
                    // vocabulary) only when it is supported, non-password and
                    // identity-verified for the captured focus element.
                    bool tailUsable = tail.Supported && !tail.IsPassword && tail.IdentityVerified;
                    string textBeforeCaret = caretAware && tailUsable && !tail.HasSelection
                        ? (LiveSeal.TrimBox(tail.TailText).Length == 0 ? "" : tail.TailText) : null;
                    string[] contextTerms = null;
                    string[] mergedVocabulary = globalSnapshot;
                    if (contextVocabulary)
                    {
                        ContextTermList extracted = ContextVocabularyExtractor.Extract(title,
                            tailUsable ? tail.TailText : null, 48);
                        contextTerms = extracted == null ? null : extracted.ToArray();
                        mergedVocabulary = MergeTakeVocabulary(contextTerms, globalSnapshot);
                    }
                    if (Volatile.Read(ref _takeId) != takeId) return;
                    // Publish the immutable snapshot atomically on the UI thread;
                    // the pool worker never writes the shared take fields. Once live typing
                    // has begun the context stays what that text was formatted with.
                    string editorRuntimeId = tailUsable ? tail.ElementRuntimeId : null;
                    Post(delegate
                    {
                        if (takeId == _takeId) _takeEditorRuntimeId = editorRuntimeId;
                        if (takeId == _takeId && !_stopping && !_liveCaretContextLocked)
                        {
                            // Returning to the target may have read the caret already.
                            if (_takeTextBeforeCaret == null) _takeTextBeforeCaret = textBeforeCaret;
                            _takeContextTerms = contextTerms;
                            _takeVocabulary = mergedVocabulary;
                        }
                        if (takeId == _takeId && tailUsable && _liveTargetAsleep) WakeLiveTarget(takeId);
                    });
                }
                catch (Exception) { }
            });
        }

        // Caret formatting for the authoritative final text (Astra Q10): applied only when
        // caret-aware insertion is on, a verified caret tail was captured this take, the
        // take is not verbatim, the text is not a bare line-break command, and delivery
        // still targets the original window (no switch away). Live typing formats everything
        // it types through the same helper so prefix and final stay aligned.
        private string FormatDeliveryTextForCaret(string text, bool hasLineBreakCommand)
        {
            if (String.IsNullOrEmpty(text) || String.IsNullOrWhiteSpace(text)) return text;
            if (_settings == null || (!_settings.CaretAwareInsertion && !LiveTakeSealed)) return text;
            if (_takeTextBeforeCaret == null) return text;
            TakeTarget origin = _takeTarget;
            // Text typed live is already in the document with this formatting, so the final text
            // must keep it wherever the focus is now, or the two would no longer line up.
            bool typedWithContext = _liveCaretContextLocked && HasLiveTypedText();
            if (!typedWithContext && origin != null && origin.Window != IntPtr.Zero)
            {
                IntPtr foreground = AutoPaste.CaptureTarget().WindowHandle;
                if (foreground != origin.Window)
                {
                    _takeTextBeforeCaret = null;
                    return text;
                }
                if (origin.Focus != IntPtr.Zero)
                {
                    IntPtr focus = AutoPaste.FocusOf(foreground);
                    if (focus != IntPtr.Zero && focus != origin.Focus)
                    {
                        _takeTextBeforeCaret = null;
                        return text;
                    }
                }
            }
            return FormatTextForTakeCaret(text);
        }

        private string FormatTextForTakeCaret(string text)
        {
            if (String.IsNullOrWhiteSpace(text) || _settings == null || _takeTextBeforeCaret == null) return text;
            string before = _takeTextBeforeCaret + (_liveOnNewLine ? "\n" : ""), stop = HeldStop(before, text);
            before += stop;
            if (!_settings.CaretAwareInsertion || IsVerbatimTake())
            {
                // Words after an edit never run into the word before them.
                return stop + (LiveTakeSealed && before.Length > 0 && !Char.IsWhiteSpace(before[before.Length - 1])
                    && !Char.IsWhiteSpace(text[0]) && !UnicodeTextInjector.AttachesLeftForTyping(text[0]) ? " " + text : text);
            }
            return stop + CaretInsertionFormatter.FormatForCaret(text, before, false, _textRules, LiveCutInSentence);
        }

        // Stop pressed on a local take (or a take that moved to the local engine).
        private void FinishLocalTake(float[] pcm)
        {
            int id = _takeId;
            _stopping = true;
            string frozenCommitted;
            string frozenTentative;
            StopLocalLivePreviewForFinal(out frozenCommitted, out frozenTentative);
            _mic.Stop();
            SealTakeBackup(id);
            _takeAudio.End();
            StopTakeClock();
            _overlay.FreezeLiveCaptionForFinal(frozenCommitted, frozenTentative);
            if (_overlayFailed) return;
            _log.Info("Take " + id + " stopped (local engine).");
            if (pcm != null)
            {
                // Explicit float32 caller (rescue paths/tests): keep the float32 final.
                StartLocalTranscription(id, pcm);
                return;
            }
            // Normal path: one isolated Int16 snapshot (half the bytes of float32, no
            // conversion in the tray) that later Discard/Begin calls cannot mutate.
            short[] pcm16 = _takeAudio.SnapshotInt16();
            StartLocalTranscriptionInt16(id, pcm16);
        }

        // Evidence-based recovery for long streaming finals: a healthy >15 s stream costs
        // 0 ms extra, but a null/failed/empty, truncated or suspect result, or output far
        // sparser than the voiced duration, falls back to the authoritative offline decode.
        internal static bool ShouldRecoverLongStreamFinal(LocalOutcome streamed, int sampleCount, int speechFrames)
        {
            if (streamed == null || !streamed.Ok || String.IsNullOrWhiteSpace(streamed.Text)) return true;
            if (streamed.Truncated || streamed.Suspect) return true;
            // Quiet dictation: activity measured zero speech frames, so word-rate
            // sparsity is expected and must not trigger a redundant offline decode.
            if (speechFrames == 0) return false;
            // speechFrames < 0 means evidence is unavailable (explicit float[]
            // rescue PCM without TakeAudioBuffer activity): fall back to duration.
            double voicedSec = speechFrames > 0 ? speechFrames * 0.02 : (sampleCount / (double)TranscribeRequest.SampleRate);
            if (voicedSec >= 6.0 && UsageStats.CountWords(streamed.Text) / voicedSec < 0.45) return true;
            return false;
        }

        // Dynamic speculative-adoption deadline: scale from the last decode when known,
        // otherwise gently from the take length (~50 ms/s over a 1000 ms floor), clamped
        // to [1500, 4500] ms so a stuck speculative decode never stalls key-up.
        internal static int ComputeSpeculativeAdoptWaitMs(int sampleCount, double lastDecodeMs)
        {
            int estimatedMs;
            if (lastDecodeMs > 0) estimatedMs = (int)Math.Ceiling(lastDecodeMs * 3.0);
            else
            {
                double seconds = sampleCount > 0 ? sampleCount / (double)TranscribeRequest.SampleRate : 0;
                estimatedMs = (int)Math.Ceiling(1000.0 + seconds * 50.0);
            }
            return Math.Max(1500, Math.Min(4500, estimatedMs));
        }

        // HasSound over Int16 samples in 100 ms windows, mirroring
        // TranscriberPolicy.HasSound(float[]) without a float32 copy.
        internal static bool HasSoundInt16(short[] pcm16)
        {
            return HasSoundInt16Range(pcm16, 0, pcm16 == null ? 0 : pcm16.Length);
        }

        private static bool HasSoundInt16Range(short[] pcm16, int offset, int count)
        {
            if (pcm16 == null || count <= 0 || offset < 0 || offset >= pcm16.Length) return false;
            const int window = 1600;
            int end = Math.Min(pcm16.Length, offset + count);
            for (int start = offset; start < end; start += window)
            {
                int windowEnd = Math.Min(end, start + window);
                double sum = 0;
                for (int i = start; i < windowEnd; i++)
                {
                    double value = pcm16[i] / 32768.0;
                    sum += value * value;
                }
                if (windowEnd > start && Math.Sqrt(sum / (windowEnd - start)) >= TranscriberPolicy.SoundThresholdRms) return true;
            }
            return false;
        }

        private static LocalOutcome TranscribeSafe(LocalTranscriber local, float[] pcm, string[] vocabulary)
        {
            try { return local.Transcribe(pcm, vocabulary); }
            catch (Exception error)
            {
                LocalOutcome outcome = new LocalOutcome();
                outcome.Error = AsrError.RunFailed;
                outcome.Message = error.GetType().Name;
                return outcome;
            }
        }

        private static LocalOutcome TranscribeSafeInt16(LocalTranscriber local, short[] pcm16, int offset, int count, string[] vocabulary)
        {
            try { return local.TranscribeInt16(pcm16, offset, count, vocabulary); }
            catch (Exception error)
            {
                LocalOutcome outcome = new LocalOutcome();
                outcome.Error = AsrError.RunFailed;
                outcome.Message = error.GetType().Name;
                return outcome;
            }
        }

        private static LocalOutcome CancelledOutcome()
        {
            LocalOutcome outcome = new LocalOutcome();
            outcome.Error = AsrError.Cancelled;
            outcome.Message = "Cancelled.";
            return outcome;
        }

        private static LocalOutcome TranscribeSafeInt16Segments(LocalTranscriber local, Int16SegmentWriter segments, int sampleCount, string[] vocabulary, AsrStyle? styleOverride = null)
        {
            try { return local.TranscribeInt16(segments, sampleCount, vocabulary, styleOverride: styleOverride); }
            catch (Exception error)
            {
                LocalOutcome outcome = new LocalOutcome();
                outcome.Error = AsrError.RunFailed;
                outcome.Message = error.GetType().Name;
                return outcome;
            }
        }

        // Authoritative final on a pool thread: short streaming takes (<= 15 s) prefer a full
        // offline Transcribe (bidirectional context + vocabulary) after StreamReset; long
        // takes keep the fast StreamFinalize (already RepetitionGuard-checked) and only fall
        // back to a full decode on stream failure or suspiciously sparse streaming output.
        // The take id and stream state are captured immutably on the UI thread (never read
        // mutable _liveStreamState here), and every stream/transcribe call is preceded by a
        // superseded-take check that returns a Cancelled outcome immediately.
        private LocalOutcome RunAuthoritativeFinalCore(int id, LiveStreamTakeState capturedStream, float[] pcm, short[] pcm16, string[] vocabulary, LocalTranscriber local, int speechFrames)
        {
            int totalSamples = pcm16 != null ? pcm16.Length : (pcm == null ? 0 : pcm.Length);
            if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
            if (local == null) return CancelledOutcome();
            if (capturedStream != null)
            {
                if (totalSamples <= 15 * TranscribeRequest.SampleRate)
                {
                    if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
                    try { local.StreamReset(); }
                    catch (Exception) { }
                    if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
                    return pcm16 != null
                        ? TranscribeSafeInt16(local, pcm16, 0, pcm16.Length, vocabulary)
                        : TranscribeSafe(local, pcm, vocabulary);
                }
                if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
                LocalOutcome streamed = pcm16 != null
                    ? FinishStreamingTakeInt16(id, capturedStream, pcm16, local)
                    : FinishStreamingTake(id, capturedStream, pcm, local);
                if (streamed != null && streamed.Error == AsrError.Cancelled) return streamed;
                if (streamed != null && !ShouldRecoverLongStreamFinal(streamed, totalSamples, speechFrames)) return streamed;
                if (streamed != null) _log.Info("Long streaming final triggered offline recovery.");
                if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
                try { local.StreamReset(); }
                catch (Exception) { }
                if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
                return pcm16 != null
                    ? TranscribeSafeInt16(local, pcm16, 0, pcm16.Length, vocabulary)
                    : TranscribeSafe(local, pcm, vocabulary);
            }
            if (id != Volatile.Read(ref _takeId)) return CancelledOutcome();
            return pcm16 != null
                ? TranscribeSafeInt16(local, pcm16, 0, pcm16.Length, vocabulary)
                : TranscribeSafe(local, pcm, vocabulary);
        }

        // All AsrClient work happens on a pool thread; the result is posted back to the UI thread.
        private void StartLocalTranscription(int id, float[] pcm)
        {
            StartLocalTranscriptionCore(id, pcm, null);
        }

        private void StartLocalTranscriptionInt16(int id, short[] pcm16)
        {
            StartLocalTranscriptionCore(id, null, pcm16);
        }

        private void StartLocalTranscriptionCore(int id, float[] pcm, short[] pcm16)
        {
            int totalSamples = pcm16 != null ? pcm16.Length : (pcm == null ? 0 : pcm.Length);
            if (totalSamples <= 0)
            {
                FailLocalTake(id, _takeAudio != null && _takeAudio.IsAvailable ? "No audio was captured" : "Microphone capture unavailable");
                return;
            }
            bool hasSound = pcm16 != null ? HasSoundInt16(pcm16) : TranscriberPolicy.HasSound(pcm);
            if (!hasSound) { FailLocalTake(id, "No speech heard"); return; }
            // Immutable per-take snapshots captured here on the UI thread, before any
            // ThreadPool work is queued: pool workers must never read the mutable
            // _liveStreamState field. speechFrames is the buffer activity count
            // (>= 0) when it matches this take's audio, else -1 (evidence
            // unavailable, e.g. explicit float[] rescue PCM with no buffer activity).
            LiveStreamTakeState capturedStream = null;
            if (_liveStreamState != null && _liveStreamState.TakeId == id && _liveStreamingBegun && !_liveStreamingFailed)
                capturedStream = _liveStreamState;
            int speechFrames = -1;
            try
            {
                if (_takeAudio != null)
                {
                    TakeActivitySnapshot activity = _takeAudio.GetActivitySnapshot();
                    if (activity != null && activity.TotalSamples == totalSamples) speechFrames = activity.SpeechFrames;
                }
            }
            catch (Exception) { speechFrames = -1; }
            // Speculative pause pre-finalization, atomically taken: reuse a finished decode
            // (0 ms at key-up) or adopt a still-running one on a pool thread when only silence
            // followed it. Anything else is cancelled so the authoritative decode runs at once.
            SpeculativeFinalRun run = TakeSpeculativeFinalRun();
            bool eligible = pcm16 != null
                ? IsSpeculativeRunEligibleInt16(run, id, pcm16)
                : IsSpeculativeRunEligible(run, id, pcm);
            ConfigureLocal();
            LocalTranscriber local = EnsureLocal();
            string[] vocabulary = TakeVocabularyTerms();
            if (eligible && run.Completed)
            {
                LocalOutcome adopted;
                if (TryAdoptSpeculativeFinal(run, out adopted))
                {
                    _log.Info("Take " + id + " reuses the speculative pause decode (0 ms at key-up).");
                    OnLocalResult(id, adopted);
                    return;
                }
                // Completed but failed/cancelled: fall through to the authoritative final below.
            }
            else if (eligible)
            {
                double lastDecodeMs = _liveLastDecodeMs;
                if (lastDecodeMs <= 0 && _liveRunCount > 0 && _liveRunMsTotal > 0)
                    lastDecodeMs = _liveRunMsTotal / _liveRunCount;
                int adoptWaitMs = ComputeSpeculativeAdoptWaitMs(totalSamples, lastDecodeMs);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    LocalOutcome outcome = null;
                    bool signalled = run.Done.Wait(adoptWaitMs);
                    if (!signalled)
                    {
                        run.Cancelled = true;
                        try { local.Cancel(); }
                        catch (Exception) { }
                    }
                    else if (TryAdoptSpeculativeFinal(run, out outcome))
                    {
                        Post(delegate { OnLocalResult(id, outcome); });
                        return;
                    }
                    outcome = RunAuthoritativeFinalCore(id, capturedStream, pcm, pcm16, vocabulary, local, speechFrames);
                    Post(delegate { OnLocalResult(id, outcome); });
                });
                return;
            }
            else if (run != null)
            {
                run.Cancelled = true;
                if (!run.Completed)
                {
                    try { local.Cancel(); }
                    catch (Exception) { }
                }
            }
            // Background chunk cache (long rolling takes): sealed chunks tile contiguously
            // from 0, so only the tail after the last sealed core is decoded here and the
            // texts join with the same TextJoin seam join as the worker's chunked decode.
            // Any gap, suspect/truncated entry or tail failure falls back to a full decode.
            List<CachedChunkEntry> cachedChunks = SnapshotCachedChunks(id);
            AsrStyle chunkStyle = StreamStyleForTake();
            string plannedModelId;
            string plannedBackend;
            GetPlannedModelBackend(local, out plannedModelId, out plannedBackend);
            int cachedEnd = ValidatedCachedChunkEnd(cachedChunks, id, chunkStyle, plannedModelId, plannedBackend);
            if (cachedEnd >= 0 && totalSamples > cachedEnd)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    LocalOutcome outcome = pcm16 != null
                        ? TryTranscribeWithCachedChunksInt16(id, pcm16, cachedChunks, local, vocabulary, chunkStyle)
                        : TryTranscribeWithCachedChunks(id, pcm, cachedChunks, local, vocabulary, chunkStyle);
                    if (outcome == null) outcome = RunAuthoritativeFinalCore(id, capturedStream, pcm, pcm16, vocabulary, local, speechFrames);
                    Post(delegate { OnLocalResult(id, outcome); });
                });
                return;
            }
            if (totalSamples > 120 * TranscribeRequest.SampleRate && _tray != null) _tray.SetState(false, "Murmur - Transcribing locally...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                LocalOutcome outcome = RunAuthoritativeFinalCore(id, capturedStream, pcm, pcm16, vocabulary, local, speechFrames);
                Post(delegate { OnLocalResult(id, outcome); });
            });
        }

        private void OnLocalResult(int id, LocalOutcome outcome)
        {
            // Never log transcript text.
            _log.Info("Local take " + id + ": " + outcome.Error + " model=" + outcome.ModelId + " backend=" + outcome.Backend
                + " load=" + Math.Round(outcome.LoadMs) + " ms run=" + Math.Round(outcome.RunMs) + " ms audio=" + Math.Round(outcome.AudioSeconds, 1) + " s"
                + (outcome.Suspect ? " (repetition guard)" : "") + (outcome.Truncated ? " (truncated)" : "") + (outcome.RetriedOnCpu ? " (retried on CPU)" : "")
                + (outcome.Ok ? "" : " - " + outcome.Message));
            if (id != _takeId || !_takeLocal) return; // cancelled or superseded
            if ((outcome.Suspect || outcome.Truncated) && _backups != null) _backups.MarkUncertain(id);
            if (outcome.Truncated) _resultNote = (_resultNote ?? "") + " · partial (audio loop trimmed)";
            if (outcome.Ok && !String.IsNullOrWhiteSpace(outcome.Text)) { DeliverTake(id, outcome.Text); return; }
            if (outcome.Error == AsrError.Cancelled) return;
            _lastAsrError = outcome.Error;
            FailLocalTake(id, outcome.Ok ? "No speech heard" : "Local transcription failed: " + Shorten(outcome.Message));
        }

        private void FailLocalTake(int id, string message)
        {
            _log.Info("Take " + id + " failed (local engine): " + message);
            if (id != _takeId) return;
            _lastResultNotice = message;
            EndTakeUi(false);
            bool recorded = CompleteTakeBackupDelivery(id, false);
            _takeAudio.KeepForRescue(id);
            if (_takeAudio.HasRescueAudio) _rescueExpiresUtc = DateTime.UtcNow + TakeAudioBuffer.DefaultRescueRetention;
            _overlay.ShowResult(false, message);
            // With a recording and audio in it, "Retry last take" appears in the menu (OnBackupSettled).
            if (message != "No speech heard") NotifyUnlessOnPill("Dictation failed", TrayNotices.TakeFailed(message, recorded && _takeAudio.HasRescueAudio));
            UnloadIfOnDemand();
            ScheduleIdleCheck();
        }

        // Claude never reached "listening" and the user stopped. Rescue what Murmur recorded.
        private bool RescueBeforeClaudeListened(EngineState state)
        {
            string why;
            if (!LocalAllowed || !EnsureLocal().IsReady(out why)) return false;
            float[] pcm = _takeAudio.SnapshotFloat32();
            if (pcm == null || pcm.Length == 0) return false;
            if (!TranscriberPolicy.ShouldRescue(true, true, false, pcm.Length / (double)TranscribeRequest.SampleRate, TranscriberPolicy.HasSound(pcm))) return false;
            int id = _takeId;
            if (_engine != null) _engine.CancelTake(id);
            string reason = state == EngineState.Starting ? "Claude was still starting" : "Claude engine did not start";
            if (state != EngineState.Starting) _claudeHealth.Suspect(reason, DateTime.UtcNow);
            _takeLocal = true;
            _takeRescued = true;
            _rescueReason = reason;
            _log.Info("Take " + id + " moves to the local engine: " + reason + ".");
            FinishLocalTake(pcm);
            return true;
        }

        // Auto fallback for a Claude take that failed or came back empty. While the user is
        // still speaking the take simply continues on the local engine; after the stop, the
        // retained audio (TryGetRescueAudio) is transcribed locally.
        private bool RescueAfterClaude(int id, string reason, bool claudeFailed)
        {
            string why;
            if (!LocalAllowed || !EnsureLocal().IsReady(out why)) return false;
            if (claudeFailed) _claudeHealth.Suspect(reason, DateTime.UtcNow);
            _rescueReason = reason;
            if (!_stopping)
            {
                _takeLocal = true;
                _takeRescued = true;
                _takeRecording = true;
                if (_takeCaptureStarted) ShowRecordingPill();
                else _overlay.ShowMode(OverlayMode.Starting, "");
                LocalTranscriber local = EnsureLocal();
                ConfigureLocal();
                local.Prewarm();
                if (_tray != null) _tray.SetState(true, "Murmur - Listening (local engine)");
                _log.Info("Take " + id + " continues on the local engine: " + reason + ".");
                return true;
            }
            _takeAudio.KeepForRescue(id);
            if (!_takeAudio.HasRescueAudio) return false;
            float[] pcm = _takeAudio.SnapshotFloat32();
            if (pcm == null || pcm.Length == 0) return false;
            if (!TranscriberPolicy.ShouldRescue(true, true, false, pcm.Length / (double)TranscribeRequest.SampleRate, TranscriberPolicy.HasSound(pcm))) return false;
            _takeLocal = true;
            _takeRescued = true;
            _overlay.ShowMode(OverlayMode.Working, "");
            _log.Info("Take " + id + " rescued on the local engine: " + reason + ".");
            StartLocalTranscription(id, pcm);
            return true;
        }

        private void NoteRescue()
        {
            _log.Info("Transcribed locally" + (_rescueReason == null ? "." : " (Claude: " + _rescueReason + ")."));
            if (_rescueNoticeShown || _tray == null) return;
            _rescueNoticeShown = true;
            _tray.Notify("Transcribed locally", "Claude was unavailable" + (_rescueReason == null ? "" : " (" + Shorten(_rescueReason) + ")")
                + ", so Murmur used the local engine. Change this in Settings > Engine.");
        }

        private static string Shorten(string text)
        {
            string flat = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return flat.Length <= 120 ? flat : flat.Substring(0, 119) + "…";
        }

        private static string StatusText(EngineState state)
        {
            switch (state)
            {
                case EngineState.Ready: return "Ready";
                case EngineState.Starting: return "Starting Claude...";
                case EngineState.Recording: return "Listening";
                case EngineState.Finalizing: return "Transcribing...";
                case EngineState.Faulted: return "Needs attention";
                default: return "Sleeping (starts on shortcut)";
            }
        }

        // ---- Meetings (Phase 7: local dual-track recording) ----

        private bool IsMeetingRecording { get { return _meeting != null && _meeting.State == MeetingSessionState.Recording; } }
        private bool IsMeetingFinishing { get { return _meeting != null && _meeting.State == MeetingSessionState.Finishing; } }
        private bool IsMeetingActive { get { return IsMeetingRecording || IsMeetingFinishing; } }

        private void StartMeetingMaintenance()
        {
            string meetingsDir = MeetingPaths.ResolveDirectory(_settings.MeetingsDirectory);
            if (!Directory.Exists(meetingsDir)) return;
            int retentionDays = _settings.MeetingAudioRetentionDays;
            bool echoDedup = _settings.MeetingEchoDedup;
            AppSettings settingsSnapshot = _settings;
            string textRulesPath = _textRulesPath;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    DiarizationRewrite.RecoverPending(meetingsDir, _log.Info);
                    List<string> pending = MeetingRecovery.ScanInterrupted(meetingsDir);
                    if (pending.Count > 0 && !_disposed)
                    {
                        TextRules rules;
                        if (TextRulesReader.Read(textRulesPath, _log, out rules) == TextRulesReadStatus.Busy || rules == null)
                            rules = new TextRules();
                        TextPipeline safe = MeetingTextRules.CreateSafePipeline(rules, settingsSnapshot.PunctuationMode);
                        Func<string, string> postProcess = delegate(string raw)
                        {
                            try { return safe.Apply(raw); }
                            catch (Exception) { return raw; }
                        };
                        List<string> terms = new List<string>();
                        if (rules.Vocabulary != null)
                            foreach (VocabularyRule r in rules.Vocabulary)
                                if (r != null && r.Enabled && !String.IsNullOrWhiteSpace(r.Term) && terms.Count < 1024) terms.Add(r.Term.Trim());
                        string[] vocabSnapshot = terms.ToArray();

                        LocalTranscriber local;
                        lock (_localLock)
                        {
                            if (_local == null)
                            {
                                _local = new LocalTranscriber(HardwareFacts);
                                _local.Diagnostic += delegate(string line) { _log.Info(line); };
                            }
                            local = _local;
                        }
                        local.Configure(BuildLocalConfig(settingsSnapshot, rules));
                        // These launch-time settings may already be stale; make the next UI use
                        // re-apply the current ones instead of trusting this configuration.
                        lock (_localLock) _localConfigured = false;
                        LocalMeetingTranscriber adapter = new LocalMeetingTranscriber(local, null);

                        int recovered = 0;
                        for (int i = 0; i < pending.Count && !_disposed; i++)
                        {
                            try
                            {
                                if (MeetingRecovery.RecoverMeeting(pending[i], adapter, postProcess, delegate { return vocabSnapshot; }, echoDedup, delegate(string line) { _log.Info(line); }) != null)
                                    recovered++;
                            }
                            catch (Exception ex)
                            {
                                _log.Info("Meeting recovery failed for " + Path.GetFileName(pending[i]) + ": " + ex.GetType().Name);
                            }
                        }
                        if (recovered > 0)
                        {
                            int count = recovered;
                            Post(delegate
                            {
                                if (_tray != null)
                                    _tray.Notify("Meeting recovered", "Recovered " + count + (count == 1 ? " interrupted meeting." : " interrupted meetings."));
                            });
                        }
                    }
                }
                catch (Exception error) { _log.Error("Meeting recovery scan failed.", error); }

                if (retentionDays > 0 && !_disposed)
                {
                    try { MeetingRetention.Apply(meetingsDir, retentionDays, DateTime.UtcNow, null, delegate(string line) { _log.Info(line); }); }
                    catch (Exception error) { _log.Error("Meeting retention check failed.", error); }
                }
            });
        }

        private Func<string, string> CreateMeetingPostProcessor()
        {
            TextPipeline safe = MeetingTextRules.CreateSafePipeline(_textRules, _settings.PunctuationMode);
            return delegate(string raw)
            {
                try { return safe.Apply(raw); }
                catch (Exception) { return raw; }
            };
        }

        private void ToggleMeeting()
        {
            if (_disposed) return;
            if (IsMeetingRecording) { StopMeeting(); return; }
            if (IsMeetingFinishing)
            {
                if (_tray != null) _tray.Notify("Finishing meeting transcript", "Wait for the previous meeting to finish saving before starting another.");
                return;
            }
            StartMeeting();
        }

        private void StartMeeting()
        {
            if (IsMeetingActive) return; // a prompt click and the shortcut can both ask for one
            if (RefusedForUpdate()) return;
            if (_takeId != 0)
            {
                if (_tray != null) _tray.Notify("Dictation in progress", "Finish dictation before starting a meeting recording.");
                return;
            }
            if (_dialogPausesShortcuts)
            {
                if (_tray != null) _tray.Notify("Teach a word is open", "Close it before starting a meeting recording.");
                return;
            }
            ClearQueuedStart();
            LocalTranscriber local = EnsureLocal();
            ConfigureLocal();
            string whyNotReady;
            if (!local.IsReady(out whyNotReady))
            {
                string message = "Meetings require a local speech model (" + (whyNotReady ?? "open Settings > Models") + ").";
                _log.Info("Meeting start blocked: " + message);
                if (!_overlayFailed) _overlay.ShowMode(OverlayMode.Error, "Meetings need a local model - see Settings > Models");
                NotifyUnlessOnPill("Local model required", message);
                return;
            }
            if (!_settings.MeetingConsentAcknowledged)
            {
                bool agreed = StartupFailure.Ask(
                    "Recording others may require their consent.\r\n\r\n" +
                    "Murmur records your microphone and system audio locally on this PC and never uploads it. " +
                    "Make sure everyone on the call knows if local law or policy requires it.\r\n\r\n" +
                    "Start recording this meeting?",
                    "Start recording",
                    "Cancel");
                if (!agreed) return;
                _settings.MeetingConsentAcknowledged = true;
                Save();
            }

            try { ReloadTextRules(false); }
            catch (Exception error) { LogTextRulesError("Could not check word rules", error); }

            MeetingOptions options = new MeetingOptions();
            options.MeetingsDirectory = _settings.MeetingsDirectory;
            options.RetentionDays = _settings.MeetingAudioRetentionDays;
            options.EchoDedup = _settings.MeetingEchoDedup;
            options.PostProcessText = CreateMeetingPostProcessor();
            string[] vocab = VocabularyTerms();
            options.VocabularyProvider = delegate { return vocab; };
            if (!ConfigureMeetingCapture(options)) return;

            MeetingDiarization.Configure(options, _settings, local, delegate(string line) { _log.Info(line); });
            MeetingSession session = new MeetingSession(options, new LocalMeetingTranscriber(local, null, options.LabelSpeakers != null));
            session.Diagnostic += delegate(string line) { _log.Info(line); };
            session.LevelsUpdated += delegate(float you, float them) { if (!_overlayFailed) _overlay.PushMeetingLevels(you, them); };
            session.Warning += delegate(string warning)
            {
                Post(delegate
                {
                    if (_meeting != session) return;
                    if (warning == MeetingSession.AudioNotSavedWarning && AlertOnPill(PillAlert.MeetingAudioNotSaved)) return;
                    _meetingWarning = warning;
                    _meetingWarningUntilUtc = DateTime.UtcNow.AddSeconds(6);
                    if (!_overlayFailed) _overlay.UpdateMeetingCaption(warning);
                    if (_tray != null) _tray.Notify("Meeting audio notice", warning);
                });
            };
            session.OtherSideSilent += delegate { Post(delegate { OnOtherSideSilent(session); }); };
            session.Finishing += delegate(int remaining)
            {
                Post(delegate
                {
                    if (_meeting != session) return;
                    StopMeetingUiTimer();
                    if (!_overlayFailed) _overlay.ShowMode(OverlayMode.Hidden, "");
                    if (_tray != null) _tray.SetState(false, "Murmur - Finishing meeting transcript...");
                });
            };
            session.Finished += delegate(MeetingManifest finishedManifest, string folder)
            {
                Post(delegate
                {
                    if (_meeting == session) _meeting = null;
                    StopMeetingUiTimer();
                    if (_tray != null && _takeId == 0)
                    {
                        EngineState st = CurrentEngineState();
                        _tray.SetState(st == EngineState.Recording, "Murmur - " + StatusText(st));
                    }
                    if (_tray == null) return;
                    string name = Path.GetFileName(folder);
                    if (session.ExportFailed)
                        _tray.Notify("Meeting transcript not finished", "The recording is in " + name + ". Murmur tries to finish the transcript when it next starts.");
                    else if (session.NotTranscribedMs > 0)
                        _tray.Notify("Meeting saved, parts are missing", "About " + (session.NotTranscribedMs + 999) / 1000 + " s could not be transcribed. The transcript in " + name + " shows where.");
                    else
                        _tray.Notify("Meeting saved", "Saved transcript to " + name + ".");
                });
            };

            if (IsMeetingActive) // another one started while the consent dialog was open
            {
                session.Dispose();
                return;
            }
            try
            {
                _meeting = session;
                _meetingLabelsSpeakers = options.LabelSpeakers != null;
                _meetingWarning = null;
                _lastMeetingCaption = "00:00";
                _lastMeetingTooltip = "Murmur - Recording meeting (00:00)";
                session.Start();
                CancelExtraTranscriptions();
                if (!_overlayFailed) _overlay.ShowMode(OverlayMode.Meeting, "00:00");
                if (_tray != null) _tray.SetState(true, _lastMeetingTooltip);
                StartMeetingUiTimer();
                CloseMeetingPrompt();
            }
            catch (Exception error)
            {
                _meeting = null;
                session.Dispose();
                _log.Error("Could not start meeting recording.", error);
                if (!_overlayFailed) _overlay.ShowMode(OverlayMode.Error, "Could not start meeting recording");
                NotifyUnlessOnPill("Meeting recording failed", error.Message);
            }
        }

        // ---- Meeting detection: asks "Record this meeting?", never records by itself ----

        private void ApplyMeetingDetection()
        {
            if (_disposed) return;
            if (!_settings.MeetingDetection)
            {
                if (_meetingDetector != null) { _meetingDetector.Dispose(); _meetingDetector = null; }
                CloseMeetingPrompt();
                return;
            }
            if (_meetingDetector != null) return; // app choices are read live
            MeetingDetectorOptions options = new MeetingDetectorOptions();
            options.AppAllowed = delegate(string key) { AppSettings live = _settings; return live.MeetingDetection && MeetingApps.IsAppOn(live.MeetingDetectionOffApps, key); };
            options.IsBusy = delegate { return Volatile.Read(ref _takeId) != 0 || Volatile.Read(ref _meeting) != null; };
            _meetingDetector = new MeetingDetector(options);
            _meetingDetector.Diagnostic += delegate(string line) { _log.Info(line); };
            _meetingDetector.PromptRequested += delegate(MeetingMatch match) { Post(delegate { ShowMeetingPrompt(match); }); };
            try { _meetingDetector.Start(); }
            catch (Exception error)
            {
                _log.Error("Meeting detection could not start.", error);
                _meetingDetector.Dispose();
                _meetingDetector = null;
            }
        }

        private void ShowMeetingPrompt(MeetingMatch match)
        {
            if (_disposed || _meetingDetector == null || !_settings.MeetingDetection) return;
            if (_takeId != 0 || _meeting != null) return;
            if (!MeetingApps.IsAppOn(_settings.MeetingDetectionOffApps, match.App.Key)) return;
            CloseMeetingPrompt();
            MeetingPromptWindow prompt = new MeetingPromptWindow(match);
            prompt.Chosen += delegate(MeetingPromptChoice choice) { OnMeetingPromptChoice(prompt, match, choice); };
            prompt.FormClosed += delegate { if (_meetingPrompt == prompt) _meetingPrompt = null; };
            _meetingPrompt = prompt;
            try { prompt.ShowNearTray(); }
            catch (Exception error)
            {
                _log.Error("Meeting prompt could not be shown.", error);
                CloseMeetingPrompt();
            }
        }

        private void OnMeetingPromptChoice(MeetingPromptWindow prompt, MeetingMatch match, MeetingPromptChoice choice)
        {
            _log.Info("Meeting prompt for " + match.App.Key + ": " + choice + ".");
            if (choice == MeetingPromptChoice.Record)
            {
                // The normal flow: local-model check and the one-time consent dialog still apply.
                if (!IsMeetingActive) Post(StartMeeting);
            }
            else if (choice == MeetingPromptChoice.Never)
            {
                _settings.MeetingDetectionOffApps = MeetingApps.WithApp(_settings.MeetingDetectionOffApps, match.App.Key, false);
                Save();
                if (_tray != null) _tray.Notify("Meeting prompts", "Murmur won't ask about " + match.App.ShortName + " again. Change this in Settings > Meetings.");
            }
        }

        private void CloseMeetingPrompt()
        {
            MeetingPromptWindow prompt = _meetingPrompt;
            _meetingPrompt = null;
            if (prompt == null) return;
            try { prompt.Dismiss(); prompt.Dispose(); } catch (Exception) { }
        }

        private void StopMeeting()
        {
            MeetingSession session = _meeting;
            if (session == null || session.State != MeetingSessionState.Recording) return;
            StopMeetingUiTimer();
            if (!_overlayFailed) _overlay.ShowMode(OverlayMode.Hidden, "");
            if (_tray != null) _tray.SetState(false, "Murmur - Finishing meeting transcript...");
            session.StopAsync();
        }

        private void StartMeetingUiTimer()
        {
            StopMeetingUiTimer();
            _meetingUiTimer = new System.Windows.Forms.Timer();
            _meetingUiTimer.Interval = 500;
            _meetingUiTimer.Tick += delegate { UpdateMeetingUi(); };
            _meetingUiTimer.Start();
        }

        private void StopMeetingUiTimer()
        {
            if (_meetingUiTimer != null)
            {
                _meetingUiTimer.Stop();
                _meetingUiTimer.Dispose();
                _meetingUiTimer = null;
            }
        }

        private void UpdateMeetingUi()
        {
            MeetingSession session = _meeting;
            if (session == null || session.State != MeetingSessionState.Recording) { StopMeetingUiTimer(); return; }
            string elapsed = FormatMeetingClock(session.Elapsed);
            bool showWarn = !String.IsNullOrEmpty(_meetingWarning) && DateTime.UtcNow < _meetingWarningUntilUtc;
            string caption = showWarn ? _meetingWarning : elapsed;
            if (!_overlayFailed && caption != _lastMeetingCaption)
            {
                _lastMeetingCaption = caption;
                _overlay.UpdateMeetingCaption(caption);
            }
            string tooltip = "Murmur - Recording meeting (" + elapsed + ")";
            if (_tray != null && tooltip != _lastMeetingTooltip)
            {
                _lastMeetingTooltip = tooltip;
                _tray.SetState(true, tooltip);
            }
        }

        private static string FormatMeetingClock(TimeSpan elapsed)
        {
            if (elapsed.TotalHours >= 1.0)
                return ((int)elapsed.TotalHours).ToString() + ":" + elapsed.Minutes.ToString("00") + ":" + elapsed.Seconds.ToString("00");
            return elapsed.Minutes.ToString("00") + ":" + elapsed.Seconds.ToString("00");
        }

        // ---- Crash-safe dictation backups (see TakeBackupLifecycle) ----

        private void OnBackupWarning(string message)
        {
            int take = Volatile.Read(ref _takeId);
            Post(delegate
            {
                if (_backupWarnedTake != take || take == 0) _log.Info("Dictation backup warning: " + message);
                _backupWarnedTake = take;
                if (_backupWarningShown || _tray == null) return;
                _backupWarningShown = true; // once per launch is enough to act on
                _tray.Notify("Dictation backup problem", message + " Your dictated words are not affected.");
            });
        }

        private void StartBackupMaintenance()
        {
            if (_backups == null) return;
            _backups.RecoverInterrupted(delegate(int count)
            {
                _log.Info("Recovered " + count + " interrupted recording(s).");
                Post(delegate
                {
                    if (_tray != null) _tray.Notify("Murmur", "Recovered " + count + " interrupted recording(s) — open Recover backups in the tray menu.");
                });
            });
            PruneBackups();
            _backupPruneTimer = new System.Windows.Forms.Timer();
            _backupPruneTimer.Interval = 6 * 60 * 60 * 1000;
            _backupPruneTimer.Tick += delegate { PruneBackups(); };
            _backupPruneTimer.Start();
        }

        private void PruneBackups()
        {
            if (_backups != null) _backups.Prune(_settings.TakeBackupRetentionDays);
        }

        private void BeginTakeBackup(int takeId)
        {
            if (_backups != null && _settings.TakeBackupPolicy != TakeBackupPolicy.Off) _backups.Begin(takeId);
        }

        private void SealTakeBackup(int takeId)
        {
            if (_backups != null) _backups.Seal(takeId);
        }

        // The explicit end of a take's delivery. deliveredCleanly: the whole text reached the
        // document or the clipboard; everything else keeps the recording for recovery.
        private bool CompleteTakeBackupDelivery(int takeId, bool deliveredCleanly)
        {
            return _backups != null && takeId != 0 && _backups.Complete(takeId, deliveredCleanly, _settings.TakeBackupPolicy);
        }

        // A paste or tail patch that was still waiting when something else took over never
        // reached the document.
        private void ResolveCancelledDelivery()
        {
            int takeId = _pendingDeliveryTakeId;
            if (takeId == 0) return;
            _pendingDeliveryTakeId = 0;
            CompleteTakeBackupDelivery(takeId, false);
        }

        private void OnBackupSettled(TakeBackupRecord record, bool clean)
        {
            if (!clean) _log.Info("Kept the recording of take " + record.TakeId + " for recovery.");
            Post(delegate { _lastFailedBackup = clean ? null : record; });
        }

        // ---- Extra work on the tray's one local engine: Teach a word and backup recovery ----

        private static LocalOutcome FailedOutcome(AsrError error, string message)
        {
            LocalOutcome outcome = new LocalOutcome();
            outcome.Error = error;
            outcome.Message = message;
            return outcome;
        }

        private bool DictationOrMeetingActive()
        {
            MeetingSession meeting = Volatile.Read(ref _meeting);
            return Volatile.Read(ref _takeId) != 0 || (meeting != null
                && (meeting.State == MeetingSessionState.Recording || meeting.State == MeetingSessionState.Finishing));
        }

        // Pool thread. Dictation and meetings always come first: extra work is refused while one
        // runs, and CancelExtraTranscriptions stops it when one starts. The counter is published
        // before the second check, so a take that starts in between sees one or the other.
        // Keep the original epoch through preparation, including opening a backup file.
        private LocalOutcome RunExtraTranscription(LocalTranscriber local, Func<long, LocalOutcome> run)
        {
            const string busy = "Murmur is busy with a dictation or meeting. Try again when it's done";
            long epoch = local.CurrentCancelEpoch;
            if (_disposed || DictationOrMeetingActive()) return FailedOutcome(AsrError.Cancelled, busy);
            Interlocked.Increment(ref _extraTranscriptions);
            try
            {
                if (DictationOrMeetingActive()) return FailedOutcome(AsrError.Cancelled, busy);
                return run(epoch);
            }
            catch (Exception error) { return FailedOutcome(AsrError.RunFailed, error.GetType().Name); }
            finally { Interlocked.Decrement(ref _extraTranscriptions); }
        }

        // Only right after _takeId or _meeting was set, before that take's own engine work.
        private void CancelExtraTranscriptions()
        {
            LocalTranscriber local = _local;
            if (local != null && Volatile.Read(ref _extraTranscriptions) > 0) local.Cancel();
        }

        // Pool thread; the engine was configured on the UI thread when the request was made.
        private LocalOutcome TranscribeBackupFile(TakeBackupRecord record)
        {
            LocalTranscriber local;
            lock (_localLock) local = _local;
            if (record == null || local == null) return FailedOutcome(AsrError.NotLoaded, "The offline engine isn't available");
            return RunExtraTranscription(local, delegate(long epoch)
            {
                BackupAudioReader audio = new BackupAudioReader(record.WavPath);
                if (audio.SampleCount <= 0) return FailedOutcome(AsrError.RunFailed, "The recording is empty or unreadable");
                LocalOutcome outcome = local.TranscribeInt16(audio.Emit, audio.SampleCount, VocabularyTerms(), epoch);
                return audio.Incomplete && outcome.Ok
                    ? FailedOutcome(AsrError.RunFailed, "Part of the recording could not be read") : outcome;
            });
        }

        // Word rules for recovered audio: the same replacements, vocabulary and punctuation as
        // dictation, but a spoken command in an old recording is never carried out.
        private string CleanRecoveredText(string raw)
        {
            TextRules rules;
            if (TextRulesReader.Read(_textRulesPath, _log, out rules) == TextRulesReadStatus.Busy || rules == null) rules = new TextRules();
            TextRules safe = MeetingTextRules.CreateSafeRules(rules);
            safe.RemoveFillers = rules.RemoveFillers;
            return NewTextPipeline(safe).Apply(raw);
        }

        private string PreviewDictatedText(string raw)
        {
            TextRules rules;
            if (TextRulesReader.Read(_textRulesPath, _log, out rules) == TextRulesReadStatus.Busy || rules == null) return raw;
            return NewTextPipeline(rules).Apply(raw);
        }

        private bool PrepareLocalForExtraWork(out LocalTranscriber local)
        {
            local = EnsureLocal();
            ConfigureLocal();
            string why;
            return local.IsReady(out why);
        }

        // ---- Tray-hosted dialogs: one at a time, reusing the tray's warm engine ----

        // One line, at most as long as a rule allows, never ending in half a surrogate pair.
        internal static string SanitizeTeachTerm(string term)
        {
            if (String.IsNullOrEmpty(term)) return "";
            StringBuilder text = new StringBuilder(term.Length);
            foreach (char c in term) text.Append(Char.IsControl(c) ? ' ' : c);
            string clean = text.ToString().Trim();
            if (clean.Length <= TextRules.MaxPhraseLength) return clean;
            int length = TextRules.MaxPhraseLength;
            if (Char.IsHighSurrogate(clean[length - 1])) length--;
            return clean.Substring(0, length).TrimEnd();
        }

        // initialTerm is the user's text: never logged.
        private void ShowTeachWordDialog(string initialTerm = null)
        {
            if (_disposed || ActivateTrayDialog()) return;
            if (DictationOrMeetingActive())
            {
                if (_tray != null) _tray.Notify("Teach a word", "Finish the current dictation or meeting first.");
                return;
            }
            ShowTrayDialog("Teach a word", true, delegate
            {
                LocalTranscriber local;
                Func<float[], LocalOutcome> transcribe = null;
                if (PrepareLocalForExtraWork(out local))
                {
                    transcribe = delegate(float[] pcm)
                    {
                        return RunExtraTranscription(local, delegate(long epoch) { return local.Transcribe(pcm, null, epoch); });
                    };
                    ThreadPool.QueueUserWorkItem(delegate { try { local.Prewarm(); } catch (Exception) { } });
                }
                return new Murmur.App.Settings.TeachWordDialog(_settings, _textRulesPath, transcribe, PreviewDictatedText,
                    delegate(string notice) { OnWordRulesSavedByDialog(); }, SanitizeTeachTerm(initialTerm));
            });
        }

        private void ShowCorrectionReviewDialog()
        {
            if (_disposed || ActivateTrayDialog()) return;
            ShowTrayDialog("Suggested words", false, delegate
            {
                return new Murmur.App.Settings.CorrectionReviewDialog(_correctionLearner, _textRulesPath, OnWordRulesSavedByDialog);
            });
        }

        private void ShowBackupRecoveryDialog()
        {
            if (_disposed || ActivateTrayDialog()) return;
            ShowTrayDialog("Recover backups", false, delegate
            {
                LocalTranscriber local;
                Func<TakeBackupRecord, LocalOutcome> transcribe = null;
                if (PrepareLocalForExtraWork(out local)) transcribe = TranscribeBackupFile;
                return new Murmur.App.Settings.BackupRecoveryDialog(_backupDir, transcribe, CleanRecoveredText, DeleteBackup,
                    _settings.PrivateClipboard);
            });
        }

        private bool DeleteBackup(TakeBackupRecord record)
        {
            if (!_backupRecorder.MarkOutcome(record.Id, record.BackupRoot, TakeBackupState.Cancelled, true)) return false;
            if (_lastFailedBackup != null && _lastFailedBackup.Id == record.Id) _lastFailedBackup = null;
            return true;
        }

        private bool ActivateTrayDialog()
        {
            Form open = _trayDialog;
            if (open == null) return false;
            BringToFront(open);
            return true;
        }

        // Opened on behalf of the Settings process, the tray may not take the foreground; the
        // topmost flip still puts the dialog above the other windows.
        private static void BringToFront(Form dialog)
        {
            dialog.TopMost = true;
            dialog.TopMost = false;
            dialog.Activate();
        }

        // Not modal: a modal loop would disable Murmur's own indicator and meeting prompt.
        private void ShowTrayDialog(string name, bool pauseShortcuts, Func<Form> create)
        {
            Form dialog = null;
            try
            {
                dialog = create();
                _trayDialog = dialog;
                if (pauseShortcuts) PauseShortcutsForDialog();
                Form shown = dialog;
                dialog.FormClosed += delegate { OnTrayDialogClosed(shown); };
                dialog.Show();
                BringToFront(dialog);
            }
            catch (Exception error)
            {
                _log.Info("Could not open " + name + " (" + error.GetType().Name + ").");
                OnTrayDialogClosed(dialog);
                if (dialog != null) dialog.Dispose();
                if (_tray != null) _tray.Notify("Murmur", "Could not open " + name + ".");
            }
        }

        private void OnTrayDialogClosed(Form dialog)
        {
            if (_trayDialog != dialog) return;
            _trayDialog = null;
            if (_disposed) return;
            RefreshReadyCorrections(false);
            if (!_dialogPausesShortcuts) return;
            _dialogPausesShortcuts = false;
            ReapplyShortcuts(); // stays paused while Settings is recording a shortcut
            _log.Info("Shortcuts resumed.");
        }

        private void PauseShortcutsForDialog()
        {
            _dialogPausesShortcuts = true;
            if (!_shortcutsSuspended) PauseShortcutInput();
            _log.Info("Shortcuts paused while a word is being taught.");
        }

        private void OnWordRulesSavedByDialog()
        {
            OnSettingsFileChanged();
            try { ReloadTextRules(true); }
            catch (Exception error) { LogTextRulesError("Could not reload word rules", error); }
            if (_tray != null) _tray.Notify("Murmur", "Word rules saved");
        }

        // The last take that failed, transcribed again from its recording. The result is copied,
        // never pasted: by now the user may be in a different window.
        private void RetryLastTake()
        {
            TakeBackupRecord record = _lastFailedBackup;
            if (record == null || _retryRunning) return;
            if (DictationOrMeetingActive())
            {
                if (_tray != null) _tray.Notify("Retry last take", "Finish the current dictation or meeting first.");
                return;
            }
            LocalTranscriber local;
            if (!File.Exists(record.WavPath) || !PrepareLocalForExtraWork(out local))
            {
                if (_tray != null) _tray.Notify("Retry last take", File.Exists(record.WavPath) ? "The offline model isn't ready. See Settings > Models." : "That recording is no longer available.");
                return;
            }
            _retryRunning = true;
            _log.Info("Retrying take " + record.TakeId + " from its recording.");
            if (!_overlayFailed) _overlay.ShowMode(OverlayMode.Working, "");
            ThreadPool.QueueUserWorkItem(delegate
            {
                LocalOutcome outcome = TranscribeBackupFile(record);
                string text = null;
                if (outcome.Ok)
                {
                    try { text = CleanRecoveredText(outcome.Text ?? ""); }
                    catch (Exception) { text = outcome.Text; }
                }
                Post(delegate { OnRetryFinished(record, outcome, text); });
            });
        }

        private void OnRetryFinished(TakeBackupRecord record, LocalOutcome outcome, string text)
        {
            _retryRunning = false;
            bool dictating = _takeId != 0; // the indicator and the clipboard belong to that take now
            if (!outcome.Ok || String.IsNullOrWhiteSpace(text))
            {
                _log.Info("Retry of take " + record.TakeId + " gave no text (" + outcome.Error + ").");
                if (!dictating && !_overlayFailed) _overlay.ShowResult(false, outcome.Ok ? "No speech heard" : "Couldn't retry the last take");
                return;
            }
            if (_settings.KeepHistory) EnsureHistory().Add(text);
            else _lastTranscript = text;
            string error;
            bool copied = !dictating && ClipboardWriter.TrySetText(text, _settings.PrivateClipboard, out error);
            _lastResultNotice = copied ? "Copied - press Ctrl+V to paste" : "Last take recovered - copy it from Recent";
            if (!dictating && !_overlayFailed) _overlay.ShowResult(true, _lastResultNotice);
            else if (_tray != null) _tray.Notify("Murmur", _lastResultNotice);
            _log.Info("Retry of take " + record.TakeId + " recovered " + text.Length + " chars.");
            if (outcome.Suspect || outcome.Truncated) return; // keep it: the text may be incomplete
            bool deleteNow;
            TakeBackupState state = TakeBackupRules.Outcome(true, _settings.TakeBackupPolicy, out deleteNow);
            _backups.SetOutcome(record, state, deleteNow);
            if (_lastFailedBackup != null && _lastFailedBackup.Id == record.Id) _lastFailedBackup = null;
        }

        // ---- Post-dictation correction learning (AutoLearnCorrections) ----
        // Every delivered take is checked about 7 s, 25 s and 90 s later, and when the next take starts
        // in the same window. Delivered text, editor ids and observed tails live only in memory;
        // neither they nor unaccepted candidates are ever logged or persisted. The learner is
        // touched on the UI thread only; UI Automation is read on pool threads.

        private const int CorrectionPollIntervalMs = 3000;

        private void TrackCorrectionDelivery(IntPtr window, IntPtr focus, string deliveredText, string editorRuntimeId)
        {
            if (_disposed || _correctionLearner == null || _settings == null || !_settings.AutoLearnCorrections) return;
            if (window == IntPtr.Zero || String.IsNullOrWhiteSpace(deliveredText)) return;
            _correctionLearner.TrackDelivery(++_nextDeliveryId, deliveredText, window, focus, editorRuntimeId);
            if (_correctionTimer == null)
            {
                _correctionTimer = new System.Windows.Forms.Timer();
                _correctionTimer.Interval = CorrectionPollIntervalMs;
                _correctionTimer.Tick += delegate { PollCorrections(); };
            }
            _correctionTimer.Start();
        }

        // Turning the setting off forgets everything that was not accepted yet, at once.
        private void ClearCorrectionLearning()
        {
            if (_correctionTimer != null) _correctionTimer.Stop();
            if (_correctionLearner != null) _correctionLearner.ClearPending();
            _pendingLearnSuggestion = null;
            _readyCorrections = 0;
        }

        private void PollCorrections()
        {
            if (_disposed) return;
            if (!_settings.AutoLearnCorrections) { ClearCorrectionLearning(); return; }
            DateTime now = DateTime.UtcNow;
            bool waiting = false;
            PendingCorrectionCheck due = null;
            foreach (PendingCorrectionCheck check in _correctionLearner.PendingChecks)
            {
                if (check.Expired) continue;
                if (CorrectionPolls.IsStale(check, now)) { ObserveCorrection(check, null); continue; }
                waiting = true;
                if (due == null && CorrectionPolls.IsDue(check, now)) due = check;
            }
            if (!waiting) { _correctionTimer.Stop(); return; }
            // Dictation, delivery and live typing own UI Automation; a due check simply waits.
            if (due == null || _takeId != 0 || _livePatchTimer != null || _pasteTimer != null
                || _correctionReadRunning || UiaPasswordCheck.IsUiaTailBusy) return;
            if (!IsInFront(due.WindowHandle, due.FocusHandle)) { ObserveCorrection(due, null); return; }

            _correctionReadRunning = true;
            PendingCorrectionCheck reading = due;
            ThreadPool.QueueUserWorkItem(delegate
            {
                UiaTextTailResult tail = new UiaTextTailResult();
                try { tail = UiaPasswordCheck.TryReadTailBeforeCaret(reading.WindowHandle, reading.FocusHandle, UiaPasswordCheck.MaxTailChars, 250, true, true); }
                catch (Exception) { }
                Post(delegate
                {
                    _correctionReadRunning = false;
                    OnCorrectionTailRead(reading, tail);
                });
            });
        }

        private static bool IsInFront(IntPtr window, IntPtr focus)
        {
            return AutoPaste.CaptureTarget().WindowHandle == window
                && (focus == IntPtr.Zero || AutoPaste.FocusOf(window) == focus);
        }

        // The check a new take can settle on its way in: due, and delivered into the window the
        // take starts in. Its own caret-context read is reused, so this adds no UIA call.
        private PendingCorrectionCheck DueCorrectionFor(IntPtr window, IntPtr focus)
        {
            if (_correctionLearner == null || _settings == null || !_settings.AutoLearnCorrections || window == IntPtr.Zero) return null;
            DateTime now = DateTime.UtcNow;
            PendingCorrectionCheck newest = null;
            foreach (PendingCorrectionCheck check in _correctionLearner.PendingChecks)
                if (CorrectionPolls.IsDue(check, now) && check.WindowHandle == window
                    && (check.FocusHandle == IntPtr.Zero || check.FocusHandle == focus)) newest = check;
            return newest;
        }

        private void OnCorrectionTailRead(PendingCorrectionCheck check, UiaTextTailResult tail)
        {
            // The setting may have been turned off (or the queue cleared) while UIA was reading.
            if (_disposed || _correctionLearner == null || _settings == null || !_settings.AutoLearnCorrections) return;
            bool pending = false;
            foreach (PendingCorrectionCheck known in _correctionLearner.PendingChecks)
                if (known.DeliveryId == check.DeliveryId && !known.Expired) pending = true;
            if (pending) ObserveCorrection(check, CorrectionPolls.IsUsable(tail, check.EditorRuntimeId) ? tail.TailText : null);
        }

        // tailText null: nothing trustworthy was read, which only uses up one of the three polls (7 s / 25 s / 90 s).
        private void ObserveCorrection(PendingCorrectionCheck check, string tailText)
        {
            CorrectionAlignment.Region region = CorrectionAlignment.Align(check.DeliveredSuffix, tailText);
            _correctionLearner.ObserveDelivery(check.DeliveryId, region.Delivered, region.Edited, region.StartAnchored, region.EndAnchored);
            RefreshReadyCorrections(true);
        }

        private void RefreshReadyCorrections(bool notify)
        {
            if (_correctionLearner == null) return;
            int ready = _correctionLearner.ReadySuggestionCount;
            List<CorrectionSuggestion> repeated = _correctionLearner.PendingSuggestions;
            _pendingLearnSuggestion = repeated.Count == 0 ? null : repeated[repeated.Count - 1];
            bool more = ready > _readyCorrections;
            _readyCorrections = ready;
            // The count only: candidate words are shown in the menu and the review dialog.
            if (notify && more && _tray != null)
                _tray.Notify("Murmur", ready + (ready == 1 ? " word correction ready to review" : " word corrections ready to review"));
        }
        private void AcceptLearnedCorrection(CorrectionSuggestion suggestion)
        {
            if (suggestion == null) return;
            if (VocabularyTeaching.IsCommonWordWarningNeeded(suggestion.Heard))
            {
                ShowCorrectionReviewDialog();
                return;
            }
            bool saved = false;
            try
            {
                TextRules rules;
                if (TextRules.TryLoad(_textRulesPath, _log, out rules) && rules != null)
                {
                    bool exists = false;
                    foreach (ReplacementRule existing in rules.Replacements)
                    {
                        if (existing != null && String.Equals(existing.From, suggestion.Heard, StringComparison.OrdinalIgnoreCase)
                            && String.Equals(existing.To, suggestion.Replacement, StringComparison.Ordinal))
                        {
                            existing.Enabled = true;
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        ReplacementRule rule = new ReplacementRule();
                        rule.From = suggestion.Heard;
                        rule.To = suggestion.Replacement;
                        rule.Enabled = true;
                        rules.Replacements.Add(rule);
                    }
                    rules.Save(_textRulesPath);
                    saved = true;
                }
            }
            catch (Exception) { saved = false; }
            if (saved && _correctionLearner != null) _correctionLearner.MarkAccepted(suggestion.Heard, suggestion.Replacement);
            RefreshReadyCorrections(false);
            if (saved)
            {
                try { ReloadTextRules(true); }
                catch (Exception) { }
                if (_tray != null) _tray.Notify("Murmur", "Learned replacement");
            }
            else if (_tray != null) _tray.Notify("Murmur", "Couldn't save the learned replacement - see Text rules");
        }

        private void DismissLearnedCorrection(CorrectionSuggestion suggestion)
        {
            if (suggestion == null) return;
            if (_correctionLearner != null) _correctionLearner.MarkDismissed(suggestion.Heard, suggestion.Replacement);
            RefreshReadyCorrections(false);
        }

        // ---- Tray menu ----

        private List<TrayItem> BuildMenu()
        {
            List<TrayItem> menu = new List<TrayItem>();
            menu.Add(Header("Murmur  ·  " + (ClaudeAllowed ? StatusText(CurrentEngineState()) : "Local engine")));
            menu.Add(Header(_hotkeyReady ? ShortcutLabel() + " to dictate" : "Shortcut unavailable - change it in Settings"));
            if (_hookFallback) menu.Add(Header("Hold-to-talk unavailable; using toggle"));
            string microphone = MicHeader(_micName);
            if (microphone != null) menu.Add(Header(microphone));
            if (IsMeetingRecording) menu.Add(Header("Meeting recording · " + FormatMeetingClock(_meeting.Elapsed)));
            else if (IsMeetingFinishing) menu.Add(Header("Finishing meeting transcript…"));
            if (!String.IsNullOrEmpty(_lastResultNotice)) menu.Add(Header(_lastResultNotice));
            if (_pendingLearnSuggestion != null)
            {
                CorrectionSuggestion suggestion = _pendingLearnSuggestion;
                // Explicit acceptance only: unaccepted correction candidates stay
                // strictly in-memory (never logged or written to disk). Saving to
                // text-rules.json happens ONLY when the user clicks this item
                // (AcceptLearnedCorrection), matching "Teach a word...".
                menu.Add(Item("Learn: \"" + suggestion.Heard + "\" → \"" + suggestion.Replacement + "\"",
                    delegate { AcceptLearnedCorrection(suggestion); }));
                menu.Add(Item("Dismiss suggestion", delegate { DismissLearnedCorrection(suggestion); }));
                menu.Add(Separator());
            }
            // While a take finishes, the item queues the next one, unless that is queued at the cap already.
            menu.Add(DictationItem());
            if (_takeId != 0) menu.Add(Item("Cancel dictation", OnCancel));
            menu.Add(Item(IsMeetingRecording ? "Stop meeting recording" : "Start meeting recording", ToggleMeeting));
            menu.Add(Item("Transcribe a file…", OpenTranscribeFiles));
            menu.Add(Item("Teach a word…", delegate { ShowTeachWordDialog(); }));
            int readyCorrections = _correctionLearner == null ? 0 : _correctionLearner.ReadySuggestionCount;
            if (readyCorrections > 0) menu.Add(Item("Review suggested words (" + readyCorrections + ")…", ShowCorrectionReviewDialog));
            if (_lastFailedBackup != null) menu.Add(Item("Retry last take", RetryLastTake));
            menu.Add(Item("Recover backups…", ShowBackupRecoveryDialog));
            menu.Add(Choice("Auto paste", _settings.AutoPaste, delegate {
                _settings.AutoPaste = !_settings.AutoPaste;
                CancelPendingPasteFromSettings(); Save();
            }));
            menu.Add(Separator());

            TrayItem recent = Item("Recent", null);
            if (_settings.KeepHistory)
            {
                // Avoid decrypting history.dat (DPAPI / System.Security) during the initial hidden
                // menu build in TrayIcon's constructor; OnMenuOpening/ShowMenu always rebuilds.
                IList<HistoryEntry> items = _tray == null && _history == null ? (IList<HistoryEntry>)new HistoryEntry[0] : EnsureHistory().Items;
                if (items.Count == 0) recent.Children.Add(Header("Nothing yet"));
                for (int i = 0; i < items.Count && i < 12; i++)
                    recent.Children.Add(CopyItem(items[i].Text, Ago(items[i].TimeUtc)));
                if (items.Count > 0)
                {
                    recent.Children.Add(Separator());
                    recent.Children.Add(Item("Clear history", delegate { EnsureHistory().Clear(); _log.Info("History cleared."); }));
                }
            }
            else
            {
                recent.Children.Add(Header("History is off"));
                if (_lastTranscript != null) recent.Children.Add(CopyItem(_lastTranscript, "last"));
            }
            menu.Add(recent);
            menu.Add(PasteLastItem());
            menu.Add(Separator());

            menu.Add(Item("Settings…", OpenSettings));
            if (_updates != null) menu.Add(Item(_updates.MenuLabel, _updates.UpdateNow));
            menu.Add(Item("Run setup…", OpenSetup));
            if (ClaudeAllowed && !File.Exists(_claudePath) && _installProcess == null)
                menu.Add(Item("Install Claude Code...", delegate { OfferClaudeInstall(); }));
            if (ClaudeAllowed) // Claude is opt-in: its account items appear only once it is turned on
            {
                TrayItem account = Item("Account", null);
                account.Children.Add(Item("Sign in to Claude...", delegate { RequestAccount(true); }));
                account.Children.Add(Item("Run Claude first-time setup...", delegate { RequestAccount(false); }));
                account.Children.Add(Separator());
                account.Children.Add(Item("Restart Claude engine", delegate { RestartEngine(); }));
                menu.Add(account);
            }
            menu.Add(Separator());
            menu.Add(Item("Quit Murmur", delegate { Application.ExitThread(); }));
            return menu;
        }

        private TrayItem CopyItem(string text, string age)
        {
            return Item(Preview(text) + "   " + age, delegate {
                string error;
                bool copied = ClipboardWriter.TrySetText(text, _settings.PrivateClipboard, out error);
                if (!_overlayFailed) _overlay.ShowResult(copied, copied ? "Copied" : "Couldn't copy");
                else if (_tray != null) _tray.Notify("Murmur", copied ? "Copied" : "Couldn't copy");
            });
        }

        // Applies _settings.Engine after the settings window changed it.
        private void ApplyEngineMode()
        {
            EngineMode mode = _settings.Engine;
            _lastActivityUtc = DateTime.UtcNow;
            _unloadWhenReady = false;
            if (mode == EngineMode.AlwaysReady) WarmEngine();
            else if (mode == EngineMode.OnDemand && _takeId == 0 && _engine != null)
            {
                EngineState state = _engine.State;
                if (state == EngineState.Starting) _unloadWhenReady = true; // unload once it settles
                else if (state != EngineState.Stopped) _engine.Unload();
            }
            ScheduleIdleCheck();
        }

        private void RestartEngine()
        {
            if (AccountBusy() || !ClaudeAllowed) return;
            ClearQueuedStart();
            int cancelled = _takeId;
            if (cancelled != 0) CancelTakeEngines(cancelled);
            EndTakeUi(true);
            if (cancelled != 0) { CompleteTakeBackupDelivery(cancelled, false); _takeAudio.Discard(); _rescueExpiresUtc = null; }
            if (_engine != null) _engine.Unload();
            if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
            _log.Info("Engine restarted from menu.");
        }

        // Sign-in/setup runs Claude's own console UI against Murmur's separate profile. The engine
        // is suspended first (child closed, starts refused) so the two never share the profile.
        // Opens the sign-in or setup window the first time Claude reports it is needed in an
        // explicit launch, after explaining what will happen. Later failures only notify.
        private bool GuideAccountStep(string message)
        {
            if (_background || AccountBusy() || !ClaudeAllowed) return false;
            if (message == DictationEngine.SignInMessage && !_autoSignInTried)
            {
                _autoSignInTried = true;
                _welcomePending = true;
                StartupFailure.ShowMessage("Welcome to Murmur!\r\n\r\n" +
                    "First, sign in to your Claude account. When you click OK, a small window opens and your web browser asks you to sign in.\r\n\r\n" +
                    "If the browser shows a code, copy it, click the small window, paste it (right-click) and press Enter.\r\n\r\n" +
                    "Murmur uses its own separate sign-in, so your other Claude apps aren't affected. Murmur tells you when it's ready.");
                RequestAccount(true);
                return true;
            }
            if (message == DictationEngine.SetupMessage && !_autoSetupTried)
            {
                _autoSetupTried = true;
                _welcomePending = true;
                StartupFailure.ShowMessage("Claude needs a quick one-time setup.\r\n\r\n" +
                    "When you click OK, a window opens. Follow its questions (press Enter to accept). " +
                    "If it asks whether you trust a folder, press the Down arrow to pick \"Yes, I trust this folder\", then press Enter.\r\n\r\n" +
                    "When the window shows an empty box to type in, setup is done: just close that window.");
                RequestAccount(false);
                return true;
            }
            return false;
        }

        // The composer appears before Claude reports "Not logged in", so readiness alone can't
        // reveal a missing sign-in. `claude auth status` exits 1 with "loggedIn": false then.
        private void CheckSignIn()
        {
            if (!ClaudeAllowed) return;
            QueryClaudeAuth(delegate(Murmur.App.Setup.ClaudeStatus status)
            {
                if (status != Murmur.App.Setup.ClaudeStatus.SignedOut) return;
                _log.Info("Claude sign-in needed.");
                _claudeHealth.Block(DictationEngine.SignInMessage);
                if (!GuideAccountStep(DictationEngine.SignInMessage) && _tray != null)
                    _tray.Notify("Murmur", DictationEngine.SignInMessage);
            });
        }

        private void OfferClaudeInstall()
        {
            if (_disposed || _installProcess != null || File.Exists(_claudePath) || !ClaudeAllowed) return;
            if (!StartupFailure.Ask("You turned on Claude transcription, which uses Claude Code, and it isn't installed on this PC yet.\r\n\r\n" +
                "Install it now? A window opens and runs Anthropic's official installer. It takes about a minute and doesn't need administrator access.",
                "Install Claude Code", "Not now"))
            {
                if (_tray != null) _tray.Notify("Claude Code not installed", "Open the Murmur menu and choose Install Claude Code when you're ready.");
                return;
            }
            StartClaudeInstall();
        }

        // Also started by the setup wizard's Install button, which is the user's yes already.
        private void StartClaudeInstall()
        {
            if (_disposed || _installProcess != null || File.Exists(_claudePath)) return;
            try
            {
                ProcessStartInfo info = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://claude.ai/install.ps1 | iex; " +
                    "if (-not (Test-Path (Join-Path $env:USERPROFILE '.local\\bin\\claude.exe'))) { Read-Host 'Claude Code did not finish installing. Press Enter to close' }\"");
                info.UseShellExecute = false;
                info.CreateNoWindow = false;
                _installProcess = Process.Start(info);
                _installProcess.EnableRaisingEvents = true;
                _installProcess.Exited += delegate { Post(OnClaudeInstallFinished); };
                _log.Info("Started Claude Code installer.");
            }
            catch (Exception error)
            {
                _installProcess = null;
                _log.Error("Could not start the Claude Code installer.", error);
                StartupFailure.ShowMessage("Murmur couldn't start the Claude Code installer.\r\n\r\nInstall it from https://code.claude.com/docs/en/setup, then reopen Murmur.");
            }
        }

        private void OnClaudeInstallFinished()
        {
            _installProcess = null;
            if (File.Exists(_claudePath))
            {
                _log.Info("Claude Code installed.");
                _claudeHealth.Clear();
                CheckSignIn();
                WarmEngine();
                return;
            }
            _log.Info("Claude Code installer finished without claude.exe.");
            StartupFailure.ShowMessage("Claude Code wasn't installed.\r\n\r\nTry again from the Murmur menu (Install Claude Code), or install it from https://code.claude.com/docs/en/setup and reopen Murmur.");
        }

        private void RequestAccount(bool login)
        {
            if (AccountBusy() || !ClaudeAllowed) return; // Claude is opt-in: no account window without it
            if (!File.Exists(_claudePath)) { _tray.Notify("Claude Code not found", _claudePath); return; }
            ClearQueuedStart();
            int cancelled = _takeId;
            if (cancelled != 0) CancelTakeEngines(cancelled);
            EndTakeUi(true);
            if (cancelled != 0) { CompleteTakeBackupDelivery(cancelled, false); _takeAudio.Discard(); _rescueExpiresUtc = null; }
            _accountPending = true;
            _accountLogin = login;
            EnsureEngine().Suspend(); // continues in OnSuspended
        }

        private void OnSuspended()
        {
            if (_accountPending) LaunchAccountWindow();
        }

        private void LaunchAccountWindow()
        {
            _accountPending = false;
            ProfileSession session = null;
            try
            {
                session = new ProfileSession();
                StringBuilder arguments = new StringBuilder();
                if (_accountLogin) arguments.Append("auth login");
                else foreach (string argument in session.Arguments) { if (arguments.Length > 0) arguments.Append(' '); arguments.Append(Murmur.Transport.OwnedTerminal.QuoteArgument(argument)); }
                ProcessStartInfo info = new ProcessStartInfo(_claudePath, arguments.ToString());
                info.UseShellExecute = false;
                info.CreateNoWindow = false;
                // Setup runs in the sessions root (sessions\<id>\workspace -> sessions) so the
                // user's folder-trust choice covers every later per-session workspace.
                info.WorkingDirectory = _accountLogin ? session.Workspace
                    : Path.GetDirectoryName(Path.GetDirectoryName(session.Workspace));
                foreach (KeyValuePair<string, string> entry in session.Environment)
                    if (entry.Value == null) info.EnvironmentVariables.Remove(entry.Key);
                    else info.EnvironmentVariables[entry.Key] = entry.Value;
                ProfileSession owned = session;
                _accountProcess = Process.Start(info);
                session = null;
                _accountProcess.EnableRaisingEvents = true;
                _accountProcess.Exited += delegate {
                    owned.Dispose();
                    Post(delegate {
                        _log.Info("Claude account window closed.");
                        _claudeHealth.Clear();
                        _engine.Resume();
                        if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
                    });
                };
                _log.Info(_accountLogin ? "Opened Claude sign-in." : "Opened Claude first-time setup.");
            }
            catch (Exception error)
            {
                if (session != null) session.Dispose();
                _accountProcess = null;
                _log.Error("Could not open Claude account window.", error);
                _tray.Notify("Murmur", "Could not open Claude: " + error.Message);
                _engine.Resume();
                if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
            }
        }

        // A crash between Claude's export and Murmur's read could leave a plaintext handoff file
        // in an old session folder. Remove only those exact Murmur-created files, and never
        // follow a link out of Murmur's own data folder.
        private void PruneStaleHandoffs(string sessionsRoot)
        {
            try
            {
                if (!Directory.Exists(sessionsRoot)) return;
                for (string current = Path.GetFullPath(sessionsRoot); current != null; current = Path.GetDirectoryName(current))
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return;
                if (!File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sessionsRoot)), ".murmur-owned-root"))) return;
                foreach (string directory in Directory.GetDirectories(sessionsRoot))
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (string file in Directory.GetFiles(directory, "handoff.txt*"))
                    {
                        string name = Path.GetFileName(file);
                        if (name == "handoff.txt" || name.EndsWith(".staging", StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        }
                    }
                }
            }
            catch (Exception error) { _log.Error("Stale handoff cleanup failed.", error); }
        }

        private void Save()
        {
            try { _settings.Save(_settingsPath); }
            catch (Exception error)
            {
                _log.Error("Settings save failed.", error);
                if (_saveWarningShown || _tray == null) return;
                _saveWarningShown = true; // once per launch
                _tray.Notify("Settings not saved", TrayNotices.SaveFailed);
            }
        }

        private static TrayItem Item(string text, Action click) { TrayItem item = new TrayItem(); item.Text = text; item.OnClick = click; return item; }
        private static TrayItem Choice(string text, bool on, Action click) { TrayItem item = Item(text, click); item.Checked = on; return item; }
        private static TrayItem Header(string text) { TrayItem item = new TrayItem(); item.Text = text; item.IsHeader = true; item.Enabled = false; return item; }
        private static TrayItem Separator() { TrayItem item = new TrayItem(); item.IsSeparator = true; return item; }

        private static string Preview(string text)
        {
            string flat = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
            return flat.Length <= 46 ? flat : flat.Substring(0, 45).TrimEnd() + "…";
        }

        private static string Ago(DateTime utc)
        {
            TimeSpan age = DateTime.UtcNow - utc;
            if (age.TotalMinutes < 1) return "now";
            if (age.TotalHours < 1) return (int)age.TotalMinutes + "m";
            if (age.TotalDays < 1) return (int)age.TotalHours + "h";
            return (int)age.TotalDays + "d";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
            _queuedStart = false;
            StopSessionUnlockTimer();
            if (_trayRetry != null) { _trayRetry.Stop(); _trayRetry.Dispose(); _trayRetry = null; }
            if (_correctionTimer != null) { _correctionTimer.Dispose(); _correctionTimer = null; }
            if (_backupPruneTimer != null) { _backupPruneTimer.Dispose(); _backupPruneTimer = null; }
            if (_trayDialog != null) { _trayDialog.Dispose(); _trayDialog = null; }
            CancelPendingPaste();
            DisposeLocalLivePreview();
            _clipboardRestore.Dispose();
            StopMeetingUiTimer();
            _overlay.ShowMode(OverlayMode.Hidden, "");
            if (_idleTimer != null) { _idleTimer.Stop(); _idleTimer.Dispose(); _idleTimer = null; }
            if (_signalWait != null) { _signalWait.Unregister(null); _signalWait = null; }
            _reveal = null; // Program owns the event and closes it after the tray is disposed.
            if (_input != null) _input.Dispose();
            if (_messages != null) _messages.Dispose();
            StopUpdates();
            StopFrontWindow();
            if (_suspendedBy != null) _suspendedBy.Dispose();
            _hotkeys.Dispose();
            _mic.Dispose();
            CompleteTakeBackupDelivery(_takeId, false); // quitting mid-take keeps what was said
            if (!_backups.WaitIdle(2500)) _log.Info("Dictation backups were still being written at exit.");
            _takeAudio.Discard();
            if (_stats != null) _stats.Dispose();
            if (_meetingDetector != null) { _meetingDetector.Dispose(); _meetingDetector = null; }
            CloseMeetingPrompt();
            if (_meeting != null) { _meeting.Dispose(); _meeting = null; }
            if (_tray != null) _tray.Dispose(); // icon disappears immediately
            if (_local != null) _local.Dispose(); // stops the local worker; all its memory returns
            if (_engine != null) _engine.Dispose(); // closes the owned Claude child (bounded wait)
            if (_accountProcess != null)
            {
                try { if (!_accountProcess.HasExited) _accountProcess.Kill(); } catch (Exception) { }
                _accountProcess.Dispose();
            }
            _overlay.Dispose();
            _ui.Dispose();
            _log.Info("Murmur exited.");
        }
    }
}
