using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Murmur.App;
using Murmur.App.Models;

namespace Murmur.Tests.App
{
    internal static class ModelsTests
    {
        private const int Cut = 32768;
        private static readonly byte[] Payload = MakePayload();
        private static readonly string PayloadHash = Hash(Payload);
        private static int checks;

        public static int Main()
        {
            string temp = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "murmur-models-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(temp);
            try
            {
                CheckCatalog(temp);
                CheckRuntimeArchive(temp);
                CheckPrivateRuntimeDirectory(temp);
                CheckDamagedRuntimeReinstall(temp);
                CheckGgufAndStore(temp);
                CheckDownload(temp);
                CheckInterruptedRedirect(temp);
                CheckIgnoredRange(temp);
                CheckHashMismatch(temp);
                CheckStall(temp);
                CheckCancellation(temp);
                Console.WriteLine("PASS: Model catalog, store, imports and resumable downloads (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
            }
            finally { Directory.Delete(temp, true); }
        }

        private static void CheckCatalog(string temp)
        {
            var store = new ModelStore(Path.Combine(temp, "catalog"));
            ModelCatalog defaults = store.LoadCatalog();
            string[] expected =
            {
                "transcribe-cpp-0.6.0-win-x64-cpu-vulkan", "cohere-transcribe-2.0-Q8_0", "cohere-transcribe-2.0-Q4_K_M",
                "cohere-transcribe-2.0-nano-Q8_0", "cohere-transcribe-2.0-nano-Q4_K_M",
                "nemotron-speech-streaming-en-0.6b-Q8_0", "parakeet-unified-en-0.6b-Q8_0", "parakeet-tdt-0.6b-v2-Q8_0",
                DiarizationModelPin.Id, VadModelPin.Id
            };
            Check(defaults.Version == 2 && defaults.Entries.Select(e => e.Id).SequenceEqual(expected), "built-in runtime and GGUF IDs");
            foreach (ModelEntry entry in defaults.Entries)
            {
                ModelFile file = entry.Files.Single();
                Check(!entry.Placeholder && new Uri(file.Url).Scheme == "https" && new Uri(entry.LicenseUrl).Scheme == "https"
                    && ModelCatalog.IsHash(file.Sha256) && file.SizeBytes == entry.SizeBytes && ModelCatalog.IsSafeId(entry.Id),
                    "verified catalogue metadata shape for " + entry.Id);
                if (entry.Kind == "model")
                    Check(Path.GetFileNameWithoutExtension(file.FileName) == entry.Id && entry.Recommendation != null
                        && entry.Capabilities != null && entry.Languages.Contains("en"), "downloaded model ID matches the GGUF filename");
            }
            ModelEntry nanoQ4 = defaults.Entries.Single(e => e.Id == "cohere-transcribe-2.0-nano-Q4_K_M");
            ModelEntry cohere2bQ4 = defaults.Entries.Single(e => e.Id == "cohere-transcribe-2.0-Q4_K_M");
            ModelEntry nemotronStream = defaults.Entries.Single(e => e.Id == "nemotron-speech-streaming-en-0.6b-Q8_0");
            Check(defaults.Entries[0].SizeBytes == 18044508 && nanoQ4.SizeBytes == 334728224
                && cohere2bQ4.SizeBytes == 1404711296 && nemotronStream.SizeBytes == 729650176
                && nemotronStream.Capabilities.Streaming,
                "runtime, Q4, and streaming model published sizes");
            Check(nanoQ4.Recommendation.AccuracyRank == null && nanoQ4.Recommendation.WarmCpu10SecondsMs == null,
                "unmeasured Q4 does not advertise benchmark results");
            ModelEntry vad = defaults.Entries.Single(e => e.Kind == VadModelPin.Kind);
            ModelFile vadFile = vad.Files.Single();
            Check(vad.Id == VadModelPin.Id && vad.Kind == VadModelPin.Kind && vad.Runtime == "transcribe-cpp"
                && vad.License == "MIT" && vad.LicenseUrl == "https://opensource.org/licenses/MIT"
                && vad.SizeBytes == 1241056 && vadFile.FileName == "silero-vad-v6.2-F32.gguf"
                && vadFile.Url == "https://huggingface.co/handy-computer/silero-vad-v6.2-gguf/resolve/main/silero-vad-v6.2-F32.gguf"
                && vadFile.SizeBytes == 1241056
                && vadFile.Sha256 == "0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6",
                "built-in Silero VAD pin metadata");
            Check(VadModelPin.FilePath(store.Root) == Path.Combine(store.Root, VadModelPin.Id, VadModelPin.FileName),
                "built-in Silero VAD pin file path");
            string json = @"{""version"":2,""entries"":[{""id"":""transcribe-runtime"",""kind"":""runtime"",
                ""displayName"":""Runtime"",""family"":""transcribe"",""runtime"":""transcribe-cpp"",
                ""languages"":[],""license"":""MIT"",""licenseUrl"":""https://example.org/LICENSE"",
                ""sizeBytes"":100,""files"":[{""fileName"":""transcribe.dll"",""url"":""https://example.org/transcribe"",
                ""sha256"":""" + PayloadHash + @""",""sizeBytes"":100}],""capabilities"":{""streaming"":true},
                ""recommendedFlags"":[""--cpu""]}]}";
            Directory.CreateDirectory(store.Root);
            File.WriteAllText(Path.Combine(store.Root, "models.json"), json);
            ModelCatalog custom = store.LoadCatalog();
            Check(custom.Version == 2 && custom.Entries[0].Kind == "runtime", "runtime entry loaded from override");
            Check(custom.Entries[0].Capabilities.Streaming && custom.Entries[0].RecommendedFlags[0] == "--cpu", "runtime metadata");
            ModelEntry diarization = custom.Entries.Single(entry => entry.Kind == DiarizationModelPin.Kind);
            ModelFile gguf = diarization.Files.Single();
            Check(diarization.License == "OpenMDW-1.1" && diarization.LicenseUrl == "https://openmdw.ai/license/1-1/"
                && diarization.Recommendation == null && gguf.FileName == "Nemotron-3-Diarization-Q8_0.gguf"
                && gguf.Url == "https://huggingface.co/handy-computer/Nemotron-3-Diarization-gguf/resolve/main/" + gguf.FileName
                && gguf.SizeBytes == 108664384 && gguf.Sha256 == "8bb6dbb3de10c94f2b413e83e0219f6a7c4a86e3a9be3074e2b46e17b9770028",
                "built-in diarization pin survives catalogue overrides");
            gguf.Sha256 = PayloadHash;
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(diarization, false), "diarization pin cannot be changed by a catalogue");
            ModelEntry vadOverride = custom.Entries.Single(entry => entry.Kind == VadModelPin.Kind);
            ModelFile vadGguf = vadOverride.Files.Single();
            Check(vadOverride.Id == VadModelPin.Id && vadOverride.License == "MIT"
                && vadOverride.LicenseUrl == "https://opensource.org/licenses/MIT"
                && vadGguf.FileName == "silero-vad-v6.2-F32.gguf"
                && vadGguf.Url == "https://huggingface.co/handy-computer/silero-vad-v6.2-gguf/resolve/main/" + vadGguf.FileName
                && vadGguf.SizeBytes == 1241056
                && vadGguf.Sha256 == "0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6",
                "built-in VAD pin survives catalogue overrides");
            ModelEntry vadTampered = EmbeddedModelCatalog.CreateVad();
            vadTampered.Files[0].Sha256 = PayloadHash;
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadTampered, false), "VAD pin SHA-256 cannot be changed by a catalogue");
            vadTampered = EmbeddedModelCatalog.CreateVad();
            vadTampered.Files[0].Url = "https://example.org/" + VadModelPin.FileName;
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadTampered, false), "VAD pin URL cannot be changed by a catalogue");
            vadTampered = EmbeddedModelCatalog.CreateVad();
            vadTampered.Files[0].SizeBytes = 1241057;
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadTampered, false), "VAD pin size cannot be changed by a catalogue");
            vadTampered = EmbeddedModelCatalog.CreateVad();
            vadTampered.Files[0].FileName = "other.gguf";
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadTampered, false), "VAD pin file name cannot be changed by a catalogue");
            vadTampered = EmbeddedModelCatalog.CreateVad();
            vadTampered.License = "Apache-2.0";
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadTampered, false), "VAD pin license cannot be changed by a catalogue");
            vadTampered = EmbeddedModelCatalog.CreateVad();
            vadTampered.Id = "silero-vad-other";
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadTampered, false), "VAD model ID is reserved");
            ModelEntry vadImpostor = Entry("https://example.org/model.gguf");
            vadImpostor.Id = VadModelPin.Id;
            Throws<InvalidDataException>(() => ModelCatalog.ValidateEntry(vadImpostor, false), "VAD model ID cannot be claimed by another model");
            Throws<InvalidDataException>(() => ModelCatalog.Parse(json.Replace("https://", "http://")), "insecure catalog URL");
            Throws<InvalidDataException>(() => ModelCatalog.Parse(json.Replace(PayloadHash, "xyz")), "invalid SHA-256");
            foreach (string name in new[] { "../other.dll", "sub/other.dll", @"sub\\other.dll", "bad..dll", "NUL .dll", "x.partial", "x.dll:stream" })
                Throws<InvalidDataException>(() => ModelCatalog.Parse(json.Replace("transcribe.dll", name)), "unsafe catalog file name " + name);
            Throws<InvalidDataException>(() => ModelCatalog.Parse(json.Replace("100", "100000000000")), "oversized catalog file");
            Throws<InvalidDataException>(() => ModelCatalog.Parse(json.Replace(@"""sizeBytes"":100}]", @"""sizeBytes"":90}]")),
                "entry size must match its files");
            Throws<InvalidDataException>(() => new ModelDownloader(store).Download(Entry("http://localhost:1/"), 2),
                "production downloader rejects loopback HTTP");
            Throws<InvalidDataException>(() => new ModelDownloader(store, 500, true).Download(Entry("http://example.org/"), 2),
                "test mode rejects non-loopback HTTP");
        }

        private static void CheckRuntimeArchive(string temp)
        {
            string stage = Path.Combine(temp, "archive");
            Directory.CreateDirectory(stage);
            byte[] pax = PaxRecord("path=platform/pax.txt");
            byte[] archive = MakeTarGz(tar =>
            {
                WriteTar(tar, "platform/", '5', 0);
                WriteTar(tar, "data.txt", '0', 2, Encoding.UTF8.GetBytes("ok"), "platform/licenses");
                WriteTar(tar, "PaxHeader", 'x', pax.Length, pax);
                WriteTar(tar, "fallback.txt", '0', 3, Encoding.UTF8.GetBytes("pax"));
            });
            Extract(archive, stage);
            Check(File.ReadAllText(Path.Combine(stage, "platform", "licenses", "data.txt")) == "ok", "ustar file, directory, and prefix");
            Check(File.ReadAllText(Path.Combine(stage, "platform", "pax.txt")) == "pax", "PAX local path override");

            foreach (string path in new[] { "../outside.dll", "sub/../../outside.dll", "/abs", @"C:\absolute", "sub/safe:stream", "sub/NUL.dll", "sub//empty" })
                Throws<InvalidDataException>(() => Extract(MakeTarGz(tar => WriteTar(tar, path, '0', 0)), stage), "unsafe tar path " + path);
            Check(!File.Exists(Path.Combine(temp, "outside.dll")), "tar did not escape the staging directory");
            foreach (char type in new[] { '1', '2', '3', '4', '6', 'S' })
                Throws<InvalidDataException>(() => Extract(MakeTarGz(tar => WriteTar(tar, "special", type, 0)), stage), "tar rejected special entry " + type);
            Throws<InvalidDataException>(() => Extract(MakeTarGz(tar => WriteTar(tar, "big", '0', RuntimeArchive.MaxExtractedBytes + 1)), stage),
                "oversized runtime file");
            Throws<InvalidDataException>(() => Extract(MakeTarGz(tar => WriteTar(tar, "short", '0', 1024), false), stage), "truncated file data");
            Throws<InvalidDataException>(() => Extract(MakeTarGz(tar => tar.WriteByte(1), false), stage), "truncated header");
            Throws<InvalidDataException>(() => Extract(MakeTarGz(tar => tar.Write(new byte[512], 0, 512), false), stage), "truncated end marker");
            byte[] redirect = PaxRecord("path=../outside.dll");
            Throws<InvalidDataException>(() => Extract(MakeTarGz(tar =>
            {
                WriteTar(tar, "PaxHeader", 'x', redirect.Length, redirect);
                WriteTar(tar, "inside.dll", '0', 0);
            }), stage), "PAX traversal override");
        }

        private static byte[] MakeTarGz(Action<Stream> entries, bool end = true)
        {
            using (var bytes = new MemoryStream())
            {
                using (var gzip = new GZipStream(bytes, CompressionMode.Compress, true))
                {
                    entries(gzip);
                    if (end) gzip.Write(new byte[1024], 0, 1024);
                }
                return bytes.ToArray();
            }
        }

        private static void WriteTar(Stream tar, string name, char type, long size, byte[] data = null, string prefix = "")
        {
            var header = new byte[512];
            Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
            Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0')).CopyTo(header, 124);
            for (int i = 148; i < 156; i++) header[i] = (byte)' ';
            header[156] = (byte)type;
            Encoding.ASCII.GetBytes("ustar\0" + "00").CopyTo(header, 257);
            Encoding.ASCII.GetBytes(prefix).CopyTo(header, 345);
            int checksum = header.Sum(b => (int)b);
            Encoding.ASCII.GetBytes(Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
            tar.Write(header, 0, header.Length);
            if (data == null) return;
            tar.Write(data, 0, data.Length);
            int padding = (512 - data.Length % 512) % 512;
            tar.Write(new byte[padding], 0, padding);
        }

        private static byte[] PaxRecord(string content)
        {
            int length = Encoding.UTF8.GetByteCount(content) + 2;
            int digits = length.ToString(CultureInfo.InvariantCulture).Length;
            while ((length + digits).ToString(CultureInfo.InvariantCulture).Length != digits) digits++;
            return Encoding.UTF8.GetBytes((length + digits).ToString(CultureInfo.InvariantCulture) + " " + content + "\n");
        }

        private static void Extract(byte[] archive, string stage)
        {
            using (var input = new MemoryStream(archive))
                RuntimeArchive.Extract(input, stage, CancellationToken.None);
        }

        private static void CheckPrivateRuntimeDirectory(string temp)
        {
            string path = Path.Combine(temp, "private-runtime");
            RuntimeInstaller.CreatePrivateDirectory(path);
            RuntimeInstaller.CreatePrivateDirectory(path);
            DirectorySecurity security = Directory.GetAccessControl(path);
            Check(security.AreAccessRulesProtected, "runtime DACL is protected from parent inheritance");
            var expected = new HashSet<SecurityIdentifier>
            {
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            };
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) expected.Add(identity.User);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                Check(expected.Remove((SecurityIdentifier)rule.IdentityReference) && !rule.IsInherited
                    && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights == FileSystemRights.FullControl
                    && rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit), "only explicit trusted runtime principals");
            Check(expected.Count == 0, "all expected principals have access");
            string library = Path.Combine(path, "synthetic.dll");
            File.WriteAllText(library, "ACL probe");
            FileSecurity dll = File.GetAccessControl(library);
            Check(dll.GetAccessRules(true, true, typeof(SecurityIdentifier)).Count == security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Count,
                "extracted files inherit the private directory's principals");
        }

        private static void CheckDamagedRuntimeReinstall(string temp)
        {
            const string library = "transcribe.dll";
            byte[] archive = MakeTarGz(tar => WriteTar(tar, EmbeddedModelCatalog.RuntimePlatform + "/" + library, '0', 2, Encoding.UTF8.GetBytes("ok")));
            ModelEntry entry = EmbeddedModelCatalog.Create().Entries.First(item => item.Id == EmbeddedModelCatalog.RuntimeId);
            entry.SizeBytes = entry.Files[0].SizeBytes = archive.Length;
            entry.Files[0].Sha256 = Hash(archive);
            entry.Files[0].Url = "https://runtime.invalid/runtime.tar.gz";

            // A finished download in the cache, so nothing is fetched.
            string root = Path.Combine(temp, "damaged-runtime");
            RuntimeInstaller.CreatePrivateDirectory(root);
            string cache = new ModelStore(root).ModelDirectory(entry.Id);
            Directory.CreateDirectory(cache);
            File.WriteAllBytes(Path.Combine(cache, entry.Files[0].FileName), archive);

            string destination = Path.Combine(root, "installed");
            string platform = Path.Combine(destination, EmbeddedModelCatalog.RuntimePlatform);
            string kept = Path.Combine(platform, "other.dll");
            Directory.CreateDirectory(platform);
            File.WriteAllText(kept, "kept");
            Action<string> verify = folder => { if (!File.Exists(Path.Combine(folder, library))) throw new InvalidDataException("library missing"); };
            Func<string> install = () => RuntimeInstaller.Install(destination, entry, 1, entry.Files[0].Sha256, verify, null, CancellationToken.None);

            using (new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(Throws<InvalidDataException>(() => install(), "damaged runtime in use").Message == "library missing" && File.Exists(kept),
                    "a damaged runtime in use keeps its verification error");
            Check(install() == platform && File.Exists(Path.Combine(platform, library)), "a damaged runtime is replaced");
            string broken = Directory.GetDirectories(root, "installed.broken-*").Single();
            Check(File.ReadAllText(Path.Combine(broken, EmbeddedModelCatalog.RuntimePlatform, "other.dll")) == "kept", "the damaged folder is moved aside, not deleted");
        }

        private static void CheckGgufAndStore(string temp)
        {
            byte[] gguf = MakeGguf();
            using (var stream = new MemoryStream(gguf))
            {
                GgufHeader header = GgufHeader.Read(stream);
                Check(header.Version == 3 && header.TensorCount == 0 && header.Architecture == "parakeet"
                    && header.Name == "Synthetic Parakeet" && stream.CanRead && stream.Position == gguf.Length,
                    "GGUF metadata after a nested string array and exact stream position");
            }
            // Large multi-buffer (> 16 KB) GGUF array read from both MemoryStream and FileStream + invalid UTF-8 key check
            byte[] largeGguf;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write(0x46554747u);
                w.Write(3u);
                w.Write(42UL);
                w.Write(3UL);
                byte[] tokKey = Encoding.UTF8.GetBytes("tokenizer.ggml.tokens");
                w.Write((ulong)tokKey.Length); w.Write(tokKey);
                w.Write(9u); w.Write(8u); w.Write(4000UL);
                for (int i = 0; i < 4000; i++)
                {
                    byte[] tok = Encoding.UTF8.GetBytes("token_" + i.ToString(CultureInfo.InvariantCulture));
                    w.Write((ulong)tok.Length); w.Write(tok);
                }
                byte[] archKey = Encoding.UTF8.GetBytes("general.architecture");
                byte[] archVal = Encoding.UTF8.GetBytes("whisper");
                w.Write((ulong)archKey.Length); w.Write(archKey); w.Write(8u);
                w.Write((ulong)archVal.Length); w.Write(archVal);
                byte[] nameKey = Encoding.UTF8.GetBytes("general.name");
                byte[] nameVal = Encoding.UTF8.GetBytes("Large Buffered Test");
                w.Write((ulong)nameKey.Length); w.Write(nameKey); w.Write(8u);
                w.Write((ulong)nameVal.Length); w.Write(nameVal);
                w.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }); // trailing tensor payload
                largeGguf = ms.ToArray();
            }
            string largePath = Path.Combine(temp, "large-buffered.gguf");
            File.WriteAllBytes(largePath, largeGguf);
            using (var fs = File.OpenRead(largePath))
            {
                GgufHeader largeHdr = GgufHeader.Read(fs);
                Check(largeHdr.Architecture == "whisper" && largeHdr.Name == "Large Buffered Test"
                    && largeHdr.TensorCount == 42 && fs.Position == largeGguf.Length - 4,
                    "buffered GGUF read spans multiple 16KB buffers and preserves exact stream position");
            }
            // Invalid UTF-8 in a skipped metadata key must still throw InvalidDataException.
            byte[] badUtf8Key;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write(0x46554747u); w.Write(3u); w.Write(0UL); w.Write(1UL);
                w.Write(2UL); w.Write((byte)0xFF); w.Write((byte)0xFE);
                w.Write(4u); w.Write(0u);
                badUtf8Key = ms.ToArray();
            }
            Throws<InvalidDataException>(() => GgufHeader.Read(new MemoryStream(badUtf8Key)), "invalid UTF-8 in skipped GGUF key rejected");
            Throws<InvalidDataException>(() => GgufHeader.Read(new MemoryStream(gguf.Take(gguf.Length - 1).ToArray())), "truncated GGUF");
            byte[] invalid = (byte[])gguf.Clone();
            invalid[0] = 0;
            Throws<InvalidDataException>(() => GgufHeader.Read(new MemoryStream(invalid)), "bad GGUF magic");
            invalid[0] = gguf[0];
            invalid[4] = 1;
            Throws<InvalidDataException>(() => GgufHeader.Read(new MemoryStream(invalid)), "unsupported GGUF version");
            invalid[4] = gguf[4];
            invalid[23] = 1;
            Throws<InvalidDataException>(() => GgufHeader.Read(new MemoryStream(invalid)), "GGUF metadata count cap");
            invalid[23] = gguf[23];
            invalid[31] = 1;
            Throws<InvalidDataException>(() => GgufHeader.Read(new MemoryStream(invalid)), "GGUF string length cap");

            string source = Path.Combine(temp, "local.gguf");
            File.WriteAllBytes(source, gguf);
            var store = new ModelStore(Path.Combine(temp, "local-store"));
            long copied = 0;
            InstalledModel item = store.ImportGguf(source, false, (bytes, total) =>
            {
                Check(total == gguf.Length, "import reports total");
                copied = bytes;
            });
            Check(item.Id == "custom-" + Hash(gguf).Substring(0, 12) && item.Family == "parakeet"
                && item.DisplayName == "Synthetic Parakeet" && item.CatalogVersion == 0, "GGUF import metadata and ID");
            Check(copied == gguf.Length && store.GetDiskUsage() == gguf.Length, "GGUF copy progress and disk usage");
            Check(store.ListInstalled(true).Single().Id == item.Id, "verified GGUF is listed");
            Check(store.ImportGguf(source).Id == item.Id, "repeat import is idempotent");
            string result = Path.Combine(item.DirectoryPath, "local.gguf");
            File.WriteAllBytes(result, new byte[gguf.Length]);
            Check(store.ListInstalled().Count == 1 && store.ListInstalled(true).Count == 0, "optional hash distinguishes same-size corruption");
            Check(File.ReadAllBytes(source).SequenceEqual(gguf), "default import made an independent copy");
            File.WriteAllText(result, "short");
            Check(store.ListInstalled().Count == 0, "marker size check rejects truncated payload");
            Check(store.DeleteModel(item.Id) && !store.DeleteModel(item.Id) && File.Exists(source), "delete owned model only");

            // A model the local engine has open is refused intact (it used to lose .complete first and
            // then fail on the GGUF, leaving a model that could no longer be listed or deleted).
            InstalledModel busy = store.ImportGguf(source);
            string leftover = Path.Combine(store.Root, ".deleting-leftover");
            Directory.CreateDirectory(leftover);
            File.WriteAllBytes(Path.Combine(leftover, "old.gguf"), new byte[8]);
            using (new FileStream(Path.Combine(busy.DirectoryPath, "local.gguf"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                IOException inUse = null;
                try { store.DeleteModel(busy.Id); }
                catch (IOException error) { inUse = error; }
                Check(inUse != null && inUse.Message.Contains("in use"), "deleting an open model fails cleanly: " + (inUse == null ? "no error" : inUse.Message));
                Check(store.ListInstalled(true).Any(model => model.Id == busy.Id), "the open model stays installed and verified");
            }
            Check(store.ListInstalled().All(model => model.Id == busy.Id), "work folders are never listed");
            Check(store.DeleteModel(busy.Id) && !Directory.Exists(busy.DirectoryPath) && !Directory.Exists(leftover)
                && !Directory.EnumerateDirectories(store.Root, ".deleting-*").Any(), "delete after close succeeds and clears leftovers");

            var linkStore = new ModelStore(Path.Combine(temp, "link-store"));
            InstalledModel link = linkStore.ImportGguf(source, true);
            File.WriteAllBytes(source, new byte[gguf.Length]);
            Check(linkStore.ListInstalled(true).Count == 0, "same-volume hardlink shares source bytes");
            Check(linkStore.DeleteModel(link.Id) && File.Exists(source), "deleting hardlink leaves source");

            string folder = Path.Combine(temp, "pre-downloaded");
            Directory.CreateDirectory(folder);
            foreach (string name in new[] { "encoder.int8.onnx", "decoder.onnx", "joiner.onnx" })
                File.WriteAllBytes(Path.Combine(folder, name), Payload);
            Throws<FileNotFoundException>(() => store.ImportFolder(folder), "folder import requires its complete layout");
            string tokens = Path.Combine(folder, "tokens.txt");
            File.WriteAllText(tokens, "test token");
            Directory.CreateDirectory(Path.Combine(store.Root, ".import-leftover")); // a crashed import; gone below
            InstalledModel imported = store.ImportFolder(folder);
            Check(imported.Id.StartsWith("custom-", StringComparison.Ordinal) && imported.Runtime == "sherpa-onnx"
                && imported.Files.Count == 4 && store.ListInstalled(true).Count == 1, "known folder layout imported and listed");
            Check(store.ImportFolder(folder).Id == imported.Id, "folder import ID is stable");
            Check(!Directory.EnumerateDirectories(store.Root, ".import-*").Any(), "import staging is cleaned");
            Throws<ArgumentException>(() => store.DeleteModel("..\\pre-downloaded"), "delete rejects traversal");
            Throws<ArgumentException>(() => store.DeleteModel(folder), "delete rejects absolute paths outside root");
            Throws<ArgumentException>(() => store.DeleteModel("."), "delete rejects root itself");
            Check(File.Exists(tokens), "outside directory stayed intact");
        }

        private static void CheckDownload(string temp)
        {
            using (var server = new LocalServer((request, stream, stop) =>
            {
                Respond(stream, 200, Payload.Length, "");
                stream.Write(Payload, 0, Payload.Length);
            }))
            {
                var store = new ModelStore(Path.Combine(temp, "download"));
                var downloader = new ModelDownloader(store, 2000, true);
                var progress = new List<ModelDownloadProgress>();
                downloader.Progress += progress.Add;
                ModelEntry entry = Entry(server.Url + "model");
                InstalledModel item = downloader.Download(entry, 2);
                Check(item.CatalogVersion == 2 && item.InstalledUtc.Kind == DateTimeKind.Utc
                    && item.Files.Single().Sha256 == PayloadHash, "download marker metadata");
                Check(File.Exists(Path.Combine(item.DirectoryPath, ".complete")) && store.ListInstalled(true).Count == 1,
                    "download published only after verification");
                Check(progress.Count > 0 && progress.Last().Bytes == Payload.Length
                    && progress.Last().TotalBytes == Payload.Length && progress.Last().FileName == "model.gguf"
                    && progress.Last().BytesPerSecond >= 0, "download progress reports verified file size");
                Check(!File.Exists(Path.Combine(item.DirectoryPath, "model.gguf.partial")), "download promoted its partial");
                downloader.Download(entry, 2);
                Check(server.Requests.Count == 1, "verified final reused without network");
            }
        }

        private static void CheckInterruptedRedirect(string temp)
        {
            int redirects = 0;
            using (var server = new LocalServer((request, stream, stop) =>
            {
                if (request.Path == "/origin")
                {
                    string location = Interlocked.Increment(ref redirects) <= 2 ? "/signed-old" : "/signed-new";
                    Respond(stream, 302, 0, "Location: " + location + "\r\n");
                }
                else if (request.Path == "/signed-old" && request.Range == null)
                {
                    Respond(stream, 200, Payload.Length, "");
                    stream.Write(Payload, 0, Cut);
                }
                else if (request.Path == "/signed-old") Respond(stream, 403, 0, "");
                else ReplyWithRange(stream, request);
            }))
            {
                var store = new ModelStore(Path.Combine(temp, "redirect"));
                new ModelDownloader(store, 2000, true).Download(Entry(server.Url + "origin"), 1);
                string range = "bytes=" + Cut.ToString(CultureInfo.InvariantCulture) + "-";
                Request[] requests = server.Requests.ToArray();
                Check(requests.Length == 6 && requests[2].Path == "/origin" && requests[2].Range == range
                    && requests[3].Path == "/signed-old" && requests[3].Range == range
                    && requests[4].Path == "/origin" && requests[4].Range == range
                    && requests[5].Path == "/signed-new" && requests[5].Range == range, "resume refreshes expired redirect at original URL");
                Check(store.ListInstalled(true).Count == 1, "resumed download verified");
            }
        }

        private static void CheckIgnoredRange(string temp)
        {
            using (var server = new LocalServer((request, stream, stop) =>
            {
                Respond(stream, 200, Payload.Length, "");
                stream.Write(Payload, 0, Payload.Length);
            }))
            {
                var store = new ModelStore(Path.Combine(temp, "ignored-range"));
                string partial = PartialPath(store);
                Directory.CreateDirectory(Path.GetDirectoryName(partial));
                File.WriteAllBytes(partial, new byte[Cut]);
                new ModelDownloader(store, 2000, true).Download(Entry(server.Url + "model"), 1);
                Check(server.Requests.Single().Range != null && store.ListInstalled(true).Count == 1,
                    "200 response to Range safely replaces stale partial");
            }
        }

        private static void CheckHashMismatch(string temp)
        {
            using (var server = new LocalServer((request, stream, stop) =>
            {
                Respond(stream, 200, Payload.Length, "");
                stream.Write(Payload, 0, Payload.Length);
            }))
            {
                var store = new ModelStore(Path.Combine(temp, "bad-hash"));
                ModelEntry entry = Entry(server.Url + "model");
                entry.Files = new[] { entry.Files[0], new ModelFile
                {
                    FileName = "second.gguf", Sha256 = new String('0', 64), SizeBytes = Payload.Length, Url = server.Url + "second"
                } };
                entry.SizeBytes *= 2;
                InvalidDataException error = Throws<InvalidDataException>(() => new ModelDownloader(store, 2000, true).Download(entry, 1),
                    "hash mismatch rejected");
                string directory = Path.GetDirectoryName(PartialPath(store));
                Check(error.Message.Contains("SHA-256 mismatch") && !File.Exists(Path.Combine(directory, "second.gguf.partial"))
                    && !File.Exists(Path.Combine(directory, "second.gguf")), "mismatch removes partial and reports the cause");
                Check(File.Exists(Path.Combine(directory, "model.gguf")) && !File.Exists(Path.Combine(directory, ".complete"))
                    && store.ListInstalled().Count == 0, "multi-file install stays unpublished if a file fails");
            }
        }

        private static void CheckStall(string temp)
        {
            using (var server = new LocalServer((request, stream, stop) =>
            {
                int offset = request.Offset;
                ReplyWithRangeHeaders(stream, offset);
                if (offset == 0) stream.Write(Payload, 0, Cut);
                stop.WaitOne();
            }))
            {
                var store = new ModelStore(Path.Combine(temp, "stall"));
                IOException error = Throws<IOException>(() => new ModelDownloader(store, 300, true).Download(Entry(server.Url + "model"), 1),
                    "stalled transfer fails after retry budget");
                Check(error.Message.IndexOf("stall", StringComparison.OrdinalIgnoreCase) >= 0 && server.Requests.Count == 4,
                    "stall error and three retries");
                Check(ModelDownloader.Describe(error) == error.Message + " Check your internet connection and try again.",
                    "a lost connection says what to do");
                Check(ModelDownloader.Describe(new IOException("Not enough free space on C:.")) == "Not enough free space on C:.",
                    "a full disk does not blame the internet connection");
                Check(new FileInfo(PartialPath(store)).Length == Cut && store.ListInstalled().Count == 0
                    && store.GetDiskUsage() == Cut, "stalled transfer retains partial bytes and disk usage");
            }
        }

        private static void CheckCancellation(string temp)
        {
            using (var cancellation = new CancellationTokenSource())
            using (var server = new LocalServer((request, stream, stop) =>
            {
                if (request.Range != null) { ReplyWithRange(stream, request); return; }
                Respond(stream, 200, Payload.Length, "");
                Thread.Sleep(150);
                stream.Write(Payload, 0, Cut);
                stop.WaitOne();
            }))
            {
                var store = new ModelStore(Path.Combine(temp, "cancel"));
                var downloader = new ModelDownloader(store, 2000, true);
                downloader.Progress += progress => cancellation.Cancel();
                ModelEntry entry = Entry(server.Url + "model");
                Throws<OperationCanceledException>(() => downloader.Download(entry, 1, cancellation.Token), "cancelled transfer");
                Check(new FileInfo(PartialPath(store)).Length == Cut && store.ListInstalled().Count == 0, "cancellation retains partial");
                new ModelDownloader(store, 2000, true).Download(entry, 1);
                Check(server.Requests.Count == 2 && server.Requests.Last().Offset == Cut && store.ListInstalled(true).Count == 1,
                    "a new downloader resumes persisted bytes after cancellation");
            }
        }

        private static string PartialPath(ModelStore store)
        {
            return Path.Combine(store.Root, "test-model", "model.gguf.partial");
        }

        private static ModelEntry Entry(string url)
        {
            return new ModelEntry
            {
                Id = "test-model", DisplayName = "Test model", Family = "parakeet", Runtime = "transcribe-cpp",
                License = "MIT", LicenseUrl = "https://example.org/license", SizeBytes = Payload.Length,
                Files = new[] { new ModelFile { FileName = "model.gguf", Sha256 = PayloadHash, SizeBytes = Payload.Length, Url = url } }
            };
        }

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        private static T Throws<T>(Action action, string name) where T : Exception
        {
            try { action(); }
            catch (T error) { checks++; return error; }
            throw new Exception("Expected " + typeof(T).Name + ": " + name);
        }

        private static byte[] MakePayload()
        {
            var bytes = new byte[192 * 1024];
            new Random(42).NextBytes(bytes);
            return bytes;
        }

        private static string Hash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static byte[] MakeGguf()
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(0x46554747U);
                writer.Write(3U);
                writer.Write(0UL);
                writer.Write(4UL);
                GgufString(writer, "tokenizer.tokens");
                writer.Write(9U);
                writer.Write(9U);
                writer.Write(1UL);
                writer.Write(8U);
                writer.Write(2UL);
                GgufString(writer, "skip this");
                GgufString(writer, "skip this too");
                GgufString(writer, "test.integer");
                writer.Write(11U);
                writer.Write(123L);
                GgufString(writer, "general.architecture");
                writer.Write(8U);
                GgufString(writer, "parakeet");
                GgufString(writer, "general.name");
                writer.Write(8U);
                GgufString(writer, "Synthetic Parakeet");
                return stream.ToArray();
            }
        }

        private static void GgufString(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            writer.Write((ulong)bytes.Length);
            writer.Write(bytes);
        }

        private static void ReplyWithRange(Stream stream, Request request)
        {
            ReplyWithRangeHeaders(stream, request.Offset);
            stream.Write(Payload, request.Offset, Payload.Length - request.Offset);
        }

        private static void ReplyWithRangeHeaders(Stream stream, int offset)
        {
            if (offset == 0) Respond(stream, 200, Payload.Length, "");
            else Respond(stream, 206, Payload.Length - offset,
                String.Format(CultureInfo.InvariantCulture, "Content-Range: bytes {0}-{1}/{2}\r\n", offset, Payload.Length - 1, Payload.Length));
        }

        private static void Respond(Stream stream, int status, int length, string headers)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(String.Format(CultureInfo.InvariantCulture,
                "HTTP/1.1 {0} Test\r\nConnection: close\r\nContent-Length: {1}\r\n{2}\r\n", status, length, headers));
            stream.Write(bytes, 0, bytes.Length);
        }

        private sealed class Request
        {
            internal string Path;
            internal string Range;
            internal int Offset
            {
                get { return Range == null ? 0 : Int32.Parse(Range.Substring(6).TrimEnd('-'), CultureInfo.InvariantCulture); }
            }
        }

        private sealed class LocalServer : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly ManualResetEvent stop = new ManualResetEvent(false);
            private readonly List<Thread> clients = new List<Thread>();
            private readonly List<Request> requests = new List<Request>();
            private readonly Thread accept;
            private readonly Action<Request, Stream, WaitHandle> respond;

            internal LocalServer(Action<Request, Stream, WaitHandle> respond)
            {
                this.respond = respond;
                listener.Start();
                Url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture) + "/";
                accept = new Thread(Accept) { IsBackground = true };
                accept.Start();
            }

            internal string Url { get; private set; }
            internal IList<Request> Requests
            {
                get { lock (requests) return requests.ToArray(); }
            }

            private void Accept()
            {
                while (!stop.WaitOne(0))
                {
                    TcpClient socket;
                    try { socket = listener.AcceptTcpClient(); }
                    catch (SocketException) { if (stop.WaitOne(0)) return; throw; }
                    catch (ObjectDisposedException) { if (stop.WaitOne(0)) return; throw; }
                    var client = new Thread(() => Handle(socket)) { IsBackground = true };
                    clients.Add(client);
                    client.Start();
                }
            }

            private void Handle(TcpClient socket)
            {
                using (socket)
                {
                    socket.ReceiveTimeout = 3000;
                    socket.SendTimeout = 3000;
                    try
                    {
                        using (NetworkStream stream = socket.GetStream())
                        using (var reader = new StreamReader(stream, Encoding.ASCII))
                        {
                            string line = reader.ReadLine();
                            if (String.IsNullOrEmpty(line)) return;
                            var request = new Request { Path = line.Split(' ')[1] };
                            while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                            {
                                if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                                    request.Range = line.Substring("Range:".Length).Trim();
                            }
                            lock (requests) requests.Add(request);
                            respond(request, stream, stop);
                        }
                    }
                    catch (IOException) { /* A timed out or cancelled client can close its socket. */ }
                }
            }

            public void Dispose()
            {
                stop.Set();
                listener.Stop();
                accept.Join();
                foreach (Thread client in clients) client.Join();
                stop.Dispose();
            }
        }
    }
}
