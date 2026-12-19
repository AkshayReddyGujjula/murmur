using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Murmur.App.Update
{
    internal enum UpdateFailure { GhMissing, SignedOut, NoAccess, GhTooOld, Offline, TimedOut, CheckFailed, DownloadFailed, BadDownload }

    internal sealed class UpdateException : Exception
    {
        public readonly UpdateFailure Failure;
        public UpdateException(UpdateFailure failure, string logDetail) : base(logDetail) { Failure = failure; }
    }

    // MAJOR.MINOR.PATCH, optionally with a "-suffix" (a test build, older than the plain version).
    internal sealed class ReleaseVersion
    {
        private static readonly Regex Pattern = new Regex(@"\A([0-9]{1,6})\.([0-9]{1,6})\.([0-9]{1,6})(-[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant);
        private readonly Version _numbers;
        public readonly bool IsPlain;
        public readonly string Text;

        private ReleaseVersion(string text, Version numbers, bool plain) { Text = text; _numbers = numbers; IsPlain = plain; }

        // Null when the text isn't a version.
        public static ReleaseVersion Parse(string text)
        {
            Match match = Pattern.Match(text ?? "");
            if (!match.Success) return null;
            return new ReleaseVersion(text, new Version(Part(match, 1), Part(match, 2), Part(match, 3)), !match.Groups[4].Success);
        }

        private static int Part(Match match, int group)
        {
            return Int32.Parse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        // Only plain releases are ever offered.
        public bool IsNewerThan(ReleaseVersion current)
        {
            if (!IsPlain) return false;
            int order = _numbers.CompareTo(current._numbers);
            return order > 0 || (order == 0 && !current.IsPlain);
        }
    }

    // The two things Murmur asks GitHub for, both through gh: which release is newest, and its setup file.
    internal sealed class Releases
    {
        internal const string Repository = "AkshayReddyGujjula/murmur";
        internal const string SetupName = "Murmur-Setup.exe";
        internal const string HashName = SetupName + ".sha256";
        internal const int LookupTimeoutMs = 30000, DownloadTimeoutMs = 300000;
        private readonly Func<string, int, GhResult> _gh;   // arguments, timeout

        public Releases(Func<string, int, GhResult> gh) { _gh = gh; }

        // GitHub's "latest" leaves out drafts and prereleases.
        public ReleaseVersion Latest()
        {
            GhResult result = _gh("api --hostname github.com repos/" + Repository + "/releases/latest --jq .tag_name", LookupTimeoutMs);
            if (!result.Ok) throw Failed(result, UpdateFailure.CheckFailed);
            string tag = WithoutColours(result.Output).Trim();
            ReleaseVersion version = tag.StartsWith("v", StringComparison.Ordinal) ? ReleaseVersion.Parse(tag.Substring(1)) : null;
            if (version == null || !version.IsPlain) throw new UpdateException(UpdateFailure.CheckFailed, "the latest release has no plain vX.Y.Z tag");
            return version;
        }

        // The checked bytes of that release's Murmur-Setup.exe. `folder` is Murmur's own: it is
        // emptied first and removed afterwards.
        public byte[] Download(ReleaseVersion version, string folder)
        {
            try
            {
                ClearFolder(folder);
                Directory.CreateDirectory(folder);
                GhResult result = _gh("release download v" + version.Text + " -R github.com/" + Repository +
                    " -p " + SetupName + " -p " + HashName + " -D \"" + folder + "\" --clobber", DownloadTimeoutMs);
                if (!result.Ok) throw Failed(result, UpdateFailure.DownloadFailed);
                byte[] bytes = File.ReadAllBytes(Path.Combine(folder, SetupName));
                string hashText;
                try { hashText = File.ReadAllText(Path.Combine(folder, HashName)); }
                catch (IOException error) { throw new UpdateException(UpdateFailure.BadDownload, "the checksum couldn't be read (" + error.GetType().Name + ")"); }
                catch (UnauthorizedAccessException error) { throw new UpdateException(UpdateFailure.BadDownload, "the checksum couldn't be read (" + error.GetType().Name + ")"); }
                string[] fields = hashText.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                string expected = fields.Length == 0 ? "" : fields[0];
                if (!String.Equals(expected, Sha256(bytes), StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException(UpdateFailure.BadDownload, "the file doesn't match its SHA-256");
                string embedded = EmbeddedVersion.Read(bytes);
                if (embedded != version.Text)
                    throw new UpdateException(UpdateFailure.BadDownload, "the file's own version isn't " + version.Text);
                return bytes;
            }
            catch (IOException error) { throw new UpdateException(UpdateFailure.DownloadFailed, error.GetType().Name); }
            catch (UnauthorizedAccessException error) { throw new UpdateException(UpdateFailure.DownloadFailed, error.GetType().Name); }
            finally
            {
                try { ClearFolder(folder); }
                catch (Exception) { } // the next download empties it
            }
        }

        // Empties Murmur's own download folder, including what an earlier attempt left behind:
        // a plain file in its place, or read-only files a scanner or a killed download left.
        private static void ClearFolder(string folder)
        {
            if (File.Exists(folder)) File.Delete(folder);
            if (!Directory.Exists(folder)) return;
            foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); }
                catch (Exception) { } // locked or already gone: the delete below reports it
            }
            try { File.SetAttributes(folder, FileAttributes.Normal); }
            catch (Exception) { }
            Directory.Delete(folder, true);
        }

        internal static string Sha256(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        // gh exits with 4 when it is signed out; GitHub's own errors end in "(HTTP nnn)". Only the
        // codes reach the log, never gh's text.
        private static UpdateException Failed(GhResult result, UpdateFailure other)
        {
            if (result.Missing) return new UpdateException(UpdateFailure.GhMissing, "gh.exe not found");
            if (result.TimedOut) return new UpdateException(UpdateFailure.TimedOut, "gh did not finish in time");
            string error = WithoutColours(result.Error);
            Match http = Regex.Match(error, @"HTTP ([0-9]{3})");
            string status = http.Success ? http.Groups[1].Value : "";
            string detail = "gh exit code " + result.ExitCode + (http.Success ? ", HTTP " + status : "");
            if (result.ExitCode == 4 || status == "401") return new UpdateException(UpdateFailure.SignedOut, detail);
            if (status == "404") return new UpdateException(UpdateFailure.NoAccess, detail);
            if (!http.Success && Regex.IsMatch(error, "unknown flag|unknown shorthand flag|unknown command", RegexOptions.IgnoreCase))
                return new UpdateException(UpdateFailure.GhTooOld, detail);
            if (!http.Success && Regex.IsMatch(error, "error connecting|dial tcp|no such host|proxyconnect|tls|timeout|connection|network", RegexOptions.IgnoreCase))
                return new UpdateException(UpdateFailure.Offline, detail);
            return new UpdateException(other, detail);
        }

        // A gh that colours its output anyway must not hide the tag or the error codes.
        private static string WithoutColours(string text)
        {
            return Regex.Replace(text ?? "", "\u001B\\[[0-9;:]*[A-Za-z]", "");
        }
    }

    // Reads the VERSION file that build.mjs embeds. Nothing in the download runs: it is loaded for
    // reflection only, in an AppDomain of its own so a second download can be read later.
    internal sealed class EmbeddedVersion : MarshalByRefObject
    {
        // Null when the bytes aren't a Murmur build.
        public static string Read(byte[] exe)
        {
            AppDomain domain = null;
            try
            {
                domain = AppDomain.CreateDomain("Murmur.Update", null, new AppDomainSetup { ApplicationBase = AppDomain.CurrentDomain.BaseDirectory });
                EmbeddedVersion reader = (EmbeddedVersion)domain.CreateInstanceFromAndUnwrap(
                    Assembly.GetExecutingAssembly().Location, typeof(EmbeddedVersion).FullName);
                return reader.ReadHere(exe);
            }
            catch (Exception) { return null; }
            finally { if (domain != null) AppDomain.Unload(domain); }
        }

        private string ReadHere(byte[] exe)
        {
            using (Stream stream = Assembly.ReflectionOnlyLoad(exe).GetManifestResourceStream("Murmur.VERSION"))
            {
                if (stream == null) return null;
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8)) return reader.ReadToEnd().Trim();
            }
        }
    }
}
