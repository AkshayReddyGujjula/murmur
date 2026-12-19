using System;
using System.IO;

namespace Murmur.App.Update
{
    // One click on "Update Murmur", and the once-a-day check. Public members run on the tray's UI
    // thread; gh runs in the background and posts back. Nothing is installed without a click.
    internal sealed class UpdateService
    {
        internal static readonly TimeSpan FirstTick = TimeSpan.FromMinutes(3), TickEvery = TimeSpan.FromHours(1), CheckEvery = TimeSpan.FromHours(24);

        // What the service needs from the tray; tests pass their own.
        internal sealed class Host
        {
            public string CurrentVersion;          // "0.3.0"; anything else is a build without a version
            public bool Installed;                 // only the installed copy may replace itself
            public string InstallFolder, StatePath;
            public Releases Releases;
            public UpdateInstaller Installer;
            public Action<Action> Background, Post;
            public Func<string> Busy;              // null, or what to do first ("Finish the dictation first")
            public Func<bool> CloseSettings;       // background; false when its window stays open
            public Func<bool> Online;
            public Func<DateTime> UtcNow;
            public Action<string, string> Notify;
            public Action OpenReleases, Restart;
            public Action<string> Log;
        }

        private readonly Host _host;
        private readonly ReleaseVersion _current;
        private ReleaseVersion _available;         // the newer version the menu offers, or null
        private string _told = "";                 // the newer version the user was told about, as in update.ini
        private DateTime _nextCheckUtc;
        private bool _updating;

        // True from just before the files are swapped until the tray has quit (or the swap failed): the
        // tray starts nothing new that the restart would cut off.
        public bool Installing { get; private set; }

        public UpdateService(Host host)
        {
            _host = host;
            _current = ReleaseVersion.Parse(host.CurrentVersion);
            ReleaseVersion known = ReleaseVersion.Parse(UpdateState.Load(host.StatePath).AvailableVersion);
            if (_current != null && known != null && known.IsNewerThan(_current)) { _available = known; _told = known.Text; }
        }

        public string MenuLabel { get { return _available == null ? "Update Murmur" : "Update to " + _available.Text; } }

        // ---- The click ----

        public void UpdateNow()
        {
            if (_updating) { _host.Notify("Update Murmur", "Murmur is already updating."); return; }
            if (_current == null || !_host.Installed)
            {
                _host.Notify("Murmur wasn't updated", "This copy of Murmur isn't the installed one, so it can't update itself. The releases page is open in your browser.");
                _host.OpenReleases();
                return;
            }
            if (IsBusy()) return;
            _updating = true;
            _host.Background(delegate
            {
                ReleaseVersion latest = null;
                byte[] bytes = null;
                UpdateException failure = null;
                try
                {
                    latest = _host.Releases.Latest();
                    if (latest.IsNewerThan(_current))
                    {
                        string title = "Updating to Murmur " + latest.Text;
                        _host.Post(delegate { _host.Notify(title, "Murmur restarts by itself when the download is done."); });
                        bytes = _host.Releases.Download(latest, Path.Combine(_host.InstallFolder, "updates"));
                    }
                }
                catch (UpdateException error) { failure = error; }
                catch (Exception error) { failure = new UpdateException(UpdateFailure.CheckFailed, error.GetType().Name); }
                _host.Post(delegate { OnDownloaded(latest, bytes, failure); });
            });
        }

        private void OnDownloaded(ReleaseVersion latest, byte[] bytes, UpdateException failure)
        {
            if (latest != null) Remember(latest);
            if (failure != null)
            {
                _updating = false;
                _host.Log("Update failed: " + failure.Failure + ", " + failure.Message + ".");
                _host.Notify("Murmur wasn't updated", Describe(failure.Failure));
                if (failure.Failure == UpdateFailure.GhMissing || failure.Failure == UpdateFailure.SignedOut || failure.Failure == UpdateFailure.NoAccess || failure.Failure == UpdateFailure.GhTooOld)
                    _host.OpenReleases();
                return;
            }
            if (bytes == null)
            {
                _updating = false;
                _host.Log("Update: nothing newer than " + _current.Text + " (latest release " + latest.Text + ").");
                _host.Notify("Murmur is up to date", "You have the newest version, " + _current.Text + ".");
                return;
            }
            if (IsBusy()) { _updating = false; return; } // something started during the download
            _host.Background(delegate
            {
                bool closed = false; // an error counts as still open
                try { closed = _host.CloseSettings(); }
                catch (Exception error) { _host.Log("Update: could not close Settings (" + error.GetType().Name + ")."); }
                _host.Post(delegate { Swap(latest, bytes, closed); });
            });
        }

        private void Swap(ReleaseVersion latest, byte[] bytes, bool settingsClosed)
        {
            if (!settingsClosed)
            {
                _updating = false;
                _host.Notify("Murmur wasn't updated", "Close the Murmur Settings window first, then update Murmur.");
                return;
            }
            if (IsBusy()) { _updating = false; return; }
            Installing = true;
            _host.Background(delegate
            {
                Exception failure = null;
                try { _host.Installer.Install(bytes); }
                catch (Exception error) { failure = error; }
                _host.Post(delegate { OnInstalled(latest, failure); });
            });
        }

        private void OnInstalled(ReleaseVersion latest, Exception failure)
        {
            if (failure != null)
            {
                _updating = false;
                Installing = false;
                _host.Log("Update failed: could not replace Murmur.exe (" + failure.GetType().Name + ").");
                _host.Notify("Murmur wasn't updated", _host.Installer.ExeExists
                    ? "Murmur couldn't replace its program file, so nothing was changed. Try again, or restart your PC first."
                    : "Murmur's program file is missing. Choose Update Murmur again before you quit Murmur, or it won't start next time.");
                return;
            }
            _host.Log("Update: installed Murmur " + latest.Text + "; restarting.");
            _host.Restart();   // _updating and Installing stay set: this tray is leaving
        }

        private bool IsBusy()
        {
            string first = _host.Busy();
            if (first == null) return false;
            _host.Log("Update refused: Murmur is busy.");
            _host.Notify("Murmur wasn't updated", first + ", then update Murmur.");
            return true;
        }

        internal static string Describe(UpdateFailure failure)
        {
            switch (failure)
            {
                case UpdateFailure.GhMissing: return "Updating needs the GitHub CLI (gh), which isn't installed on this PC. The releases page is open in your browser.";
                case UpdateFailure.SignedOut: return "The GitHub CLI (gh) isn't signed in on this PC: run \"gh auth login\" once. The releases page is open in your browser.";
                case UpdateFailure.NoAccess: return "The GitHub account signed in to gh on this PC can't see Murmur's releases. The releases page is open in your browser.";
                case UpdateFailure.GhTooOld: return "The GitHub CLI (gh) on this PC is too old to update Murmur: update gh, then try again. The releases page is open in your browser.";
                case UpdateFailure.Offline: return "Murmur couldn't reach GitHub. Check your internet connection, then try again.";
                case UpdateFailure.TimedOut: return "GitHub took too long to answer. Try again in a moment.";
                case UpdateFailure.DownloadFailed: return "The new version couldn't be downloaded. Try again later.";
                case UpdateFailure.BadDownload: return "The downloaded file was damaged or wrong, so nothing was changed. Try again later.";
                default: return "Murmur couldn't check for a new version. Try again later.";
            }
        }

        // ---- Once a day ----

        // Runs a few minutes after start and then hourly; asks GitHub at most once in 24 hours.
        // (A single 24-hour timer would drift on a laptop that sleeps.)
        public void Tick()
        {
            if (_updating || _current == null || !_host.Installed) return;
            DateTime now = _host.UtcNow();
            if (now < _nextCheckUtc && _nextCheckUtc - now <= CheckEvery) return; // further away: the clock was set back
            if (!UpdateState.Load(_host.StatePath).AutoCheck || !_host.Online()) return;
            _nextCheckUtc = now + CheckEvery;
            _host.Background(delegate
            {
                ReleaseVersion latest = null;
                UpdateException failure = null;
                try { latest = _host.Releases.Latest(); }
                catch (UpdateException error) { failure = error; }
                catch (Exception error) { failure = new UpdateException(UpdateFailure.CheckFailed, error.GetType().Name); }
                _host.Post(delegate { OnChecked(latest, failure); });
            });
        }

        private void OnChecked(ReleaseVersion latest, UpdateException failure)
        {
            if (failure != null)
            {
                _host.Log("Daily update check failed: " + failure.Failure + ", " + failure.Message + ".");
                if (failure.Failure == UpdateFailure.Offline) _nextCheckUtc = _host.UtcNow(); // the next tick tries again
                return;
            }
            _host.Log("Daily update check: the latest release is " + latest.Text + ".");
            if (!_updating && latest.IsNewerThan(_current) && latest.Text != _told && _host.Busy() != null)
            {
                _available = latest; // the menu offers it now; the first tick that finds Murmur free tells the user
                _nextCheckUtc = _host.UtcNow();
                return;
            }
            if (Remember(latest) && !_updating)
                _host.Notify("Murmur " + latest.Text + " is available", "To install it, click the Murmur icon and choose " + MenuLabel + ".");
        }

        // Keeps the menu label and update.ini in step with the latest release. True the first time
        // a newer version is seen, also across restarts.
        private bool Remember(ReleaseVersion latest)
        {
            _available = latest.IsNewerThan(_current) ? latest : null;
            string now = _available == null ? "" : _available.Text;
            if (now == _told) return false;
            _told = now;
            UpdateState.Change(_host.StatePath, delegate(UpdateState state) { state.AvailableVersion = now; });
            return now.Length > 0;
        }
    }
}
