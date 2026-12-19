using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;

namespace Murmur.App.Models
{
    public sealed class ModelDownloadProgress
    {
        internal ModelDownloadProgress(string modelId, string fileName, long bytes, long totalBytes, double bytesPerSecond)
        {
            ModelId = modelId;
            FileName = fileName;
            Bytes = bytes;
            TotalBytes = totalBytes;
            BytesPerSecond = bytesPerSecond;
        }

        public string ModelId { get; private set; }
        public string FileName { get; private set; }
        public long Bytes { get; private set; }
        public long TotalBytes { get; private set; }
        public double BytesPerSecond { get; private set; }
    }

    public sealed class ModelDownloader
    {
        private const int Retries = 3;
        private const int MaxRedirects = 10;
        private const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;
        private static readonly Regex ContentRange = new Regex(@"\Abytes ([0-9]+)-([0-9]+)/([0-9]+)\z", RegexOptions.CultureInvariant);
        private readonly ModelStore store;
        private readonly int stallTimeoutMs;
        private readonly bool allowLoopbackHttpForTests;

        public ModelDownloader(ModelStore store) : this(store, 60000, false) { }

        internal ModelDownloader(ModelStore store, int stallTimeoutMs, bool allowLoopbackHttpForTests)
        {
            if (store == null) throw new ArgumentNullException("store");
            if (stallTimeoutMs <= 0) throw new ArgumentOutOfRangeException("stallTimeoutMs");
            this.store = store;
            this.stallTimeoutMs = stallTimeoutMs;
            this.allowLoopbackHttpForTests = allowLoopbackHttpForTests;
        }

        // Called synchronously on the downloader's thread. Subscribers should return promptly.
        public event Action<ModelDownloadProgress> Progress;

        internal void CheckSpace(ModelEntry entry, long otherBytes)
        {
            ModelPaths.CheckPath(store.Root);
            Directory.CreateDirectory(store.Root);
            string directory = store.ModelDirectory(entry.Id);
            long remaining = 0;
            foreach (ModelFile file in entry.Files)
            {
                string final = Path.Combine(directory, file.FileName);
                string partial = final + ".partial";
                ModelPaths.CheckLeaf(final);
                ModelPaths.CheckLeaf(partial);
                if (File.Exists(final) && new FileInfo(final).Length == file.SizeBytes) continue;
                long existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                remaining += file.SizeBytes - (existing <= file.SizeBytes ? existing : 0);
            }
            ModelPaths.RequireFreeSpace(store.Root, remaining + otherBytes, remaining > 0 ? entry.SizeBytes : 0);
        }

        public InstalledModel Download(ModelEntry entry, int catalogVersion, CancellationToken cancellation = default(CancellationToken))
        {
            if (catalogVersion < 1) throw new ArgumentOutOfRangeException("catalogVersion");
            ModelCatalog.ValidateEntry(entry, allowLoopbackHttpForTests);
            if (entry.Placeholder) throw new InvalidOperationException("The placeholder model is unavailable for download.");

            var installedFiles = new InstalledFile[entry.Files.Length];
            var urls = new Uri[entry.Files.Length];
            long totalPlanned = 0;
            for (int i = 0; i < entry.Files.Length; i++)
            {
                ModelFile f = entry.Files[i];
                installedFiles[i] = new InstalledFile
                {
                    fileName = f.FileName, sizeBytes = f.SizeBytes, sha256 = f.Sha256.ToLowerInvariant()
                };
                urls[i] = ModelCatalog.DownloadUri(f.Url, allowLoopbackHttpForTests);
                totalPlanned += f.SizeBytes;
            }
            var record = new InstallRecord
            {
                id = entry.Id, displayName = entry.DisplayName, family = entry.Family, kind = entry.Kind ?? "model",
                runtime = entry.Runtime, catalogVersion = catalogVersion, files = installedFiles
            };
            cancellation.ThrowIfCancellationRequested();
            using (store.LockForWrite())
            {
                string directory = store.ModelDirectory(record.id);
                if (entry.Kind == DiarizationModelPin.Kind || entry.Kind == VadModelPin.Kind)
                {
                    Directory.CreateDirectory(store.Root);
                    RuntimeInstaller.CreatePrivateDirectory(directory,
                        entry.Kind == DiarizationModelPin.Kind ? "speaker labeling model folder" : "voice activity model folder");
                }
                else Directory.CreateDirectory(directory);
                var needed = new bool[record.files.Length];
                bool needsTransfer = false;
                long remaining = 0;
                for (int index = 0; index < record.files.Length; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    InstalledFile file = record.files[index];
                    string destination = Path.Combine(directory, file.fileName);
                    if (ModelStore.MatchesFile(destination, file, true, cancellation)) continue;
                    needed[index] = true;
                    needsTransfer = true;
                    string partial = destination + ".partial";
                    ModelPaths.CheckPath(partial);
                    long existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                    remaining += file.sizeBytes - (existing <= file.sizeBytes ? existing : 0);
                }

                ModelPaths.RequireFreeSpace(store.Root, remaining, needsTransfer ? totalPlanned : 0);
                if (needsTransfer) ModelStore.RemoveMarker(directory);
                for (int index = 0; index < record.files.Length; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (needed[index]) DownloadFile(directory, record, record.files[index], urls[index], cancellation);
                }
                cancellation.ThrowIfCancellationRequested();
                ModelStore.WriteMarker(directory, record);
                return new InstalledModel(record, directory);
            }
        }

        private void DownloadFile(string directory, InstallRecord record, InstalledFile file, Uri original, CancellationToken cancellation)
        {
            string destination = Path.Combine(directory, file.fileName);
            string partial = destination + ".partial";
            ModelPaths.CheckPath(partial);
            bool verified;
            var progress = new ProgressMeter(this, record.id, file);
            using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                ModelPaths.BufferSize, FileOptions.SequentialScan))
            {
                ModelPaths.RequireSingleLink(output.SafeFileHandle);
                if (output.Length > file.sizeBytes) output.SetLength(0);
                output.Position = output.Length;
                progress.Begin(output.Position);
                var buffer = new byte[ModelPaths.BufferSize];
                for (int attempt = 0; output.Length < file.sizeBytes; attempt++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try { Transfer(original, output, file.sizeBytes, buffer, progress, cancellation); }
                    catch (RetryableDownloadException error)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (attempt == Retries)
                            throw new IOException("Download failed for " + file.fileName + ": " + error.Message, error);
                        if (cancellation.WaitHandle.WaitOne(250 << attempt)) cancellation.ThrowIfCancellationRequested();
                    }
                }
                output.Flush(true);
                output.Position = 0;
                verified = String.Equals(ModelStore.ComputeHash(output, cancellation), file.sha256, StringComparison.OrdinalIgnoreCase);
            }
            if (!verified)
            {
                ModelPaths.CheckPath(partial);
                File.Delete(partial);
                throw new InvalidDataException("SHA-256 mismatch for " + file.fileName + ". The partial download was removed.");
            }
            cancellation.ThrowIfCancellationRequested();
            ModelStore.Publish(partial, destination);
            progress.Report(file.sizeBytes, true);
        }

        private void Transfer(Uri original, FileStream output, long size, byte[] buffer, ProgressMeter progress,
            CancellationToken cancellation)
        {
            Uri url = original;
            long offset = output.Length;
            for (int redirect = 0; redirect <= MaxRedirects; redirect++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (url.Scheme == Uri.UriSchemeHttps) EnableModernTls();
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.AllowAutoRedirect = false;
                request.Timeout = stallTimeoutMs;
                request.ReadWriteTimeout = stallTimeoutMs;
                request.AutomaticDecompression = DecompressionMethods.None;
                request.Headers[HttpRequestHeader.AcceptEncoding] = "identity";
                if (allowLoopbackHttpForTests && url.IsLoopback) request.Proxy = null;
                if (offset > 0) request.AddRange(offset);

                using (cancellation.Register(request.Abort))
                using (HttpWebResponse response = GetResponse(request, redirect > 0, cancellation))
                {
                    if (IsRedirect(response.StatusCode))
                    {
                        Uri next;
                        if (redirect == MaxRedirects || !Uri.TryCreate(url, response.Headers[HttpResponseHeader.Location], out next))
                            throw new InvalidDataException("The model server returned an invalid redirect or too many redirects.");
                        url = ModelCatalog.DownloadUri(next.AbsoluteUri, allowLoopbackHttpForTests);
                        continue;
                    }
                    CopyResponse(response, output, size, offset, buffer, progress, cancellation);
                    return;
                }
            }
        }

        private static void EnableModernTls()
        {
            // ServicePointManager applies to the process. Keep TLS 1.3 available on supporting Windows versions.
            const SecurityProtocolType modern = SecurityProtocolType.Tls12 | Tls13;
            if (ServicePointManager.SecurityProtocol == modern) return;
            try { ServicePointManager.SecurityProtocol = modern; }
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
        }

        private static HttpWebResponse GetResponse(HttpWebRequest request, bool redirected, CancellationToken cancellation)
        {
            try { return (HttpWebResponse)request.GetResponse(); }
            catch (WebException error)
            {
                using (var response = error.Response as HttpWebResponse)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (response == null)
                    {
                        if (error.Status == WebExceptionStatus.TrustFailure || error.Status == WebExceptionStatus.SecureChannelFailure)
                            throw new IOException("Could not establish a trusted HTTPS connection to the model server.", error);
                        string message = error.Status == WebExceptionStatus.Timeout
                            ? "Timed out waiting for the model server." : "Could not read from the model server.";
                        throw new RetryableDownloadException(message, error);
                    }
                    int status = (int)response.StatusCode;
                    string failure = "The model server returned HTTP " + status.ToString(CultureInfo.InvariantCulture) + ".";
                    if ((redirected && status == 403) || status == 408 || status == 429 || status >= 500)
                        throw new RetryableDownloadException(failure, error);
                    throw new IOException(failure, error);
                }
            }
        }

        private static bool IsRedirect(HttpStatusCode status)
        {
            return status == HttpStatusCode.MovedPermanently || status == HttpStatusCode.Found
                || status == HttpStatusCode.SeeOther || status == HttpStatusCode.TemporaryRedirect || (int)status == 308;
        }

        private void CopyResponse(HttpWebResponse response, FileStream output, long size, long offset, byte[] buffer,
            ProgressMeter progress, CancellationToken cancellation)
        {
            long end = size;
            if (response.StatusCode == HttpStatusCode.PartialContent)
                end = RangeEnd(response.Headers[HttpResponseHeader.ContentRange], offset, size);
            else if (response.StatusCode == HttpStatusCode.OK)
                offset = 0;
            else throw new InvalidDataException("Unexpected HTTP response for the model file.");

            if (!String.IsNullOrEmpty(response.ContentEncoding)
                && !String.Equals(response.ContentEncoding, "identity", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The model server returned an unexpected content encoding.");
            if (response.ContentLength >= 0 && response.ContentLength != end - offset)
                throw new InvalidDataException("The server's model file size does not match the catalog.");
            if (output.Position != offset)
            {
                ModelPaths.RequireFreeSpace(store.Root, size - output.Length);
                output.SetLength(offset);
                output.Position = offset;
                progress.Begin(offset);
            }

            using (Stream input = response.GetResponseStream())
            {
                while (output.Position < end)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int read = Read(input, buffer, (int)Math.Min(buffer.Length, end - output.Position), cancellation);
                    if (read == 0) throw new RetryableDownloadException("The model connection closed before the file was complete.");
                    output.Write(buffer, 0, read);
                    progress.Report(output.Position, false);
                }
            }
            if (end < size) throw new RetryableDownloadException("The server returned only part of the requested range.");
        }

        private int Read(Stream input, byte[] buffer, int count, CancellationToken cancellation)
        {
            long startTicks = Stopwatch.GetTimestamp();
            try { return input.Read(buffer, 0, count); }
            catch (IOException error)
            {
                cancellation.ThrowIfCancellationRequested();
                var networkError = error.InnerException as WebException;
                long elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * 1000L / Stopwatch.Frequency;
                if (elapsedMs >= stallTimeoutMs || (networkError != null && networkError.Status == WebExceptionStatus.Timeout))
                    throw new RetryableDownloadException("The model download stalled.", error);
                throw new RetryableDownloadException("The model connection closed while reading the file.", error);
            }
            catch (WebException error)
            {
                cancellation.ThrowIfCancellationRequested();
                string message = error.Status == WebExceptionStatus.Timeout
                    ? "The model download stalled." : "The model connection closed while reading the file.";
                throw new RetryableDownloadException(message, error);
            }
        }

        private static long RangeEnd(string header, long offset, long size)
        {
            Match match = ContentRange.Match(header ?? "");
            long start, end, total;
            if (!match.Success || !ParseRangeNumber(match.Groups[1].Value, out start)
                || !ParseRangeNumber(match.Groups[2].Value, out end)
                || !ParseRangeNumber(match.Groups[3].Value, out total)
                || offset != start || end < start || end >= total || size != total)
                throw new InvalidDataException("The model server returned an invalid Content-Range.");
            return end + 1;
        }

        private static bool ParseRangeNumber(string value, out long number)
        {
            return Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        // The message for the user. A lost or missing connection also says what to do; a full disk,
        // a server error reply or a damaged file has another cause.
        internal static string Describe(Exception error)
        {
            bool connection = false;
            for (Exception cause = error; cause != null; cause = cause.InnerException)
            {
                var web = cause as WebException;
                if (web != null && web.Status == WebExceptionStatus.ProtocolError) return error.Message;
                connection |= web != null || cause is RetryableDownloadException;
            }
            return connection ? error.Message + " Check your internet connection and try again." : error.Message;
        }

        private sealed class RetryableDownloadException : IOException
        {
            internal RetryableDownloadException(string message, Exception inner = null) : base(message, inner) { }
        }

        private sealed class ProgressMeter
        {
            private readonly ModelDownloader owner;
            private readonly string id;
            private readonly InstalledFile file;
            private readonly Stopwatch time = Stopwatch.StartNew();
            private long previousTime;
            private long previousBytes;
            private double speed;

            internal ProgressMeter(ModelDownloader owner, string id, InstalledFile file)
            {
                this.owner = owner;
                this.id = id;
                this.file = file;
            }

            internal void Begin(long bytes)
            {
                previousBytes = bytes;
                previousTime = time.ElapsedMilliseconds;
            }

            internal void Report(long bytes, bool complete)
            {
                long now = time.ElapsedMilliseconds;
                long elapsed = now - previousTime;
                if (!complete && elapsed < 100) return;
                if (elapsed > 0)
                {
                    double weight = Math.Exp(-elapsed / 1500.0);
                    double sample = Math.Max(0, bytes - previousBytes) * 1000.0 / elapsed;
                    speed = speed * weight + sample * (1 - weight);
                }
                previousTime = now;
                previousBytes = bytes;
                var handler = owner.Progress;
                if (handler != null) handler(new ModelDownloadProgress(id, file.fileName, bytes, file.sizeBytes, speed));
            }
        }
    }
}
