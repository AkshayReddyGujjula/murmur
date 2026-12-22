using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Murmur.App.Local
{
    // Error codes shared by the worker and the client. Values are part of the wire protocol.
    public enum AsrError
    {
        Ok = 0,
        Protocol = 1,
        NotLoaded = 2,
        ModelNotFound = 3,
        RuntimeMissing = 4,
        AbiMismatch = 5,
        VersionMismatch = 6,
        LoadFailed = 7,
        InsufficientMemory = 8,
        BackendUnavailable = 9,
        BackendLocked = 10,
        RunFailed = 11,
        Cancelled = 12,
        MemoryLimit = 13,
        BadAudio = 14,
        RuntimeVerificationFailed = 15,
        Timeout = 16,
        WorkerCrashed = 17,
        WorkerStartFailed = 18,
        NotInitialized = 19,
    }

    public enum AsrBackend { Cpu = 0, Vulkan = 1 }
    public enum AsrStyle { Clean = 0, Verbatim = 1 }
    public enum AsrTimestamps { None = 0, Word = 1 }
    public enum AsrPcmFormat { Float32 = 0, Int16 = 1 }

    // Emits Int16 PCM segments without materializing a combined buffer. The writer invokes
    // emit once per segment; segments are borrowed slices and emit must not retain them.
    public delegate void Int16SegmentWriter(Action<short[], int, int> emit);

    // One reusable 64 KiB scratch buffer per thread for streamed PCM bodies (below the 85 KB
    // LOH threshold), shared by every streamed request so a request never allocates it.
    internal static class WireScratch
    {
        [ThreadStatic]
        private static byte[] wireScratch;

        internal static byte[] Get()
        {
            if (wireScratch == null) wireScratch = new byte[65536];
            return wireScratch;
        }
    }

    internal static class Int16PcmWire
    {
        internal static AsrPcmFormat ResolveFormat(AsrPcmFormat wireFormat, short[] pcm16, Int16SegmentWriter segments)
        {
            return (segments != null || pcm16 != null) ? AsrPcmFormat.Int16 : wireFormat;
        }

        internal static int ResolveCount(float[] pcm, short[] pcm16, int pcm16Offset, int pcm16Count,
            Int16SegmentWriter segments, int segmentSampleCount)
        {
            if (segments != null)
            {
                if (segmentSampleCount < 0) throw new ProtocolException("Int16 segment sample count cannot be negative.");
                return segmentSampleCount;
            }
            if (pcm16 != null) return EffectiveSliceCount(pcm16, pcm16Offset, pcm16Count);
            return pcm == null ? 0 : pcm.Length;
        }

        // A zero count with samples remaining means "the rest of the array" (the fields have
        // no unset sentinel); explicit slices pass their count.
        internal static int EffectiveSliceCount(short[] pcm16, int offset, int count)
        {
            if (pcm16 == null) return 0;
            if (offset < 0 || offset > pcm16.Length) throw new ProtocolException("Int16 PCM offset is out of range.");
            int available = pcm16.Length - offset;
            if (count == 0) return available;
            if (count < 0 || count > available) throw new ProtocolException("Int16 PCM count is out of range.");
            return count;
        }

        internal static void ValidateSlice(short[] pcm16, int offset, int count)
        {
            if (pcm16 == null) throw new ProtocolException("Int16 PCM is missing.");
            if (offset < 0 || count < 0 || offset > pcm16.Length || count > pcm16.Length - offset)
                throw new ProtocolException("Int16 PCM slice is out of range.");
        }

        internal static void ValidateSegment(short[] segment, int offset, int count)
        {
            if (segment == null) throw new ProtocolException("Int16 segment is missing.");
            if (offset < 0 || count < 0 || offset > segment.Length || count > segment.Length - offset)
                throw new ProtocolException("Int16 segment slice is out of range.");
        }

        // Encode path: copy emitted segments straight into the payload being built.
        internal static void CopySegmentsToBytes(Int16SegmentWriter writer, int declaredCount, byte[] dst, int dstOffset)
        {
            long emitted = 0;
            writer(delegate(short[] segment, int offset, int count)
            {
                ValidateSegment(segment, offset, count);
                if (emitted + count > declaredCount) throw new ProtocolException("Int16 segment writer emitted too many samples.");
                if (count > 0) Buffer.BlockCopy(segment, offset * 2, dst, dstOffset + (int)emitted * 2, count * 2);
                emitted += count;
            });
            if (emitted != declaredCount)
                throw new ProtocolException("Int16 segment writer emitted " + emitted + " samples; expected " + declaredCount + ".");
        }

        // Streamed path: copy each emitted segment through the shared 64 KiB scratch buffer.
        // False: the writer gave up (OperationCanceledException, its take is over). The header has
        // already promised declaredCount samples, so silence fills the rest and the pipe stays in
        // step; the caller must drop the reply.
        internal static bool StreamSegments(Int16SegmentWriter writer, int declaredCount, Stream stream, byte[] scratch)
        {
            long emitted = 0;
            int samplesPerCopy = scratch.Length / 2;
            Action<short[], int, int> emit = delegate(short[] segment, int offset, int count)
            {
                // Reject an out-of-range or over-emitting segment BEFORE any of its bytes
                // reach the pipe: excess bytes would desync the frame the worker is reading.
                if (count < 0 || offset < 0 || segment == null || offset > segment.Length - count
                    || emitted + count > declaredCount)
                    throw new InvalidDataException("Int16 segment writer emitted an out-of-range or excess segment.");
                int done = 0;
                while (done < count)
                {
                    int batch = Math.Min(samplesPerCopy, count - done);
                    Buffer.BlockCopy(segment, (offset + done) * 2, scratch, 0, batch * 2);
                    stream.Write(scratch, 0, batch * 2);
                    done += batch;
                }
                emitted += count;
            };
            try { writer(emit); }
            catch (OperationCanceledException)
            {
                Array.Clear(scratch, 0, scratch.Length);
                for (long left = declaredCount - emitted; left > 0; left -= samplesPerCopy)
                    stream.Write(scratch, 0, (int)Math.Min(samplesPerCopy, left) * 2);
                return false;
            }
            if (emitted != declaredCount)
                throw new ProtocolException("Int16 segment writer emitted " + emitted + " samples; expected " + declaredCount + ".");
            return true;
        }

        internal static void StreamSlice(short[] pcm16, int offset, int count, Stream stream, byte[] scratch)
        {
            ValidateSlice(pcm16, offset, count);
            int samplesPerCopy = scratch.Length / 2;
            int done = 0;
            while (done < count)
            {
                int batch = Math.Min(samplesPerCopy, count - done);
                Buffer.BlockCopy(pcm16, (offset + done) * 2, scratch, 0, batch * 2);
                stream.Write(scratch, 0, batch * 2);
                done += batch;
            }
        }
    }

    public sealed class AsrException : Exception
    {
        public AsrException(AsrError code, string message) : base(message) { Code = code; }
        public AsrError Code { get; private set; }
    }

    public sealed class ProtocolException : Exception
    {
        public ProtocolException(string message) : base(message) { }
    }

    internal static class MessageType
    {
        internal const byte Hello = 0x01;
        internal const byte Load = 0x02;
        internal const byte Transcribe = 0x03;
        internal const byte Cancel = 0x04;
        internal const byte Unload = 0x05;
        internal const byte Status = 0x06;
        internal const byte Shutdown = 0x07;
        internal const byte Diarize = 0x08;
        internal const byte Preview = 0x09;
        internal const byte StreamBegin = 0x0A;
        internal const byte StreamFeed = 0x0B;
        internal const byte StreamFinalize = 0x0C;
        internal const byte StreamReset = 0x0D;

        internal const byte HelloReply = 0x81;
        internal const byte LoadReply = 0x82;
        internal const byte TranscribeReply = 0x83;
        internal const byte UnloadReply = 0x85;
        internal const byte StatusReply = 0x86;
        internal const byte ShutdownReply = 0x87;
        internal const byte DiarizeReply = 0x88;
        internal const byte PreviewReply = 0x89;
        internal const byte StreamBeginReply = 0x8A;
        internal const byte StreamFeedReply = 0x8B;
        internal const byte StreamFinalizeReply = 0x8C;
        internal const byte StreamResetReply = 0x8D;
        internal const byte ErrorReply = 0x8F;
    }

    public sealed class Frame
    {
        public Frame(byte type, byte[] payload) { Type = type; Payload = payload ?? new byte[0]; }
        public byte Type { get; private set; }
        public byte[] Payload { get; private set; }
    }

    // Frame = u32 little-endian length (type byte + payload) | u8 type | payload.
    public static class FrameIo
    {
        public const int MaxFrameBytes = 64 * 1024 * 1024;

        public static void Write(Stream stream, Frame frame)
        {
            int payloadLen = frame.Payload.Length;
            int length = payloadLen + 1;
            if (length > MaxFrameBytes) throw new ProtocolException("Frame is larger than the protocol limit.");
            if (payloadLen <= 4096)
            {
                byte[] buffer = new byte[4 + length];
                buffer[0] = (byte)length;
                buffer[1] = (byte)(length >> 8);
                buffer[2] = (byte)(length >> 16);
                buffer[3] = (byte)(length >> 24);
                buffer[4] = frame.Type;
                if (payloadLen > 0) Buffer.BlockCopy(frame.Payload, 0, buffer, 5, payloadLen);
                stream.Write(buffer, 0, buffer.Length);
            }
            else
            {
                byte[] header = new byte[5];
                header[0] = (byte)length;
                header[1] = (byte)(length >> 8);
                header[2] = (byte)(length >> 16);
                header[3] = (byte)(length >> 24);
                header[4] = frame.Type;
                stream.Write(header, 0, 5);
                stream.Write(frame.Payload, 0, payloadLen);
            }
            stream.Flush();
        }

        // Returns null on a clean end of stream before a frame starts.
        public static Frame Read(Stream stream)
        {
            byte[] header = new byte[5];
            int got = ReadFully(stream, header, 0, 4);
            if (got == 0) return null;
            if (got < 4) throw new ProtocolException("Stream ended inside a frame header.");
            int length = header[0] | (header[1] << 8) | (header[2] << 16) | (header[3] << 24);
            if (length < 1 || length > MaxFrameBytes) throw new ProtocolException("Frame length is out of range.");
            if (ReadFully(stream, header, 4, 1) < 1) throw new ProtocolException("Stream ended inside a frame body.");
            byte type = header[4];
            int payloadLen = length - 1;
            byte[] payload = payloadLen == 0 ? EmptyBytes : new byte[payloadLen];
            if (payloadLen > 0 && ReadFully(stream, payload, 0, payloadLen) < payloadLen)
                throw new ProtocolException("Stream ended inside a frame body.");
            return new Frame(type, payload);
        }

        private static readonly byte[] EmptyBytes = new byte[0];

        private static int ReadFully(Stream stream, byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, offset + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }
    }

    internal sealed class PayloadWriter
    {
        private readonly MemoryStream buffer = new MemoryStream();
        private readonly BinaryWriter writer;
        internal PayloadWriter() { writer = new BinaryWriter(buffer, Encoding.UTF8); }
        internal PayloadWriter U8(int v) { writer.Write((byte)v); return this; }
        internal PayloadWriter Bool(bool v) { writer.Write((byte)(v ? 1 : 0)); return this; }
        internal PayloadWriter I32(int v) { writer.Write(v); return this; }
        internal PayloadWriter U32(uint v) { writer.Write(v); return this; }
        internal PayloadWriter I64(long v) { writer.Write(v); return this; }
        internal PayloadWriter U64(ulong v) { writer.Write(v); return this; }
        internal PayloadWriter F64(double v) { writer.Write(v); return this; }
        internal PayloadWriter Str(string v)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(v ?? "");
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
            return this;
        }
        internal PayloadWriter Bytes(byte[] v)
        {
            writer.Write((uint)v.Length);
            writer.Write(v);
            return this;
        }
        internal PayloadWriter Strings(IList<string> values)
        {
            int count = values == null ? 0 : values.Count;
            writer.Write((uint)count);
            for (int i = 0; i < count; i++) Str(values[i]);
            return this;
        }
        internal Frame ToFrame(byte type) { writer.Flush(); return new Frame(type, buffer.ToArray()); }
    }

    internal sealed class PayloadReader
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly byte[] data;
        private int position;
        internal PayloadReader(Frame frame) { data = frame.Payload; }
        internal byte[] BufferRef { get { return data; } }
        internal bool HasRemaining { get { return position < data.Length; } }

        private void Need(int count)
        {
            if (count < 0 || data.Length - position < count) throw new ProtocolException("Payload is truncated.");
        }
        internal byte U8() { Need(1); return data[position++]; }
        internal bool Bool()
        {
            byte v = U8();
            if (v > 1) throw new ProtocolException("Boolean field is not 0 or 1.");
            return v == 1;
        }
        internal int I32() { Need(4); int v = BitConverter.ToInt32(data, position); position += 4; return v; }
        internal uint U32() { Need(4); uint v = BitConverter.ToUInt32(data, position); position += 4; return v; }
        internal long I64() { Need(8); long v = BitConverter.ToInt64(data, position); position += 8; return v; }
        internal ulong U64() { Need(8); ulong v = BitConverter.ToUInt64(data, position); position += 8; return v; }
        internal double F64() { Need(8); double v = BitConverter.ToDouble(data, position); position += 8; return v; }
        internal string Str()
        {
            uint length = U32();
            if (length > (uint)(data.Length - position)) throw new ProtocolException("String length exceeds the payload.");
            string v;
            try { v = StrictUtf8.GetString(data, position, (int)length); }
            catch (ArgumentException) { throw new ProtocolException("String is not valid UTF-8."); }
            position += (int)length;
            return v;
        }
        internal int SkipBytesSlice(out int byteLength)
        {
            uint length = U32();
            if (length > (uint)(data.Length - position)) throw new ProtocolException("Byte field exceeds the payload.");
            int offset = position;
            byteLength = (int)length;
            position += (int)length;
            return offset;
        }
        internal byte[] Bytes()
        {
            uint length = U32();
            if (length > (uint)(data.Length - position)) throw new ProtocolException("Byte field exceeds the payload.");
            byte[] v = new byte[length];
            Buffer.BlockCopy(data, position, v, 0, (int)length);
            position += (int)length;
            return v;
        }
        internal string[] Strings(int max)
        {
            uint count = U32();
            if (count > (uint)max) throw new ProtocolException("Too many strings in a list.");
            string[] v = new string[count];
            for (int i = 0; i < v.Length; i++) v[i] = Str();
            return v;
        }
        internal T Enum<T>(int max)
        {
            byte v = U8();
            if (v > max) throw new ProtocolException("Enum value out of range.");
            return (T)(object)(int)v;
        }
        internal void End()
        {
            if (position != data.Length) throw new ProtocolException("Payload has trailing bytes.");
        }
    }

    // ---- Requests -------------------------------------------------------------------------

    public sealed class HelloRequest
    {
        public const uint CurrentVersion = 1;
        public uint ProtocolVersion;
        public string RuntimeDirectory;   // absolute directory holding transcribe.dll and contract.json
        public uint IdleExitSeconds;      // worker exits after this long without a request (0 = worker default)

        internal Frame Encode()
        {
            return new PayloadWriter().U32(ProtocolVersion).Str(RuntimeDirectory).U32(IdleExitSeconds).ToFrame(MessageType.Hello);
        }
        internal static HelloRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            HelloRequest m = new HelloRequest();
            m.ProtocolVersion = r.U32(); m.RuntimeDirectory = r.Str(); m.IdleExitSeconds = r.U32();
            r.End();
            return m;
        }
    }

    public sealed class AsrLoadRequest
    {
        public string ModelPath;
        public AsrBackend Backend;
        public int Threads;                 // 0 = min(cores / 2, 6)
        public AsrStyle Style;
        public AsrTimestamps Timestamps;
        public uint MemoryLimitMB;          // 0 = default by model size (3584 for > 1 GiB files, else 1536)
        public byte MaxSystemRamPercent;    // 0 = 90
        public bool AllowCpuFallback = true;
        public bool IntegratedGpu;          // unified-memory iGPU; trailing wire bool, default false
        public string VadModelPath;         // optional Silero VAD model; trailing wire string, null/empty = none

        internal Frame Encode()
        {
            return new PayloadWriter().Str(ModelPath).U8((int)Backend).I32(Threads).U8((int)Style).U8((int)Timestamps)
                .U32(MemoryLimitMB).U8(MaxSystemRamPercent).Bool(AllowCpuFallback).Bool(IntegratedGpu).Str(VadModelPath).ToFrame(MessageType.Load);
        }
        internal static AsrLoadRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrLoadRequest m = new AsrLoadRequest();
            m.ModelPath = r.Str(); m.Backend = r.Enum<AsrBackend>(1); m.Threads = r.I32();
            m.Style = r.Enum<AsrStyle>(1); m.Timestamps = r.Enum<AsrTimestamps>(1);
            m.MemoryLimitMB = r.U32(); m.MaxSystemRamPercent = r.U8(); m.AllowCpuFallback = r.Bool();
            m.IntegratedGpu = r.HasRemaining && r.Bool();   // absent on legacy payloads = false
            m.VadModelPath = r.HasRemaining ? r.Str() : null;   // absent on legacy payloads = no VAD model
            r.End();
            if (m.Threads < 0 || m.Threads > 256) throw new ProtocolException("Thread count out of range.");
            if (m.MaxSystemRamPercent > 99) throw new ProtocolException("RAM percent out of range.");
            return m;
        }

        public AsrLoadRequest Clone() { return (AsrLoadRequest)MemberwiseClone(); }

        internal bool SameAs(AsrLoadRequest other)
        {
            return other != null && String.Equals(ModelPath, other.ModelPath, StringComparison.OrdinalIgnoreCase)
                && Backend == other.Backend && Threads == other.Threads && Style == other.Style && Timestamps == other.Timestamps
                && MemoryLimitMB == other.MemoryLimitMB && MaxSystemRamPercent == other.MaxSystemRamPercent
                && AllowCpuFallback == other.AllowCpuFallback && IntegratedGpu == other.IntegratedGpu
                && String.Equals(VadModelPath ?? "", other.VadModelPath ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed class TranscribeRequest
    {
        public const int SampleRate = 16000;
        public const int MaxSamples = SampleRate * 600; // 10 minutes per request
        public ulong Id;
        public float[] Pcm;              // decoded samples, 16 kHz mono
        public AsrPcmFormat WireFormat;  // how the samples travel
        // Direct Int16 sources (wire format forced to Int16 when set; segments win over the
        // array, which wins over Pcm): no float samples and no combined short[] are allocated.
        public short[] Pcm16;
        public int Pcm16Offset;
        public int Pcm16Count;
        public Int16SegmentWriter Pcm16Segments;
        internal bool Superseded;                 // set by WriteTo: the segment writer's take ended while the frame was going out
        public int Pcm16SegmentSampleCount;
        public string[] Vocabulary;
        // Per-run overrides (worker and client are the same binary): when HasOverrides is set the
        // worker applies Style/Timestamps to this run only, without reloading the model.
        public bool HasOverrides;
        public AsrStyle Style;
        public AsrTimestamps Timestamps;

        internal int WireSampleCount()
        {
            return Int16PcmWire.ResolveCount(Pcm, Pcm16, Pcm16Offset, Pcm16Count, Pcm16Segments, Pcm16SegmentSampleCount);
        }

        internal AsrPcmFormat EffectiveWireFormat()
        {
            return Int16PcmWire.ResolveFormat(WireFormat, Pcm16, Pcm16Segments);
        }

        internal Frame Encode()
        {
            int count = WireSampleCount();
            AsrPcmFormat format = EffectiveWireFormat();
            int width = format == AsrPcmFormat.Int16 ? 2 : 4;
            int pcmBytes = count * width;
            string[] vocab = Vocabulary;
            int vocabCount = vocab == null ? 0 : vocab.Length;
            long totalPayload = 21L + pcmBytes + 4L + 3L;
            for (int i = 0; i < vocabCount; i++)
                totalPayload += 4L + Encoding.UTF8.GetByteCount(vocab[i] ?? "");
            if (totalPayload + 1 > FrameIo.MaxFrameBytes)
                throw new ProtocolException("Frame is larger than the protocol limit.");

            byte[] payload = new byte[(int)totalPayload];
            int pos = 0;
            WriteU64(payload, ref pos, Id);
            payload[pos++] = (byte)format;
            WriteU32(payload, ref pos, SampleRate);
            WriteU32(payload, ref pos, (uint)count);
            WriteU32(payload, ref pos, (uint)pcmBytes);
            if (Pcm16Segments != null)
            {
                Int16PcmWire.CopySegmentsToBytes(Pcm16Segments, count, payload, pos);
            }
            else if (Pcm16 != null)
            {
                int sliceCount = Int16PcmWire.EffectiveSliceCount(Pcm16, Pcm16Offset, Pcm16Count);
                Int16PcmWire.ValidateSlice(Pcm16, Pcm16Offset, sliceCount);
                if (pcmBytes > 0) Buffer.BlockCopy(Pcm16, Pcm16Offset * 2, payload, pos, pcmBytes);
            }
            else if (format == AsrPcmFormat.Int16)
            {
                ConvertFloatsToInt16Bytes(Pcm, 0, count, payload, pos);
            }
            else if (pcmBytes > 0)
            {
                Buffer.BlockCopy(Pcm, 0, payload, pos, pcmBytes);
            }
            pos += pcmBytes;
            WriteU32(payload, ref pos, (uint)vocabCount);
            for (int i = 0; i < vocabCount; i++)
            {
                string term = vocab[i] ?? "";
                int byteLen = Encoding.UTF8.GetByteCount(term);
                WriteU32(payload, ref pos, (uint)byteLen);
                if (byteLen > 0)
                {
                    Encoding.UTF8.GetBytes(term, 0, term.Length, payload, pos);
                    pos += byteLen;
                }
            }
            payload[pos++] = (byte)(HasOverrides ? 1 : 0);
            payload[pos++] = (byte)Style;
            payload[pos++] = (byte)Timestamps;
            return new Frame(MessageType.Transcribe, payload);
        }

        // Streams the Transcribe frame directly to the pipe in 64 KB chunks through the shared
        // per-thread scratch buffer, without allocating large intermediate copies of the PCM.
        internal void WriteTo(Stream stream)
        {
            int count = WireSampleCount();
            AsrPcmFormat format = EffectiveWireFormat();
            int width = format == AsrPcmFormat.Int16 ? 2 : 4;
            long pcmBytes = (long)count * width;
            string[] vocab = Vocabulary;
            int vocabCount = vocab == null ? 0 : vocab.Length;
            long payloadLen = 21L + pcmBytes + 4L + 3L;
            for (int i = 0; i < vocabCount; i++)
                payloadLen += 4L + Encoding.UTF8.GetByteCount(vocab[i] ?? "");
            long frameLen = payloadLen + 1L;
            if (frameLen > FrameIo.MaxFrameBytes)
                throw new ProtocolException("Frame is larger than the protocol limit.");

            byte[] buf = WireScratch.Get();
            int pos = 0;
            WriteU32(buf, ref pos, (uint)frameLen);
            buf[pos++] = MessageType.Transcribe;
            WriteU64(buf, ref pos, Id);
            buf[pos++] = (byte)format;
            WriteU32(buf, ref pos, SampleRate);
            WriteU32(buf, ref pos, (uint)count);
            WriteU32(buf, ref pos, (uint)pcmBytes);
            stream.Write(buf, 0, pos);

            if (Pcm16Segments != null)
            {
                Superseded = !Int16PcmWire.StreamSegments(Pcm16Segments, count, stream, buf);
            }
            else if (Pcm16 != null)
            {
                int sliceCount = Int16PcmWire.EffectiveSliceCount(Pcm16, Pcm16Offset, Pcm16Count);
                Int16PcmWire.StreamSlice(Pcm16, Pcm16Offset, sliceCount, stream, buf);
            }
            else
            {
                int samplesPerChunk = buf.Length / width;
                int sampleOffset = 0;
                while (sampleOffset < count)
                {
                    int batch = Math.Min(samplesPerChunk, count - sampleOffset);
                    int batchBytes = batch * width;
                    if (format == AsrPcmFormat.Int16)
                    {
                        ConvertFloatsToInt16Bytes(Pcm, sampleOffset, batch, buf, 0);
                    }
                    else
                    {
                        Buffer.BlockCopy(Pcm, sampleOffset * 4, buf, 0, batchBytes);
                    }
                    stream.Write(buf, 0, batchBytes);
                    sampleOffset += batch;
                }
            }

            pos = 0;
            WriteU32(buf, ref pos, (uint)vocabCount);
            for (int i = 0; i < vocabCount; i++)
            {
                string term = vocab[i] ?? "";
                int byteLen = Encoding.UTF8.GetByteCount(term);
                if (pos + 4 + byteLen > buf.Length)
                {
                    if (pos > 0) { stream.Write(buf, 0, pos); pos = 0; }
                    if (4 + byteLen > buf.Length)
                    {
                        byte[] big = new byte[4 + byteLen];
                        int bp = 0;
                        WriteU32(big, ref bp, (uint)byteLen);
                        Encoding.UTF8.GetBytes(term, 0, term.Length, big, 4);
                        stream.Write(big, 0, big.Length);
                        continue;
                    }
                }
                WriteU32(buf, ref pos, (uint)byteLen);
                if (byteLen > 0)
                {
                    Encoding.UTF8.GetBytes(term, 0, term.Length, buf, pos);
                    pos += byteLen;
                }
            }
            if (pos + 3 > buf.Length) { stream.Write(buf, 0, pos); pos = 0; }
            buf[pos++] = (byte)(HasOverrides ? 1 : 0);
            buf[pos++] = (byte)Style;
            buf[pos++] = (byte)Timestamps;
            if (pos > 0) stream.Write(buf, 0, pos);
            stream.Flush();
        }

        internal static void WriteU32(byte[] dst, ref int pos, uint v)
        {
            dst[pos++] = (byte)v;
            dst[pos++] = (byte)(v >> 8);
            dst[pos++] = (byte)(v >> 16);
            dst[pos++] = (byte)(v >> 24);
        }

        internal static void WriteU64(byte[] dst, ref int pos, ulong v)
        {
            dst[pos++] = (byte)v;
            dst[pos++] = (byte)(v >> 8);
            dst[pos++] = (byte)(v >> 16);
            dst[pos++] = (byte)(v >> 24);
            dst[pos++] = (byte)(v >> 32);
            dst[pos++] = (byte)(v >> 40);
            dst[pos++] = (byte)(v >> 48);
            dst[pos++] = (byte)(v >> 56);
        }

        internal static void WriteI64(byte[] dst, ref int pos, long v)
        {
            WriteU64(dst, ref pos, (ulong)v);
        }

        internal static void ConvertFloatsToInt16Bytes(float[] pcm, int sampleOffset, int count, byte[] dst, int dstOffset)
        {
            int end = sampleOffset + count;
            int b = dstOffset;
            for (int i = sampleOffset; i < end; i++, b += 2)
            {
                float v = pcm[i] * 32768f;
                short s = v >= 32767f ? (short)32767 : v <= -32768f ? (short)-32768 : (short)Math.Round(v);
                dst[b] = (byte)s;
                dst[b + 1] = (byte)(s >> 8);
            }
        }

        internal static TranscribeRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            TranscribeRequest m = new TranscribeRequest();
            m.Id = r.U64();
            m.WireFormat = r.Enum<AsrPcmFormat>(1);
            uint rate = r.U32();
            uint count = r.U32();
            int byteLen;
            int pcmOffset = r.SkipBytesSlice(out byteLen);
            m.Vocabulary = r.Strings(1024);
            m.HasOverrides = r.Bool();
            m.Style = r.Enum<AsrStyle>(1);
            m.Timestamps = r.Enum<AsrTimestamps>(1);
            r.End();
            if (rate != SampleRate) throw new ProtocolException("Only 16 kHz audio is accepted.");
            if (count > MaxSamples) throw new ProtocolException("Audio is longer than the per-request limit.");
            int width = m.WireFormat == AsrPcmFormat.Int16 ? 2 : 4;
            if ((long)count * width != byteLen) throw new ProtocolException("Sample count does not match the audio bytes.");
            m.Pcm = new float[count];
            byte[] payload = r.BufferRef;
            if (width == 4)
            {
                if (byteLen > 0) Buffer.BlockCopy(payload, pcmOffset, m.Pcm, 0, byteLen);
                float[] pcm = m.Pcm;
                for (int i = 0; i < pcm.Length; i++)
                    if (Single.IsNaN(pcm[i]) || Single.IsInfinity(pcm[i])) throw new ProtocolException("Audio contains NaN or infinity.");
            }
            else
            {
                const float Inv32768 = 1f / 32768f;
                float[] pcm = m.Pcm;
                for (int i = 0, b = pcmOffset; i < pcm.Length; i++, b += 2)
                    pcm[i] = (short)(payload[b] | (payload[b + 1] << 8)) * Inv32768;
            }
            return m;
        }
    }

    internal static class SimpleRequest
    {
        internal static Frame Cancel(ulong id) { return new PayloadWriter().U64(id).ToFrame(MessageType.Cancel); }
        internal static Frame IdFrame(byte type, ulong id) { return new PayloadWriter().U64(id).ToFrame(type); }
        // StreamFinalize carries a trailing request id on new clients (empty on legacy = 0).
        internal static ulong DecodeOptionalId(Frame f)
        {
            if (f.Payload == null || f.Payload.Length == 0) return 0;
            if (f.Payload.Length != 8) throw new ProtocolException("Request id payload is malformed.");
            return BitConverter.ToUInt64(f.Payload, 0);
        }
        internal static ulong DecodeCancel(Frame f) { PayloadReader r = new PayloadReader(f); ulong id = r.U64(); r.End(); return id; }
        internal static Frame Empty(byte type) { return new Frame(type, new byte[0]); }
        internal static void DecodeEmpty(Frame f) { new PayloadReader(f).End(); }
    }

    // Live-preview request carrying a rolling audio window (<= 30 s) and its take-relative offset.
    public sealed class PreviewRequest
    {
        public const int MaxSamples = TranscribeRequest.SampleRate * 30;
        public ulong Id;
        public ulong Revision;
        public long WindowStartMs;
        public float[] Pcm;
        public AsrPcmFormat WireFormat;
        // Direct Int16 sources (wire format forced to Int16 when set; segments win over the
        // array, which wins over Pcm): no float samples and no combined short[] are allocated.
        public short[] Pcm16;
        public int Pcm16Offset;
        public int Pcm16Count;
        public Int16SegmentWriter Pcm16Segments;
        internal bool Superseded;                 // set by WriteTo: the segment writer's take ended while the frame was going out
        public int Pcm16SegmentSampleCount;
        public string[] Vocabulary;
        // Trailing wire fields (absent on legacy payloads = false / 0): BypassVad forces a real
        // decode even when Silero VAD would short-circuit silence (Vulkan shader warm-up);
        // StyleOverride 0 = loaded style, 1 = Clean, 2 = Verbatim for this preview only.
        public bool BypassVad;
        public byte StyleOverride;

        internal int WireSampleCount()
        {
            return Int16PcmWire.ResolveCount(Pcm, Pcm16, Pcm16Offset, Pcm16Count, Pcm16Segments, Pcm16SegmentSampleCount);
        }

        internal AsrPcmFormat EffectiveWireFormat()
        {
            return Int16PcmWire.ResolveFormat(WireFormat, Pcm16, Pcm16Segments);
        }

        internal Frame Encode()
        {
            int count = WireSampleCount();
            AsrPcmFormat format = EffectiveWireFormat();
            int width = format == AsrPcmFormat.Int16 ? 2 : 4;
            int pcmBytes = count * width;
            byte[] pcmData = new byte[pcmBytes];
            if (Pcm16Segments != null)
            {
                Int16PcmWire.CopySegmentsToBytes(Pcm16Segments, count, pcmData, 0);
            }
            else if (Pcm16 != null)
            {
                int sliceCount = Int16PcmWire.EffectiveSliceCount(Pcm16, Pcm16Offset, Pcm16Count);
                Int16PcmWire.ValidateSlice(Pcm16, Pcm16Offset, sliceCount);
                if (pcmBytes > 0) Buffer.BlockCopy(Pcm16, Pcm16Offset * 2, pcmData, 0, pcmBytes);
            }
            else if (format == AsrPcmFormat.Int16)
            {
                for (int i = 0, b = 0; i < count; i++, b += 2)
                {
                    float v = Pcm[i] * 32768f;
                    short s = v >= 32767f ? (short)32767 : v <= -32768f ? (short)-32768 : (short)Math.Round(v);
                    pcmData[b] = (byte)s;
                    pcmData[b + 1] = (byte)(s >> 8);
                }
            }
            else if (pcmBytes > 0)
            {
                Buffer.BlockCopy(Pcm, 0, pcmData, 0, pcmBytes);
            }
            return new PayloadWriter()
                .U64(Id)
                .U64(Revision)
                .I64(WindowStartMs)
                .U8((int)format)
                .U32(TranscribeRequest.SampleRate)
                .U32((uint)count)
                .Bytes(pcmData)
                .Strings(Vocabulary)
                .Bool(BypassVad)
                .U8(StyleOverride)
                .ToFrame(MessageType.Preview);
        }

        // Streams the Preview frame directly to the pipe in 64 KB chunks through the shared
        // per-thread scratch buffer (byte-identical to FrameIo.Write(Encode())), avoiding a
        // per-tick 160-320 KB allocation.
        internal void WriteTo(Stream stream)
        {
            int count = WireSampleCount();
            AsrPcmFormat format = EffectiveWireFormat();
            int width = format == AsrPcmFormat.Int16 ? 2 : 4;
            long pcmBytes = (long)count * width;
            string[] vocab = Vocabulary;
            int vocabCount = vocab == null ? 0 : vocab.Length;
            long payloadLen = 8L + 8L + 8L + 1L + 4L + 4L + 4L + pcmBytes + 4L + 2L;   // + BypassVad bool + StyleOverride byte
            for (int i = 0; i < vocabCount; i++)
                payloadLen += 4L + Encoding.UTF8.GetByteCount(vocab[i] ?? "");
            long frameLen = payloadLen + 1L;
            if (frameLen > FrameIo.MaxFrameBytes)
                throw new ProtocolException("Frame is larger than the protocol limit.");

            byte[] buf = WireScratch.Get();
            int pos = 0;
            TranscribeRequest.WriteU32(buf, ref pos, (uint)frameLen);
            buf[pos++] = MessageType.Preview;
            TranscribeRequest.WriteU64(buf, ref pos, Id);
            TranscribeRequest.WriteU64(buf, ref pos, Revision);
            TranscribeRequest.WriteI64(buf, ref pos, WindowStartMs);
            buf[pos++] = (byte)format;
            TranscribeRequest.WriteU32(buf, ref pos, TranscribeRequest.SampleRate);
            TranscribeRequest.WriteU32(buf, ref pos, (uint)count);
            TranscribeRequest.WriteU32(buf, ref pos, (uint)pcmBytes);
            stream.Write(buf, 0, pos);

            if (Pcm16Segments != null)
            {
                Superseded = !Int16PcmWire.StreamSegments(Pcm16Segments, count, stream, buf);
            }
            else if (Pcm16 != null)
            {
                int sliceCount = Int16PcmWire.EffectiveSliceCount(Pcm16, Pcm16Offset, Pcm16Count);
                Int16PcmWire.StreamSlice(Pcm16, Pcm16Offset, sliceCount, stream, buf);
            }
            else
            {
                int samplesPerChunk = buf.Length / width;
                int sampleOffset = 0;
                while (sampleOffset < count)
                {
                    int batch = Math.Min(samplesPerChunk, count - sampleOffset);
                    int batchBytes = batch * width;
                    if (format == AsrPcmFormat.Int16)
                        TranscribeRequest.ConvertFloatsToInt16Bytes(Pcm, sampleOffset, batch, buf, 0);
                    else
                        Buffer.BlockCopy(Pcm, sampleOffset * 4, buf, 0, batchBytes);
                    stream.Write(buf, 0, batchBytes);
                    sampleOffset += batch;
                }
            }

            pos = 0;
            TranscribeRequest.WriteU32(buf, ref pos, (uint)vocabCount);
            for (int i = 0; i < vocabCount; i++)
            {
                string term = vocab[i] ?? "";
                int byteLen = Encoding.UTF8.GetByteCount(term);
                if (pos + 4 + byteLen > buf.Length)
                {
                    if (pos > 0) { stream.Write(buf, 0, pos); pos = 0; }
                    if (4 + byteLen > buf.Length)
                    {
                        byte[] big = new byte[4 + byteLen];
                        int bp = 0;
                        TranscribeRequest.WriteU32(big, ref bp, (uint)byteLen);
                        Encoding.UTF8.GetBytes(term, 0, term.Length, big, 4);
                        stream.Write(big, 0, big.Length);
                        continue;
                    }
                }
                TranscribeRequest.WriteU32(buf, ref pos, (uint)byteLen);
                if (byteLen > 0)
                {
                    Encoding.UTF8.GetBytes(term, 0, term.Length, buf, pos);
                    pos += byteLen;
                }
            }
            if (pos + 2 > buf.Length) { stream.Write(buf, 0, pos); pos = 0; }
            buf[pos++] = (byte)(BypassVad ? 1 : 0);
            buf[pos++] = StyleOverride;
            if (pos > 0) stream.Write(buf, 0, pos);
            stream.Flush();
        }

        internal static PreviewRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            PreviewRequest m = new PreviewRequest();
            m.Id = r.U64();
            m.Revision = r.U64();
            m.WindowStartMs = r.I64();
            m.WireFormat = r.Enum<AsrPcmFormat>(1);
            uint rate = r.U32();
            uint count = r.U32();
            int byteLen;
            int pcmOffset = r.SkipBytesSlice(out byteLen);
            m.Vocabulary = r.Strings(1024);
            m.BypassVad = r.HasRemaining && r.Bool();   // absent on legacy payloads = false
            m.StyleOverride = r.HasRemaining ? r.U8() : (byte)0;   // absent on legacy payloads = loaded style
            r.End();
            if (m.StyleOverride > 2) throw new ProtocolException("Preview style override out of range.");
            if (m.WindowStartMs < 0) throw new ProtocolException("Window start offset cannot be negative.");
            if (rate != TranscribeRequest.SampleRate) throw new ProtocolException("Only 16 kHz audio is accepted.");
            if (count > MaxSamples) throw new ProtocolException("Preview audio exceeds the 30-second limit.");
            int width = m.WireFormat == AsrPcmFormat.Int16 ? 2 : 4;
            if ((long)count * width != byteLen) throw new ProtocolException("Sample count does not match the audio bytes.");
            m.Pcm = new float[count];
            byte[] payload = r.BufferRef;
            if (width == 4)
            {
                if (byteLen > 0) Buffer.BlockCopy(payload, pcmOffset, m.Pcm, 0, byteLen);
                float[] pcm = m.Pcm;
                for (int i = 0; i < pcm.Length; i++)
                    if (Single.IsNaN(pcm[i]) || Single.IsInfinity(pcm[i])) throw new ProtocolException("Audio contains NaN or infinity.");
            }
            else
            {
                const float Inv32768 = 1f / 32768f;
                float[] pcm = m.Pcm;
                for (int i = 0, b = pcmOffset; i < pcm.Length; i++, b += 2)
                    pcm[i] = (short)(payload[b] | (payload[b + 1] << 8)) * Inv32768;
            }
            return m;
        }
    }

    public sealed class AsrPreviewResult
    {
        public ulong Id;
        public ulong Revision;
        public long WindowStartMs;
        public AsrError Error;
        public string Message;
        public string Text;
        public bool Aborted;
        public double RunMs;
        public double EncodeMs;
        public double AudioMs;
        public double MelMs;
        public double DecodeMs;
        public AsrWord[] Words;
        // Silero VAD feedback (trailing wire fields; defaults false/false/0 for legacy workers).
        public bool VadUsed;
        public bool VadHasSpeech;
        public long VadTrailingSilenceMs;
        public long LeftOutMs;   // set by the app: how much of a pause the window left out
        public bool Ok { get { return Error == AsrError.Ok; } }

        internal Frame Encode()
        {
            PayloadWriter w = new PayloadWriter()
                .U64(Id).U64(Revision).I64(WindowStartMs)
                .I32((int)Error).Str(Message).Str(Text).Bool(Aborted)
                .F64(RunMs).F64(EncodeMs).F64(AudioMs);
            int count = Words == null ? 0 : Words.Length;
            w.U32((uint)count);
            for (int i = 0; i < count; i++) w.I64(Words[i].StartMs).I64(Words[i].EndMs).Str(Words[i].Text);
            w.F64(MelMs).F64(DecodeMs).Bool(VadUsed).Bool(VadHasSpeech).I64(VadTrailingSilenceMs);
            return w.ToFrame(MessageType.PreviewReply);
        }

        internal static AsrPreviewResult Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrPreviewResult m = new AsrPreviewResult();
            m.Id = r.U64(); m.Revision = r.U64(); m.WindowStartMs = r.I64();
            m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.Text = r.Str(); m.Aborted = r.Bool();
            m.RunMs = r.F64(); m.EncodeMs = r.F64(); m.AudioMs = r.F64();
            uint count = r.U32();
            if (count > 1000000) throw new ProtocolException("Too many words.");
            m.Words = new AsrWord[count];
            for (int i = 0; i < m.Words.Length; i++)
            {
                AsrWord word = new AsrWord();
                word.StartMs = r.I64(); word.EndMs = r.I64(); word.Text = r.Str();
                m.Words[i] = word;
            }
            m.MelMs = r.F64(); m.DecodeMs = r.F64();
            if (r.HasRemaining)
            {
                m.VadUsed = r.Bool(); m.VadHasSpeech = r.Bool(); m.VadTrailingSilenceMs = r.I64();
            }
            r.End();
            return m;
        }

        internal static AsrPreviewResult Failure(ulong id, ulong revision, long windowStartMs, AsrError error, string message)
        {
            AsrPreviewResult m = new AsrPreviewResult();
            m.Id = id; m.Revision = revision; m.WindowStartMs = windowStartMs;
            m.Error = error; m.Message = message ?? ""; m.Text = ""; m.Words = new AsrWord[0];
            return m;
        }

        internal AsrPreviewResult WithAborted() { Aborted = true; return this; }
    }

    // ---- Native streaming (transcribe_stream_*) ---------------------------------------------

    // Defaults are the optimal family values; the engine only applies a knob when
    // transcribe_model_accepts_ext_kind accepts its kind for the loaded model.
    public sealed class StreamBeginRequest
    {
        public ulong Id;
        public bool HasOverrides = true;
        public AsrStyle Style;
        public AsrTimestamps Timestamps;
        public string[] Vocabulary;
        public int AttContextRight = 6;               // PKST (nemotron): 480 ms lookahead; -1 = model default
        public int BufferedLeftMs = 5600;             // PKBS (parakeet-unified)
        public int BufferedChunkMs = 320;             // PKBS: fast 320 ms streaming
        public int BufferedRightMs = 320;             // PKBS
        public int MoonshineMinDecodeIntervalMs = 120; // MSST

        internal Frame Encode()
        {
            return new PayloadWriter().U64(Id).Bool(HasOverrides).U8((int)Style).U8((int)Timestamps)
                .Strings(Vocabulary).I32(AttContextRight).I32(BufferedLeftMs).I32(BufferedChunkMs)
                .I32(BufferedRightMs).I32(MoonshineMinDecodeIntervalMs).ToFrame(MessageType.StreamBegin);
        }
        internal static StreamBeginRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            StreamBeginRequest m = new StreamBeginRequest();
            m.Id = r.U64(); m.HasOverrides = r.Bool(); m.Style = r.Enum<AsrStyle>(1); m.Timestamps = r.Enum<AsrTimestamps>(1);
            m.Vocabulary = r.Strings(1024);
            m.AttContextRight = r.I32(); m.BufferedLeftMs = r.I32(); m.BufferedChunkMs = r.I32();
            m.BufferedRightMs = r.I32(); m.MoonshineMinDecodeIntervalMs = r.I32();
            r.End();
            if (m.AttContextRight < -1 || m.BufferedLeftMs < -1 || m.BufferedChunkMs < -1
                || m.BufferedRightMs < -1 || m.MoonshineMinDecodeIntervalMs < -1)
                throw new ProtocolException("Streaming extension value out of range.");
            return m;
        }
    }

    public sealed class StreamFeedRequest
    {
        public ulong Id;
        public float[] Pcm;
        public AsrPcmFormat WireFormat;
        // Direct Int16 sources (wire format forced to Int16 when set; segments win over the
        // array, which wins over Pcm). The wire layout already carries a format byte, so the
        // framing is unchanged and legacy float32 feeds decode exactly as before.
        public short[] Pcm16;
        public int Pcm16Offset;
        public int Pcm16Count;
        public Int16SegmentWriter Pcm16Segments;
        internal bool Superseded;                 // set by WriteTo: the segment writer's take ended while the frame was going out
        public int Pcm16SegmentSampleCount;

        internal int WireSampleCount()
        {
            return Int16PcmWire.ResolveCount(Pcm, Pcm16, Pcm16Offset, Pcm16Count, Pcm16Segments, Pcm16SegmentSampleCount);
        }

        internal AsrPcmFormat EffectiveWireFormat()
        {
            return Int16PcmWire.ResolveFormat(WireFormat, Pcm16, Pcm16Segments);
        }

        internal Frame Encode()
        {
            int count = WireSampleCount();
            AsrPcmFormat format = EffectiveWireFormat();
            int width = format == AsrPcmFormat.Int16 ? 2 : 4;
            byte[] pcmData = new byte[count * width];
            if (Pcm16Segments != null)
            {
                Int16PcmWire.CopySegmentsToBytes(Pcm16Segments, count, pcmData, 0);
            }
            else if (Pcm16 != null)
            {
                int sliceCount = Int16PcmWire.EffectiveSliceCount(Pcm16, Pcm16Offset, Pcm16Count);
                Int16PcmWire.ValidateSlice(Pcm16, Pcm16Offset, sliceCount);
                if (pcmData.Length > 0) Buffer.BlockCopy(Pcm16, Pcm16Offset * 2, pcmData, 0, pcmData.Length);
            }
            else if (format == AsrPcmFormat.Int16)
            {
                for (int i = 0, b = 0; i < count; i++, b += 2)
                {
                    float v = Pcm[i] * 32768f;
                    short s = v >= 32767f ? (short)32767 : v <= -32768f ? (short)-32768 : (short)Math.Round(v);
                    pcmData[b] = (byte)s;
                    pcmData[b + 1] = (byte)(s >> 8);
                }
            }
            else if (pcmData.Length > 0)
            {
                Buffer.BlockCopy(Pcm, 0, pcmData, 0, pcmData.Length);
            }
            return new PayloadWriter().U64(Id).U8((int)format).U32(TranscribeRequest.SampleRate)
                .U32((uint)count).Bytes(pcmData).ToFrame(MessageType.StreamFeed);
        }

        // Streams the StreamFeed frame directly to the pipe through the shared 64 KiB scratch
        // buffer (byte-identical to FrameIo.Write(Encode())).
        internal void WriteTo(Stream stream)
        {
            int count = WireSampleCount();
            AsrPcmFormat format = EffectiveWireFormat();
            int width = format == AsrPcmFormat.Int16 ? 2 : 4;
            long pcmBytes = (long)count * width;
            long payloadLen = 8L + 1L + 4L + 4L + 4L + pcmBytes;
            long frameLen = payloadLen + 1L;
            if (frameLen > FrameIo.MaxFrameBytes)
                throw new ProtocolException("Frame is larger than the protocol limit.");

            byte[] buf = WireScratch.Get();
            int pos = 0;
            TranscribeRequest.WriteU32(buf, ref pos, (uint)frameLen);
            buf[pos++] = MessageType.StreamFeed;
            TranscribeRequest.WriteU64(buf, ref pos, Id);
            buf[pos++] = (byte)format;
            TranscribeRequest.WriteU32(buf, ref pos, TranscribeRequest.SampleRate);
            TranscribeRequest.WriteU32(buf, ref pos, (uint)count);
            TranscribeRequest.WriteU32(buf, ref pos, (uint)pcmBytes);
            stream.Write(buf, 0, pos);

            if (Pcm16Segments != null)
            {
                Superseded = !Int16PcmWire.StreamSegments(Pcm16Segments, count, stream, buf);
            }
            else if (Pcm16 != null)
            {
                int sliceCount = Int16PcmWire.EffectiveSliceCount(Pcm16, Pcm16Offset, Pcm16Count);
                Int16PcmWire.StreamSlice(Pcm16, Pcm16Offset, sliceCount, stream, buf);
            }
            else
            {
                int samplesPerChunk = buf.Length / width;
                int sampleOffset = 0;
                while (sampleOffset < count)
                {
                    int batch = Math.Min(samplesPerChunk, count - sampleOffset);
                    int batchBytes = batch * width;
                    if (format == AsrPcmFormat.Int16)
                        TranscribeRequest.ConvertFloatsToInt16Bytes(Pcm, sampleOffset, batch, buf, 0);
                    else
                        Buffer.BlockCopy(Pcm, sampleOffset * 4, buf, 0, batchBytes);
                    stream.Write(buf, 0, batchBytes);
                    sampleOffset += batch;
                }
            }
            stream.Flush();
        }
        internal static StreamFeedRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            StreamFeedRequest m = new StreamFeedRequest();
            m.Id = r.U64();
            m.WireFormat = r.Enum<AsrPcmFormat>(1);
            uint rate = r.U32();
            uint count = r.U32();
            int byteLen;
            int pcmOffset = r.SkipBytesSlice(out byteLen);
            r.End();
            if (rate != TranscribeRequest.SampleRate) throw new ProtocolException("Only 16 kHz audio is accepted.");
            if (count > TranscribeRequest.MaxSamples) throw new ProtocolException("Stream feed audio exceeds the per-request limit.");
            int width = m.WireFormat == AsrPcmFormat.Int16 ? 2 : 4;
            if ((long)count * width != byteLen) throw new ProtocolException("Sample count does not match the audio bytes.");
            m.Pcm = new float[count];
            byte[] payload = r.BufferRef;
            if (width == 4)
            {
                if (byteLen > 0) Buffer.BlockCopy(payload, pcmOffset, m.Pcm, 0, byteLen);
                float[] pcm = m.Pcm;
                for (int i = 0; i < pcm.Length; i++)
                    if (Single.IsNaN(pcm[i]) || Single.IsInfinity(pcm[i])) throw new ProtocolException("Audio contains NaN or infinity.");
            }
            else
            {
                const float Inv32768 = 1f / 32768f;
                float[] pcm = m.Pcm;
                for (int i = 0, b = pcmOffset; i < pcm.Length; i++, b += 2)
                    pcm[i] = (short)(payload[b] | (payload[b + 1] << 8)) * Inv32768;
            }
            return m;
        }
    }

    public sealed class StreamUpdateResult
    {
        public ulong Id;
        public AsrError Error;
        public string Message = "";
        public string CommittedText = "";
        public string TentativeText = "";
        public string FullText = "";
        public int Revision;
        public double RunMs;
        public bool IsFinal;
        // Trailing wire fields: when IsDelta is set, CommittedText/FullText travel empty and
        // only the extension past CommittedBaseLength (CommittedDelta) is sent; the client
        // reconstructs the full snapshot. Absent on legacy payloads = false/0/"".
        public bool IsDelta;
        public int CommittedBaseLength;
        public string CommittedDelta = "";
        public bool Ok { get { return Error == AsrError.Ok; } }

        internal Frame Encode() { return Encode(MessageType.StreamFeedReply); }
        internal Frame Encode(byte type)
        {
            return new PayloadWriter().U64(Id).I32((int)Error).Str(Message).Str(CommittedText).Str(TentativeText)
                .Str(FullText).I32(Revision).F64(RunMs).Bool(IsFinal).Bool(IsDelta)
                .I32(CommittedBaseLength).Str(CommittedDelta).ToFrame(type);
        }
        internal static StreamUpdateResult Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            StreamUpdateResult m = new StreamUpdateResult();
            m.Id = r.U64(); m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.CommittedText = r.Str();
            m.TentativeText = r.Str(); m.FullText = r.Str(); m.Revision = r.I32(); m.RunMs = r.F64(); m.IsFinal = r.Bool();
            if (r.HasRemaining)
            {
                m.IsDelta = r.Bool(); m.CommittedBaseLength = r.I32(); m.CommittedDelta = r.Str();
            }
            r.End();
            return m;
        }
        internal static StreamUpdateResult Failure(ulong id, AsrError error, string message)
        {
            StreamUpdateResult m = new StreamUpdateResult();
            m.Id = id; m.Error = error; m.Message = message ?? "";
            return m;
        }
    }

    // ---- Replies --------------------------------------------------------------------------

    public sealed class HelloReply
    {
        public AsrError Error;
        public string Message;
        public uint ProtocolVersion;
        public string RuntimeVersion;
        public string RuntimeCommit;
        public int ProcessId;

        internal Frame Encode()
        {
            return new PayloadWriter().I32((int)Error).Str(Message).U32(ProtocolVersion).Str(RuntimeVersion).Str(RuntimeCommit)
                .I32(ProcessId).ToFrame(MessageType.HelloReply);
        }
        internal static HelloReply Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            HelloReply m = new HelloReply();
            m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.ProtocolVersion = r.U32(); m.RuntimeVersion = r.Str();
            m.RuntimeCommit = r.Str(); m.ProcessId = r.I32();
            r.End();
            return m;
        }
    }

    public sealed class AsrLoadResult
    {
        public AsrError Error;
        public string Message;
        public string BackendUsed;          // "cpu" or "vulkan" from transcribe_device_get_info().kind
        public bool FellBackToCpu;
        public string Arch;
        public double LoadMs;
        public bool SupportsVocabulary;
        public bool SupportsStyle;
        public ulong PrivateBytes;
        public bool SupportsStreaming;
        public long MaxAudioMs;
        public bool Ok { get { return Error == AsrError.Ok; } }

        internal Frame Encode()
        {
            return new PayloadWriter().I32((int)Error).Str(Message).Str(BackendUsed).Bool(FellBackToCpu).Str(Arch).F64(LoadMs)
                .Bool(SupportsVocabulary).Bool(SupportsStyle).U64(PrivateBytes).Bool(SupportsStreaming).I64(MaxAudioMs).ToFrame(MessageType.LoadReply);
        }
        internal static AsrLoadResult Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrLoadResult m = new AsrLoadResult();
            m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.BackendUsed = r.Str(); m.FellBackToCpu = r.Bool(); m.Arch = r.Str();
            m.LoadMs = r.F64(); m.SupportsVocabulary = r.Bool(); m.SupportsStyle = r.Bool(); m.PrivateBytes = r.U64();
            m.SupportsStreaming = r.Bool(); m.MaxAudioMs = r.I64();
            r.End();
            return m;
        }
        internal static AsrLoadResult Failure(AsrError error, string message)
        {
            AsrLoadResult m = new AsrLoadResult();
            m.Error = error; m.Message = message ?? ""; m.BackendUsed = ""; m.Arch = "";
            return m;
        }
    }

    public sealed class AsrWord
    {
        public long StartMs;
        public long EndMs;
        public string Text;
    }

    public sealed class AsrTranscription
    {
        public ulong Id;
        public AsrError Error;
        public string Message;
        public string Text;
        public bool Suspect;              // repetition guard fired; text was truncated at the loop
        public bool Truncated;            // native decoder hit its token cap on some chunk
        public int Chunks;
        public double RunMs;              // worker-side wall time for all native calls
        public double AudioMs;
        public string BackendUsed;
        public ulong PeakPrivateBytes;
        public AsrWord[] Words;
        // Client-side fields (not on the wire).
        public bool Restarted;
        public double TotalMs;
        public bool Ok { get { return Error == AsrError.Ok; } }

        internal Frame Encode()
        {
            PayloadWriter w = new PayloadWriter().U64(Id).I32((int)Error).Str(Message).Str(Text).Bool(Suspect).Bool(Truncated)
                .I32(Chunks).F64(RunMs).F64(AudioMs).Str(BackendUsed).U64(PeakPrivateBytes);
            int count = Words == null ? 0 : Words.Length;
            w.U32((uint)count);
            for (int i = 0; i < count; i++) w.I64(Words[i].StartMs).I64(Words[i].EndMs).Str(Words[i].Text);
            return w.ToFrame(MessageType.TranscribeReply);
        }
        internal static AsrTranscription Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrTranscription m = new AsrTranscription();
            m.Id = r.U64(); m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.Text = r.Str(); m.Suspect = r.Bool();
            m.Truncated = r.Bool(); m.Chunks = r.I32(); m.RunMs = r.F64(); m.AudioMs = r.F64(); m.BackendUsed = r.Str();
            m.PeakPrivateBytes = r.U64();
            uint count = r.U32();
            if (count > 1000000) throw new ProtocolException("Too many words.");
            m.Words = new AsrWord[count];
            for (int i = 0; i < m.Words.Length; i++)
            {
                AsrWord word = new AsrWord();
                word.StartMs = r.I64(); word.EndMs = r.I64(); word.Text = r.Str();
                m.Words[i] = word;
            }
            r.End();
            return m;
        }
        internal static AsrTranscription Failure(ulong id, AsrError error, string message)
        {
            AsrTranscription m = new AsrTranscription();
            m.Id = id; m.Error = error; m.Message = message ?? ""; m.Text = ""; m.BackendUsed = ""; m.Words = new AsrWord[0];
            return m;
        }
    }

    public enum AsrWorkerState { Empty = 0, Loaded = 1, Busy = 2 }

    public sealed class AsrStatus
    {
        public AsrError Error;
        public string Message;
        public AsrWorkerState State;
        public string ModelPath;
        public string BackendUsed;
        public ulong PrivateBytes;
        public ulong WorkingSetBytes;
        public ulong PeakPrivateBytes;
        public long IdleMs;
        public int ProcessId;

        internal Frame Encode()
        {
            return new PayloadWriter().I32((int)Error).Str(Message).U8((int)State).Str(ModelPath).Str(BackendUsed).U64(PrivateBytes)
                .U64(WorkingSetBytes).U64(PeakPrivateBytes).I64(IdleMs).I32(ProcessId).ToFrame(MessageType.StatusReply);
        }
        internal static AsrStatus Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrStatus m = new AsrStatus();
            m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.State = r.Enum<AsrWorkerState>(2); m.ModelPath = r.Str();
            m.BackendUsed = r.Str(); m.PrivateBytes = r.U64(); m.WorkingSetBytes = r.U64(); m.PeakPrivateBytes = r.U64();
            m.IdleMs = r.I64(); m.ProcessId = r.I32();
            r.End();
            return m;
        }
    }

    internal static class ResultReply
    {
        // Used for UnloadReply, ShutdownReply and ErrorReply.
        internal static Frame Encode(byte type, AsrError error, string message)
        {
            return new PayloadWriter().I32((int)error).Str(message).ToFrame(type);
        }
        internal static AsrError Decode(Frame f, out string message)
        {
            PayloadReader r = new PayloadReader(f);
            AsrError error = (AsrError)r.I32();
            message = r.Str();
            r.End();
            return error;
        }
    }
}
