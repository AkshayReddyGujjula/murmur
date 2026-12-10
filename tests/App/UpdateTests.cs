using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Microsoft.CSharp;
using Murmur.App.Settings;
using Murmur.App.Update;

namespace Murmur.Tests.App
{
    internal static class UpdateTests
    {
        private static int checks;
        private static string temp;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        private static void Throws<T>(Action action, string name) where T : Exception
        {
            try { action(); }
            catch (T) { checks++; return; }
            catch (Exception error) { throw new Exception(name + " (threw " + error.GetType().Name + ": " + error.Message + ")"); }
            throw new Exception(name + " (did not throw)");
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                temp = Path.Combine(Path.GetTempPath(), "murmur-update-tests-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                CheckVersions();
                CheckJson();
                CheckReleaseParsing();
                CheckRedirectPolicy();
                CheckPeResources();
                CheckSignedUpdates();
                CheckNodeSignatureInterop();
                CheckApply();
                CheckScheduler();
                CheckState();
                CheckService();
                CheckDialog();
                CheckIpc();
                Directory.Delete(temp, true);
                Console.WriteLine("PASS: Update versions, JSON, release parsing, redirects, PE resources, signed manifests, apply/rollback, scheduler, state and IPC (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        // ---- versions ----

        private static void CheckVersions()
        {
            string[] ordered = { "0.1.0-beta.4", "0.1.0", "0.2.0-alpha", "0.2.0-alpha.1", "0.2.0-alpha.beta", "0.2.0-beta",
                "0.2.0-beta.2", "0.2.0-beta.11", "0.2.0-rc.1", "0.2.0", "0.2.1", "0.10.0", "1.0.0" };
            for (int i = 0; i < ordered.Length; i++)
                for (int j = 0; j < ordered.Length; j++)
                    Check(Math.Sign(SemanticVersion.Parse(ordered[i]).CompareTo(SemanticVersion.Parse(ordered[j]))) == Math.Sign(i.CompareTo(j)),
                        "order " + ordered[i] + " vs " + ordered[j]);
            Check(SemanticVersion.Parse("1.2.3+build.5").CompareTo(SemanticVersion.Parse("1.2.3")) == 0, "build metadata ignored");
            Check(SemanticVersion.Parse("1.2.3-rc.1+b").ToString() == "1.2.3-rc.1", "normalized text drops build metadata");
            foreach (string bad in new[] { "", "1", "1.2", "1.2.3.4", "01.2.3", "1.02.3", "v1.2.3", " 1.2.3", "1.2.3-", "1.2.3-01", "1.2.3-a..b", "1.2.3-a_b", "1.2.3+", "-1.2.3", "1.2.x", "9999999999.0.0" })
            {
                SemanticVersion v;
                Check(!SemanticVersion.TryParse(bad, out v), "rejects version '" + bad + "'");
            }
            SemanticVersion tag;
            Check(SemanticVersion.TryParseTag("v0.2.0", out tag) && tag.ToString() == "0.2.0", "tag v0.2.0");
            Check(SemanticVersion.TryParseTag("v0.1.0-beta.4", out tag) && tag.IsPrerelease, "prerelease tag");
            Check(!SemanticVersion.TryParseTag("0.2.0", out tag) && !SemanticVersion.TryParseTag("V0.2.0", out tag), "tag needs a lowercase v");
        }

        // ---- JSON ----

        private static void CheckJson()
        {
            var obj = (Dictionary<string, object>)StrictJson.Parse("{\"a\":[1,-2,3.5,1e3,true,false,null,\"x\\u00e9\\n\\\"\\/\"],\"b\":{}}");
            var list = (List<object>)obj["a"];
            Check((long)list[0] == 1 && (long)list[1] == -2 && (double)list[2] == 3.5 && (double)list[3] == 1000.0, "numbers");
            Check((bool)list[4] && !(bool)list[5] && list[6] == null && (string)list[7] == "x\u00e9\n\"/", "literals and escapes");
            Check(((Dictionary<string, object>)obj["b"]).Count == 0, "empty object");
            Check(StrictJson.Parse(" [ ] ") is List<object>, "whitespace around value");
            foreach (string bad in new[] { "", "{", "{\"a\":1,}", "[1,]", "{\"a\":1,\"a\":2}", "01", "1.", ".5", "-", "+1", "[1 2]", "\"a\tb\"",
                "\"\\x\"", "\"\\u12\"", "{} x", "{a:1}", "'a'", "tru", "nul", "[1e]", "NaN", "{\"a\" 1}" })
                Throws<InvalidDataException>(delegate { StrictJson.Parse(bad); }, "rejects JSON " + bad);
            Throws<InvalidDataException>(delegate { StrictJson.Parse(new string('[', 40) + new string(']', 40)); }, "rejects deep nesting");
            Throws<InvalidDataException>(delegate { StrictJson.Parse(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' }); }, "rejects a BOM");
            Throws<InvalidDataException>(delegate { StrictJson.Parse(new byte[] { (byte)'"', 0xC3, (byte)'"' }); }, "rejects invalid UTF-8");
        }

        private const string Tag = "v0.3.0";
        private const string Download = "https://github.com/AkshayReddyGujjula/murmur/releases/download/" + Tag + "/";

        private static string ReleaseJson(string tag, bool prerelease, long setupSize)
        {
            string download = "https://github.com/AkshayReddyGujjula/murmur/releases/download/" + tag + "/";
            return "{\n  \"url\": \"https://api.github.com/repos/AkshayReddyGujjula/murmur/releases/1\",\n" +
                "  \"html_url\": \"https://github.com/AkshayReddyGujjula/murmur/releases/tag/" + tag + "\",\n" +
                "  \"id\": 123456789, \"author\": {\"login\": \"someone\", \"id\": 1, \"site_admin\": false},\n" +
                "  \"tag_name\": \"" + tag + "\", \"target_commitish\": \"main\", \"name\": \"Murmur " + tag + "\",\n" +
                "  \"draft\": false, \"prerelease\": " + (prerelease ? "true" : "false") + ",\n" +
                "  \"created_at\": \"2026-12-01T10:00:00Z\", \"published_at\": \"2026-12-01T10:05:00Z\",\n" +
                "  \"assets\": [\n" +
                Asset(download, "Murmur-Setup.exe", setupSize) + ",\n" +
                Asset(download, "Murmur-Setup.exe.sha256", 83) + ",\n" +
                Asset(download, "Murmur-update.json", 120) + ",\n" +
                Asset(download, "Murmur-update.json.sig", 513) + "\n  ],\n" +
                "  \"tarball_url\": null, \"body\": \"## What's new\\r\\n- Faster \\u2014 \\\"quoted\\\"\\n\", \"reactions\": {\"+1\": 2, \"total_count\": 2.0}\n}";
        }

        private static string Asset(string download, string name, long size)
        {
            return "    {\"url\": \"https://api.github.com/repos/AkshayReddyGujjula/murmur/releases/assets/9\", \"id\": 9, \"name\": \"" + name + "\", " +
                "\"label\": null, \"uploader\": {\"login\": \"someone\"}, \"content_type\": \"application/octet-stream\", \"state\": \"uploaded\", " +
                "\"size\": " + size + ", \"download_count\": 0, \"browser_download_url\": \"" + download + name + "\"}";
        }

        private static void CheckReleaseParsing()
        {
            ReleaseInfo release = ReleaseInfo.Parse(Encoding.UTF8.GetBytes(ReleaseJson(Tag, false, 1234)));
            Check(release.Tag == Tag && release.Version.ToString() == "0.3.0" && !release.Draft && !release.Prerelease, "release tag and flags");
            Check(release.HtmlUrl == "https://github.com/AkshayReddyGujjula/murmur/releases/tag/v0.3.0", "release notes link");
            string elsewhere = ReleaseJson(Tag, false, 1).Replace("https://github.com/AkshayReddyGujjula/murmur/releases/tag/v0.3.0", "https://github.com/AkshayReddyGujjula/murmur/releases/../../../evil");
            Check(ReleaseInfo.Parse(Encoding.UTF8.GetBytes(elsewhere)).HtmlUrl == "https://github.com/AkshayReddyGujjula/murmur/releases/tag/v0.3.0", "notes link is derived from the tag, never html_url");
            Check(release.Assets.Count == 4 && release.Find("Murmur-Setup.exe").Size == 1234, "assets");
            Check(release.IsExpectedAssetUrl(release.Find("Murmur-update.json")), "asset URL matches the release");
            ReleaseAsset moved = new ReleaseAsset { Name = "Murmur-Setup.exe", Url = "https://github.com/someone-else/murmur/releases/download/v0.3.0/Murmur-Setup.exe" };
            Check(!release.IsExpectedAssetUrl(moved), "asset URL from another repository is refused");
            string hostile = ReleaseJson(Tag, false, 1).Replace("https://github.com/AkshayReddyGujjula/murmur/releases/tag/v0.3.0", "javascript:alert(1)");
            Check(ReleaseInfo.Parse(Encoding.UTF8.GetBytes(hostile)).HtmlUrl == "https://github.com/AkshayReddyGujjula/murmur/releases/tag/v0.3.0", "hostile html_url ignored");
            Throws<InvalidDataException>(delegate { ReleaseInfo.Parse(Encoding.UTF8.GetBytes(ReleaseJson("latest", false, 1))); }, "non-version tag rejected");
        }

        // ---- HTTP policy ----

        private sealed class FakeHttp : IUpdateHttp
        {
            public readonly Dictionary<string, UpdateHttpResponse> Routes = new Dictionary<string, UpdateHttpResponse>();
            public readonly List<string> Requested = new List<string>();
            public bool Offline;

            public UpdateHttpResponse Get(Uri url, string accept, long maxBytes)
            {
                Requested.Add(url.AbsoluteUri);
                if (Offline) throw new System.Net.WebException("offline");
                UpdateHttpResponse response;
                if (!Routes.TryGetValue(url.AbsoluteUri, out response)) return new UpdateHttpResponse { Status = 404 };
                if (response.Status == 200 && response.Body.LongLength > maxBytes) throw new InvalidDataException("The download is larger than expected.");
                return response;
            }

            public void Ok(string url, byte[] body) { Routes[url] = new UpdateHttpResponse { Status = 200, Body = body }; }
            public void Redirect(string url, string to) { Routes[url] = new UpdateHttpResponse { Status = 302, Location = to }; }
        }

        private static void CheckRedirectPolicy()
        {
            Check(UpdateFetcher.IsAllowedStart(new Uri("https://api.github.com/repos/x/y/releases/latest")), "API start allowed");
            Check(UpdateFetcher.IsAllowedStart(new Uri("https://github.com/x/y/releases/download/v1/a")), "github.com start allowed");
            Check(!UpdateFetcher.IsAllowedStart(new Uri("http://api.github.com/")), "plain HTTP start refused");
            foreach (string ok in new[] { "https://github.com/a", "https://objects.githubusercontent.com/a?b=c", "https://release-assets.githubusercontent.com/a", "https://GITHUB.com/a" })
                Check(UpdateFetcher.IsAllowedRedirect(new Uri(ok)), "redirect allowed to " + ok);
            foreach (string bad in new[] { "http://objects.githubusercontent.com/a", "https://evil.com/a", "https://objects.githubusercontent.com.evil.com/a",
                "https://github.com:8443/a", "https://user:pw@github.com/a", "https://api.github.com/a", "https://raw.githubusercontent.com/a", "ftp://github.com/a" })
                Check(!UpdateFetcher.IsAllowedRedirect(new Uri(bad)), "redirect refused to " + bad);

            FakeHttp http = new FakeHttp();
            UpdateFetcher fetcher = new UpdateFetcher(http);
            http.Redirect(Download + "a", "https://release-assets.githubusercontent.com/blob/1");
            http.Ok("https://release-assets.githubusercontent.com/blob/1", new byte[] { 1, 2, 3 });
            Check(fetcher.Get(Download + "a", "x", 10).Length == 3, "follows an allowed redirect");
            http.Redirect(Download + "b", "https://evil.example/blob");
            Throws<InvalidDataException>(delegate { fetcher.Get(Download + "b", "x", 10); }, "refuses a redirect to another host");
            Check(!http.Requested.Contains("https://evil.example/blob"), "never requests the refused host");
            http.Redirect(Download + "c", "http://objects.githubusercontent.com/blob");
            Throws<InvalidDataException>(delegate { fetcher.Get(Download + "c", "x", 10); }, "refuses a redirect to HTTP");
            http.Redirect(Download + "loop", Download + "loop");
            Throws<InvalidDataException>(delegate { fetcher.Get(Download + "loop", "x", 10); }, "stops after too many redirects");
            Throws<InvalidDataException>(delegate { fetcher.Get(Download + "a", "x", 2); }, "caps the size");
            Throws<InvalidDataException>(delegate { fetcher.Get("https://example.com/x", "x", 10); }, "refuses a non-GitHub start");

            // Whole-download deadline on top of the per-read timeout.
            TimeSpan fakeElapsed = TimeSpan.Zero;
            Func<TimeSpan> slow = delegate { fakeElapsed += TimeSpan.FromMinutes(2); return fakeElapsed; };
            Check(WebUpdateHttp.ReadBody(new MemoryStream(new byte[10]), 10, WebUpdateHttp.Deadline, delegate { return TimeSpan.Zero; }).Length == 10, "body read within the deadline");
            Throws<IOException>(delegate { WebUpdateHttp.ReadBody(new TrickleStream(10), 100, WebUpdateHttp.Deadline, slow); }, "a download slower than the deadline is abandoned");
            Check(fakeElapsed == TimeSpan.FromMinutes(6), "stops at the first read past five minutes");
            Throws<InvalidDataException>(delegate { WebUpdateHttp.ReadBody(new MemoryStream(new byte[11]), 10, WebUpdateHttp.Deadline, delegate { return TimeSpan.Zero; }); }, "body size capped");

            SemanticVersion current = SemanticVersion.Parse("0.2.0");
            http.Routes[UpdateClient.LatestReleaseUrl] = new UpdateHttpResponse { Status = 403, RateLimited = true };
            UpdateCheckResult result = new UpdateClient(http, null).Check(current);
            Check(result.Status == UpdateCheckStatus.Failed && result.Message.Contains("rate limit"), "rate limit is a quiet failure");
            http.Routes[UpdateClient.LatestReleaseUrl] = new UpdateHttpResponse { Status = 500 };
            Check(new UpdateClient(http, null).Check(current).Message.Contains("HTTP 500"), "HTTP error is reported");
            http.Routes.Remove(UpdateClient.LatestReleaseUrl);
            Check(new UpdateClient(http, null).Check(current).Status == UpdateCheckStatus.UpToDate, "no stable release (404) is up to date");
            http.Ok(UpdateClient.LatestReleaseUrl, Encoding.UTF8.GetBytes("{not json"));
            Check(new UpdateClient(http, null).Check(current).Status == UpdateCheckStatus.Failed, "bad JSON is a failure");
            http.Ok(UpdateClient.LatestReleaseUrl, Encoding.UTF8.GetBytes(ReleaseJson(Tag, false, 1)));
            result = new UpdateClient(http, null).Check(current);
            Check(result.Status == UpdateCheckStatus.Available && result.Release.Version.ToString() == "0.3.0", "newer release available");
            Check(new UpdateClient(http, null).Check(SemanticVersion.Parse("0.3.0")).Status == UpdateCheckStatus.UpToDate, "same version is up to date");
            Check(new UpdateClient(http, null).Check(SemanticVersion.Parse("0.4.0-beta.1")).Status == UpdateCheckStatus.UpToDate, "older release is not offered");
            Check(new UpdateClient(http, null).Check(SemanticVersion.Parse("0.3.0-rc.1")).Status == UpdateCheckStatus.Available, "stable release beats its prerelease");
            http.Ok(UpdateClient.LatestReleaseUrl, Encoding.UTF8.GetBytes(ReleaseJson(Tag, true, 1)));
            Check(new UpdateClient(http, null).Check(current).Status == UpdateCheckStatus.UpToDate, "prerelease is never offered");
            // GitHub's prerelease flag isn't signed: a beta unflagged as "latest" is still not offered.
            http.Ok(UpdateClient.LatestReleaseUrl, Encoding.UTF8.GetBytes(ReleaseJson("v0.3.0-beta.1", false, 1)));
            Check(new UpdateClient(http, null).Check(current).Status == UpdateCheckStatus.UpToDate, "prerelease version without the flag is never offered");
            Check(new UpdateClient(http, null).Check(SemanticVersion.Parse("0.3.0-alpha.1")).Status == UpdateCheckStatus.UpToDate, "prerelease users aren't moved to another prerelease");
            http.Offline = true;
            result = new UpdateClient(http, null).Check(current);
            Check(result.Status == UpdateCheckStatus.Failed && result.Message.Contains("internet"), "offline is a quiet failure");
        }

        // One byte per read, like a server that trickles.
        private sealed class TrickleStream : Stream
        {
            private int _left;
            public TrickleStream(int bytes) { _left = bytes; }
            public override int Read(byte[] buffer, int offset, int count) { if (_left == 0 || count == 0) return 0; _left--; buffer[offset] = 1; return 1; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        // ---- PE resources ----

        private static byte[] BuildExe(string version, string name)
        {
            string folder = Path.Combine(temp, "fixture-" + name);
            Directory.CreateDirectory(folder);
            string resource = Path.Combine(folder, "Murmur.VERSION");
            File.WriteAllText(resource, version + "\r\n", new UTF8Encoding(false));
            string extra = Path.Combine(folder, "Other.txt");
            File.WriteAllText(extra, "not the version");
            string output = Path.Combine(folder, "fixture.exe");
            using (CSharpCodeProvider provider = new CSharpCodeProvider())
            {
                CompilerParameters options = new CompilerParameters { GenerateExecutable = true, OutputAssembly = output, CompilerOptions = "/platform:x64" };
                options.EmbeddedResources.Add(extra);
                if (version != null) options.EmbeddedResources.Add(resource);
                options.ReferencedAssemblies.Add("System.dll");
                CompilerResults results = provider.CompileAssemblyFromSource(options,
                    "using System; [assembly: System.Reflection.AssemblyTitle(\"fixture\")] static class P { [Obsolete] static int F; static void Main() { Console.WriteLine(F); } }");
                if (results.Errors.HasErrors) throw new Exception("fixture compile failed: " + results.Errors[0].ErrorText);
            }
            return File.ReadAllBytes(output);
        }

        private static void CheckPeResources()
        {
            byte[] exe = BuildExe("0.3.0", "pe");
            Check(PeResources.ReadVersion(exe) == "0.3.0", "reads Murmur.VERSION from a compiled x64 exe");
            Check(Encoding.UTF8.GetString(PeResources.ReadManifestResource(exe, "Other.txt")) == "not the version", "reads another resource");
            Check(PeResources.ReadManifestResource(exe, "Missing") == null, "missing resource is null");
            Check(PeResources.ReadVersion(BuildExe(null, "nover")) == null, "exe without VERSION has none");
            Throws<InvalidDataException>(delegate { PeResources.ReadVersion(new byte[4096]); }, "non-PE rejected");
            byte[] cut = new byte[700];
            Array.Copy(exe, cut, cut.Length);
            Throws<InvalidDataException>(delegate { PeResources.ReadVersion(cut); }, "truncated PE rejected");
            Random random = new Random(7);
            for (int i = 0; i < 300; i++)
            {
                byte[] fuzzed = (byte[])exe.Clone();
                fuzzed[random.Next(0, 1024)] ^= (byte)(1 << random.Next(8));
                try { PeResources.ReadVersion(fuzzed); }
                catch (InvalidDataException) { }
            }
            checks++;
            CheckPeBounds(exe);
            string built = Path.Combine(Environment.CurrentDirectory, "build", "Murmur.exe");
            if (File.Exists(built))
                Check(PeResources.ReadVersion(File.ReadAllBytes(built)) == File.ReadAllText(Path.Combine(Environment.CurrentDirectory, "VERSION")).Trim(),
                    "reads the version from the real Murmur build");
        }

        private static uint U32(byte[] b, int at) { return BitConverter.ToUInt32(b, at); }
        private static void Put(byte[] b, int at, uint value) { Array.Copy(BitConverter.GetBytes(value), 0, b, at, 4); }

        // File offset of an RVA, and the end of its section's raw data.
        private static int FileOffset(byte[] pe, uint rva, out int sectionEnd)
        {
            int nt = BitConverter.ToInt32(pe, 0x3C);
            int count = BitConverter.ToUInt16(pe, nt + 6), optionalSize = BitConverter.ToUInt16(pe, nt + 20);
            for (int s = 0; s < count; s++)
            {
                int header = nt + 24 + optionalSize + s * 40;
                uint va = U32(pe, header + 12), raw = U32(pe, header + 16), pointer = U32(pe, header + 20);
                if (rva >= va && rva < va + raw) { sectionEnd = (int)(pointer + raw); return (int)(pointer + (rva - va)); }
            }
            throw new Exception("RVA not in a section");
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int from)
        {
            for (int i = from; i + needle.Length <= haystack.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        // Crafted images: a resource RVA that only lands in a section after 32-bit wrap-around, and a
        // resource whose length runs past the end of its section, are both refused.
        private static void CheckPeBounds(byte[] exe)
        {
            int nt = BitConverter.ToInt32(exe, 0x3C);
            int end;
            int cli = FileOffset(exe, U32(exe, nt + 24 + 112 + 14 * 8), out end);
            uint resourcesRva = U32(exe, cli + 24);
            byte[] data = Encoding.UTF8.GetBytes("0.3.0\r\n");
            int at = IndexOf(exe, data, 0) - 4;
            Check(at > 0 && U32(exe, at) == data.Length, "fixture VERSION resource located");
            int resources = FileOffset(exe, resourcesRva, out end);
            uint offset = (uint)(at - resources);
            byte[] row = new byte[8];
            Array.Copy(BitConverter.GetBytes(offset), row, 4);
            row[4] = 1;   // ManifestResourceAttributes.Public
            int rowAt = IndexOf(exe, row, IndexOf(exe, Encoding.ASCII.GetBytes("BSJB"), 0));
            Check(rowAt > 0 && IndexOf(exe, row, rowAt + 1) < 0, "fixture ManifestResource row located");

            byte[] wrapped = (byte[])exe.Clone();
            Put(wrapped, cli + 24, 0xFFFFF000);
            Put(wrapped, cli + 28, 0x00100000);
            Put(wrapped, rowAt, unchecked(resourcesRva + offset - 0xFFFFF000));
            Throws<InvalidDataException>(delegate { PeResources.ReadManifestResource(wrapped, "Murmur.VERSION"); }, "resource RVA that wraps past 4 GB is refused");

            byte[] spanning = (byte[])exe.Clone();
            FileOffset(exe, resourcesRva + offset, out end);
            uint length = (uint)(end - (at + 4) + 8);
            Check(at + 4 + length <= exe.Length, "fixture has data after the section");
            Put(spanning, at, length);
            Put(spanning, cli + 28, 0x00100000);
            Throws<InvalidDataException>(delegate { PeResources.ReadManifestResource(spanning, "Murmur.VERSION"); }, "resource running past its section is refused");
        }

        // ---- signed manifests ----

        private sealed class Publisher
        {
            public RSACryptoServiceProvider Key = new RSACryptoServiceProvider(3072);
            public FakeHttp Http = new FakeHttp();
            public byte[] Exe;

            public Publisher() { Key.PersistKeyInCsp = false; }

            public static string Manifest(string product, string version, string file, long size, string sha)
            {
                return "{\"product\":\"" + product + "\",\"version\":\"" + version + "\",\"file\":\"" + file + "\",\"size\":" + size + ",\"sha256\":\"" + sha + "\"}";
            }

            public void Publish(string tag, byte[] exe, string manifest, long listedSize)
            {
                Exe = exe;
                string download = "https://github.com/AkshayReddyGujjula/murmur/releases/download/" + tag + "/";
                byte[] bytes = Encoding.UTF8.GetBytes(manifest);
                byte[] signature = Key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                Http.Routes.Clear();
                Http.Ok(UpdateClient.LatestReleaseUrl, Encoding.UTF8.GetBytes(ReleaseJson(tag, false, listedSize)));
                Http.Redirect(download + "Murmur-update.json", "https://objects.githubusercontent.com/m");
                Http.Ok("https://objects.githubusercontent.com/m", bytes);
                Http.Redirect(download + "Murmur-update.json.sig", "https://objects.githubusercontent.com/s");
                Http.Ok("https://objects.githubusercontent.com/s", Encoding.ASCII.GetBytes(Convert.ToBase64String(signature) + "\n"));
                Http.Redirect(download + "Murmur-Setup.exe", "https://release-assets.githubusercontent.com/e");
                Http.Ok("https://release-assets.githubusercontent.com/e", exe);
            }

            public RSAParameters PublicKey { get { return Key.ExportParameters(false); } }
        }

        private static PreparedUpdate Prepare(Publisher publisher, RSAParameters? key, string current, string root)
        {
            UpdateClient client = new UpdateClient(publisher.Http, key);
            UpdateCheckResult result = client.Check(SemanticVersion.Parse(current));
            ReleaseInfo release = result.Release ?? ReleaseInfo.Parse(publisher.Http.Routes[UpdateClient.LatestReleaseUrl].Body);
            return client.Prepare(release, SemanticVersion.Parse(current), root);
        }

        private static void Rejected(Publisher publisher, RSAParameters? key, string current, string expected, string name)
        {
            string root = Path.Combine(temp, "updates-" + Guid.NewGuid().ToString("N"));
            try
            {
                Prepare(publisher, key, current, root).Dispose();
                throw new Exception(name + " (was accepted)");
            }
            catch (UpdateRejectedException error)
            {
                Check(error.Message.Contains(expected), name + " (message: " + error.Message + ")");
                Check(!Directory.Exists(root) || !Directory.EnumerateFiles(root, "Murmur-Setup.exe", SearchOption.AllDirectories).Any(), name + " leaves no verified exe");
            }
        }

        private static void CheckSignedUpdates()
        {
            byte[] exe = BuildExe("0.3.0", "update");
            string sha = UpdateClient.Sha256Hex(exe);
            Publisher publisher = new Publisher();
            RSAParameters key = publisher.PublicKey;
            RSAParameters parsed;
            Check(ReleaseKey.TryCreate(Convert.ToBase64String(key.Modulus), Convert.ToBase64String(key.Exponent), out parsed), "3072-bit key accepted");
            using (RSACryptoServiceProvider small = new RSACryptoServiceProvider(2048))
            {
                small.PersistKeyInCsp = false;
                RSAParameters p = small.ExportParameters(false);
                Check(!ReleaseKey.TryCreate(Convert.ToBase64String(p.Modulus), Convert.ToBase64String(p.Exponent), out parsed), "2048-bit key refused");
            }
            Check(!ReleaseKey.TryCreate("", "", out parsed) && !ReleaseKey.TryCreate("not base64!", "AQAB", out parsed), "placeholder or malformed key refused");
            Check(ReleaseKey.IsConfigured == (ReleaseKey.ModulusBase64.Length > 0), "embedded key state");

            string good = Publisher.Manifest("Murmur", "0.3.0", "Murmur-Setup.exe", exe.Length, sha);
            publisher.Publish(Tag, exe, good, exe.Length);
            string root = Path.Combine(temp, "updates-good");
            PreparedUpdate prepared = Prepare(publisher, key, "0.2.0", root);
            Check(prepared.Version == "0.3.0" && prepared.Sha256 == sha, "valid signed update accepted");
            Check(prepared.ExePath == Path.Combine(root, "0.3.0", "Murmur-Setup.exe") && File.ReadAllBytes(prepared.ExePath).SequenceEqual(exe), "verified exe saved under updates\\<version>");
            Check(!File.Exists(prepared.ExePath + ".partial"), "no partial file left");
            string saved = Path.GetDirectoryName(prepared.ExePath);
            Check(File.ReadAllText(Path.Combine(saved, "Murmur-update.json")) == good
                && UpdateSignature.Verify(File.ReadAllBytes(Path.Combine(saved, "Murmur-update.json")), File.ReadAllBytes(Path.Combine(saved, "Murmur-update.json.sig")), key),
                "signed manifest and signature saved beside the exe for --apply-update");
            // The verified file stays open (FileShare.Read) until it has started: it can't be
            // overwritten, deleted or renamed, nor its folder renamed.
            Throws<IOException>(delegate { using (new FileStream(prepared.ExePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { } }, "held update can't be opened for writing");
            Throws<IOException>(delegate { File.Delete(prepared.ExePath); }, "held update can't be deleted");
            Throws<IOException>(delegate { File.Move(prepared.ExePath, prepared.ExePath + ".moved"); }, "held update can't be renamed");
            Throws<IOException>(delegate { Directory.Move(saved, saved + "-moved"); }, "held update's folder can't be renamed");
            prepared.Reverify();
            checks++;
            PreparedUpdate again = Prepare(publisher, key, "0.2.0", root);
            Check(again.ExePath == prepared.ExePath && publisher.Http.Requested.Count(u => u.EndsWith("/e")) == 1, "an already verified download is reused");
            again.Dispose();
            prepared.Dispose();
            Throws<UpdateRejectedException>(delegate { prepared.Reverify(); }, "a released update can't be started");
            using (new FileStream(prepared.ExePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            checks++;

            // Regression: a scanner holding the new file during the rename is retried, not fatal.
            {
                string lockedRoot = Path.Combine(temp, "updates-av-lock");
                UpdateClient client = new UpdateClient(publisher.Http, key);
                var sleeps = new List<int>();
                int moves = 0;
                client.Sleep = sleeps.Add;
                client.MoveFile = delegate(string from, string to)
                {
                    if (++moves <= 2) throw new IOException("simulated antivirus lock");
                    File.Move(from, to);
                };
                ReleaseInfo release = ReleaseInfo.Parse(publisher.Http.Routes[UpdateClient.LatestReleaseUrl].Body);
                using (PreparedUpdate locked = client.Prepare(release, SemanticVersion.Parse("0.2.0"), lockedRoot))
                    Check(moves == 3 && sleeps.SequenceEqual(new[] { 250, 500 }) && File.ReadAllBytes(locked.ExePath).SequenceEqual(exe)
                        && !File.Exists(locked.ExePath + ".partial"), "rename retried through a short lock");
                UpdateClient stuck = new UpdateClient(publisher.Http, key);
                stuck.Sleep = delegate { };
                stuck.MoveFile = delegate { throw new IOException("simulated permanent lock"); };
                Throws<IOException>(delegate { stuck.Prepare(release, SemanticVersion.Parse("0.2.0"), Path.Combine(temp, "updates-av-stuck")).Dispose(); },
                    "a lock that outlasts the retries still fails");
            }

            // A different file of the same name (larger than the signed size) is replaced, not trusted.
            File.WriteAllBytes(prepared.ExePath, new byte[exe.Length * 2]);
            using (PreparedUpdate replaced = Prepare(publisher, key, "0.2.0", root))
                Check(File.ReadAllBytes(replaced.ExePath).SequenceEqual(exe), "a stale or tampered download is replaced");
            // Same size, different bytes.
            byte[] flipped = (byte[])exe.Clone();
            flipped[100] ^= 1;
            File.WriteAllBytes(prepared.ExePath, flipped);
            using (PreparedUpdate replaced = Prepare(publisher, key, "0.2.0", root))
                Check(File.ReadAllBytes(replaced.ExePath).SequenceEqual(exe), "a same-size tampered download is replaced");

            // Links are refused: the updates folder, the version folder.
            string linked = Path.Combine(temp, "updates-linked");
            string elsewhere = Path.Combine(temp, "elsewhere");
            Directory.CreateDirectory(linked);
            Directory.CreateDirectory(elsewhere);
            if (Junction(Path.Combine(linked, "0.3.0"), elsewhere))
            {
                Throws<UpdateRejectedException>(delegate { Prepare(publisher, key, "0.2.0", linked).Dispose(); }, "a linked version folder is refused");
                Check(Directory.GetFiles(elsewhere).Length == 0, "nothing written through the link");
                Directory.Delete(Path.Combine(linked, "0.3.0"), false);
                string rootLink = Path.Combine(temp, "updates-rootlink");
                Check(Junction(rootLink, elsewhere), "junction created");
                Throws<UpdateRejectedException>(delegate { Prepare(publisher, key, "0.2.0", rootLink).Dispose(); }, "a linked updates folder is refused");
                Check(Directory.GetFileSystemEntries(elsewhere).Length == 0, "nothing written through the updates link");
                Directory.Delete(rootLink, false);
            }
            else Console.WriteLine("NOTE: junctions unavailable; link checks skipped.");

            Rejected(publisher, null, "0.2.0", "not configured", "no embedded key fails closed");
            Publisher other = new Publisher();
            Rejected(publisher, other.PublicKey, "0.2.0", "signature", "wrong key rejected");

            // Tampered manifest: signed bytes differ from served bytes.
            publisher.Publish(Tag, exe, good, exe.Length);
            byte[] tampered = Encoding.UTF8.GetBytes(good.Replace("\"size\":", "\"size\": "));
            publisher.Http.Ok("https://objects.githubusercontent.com/m", tampered);
            Rejected(publisher, key, "0.2.0", "signature", "tampered manifest rejected");
            publisher.Publish(Tag, exe, good, exe.Length);
            publisher.Http.Ok("https://objects.githubusercontent.com/s", Encoding.ASCII.GetBytes("AAAA"));
            Rejected(publisher, key, "0.2.0", "signature", "garbage signature rejected");

            publisher.Publish(Tag, exe, Publisher.Manifest("Murmur", "0.3.1", "Murmur-Setup.exe", exe.Length, sha), exe.Length);
            Rejected(publisher, key, "0.2.0", "doesn't match its release", "manifest version must equal the tag");
            publisher.Publish("v0.1.0", BuildExe("0.1.0", "old"), Publisher.Manifest("Murmur", "0.1.0", "Murmur-Setup.exe", exe.Length, sha), exe.Length);
            Rejected(publisher, key, "0.2.0", "not newer", "downgrade (replayed old release) rejected");
            publisher.Publish(Tag, exe, good, exe.Length);
            Rejected(publisher, key, "0.3.0", "not newer", "same version rejected");
            publisher.Publish(Tag, exe, Publisher.Manifest("Other", "0.3.0", "Murmur-Setup.exe", exe.Length, sha), exe.Length);
            Rejected(publisher, key, "0.2.0", "not for Murmur", "wrong product rejected");
            publisher.Publish(Tag, exe, Publisher.Manifest("Murmur", "0.3.0", "evil.exe", exe.Length, sha), exe.Length);
            Rejected(publisher, key, "0.2.0", "unexpected file", "wrong file name rejected");
            publisher.Publish(Tag, exe, Publisher.Manifest("Murmur", "0.3.0", "Murmur-Setup.exe", exe.Length + 1, sha), exe.Length + 1);
            Rejected(publisher, key, "0.2.0", "size and SHA-256", "size mismatch rejected");
            publisher.Publish(Tag, exe, good, exe.Length + 5);
            Rejected(publisher, key, "0.2.0", "size doesn't match", "listed asset size mismatch rejected");
            byte[] swapped = (byte[])exe.Clone();
            swapped[swapped.Length - 1] ^= 1;
            publisher.Publish(Tag, swapped, good, exe.Length);
            Rejected(publisher, key, "0.2.0", "size and SHA-256", "hash mismatch rejected");
            byte[] beta = BuildExe("0.4.0-beta.1", "beta");
            publisher.Publish("v0.4.0-beta.1", beta, Publisher.Manifest("Murmur", "0.4.0-beta.1", "Murmur-Setup.exe", beta.Length, UpdateClient.Sha256Hex(beta)), beta.Length);
            Rejected(publisher, key, "0.2.0", "prerelease", "signed prerelease (unflagged on GitHub) rejected");
            byte[] wrongVersion = BuildExe("0.2.9", "wrongver");
            publisher.Publish(Tag, wrongVersion, Publisher.Manifest("Murmur", "0.3.0", "Murmur-Setup.exe", wrongVersion.Length, UpdateClient.Sha256Hex(wrongVersion)), wrongVersion.Length);
            Rejected(publisher, key, "0.2.0", "is not Murmur 0.3.0", "embedded VERSION must match the manifest");
            publisher.Publish(Tag, exe, good, exe.Length);
            publisher.Http.Routes.Remove("https://objects.githubusercontent.com/s");
            Rejected(publisher, key, "0.2.0", "Couldn't download", "missing signature download rejected");
            publisher.Publish(Tag, exe, good, exe.Length);
            publisher.Http.Redirect(Download + "Murmur-Setup.exe", "https://evil.example/e");
            Rejected(publisher, key, "0.2.0", "Couldn't download", "exe redirect to another host rejected");
        }

        // A manifest signed by scripts/release-key.mjs + package.mjs's Node crypto verifies in .NET.
        private static void CheckNodeSignatureInterop()
        {
            string folder = Path.Combine(Environment.CurrentDirectory, "tests", "App", "fixtures", "update");
            byte[] manifest = File.ReadAllBytes(Path.Combine(folder, "Murmur-update.json"));
            byte[] signature = File.ReadAllBytes(Path.Combine(folder, "Murmur-update.json.sig"));
            string[] key = File.ReadAllLines(Path.Combine(folder, "test-public-key.txt"));
            RSAParameters parameters;
            Check(ReleaseKey.TryCreate(key[0].Trim(), key[1].Trim(), out parameters), "Node test public key parses");
            Check(UpdateSignature.Verify(manifest, signature, parameters), "Node-signed manifest verifies");
            byte[] changed = (byte[])manifest.Clone();
            changed[changed.Length - 3] ^= 1;
            Check(!UpdateSignature.Verify(changed, signature, parameters), "changed Node manifest fails");
            UpdateManifest parsed = UpdateManifest.Parse(manifest);
            Check(parsed.ProductName == "Murmur" && parsed.File == "Murmur-Setup.exe" && UpdateManifest.IsSha256(parsed.Sha256), "Node manifest shape");
        }

        // ---- apply ----

        private static void CheckApply()
        {
            int pid; string installed, sha;
            string fake = Path.Combine(temp, "x", "Murmur.exe");
            string goodSha = new string('a', 64);
            Check(UpdateApplyArguments.TryParse(new[] { "--apply-update", "42", fake, goodSha }, out pid, out installed, out sha) && pid == 42 && installed == fake && sha == goodSha, "apply arguments parse");
            Check(UpdateApplyArguments.Format(42, fake, goodSha) == "--apply-update 42 \"" + fake + "\" " + goodSha, "apply command line");
            Check(UpdateApplyArguments.IsApplyUpdate(new[] { "--apply-update" }) && !UpdateApplyArguments.IsApplyUpdate(new[] { "--settings" }), "apply switch");
            foreach (string[] bad in new[] {
                new[] { "--apply-update", "0", fake, goodSha }, new[] { "--apply-update", "-1", fake, goodSha }, new[] { "--apply-update", "42", "Murmur.exe", goodSha },
                new[] { "--apply-update", "42", fake, goodSha.ToUpperInvariant() }, new[] { "--apply-update", "42", fake }, new[] { "--apply", "42", fake, goodSha } })
                Check(!UpdateApplyArguments.TryParse(bad, out pid, out installed, out sha), "bad apply arguments refused: " + String.Join(" ", bad));

            byte[] exe020 = BuildExe("0.2.0", "apply-020"), exe030 = BuildExe("0.3.0", "apply-030"), exe040 = BuildExe("0.4.0", "apply-040");
            byte[] beta = BuildExe("0.3.0-beta.1", "apply-beta");
            string sha030 = UpdateClient.Sha256Hex(exe030);
            Publisher signer = new Publisher();
            RSAParameters key = signer.PublicKey;
            var launched = new List<string>();
            var log = new List<string>();
            Func<int, int, bool> exited = delegate(int p, int t) { return true; };

            // Success.
            string dir = ApplyFolder("ok", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            File.WriteAllText(Path.Combine(dir, "Murmur.previous.exe"), "stale backup from an earlier update");
            UpdateApplier applier = Applier(key, log, exited, launched.Add);
            Check(applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "apply succeeds");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe030), "Murmur.exe replaced");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.previous.exe")).SequenceEqual(exe020), "one backup kept");
            Check(!File.Exists(Path.Combine(dir, "Murmur.next.exe")), "staging file consumed");
            Check(Names(dir) == "data,Murmur.exe,Murmur.previous.exe,updates", "no other files created: " + Names(dir));
            Check(File.Exists(Path.Combine(dir, "data", "app", "settings.ini")), "data folder preserved");
            Check(launched.Count == 1 && launched[0] == Path.Combine(dir, "Murmur.exe"), "starts the installed copy");

            // Launch failure after replace: roll back and start the old version.
            dir = ApplyFolder("rollback", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            launched.Clear();
            int launches = 0;
            applier = Applier(key, log, exited, delegate(string exe)
            {
                launched.Add(Convert.ToBase64String(File.ReadAllBytes(exe)));
                if (launches++ == 0) throw new IOException("simulated start failure");
            });
            Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "apply reports failure");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020), "rollback restores the old Murmur.exe");
            Check(launched.Count == 2 && launched[1] == Convert.ToBase64String(exe020), "old version restarted after rollback");
            Check(!File.Exists(Path.Combine(dir, "Murmur.next.exe")), "no staging file after rollback");

            // The caller's hash is only an extra check: a different one is refused.
            dir = ApplyFolder("hash", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            launched.Clear();
            applier = Applier(key, log, exited, launched.Add);
            Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), new string('0', 64), Source(dir, "0.3.0")), "hash mismatch refused");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020) && !File.Exists(Path.Combine(dir, "Murmur.previous.exe")), "hash mismatch leaves the install untouched");
            Check(launched.Count == 1, "old version restarted after a refused update");

            // The attack: any exe with a caller-supplied SHA-256 and no valid signed manifest.
            byte[] evil = BuildExe("9.9.9", "evil");
            foreach (string variant in new[] { "unsigned", "other-key", "other-exe" })
            {
                Publisher attacker = variant == "other-key" ? new Publisher() : signer;
                string manifest = variant == "unsigned" ? null : variant == "other-key" ? Signed(evil, "0.3.0") : Signed(exe030, "0.3.0");
                dir = ApplyFolder("forged-" + variant, exe020, evil, "0.3.0", manifest, attacker);
                launched.Clear();
                applier = Applier(key, log, exited, launched.Add);
                Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), UpdateClient.Sha256Hex(evil), Source(dir, "0.3.0")), "forged update refused: " + variant);
                Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020) && !File.Exists(Path.Combine(dir, "Murmur.previous.exe")), "forged update changes nothing: " + variant);
            }

            // The source is swapped while the applier waits for the tray: the verified bytes read
            // before the wait are what gets installed, never the swapped file.
            dir = ApplyFolder("swap", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            string source = Source(dir, "0.3.0");
            launched.Clear();
            applier = Applier(key, log, delegate(int p, int t) { File.WriteAllBytes(source, evil); return true; }, launched.Add);
            Check(applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, source), "swap during the wait: verified bytes installed");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe030), "the swapped file is never installed");

            // The signed manifest decides the version: no downgrade, no prerelease, right folder.
            dir = ApplyFolder("downgrade", exe040, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            Check(!Applier(key, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0"))
                && File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe040), "older signed release can't replace a newer install");
            dir = ApplyFolder("same", exe030, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            Check(!Applier(key, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0"))
                && !File.Exists(Path.Combine(dir, "Murmur.previous.exe")), "same version is not reinstalled");
            dir = ApplyFolder("beta", exe020, beta, "0.3.0-beta.1", Signed(beta, "0.3.0-beta.1"), signer);
            Check(!Applier(key, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), UpdateClient.Sha256Hex(beta), Source(dir, "0.3.0-beta.1"))
                && File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020), "signed prerelease refused");
            dir = ApplyFolder("folder", exe020, exe030, "x", Signed(exe030, "0.3.0"), signer);
            Check(!Applier(key, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "x")), "update outside its version folder refused");
            dir = ApplyFolder("nokey", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            Check(!Applier(null, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "no release key: refused");
            dir = ApplyFolder("nowhere", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            string outside = Path.Combine(temp, "outside-" + Guid.NewGuid().ToString("N"), "0.3.0");
            Directory.CreateDirectory(outside);
            File.Copy(Source(dir, "0.3.0"), Path.Combine(outside, "Murmur-Setup.exe"));
            Check(!Applier(key, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Path.Combine(outside, "Murmur-Setup.exe")), "source outside <install>\\updates refused");
            dir = ApplyFolder("linked", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            string real = Path.Combine(temp, "linked-target");
            Directory.Move(Path.Combine(dir, "updates", "0.3.0"), real);
            if (Junction(Path.Combine(dir, "updates", "0.3.0"), real))
            {
                Check(!Applier(key, log, exited, launched.Add).Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0"))
                    && File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020), "linked version folder refused");
                Directory.Delete(Path.Combine(dir, "updates", "0.3.0"), false);
            }

            // ReplaceFile renamed Murmur.exe to the backup, then failed once: the retry moves the
            // update into place instead of failing on the missing Murmur.exe.
            dir = ApplyFolder("rename-once", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            launched.Clear();
            applier = Applier(key, log, exited, launched.Add);
            int replaceCalls = 0;
            applier.ReplaceFile = delegate(string next, string target, string backup)
            {
                if (replaceCalls++ == 0) { RenameToBackup(target, backup); throw new IOException("simulated: unable to move the replacement"); }
                File.Replace(next, target, backup);
            };
            Check(applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "apply recovers from a rename-then-fail");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe030) && File.ReadAllBytes(Path.Combine(dir, "Murmur.previous.exe")).SequenceEqual(exe020), "rename-then-fail: new installed, old backed up");

            // Every attempt fails after the rename: the verified backup is moved back (File.Move,
            // since Murmur.exe is missing), never deleted, and the old version starts.
            dir = ApplyFolder("rename-fail", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            File.WriteAllText(Path.Combine(dir, "Murmur.previous.exe"), "stale backup");
            launched.Clear();
            applier = Applier(key, log, exited, delegate(string exe) { launched.Add(File.Exists(exe) ? Convert.ToBase64String(File.ReadAllBytes(exe)) : "missing"); });
            int moves = 0;
            applier.ReplaceFile = delegate(string next, string target, string backup) { if (backup != null) RenameToBackup(target, backup); throw new IOException("simulated ReplaceFile failure"); };
            applier.MoveFile = delegate(string from, string to) { if (moves++ < 5) throw new IOException("simulated move failure"); File.Move(from, to); };
            Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "rename-then-fail every time reports failure");
            Check(File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020), "Murmur.exe restored from the verified backup");
            Check(launched.Count == 1 && launched[0] == Convert.ToBase64String(exe020), "old version restarted");
            Check(!File.Exists(Path.Combine(dir, "Murmur.next.exe")), "no staging file left");

            // The backup is changed after the rename: it is never restored or moved into place.
            dir = ApplyFolder("rename-tampered", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            log.Clear();
            applier = Applier(key, log, exited, delegate(string exe) { });
            int moved = 0;
            applier.ReplaceFile = delegate(string next, string target, string backup)
            {
                if (backup != null) { RenameToBackup(target, backup); File.WriteAllText(backup, "tampered"); }
                throw new IOException("simulated ReplaceFile failure");
            };
            applier.MoveFile = delegate(string from, string to) { moved++; File.Move(from, to); };
            Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "tampered backup: failure");
            Check(moved == 0 && !File.Exists(Path.Combine(dir, "Murmur.exe")), "an unverified backup is never put in place");
            Check(log.Any(l => l.Contains("doesn't match")), "unverified backup is logged");

            // ReplaceFile fails before renaming anything: a stale backup is left alone.
            dir = ApplyFolder("replace-fail", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            File.WriteAllText(Path.Combine(dir, "Murmur.previous.exe"), "stale backup");
            applier = Applier(key, log, exited, delegate(string exe) { });
            applier.ReplaceFile = delegate(string next, string target, string backup) { throw new IOException("simulated sharing violation"); };
            Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0"))
                && File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020)
                && File.ReadAllText(Path.Combine(dir, "Murmur.previous.exe")) == "stale backup", "failed replace keeps Murmur.exe; stale backup not restored");

            // Regression: the old tray never exited: nothing replaced, but Murmur is restarted (in the
            // background, so a still-running tray's mutex just makes it exit) instead of vanishing.
            dir = ApplyFolder("timeout", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            launched.Clear();
            var waits = new List<int>();
            applier = Applier(key, log, delegate(int p, int t) { waits.Add(t); return false; }, launched.Add);
            Check(!applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0")), "exit timeout refused");
            Check(waits.SequenceEqual(new[] { UpdateApplier.ExitTimeoutMs, UpdateApplier.ExtraExitTimeoutMs })
                && File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe020), "exit timeout waits once more, then changes nothing");
            Check(launched.Count == 1 && launched[0] == Path.Combine(dir, "Murmur.exe"), "exit timeout relaunches the unchanged installed copy");

            // A slow exit inside the extra wait still installs the update.
            dir = ApplyFolder("slow-exit", exe020, exe030, "0.3.0", Signed(exe030, "0.3.0"), signer);
            launched.Clear();
            int calls = 0;
            applier = Applier(key, log, delegate(int p, int t) { return ++calls == 2; }, launched.Add);
            Check(applier.Apply(7, Path.Combine(dir, "Murmur.exe"), sha030, Source(dir, "0.3.0"))
                && File.ReadAllBytes(Path.Combine(dir, "Murmur.exe")).SequenceEqual(exe030) && launched.Count == 1, "exit during the extra wait still updates");

            string install = Path.Combine(temp, "Murmur");
            Check(UpdateService.IsInstalledCopy(Path.Combine(install, "Murmur.exe"), install), "installed copy");
            Check(UpdateService.IsInstalledCopy(Path.Combine(install, "murmur.EXE"), install + "\\"), "installed copy, any case");
            Check(!UpdateService.IsInstalledCopy(Path.Combine(temp, "build", "Murmur.exe"), install), "development build is not installed");
            Check(!UpdateService.IsInstalledCopy(Path.Combine(install, "updates", "0.3.0", "Murmur-Setup.exe"), install), "the downloaded update is not the installed copy");
            Check(!UpdateService.IsInstalledCopy(Path.Combine(install, "Murmur-Setup.exe"), install), "only Murmur.exe updates");
        }

        private static UpdateApplier Applier(RSAParameters? key, List<string> log, Func<int, int, bool> wait, Action<string> launch)
        {
            UpdateApplier applier = new UpdateApplier(key, log.Add, wait, launch);
            applier.Sleep = delegate { };
            return applier;
        }

        private static string Signed(byte[] exe, string version)
        {
            return Publisher.Manifest("Murmur", version, "Murmur-Setup.exe", exe.Length, UpdateClient.Sha256Hex(exe));
        }

        // <temp>\install-<name>: Murmur.exe, a data folder and updates\<folder>\ with the update, its
        // manifest and signature (none when manifest is null).
        private static string ApplyFolder(string name, byte[] installed, byte[] update, string folder, string manifest, Publisher signer)
        {
            string dir = Path.Combine(temp, "install-" + name);
            Directory.CreateDirectory(Path.Combine(dir, "data", "app"));
            File.WriteAllText(Path.Combine(dir, "data", "app", "settings.ini"), "AutoPaste=0");
            File.WriteAllBytes(Path.Combine(dir, "Murmur.exe"), installed);
            Directory.CreateDirectory(Path.Combine(dir, "updates", folder));
            File.WriteAllBytes(Source(dir, folder), update);
            if (manifest != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(manifest);
                File.WriteAllBytes(Path.Combine(dir, "updates", folder, "Murmur-update.json"), bytes);
                File.WriteAllText(Path.Combine(dir, "updates", folder, "Murmur-update.json.sig"),
                    Convert.ToBase64String(signer.Key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) + "\n");
            }
            return dir;
        }

        private static string Source(string dir, string folder) { return Path.Combine(dir, "updates", folder, "Murmur-Setup.exe"); }

        // What a partly failed ReplaceFileW leaves: the replaced file already moved to the backup name.
        private static void RenameToBackup(string target, string backup)
        {
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(target, backup);
        }

        // A directory junction (no privilege needed); false if mklink isn't available.
        private static bool Junction(string link, string target)
        {
            ProcessStartInfo info = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (Process process = Process.Start(info))
            {
                process.StandardOutput.ReadToEnd();
                process.StandardError.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0;
            }
        }

        private static string Names(string dir)
        {
            return String.Join(",", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        }

        // ---- scheduler ----

        private sealed class FakeTimers
        {
            public DateTime Now = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            public readonly List<KeyValuePair<DateTime, Action>> Armed = new List<KeyValuePair<DateTime, Action>>();
            public int MaxArmed;

            public IDisposable Schedule(TimeSpan delay, Action action)
            {
                var entry = new KeyValuePair<DateTime, Action>(Now + delay, action);
                Armed.Add(entry);
                MaxArmed = Math.Max(MaxArmed, Armed.Count);
                return new Cancel(this, entry);
            }

            // Advances the clock to the next timer and fires it; false if nothing fires before `until`.
            public bool Step(DateTime until)
            {
                if (Armed.Count == 0) return false;
                var next = Armed.OrderBy(e => e.Key).First();
                if (next.Key > until) { Now = until; return false; }
                Armed.Remove(next);
                Now = next.Key;
                next.Value();
                return true;
            }

            private sealed class Cancel : IDisposable
            {
                private readonly FakeTimers owner; private readonly KeyValuePair<DateTime, Action> entry;
                public Cancel(FakeTimers owner, KeyValuePair<DateTime, Action> entry) { this.owner = owner; this.entry = entry; }
                public void Dispose() { owner.Armed.Remove(entry); }
            }
        }

        private static void CheckScheduler()
        {
            DateTime start = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
            Check(UpdateScheduler.NextDue(start, null, start) == start.AddMinutes(2), "first check two minutes after start");
            Check(UpdateScheduler.NextDue(start, start.AddHours(-1), start) == start.AddHours(23), "recent check postpones the startup check");
            Check(UpdateScheduler.NextDue(start, start.AddDays(-3), start) == start.AddMinutes(2), "old check: two minutes after start");
            Check(UpdateScheduler.NextDue(start, start.AddDays(30), start) == start.AddMinutes(2), "future check time (clock moved back) ignored");

            // Ten idle days: one check two minutes in, then exactly one per 24 h.
            FakeTimers timers = new FakeTimers();
            DateTime? last = null;
            var fired = new List<DateTime>();
            UpdateScheduler scheduler = null;
            scheduler = new UpdateScheduler(delegate { return timers.Now; }, timers.Schedule, delegate { return last; }, delegate { return true; },
                delegate { fired.Add(timers.Now); last = timers.Now; scheduler.Rearm(); });
            scheduler.Start();
            DateTime end = start.AddDays(10);
            int steps = 0;
            while (timers.Step(end) && steps++ < 1000) { }
            Check(fired.Count > 0 && fired[0] == start.AddMinutes(2), "first automatic check after two minutes");
            Check(fired.Count == 10, "one check per day over ten idle days (" + fired.Count + ")");
            for (int i = 1; i < fired.Count; i++) Check(fired[i] - fired[i - 1] >= TimeSpan.FromHours(24), "checks at least 24 h apart");
            Check(timers.MaxArmed == 1 && steps <= 12, "a single one-shot timer, no idle polling (" + steps + " wakeups)");

            // The check time can't be saved (read-only data folder): still at most once per 24 h.
            timers = new FakeTimers();
            fired.Clear();
            scheduler = new UpdateScheduler(delegate { return timers.Now; }, timers.Schedule, delegate { return (DateTime?)null; }, delegate { return true; },
                delegate { fired.Add(timers.Now); scheduler.Rearm(); });
            scheduler.Start();
            steps = 0;
            while (timers.Step(start.AddDays(3)) && steps++ < 1000) { }
            Check(fired.Count == 3 && steps < 10, "unsaved check time does not cause repeated checks (" + fired.Count + ", " + steps + ")");

            // Turned off: never checks, wakes at most once a day.
            timers = new FakeTimers();
            fired.Clear();
            scheduler = new UpdateScheduler(delegate { return timers.Now; }, timers.Schedule, delegate { return (DateTime?)null; }, delegate { return false; },
                delegate { fired.Add(timers.Now); });
            scheduler.Start();
            steps = 0;
            while (timers.Step(start.AddDays(5)) && steps++ < 1000) { }
            Check(fired.Count == 0 && steps <= 6, "disabled checks never run and wake at most daily");

            // A manual check at hour 10 moves the next automatic check to hour 34.
            timers = new FakeTimers();
            fired.Clear();
            last = null;
            scheduler = new UpdateScheduler(delegate { return timers.Now; }, timers.Schedule, delegate { return last; }, delegate { return true; },
                delegate { fired.Add(timers.Now); last = timers.Now; scheduler.Rearm(); });
            scheduler.Start();
            timers.Step(start.AddHours(10));
            Check(fired.Count == 1, "startup check ran");
            timers.Now = start.AddHours(10);
            last = timers.Now;           // manual check
            scheduler.Rearm();
            while (timers.Step(start.AddHours(40))) { }
            Check(fired.Count == 2 && fired[1] == start.AddHours(34), "manual check postpones the automatic one");
            scheduler.Stop();
            Check(timers.Armed.Count == 0, "stop cancels the timer");
        }

        // ---- state ----

        private static void CheckState()
        {
            string path = Path.Combine(temp, "app", "update.ini");
            UpdateState fresh = UpdateState.Load(path);
            Check(fresh.AutoCheck && fresh.SkipVersion == "" && !fresh.LastCheckUtc.HasValue, "defaults: automatic checks on");
            DateTime when = new DateTime(2026, 12, 9, 8, 7, 6, DateTimeKind.Utc);
            UpdateState.Update(path, delegate(UpdateState s) { s.AutoCheck = false; s.SkipVersion = "0.3.0"; s.LastCheckUtc = when; s.LastResult = "line1\r\nline2"; s.PendingVersion = "0.3.0"; });
            UpdateState.Update(path, delegate(UpdateState s) { s.AvailableVersion = "0.3.1"; });
            UpdateState back = UpdateState.Load(path);
            Check(!back.AutoCheck && back.SkipVersion == "0.3.0" && back.LastCheckUtc == when && back.AvailableVersion == "0.3.1" && back.PendingVersion == "0.3.0", "state round-trips and keeps other keys");
            Check(back.LastResult == "line1  line2", "state values stay on one line");
            Check(Directory.GetFiles(Path.GetDirectoryName(path)).Length == 1, "no temporary files left");

            // update.ini is untrusted UI text: control/direction characters removed, values clamped,
            // oversized files and links ignored.
            File.WriteAllText(path, "LastResult=ok\u0007\u202Eevil" + new string('x', 1000) + "\r\nAvailableVersion=0.9.0\r\n", new UTF8Encoding(false));
            UpdateState hostile = UpdateState.Load(path);
            Check(hostile.LastResult.Length == 300 && hostile.LastResult.StartsWith("ok  evil") && hostile.AvailableVersion == "0.9.0", "state values cleaned and clamped");
            File.WriteAllText(path, "AvailableVersion=0.9.0\r\n" + new string('#', UpdateState.MaxFileBytes), new UTF8Encoding(false));
            Check(UpdateState.Load(path).AvailableVersion == "", "oversized update.ini ignored");
            File.Delete(path);
            string target = Path.Combine(temp, "elsewhere.ini");
            File.WriteAllText(target, "AvailableVersion=0.9.0");
            if (CreateSymbolicLink(path, target, 2))   // unprivileged create (Developer Mode)
            {
                Check(UpdateState.Load(path).AvailableVersion == "", "linked update.ini ignored");
                UpdateState.Update(path, delegate(UpdateState st) { st.LastResult = "x"; });
                Check(File.ReadAllText(target) == "AvailableVersion=0.9.0", "never written through a link");
                File.Delete(path);
            }
            else Console.WriteLine("NOTE: file symlinks unavailable (no Developer Mode); update.ini link check skipped.");

            // The About pane's Install button: only for a stable version newer than this one.
            Check(AboutPane.OffersInstall("0.2.0", "0.3.0") && AboutPane.OffersInstall("0.3.0-rc.1", "0.3.0"), "About offers a newer stable release");
            Check(!AboutPane.OffersInstall("0.2.0", "0.3.0-beta.1") && !AboutPane.OffersInstall("0.3.0", "0.3.0")
                && !AboutPane.OffersInstall("0.3.0", "0.2.0") && !AboutPane.OffersInstall("0.2.0", "evil text"), "About never offers a prerelease, same, older or bad version");
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool CreateSymbolicLink(string link, string target, int flags);

        // ---- service: consent, dialogs, held handle ----

        private sealed class FakeUi : IUpdateUi
        {
            public UpdateChoice Choice = UpdateChoice.Later;
            public bool ConfirmAnswer = true;
            public int Offers, Messages, Confirms;
            public Action DuringOffer;
            public void Notify(string title, string text) { }
            public void Message(string text) { Messages++; }
            public bool Confirm(string text, string yes, string no) { Confirms++; return ConfirmAnswer; }
            public UpdateChoice Offer(string newVersion, string currentVersion, string url)
            {
                Offers++;
                if (DuringOffer != null) DuringOffer();
                return Choice;
            }
        }

        private static void Pump(List<Action> posted)
        {
            DateTime until = DateTime.UtcNow.AddSeconds(30);
            while (true)
            {
                Action next = null;
                lock (posted) if (posted.Count > 0) { next = posted[0]; posted.RemoveAt(0); }
                if (next != null) { next(); return; }
                if (DateTime.UtcNow > until) throw new Exception("the service posted nothing");
                System.Threading.Thread.Sleep(5);
            }
        }

        private static bool Writable(string path)
        {
            try { using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } return true; }
            catch (IOException) { return false; }
        }

        private static void CheckService()
        {
            byte[] exe = BuildExe("0.3.0", "service");
            Publisher publisher = new Publisher();
            publisher.Publish(Tag, exe, Signed(exe, "0.3.0"), exe.Length);
            string install = Path.Combine(temp, "service", "Murmur");
            Directory.CreateDirectory(install);
            var posted = new List<Action>();
            var log = new List<string>();
            FakeUi ui = new FakeUi();
            FakeTimers timers = new FakeTimers();
            DateTime now = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
            string busy = null;
            int exits = 0;
            bool lockedWhileStarting = false;
            string started = null;
            UpdateServiceOptions options = new UpdateServiceOptions
            {
                CurrentVersion = "0.2.0",
                ExecutablePath = Path.Combine(install, "Murmur.exe"),
                InstallDirectory = install,
                StatePath = Path.Combine(temp, "service", "update.ini"),
                Http = publisher.Http,
                Key = publisher.PublicKey,
                Post = delegate(Action action) { lock (posted) posted.Add(action); },
                ScheduleOnce = timers.Schedule,
                BusyReason = delegate { return busy; },
                Log = log.Add,
                Ui = ui,
                Exit = delegate { exits++; },
                UtcNow = delegate { return now; },
                StartProcess = delegate(ProcessStartInfo info)
                {
                    started = info.FileName;
                    lockedWhileStarting = File.Exists(info.FileName) && !Writable(info.FileName);
                    return null;
                },
            };
            Func<int> checksMade = delegate { return publisher.Http.Requested.Count(u => u == UpdateClient.LatestReleaseUrl); };
            using (UpdateService service = new UpdateService(options))
            {
                // Settings' "Check for updates": checks, then the tray's own dialog asks.
                service.CheckRequested();
                Pump(posted);
                Check(checksMade() == 1 && ui.Offers == 1, "IPC check runs and offers in the tray's dialog");
                Check(service.MenuLabel == "Install Murmur 0.3.0…", "available update in the menu");

                // A second request within 30 s is ignored (no network, no dialog).
                now = now.AddSeconds(10);
                service.CheckRequested();
                Check(checksMade() == 1 && ui.Offers == 1, "IPC checks are rate-limited to one per 30 s");

                // Murmur.UpdateInstall never installs: it only opens the dialog. Later = nothing.
                service.InstallRequested();
                Check(ui.Offers == 2 && started == null && publisher.Http.Requested.All(u => !u.EndsWith("/e")), "IPC install only opens the dialog; Later downloads nothing");

                // Regression: IPC install requests are rate-limited too (one dialog per 30 s).
                now = now.AddSeconds(5);
                service.InstallRequested();
                Check(ui.Offers == 2 && log.Any(l => l.StartsWith("Update install request ignored", StringComparison.Ordinal)),
                    "a second IPC install within 30 s opens no dialog");

                // One dialog at a time: requests while it is open are dropped.
                now = now.AddSeconds(31);
                ui.DuringOffer = delegate { service.InstallRequested(); service.MenuClicked(); };
                service.InstallRequested();
                Check(ui.Offers == 3 && ui.Messages == 0, "no second dialog while one is open");
                ui.DuringOffer = null;

                // Skip forgets the update: a later IPC install can't use it.
                now = now.AddSeconds(31);
                ui.Choice = UpdateChoice.Skip;
                service.InstallRequested();
                Check(ui.Offers == 4 && service.MenuLabel == "Update Murmur…" && UpdateState.Load(options.StatePath).SkipVersion == "0.3.0", "Skip clears the available update");
                now = now.AddSeconds(31);
                service.InstallRequested();
                Pump(posted);
                Check(ui.Offers == 5 && checksMade() == 2, "after Skip, IPC install becomes a check (and the same version is offered again only by that check)");

                // Install: downloaded, verified, held until the update has started, then released.
                now = now.AddSeconds(31);
                ui.Choice = UpdateChoice.Install;
                service.InstallRequested();
                Pump(posted);   // check result -> dialog -> Install -> download
                Check(checksMade() == 3 && ui.Offers == 6, "check after the cooldown, offered again");
                Pump(posted);   // download result -> start
                Check(started == Path.Combine(install, "updates", "0.3.0", "Murmur-Setup.exe") && exits == 1, "Install starts the verified update and quits");
                Check(lockedWhileStarting, "the update file is held (not writable) while it starts");
                Check(Writable(started), "the handle is released once it has started");
            }

            // Busy after the download: the held file stays locked during the wait; disposing the
            // service releases it.
            Directory.Delete(Path.Combine(install, "updates"), true);
            File.Delete(options.StatePath);
            int busyCalls = 0;
            started = null;
            options.BusyReason = delegate { return busyCalls++ == 0 ? null : "a dictation"; };
            ui.Choice = UpdateChoice.Install;
            UpdateService deferred = new UpdateService(options);
            deferred.MenuClicked();   // no update known yet: a manual check
            Pump(posted);
            Pump(posted);
            string held = Path.Combine(install, "updates", "0.3.0", "Murmur-Setup.exe");
            Check(started == null && timers.Armed.Count == 1 && File.Exists(held) && !Writable(held), "deferred install keeps the verified file held");
            deferred.Dispose();
            Check(Writable(held) && timers.Armed.Count == 0, "disposing the service releases the held update");
        }

        // The update dialog: Later is the default, Esc and focus; Enter never installs.
        private static void CheckDialog()
        {
            int[] result = new int[1];
            using (Form dialog = UpdateDialogs.Build("text", "https://github.com/AkshayReddyGujjula/murmur/releases", new[] { "Install", "Later", "Skip this version" }, result))
            {
                Button accept = (Button)dialog.AcceptButton, cancel = (Button)dialog.CancelButton;
                Check(accept.Text == "Later" && cancel.Text == "Later", "Enter and Esc both mean Later");
                Check(dialog.ActiveControl is Button && dialog.ActiveControl.Text == "Later", "Later has the focus");
                Button install = dialog.Controls.OfType<Button>().First(b => b.Text == "Install");
                Check(install.TabIndex > accept.TabIndex && !install.UseMnemonic, "Install is not first in tab order and has no mnemonic");
                Check(result[0] == 1, "closing the window means Later");
            }
            using (Form dialog = UpdateDialogs.Build("busy", null, new[] { "Install after it finishes", "Not now" }, result))
                Check(((Button)dialog.AcceptButton).Text == "Not now", "busy confirmation defaults to Not now");
        }

        // ---- IPC ----

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static void CheckIpc()
        {
            Check(SettingsIpc.UpdateCheck == "Murmur.UpdateCheck" && SettingsIpc.UpdateInstall == "Murmur.UpdateInstall", "update message names");
            Check(SettingsIpc.Id(SettingsIpc.UpdateCheck) >= 0xC000 && SettingsIpc.Id(SettingsIpc.UpdateCheck) != SettingsIpc.Id(SettingsIpc.UpdateInstall), "registered update message ids");
            // Post straight to this test's own message-only window (never SettingsIpc.Post, which
            // would reach a real running tray).
            using (TrayMessageWindow window = new TrayMessageWindow())
            {
                int checkCount = 0, installCount = 0, changed = 0;
                window.UpdateCheck = delegate { checkCount++; };
                window.UpdateInstall = delegate { installCount++; };
                window.SettingsChanged = delegate { changed++; };
                Check(PostMessage(window.Handle, SettingsIpc.Id(SettingsIpc.UpdateCheck), IntPtr.Zero, IntPtr.Zero), "post update check");
                Check(PostMessage(window.Handle, SettingsIpc.Id(SettingsIpc.UpdateInstall), IntPtr.Zero, IntPtr.Zero), "post update install");
                DateTime until = DateTime.UtcNow.AddSeconds(5);
                while ((checkCount == 0 || installCount == 0) && DateTime.UtcNow < until) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
                Check(checkCount == 1 && installCount == 1 && changed == 0, "tray window routes the update messages");
            }
        }
    }
}
