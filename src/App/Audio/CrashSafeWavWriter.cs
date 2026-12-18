using System;
using System.Diagnostics;
using System.IO;

namespace Murmur.App.Audio
{
    // Crash-safe 16 kHz mono 16-bit PCM WAV writer. Rewrites the 44-byte RIFF/data header
    // periodically with current sizes and supports reading samples back by offset via a
    // separate FileShare.ReadWrite stream without duplicating audio in RAM.
    public sealed class CrashSafeWavWriter : IDisposable
    {
        public const int SampleRate = 16000;
        public const int Channels = 1;
        public const int BitsPerSample = 16;
        public const int BytesPerSample = 2;
        public const int HeaderBytes = 44;
        public const int DefaultHeaderRewriteMs = 30000;
        public const int DefaultDurableFlushMs = 30000;
        public const int BackupHeaderRewriteMs = 5000;
        public const int BackupDurableFlushMs = 15000;

        private readonly object gate = new object();
        private readonly string filePath;
        private readonly int rewriteIntervalMs;
        private readonly int durableFlushIntervalMs;
        private readonly Stopwatch rewriteClock = Stopwatch.StartNew();
        private readonly Stopwatch durableClock = Stopwatch.StartNew();
        private FileStream stream;
        private byte[] writeBuffer = new byte[8192];
        private readonly byte[] headerBuffer = new byte[HeaderBytes];
        private long dataBytes;
        private int headerRewriteCount;
        private bool disposed;

        public CrashSafeWavWriter(string path)
            : this(path, DefaultHeaderRewriteMs, DefaultDurableFlushMs, false)
        {
        }

        public CrashSafeWavWriter(string path, int headerRewriteIntervalMs)
            : this(path, headerRewriteIntervalMs, DefaultDurableFlushMs, false)
        {
        }

        public CrashSafeWavWriter(string path, bool createNewExclusive)
            : this(path, DefaultHeaderRewriteMs, DefaultDurableFlushMs, createNewExclusive)
        {
        }

        public CrashSafeWavWriter(string path, int headerRewriteIntervalMs, int durableFlushIntervalMs)
            : this(path, headerRewriteIntervalMs, durableFlushIntervalMs, false)
        {
        }

        public CrashSafeWavWriter(string path, int headerRewriteIntervalMs, bool createNewExclusive)
            : this(path, headerRewriteIntervalMs, DefaultDurableFlushMs, createNewExclusive)
        {
        }

        public CrashSafeWavWriter(string path, bool createNewExclusive, int headerRewriteIntervalMs, int durableFlushIntervalMs)
            : this(path, headerRewriteIntervalMs, durableFlushIntervalMs, createNewExclusive)
        {
        }

        public CrashSafeWavWriter(string path, int headerRewriteIntervalMs, int durableFlushIntervalMs, bool createNewExclusive)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is required.", "path");
            filePath = path;
            rewriteIntervalMs = headerRewriteIntervalMs > 0 ? headerRewriteIntervalMs : DefaultHeaderRewriteMs;
            this.durableFlushIntervalMs = durableFlushIntervalMs > 0 ? durableFlushIntervalMs : DefaultDurableFlushMs;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            FileMode mode = createNewExclusive ? FileMode.CreateNew : FileMode.Create;
            stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.Read, 16384);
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
                    WriteHeaderLocked(dataBytes, false);
                    headerRewriteCount++;
                    rewriteClock.Restart();
                }
                if (durableClock.ElapsedMilliseconds >= durableFlushIntervalMs)
                {
                    stream.Flush(true);
                    durableClock.Restart();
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

        // Flushes all data durably and rewrites the final WAV header. Unlike Dispose(), this
        // reports finalization failures and the exact number of sealed samples.
        public bool TrySeal(out long sealedSamples, out string error)
        {
            lock (gate)
            {
                sealedSamples = dataBytes / BytesPerSample;
                error = null;
                if (disposed || stream == null)
                {
                    error = "The WAV writer is already closed.";
                    return false;
                }
                try
                {
                    WriteHeaderLocked(dataBytes, true);
                    headerRewriteCount++;
                    rewriteClock.Restart();
                    durableClock.Restart();
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                    return false;
                }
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

        // Strictly validated recovery repair for owned backup files. Refuses paths outside
        // expectedRootDir, reparse points/symlinks, files shorter than a WAV header, and files
        // whose RIFF/WAVE/fmt/data header is not canonical 16 kHz mono 16-bit PCM.
        public static bool RepairHeaderValidated(string wavPath, string expectedRootDir, out long repairedSamples, out string error)
        {
            repairedSamples = 0;
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(wavPath))
                {
                    error = "WAV path is required.";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(expectedRootDir))
                {
                    error = "Backup root is required.";
                    return false;
                }
                string rootFull;
                try { rootFull = Path.GetFullPath(expectedRootDir); }
                catch (Exception)
                {
                    error = "Backup root path is invalid.";
                    return false;
                }
                if (!Directory.Exists(rootFull))
                {
                    error = "Backup root does not exist.";
                    return false;
                }
                if (IsReparsePoint(rootFull))
                {
                    error = "Backup root is a reparse point.";
                    return false;
                }

                string fileFull;
                try { fileFull = Path.GetFullPath(wavPath); }
                catch (Exception)
                {
                    error = "WAV path is invalid.";
                    return false;
                }
                string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? rootFull
                    : rootFull + Path.DirectorySeparatorChar;
                if (fileFull.Length <= rootPrefix.Length
                    || !fileFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    error = "WAV path is outside the expected root.";
                    return false;
                }

                string relative = fileFull.Substring(rootPrefix.Length);
                string[] parts = relative.Split(new char[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                {
                    error = "WAV path is outside the expected root.";
                    return false;
                }
                string current = rootFull;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    current = Path.Combine(current, parts[i]);
                    if (!Directory.Exists(current))
                    {
                        error = "WAV directory does not exist.";
                        return false;
                    }
                    if (IsReparsePoint(current))
                    {
                        error = "WAV path contains a reparse point.";
                        return false;
                    }
                }
                current = Path.Combine(current, parts[parts.Length - 1]);

                if (!File.Exists(current))
                {
                    error = "WAV file does not exist.";
                    return false;
                }
                FileAttributes attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    error = "WAV file is a reparse point.";
                    return false;
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    error = "WAV path is a directory.";
                    return false;
                }

                using (FileStream fs = new FileStream(current, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    if (fs.Length < HeaderBytes)
                    {
                        error = "WAV file is shorter than the header.";
                        return false;
                    }
                    byte[] header = new byte[HeaderBytes];
                    int read = 0;
                    while (read < HeaderBytes)
                    {
                        int n = fs.Read(header, read, HeaderBytes - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < HeaderBytes || !ValidateCanonicalHeader(header))
                    {
                        error = "File is not a canonical 16 kHz mono 16-bit PCM WAV.";
                        return false;
                    }

                    long rawData = fs.Length - HeaderBytes;
                    long alignedData = rawData & ~1L;
                    if (alignedData != rawData)
                    {
                        fs.SetLength(HeaderBytes + alignedData);
                    }
                    byte[] repaired = BuildHeader(alignedData);
                    fs.Position = 0;
                    fs.Write(repaired, 0, HeaderBytes);
                    fs.Flush(true);
                    repairedSamples = alignedData / BytesPerSample;
                    return true;
                }
            }
            catch (Exception ex)
            {
                repairedSamples = 0;
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static bool ValidateCanonicalHeader(byte[] h)
        {
            if (h == null || h.Length < HeaderBytes) return false;
            if (h[0] != (byte)'R' || h[1] != (byte)'I' || h[2] != (byte)'F' || h[3] != (byte)'F') return false;
            if (h[8] != (byte)'W' || h[9] != (byte)'A' || h[10] != (byte)'V' || h[11] != (byte)'E') return false;
            if (h[12] != (byte)'f' || h[13] != (byte)'m' || h[14] != (byte)'t' || h[15] != (byte)' ') return false;
            if (h[36] != (byte)'d' || h[37] != (byte)'a' || h[38] != (byte)'t' || h[39] != (byte)'a') return false;
            if (ReadUInt32(h, 16) != 16u) return false;
            if (ReadUInt16(h, 20) != 1) return false;
            if (ReadUInt16(h, 22) != Channels) return false;
            if (ReadUInt32(h, 24) != (uint)SampleRate) return false;
            if (ReadUInt32(h, 28) != (uint)(SampleRate * Channels * BytesPerSample)) return false;
            if (ReadUInt16(h, 32) != (ushort)(Channels * BytesPerSample)) return false;
            if (ReadUInt16(h, 34) != BitsPerSample) return false;
            return true;
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Bounded seekable Int16 reader for chunked recovery transcription without whole-file buffers.
        public static int ReadInt16Range(string wavPath, long startSample, short[] destination, int offset, int count)
        {
            if (string.IsNullOrEmpty(wavPath) || destination == null || count <= 0) return 0;
            if (offset < 0 || offset >= destination.Length) return 0;
            int capacity = destination.Length - offset;
            if (count > capacity) count = capacity;
            if (count <= 0) return 0;
            if (startSample < 0) startSample = 0;
            if (!File.Exists(wavPath)) return 0;
            try
            {
                using (FileStream fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long byteOffset = HeaderBytes + startSample * BytesPerSample;
                    if (byteOffset < HeaderBytes || byteOffset >= fs.Length) return 0;
                    long availableBytes = (fs.Length - byteOffset) & ~1L;
                    long wantedBytes = (long)count * BytesPerSample;
                    long toReadBytes = availableBytes < wantedBytes ? availableBytes : wantedBytes;
                    if (toReadBytes <= 0) return 0;
                    int maxSamples = (int)(toReadBytes / BytesPerSample);
                    fs.Position = byteOffset;

                    int bufSize = (int)Math.Min(toReadBytes + 1L, 8193L);
                    byte[] buf = new byte[bufSize];
                    bool littleEndian = BitConverter.IsLittleEndian;
                    int written = 0;
                    int remaining = (int)toReadBytes;
                    int carry = 0;
                    while (remaining > 0 && written < maxSamples)
                    {
                        int space = buf.Length - carry;
                        int want = remaining < space ? remaining : space;
                        int r = fs.Read(buf, carry, want);
                        if (r <= 0) break;
                        remaining -= r;
                        int total = carry + r;
                        int pairs = total / BytesPerSample;
                        if (pairs > 0)
                        {
                            if (pairs > maxSamples - written) pairs = maxSamples - written;
                            if (littleEndian)
                            {
                                Buffer.BlockCopy(buf, 0, destination, checked((offset + written) * BytesPerSample), pairs * BytesPerSample);
                            }
                            else
                            {
                                for (int i = 0, b = 0; i < pairs; i++, b += 2)
                                {
                                    destination[offset + written + i] = (short)(buf[b] | (buf[b + 1] << 8));
                                }
                            }
                            written += pairs;
                        }
                        carry = total & 1;
                        if (carry == 1) buf[0] = buf[total - 1];
                    }
                    return written;
                }
            }
            catch (Exception)
            {
                return 0;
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

        private static ushort ReadUInt16(byte[] buf, int offset)
        {
            return (ushort)(buf[offset] | (buf[offset + 1] << 8));
        }

        private static uint ReadUInt32(byte[] buf, int offset)
        {
            return (uint)(buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24));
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
}
