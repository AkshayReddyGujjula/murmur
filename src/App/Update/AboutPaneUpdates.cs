using System;
using System.Globalization;
using System.Reflection;
using System.Windows.Forms;
using Murmur.App.Update;

namespace Murmur.App.Settings
{
    // The About pane's Updates section. Settings never downloads or installs: it asks the tray
    // through Murmur.UpdateCheck / Murmur.UpdateInstall and shows what the tray saved in update.ini.
    internal sealed partial class AboutPane
    {
        private Label _updateStatus;
        private Button _updateInstall;
        private Timer _updateWatch;
        private DateTime? _updateCheckedBefore;
        private int _updateWatchTicks;

        private void BuildUpdates()
        {
            Section("Updates");
            string path = UpdateWiring.StatePath;
            UpdateState state = UpdateState.Load(path);
            CheckBox auto = Check("Check for updates automatically", delegate(bool on)
            {
                UpdateState.Update(path, delegate(UpdateState s) { s.AutoCheck = on; });
                Host.ShowSaved();
            });
            auto.Checked = state.AutoCheck;
            Button check = MakeButton("Check for updates", delegate { RequestUpdate(SettingsIpc.UpdateCheck); });
            _updateInstall = MakeButton("Install update", delegate
            {
                if (MessageBox.Show(this, _updateInstall.Text + "? Murmur closes, updates itself and starts again.", SettingsProgram.WindowTitle,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    RequestUpdate(SettingsIpc.UpdateInstall);
            });
            Row(null, check, _updateInstall);
            _updateStatus = Note("");
            if (!UpdateService.IsInstalledCopy(Assembly.GetExecutingAssembly().Location, SelfInstall.InstallDirectory))
                Note("Updates are only available for installed copies. This copy runs from its own folder.");
            _updateWatch = new Timer { Interval = 1000 };
            _updateWatch.Tick += delegate { WatchUpdate(); };
            VisibleChanged += delegate { if (Visible) ShowUpdateState(); };
            Disposed += delegate { _updateWatch.Dispose(); };
            ShowUpdateState();
        }

        private void RequestUpdate(string message)
        {
            _updateCheckedBefore = UpdateState.Load(UpdateWiring.StatePath).LastCheckUtc;
            if (!SettingsIpc.Post(message, IntPtr.Zero))
            {
                _updateStatus.Text = "Murmur isn't running. Start Murmur, then try again.";
                return;
            }
            if (message == SettingsIpc.UpdateInstall)
            {
                _updateStatus.Text = "Murmur is installing the update. It restarts when it's done.";
                return;
            }
            _updateStatus.Text = UpdateService.CheckingText + " Murmur shows the result.";
            _updateWatchTicks = 0;
            _updateWatch.Start();
        }

        // Runs only while a requested check is outstanding, for at most 90 seconds.
        private void WatchUpdate()
        {
            UpdateState state = UpdateState.Load(UpdateWiring.StatePath);
            bool done = state.LastCheckUtc != _updateCheckedBefore && state.LastResult != UpdateService.CheckingText;
            if (!done && ++_updateWatchTicks < 90) return;
            _updateWatch.Stop();
            ShowUpdateState();
        }

        private void ShowUpdateState()
        {
            if (_updateStatus == null) return;
            UpdateState state = UpdateState.Load(UpdateWiring.StatePath);
            string current = Version();
            if (!state.LastCheckUtc.HasValue) _updateStatus.Text = "Murmur " + current + ". Not checked yet.";
            else
                _updateStatus.Text = "Murmur " + current + ". Last checked " +
                    state.LastCheckUtc.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) +
                    (String.IsNullOrEmpty(state.LastResult) ? "." : ": " + state.LastResult);
            SemanticVersion running, available;
            bool newer = SemanticVersion.TryParse(current, out running) && SemanticVersion.TryParse(state.AvailableVersion, out available)
                && available.CompareTo(running) > 0;
            _updateInstall.Visible = newer;
            if (newer) _updateInstall.Text = "Install Murmur " + state.AvailableVersion;
        }
    }
}
