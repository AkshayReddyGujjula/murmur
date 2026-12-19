using System;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using Murmur.App.Core;
using Murmur.App.Settings;
using Murmur.App.Update;

namespace Murmur.App
{
    // Long work in Murmur's other processes (Settings, setup, --transcribe) that an update must not cut
    // short. Each piece of work holds a named kernel object, which Windows drops if the process dies.
    internal static class UpdateBusy
    {
        internal const string Models = "Models", Files = "Files", Labels = "Labels";

        internal static string Name(string work) { return "Local\\Murmur.Busy." + work + "." + Program.UserKey(); }

        internal static IDisposable Hold(string work)
        {
            try { return new Mutex(false, Name(work)); }
            catch (UnauthorizedAccessException) { return null; }
            catch (IOException) { return null; }
        }

        internal static bool IsHeld(string mutexName)
        {
            Mutex held;
            try { if (!Mutex.TryOpenExisting(mutexName, out held)) return false; }
            catch (UnauthorizedAccessException) { return true; }
            held.Dispose();
            return true;
        }

        // What to do before updating, or null when Murmur is idle.
        internal static string Describe(bool dictation, bool recordingMeeting, bool finishingMeeting, bool claudeSetup, bool dialog, Func<string, bool> held)
        {
            if (dictation) return "Finish the dictation first";
            if (recordingMeeting) return "Stop the meeting recording first";
            if (finishingMeeting) return "Wait for the meeting transcript to finish";
            if (held("Local\\Murmur.Setup." + Program.UserKey())) return "Finish or close Murmur Setup first";
            if (held(Name(Models))) return "Wait for the model download to finish";
            if (held(Name(Files))) return "Wait for the file transcription to finish";
            if (held(Name(Labels))) return "Wait for the speaker labels to finish";
            if (claudeSetup) return "Finish setting up Claude first";
            if (dialog) return "Close the open Murmur window first";
            return null;
        }
    }

    // The last step of an update, in Main after the old tray is gone.
    internal static class UpdateRestart
    {
        internal static UpdateInstaller Pending;   // set once the files are swapped

        internal static string ReadyEvent = "Local\\Murmur.Updated." + Program.UserKey();   // tests use their own

        internal static void Finish()
        {
            UpdateInstaller installer = Pending;
            if (installer == null) return;
            Pending = null;
            AppLog log = new AppLog(Path.Combine(AppDataLocation.Root, "app", "murmur.log"));
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyEvent))
                installer.Restart(ready, UpdateInstaller.StartTimeoutMs, log.Info);
        }
    }

    // The tray's side of updates: what it lends to UpdateService.
    internal sealed partial class TrayApp
    {
        private UpdateService _updates;
        private GhCli _gh;
        private System.Windows.Forms.Timer _updateTimer;

        // The last thing Start does, so the signal means that this tray is really up.
        private void StartUpdates(string[] args)
        {
            _gh = new GhCli();
            string executable = Assembly.GetExecutingAssembly().Location;
            _updates = new UpdateService(new UpdateService.Host
            {
                CurrentVersion = AboutPane.Version(),
                Installed = String.Equals(executable, Path.Combine(SelfInstall.InstallDirectory, "Murmur.exe"), StringComparison.OrdinalIgnoreCase),
                InstallFolder = SelfInstall.InstallDirectory,
                StatePath = Path.Combine(_dataDir, "update.ini"),
                Releases = new Releases(_gh.Run),
                Installer = new UpdateInstaller(SelfInstall.InstallDirectory),
                Background = delegate(Action work) { ThreadPool.QueueUserWorkItem(delegate { work(); }); },
                Post = delegate(Action action) { Post(delegate { if (!_disposed) action(); }); },
                Busy = UpdateBusyReason,
                CloseSettings = SettingsProgram.CloseOpenWindow,
                Online = NetworkInterface.GetIsNetworkAvailable,
                UtcNow = delegate { return DateTime.UtcNow; },
                Notify = delegate(string title, string text) { if (_tray != null) _tray.Notify(title, text); },
                OpenReleases = OpenReleases,
                Restart = RestartForUpdate,
                Log = _log.Info,
            });
            // Posted: Settings' message returns at once.
            if (_messages != null) _messages.UpdateNow = delegate { Post(delegate { _updates.UpdateNow(); }); };
            _updateTimer = new System.Windows.Forms.Timer { Interval = (int)UpdateService.FirstTick.TotalMilliseconds };
            _updateTimer.Tick += delegate
            {
                _updateTimer.Interval = (int)UpdateService.TickEvery.TotalMilliseconds;
                _updates.Tick();
            };
            _updateTimer.Start();
            if (StartupArguments.IsAfterUpdate(args)) ReportUpdate(args[0] == StartupArguments.UpdatedSwitch);
        }

        private void ReportUpdate(bool updated)
        {
            if (updated)
            {
                try { using (EventWaitHandle ready = EventWaitHandle.OpenExisting(UpdateRestart.ReadyEvent)) ready.Set(); }
                catch (Exception error) { _log.Info("No update is waiting for this start (" + error.GetType().Name + ")."); }
            }
            _log.Info(updated ? "Updated to Murmur " + AboutPane.Version() + "." : "The update did not start, so Murmur " + AboutPane.Version() + " is running again.");
            // After Start's icon refresh, which would take the notice away with the old icon.
            System.Windows.Forms.Timer later = new System.Windows.Forms.Timer { Interval = 3000 };
            later.Tick += delegate
            {
                later.Dispose();
                if (_disposed) return;
                if (updated) _tray.Notify("Updated to Murmur " + AboutPane.Version(), "Murmur is ready.");
                else _tray.Notify("Murmur wasn't updated", "The new version didn't start, so Murmur " + AboutPane.Version() + " is running again.");
            };
            later.Start();
        }

        private string UpdateBusyReason()
        {
            bool dictation = _takeId != 0 || _stopping || _queuedStart || DeliveryPending || _returnTimer != null
                || _retryRunning || Volatile.Read(ref _extraTranscriptions) > 0;
            return UpdateBusy.Describe(dictation, IsMeetingRecording, IsMeetingFinishing,
                _installProcess != null || AccountBusy(), _trayDialog != null, UpdateBusy.IsHeld);
        }

        // A dictation or meeting started now would be cut off by the restart.
        private bool RefusedForUpdate()
        {
            if (_updates == null || !_updates.Installing) return false;
            if (_tray != null) _tray.Notify("Murmur is updating", "It restarts in a moment. Try again then.");
            return true;
        }

        // The files are swapped: quit as usual (this ends the speech worker), then Main starts the new version.
        private void RestartForUpdate()
        {
            UpdateRestart.Pending = new UpdateInstaller(SelfInstall.InstallDirectory);
            System.Windows.Forms.Application.ExitThread();
        }

        private void OpenReleases()
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(AboutPane.LatestReleaseUrl) { UseShellExecute = true })) { }
            }
            catch (Exception error)
            {
                _log.Error("Could not open the releases page.", error);
                if (_tray != null) _tray.Notify("Murmur", "Could not open the GitHub releases page.");
            }
        }

        private void StopUpdates()
        {
            if (_updateTimer != null) { _updateTimer.Dispose(); _updateTimer = null; }
            if (_gh != null) _gh.Dispose(); // ends a running gh
        }
    }
}
