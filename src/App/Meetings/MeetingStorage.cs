using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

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
        private readonly byte[] headerBuffer = new byte[HeaderBytes];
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
                if (BitConverter.IsLittleEndian)
                {
                    Buffer.BlockCopy(samples, offset * BytesPerSample, writeBuffer, 0, neededBytes);
                }
                else
                {
                    for (int i = 0, b = 0; i < count; i++, b += 2)
                    {
                        short s = samples[offset + i];
                        writeBuffer[b] = (byte)(s & 0xFF);
                        writeBuffer[b + 1] = (byte)((s >> 8) & 0xFF);
                    }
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
            FillHeader(headerBuffer, currentDataBytes);
            stream.Position = 0;
            stream.Write(headerBuffer, 0, HeaderBytes);
            stream.Position = pos < HeaderBytes ? HeaderBytes : pos;
            stream.Flush(flushToDisk);
        }

        public static byte[] BuildHeader(long dataByteCount)
        {
            byte[] h = new byte[HeaderBytes];
            FillHeader(h, dataByteCount);
            return h;
        }

        private static void FillHeader(byte[] h, long dataByteCount)
        {
            if (dataByteCount < 0) dataByteCount = 0;
            uint clampedData = dataByteCount > (long)(uint.MaxValue - 36u)
                ? (uint.MaxValue - 36u)
                : (uint)dataByteCount;
            uint riffSize = 36u + clampedData;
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
            if (string.IsNullOrEmpty(wavPath) || sampleCount <= 0 || !File.Exists(wavPath)) return new float[0];
            if (startSample < 0) startSample = 0;
            using (FileStream fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long byteOffset = HeaderBytes + startSample * BytesPerSample;
                if (byteOffset >= fs.Length) return new float[0];
                long availableBytes = (fs.Length - byteOffset) & ~1L;
                int bytesToRead = (int)Math.Min(availableBytes, (long)sampleCount * BytesPerSample);
                if (bytesToRead <= 0) return new float[0];
                fs.Position = byteOffset;

                int maxSamples = bytesToRead / BytesPerSample;
                float[] result = new float[maxSamples];
                const int ChunkBytes = 16384; // 8,192 samples, well below LOH
                const float Inv32768 = 1f / 32768f;
                byte[] buf = new byte[Math.Min(bytesToRead, ChunkBytes)];
                int outPos = 0;
                int remaining = bytesToRead;
                int carryLen = 0;
                while (remaining > 0)
                {
                    int want = Math.Min(remaining, buf.Length - carryLen);
                    int r = fs.Read(buf, carryLen, want);
                    if (r <= 0) break;
                    remaining -= r;
                    int total = carryLen + r;
                    int pairs = total / BytesPerSample;
                    for (int i = 0, b = 0; i < pairs; i++, b += 2)
                    {
                        short s = (short)(buf[b] | (buf[b + 1] << 8));
                        result[outPos++] = s * Inv32768;
                    }
                    carryLen = total & 1;
                    if (carryLen == 1) buf[0] = buf[total - 1];
                }
                if (outPos == maxSamples) return result;
                float[] trimmed = new float[outPos];
                Array.Copy(result, 0, trimmed, 0, outPos);
                return trimmed;
            }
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

                int maxSamples = bytesToRead / BytesPerSample;
                short[] samples = new short[maxSamples];
                const int ChunkBytes = 16384;
                byte[] buf = new byte[Math.Min(bytesToRead, ChunkBytes)];
                int outPos = 0;
                int remaining = bytesToRead;
                int carryLen = 0;
                bool littleEndian = BitConverter.IsLittleEndian;
                while (remaining > 0)
                {
                    int want = Math.Min(remaining, buf.Length - carryLen);
                    int r = fs.Read(buf, carryLen, want);
                    if (r <= 0) break;
                    remaining -= r;
                    int total = carryLen + r;
                    int pairs = total / BytesPerSample;
                    if (pairs > 0)
                    {
                        if (littleEndian)
                        {
                            Buffer.BlockCopy(buf, 0, samples, outPos * BytesPerSample, pairs * BytesPerSample);
                            outPos += pairs;
                        }
                        else
                        {
                            for (int i = 0, b = 0; i < pairs; i++, b += 2)
                            {
                                samples[outPos++] = (short)(buf[b] | (buf[b + 1] << 8));
                            }
                        }
                    }
                    carryLen = total & 1;
                    if (carryLen == 1) buf[0] = buf[total - 1];
                }
                if (outPos == maxSamples) return samples;
                short[] trimmed = new short[outPos];
                Array.Copy(samples, 0, trimmed, 0, outPos);
                return trimmed;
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
        // Them-track source: "system" (all system audio) or "app" (one app's process tree).
        public string CaptureMode = CaptureSystem;
        public string CaptureApp = "";
        public string CaptureAppName = "";
        public long CaptureSwitchedMs = -1; // >= 0: app-only switched to system audio at this offset
        public const string CaptureSystem = "system";
        public const string CaptureAppOnly = "app";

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
            sb.Append("  \"audio_deleted\": ").Append(AudioDeleted ? "true" : "false").AppendLine(",");
            sb.Append("  \"capture_source\": {\"mode\": ").Append(JsonUtil.Quote(CaptureMode ?? CaptureSystem))
              .Append(", \"app\": ").Append(JsonUtil.Quote(CaptureApp ?? ""))
              .Append(", \"name\": ").Append(JsonUtil.Quote(CaptureAppName ?? ""))
              .Append(", \"switched_to_system_ms\": ").Append(CaptureSwitchedMs >= 0 ? CaptureSwitchedMs.ToString(CultureInfo.InvariantCulture) : "null")
              .AppendLine("}");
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
                Dictionary<string, object> root = JsonUtil.ParseObject(raw);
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
                object captureObj;
                if (root.TryGetValue("capture_source", out captureObj) && captureObj is Dictionary<string, object>)
                {
                    Dictionary<string, object> cap = (Dictionary<string, object>)captureObj;
                    m.CaptureMode = JsonUtil.GetString(cap, "mode", CaptureSystem);
                    m.CaptureApp = JsonUtil.GetString(cap, "app", "");
                    m.CaptureAppName = JsonUtil.GetString(cap, "name", "");
                    m.CaptureSwitchedMs = JsonUtil.GetLong(cap, "switched_to_system_ms", -1);
                }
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
        public string Speaker;
        internal TranscriptWord[] Words;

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
            AppendLine(sb, segment, false);
            return sb.ToString();
        }

        private static void AppendLine(StringBuilder sb, TranscriptSegment segment, bool trailingNewline)
        {
            sb.Append("{\"track\":");
            JsonUtil.AppendQuoted(sb, segment.Track ?? "You");
            sb.Append(",\"start_ms\":").Append(segment.StartMs.ToString(CultureInfo.InvariantCulture))
              .Append(",\"end_ms\":").Append(segment.EndMs.ToString(CultureInfo.InvariantCulture))
              .Append(",\"text\":");
            JsonUtil.AppendQuoted(sb, segment.Text ?? "");
            string speaker = DiarizationAssignment.SpeakerLabel(segment);
            if (speaker != null) sb.Append(",\"speaker\":").Append(JsonUtil.Quote(speaker));
            if (segment.Words != null && segment.Words.Length > 0)
            {
                sb.Append(",\"word_spans\":[");
                for (int i = 0; i < segment.Words.Length; i++)
                {
                    TranscriptWord word = segment.Words[i];
                    if (i != 0) sb.Append(',');
                    sb.Append('[').Append(word.StartMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(word.EndMs.ToString(CultureInfo.InvariantCulture)).Append(',')
                        .Append(word.TextOffset.ToString(CultureInfo.InvariantCulture)).Append(']');
                }
                sb.Append(']');
            }
            sb.Append('}');
            if (trailingNewline) sb.Append('\n');
        }

        public static void AppendSegment(string jsonlPath, TranscriptSegment segment)
        {
            if (segment == null || string.IsNullOrWhiteSpace(segment.Text)) return;
            StringBuilder sb = new StringBuilder(160);
            AppendLine(sb, segment, true);
            byte[] bytes = Utf8NoBom.GetBytes(sb.ToString());
            using (FileStream fs = new FileStream(jsonlPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                // A crash can leave a partial (or zero-filled) last line; start a fresh line so the
                // new segment is not glued onto it and lost.
                long length = fs.Length;
                if (length > 0)
                {
                    fs.Position = length - 1;
                    if (fs.ReadByte() != '\n') fs.WriteByte((byte)'\n');
                }
                fs.Position = fs.Length;
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(false);
            }
        }

        public static List<TranscriptSegment> ReadSegments(string jsonlPath)
        {
            return ReadSegments(jsonlPath, false);
        }

        internal static List<TranscriptSegment> ReadSegments(string jsonlPath, bool strict)
        {
            return ReadSegments(jsonlPath, strict, null);
        }

        // Strict mode rejects any invalid row, except one torn LAST row (a crash or power cut mid-append),
        // which is skipped and logged so a recovered meeting can still be labelled.
        internal static List<TranscriptSegment> ReadSegments(string jsonlPath, bool strict, Action<string> log)
        {
            List<TranscriptSegment> list = new List<TranscriptSegment>();
            if (string.IsNullOrEmpty(jsonlPath) || !File.Exists(jsonlPath)) return list;
            if (strict) return ReadStrict(jsonlPath, log);
            using (FileStream fs = new FileStream(jsonlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader reader = new StreamReader(fs, Utf8NoBom))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    TranscriptSegment seg = JsonUtil.TryParseTranscriptSegment(line);
                    if (seg != null) list.Add(seg);
                }
            }
            return list;
        }

        private static List<TranscriptSegment> ReadStrict(string jsonlPath, Action<string> log)
        {
            byte[] bytes;
            using (FileStream fs = new FileStream(jsonlPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (MemoryStream copy = new MemoryStream())
            {
                fs.CopyTo(copy);
                bytes = copy.ToArray();
            }
            UTF8Encoding decoder = new UTF8Encoding(false, true);
            List<TranscriptSegment> list = new List<TranscriptSegment>();
            int start = 0, row = 0, invalidRow = 0;
            bool invalidSeen = false;
            while (start < bytes.Length)
            {
                int end = Array.IndexOf(bytes, (byte)'\n', start);
                if (end < 0) end = bytes.Length;
                int length = end - start;
                if (length > 0 && bytes[start + length - 1] == (byte)'\r') length--;
                row++;
                if (invalidSeen && !IsBlank(bytes, start, length))
                    throw new InvalidDataException("The meeting transcript contains an invalid JSONL row.");
                if (!IsBlank(bytes, start, length))
                {
                    TranscriptSegment seg = null;
                    try { seg = JsonUtil.TryParseTranscriptSegment(decoder.GetString(bytes, start, length)); }
                    catch (DecoderFallbackException) { }
                    if (seg != null) list.Add(seg);
                    else { invalidSeen = true; invalidRow = row; }
                }
                start = end + 1;
            }
            if (invalidSeen && log != null)
                log("Skipped a torn last line (row " + invalidRow.ToString(CultureInfo.InvariantCulture) + ") in a meeting transcript.");
            return list;
        }

        private static bool IsBlank(byte[] bytes, int start, int length)
        {
            for (int i = start; i < start + length; i++)
                if (bytes[i] != (byte)' ' && bytes[i] != (byte)'\t' && bytes[i] != (byte)'\r') return false;
            return true;
        }
    }

    internal static class JsonUtil
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string Quote(string value)
        {
            if (value == null) return "null";
            StringBuilder sb = new StringBuilder(value.Length + 2);
            AppendQuoted(sb, value);
            return sb.ToString();
        }

        public static void AppendQuoted(StringBuilder sb, string value)
        {
            if (value == null) { sb.Append("null"); return; }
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
        }

        // Strict, lightweight JSON parser so Meetings never loads System.Web.Extensions.
        public static Dictionary<string, object> ParseObject(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            JsonScanner scanner = new JsonScanner(json);
            object value = scanner.ReadValue(0);
            scanner.SkipWs();
            if (scanner.Position != json.Length) return null;
            return value as Dictionary<string, object>;
        }

        // Direct allocation-lean parser for a transcript.jsonl line (no Dictionary or boxing).
        public static TranscriptSegment TryParseTranscriptSegment(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            try
            {
                JsonScanner s = new JsonScanner(line);
                if (!s.TryConsume('{')) return null;
                string track = "You";
                long startMs = 0;
                long endMs = 0;
                bool hasEnd = false;
                string text = null;
                string speaker = null;
                object words = null;
                bool first = true;
                while (true)
                {
                    s.SkipWs();
                    if (s.TryConsume('}')) break;
                    if (!first && !s.TryConsume(',')) return null;
                    first = false;
                    string key = s.ReadString();
                    if (key == null || !s.TryConsume(':')) return null;
                    if (key == "track") { string v = s.ReadStringOrNull(); if (v != null) track = v; }
                    else if (key == "start_ms") { long v; if (s.TryReadInt64(out v)) startMs = v; else s.SkipValue(0); }
                    else if (key == "end_ms") { long v; if (s.TryReadInt64(out v)) { endMs = v; hasEnd = true; } else s.SkipValue(0); }
                    else if (key == "text") { text = s.ReadStringOrNull(); }
                    else if (key == "speaker") { speaker = s.ReadStringOrNull(); }
                    else if (key == "word_spans") { words = s.ReadValue(0); }
                    else { s.SkipValue(0); }
                }
                s.SkipWs();
                if (s.Position != line.Length) return null;
                if (text == null) return null;
                if (String.IsNullOrWhiteSpace(text)) return null;
                TranscriptSegment seg = new TranscriptSegment();
                seg.Track = track;
                seg.StartMs = startMs;
                seg.EndMs = hasEnd ? endMs : startMs;
                seg.Text = text.Trim();
                seg.Speaker = speaker;
                seg.Speaker = DiarizationAssignment.SpeakerLabel(seg);
                if (seg.Text.Length == text.Length) seg.Words = DiarizationAssignment.ParseWordSpans(seg, words);
                return seg;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        // Direct allocation-lean parser for a pending-chunks.jsonl line (no Dictionary or boxing).
        public static MeetingChunkJob TryParseChunkJob(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            try
            {
                JsonScanner s = new JsonScanner(line);
                if (!s.TryConsume('{')) return null;
                MeetingChunkJob job = new MeetingChunkJob();
                bool first = true;
                while (true)
                {
                    s.SkipWs();
                    if (s.TryConsume('}')) break;
                    if (!first && !s.TryConsume(',')) return null;
                    first = false;
                    string key = s.ReadString();
                    if (key == null || !s.TryConsume(':')) return null;
                    if (key == "track") { string v = s.ReadStringOrNull(); if (v != null) job.Track = v; }
                    else if (key == "wav") { string v = s.ReadStringOrNull(); if (v != null) job.WavPath = v; }
                    else if (key == "cs") { long v; if (s.TryReadInt64(out v)) job.CoreStartSample = v; else s.SkipValue(0); }
                    else if (key == "ce") { long v; if (s.TryReadInt64(out v)) job.CoreEndSample = v; else s.SkipValue(0); }
                    else if (key == "rs") { long v; if (s.TryReadInt64(out v)) job.ReadStartSample = v; else s.SkipValue(0); }
                    else if (key == "rc") { long v; if (s.TryReadInt64(out v)) job.ReadSampleCount = (int)v; else s.SkipValue(0); }
                    else if (key == "c") { long v; if (s.TryReadInt64(out v)) job.Contiguous = v != 0; else s.SkipValue(0); }
                    else { s.SkipValue(0); }
                }
                s.SkipWs();
                if (s.Position != line.Length) return null;
                return job;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private sealed class JsonScanner
        {
            private const int MaxDepth = 32;
            private readonly string text;
            private readonly int len;
            private int pos;
            private StringBuilder strBuf;

            public JsonScanner(string text)
            {
                this.text = text;
                this.len = text.Length;
            }

            public int Position { get { return pos; } }

            public void SkipWs()
            {
                while (pos < len)
                {
                    char c = text[pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                    else break;
                }
            }

            public bool TryConsume(char ch)
            {
                SkipWs();
                if (pos < len && text[pos] == ch) { pos++; return true; }
                return false;
            }

            public string ReadStringOrNull()
            {
                SkipWs();
                if (pos < len && text[pos] == 'n')
                {
                    ExpectLiteral("null");
                    return null;
                }
                return ReadString();
            }

            public string ReadString()
            {
                SkipWs();
                if (pos >= len || text[pos] != '"') throw new FormatException("Expected string.");
                pos++;
                int start = pos;
                // Fast path: no escapes
                while (pos < len)
                {
                    char c = text[pos];
                    if (c == '"')
                    {
                        string plain = text.Substring(start, pos - start);
                        pos++;
                        return plain;
                    }
                    if (c == '\\') break;
                    if (c < 0x20) throw new FormatException("Unescaped control char.");
                    pos++;
                }
                if (pos >= len) throw new FormatException("Unterminated string.");
                if (strBuf == null) strBuf = new StringBuilder(64);
                else strBuf.Length = 0;
                if (pos > start) strBuf.Append(text, start, pos - start);
                while (pos < len)
                {
                    char c = text[pos++];
                    if (c == '"') return strBuf.ToString();
                    if (c == '\\')
                    {
                        if (pos >= len) throw new FormatException("Unterminated escape.");
                        char esc = text[pos++];
                        switch (esc)
                        {
                            case '"': strBuf.Append('"'); break;
                            case '\\': strBuf.Append('\\'); break;
                            case '/': strBuf.Append('/'); break;
                            case 'b': strBuf.Append('\b'); break;
                            case 'f': strBuf.Append('\f'); break;
                            case 'n': strBuf.Append('\n'); break;
                            case 'r': strBuf.Append('\r'); break;
                            case 't': strBuf.Append('\t'); break;
                            case 'u':
                                if (pos + 4 > len) throw new FormatException("Truncated unicode escape.");
                                int code = ParseHex4(text, pos);
                                pos += 4;
                                strBuf.Append((char)code);
                                break;
                            default:
                                throw new FormatException("Bad escape.");
                        }
                    }
                    else if (c < 0x20) throw new FormatException("Unescaped control char.");
                    else strBuf.Append(c);
                }
                throw new FormatException("Unterminated string.");
            }

            public bool TryReadInt64(out long value)
            {
                SkipWs();
                int start = pos;
                if (pos < len && text[pos] == '-') pos++;
                int digitsStart = pos;
                while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++;
                if (pos == digitsStart)
                {
                    pos = start;
                    value = 0;
                    return false;
                }
                if (pos < len && (text[pos] == '.' || text[pos] == 'e' || text[pos] == 'E'))
                {
                    pos = start;
                    value = 0;
                    return false;
                }
                // Parse without allocating a substring
                bool neg = text[start] == '-';
                long acc = 0;
                for (int i = digitsStart; i < pos; i++)
                {
                    int d = text[i] - '0';
                    if (acc > (long.MaxValue - d) / 10L)
                    {
                        pos = start;
                        value = 0;
                        return false;
                    }
                    acc = acc * 10L + d;
                }
                value = neg ? -acc : acc;
                return true;
            }

            public object ReadValue(int depth)
            {
                if (depth > MaxDepth) throw new FormatException("JSON depth limit.");
                SkipWs();
                if (pos >= len) throw new FormatException("Unexpected end of JSON.");
                char c = text[pos];
                if (c == '"') return ReadString();
                if (c == '{')
                {
                    pos++;
                    Dictionary<string, object> dict = new Dictionary<string, object>();
                    bool first = true;
                    while (true)
                    {
                        SkipWs();
                        if (pos < len && text[pos] == '}') { pos++; return dict; }
                        if (!first)
                        {
                            if (pos >= len || text[pos] != ',') throw new FormatException("Expected ','.");
                            pos++;
                        }
                        first = false;
                        string key = ReadString();
                        if (!TryConsume(':')) throw new FormatException("Expected ':'.");
                        dict[key] = ReadValue(depth + 1);
                    }
                }
                if (c == '[')
                {
                    pos++;
                    List<object> list = new List<object>();
                    bool first = true;
                    while (true)
                    {
                        SkipWs();
                        if (pos < len && text[pos] == ']') { pos++; return list; }
                        if (!first)
                        {
                            if (pos >= len || text[pos] != ',') throw new FormatException("Expected ','.");
                            pos++;
                        }
                        first = false;
                        list.Add(ReadValue(depth + 1));
                    }
                }
                if (c == 't') { ExpectLiteral("true"); return true; }
                if (c == 'f') { ExpectLiteral("false"); return false; }
                if (c == 'n') { ExpectLiteral("null"); return null; }
                if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                throw new FormatException("Unexpected token.");
            }

            public void SkipValue(int depth)
            {
                if (depth > MaxDepth) throw new FormatException("JSON depth limit.");
                SkipWs();
                if (pos >= len) throw new FormatException("Unexpected end.");
                char c = text[pos];
                if (c == '"') { ReadString(); return; }
                if (c == '{')
                {
                    pos++;
                    bool first = true;
                    while (true)
                    {
                        SkipWs();
                        if (pos < len && text[pos] == '}') { pos++; return; }
                        if (!first && !TryConsume(',')) throw new FormatException("Expected ','.");
                        first = false;
                        ReadString();
                        if (!TryConsume(':')) throw new FormatException("Expected ':'.");
                        SkipValue(depth + 1);
                    }
                }
                if (c == '[')
                {
                    pos++;
                    bool first = true;
                    while (true)
                    {
                        SkipWs();
                        if (pos < len && text[pos] == ']') { pos++; return; }
                        if (!first && !TryConsume(',')) throw new FormatException("Expected ','.");
                        first = false;
                        SkipValue(depth + 1);
                    }
                }
                if (c == 't') { ExpectLiteral("true"); return; }
                if (c == 'f') { ExpectLiteral("false"); return; }
                if (c == 'n') { ExpectLiteral("null"); return; }
                if (c == '-' || (c >= '0' && c <= '9')) { ReadNumber(); return; }
                throw new FormatException("Unexpected token.");
            }

            private object ReadNumber()
            {
                int start = pos;
                if (pos < len && text[pos] == '-') pos++;
                int digits = pos;
                while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++;
                if (pos == digits) throw new FormatException("Invalid number.");
                bool isFloat = false;
                if (pos < len && text[pos] == '.')
                {
                    isFloat = true;
                    pos++;
                    int frac = pos;
                    while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++;
                    if (pos == frac) throw new FormatException("Invalid number fraction.");
                }
                if (pos < len && (text[pos] == 'e' || text[pos] == 'E'))
                {
                    isFloat = true;
                    pos++;
                    if (pos < len && (text[pos] == '+' || text[pos] == '-')) pos++;
                    int exp = pos;
                    while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++;
                    if (pos == exp) throw new FormatException("Invalid number exponent.");
                }
                string slice = text.Substring(start, pos - start);
                if (!isFloat)
                {
                    long l;
                    if (long.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) return l;
                }
                double d;
                if (double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
                throw new FormatException("Invalid number value.");
            }

            private void ExpectLiteral(string lit)
            {
                if (pos + lit.Length > len) throw new FormatException("Truncated literal.");
                for (int i = 0; i < lit.Length; i++)
                {
                    if (text[pos + i] != lit[i]) throw new FormatException("Invalid literal.");
                }
                pos += lit.Length;
            }

            private static int ParseHex4(string s, int offset)
            {
                int val = 0;
                for (int i = 0; i < 4; i++)
                {
                    char c = s[offset + i];
                    int d;
                    if (c >= '0' && c <= '9') d = c - '0';
                    else if (c >= 'a' && c <= 'f') d = 10 + (c - 'a');
                    else if (c >= 'A' && c <= 'F') d = 10 + (c - 'A');
                    else throw new FormatException("Invalid hex digit.");
                    val = (val << 4) | d;
                }
                return val;
            }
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
            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                using (StreamWriter writer = new StreamWriter(fs, Utf8NoBom, 16384))
                {
                    writer.Write(content ?? "");
                    writer.Flush();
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
