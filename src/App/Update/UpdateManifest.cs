using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Murmur.App.Update
{
    public sealed class ReleaseAsset
    {
        public string Name;
        public string Url;
        public long Size;
    }

    // The fields Murmur uses from GET /repos/{owner}/{repo}/releases/latest.
    public sealed class ReleaseInfo
    {
        public const string Repository = "AkshayReddyGujjula/murmur";
        public const string ReleasesPage = "https://github.com/" + Repository + "/releases";

        public string Tag;
        public SemanticVersion Version;
        public string HtmlUrl;      // always a page under ReleasesPage
        public bool Draft, Prerelease;
        public List<ReleaseAsset> Assets = new List<ReleaseAsset>();

        public static ReleaseInfo Parse(byte[] json)
        {
            Dictionary<string, object> root = StrictJson.ParseObject(json);
            ReleaseInfo release = new ReleaseInfo();
            release.Tag = StrictJson.GetString(root, "tag_name");
            if (!SemanticVersion.TryParseTag(release.Tag, out release.Version))
                throw new InvalidDataException("The release tag is not a version.");
            release.Draft = StrictJson.GetBool(root, "draft", false);
            release.Prerelease = StrictJson.GetBool(root, "prerelease", false);
            string html = StrictJson.GetOptionalString(root, "html_url");
            release.HtmlUrl = html != null && html.StartsWith(ReleasesPage + "/", StringComparison.Ordinal) && IsPlainUrl(html)
                ? html : ReleasesPage;
            foreach (object item in StrictJson.GetArray(root, "assets"))
            {
                Dictionary<string, object> asset = item as Dictionary<string, object>;
                if (asset == null) throw new InvalidDataException("A release asset is not an object.");
                release.Assets.Add(new ReleaseAsset
                {
                    Name = StrictJson.GetString(asset, "name"),
                    Url = StrictJson.GetString(asset, "browser_download_url"),
                    Size = StrictJson.GetLong(asset, "size"),
                });
            }
            return release;
        }

        public ReleaseAsset Find(string name)
        {
            foreach (ReleaseAsset asset in Assets)
                if (String.Equals(asset.Name, name, StringComparison.Ordinal)) return asset;
            return null;
        }

        // Asset URLs must be exactly this release's download path on github.com.
        public bool IsExpectedAssetUrl(ReleaseAsset asset)
        {
            return asset != null && String.Equals(asset.Url,
                "https://github.com/" + Repository + "/releases/download/" + Tag + "/" + asset.Name, StringComparison.Ordinal);
        }

        private static bool IsPlainUrl(string url)
        {
            foreach (char c in url) if (c <= ' ' || c == '"' || c == '<' || c == '>' || c > '~') return false;
            return true;
        }
    }

    // Murmur-update.json: {"product":"Murmur","version":"<ver>","file":"Murmur-Setup.exe","size":N,"sha256":"<hex>"}
    public sealed class UpdateManifest
    {
        public const string Product = "Murmur";
        public const string ManifestName = "Murmur-update.json";
        public const string SignatureName = "Murmur-update.json.sig";
        public const string SetupName = "Murmur-Setup.exe";
        public const int MaxManifestBytes = 4096;
        public const long MaxSetupBytes = 32L * 1024 * 1024;

        public string ProductName, Version, File, Sha256;
        public long Size;

        public static UpdateManifest Parse(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxManifestBytes) throw new InvalidDataException("The update manifest has an invalid size.");
            Dictionary<string, object> root = StrictJson.ParseObject(bytes);
            UpdateManifest m = new UpdateManifest();
            m.ProductName = StrictJson.GetString(root, "product");
            m.Version = StrictJson.GetString(root, "version");
            m.File = StrictJson.GetString(root, "file");
            m.Size = StrictJson.GetLong(root, "size");
            m.Sha256 = StrictJson.GetString(root, "sha256");
            if (!IsSha256(m.Sha256)) throw new InvalidDataException("The update manifest has an invalid SHA-256.");
            return m;
        }

        public static bool IsSha256(string hex)
        {
            if (hex == null || hex.Length != 64) return false;
            foreach (char c in hex) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }
    }

    public static class UpdateSignature
    {
        // RSA PKCS#1 v1.5 with SHA-256 over the exact manifest bytes. The signature file is base64
        // (surrounding whitespace allowed). False on any malformed input; never throws.
        public static bool Verify(byte[] data, byte[] signatureFile, RSAParameters key)
        {
            try
            {
                if (data == null || signatureFile == null || signatureFile.Length > 4096) return false;
                string text = Encoding.ASCII.GetString(signatureFile).Trim(' ', '\t', '\r', '\n');
                byte[] signature = Convert.FromBase64String(text);
                if (key.Modulus == null || signature.Length != key.Modulus.Length) return false;
                using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider())
                {
                    rsa.PersistKeyInCsp = false;
                    rsa.ImportParameters(key);
                    return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
            }
            catch (FormatException) { return false; }
            catch (CryptographicException) { return false; }
            catch (ArgumentException) { return false; }
        }
    }
}
