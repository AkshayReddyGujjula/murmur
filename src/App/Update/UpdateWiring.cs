using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Murmur.App.Core;
using Murmur.App.Update;

namespace Murmur.App
{
    // Composition for updates (like MeetingWiring): connects the Update module to the tray, the
    // install folder, the data folder and the log. Program.cs calls only these members.
    internal static class UpdateWiring
    {
        internal static string StatePath { get { return Path.Combine(AppDataLocation.Root, "app", "update.ini"); } }

        // The embedded VERSION resource (scripts/build.mjs), or null for builds without one.
        internal static string RunningVersion()
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PeResources.VersionResource))
                {
                    if (stream == null) return null;
                    using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false))) return reader.ReadToEnd().Trim();
                }
            }
            catch (Exception) { return null; }
        }

        internal static UpdateService CreateService(AppLog log, Action<Action> post, Action<string, string> notify,
            Func<string> busyReason, Action exit)
        {
            string version = RunningVersion();
            UpdateServiceOptions options = new UpdateServiceOptions
            {
                CurrentVersion = version,
                ExecutablePath = Assembly.GetExecutingAssembly().Location,
                InstallDirectory = SelfInstall.InstallDirectory,
                StatePath = StatePath,
                Http = new WebUpdateHttp(version),
                Key = ReleaseKey.Parameters(),
                Post = post,
                ScheduleOnce = ScheduleOnce,
                BusyReason = busyReason,
                Log = delegate(string line) { log.Info(line); },
                Ui = new UpdateDialogs(notify),
                Exit = exit,
            };
            return new UpdateService(options);
        }

        // A one-shot WinForms timer on the UI thread; disposing it cancels.
        internal static IDisposable ScheduleOnce(TimeSpan delay, Action action)
        {
            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
            timer.Interval = (int)Math.Max(1, Math.Min(Int32.MaxValue, delay.TotalMilliseconds));
            timer.Tick += delegate
            {
                timer.Stop();
                timer.Dispose();
                action();
            };
            timer.Start();
            return timer;
        }

        // Murmur.exe --apply-update <oldPid> <installedExe> <sha256>: only replaces the real installed
        // Murmur.exe, only when this process runs from <install>\updates\, and only with bytes that
        // UpdateApplier verified against the signed manifest beside them (the sha256 is not trusted).
        internal static int RunApply(string[] args)
        {
            int pid;
            string installed, sha256;
            if (!UpdateApplyArguments.TryParse(args, out pid, out installed, out sha256)) return 2;
            string directory = Path.GetFullPath(SelfInstall.InstallDirectory).TrimEnd('\\');
            string self = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            if (!String.Equals(installed, Path.Combine(directory, "Murmur.exe"), StringComparison.OrdinalIgnoreCase)) return 2;
            if (!self.StartsWith(Path.Combine(directory, "updates") + "\\", StringComparison.OrdinalIgnoreCase)) return 2;
            AppLog log = new AppLog(LogPath(directory));
            UpdateApplier applier = new UpdateApplier(ReleaseKey.Parameters(),
                delegate(string line) { log.Info(line); },
                WaitForExit,
                delegate(string exe)
                {
                    ProcessStartInfo info = new ProcessStartInfo(exe, StartupArguments.BackgroundSwitch);
                    info.UseShellExecute = false;
                    info.WorkingDirectory = Path.GetDirectoryName(exe);
                    using (Process.Start(info)) { }
                });
            return applier.Apply(pid, installed, sha256, self) ? 0 : 1;
        }

        // The installed copy's log: <data>\app\murmur.log, honouring data-location.txt.
        private static string LogPath(string installDirectory)
        {
            try
            {
                string location = Path.Combine(installDirectory, "data-location.txt");
                string configured = File.Exists(location) ? File.ReadAllText(location) : null;
                return Path.Combine(AppDataLocation.Resolve(installDirectory, configured), "app", "murmur.log");
            }
            catch (Exception) { return null; }
        }

        private static bool WaitForExit(int pid, int timeoutMs)
        {
            Process process;
            try { process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return true; } // already gone
            using (process)
            {
                try { return process.WaitForExit(timeoutMs); }
                catch (Exception) { return false; }
            }
        }
    }
}
