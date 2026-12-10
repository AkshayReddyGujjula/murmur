using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace Murmur.App.Update
{
    public sealed class UpdateServiceOptions
    {
        public string CurrentVersion;      // null for development builds without a VERSION resource
        public string ExecutablePath;      // the running Murmur.exe
        public string InstallDirectory;    // %LOCALAPPDATA%\Murmur
        public string StatePath;           // <data>\app\update.ini
        public IUpdateHttp Http;
        public RSAParameters? Key;         // null = updates not configured (fail closed)
        public Action<Action> Post;        // run on the tray's UI thread
        public Func<TimeSpan, Action, IDisposable> ScheduleOnce;   // one-shot UI-thread timer
        public Func<string> BusyReason;    // null when idle, else e.g. "a dictation"
        public Action<string> Log;
        public IUpdateUi Ui;
        public Action Exit;                // the tray's normal quit path
        public Func<DateTime> UtcNow;      // null = DateTime.UtcNow (tests inject a clock)
        public Func<ProcessStartInfo, Process> StartProcess;   // null = Process.Start (tests inject)
    }

    // The tray side of updates. All public members run on the UI thread; network work runs on the
    // thread pool and posts back. Nothing is installed without the user choosing Install in the
    // tray's own dialog: requests from other processes (Settings) can only open that dialog.
    public sealed class UpdateService : IDisposable
    {
        private static readonly TimeSpan CleanupDelay = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan BusyRetry = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan RequestCooldown = TimeSpan.FromSeconds(30);
        private readonly UpdateServiceOptions _o;
        private readonly UpdateClient _client;
        private readonly SemanticVersion _current;
        private readonly bool _installed;
        private UpdateScheduler _scheduler;
        private bool _checking, _preparing, _disposed, _dialogOpen;
        private ReleaseInfo _available;
        private PreparedUpdate _prepared;   // held open from verification until the update has started
        private DateTime? _lastRequestUtc, _lastInstallRequestUtc;
        private string _notifiedVersion;
        private IDisposable _cleanup, _deferred;

        public UpdateService(UpdateServiceOptions options)
        {
            _o = options;
            _client = new UpdateClient(options.Http, options.Key);
            SemanticVersion.TryParse(options.CurrentVersion, out _current);
            _installed = IsInstalledCopy(options.ExecutablePath, options.InstallDirectory);
        }

        // Only %LOCALAPPDATA%\Murmur\Murmur.exe updates itself. Development and portable copies
        // (anywhere else, including beside data-location.txt or a data folder) never overwrite themselves.
        public static bool IsInstalledCopy(string executable, string installDirectory)
        {
            try
            {
                if (String.IsNullOrEmpty(executable) || String.IsNullOrEmpty(installDirectory)) return false;
                string full = Path.GetFullPath(executable);
                return String.Equals(Path.GetFileName(full), "Murmur.exe", StringComparison.OrdinalIgnoreCase)
                    && String.Equals(Path.GetDirectoryName(full).TrimEnd('\\'), Path.GetFullPath(installDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        public const string CheckingText = "Checking for updates…";

        public string UpdatesDirectory { get { return Path.Combine(_o.InstallDirectory, "updates"); } }

        public string MenuLabel
        {
            get { return _available != null ? "Install Murmur " + _available.Version + "…" : "Update Murmur…"; }
        }

        public void Start()
        {
            HandleFinishedUpdate();
            if (_current == null) { _o.Log("Update checks are off: this development build has no version."); return; }
            if (!_installed) { _o.Log("Automatic update checks are off: this is not the installed copy."); return; }
            if (!_client.CanInstall) { _o.Log("Automatic update checks are off: updates are not configured in this build."); return; }
            _scheduler = new UpdateScheduler(delegate { return DateTime.UtcNow; }, _o.ScheduleOnce,
                delegate { return UpdateState.Load(_o.StatePath).LastCheckUtc; },
                delegate { return UpdateState.Load(_o.StatePath).AutoCheck; },
                delegate { Check(false); });
            _scheduler.Start();
        }

        public void MenuClicked()
        {
            if (_available != null && !_checking) Offer(_available);
            else CheckNow();
        }

        // Settings' "Check for updates" and the tray menu: shows the result either way.
        public void CheckNow()
        {
            Check(true);
        }

        // Murmur.UpdateCheck from another process (Settings): at most one check per 30 seconds.
        public void CheckRequested()
        {
            if (Throttled(ref _lastRequestUtc, "check")) return;
            CheckNow();
        }

        // Murmur.UpdateInstall from another process (Settings' Install button). Any same-user process
        // can post it, so it never installs: it only opens the tray's own Install / Later / Skip dialog,
        // at most once per 30 seconds (its own cooldown, so Install right after a check still works).
        public void InstallRequested()
        {
            if (Throttled(ref _lastInstallRequestUtc, "install")) return;
            if (_available != null && !_checking) Offer(_available);
            else CheckRequested();
        }

        private bool Throttled(ref DateTime? last, string what)
        {
            DateTime now = _o.UtcNow != null ? _o.UtcNow() : DateTime.UtcNow;
            if (last.HasValue && now >= last.Value && now - last.Value < RequestCooldown)
            {
                _o.Log("Update " + what + " request ignored: one was made less than 30 seconds ago.");
                return true;
            }
            last = now;
            return false;
        }

        // One modal dialog at a time: requests that arrive while one is open are dropped.
        private void Say(string text)
        {
            if (_dialogOpen) { _o.Log("Update message not shown: another update dialog is open."); return; }
            _dialogOpen = true;
            try { _o.Ui.Message(text); }
            finally { _dialogOpen = false; }
        }

        private bool Ask(string text, string yes, string no)
        {
            if (_dialogOpen) return false;
            _dialogOpen = true;
            try { return _o.Ui.Confirm(text, yes, no); }
            finally { _dialogOpen = false; }
        }

        private void Check(bool manual)
        {
            if (_disposed) return;
            if (_current == null)
            {
                if (manual) Say("This development build has no version number, so it can't check for updates.");
                if (_scheduler != null) _scheduler.Rearm();
                return;
            }
            if (_checking)
            {
                if (manual) _o.Ui.Notify("Murmur", "Already checking for updates…");
                return;
            }
            _checking = true;
            UpdateState.Update(_o.StatePath, delegate(UpdateState s) { s.LastCheckUtc = DateTime.UtcNow; s.LastResult = CheckingText; });
            SemanticVersion current = _current;
            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateCheckResult result;
                try { result = _client.Check(current); }
                catch (Exception error) { result = new UpdateCheckResult { Status = UpdateCheckStatus.Failed, Message = error.Message }; }
                _o.Post(delegate { OnChecked(result, manual); });
            });
        }

        private void OnChecked(UpdateCheckResult result, bool manual)
        {
            _checking = false;
            if (_disposed) return;
            string summary = result.Status == UpdateCheckStatus.Available ? "Murmur " + result.Release.Version + " is available."
                : result.Status == UpdateCheckStatus.UpToDate ? "Up to date (Murmur " + _current + ")."
                : "Check failed: " + result.Message;
            UpdateState state = UpdateState.Update(_o.StatePath, delegate(UpdateState s)
            {
                s.LastResult = summary;
                s.AvailableVersion = result.Status == UpdateCheckStatus.Available ? result.Release.Version.ToString() : "";
            });
            _o.Log("Update check" + (manual ? " (manual)" : "") + ": " + summary);
            if (_scheduler != null) _scheduler.Rearm();

            if (result.Status == UpdateCheckStatus.Available)
            {
                _available = result.Release;
                string version = result.Release.Version.ToString();
                if (manual) Offer(result.Release);
                else if (state.SkipVersion != version && _notifiedVersion != version)
                {
                    _notifiedVersion = version;
                    _o.Ui.Notify("Murmur " + version + " is available", "Open the Murmur menu and choose Install Murmur " + version + "… to update.");
                }
                return;
            }
            if (result.Status == UpdateCheckStatus.UpToDate)
            {
                _available = null;
                if (manual) Say("You're up to date. Murmur " + _current + " is the latest version.");
                return;
            }
            if (manual) Say("Murmur couldn't check for updates. " + result.Message);
        }

        private void Offer(ReleaseInfo release)
        {
            if (_dialogOpen) { _o.Log("Update offer not shown: another update dialog is open."); return; }
            UpdateChoice choice;
            _dialogOpen = true;
            try { choice = _o.Ui.Offer(release.Version.ToString(), _current.ToString(), release.HtmlUrl); }
            finally { _dialogOpen = false; }
            if (choice == UpdateChoice.Install) BeginInstall(release);
            else if (choice == UpdateChoice.Skip)
            {
                string version = release.Version.ToString();
                if (_available == release) _available = null;
                UpdateState.Update(_o.StatePath, delegate(UpdateState s) { s.SkipVersion = version; });
                _o.Log("Update " + version + " skipped by the user.");
            }
        }

        private void BeginInstall(ReleaseInfo release)
        {
            if (_disposed) return;
            if (!_installed)
            {
                Say("Updates are only available for installed copies. This copy of Murmur runs from its own folder, so it won't overwrite itself.\r\n\r\n" +
                    "Download Murmur " + release.Version + " from " + ReleaseInfo.ReleasesPage + ".");
                return;
            }
            if (!_client.CanInstall)
            {
                Say("Updates are not configured in this build, so Murmur can't install them itself.\r\n\r\n" +
                    "Download Murmur " + release.Version + " from " + ReleaseInfo.ReleasesPage + ".");
                return;
            }
            if (_preparing) { _o.Ui.Notify("Updating Murmur", "The update is already downloading."); return; }
            if (!WaitUntilIdle(release.Version.ToString(), delegate { BeginInstall(release); })) return;
            _preparing = true;
            _o.Ui.Notify("Updating Murmur", "Downloading Murmur " + release.Version + "…");
            SemanticVersion current = _current;
            string root = UpdatesDirectory;
            ThreadPool.QueueUserWorkItem(delegate
            {
                PreparedUpdate prepared = null;
                string failure = null;
                try { prepared = _client.Prepare(release, current, root); }
                catch (UpdateRejectedException error) { failure = error.Message; }
                catch (Exception error) { failure = "The download couldn't be saved (" + error.Message + ")."; }
                _o.Post(delegate
                {
                    if (failure != null)
                    {
                        _preparing = false;
                        _o.Log("Update to " + release.Version + " rejected: " + failure);
                        if (!_disposed) Say("Murmur couldn't install the update. " + failure + "\r\n\r\nNothing was changed.");
                        return;
                    }
                    Apply(prepared);
                });
            });
        }

        // False when busy: asks once whether to install after the current dictation or meeting, and
        // if so retries `then` every few seconds until idle (only while such a wait is pending).
        private bool WaitUntilIdle(string version, Action then)
        {
            string busy = _o.BusyReason();
            if (busy == null) return true;
            if (_deferred != null) return false;
            if (!Ask("Murmur is busy with " + busy + ". Install Murmur " + version + " after it finishes?",
                "Install after it finishes", "Not now"))
                return false;
            _o.Log("Update to " + version + " will install after " + busy + " finishes.");
            ArmIdleWait(then);
            return false;
        }

        private void ArmIdleWait(Action then)
        {
            _deferred = _o.ScheduleOnce(BusyRetry, delegate
            {
                _deferred = null;
                if (_disposed) return;
                if (_o.BusyReason() != null) { ArmIdleWait(then); return; }
                then();
            });
        }

        private void Apply(PreparedUpdate prepared)
        {
            if (_disposed) { prepared.Dispose(); _preparing = false; return; }
            _prepared = prepared;
            if (_o.BusyReason() != null)
            {
                // A take started while downloading: the user already agreed, so wait quietly.
                ArmIdleWait(delegate { Apply(prepared); });
                return;
            }
            string installed = Path.Combine(_o.InstallDirectory, "Murmur.exe");
            UpdateState.Update(_o.StatePath, delegate(UpdateState s) { s.PendingVersion = prepared.Version; });
            try
            {
                prepared.Reverify();
                ProcessStartInfo info = new ProcessStartInfo(prepared.ExePath,
                    UpdateApplyArguments.Format(Process.GetCurrentProcess().Id, installed, prepared.Sha256));
                info.UseShellExecute = false;
                info.WorkingDirectory = Path.GetDirectoryName(prepared.ExePath);
                using (_o.StartProcess != null ? _o.StartProcess(info) : Process.Start(info)) { }
            }
            catch (Exception error)
            {
                ReleasePrepared();
                _preparing = false;
                UpdateState.Update(_o.StatePath, delegate(UpdateState s) { s.PendingVersion = ""; });
                _o.Log("Could not start the update: " + error.Message);
                Say("Murmur couldn't start the update (" + error.Message + "). Nothing was changed.");
                return;
            }
            ReleasePrepared();
            _o.Log("Handing over to the update for Murmur " + prepared.Version + ".");
            _o.Exit();
        }

        // After a hand-over the new tray says "Updated to X" once; a failed one says so instead.
        // Two minutes into a successful run it deletes updates\ and Murmur.previous.exe.
        private void HandleFinishedUpdate()
        {
            if (!_installed) return;
            UpdateState state = UpdateState.Load(_o.StatePath);
            bool succeeded = false;
            if (!String.IsNullOrEmpty(state.PendingVersion))
            {
                string pending = state.PendingVersion;
                succeeded = _current != null && pending == _current.ToString();
                if (succeeded)
                {
                    _o.Log("Updated to Murmur " + pending + ".");
                    _o.Ui.Notify("Updated to Murmur " + pending, "Murmur is up to date and running.");
                }
                else
                {
                    _o.Log("The update to Murmur " + pending + " didn't finish; still running " + _o.CurrentVersion + ".");
                    _o.Ui.Notify("Murmur wasn't updated", "The update to " + pending + " didn't finish, so this version is still installed. Details are in Murmur's log.");
                }
                UpdateState.Update(_o.StatePath, delegate(UpdateState s)
                {
                    s.PendingVersion = "";
                    if (succeeded) { s.AvailableVersion = ""; s.LastResult = "Updated to Murmur " + pending + "."; }
                });
            }
            if (!succeeded && !Directory.Exists(UpdatesDirectory)) return;
            _cleanup = _o.ScheduleOnce(CleanupDelay, delegate { _cleanup = null; Cleanup(succeeded); });
        }

        private void Cleanup(bool removeBackup)
        {
            if (_disposed || _preparing) return;
            try
            {
                string root = UpdatesDirectory;
                if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0)
                {
                    foreach (string folder in Directory.GetDirectories(root))
                    {
                        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                            foreach (string file in Directory.GetFiles(folder)) File.Delete(file);
                        Directory.Delete(folder, false);
                    }
                    foreach (string file in Directory.GetFiles(root)) File.Delete(file);
                    Directory.Delete(root, false);
                }
                string backup = Path.Combine(_o.InstallDirectory, UpdateApplier.PreviousName);
                if (removeBackup && File.Exists(backup)) File.Delete(backup);
                _o.Log("Removed downloaded update files" + (removeBackup ? " and the previous version's backup." : "."));
            }
            catch (Exception error) { _o.Log("Could not remove old update files: " + error.Message); }
        }

        private void ReleasePrepared()
        {
            if (_prepared != null) { _prepared.Dispose(); _prepared = null; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleasePrepared();
            if (_scheduler != null) _scheduler.Stop();
            if (_cleanup != null) { _cleanup.Dispose(); _cleanup = null; }
            if (_deferred != null) { _deferred.Dispose(); _deferred = null; }
        }
    }
}
