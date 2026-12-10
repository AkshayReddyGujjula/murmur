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

    public sealed class PreparedUpdate
    {
        public string Version;
        public string ExePath;
        public string Sha256;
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
                if (release.Draft || release.Prerelease || release.Version.CompareTo(current) <= 0)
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
            RejectReparse(folder);
            string final = Path.Combine(folder, UpdateManifest.SetupName);
            if (!(File.Exists(final) && Matches(File.ReadAllBytes(final), manifest)))
            {
                byte[] exe = Download(setupAsset.Url, manifest.Size);
                CheckFile(exe, manifest);
                string partial = final + ".partial";
                if (File.Exists(partial)) File.Delete(partial);
                File.WriteAllBytes(partial, exe);
                if (File.Exists(final)) File.Delete(final);
                File.Move(partial, final);
            }
            // Re-read what is on disk: this is the file that will run.
            try { CheckFile(File.ReadAllBytes(final), manifest); }
            catch (UpdateRejectedException) { File.Delete(final); throw; }
            return new PreparedUpdate { Version = manifest.Version, ExePath = final, Sha256 = manifest.Sha256 };
        }

        internal static void CheckManifest(UpdateManifest manifest, ReleaseInfo release, SemanticVersion current)
        {
            if (!String.Equals(manifest.ProductName, UpdateManifest.Product, StringComparison.Ordinal))
                throw new UpdateRejectedException("The update is not for Murmur.");
            SemanticVersion version;
            if (!SemanticVersion.TryParse(manifest.Version, out version) || !String.Equals("v" + manifest.Version, release.Tag, StringComparison.Ordinal))
                throw new UpdateRejectedException("The update's version doesn't match its release.");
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
            string embedded;
            try { embedded = PeResources.ReadVersion(exe); }
            catch (InvalidDataException) { embedded = null; }
            if (!String.Equals(embedded, manifest.Version, StringComparison.Ordinal))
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

        private static void RejectReparse(string path)
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UpdateRejectedException("The updates folder is a link; Murmur won't use it.");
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
