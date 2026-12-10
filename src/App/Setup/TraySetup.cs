using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Murmur.App.Engine;
using Murmur.App.Setup;

namespace Murmur.App
{
    // The tray's side of first-run setup. The wizard is its own process (Murmur.exe --setup); the
    // tray decides when to open it on its own and runs the Claude steps that need the tray's
    // owned profile (status check, installer, sign-in), because only the tray may touch it.
    internal sealed partial class TrayApp
    {
        private bool _settingsFileExisted, _usedBefore;   // read in the constructor, before any write

        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        // Start calls this before its own Claude checks. True when the wizard opens: it then
        // explains the Claude install and sign-in itself, so the tray's first-run dialogs stay away.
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
            _autoSignInTried = _autoSetupTried = true;
            // Start skips CheckSignIn while the wizard is open, but its quiet half still runs here:
            // it creates the owned profile on this thread before the engine warms up (as
            // CheckSignIn does), and a signed-out profile keeps Auto on the local engine.
            if (ClaudeAllowed && File.Exists(_claudePath))
                QueryClaudeAuth(delegate(ClaudeStatus status) { if (status == ClaudeStatus.SignedOut) _claudeHealth.Block(DictationEngine.SignInMessage); });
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

        // Murmur.SetupRequest from the wizard. Only a window of a process with this image name
        // may ask; anything else is ignored.
        private void OnSetupRequest(int action, IntPtr window)
        {
            if (_disposed || !SetupIpc.IsKnownAction(action) || !IsOwnWindow(window)) return;
            _autoSignInTried = _autoSetupTried = true; // the wizard is guiding the user now
            if (action == SetupIpc.CheckClaude) CheckClaudeForSetup(window);
            else if (action == SetupIpc.InstallClaude)
            {
                if (!File.Exists(_claudePath) && _installProcess == null) StartClaudeInstall();
                CheckClaudeForSetup(window);
            }
            else if (File.Exists(_claudePath)) RequestAccount(action == SetupIpc.SignIn);
            else ReplySetup(window, ClaudeStatus.NotInstalled);
        }

        private void CheckClaudeForSetup(IntPtr window)
        {
            if (!File.Exists(_claudePath)) { ReplySetup(window, _installProcess != null ? ClaudeStatus.Installing : ClaudeStatus.NotInstalled); return; }
            if (AccountBusy()) { ReplySetup(window, ClaudeStatus.Busy); return; }
            QueryClaudeAuth(delegate(ClaudeStatus status)
            {
                if (status == ClaudeStatus.SignedOut) _claudeHealth.Block(DictationEngine.SignInMessage);
                _log.Info("Setup asked for Claude status: " + status + ".");
                ReplySetup(window, status);
            });
        }

        private static void ReplySetup(IntPtr window, ClaudeStatus status)
        {
            uint id = Murmur.App.Settings.SettingsIpc.Id(SetupIpc.ClaudeStatusReply);
            if (id != 0 && IsWindow(window)) PostMessage(window, id, new IntPtr((int)status), IntPtr.Zero);
        }

        private static bool IsOwnWindow(IntPtr window)
        {
            if (window == IntPtr.Zero || !IsWindow(window)) return false;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            try
            {
                using (Process owner = Process.GetProcessById((int)pid))
                using (Process self = Process.GetCurrentProcess())
                    return String.Equals(owner.ProcessName, self.ProcessName, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        // `claude auth status` against Murmur's own profile, on a pool thread; done runs on the UI
        // thread. The session is created here, before any engine warm-up, so two threads never
        // initialize a fresh profile at once.
        private void QueryClaudeAuth(Action<ClaudeStatus> done)
        {
            string claude = _claudePath;
            Murmur.App.Engine.ProfileSession created;
            try { created = new Murmur.App.Engine.ProfileSession(); }
            catch (Exception error) { _log.Error("Sign-in check failed.", error); Post(delegate { done(ClaudeStatus.Unknown); }); return; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                ClaudeStatus status = ClaudeStatus.Unknown;
                try
                {
                    using (Murmur.App.Engine.ProfileSession session = created)
                    {
                        ProcessStartInfo info = new ProcessStartInfo(claude, "auth status");
                        info.UseShellExecute = false;
                        info.CreateNoWindow = true;
                        info.RedirectStandardOutput = true;
                        info.WorkingDirectory = session.Workspace;
                        foreach (KeyValuePair<string, string> entry in session.Environment)
                            if (entry.Value == null) info.EnvironmentVariables.Remove(entry.Key);
                            else info.EnvironmentVariables[entry.Key] = entry.Value;
                        using (Process check = Process.Start(info))
                        {
                            System.Threading.Tasks.Task<string> output = check.StandardOutput.ReadToEndAsync();
                            if (!check.WaitForExit(20000)) { try { check.Kill(); } catch (Exception) { } }
                            else if (output.Wait(2000)) status = ClaudeAuth.Parse(check.ExitCode, output.Result);
                        }
                    }
                }
                catch (Exception error) { _log.Error("Sign-in check failed.", error); }
                Post(delegate { done(status); });
            });
        }
    }
}
