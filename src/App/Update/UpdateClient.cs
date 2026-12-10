using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;

namespace Murmur.App.Update
{
    public enum UpdateCheckStatus { UpToDate, Available, Failed }

    public sealed class UpdateCheckResult
    {
        public UpdateCheckStatus Status;
        public ReleaseInfo Release;   // set when Available
        public string Message;        // short, no personal data; for Failed it is the reason
    }

    // A verified download, held open with FileShare.Read: while held, nobody can write, rename or
    // delete it (or rename its folders), so the file that starts is the file that was verified.
    public sealed class PreparedUpdate : IDisposable
    {
        public string Version;
        public string ExePath;
        public string Sha256;
        internal UpdateManifest Manifest;
        internal FileStream Handle;

        // Checks the held file again just before it starts (e.g. after waiting for a dictation).
        public void Reverify()
        {
            if (Handle == null || !UpdateClient.IsVerified(Handle, Manifest))
                throw new UpdateRejectedException("The downloaded update changed after it was verified.");
        }

        public void Dispose()
        {
            if (Handle != null) { Handle.Dispose(); Handle = null; }
        }
    }

    // Raised for any reason an update must not be installed. The message is shown to the user.
    public sealed class UpdateRejectedException : Exception
    {
        public UpdateRejectedException(string message) : base(message) { }
    }

    public sealed class UpdateClient
    {
        public const string LatestReleaseUrl = "https://api.github.com/repos/" + ReleaseInfo.Repository + "/releases/latest";
        private const long MaxReleaseJsonBytes = 1024 * 1024;
        private readonly UpdateFetcher _fetcher;
        private readonly RSAParameters? _key;

        // File operations, replaceable by tests to simulate an antivirus scanner holding the file.
        internal Action<string, string> MoveFile = File.Move;
        internal Action<int> Sleep = System.Threading.Thread.Sleep;

        // key null = this build has no release key: checks work, installs fail closed.
        public UpdateClient(IUpdateHttp http, RSAParameters? key)
        {
            _fetcher = new UpdateFetcher(http);
            _key = key;
        }

        public bool CanInstall { get { return _key.HasValue; } }

        // Never throws: offline, HTTP errors, rate limits and bad JSON become Failed.
        public UpdateCheckResult Check(SemanticVersion current)
        {
            UpdateCheckResult result = new UpdateCheckResult();
            try
            {
                ReleaseInfo release = ReleaseInfo.Parse(_fetcher.Get(LatestReleaseUrl, "application/vnd.github+json", MaxReleaseJsonBytes));
                // GitHub's prerelease flag is not signed: a prerelease version is never offered either.
                if (release.Draft || release.Prerelease || release.Version.IsPrerelease || release.Version.CompareTo(current) <= 0)
                {
                    result.Status = UpdateCheckStatus.UpToDate;
                    result.Message = "You're up to date.";
                }
                else
                {
                    result.Status = UpdateCheckStatus.Available;
                    result.Release = release;
                    result.Message = "Murmur " + release.Version + " is available.";
                }
            }
            catch (UpdateHttpException error)
            {
                // /releases/latest answers 404 while the repository has no stable release.
                result.Status = error.Status == 404 ? UpdateCheckStatus.UpToDate : UpdateCheckStatus.Failed;
                result.Message = error.Status == 404 ? "You're up to date." : error.Message;
            }
            catch (InvalidDataException error) { Fail(result, error.Message); }
            catch (WebException) { Fail(result, "Couldn't reach GitHub. Check your internet connection."); }
            catch (IOException) { Fail(result, "Couldn't reach GitHub. Check your internet connection."); }
            catch (FormatException) { Fail(result, "GitHub sent an unexpected answer."); }
            return result;
        }

        private static void Fail(UpdateCheckResult result, string message)
        {
            result.Status = UpdateCheckStatus.Failed;
            result.Message = message;
        }

        // Downloads and verifies the update into <updatesRoot>\<version>\Murmur-Setup.exe.
        // Every check must pass or UpdateRejectedException is thrown and the file is not kept.
        public PreparedUpdate Prepare(ReleaseInfo release, SemanticVersion current, string updatesRoot)
        {
            if (!_key.HasValue) throw new UpdateRejectedException("Updates are not configured in this build.");
            ReleaseAsset manifestAsset = release.Find(UpdateManifest.ManifestName);
            ReleaseAsset signatureAsset = release.Find(UpdateManifest.SignatureName);
            ReleaseAsset setupAsset = release.Find(UpdateManifest.SetupName);
            if (manifestAsset == null || signatureAsset == null || setupAsset == null)
                throw new UpdateRejectedException("This release has no signed update.");
            if (!release.IsExpectedAssetUrl(manifestAsset) || !release.IsExpectedAssetUrl(signatureAsset) || !release.IsExpectedAssetUrl(setupAsset))
                throw new UpdateRejectedException("This release's download links are not where Murmur expects them.");

            byte[] manifestBytes = Download(manifestAsset.Url, UpdateManifest.MaxManifestBytes);
            byte[] signature = Download(signatureAsset.Url, 4096);
            if (!UpdateSignature.Verify(manifestBytes, signature, _key.Value))
                throw new UpdateRejectedException("The update's signature is not valid.");
            UpdateManifest manifest;
            try { manifest = UpdateManifest.Parse(manifestBytes); }
            catch (InvalidDataException) { throw new UpdateRejectedException("The signed update manifest is malformed."); }
            CheckManifest(manifest, release, current);
            if (setupAsset.Size != manifest.Size) throw new UpdateRejectedException("The update's size doesn't match its signed manifest.");

            string folder = Path.Combine(updatesRoot, manifest.Version);
            RejectReparse(updatesRoot);
            Directory.CreateDirectory(folder);
            RejectReparse(updatesRoot);
            RejectReparse(folder);
            string final = Path.Combine(folder, UpdateManifest.SetupName);
            FileStream held = OpenVerified(final, manifest);
            if (held == null)
            {
                RejectReparse(final);
                if (File.Exists(final)) File.Delete(final);   // an earlier, different or damaged download
                byte[] exe = Download(setupAsset.Url, manifest.Size);
                CheckFile(exe, manifest);
                string partial = final + ".partial";
                WriteFresh(partial, exe);
                // Antivirus scanners briefly hold a freshly written executable open.
                Retry(delegate
                {
                    RejectReparse(final);
                    if (File.Exists(final)) File.Delete(final);
                    MoveFile(partial, final);
                });
                // Re-read what is on disk, through the handle that stays open until it has started.
                held = OpenVerified(final, manifest);
                if (held == null)
                {
                    if (File.Exists(final)) File.Delete(final);
                    throw new UpdateRejectedException("The saved update doesn't match its signed size and SHA-256.");
                }
            }
            try
            {
                // --apply-update verifies the signature again itself and trusts nothing it is told.
                WriteFresh(Path.Combine(folder, UpdateManifest.ManifestName), manifestBytes);
                WriteFresh(Path.Combine(folder, UpdateManifest.SignatureName), signature);
            }
            catch (Exception) { held.Dispose(); throw; }
            return new PreparedUpdate { Version = manifest.Version, ExePath = final, Sha256 = manifest.Sha256, Manifest = manifest, Handle = held };
        }

        // Same bounded retry as UpdateApplier: 5 attempts, 250 ms doubling (about 4 s in all).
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

        // Opens `path` with FileShare.Read and verifies it from that handle (length, SHA-256 and the
        // embedded version; reads are bounded by the signed size). Null when it is missing or isn't
        // this update; otherwise the open handle.
        private static FileStream OpenVerified(string path, UpdateManifest manifest)
        {
            if (!File.Exists(path)) return null;
            RejectReparse(path);
            FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            bool keep = false;
            try
            {
                RejectReparse(path);   // the name can't be pointed elsewhere while the handle is open
                keep = IsVerified(stream, manifest);
                return keep ? stream : null;
            }
            finally
            {
                if (!keep) stream.Dispose();
            }
        }

        internal static bool IsVerified(FileStream stream, UpdateManifest manifest)
        {
            if (stream.Length != manifest.Size || manifest.Size <= 0 || manifest.Size > UpdateManifest.MaxSetupBytes) return false;
            byte[] exe = new byte[manifest.Size];
            stream.Position = 0;
            for (int total = 0; total < exe.Length; )
            {
                int read = stream.Read(exe, total, exe.Length - total);
                if (read <= 0) return false;
                total += read;
            }
            return Matches(exe, manifest) && String.Equals(EmbeddedVersion(exe), manifest.Version, StringComparison.Ordinal);
        }

        // Murmur.VERSION from an exe image, or null when it has none or isn't a valid image.
        internal static string EmbeddedVersion(byte[] exe)
        {
            try { return PeResources.ReadVersion(exe); }
            catch (InvalidDataException) { return null; }
        }

        private static void WriteFresh(string path, byte[] bytes)
        {
            RejectReparse(path);
            if (File.Exists(path)) File.Delete(path);
            using (FileStream file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes, 0, bytes.Length);
        }

        internal static void CheckManifest(UpdateManifest manifest, ReleaseInfo release, SemanticVersion current)
        {
            if (!String.Equals(manifest.ProductName, UpdateManifest.Product, StringComparison.Ordinal))
                throw new UpdateRejectedException("The update is not for Murmur.");
            SemanticVersion version;
            if (!SemanticVersion.TryParse(manifest.Version, out version) || !String.Equals("v" + manifest.Version, release.Tag, StringComparison.Ordinal))
                throw new UpdateRejectedException("The update's version doesn't match its release.");
            if (version.IsPrerelease)
                throw new UpdateRejectedException("The update is a prerelease; Murmur only installs stable releases.");
            if (version.CompareTo(current) <= 0)
                throw new UpdateRejectedException("The update is not newer than this version.");
            if (!String.Equals(manifest.File, UpdateManifest.SetupName, StringComparison.Ordinal))
                throw new UpdateRejectedException("The update names an unexpected file.");
            if (manifest.Size <= 0 || manifest.Size > UpdateManifest.MaxSetupBytes)
                throw new UpdateRejectedException("The update has an unexpected size.");
        }

        private static bool Matches(byte[] exe, UpdateManifest manifest)
        {
            return exe.LongLength == manifest.Size && String.Equals(Sha256Hex(exe), manifest.Sha256, StringComparison.Ordinal);
        }

        private static void CheckFile(byte[] exe, UpdateManifest manifest)
        {
            if (!Matches(exe, manifest)) throw new UpdateRejectedException("The downloaded update doesn't match its signed size and SHA-256.");
            if (!String.Equals(EmbeddedVersion(exe), manifest.Version, StringComparison.Ordinal))
                throw new UpdateRejectedException("The downloaded update is not Murmur " + manifest.Version + ".");
        }

        private byte[] Download(string url, long maxBytes)
        {
            try { return _fetcher.Get(url, "application/octet-stream", maxBytes); }
            catch (UpdateHttpException error) { throw new UpdateRejectedException("Couldn't download the update: " + error.Message); }
            catch (InvalidDataException error) { throw new UpdateRejectedException("Couldn't download the update: " + error.Message); }
            catch (WebException) { throw new UpdateRejectedException("Couldn't download the update. Check your internet connection."); }
            catch (IOException) { throw new UpdateRejectedException("Couldn't download the update. Check your internet connection."); }
        }

        internal static bool IsReparsePoint(string path)
        {
            return (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        private static void RejectReparse(string path)
        {
            if (IsReparsePoint(path)) throw new UpdateRejectedException("An update file or folder is a link; Murmur won't use it.");
        }

        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                char[] hex = new char[64];
                for (int i = 0; i < 32; i++)
                {
                    hex[i * 2] = "0123456789abcdef"[hash[i] >> 4];
                    hex[i * 2 + 1] = "0123456789abcdef"[hash[i] & 15];
                }
                return new string(hex);
            }
        }
    }
}
