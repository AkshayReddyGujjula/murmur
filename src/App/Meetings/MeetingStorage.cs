using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Murmur.App.Meetings
{
    public static class MeetingPaths
    {
        public const string DefaultFolderName = "Murmur Meetings";
        public const string MicWavName = "mic.wav";
        public const string SystemWavName = "system.wav";
        public const string ManifestName = "manifest.json";
        public const string TranscriptJsonlName = "transcript.jsonl";
        public const string MarkdownName = "meeting.md";
        public const string SrtName = "transcript.srt";
        public const string VttName = "transcript.vtt";
        public const string PendingQueueName = "pending-chunks.jsonl";

        public static string DefaultDirectory()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(docs))
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(profile))
                {
                    docs = Path.Combine(profile, "Documents");
                }
            }
            if (string.IsNullOrWhiteSpace(docs))
            {
                docs = Environment.CurrentDirectory;
            }
            return Path.Combine(docs, DefaultFolderName);
        }

        public static string ResolveDirectory(string configured)
        {
            if (string.IsNullOrWhiteSpace(configured)) return DefaultDirectory();
            string trimmed = configured.Trim();
            if (trimmed.IndexOf('\n') >= 0 || trimmed.IndexOf('\r') >= 0) return DefaultDirectory();
            try
            {
                string root = Path.IsPathRooted(trimmed) ? Path.GetPathRoot(trimmed) : "";
                if (root.Length > 1 && (root.EndsWith("\\") || root.StartsWith("\\\\"))) return trimmed;
            }
            catch (ArgumentException) { }
            return DefaultDirectory();
        }

        public static string AllocateMeetingFolder(string rootDir, DateTime localStart)
        {
            if (string.IsNullOrWhiteSpace(rootDir)) throw new ArgumentException("Root directory is required.", "rootDir");
            Directory.CreateDirectory(rootDir);
            string baseName = localStart.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
            string candidate = Path.Combine(rootDir, baseName);
            if (!Directory.Exists(candidate))
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
            for (int i = 2; i < 1000; i++)
            {
                string alt = Path.Combine(rootDir, baseName + " (" + i.ToString(CultureInfo.InvariantCulture) + ")");
                if (!Directory.Exists(alt))
                {
                    Directory.CreateDirectory(alt);
                    return alt;
                }
            }
            string unique = Path.Combine(rootDir, baseName + " " + Guid.NewGuid().ToString("N").Substring(0, 6));
            Directory.CreateDirectory(unique);
            return unique;
        }

        public static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // Crash-safe 16 kHz mono 16-bit PCM WAV writer. Rewrites the 44-byte RIFF/data header every
    // 30 s (configurable) with current sizes and supports reading samples back by offset via a
    // separate FileShare.ReadWrite stream without duplicating audio in RAM.
    public sealed class CrashSafeWavWriter : IDisposable
    {
        public const int SampleRate = 16000;
        public const int Channels = 1;
        public const int BitsPerSample = 16;
        public const int BytesPerSample = 2;
        public const int HeaderBytes = 44;
        public const int DefaultHeaderRewriteMs = 30000;

        private readonly object gate = new object();
        private readonly string filePath;
        private readonly int rewriteIntervalMs;
        private readonly Stopwatch rewriteClock = Stopwatch.StartNew();
        private FileStream stream;
        private byte[] writeBuffer = new byte[8192];
        private long dataBytes;
        private int headerRewriteCount;
        private bool disposed;

        public CrashSafeWavWriter(string path)
            : this(path, DefaultHeaderRewriteMs)
        {
        }

        public CrashSafeWavWriter(string path, int headerRewriteIntervalMs)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", "path");
            filePath = path;
            rewriteIntervalMs = headerRewriteIntervalMs > 0 ? headerRewriteIntervalMs : DefaultHeaderRewriteMs;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 16384);
            WriteHeaderLocked(0, true);
        }

        public string FilePath { get { return filePath; } }

        public long SamplesWritten
        {
            get { lock (gate) { return dataBytes / BytesPerSample; } }
        }

        public int HeaderRewriteCount
        {
            get { lock (gate) { return headerRewriteCount; } }
        }

        public void Write(short[] samples, int offset, int count)
        {
            if (samples == null || count <= 0) return;
            if (offset < 0 || offset + count > samples.Length) throw new ArgumentOutOfRangeException("count");

            lock (gate)
            {
                if (disposed || stream == null) return;
                int neededBytes = count * BytesPerSample;
                if (writeBuffer.Length < neededBytes)
                {
                    writeBuffer = new byte[neededBytes];
                }
                for (int i = 0, b = 0; i < count; i++, b += 2)
                {
                    short s = samples[offset + i];
                    writeBuffer[b] = (byte)(s & 0xFF);
                    writeBuffer[b + 1] = (byte)((s >> 8) & 0xFF);
                }
                stream.Write(writeBuffer, 0, neededBytes);
                dataBytes += neededBytes;

                if (rewriteClock.ElapsedMilliseconds >= rewriteIntervalMs)
                {
                    WriteHeaderLocked(dataBytes, true);
                    headerRewriteCount++;
                    rewriteClock.Restart();
                }
            }
        }

        // Flushes buffered PCM data so an asynchronous reader can read up to SamplesWritten.
        public void FlushData()
        {
            lock (gate)
            {
                if (disposed || stream == null) return;
                stream.Flush(false);
            }
        }

        public void RewriteHeaderNow(bool flushToDisk)
        {
            lock (gate)
            {
                if (disposed || stream == null) return;
                WriteHeaderLocked(dataBytes, flushToDisk);
                headerRewriteCount++;
                rewriteClock.Restart();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (stream != null)
                {
                    try { WriteHeaderLocked(dataBytes, true); }
                    catch (Exception) { }
                    try { stream.Dispose(); }
                    catch (Exception) { }
                    stream = null;
                }
            }
        }

        private void WriteHeaderLocked(long currentDataBytes, bool flushToDisk)
        {
            long pos = stream.Position;
            byte[] header = BuildHeader(currentDataBytes);
            stream.Position = 0;
            stream.Write(header, 0, HeaderBytes);
            stream.Position = pos < HeaderBytes ? HeaderBytes : pos;
            stream.Flush(flushToDisk);
        }

        public static byte[] BuildHeader(long dataByteCount)
        {
            if (dataByteCount < 0) dataByteCount = 0;
            uint clampedData = dataByteCount > (long)(uint.MaxValue - 36u)
                ? (uint.MaxValue - 36u)
                : (uint)dataByteCount;
            uint riffSize = 36u + clampedData;
            byte[] h = new byte[HeaderBytes];
            // "RIFF"
            h[0] = (byte)'R'; h[1] = (byte)'I'; h[2] = (byte)'F'; h[3] = (byte)'F';
            WriteUInt32(h, 4, riffSize);
            // "WAVE"
            h[8] = (byte)'W'; h[9] = (byte)'A'; h[10] = (byte)'V'; h[11] = (byte)'E';
            // "fmt "
            h[12] = (byte)'f'; h[13] = (byte)'m'; h[14] = (byte)'t'; h[15] = (byte)' ';
            WriteUInt32(h, 16, 16u);                                  // PCM fmt chunk size
            WriteUInt16(h, 20, 1);                                    // PCM format tag
            WriteUInt16(h, 22, (ushort)Channels);
            WriteUInt32(h, 24, (uint)SampleRate);
            WriteUInt32(h, 28, (uint)(SampleRate * Channels * BytesPerSample));
            WriteUInt16(h, 32, (ushort)(Channels * BytesPerSample));  // block align
            WriteUInt16(h, 34, (ushort)BitsPerSample);
            // "data"
            h[36] = (byte)'d'; h[37] = (byte)'a'; h[38] = (byte)'t'; h[39] = (byte)'a';
            WriteUInt32(h, 40, clampedData);
            return h;
        }

        // Repairs a truncated or stale WAV header from actual file length. Returns total valid samples.
        public static long RepairHeader(string wavPath)
        {
            if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath)) return 0;
            using (FileStream fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                if (fs.Length < HeaderBytes)
                {
                    byte[] empty = BuildHeader(0);
                    fs.Position = 0;
                    fs.Write(empty, 0, HeaderBytes);
                    fs.SetLength(HeaderBytes);
                    fs.Flush(true);
                    return 0;
                }
                long rawData = fs.Length - HeaderBytes;
                long alignedData = rawData & ~1L;
                if (alignedData != rawData)
                {
                    fs.SetLength(HeaderBytes + alignedData);
                }
                byte[] header = BuildHeader(alignedData);
                fs.Position = 0;
                fs.Write(header, 0, HeaderBytes);
                fs.Flush(true);
                return alignedData / BytesPerSample;
            }
        }

        public static long GetSampleCountFromFile(string wavPath)
        {
            if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath)) return 0;
            long len = new FileInfo(wavPath).Length;
            if (len <= HeaderBytes) return 0;
            return ((len - HeaderBytes) & ~1L) / BytesPerSample;
        }

        public static float[] ReadSamplesAsFloat(string wavPath, long startSample, int sampleCount)
        {
            short[] pcm = ReadSamplesAsInt16(wavPath, startSample, sampleCount);
            float[] result = new float[pcm.Length];
            for (int i = 0; i < pcm.Length; i++)
            {
                result[i] = pcm[i] / 32768f;
            }
            return result;
        }

        public static short[] ReadSamplesAsInt16(string wavPath, long startSample, int sampleCount)
        {
            if (string.IsNullOrEmpty(wavPath) || sampleCount <= 0 || !File.Exists(wavPath)) return new short[0];
            if (startSample < 0) startSample = 0;
            using (FileStream fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long byteOffset = HeaderBytes + startSample * BytesPerSample;
                if (byteOffset >= fs.Length) return new short[0];
                long availableBytes = (fs.Length - byteOffset) & ~1L;
                int bytesToRead = (int)Math.Min(availableBytes, (long)sampleCount * BytesPerSample);
                if (bytesToRead <= 0) return new short[0];
                fs.Position = byteOffset;
                byte[] raw = new byte[bytesToRead];
                int readTotal = 0;
                while (readTotal < bytesToRead)
                {
                    int r = fs.Read(raw, readTotal, bytesToRead - readTotal);
                    if (r <= 0) break;
                    readTotal += r;
                }
                int actualSamples = (readTotal & ~1) / BytesPerSample;
                short[] samples = new short[actualSamples];
                for (int i = 0, b = 0; i < actualSamples; i++, b += 2)
                {
                    samples[i] = (short)(raw[b] | (raw[b + 1] << 8));
                }
                return samples;
            }
        }

        private static void WriteUInt16(byte[] buf, int offset, ushort value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteUInt32(byte[] buf, int offset, uint value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }
    }

    public sealed class MeetingGap
    {
        public string Track = "";
        public long StartMs;
        public long EndMs;
        public string Reason = "";
    }

    public sealed class MeetingManifest
    {
        public const int CurrentVersion = 1;
        public const string StatusRecording = "recording";
        public const string StatusFinished = "finished";
        public const string StatusInterrupted = "interrupted";

        public int Version = CurrentVersion;
        public string Id = "";
        public string Title = "";
        public DateTime StartUtc;
        public DateTime? EndUtc;
        public long DurationMs;
        public string Status = StatusRecording;
        public string MicDevice = "";
        public string SystemDevice = "";
        public List<MeetingGap> Gaps = new List<MeetingGap>();
        public string Model = "";
        public int RetentionDays = 7;
        public bool AudioDeleted;

        public void Save(string path)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.AppendLine("{");
            sb.Append("  \"version\": ").Append(Version.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append("  \"id\": ").Append(JsonUtil.Quote(Id ?? "")).AppendLine(",");
            sb.Append("  \"title\": ").Append(JsonUtil.Quote(Title ?? "")).AppendLine(",");
            sb.Append("  \"start_utc\": ").Append(JsonUtil.Quote(StartUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture))).AppendLine(",");
            sb.Append("  \"end_utc\": ").Append(EndUtc.HasValue ? JsonUtil.Quote(EndUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture)) : "null").AppendLine(",");
            sb.Append("  \"duration_ms\": ").Append(DurationMs.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append("  \"status\": ").Append(JsonUtil.Quote(Status ?? StatusRecording)).AppendLine(",");
            sb.Append("  \"devices\": {");
            sb.Append("\"mic\": ").Append(JsonUtil.Quote(MicDevice ?? "")).Append(", ");
            sb.Append("\"system\": ").Append(JsonUtil.Quote(SystemDevice ?? "")).AppendLine("},");
            sb.Append("  \"gaps\": [");
            List<MeetingGap> gapList = Gaps ?? new List<MeetingGap>();
            for (int i = 0; i < gapList.Count; i++)
            {
                MeetingGap g = gapList[i];
                if (i == 0) sb.AppendLine();
                else sb.AppendLine(",");
                sb.Append("    {\"track\": ").Append(JsonUtil.Quote(g.Track ?? ""))
                  .Append(", \"start_ms\": ").Append(g.StartMs.ToString(CultureInfo.InvariantCulture))
                  .Append(", \"end_ms\": ").Append(g.EndMs.ToString(CultureInfo.InvariantCulture))
                  .Append(", \"reason\": ").Append(JsonUtil.Quote(g.Reason ?? ""))
                  .Append("}");
            }
            if (gapList.Count > 0) sb.AppendLine().Append("  ");
            sb.AppendLine("],");
            sb.Append("  \"model\": ").Append(JsonUtil.Quote(Model ?? "")).AppendLine(",");
            sb.Append("  \"retention_days\": ").Append(RetentionDays.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append("  \"audio_deleted\": ").Append(AudioDeleted ? "true" : "false").AppendLine();
            sb.AppendLine("}");

            JsonUtil.WriteAtomicUtf8(path, sb.ToString());
        }

        public static MeetingManifest Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                string raw;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(fs, Encoding.UTF8))
                {
                    raw = reader.ReadToEnd();
                }
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(raw);
                if (root == null) return null;

                MeetingManifest m = new MeetingManifest();
                m.Version = JsonUtil.GetInt(root, "version", CurrentVersion);
                m.Id = JsonUtil.GetString(root, "id", "");
                m.Title = JsonUtil.GetString(root, "title", "");
                DateTime start;
                if (JsonUtil.TryGetUtc(root, "start_utc", out start)) m.StartUtc = start;
                DateTime end;
                if (JsonUtil.TryGetUtc(root, "end_utc", out end)) m.EndUtc = end;
                m.DurationMs = JsonUtil.GetLong(root, "duration_ms", 0);
                m.Status = JsonUtil.GetString(root, "status", StatusRecording);
                object devicesObj;
                if (root.TryGetValue("devices", out devicesObj) && devicesObj is Dictionary<string, object>)
                {
                    Dictionary<string, object> devs = (Dictionary<string, object>)devicesObj;
                    m.MicDevice = JsonUtil.GetString(devs, "mic", "");
                    m.SystemDevice = JsonUtil.GetString(devs, "system", "");
                }
                object gapsObj;
                if (root.TryGetValue("gaps", out gapsObj) && gapsObj is System.Collections.IEnumerable)
                {
                    foreach (object item in (System.Collections.IEnumerable)gapsObj)
                    {
                        Dictionary<string, object> gd = item as Dictionary<string, object>;
                        if (gd == null) continue;
                        MeetingGap gap = new MeetingGap();
                        gap.Track = JsonUtil.GetString(gd, "track", "");
                        gap.StartMs = JsonUtil.GetLong(gd, "start_ms", 0);
                        gap.EndMs = JsonUtil.GetLong(gd, "end_ms", 0);
                        gap.Reason = JsonUtil.GetString(gd, "reason", "");
                        m.Gaps.Add(gap);
                    }
                }
                m.Model = JsonUtil.GetString(root, "model", "");
                m.RetentionDays = JsonUtil.GetInt(root, "retention_days", 7);
                m.AudioDeleted = JsonUtil.GetBool(root, "audio_deleted", false);
                return m;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    public sealed class MeetingSummary
    {
        public string FolderPath;
        public string FolderName;
        public MeetingManifest Manifest;
        public bool HasMarkdown;
        public bool HasAudio;
    }

    public static class MeetingCatalog
    {
        public static List<MeetingSummary> ListMeetings(string meetingsDir)
        {
            List<MeetingSummary> results = new List<MeetingSummary>();
            if (string.IsNullOrEmpty(meetingsDir) || !Directory.Exists(meetingsDir)) return results;
            string[] dirs;
            try { dirs = Directory.GetDirectories(meetingsDir); }
            catch (Exception) { return results; }

            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                if (MeetingPaths.IsReparsePoint(dir)) continue;
                string manifestPath = Path.Combine(dir, MeetingPaths.ManifestName);
                MeetingManifest manifest = MeetingManifest.Load(manifestPath);
                if (manifest == null) continue;
                MeetingSummary summary = new MeetingSummary();
                summary.FolderPath = dir;
                summary.FolderName = Path.GetFileName(dir);
                summary.Manifest = manifest;
                summary.HasMarkdown = File.Exists(Path.Combine(dir, MeetingPaths.MarkdownName));
                summary.HasAudio = File.Exists(Path.Combine(dir, MeetingPaths.MicWavName))
                    || File.Exists(Path.Combine(dir, MeetingPaths.SystemWavName));
                results.Add(summary);
            }
            results.Sort(delegate(MeetingSummary a, MeetingSummary b)
            {
                int cmp = b.Manifest.StartUtc.CompareTo(a.Manifest.StartUtc);
                return cmp != 0 ? cmp : string.Compare(b.FolderName, a.FolderName, StringComparison.OrdinalIgnoreCase);
            });
            return results;
        }
    }

    public sealed class TranscriptSegment
    {
        public string Track = "You";
        public long StartMs;
        public long EndMs;
        public string Text = "";

        public TranscriptSegment() { }

        public TranscriptSegment(string track, long startMs, long endMs, string text)
        {
            Track = track ?? "You";
            StartMs = startMs;
            EndMs = endMs;
            Text = text ?? "";
        }
    }

    public static class MeetingTranscriptStore
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string FormatLine(TranscriptSegment segment)
        {
            StringBuilder sb = new StringBuilder(128);
            sb.Append("{\"track\":").Append(JsonUtil.Quote(segment.Track ?? "You"))
              .Append(",\"start_ms\":").Append(segment.StartMs.ToString(CultureInfo.InvariantCulture))
              .Append(",\"end_ms\":").Append(segment.EndMs.ToString(CultureInfo.InvariantCulture))
              .Append(",\"text\":").Append(JsonUtil.Quote(segment.Text ?? ""))
              .Append('}');
            return sb.ToString();
        }

        public static void AppendSegment(string jsonlPath, TranscriptSegment segment)
        {
            if (segment == null || string.IsNullOrWhiteSpace(segment.Text)) return;
            string line = FormatLine(segment) + "\n";
            byte[] bytes = Utf8NoBom.GetBytes(line);
            using (FileStream fs = new FileStream(jsonlPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
        }

        public static List<TranscriptSegment> ReadSegments(string jsonlPath)
        {
            List<TranscriptSegment> list = new List<TranscriptSegment>();
            if (string.IsNullOrEmpty(jsonlPath) || !File.Exists(jsonlPath)) return list;
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            using (FileStream fs = new FileStream(jsonlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(fs, Utf8NoBom))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    try
                    {
                        Dictionary<string, object> obj = serializer.Deserialize<Dictionary<string, object>>(trimmed);
                        if (obj == null) continue;
                        string text = JsonUtil.GetString(obj, "text", "").Trim();
                        if (text.Length == 0) continue;
                        TranscriptSegment seg = new TranscriptSegment();
                        seg.Track = JsonUtil.GetString(obj, "track", "You");
                        seg.StartMs = JsonUtil.GetLong(obj, "start_ms", 0);
                        seg.EndMs = JsonUtil.GetLong(obj, "end_ms", seg.StartMs);
                        seg.Text = text;
                        list.Add(seg);
                    }
                    catch (Exception)
                    {
                        // Ignore a truncated or corrupt line (e.g. crash mid-write).
                    }
                }
            }
            return list;
        }
    }

    internal static class JsonUtil
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string Quote(string value)
        {
            if (value == null) return "null";
            StringBuilder sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string GetString(Dictionary<string, object> map, string key, string fallback)
        {
            object val;
            if (map != null && map.TryGetValue(key, out val) && val != null) return Convert.ToString(val, CultureInfo.InvariantCulture);
            return fallback;
        }

        public static int GetInt(Dictionary<string, object> map, string key, int fallback)
        {
            object val;
            if (map != null && map.TryGetValue(key, out val) && val != null)
            {
                try { return Convert.ToInt32(val, CultureInfo.InvariantCulture); }
                catch (Exception) { }
            }
            return fallback;
        }

        public static long GetLong(Dictionary<string, object> map, string key, long fallback)
        {
            object val;
            if (map != null && map.TryGetValue(key, out val) && val != null)
            {
                try { return Convert.ToInt64(val, CultureInfo.InvariantCulture); }
                catch (Exception) { }
            }
            return fallback;
        }

        public static bool GetBool(Dictionary<string, object> map, string key, bool fallback)
        {
            object val;
            if (map != null && map.TryGetValue(key, out val) && val != null)
            {
                try { return Convert.ToBoolean(val, CultureInfo.InvariantCulture); }
                catch (Exception) { }
            }
            return fallback;
        }

        public static bool TryGetUtc(Dictionary<string, object> map, string key, out DateTime utc)
        {
            utc = DateTime.MinValue;
            string s = GetString(map, key, null);
            if (string.IsNullOrEmpty(s)) return false;
            DateTime parsed;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsed))
            {
                utc = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                return true;
            }
            return false;
        }

        public static void WriteAtomicUtf8(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes = Utf8NoBom.GetBytes(content ?? "");
            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception) { }
            }
        }
    }
}
