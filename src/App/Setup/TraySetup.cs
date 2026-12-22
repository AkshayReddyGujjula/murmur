using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Murmur.App.Setup;

namespace Murmur.App
{
    // The tray's side of first-run setup. The wizard is its own process (Murmur.exe --setup); the
    // tray decides when to open it on its own.
    internal sealed partial class TrayApp
    {
        private bool _settingsFileExisted, _usedBefore;   // read in the constructor, before any write

        // True when the wizard opens.
        private bool OfferSetupOnStart()
        {
            FirstRunAction action = FirstRun.Decide(_settingsFileExisted, _usedBefore, _settings);
            if (action == FirstRunAction.MarkCompleted)
            {
                _settings.SetupCompleted = true;
                Save();
                _log.Info("Existing install without settings.ini: setup marked as done.");
                return false;
            }
            if (action != FirstRunAction.Offer) return false;
            _settings.SetupPrompts++;
            Save();
            _log.Info("Opening first-run setup (offer " + _settings.SetupPrompts + " of " + FirstRun.MaxPrompts + ").");
            OpenSetup();
            return true;
        }

        private void OpenSetup()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, StartupArguments.SetupSwitch);
                info.UseShellExecute = false;
                info.WorkingDirectory = _dataDir;
                using (Process.Start(info)) { }
            }
            catch (Exception error)
            {
                _log.Error("Could not open setup.", error);
                if (_tray != null) _tray.Notify("Murmur", "Could not open setup.");
            }
        }
    }
}
