using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Murmur.App.Models
{
    public sealed class ModelFile
    {
        public string FileName { get; set; }
        public string Url { get; set; }
        public string Sha256 { get; set; }
        public long SizeBytes { get; set; }
    }

    public sealed class ModelCapabilities
    {
        public bool StyleClean { get; set; }
        public bool Vocabulary { get; set; }
        public bool Streaming { get; set; }
        public bool WordTimestamps { get; set; }
    }

    public sealed class ModelEntry
    {
        public string Id { get; set; }
        public string Kind { get; set; }
        public string DisplayName { get; set; }
        public string Family { get; set; }
        public string Runtime { get; set; }
        public string[] Languages { get; set; }
        public string License { get; set; }
        public string LicenseUrl { get; set; }
        public long SizeBytes { get; set; }
        public ModelFile[] Files { get; set; }
        public ModelCapabilities Capabilities { get; set; }
        public string Notes { get; set; }
        public string[] RecommendedFlags { get; set; }
        public bool Placeholder { get; set; }
        public ModelRecommendationMetadata Recommendation { get; set; }
    }

    public sealed class ModelRecommendationMetadata
    {
        public string Tier { get; set; }
        public int? AccuracyRank { get; set; }
        public double? CleanWordErrorRate { get; set; }
        public int? WarmCpu10SecondsMs { get; set; }
        public int? WarmVulkan10SecondsMs { get; set; }
        public int CpuRamMiB { get; set; }
        public int VulkanRamMiB { get; set; }
        public int VulkanVramMiB { get; set; }
    }

    public sealed class ModelCatalog
    {
        private const int MaxJsonBytes = 1024 * 1024;
        internal const int MaxFiles = 64;
        internal const long MaxFileBytes = 64L * 1024 * 1024 * 1024;
        internal const long MaxEntryBytes = 2 * MaxFileBytes;
        private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex ReservedName = new Regex(
            @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³]) *(?:\.|\z)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public int Version { get; set; }
        public ModelEntry[] Entries { get; set; }

        public static ModelCatalog Load(string storeRoot)
        {
            string root = ModelPaths.NormalizeRoot(storeRoot);
            string path = Path.Combine(root, "models.json");
            ModelPaths.CheckPath(path);
            return File.Exists(path) ? Parse(ReadJson(path)) : EmbeddedModelCatalog.Create();
        }

        public static ModelCatalog Parse(string json)
        {
            return Validate(Deserialize<ModelCatalog>(json));
        }

        internal static ModelCatalog Validate(ModelCatalog catalog)
        {
            if (catalog == null || catalog.Version < 1 || catalog.Entries == null || catalog.Entries.Length > 512)
                throw new InvalidDataException("Invalid model catalog version or entries.");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModelEntry entry in catalog.Entries)
            {
                ValidateEntry(entry, false);
                if (!ids.Add(entry.Id)) throw new InvalidDataException("Duplicate model catalog ID: " + entry.Id);
            }
            return catalog;
        }

        internal static void ValidateEntry(ModelEntry entry, bool allowLoopbackHttpForTests)
        {
            if (entry == null || !IsSafeId(entry.Id) || entry.Id.StartsWith("custom-", StringComparison.OrdinalIgnoreCase)
                || String.IsNullOrWhiteSpace(entry.DisplayName) || entry.DisplayName.Length > 4096
                || String.IsNullOrWhiteSpace(entry.Family) || entry.Family.Length > 4096
                || (entry.Kind != null && entry.Kind != "model" && entry.Kind != "runtime")
                || entry.Runtime != "transcribe-cpp" || entry.Files == null || entry.Files.Length > MaxFiles)
                throw new InvalidDataException("Invalid model catalog entry.");

            if (entry.Placeholder)
            {
                if (entry.Kind == "runtime" || entry.Files.Length != 0 || entry.SizeBytes != 0)
                    throw new InvalidDataException("The model placeholder must have no download files.");
                if (entry.LicenseUrl != null) DownloadUri(entry.LicenseUrl, false);
                return;
            }
            if (entry.Files.Length == 0 || String.IsNullOrWhiteSpace(entry.License))
                throw new InvalidDataException("The catalog entry must provide its license and files.");
            DownloadUri(entry.LicenseUrl, false);
            long total = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ModelFile file in entry.Files)
            {
                if (file == null || !IsSafeFileName(file.FileName) || !names.Add(file.FileName))
                    throw new InvalidDataException("Invalid or duplicate catalog file name.");
                if (!IsHash(file.Sha256) || file.SizeBytes < 1 || file.SizeBytes > MaxFileBytes)
                    throw new InvalidDataException("Invalid SHA-256 or size for " + file.FileName + ".");
                DownloadUri(file.Url, allowLoopbackHttpForTests);
                total += file.SizeBytes;
            }
            if (total != entry.SizeBytes || total > MaxEntryBytes)
                throw new InvalidDataException("Catalog entry size does not match its files or exceeds the size limit.");
        }

        internal static Uri DownloadUri(string url, bool allowLoopbackHttpForTests)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Host.Length == 0 || uri.UserInfo.Length != 0
                || (uri.Scheme != Uri.UriSchemeHttps
                    && !(allowLoopbackHttpForTests && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                throw new InvalidDataException("Model URLs must use HTTPS without embedded credentials.");
            return uri;
        }

        internal static bool IsSafeId(string id)
        {
            if (id == null || id.Length < 1 || id.Length > 64) return false;
            char c0 = id[0];
            if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= '0' && c0 <= '9'))) return false;
            for (int i = 1; i < id.Length; i++)
            {
                char c = id[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                    || c == '-' || c == '.' || c == '_')) return false;
            }
            return IsSafeFileName(id);
        }

        internal static bool IsSafeFileName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 120) return false;
            if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[name.Length - 1])) return false;
            return name[0] != '.' && !name.EndsWith(".", StringComparison.Ordinal)
                && !name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
                && name.IndexOf("..", StringComparison.Ordinal) < 0
                && name.IndexOfAny(InvalidFileNameChars) < 0 && !ReservedName.IsMatch(name);
        }

        internal static bool IsHash(string value)
        {
            if (value == null || value.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = value[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    return false;
            }
            return true;
        }

        internal static string ReadJson(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (stream.Length > MaxJsonBytes) throw new InvalidDataException("Model JSON exceeds the size limit.");
                using (var reader = new StreamReader(stream, Utf8))
                    return reader.ReadToEnd();
            }
        }

        internal static T Deserialize<T>(string json)
        {
            if (json == null || json.Length > MaxJsonBytes) throw new InvalidDataException("Invalid model JSON length.");
            try { return Serializer().Deserialize<T>(json); }
            catch (ArgumentException error) { throw new InvalidDataException("Invalid model JSON.", error); }
            catch (InvalidOperationException error) { throw new InvalidDataException("Invalid model JSON fields.", error); }
            catch (FormatException error) { throw new InvalidDataException("Invalid model JSON value.", error); }
            catch (OverflowException error) { throw new InvalidDataException("Model JSON value exceeds its limit.", error); }
        }

        internal static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxJsonBytes, RecursionLimit = 24 };
        }
    }
}
