using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace Murmur.App.Update
{
    // `Murmur.exe --apply-update <oldPid> <installedExePath> <expectedSha256>`, run from the verified
    // download in <install>\updates\<version>\. Any same-user process can start it with any
    // arguments, so it trusts none of them: BEFORE waiting for the tray to exit it reads its own
    // bytes once, verifies the signed Murmur-update.json saved beside it against ReleaseKey, and
    // requires a stable version newer than the installed Murmur.exe. After the wait it writes those
    // in-memory bytes (never re-reading the source) to Murmur.next.exe and replaces Murmur.exe with
    // it, keeping Murmur.previous.exe as the one backup. Then it starts the installed copy. On any
    // failure it restores the backup (only if it matches what was installed) and restarts the old
    // version. It creates no other files.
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
        public const int ExtraExitTimeoutMs = 60000;   // one more wait before giving up
        private readonly RSAParameters? _key;
        private readonly Action<string> _log;
        private readonly Func<int, int, bool> _waitForExit;   // (pid, timeoutMs) -> exited
        private readonly Action<string> _launch;              // starts the installed exe

        // File operations, replaceable by tests to simulate partial failures.
        internal Action<string, string, string> ReplaceFile = File.Replace;   // (replacement, destination, backup or null)
        internal Action<string, string> MoveFile = File.Move;
        internal Action<int> Sleep = Thread.Sleep;

        // key null = this build has no release key: every apply is refused.
        public UpdateApplier(RSAParameters? key, Action<string> log, Func<int, int, bool> waitForExit, Action<string> launch)
        {
            _key = key;
            _log = log;
            _waitForExit = waitForExit;
            _launch = launch;
        }

        public bool Apply(int oldPid, string installedExe, string expectedSha256, string sourceExe)
        {
            byte[] bytes = null;
            string refused = null;
            try { bytes = VerifySource(installedExe, expectedSha256, sourceExe); }
            catch (Exception error) { refused = error.Message; }

            _log("Update: waiting for the previous Murmur to exit.");
            if (!_waitForExit(oldPid, ExitTimeoutMs))
            {
                _log("Update: the previous Murmur has not exited after 60 s; waiting up to 60 s more.");
                if (!_waitForExit(oldPid, ExtraExitTimeoutMs))
                {
                    // Nothing was replaced. Start the installed copy in the background so Murmur doesn't
                    // just disappear; if the old tray is somehow still alive, the new one sees its
                    // single-instance mutex and exits quietly.
                    _log("Update failed: the previous Murmur did not exit. Nothing was changed; restarting Murmur.");
                    TryLaunch(installedExe);
                    return false;
                }
            }
            if (refused != null)
            {
                _log("Update refused: " + refused + " Nothing was changed.");
                TryLaunch(installedExe);
                return false;
            }

            string sha256 = UpdateClient.Sha256Hex(bytes);
            string folder = Path.GetDirectoryName(installedExe);
            string next = Path.Combine(folder, NextName);
            string previous = Path.Combine(folder, PreviousName);
            string previousSha = null;
            bool replaced = false;
            try
            {
                if (!File.Exists(installedExe)) throw new FileNotFoundException("the installed Murmur.exe is missing");
                previousSha = UpdateClient.Sha256Hex(ReadShared(installedExe, UpdateManifest.MaxSetupBytes));
                WriteFresh(next, bytes);
                Retry(delegate
                {
                    if (File.Exists(installedExe)) ReplaceFile(next, installedExe, previous);
                    // An earlier attempt failed after renaming Murmur.exe to the backup name.
                    else if (IsBackup(previous, previousSha)) MoveFile(next, installedExe);
                    else throw new InvalidDataException("Murmur.exe is missing and its backup doesn't match it");
                });
                replaced = true;
                if (!String.Equals(UpdateClient.Sha256Hex(ReadShared(installedExe, UpdateManifest.MaxSetupBytes)), sha256, StringComparison.Ordinal))
                    throw new InvalidDataException("the installed file doesn't match the update");
                _launch(installedExe);
                _log("Update installed; started the new version.");
                return true;
            }
            catch (Exception error)
            {
                _log("Update failed: " + error.Message + (replaced ? " Restoring the previous version." : ""));
                // A failed ReplaceFile can leave Murmur.exe already renamed to the backup name.
                if (previousSha != null && (replaced || !File.Exists(installedExe))) Restore(installedExe, next, previous, previousSha);
                else _log("Nothing was changed.");
                TryDelete(next);
                TryLaunch(installedExe);
                return false;
            }
        }

        // Everything --apply-update needs, checked before waiting and from one read of each file.
        // Returns the verified update bytes; throws with a log-ready reason otherwise.
        internal byte[] VerifySource(string installedExe, string expectedSha256, string sourceExe)
        {
            if (!_key.HasValue) throw new InvalidDataException("updates are not configured in this build.");
            string install = Path.GetDirectoryName(installedExe);
            string updates = Path.Combine(install, "updates");
            string folder = Path.GetDirectoryName(sourceExe);
            if (!String.Equals(Path.GetDirectoryName(folder), updates, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(Path.GetFileName(sourceExe), UpdateManifest.SetupName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the update is not in Murmur's updates folder.");
            foreach (string path in new[] { install, updates, folder, sourceExe })
                if (UpdateClient.IsReparsePoint(path)) throw new InvalidDataException("an update file or folder is a link.");

            byte[] bytes = ReadShared(sourceExe, UpdateManifest.MaxSetupBytes);
            byte[] manifestBytes = ReadShared(Path.Combine(folder, UpdateManifest.ManifestName), UpdateManifest.MaxManifestBytes);
            byte[] signature = ReadShared(Path.Combine(folder, UpdateManifest.SignatureName), 4096);
            if (!UpdateSignature.Verify(manifestBytes, signature, _key.Value)) throw new InvalidDataException("the update's signature is not valid.");
            UpdateManifest manifest = UpdateManifest.Parse(manifestBytes);
            SemanticVersion version, installed;
            if (!String.Equals(manifest.ProductName, UpdateManifest.Product, StringComparison.Ordinal)
                || !String.Equals(manifest.File, UpdateManifest.SetupName, StringComparison.Ordinal)
                || !SemanticVersion.TryParse(manifest.Version, out version) || version.IsPrerelease)
                throw new InvalidDataException("the signed manifest is not a stable Murmur release.");
            if (!String.Equals(Path.GetFileName(folder), manifest.Version, StringComparison.Ordinal))
                throw new InvalidDataException("the update is not in its version's folder.");
            if (bytes.LongLength != manifest.Size || !String.Equals(UpdateClient.Sha256Hex(bytes), manifest.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("the update doesn't match its signed size and SHA-256.");
            if (!String.Equals(expectedSha256, manifest.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("the update doesn't match the hash it was started with.");
            if (!String.Equals(UpdateClient.EmbeddedVersion(bytes), manifest.Version, StringComparison.Ordinal))
                throw new InvalidDataException("the update is not Murmur " + manifest.Version + ".");
            if (!SemanticVersion.TryParse(UpdateClient.EmbeddedVersion(ReadShared(installedExe, UpdateManifest.MaxSetupBytes)), out installed)
                || version.CompareTo(installed) <= 0)
                throw new InvalidDataException("the update is not newer than the installed Murmur.");
            return bytes;
        }

        private bool IsBackup(string previous, string previousSha)
        {
            try { return File.Exists(previous) && String.Equals(UpdateClient.Sha256Hex(ReadShared(previous, UpdateManifest.MaxSetupBytes)), previousSha, StringComparison.Ordinal); }
            catch (Exception) { return false; }
        }

        // Never restores a backup that isn't byte-for-byte the Murmur.exe this run replaced.
        private void Restore(string installedExe, string next, string previous, string previousSha)
        {
            try
            {
                byte[] old = File.Exists(previous) ? ReadShared(previous, UpdateManifest.MaxSetupBytes) : null;
                if (old == null || !String.Equals(UpdateClient.Sha256Hex(old), previousSha, StringComparison.Ordinal))
                {
                    _log("Could not restore the previous version: " + PreviousName + " is missing or doesn't match the version that was installed.");
                    return;
                }
                WriteFresh(next, old);
                Retry(delegate
                {
                    if (File.Exists(installedExe)) ReplaceFile(next, installedExe, null);
                    else MoveFile(next, installedExe);
                });
                _log("Restored the previous version.");
            }
            catch (Exception error)
            {
                _log("Could not restore the previous version: " + error.Message + " A copy remains at " + PreviousName + ".");
            }
        }

        private void TryLaunch(string installedExe)
        {
            try { _launch(installedExe); }
            catch (Exception launchError) { _log("Could not restart Murmur: " + launchError.Message); }
        }

        // One bounded read through a handle that lets others read but not write, rename or delete.
        private static byte[] ReadShared(string path, long maxBytes)
        {
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > maxBytes) throw new InvalidDataException(Path.GetFileName(path) + " is larger than expected.");
                byte[] bytes = new byte[stream.Length];
                for (int total = 0; total < bytes.Length; )
                {
                    int read = stream.Read(bytes, total, bytes.Length - total);
                    if (read <= 0) throw new EndOfStreamException(Path.GetFileName(path) + " was cut short.");
                    total += read;
                }
                return bytes;
            }
        }

        // Fresh bytes (not a file copy): no download zone mark, normal permissions of the folder.
        private static void WriteFresh(string path, byte[] bytes)
        {
            if (File.Exists(path)) File.Delete(path);
            File.WriteAllBytes(path, bytes);
        }

        // Antivirus scanners briefly hold new executables open.
        private void Retry(Action action)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { action(); return; }
                catch (IOException) { if (attempt >= 4) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= 4) throw; }
                Sleep(250 << attempt);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }
    }
}
