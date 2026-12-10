using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Murmur.App.Update
{
    // `Murmur.exe --apply-update <oldPid> <installedExePath> <expectedSha256>`, run from the verified
    // download in <install>\updates\<version>\. It waits for the tray to exit, re-verifies itself,
    // writes its bytes to Murmur.next.exe and File.Replace's it over Murmur.exe, keeping
    // Murmur.previous.exe as the one backup. Then it starts the installed copy. On any failure it
    // restores the backup and restarts the old version. It creates no other files.
    public static class UpdateApplyArguments
    {
        public const string Switch = "--apply-update";

        public static bool IsApplyUpdate(string[] args)
        {
            return args != null && args.Length >= 1 && args[0] == Switch;
        }

        public static bool TryParse(string[] args, out int pid, out string installedExe, out string sha256)
        {
            pid = 0; installedExe = null; sha256 = null;
            if (args == null || args.Length != 4 || args[0] != Switch) return false;
            if (!Int32.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0) return false;
            if (String.IsNullOrEmpty(args[2]) || !Path.IsPathRooted(args[2])) return false;
            if (!UpdateManifest.IsSha256(args[3])) return false;
            installedExe = Path.GetFullPath(args[2]);
            sha256 = args[3];
            return true;
        }

        public static string Format(int pid, string installedExe, string sha256)
        {
            return Switch + " " + pid.ToString(CultureInfo.InvariantCulture) + " \"" + installedExe + "\" " + sha256;
        }
    }

    public sealed class UpdateApplier
    {
        public const string NextName = "Murmur.next.exe";
        public const string PreviousName = "Murmur.previous.exe";
        public const int ExitTimeoutMs = 60000;
        private readonly Action<string> _log;
        private readonly Func<int, int, bool> _waitForExit;   // (pid, timeoutMs) -> exited
        private readonly Action<string> _launch;              // starts the installed exe

        public UpdateApplier(Action<string> log, Func<int, int, bool> waitForExit, Action<string> launch)
        {
            _log = log;
            _waitForExit = waitForExit;
            _launch = launch;
        }

        public bool Apply(int oldPid, string installedExe, string expectedSha256, string sourceExe)
        {
            _log("Update: waiting for the previous Murmur to exit.");
            if (!_waitForExit(oldPid, ExitTimeoutMs))
            {
                _log("Update failed: the previous Murmur did not exit. Nothing was changed.");
                return false; // it is still running; leave it alone
            }
            string folder = Path.GetDirectoryName(installedExe);
            string next = Path.Combine(folder, NextName);
            string previous = Path.Combine(folder, PreviousName);
            bool replaced = false;
            try
            {
                byte[] bytes = File.ReadAllBytes(sourceExe);
                if (!String.Equals(UpdateClient.Sha256Hex(bytes), expectedSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("the update file changed after it was verified");
                if (!File.Exists(installedExe)) throw new FileNotFoundException("the installed Murmur.exe is missing");
                WriteFresh(next, bytes);
                Retry(delegate { File.Replace(next, installedExe, previous); });
                replaced = true;
                if (!String.Equals(UpdateClient.Sha256Hex(File.ReadAllBytes(installedExe)), expectedSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("the installed file doesn't match the update");
                _launch(installedExe);
                _log("Update installed; started the new version.");
                return true;
            }
            catch (Exception error)
            {
                _log("Update failed: " + error.Message + (replaced ? " Restoring the previous version." : " Nothing was changed."));
                // A failed File.Replace can leave Murmur.exe already renamed to the backup name.
                if (replaced || (!File.Exists(installedExe) && File.Exists(previous))) Restore(installedExe, next, previous);
                TryDelete(next);
                try { _launch(installedExe); }
                catch (Exception launchError) { _log("Could not restart Murmur: " + launchError.Message); }
                return false;
            }
        }

        private void Restore(string installedExe, string next, string previous)
        {
            try
            {
                WriteFresh(next, File.ReadAllBytes(previous));
                Retry(delegate { File.Replace(next, installedExe, null); });
                _log("Restored the previous version.");
            }
            catch (Exception error)
            {
                _log("Could not restore the previous version: " + error.Message + " A copy remains at " + PreviousName + ".");
            }
        }

        // Fresh bytes (not a file copy): no download zone mark, normal permissions of the folder.
        private static void WriteFresh(string path, byte[] bytes)
        {
            if (File.Exists(path)) File.Delete(path);
            File.WriteAllBytes(path, bytes);
        }

        // Antivirus scanners briefly hold new executables open.
        private static void Retry(Action action)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { action(); return; }
                catch (IOException) { if (attempt >= 4) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= 4) throw; }
                Thread.Sleep(250 << attempt);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }
    }
}
