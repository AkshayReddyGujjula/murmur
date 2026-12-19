using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Murmur.App.Models
{
    public sealed class InstalledModel
    {
        internal InstalledModel(InstallRecord record, string directory)
        {
            Id = record.id;
            DisplayName = record.displayName;
            Family = record.family;
            Kind = record.kind;
            Runtime = record.runtime;
            CatalogVersion = record.catalogVersion;
            InstalledUtc = DateTime.ParseExact(record.installedUtc, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            DirectoryPath = directory;
            Files = Array.AsReadOnly(record.files.Select(file => new ModelFile
            {
                FileName = file.fileName, Sha256 = file.sha256, SizeBytes = file.sizeBytes
            }).ToArray());
            SizeBytes = record.files.Sum(file => file.sizeBytes);
        }

        public string Id { get; private set; }
        public string DisplayName { get; private set; }
        public string Family { get; private set; }
        public string Kind { get; private set; }
        public string Runtime { get; private set; }
        public int CatalogVersion { get; private set; }
        public DateTime InstalledUtc { get; private set; }
        public string DirectoryPath { get; private set; }
        public long SizeBytes { get; private set; }
        public IList<ModelFile> Files { get; private set; }
    }

    internal sealed class InstallRecord
    {
        public string id { get; set; }
        public string displayName { get; set; }
        public string family { get; set; }
        public string kind { get; set; }
        public string runtime { get; set; }
        public int catalogVersion { get; set; }
        public string installedUtc { get; set; }
        public InstalledFile[] files { get; set; }
    }

    internal sealed class InstalledFile
    {
        public string fileName { get; set; }
        public long sizeBytes { get; set; }
        public string sha256 { get; set; }
    }

    public sealed class ModelStore
    {
        private const string MarkerName = ".complete";

        public ModelStore(string root)
        {
            Root = ModelPaths.NormalizeRoot(root);
            ModelPaths.CheckPath(Root);
        }

        public string Root { get; private set; }

        public ModelCatalog LoadCatalog() { return ModelCatalog.Load(Root); }

        internal string InstalledDiarizationPath()
        {
            InstalledModel model = ReadInstalled(ModelDirectory(DiarizationModelPin.Id), false, CancellationToken.None);
            if (model == null || model.Kind != DiarizationModelPin.Kind || model.Files.Count != 1) return null;
            ModelFile file = model.Files[0];
            return DiarizationModelPin.IsFileName(file.FileName) && file.SizeBytes == DiarizationModelPin.SizeBytes
                && file.Sha256 == DiarizationModelPin.Sha256 ? Path.Combine(model.DirectoryPath, file.FileName) : null;
        }

        public IList<InstalledModel> ListInstalled(bool verifyHashes = false, CancellationToken cancellation = default(CancellationToken))
        {
            var models = new List<InstalledModel>();
            ModelPaths.CheckPath(Root);
            if (!Directory.Exists(Root)) return models.AsReadOnly();
            foreach (string directory in Directory.EnumerateDirectories(Root))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!ModelCatalog.IsSafeId(Path.GetFileName(directory))) continue;
                InstalledModel installed = ReadInstalled(directory, verifyHashes, cancellation);
                if (installed != null) models.Add(installed);
            }
            return models.AsReadOnly();
        }

        // Renames the model folder to a .deleting-<guid> sibling first: NTFS refuses to rename a
        // folder while a file inside is open (a worker reading the GGUF during a load, or another
        // program), so an in-use model fails cleanly and stays installed. Only then is the renamed tree deleted;
        // anything left behind is ignored by listings and removed by the next delete or import.
        public bool DeleteModel(string id)
        {
            string directory = ModelDirectory(id);
            if (!Directory.Exists(directory)) return false;
            using (LockForWrite())
            {
                ModelPaths.CheckPath(directory);
                if (!Directory.Exists(directory)) return false;
                RemoveDeletionLeftovers();
                string doomed = Path.Combine(Root, DeletingPrefix + Guid.NewGuid().ToString("N"));
                ModelPaths.CheckPath(doomed);
                try { Directory.Move(directory, doomed); }
                catch (IOException) { throw ModelInUse(id); }
                catch (UnauthorizedAccessException) { throw ModelInUse(id); }
                TryDeleteTree(doomed);
                return true;
            }
        }

        private const string DeletingPrefix = ".deleting-";
        private const string ImportPrefix = ".import-";

        private static IOException ModelInUse(string id)
        {
            return new IOException("The model " + id + " is in use (being loaded, or open in another program), so it was"
                + " not deleted. Try again in a moment; if it keeps failing, quit Murmur and close programs using it.");
        }

        // Also clears imports cut short by a crash. Call only under the store lock.
        private void RemoveDeletionLeftovers()
        {
            foreach (string prefix in new[] { DeletingPrefix, ImportPrefix })
                foreach (string leftover in Directory.GetDirectories(Root, prefix + "*"))
                    TryDeleteTree(leftover);
        }

        private static void TryDeleteTree(string path)
        {
            try { DeleteTree(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Logical bytes of model payloads, including partial files. Hardlinks count at their file length.
        public long GetDiskUsage()
        {
            ModelPaths.CheckPath(Root);
            if (!Directory.Exists(Root)) return 0;
            long total = 0;
            foreach (string directory in Directory.EnumerateDirectories(Root))
            {
                if (!ModelCatalog.IsSafeId(Path.GetFileName(directory)) || IsReparsePoint(directory)) continue;
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal) || IsReparsePoint(file)) continue;
                    total = checked(total + new FileInfo(file).Length);
                }
            }
            return total;
        }

        public InstalledModel ImportGguf(string sourcePath, bool preferHardLink = false,
            Action<long, long> progress = null, CancellationToken cancellation = default(CancellationToken))
        {
            string source = Path.GetFullPath(sourcePath);
            if (!String.Equals(Path.GetExtension(source), ".gguf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Select a .gguf file to import.");
            string fileName = Path.GetFileName(source);
            ModelPaths.CheckPath(source);
            using (FileStream input = File.OpenRead(source))
            {
                GgufHeader header = GgufHeader.Read(input);
                input.Position = 0;
                string name = String.IsNullOrWhiteSpace(header.Name) ? Path.GetFileNameWithoutExtension(fileName) : header.Name;
                return Import(name, header.Architecture, "model", "transcribe-cpp", new[] { fileName },
                    stage => new[] { ImportFile(input, source, stage, fileName, preferHardLink, progress, cancellation) }, cancellation);
            }
        }

        public InstalledModel ImportFolder(string sourceDirectory, CancellationToken cancellation = default(CancellationToken))
        {
            string source = ModelPaths.NormalizeRoot(sourceDirectory);
            ModelPaths.CheckPath(source);
            string[] files = { OnnxFile(source, "encoder"), OnnxFile(source, "decoder"), OnnxFile(source, "joiner"), "tokens.txt" };
            return ImportFolderFiles(source, Path.GetFileName(source), "sherpa-onnx", "model", "sherpa-onnx", files, cancellation);
        }

        public InstalledModel ImportFolder(string sourceDirectory, ModelEntry layout,
            CancellationToken cancellation = default(CancellationToken))
        {
            if (layout == null || layout.Placeholder || layout.Files == null
                || (layout.Kind != null && layout.Kind != "model" && layout.Kind != "runtime")
                || layout.Runtime != "transcribe-cpp")
                throw new InvalidDataException("A known model or runtime file layout is required.");
            return ImportFolderFiles(sourceDirectory, layout.DisplayName, layout.Family, layout.Kind ?? "model",
                layout.Runtime, layout.Files.Select(file => file == null ? null : file.FileName).ToArray(), cancellation);
        }

        private InstalledModel ImportFolderFiles(string sourceDirectory, string displayName, string family,
            string kind, string runtime, string[] names, CancellationToken cancellation)
        {
            string source = ModelPaths.NormalizeRoot(sourceDirectory);
            return Import(displayName, family, kind, runtime, names, stage =>
            {
                long total = 0;
                foreach (string name in names)
                {
                    string path = Path.Combine(source, name);
                    ModelPaths.CheckPath(path);
                    total += CheckImportSize(new FileInfo(path).Length);
                }
                if (total > ModelCatalog.MaxEntryBytes) throw new InvalidDataException("The import exceeds the model size limit.");
                ModelPaths.RequireFreeSpace(Root, total);
                var files = new List<InstalledFile>();
                total = 0;
                foreach (string name in names)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string path = Path.Combine(source, name);
                    ModelPaths.CheckPath(path);
                    using (FileStream input = File.OpenRead(path))
                    {
                        total += CheckImportSize(input.Length);
                        if (total > ModelCatalog.MaxEntryBytes)
                            throw new InvalidDataException("The import exceeds the model size limit.");
                        files.Add(ImportFile(input, path, stage, name, false, null, cancellation));
                    }
                }
                return files.ToArray();
            }, cancellation);
        }

        private static string OnnxFile(string directory, string stem)
        {
            string quantized = stem + ".int8.onnx";
            return File.Exists(Path.Combine(directory, quantized)) ? quantized : stem + ".onnx";
        }

        private InstalledModel Import(string displayName, string family, string kind, string runtime, string[] names,
            Func<string, InstalledFile[]> copy, CancellationToken cancellation)
        {
            if (String.IsNullOrWhiteSpace(displayName) || displayName.Length > 4096 || String.IsNullOrWhiteSpace(family)
                || family.Length > 4096 || names.Length < 1 || names.Length > ModelCatalog.MaxFiles
                || names.Any(name => !ModelCatalog.IsSafeFileName(name))
                || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new InvalidDataException("Invalid model import layout.");

            cancellation.ThrowIfCancellationRequested();
            using (LockForWrite())
            {
                RemoveDeletionLeftovers();
                string stage = Path.Combine(Root, ImportPrefix + Guid.NewGuid().ToString("N"));
                ModelPaths.CheckPath(stage);
                Directory.CreateDirectory(stage);
                try
                {
                    InstalledFile[] files = copy(stage);
                    string id = "custom-" + ImportHash(files).Substring(0, 12);
                    string target = ModelDirectory(id);
                    cancellation.ThrowIfCancellationRequested();
                    if (Directory.Exists(target))
                    {
                        InstalledModel existing = ReadInstalled(target, true, cancellation);
                        if (existing != null && existing.Family == family && existing.Kind == kind && existing.Runtime == runtime
                            && SamePayload(files, existing.Files)) return existing;
                        throw new IOException("The model import ID already exists: " + id);
                    }
                    var record = new InstallRecord
                    {
                        id = id, displayName = displayName, family = family, kind = kind, runtime = runtime,
                        catalogVersion = 0, files = files
                    };
                    WriteMarker(stage, record);
                    Directory.Move(stage, target);
                    return new InstalledModel(record, target);
                }
                finally
                {
                    if (Directory.Exists(stage)) DeleteTree(stage);
                }
            }
        }

        private static bool SamePayload(InstalledFile[] files, IList<ModelFile> existing)
        {
            return files.Length == existing.Count && files.All(file => existing.Any(item =>
                (files.Length == 1 || String.Equals(item.FileName, file.fileName, StringComparison.OrdinalIgnoreCase))
                && String.Equals(item.Sha256, file.sha256, StringComparison.OrdinalIgnoreCase)));
        }

        private static string ImportHash(InstalledFile[] files)
        {
            if (files.Length == 1) return files[0].sha256;
            string manifest = String.Join("\n", files.OrderBy(file => file.fileName, StringComparer.OrdinalIgnoreCase)
                .Select(file => file.fileName.ToUpperInvariant() + ":" + file.sha256));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(manifest)))
                return ComputeHash(stream, CancellationToken.None);
        }

        private InstalledFile ImportFile(FileStream input, string source, string stage, string name, bool preferHardLink,
            Action<long, long> progress, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            long size = CheckImportSize(input.Length);
            string destination = Path.Combine(stage, name);
            ModelPaths.CheckPath(destination);
            string hash;
            if (preferHardLink && ModelPaths.TryHardLink(destination, source))
                hash = ComputeHash(input, cancellation, null, progress);
            else
            {
                ModelPaths.RequireFreeSpace(Root, size);
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    ModelPaths.BufferSize, FileOptions.SequentialScan))
                {
                    hash = ComputeHash(input, cancellation, output, progress);
                    output.Flush(true);
                }
            }
            return new InstalledFile { fileName = name, sizeBytes = size, sha256 = hash };
        }

        private static long CheckImportSize(long size)
        {
            if (size <= 0 || size > ModelCatalog.MaxFileBytes) throw new InvalidDataException("Invalid model import file size.");
            return size;
        }

        internal string ModelDirectory(string id)
        {
            if (!ModelCatalog.IsSafeId(id)) throw new ArgumentException("Invalid model ID.", "id");
            string directory = Path.Combine(Root, id);
            ModelPaths.CheckPath(directory);
            return directory;
        }

        internal FileStream LockForWrite()
        {
            ModelPaths.CheckPath(Root);
            Directory.CreateDirectory(Root);
            string path = Path.Combine(Root, ".store.lock");
            ModelPaths.CheckPath(path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException error) { throw new IOException("Could not lock the model store for changes.", error); }
        }

        internal static bool MatchesFile(string path, InstalledFile file, bool verifyHash, CancellationToken cancellation)
        {
            ModelPaths.CheckPath(path);
            if (!File.Exists(path)) return false;
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                return input.Length == file.sizeBytes && (!verifyHash
                    || String.Equals(ComputeHash(input, cancellation), file.sha256, StringComparison.OrdinalIgnoreCase));
        }

        internal static string ComputeHash(Stream input, CancellationToken cancellation,
            Stream copy = null, Action<long, long> progress = null)
        {
            using (SHA256 hash = SHA256.Create())
            {
                var buffer = new byte[ModelPaths.BufferSize];
                long length = input.Length;
                long done = 0;
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int read = input.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    if (copy != null) copy.Write(buffer, 0, read);
                    hash.TransformBlock(buffer, 0, read, buffer, 0);
                    done += read;
                    if (progress != null) progress(done, length);
                }
                hash.TransformFinalBlock(buffer, 0, 0);
                cancellation.ThrowIfCancellationRequested();
                return ToLowerHex(hash.Hash);
            }
        }

        private static string ToLowerHex(byte[] bytes)
        {
            const string digits = "0123456789abcdef";
            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = digits[b >> 4];
                chars[i * 2 + 1] = digits[b & 0xF];
            }
            return new string(chars);
        }

        private static InstalledModel ReadInstalled(string directory, bool verifyHashes, CancellationToken cancellation)
        {
            string path = Path.Combine(directory, MarkerName);
            try
            {
                ModelPaths.CheckLeaf(directory);
                ModelPaths.CheckLeaf(path);
                if (!File.Exists(path)) return null;
                InstallRecord record = ModelCatalog.Deserialize<InstallRecord>(ModelCatalog.ReadJson(path));
                if (!ValidRecord(record, Path.GetFileName(directory))) return null;
                foreach (InstalledFile file in record.files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string filePath = Path.Combine(directory, file.fileName);
                    ModelPaths.CheckLeaf(filePath);
                    if (!File.Exists(filePath)) return null;
                    using (var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (input.Length != file.sizeBytes || (verifyHashes
                            && !String.Equals(ComputeHash(input, cancellation), file.sha256, StringComparison.OrdinalIgnoreCase)))
                            return null;
                    }
                }
                return new InstalledModel(record, directory);
            }
            catch (InvalidDataException) { return null; }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (DecoderFallbackException) { return null; }
        }

        private static bool ValidRecord(InstallRecord record, string id)
        {
            DateTime timestamp;
            if (record == null || !String.Equals(record.id, id, StringComparison.OrdinalIgnoreCase)
                || String.IsNullOrWhiteSpace(record.displayName) || String.IsNullOrWhiteSpace(record.family)
                || (record.kind != "model" && record.kind != "runtime" && record.kind != DiarizationModelPin.Kind
                    && record.kind != VadModelPin.Kind)
                || (record.runtime != "transcribe-cpp" && record.runtime != "sherpa-onnx")
                || record.catalogVersion < 0 || (record.catalogVersion == 0) != id.StartsWith("custom-", StringComparison.Ordinal)
                || !DateTime.TryParseExact(record.installedUtc, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp)
                || timestamp.Kind != DateTimeKind.Utc || record.files == null || record.files.Length < 1
                || record.files.Length > ModelCatalog.MaxFiles) return false;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (InstalledFile file in record.files)
            {
                if (file == null || !ModelCatalog.IsSafeFileName(file.fileName) || !names.Add(file.fileName)
                    || !ModelCatalog.IsHash(file.sha256) || file.sizeBytes <= 0 || file.sizeBytes > ModelCatalog.MaxFileBytes)
                    return false;
                total += file.sizeBytes;
            }
            return total <= ModelCatalog.MaxEntryBytes;
        }

        internal static void RemoveMarker(string directory)
        {
            string path = Path.Combine(directory, MarkerName);
            ModelPaths.CheckPath(path);
            File.Delete(path);
        }

        internal static void WriteMarker(string directory, InstallRecord record)
        {
            record.installedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            string destination = Path.Combine(directory, MarkerName);
            string stage = Path.Combine(directory, ".complete-" + Guid.NewGuid().ToString("N"));
            byte[] json = Encoding.UTF8.GetBytes(ModelCatalog.Serializer().Serialize(record));
            ModelPaths.CheckPath(stage);
            try
            {
                using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write))
                {
                    stream.Write(json, 0, json.Length);
                    stream.Flush(true);
                }
                Publish(stage, destination);
            }
            finally { if (File.Exists(stage)) File.Delete(stage); }
        }

        internal static void Publish(string stage, string destination)
        {
            ModelPaths.CheckPath(stage);
            ModelPaths.CheckPath(destination);
            ReplaceWithRetry(stage, destination);
        }

        // Antivirus scans briefly lock files that were just written (ERROR_UNABLE_TO_REMOVE_REPLACED,
        // sharing violations, access denied), so the swap gets ten attempts over about 800 ms.
        private static void ReplaceWithRetry(string temp, string dest)
        {
            int[] delaysMs = { 20, 30, 50, 75, 100, 100, 125, 150, 150 };
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Checked every time: the destination can appear or vanish between attempts.
                    if (File.Exists(dest)) File.Replace(temp, dest, null);
                    else File.Move(temp, dest);
                    return;
                }
                catch (IOException) { if (attempt >= delaysMs.Length) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= delaysMs.Length) throw; }
                System.Threading.Thread.Sleep(delaysMs[attempt]);
            }
        }

        private static bool IsReparsePoint(string path)
        {
            return (ModelPaths.Attributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
        }

        private static void DeleteTree(string path)
        {
            var directories = new List<string>();
            var files = new List<string>();
            ScanForDeletion(path, directories, files);
            foreach (string file in files)
            {
                ModelPaths.CheckPath(file);
                File.Delete(file);
            }
            for (int index = directories.Count - 1; index >= 0; index--)
            {
                ModelPaths.CheckPath(directories[index]);
                Directory.Delete(directories[index], false);
            }
        }

        private static void ScanForDeletion(string path, List<string> directories, List<string> files)
        {
            ModelPaths.CheckPath(path);
            directories.Add(path);
            foreach (string child in Directory.EnumerateFileSystemEntries(path))
            {
                ModelPaths.CheckPath(child);
                if ((File.GetAttributes(child) & FileAttributes.Directory) != 0) ScanForDeletion(child, directories, files);
                else files.Add(child);
            }
        }
    }
}
