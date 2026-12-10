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

        internal const byte HelloReply = 0x81;
        internal const byte LoadReply = 0x82;
        internal const byte TranscribeReply = 0x83;
        internal const byte UnloadReply = 0x85;
        internal const byte StatusReply = 0x86;
        internal const byte ShutdownReply = 0x87;
        internal const byte DiarizeReply = 0x88;
        internal const byte PreviewReply = 0x89;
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

        internal Frame Encode()
        {
            return new PayloadWriter().Str(ModelPath).U8((int)Backend).I32(Threads).U8((int)Style).U8((int)Timestamps)
                .U32(MemoryLimitMB).U8(MaxSystemRamPercent).Bool(AllowCpuFallback).ToFrame(MessageType.Load);
        }
        internal static AsrLoadRequest Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrLoadRequest m = new AsrLoadRequest();
            m.ModelPath = r.Str(); m.Backend = r.Enum<AsrBackend>(1); m.Threads = r.I32();
            m.Style = r.Enum<AsrStyle>(1); m.Timestamps = r.Enum<AsrTimestamps>(1);
            m.MemoryLimitMB = r.U32(); m.MaxSystemRamPercent = r.U8(); m.AllowCpuFallback = r.Bool();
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
                && AllowCpuFallback == other.AllowCpuFallback;
        }
    }

    public sealed class TranscribeRequest
    {
        public const int SampleRate = 16000;
        public const int MaxSamples = SampleRate * 600; // 10 minutes per request
        public ulong Id;
        public float[] Pcm;              // decoded samples, 16 kHz mono
        public AsrPcmFormat WireFormat;  // how the samples travel
        public string[] Vocabulary;

        internal Frame Encode()
        {
            int count = Pcm.Length;
            int width = WireFormat == AsrPcmFormat.Int16 ? 2 : 4;
            int pcmBytes = count * width;
            string[] vocab = Vocabulary;
            int vocabCount = vocab == null ? 0 : vocab.Length;
            long totalPayload = 21L + pcmBytes + 4L;
            for (int i = 0; i < vocabCount; i++)
                totalPayload += 4L + Encoding.UTF8.GetByteCount(vocab[i] ?? "");
            if (totalPayload + 1 > FrameIo.MaxFrameBytes)
                throw new ProtocolException("Frame is larger than the protocol limit.");

            byte[] payload = new byte[(int)totalPayload];
            int pos = 0;
            WriteU64(payload, ref pos, Id);
            payload[pos++] = (byte)WireFormat;
            WriteU32(payload, ref pos, SampleRate);
            WriteU32(payload, ref pos, (uint)count);
            WriteU32(payload, ref pos, (uint)pcmBytes);
            if (WireFormat == AsrPcmFormat.Int16)
            {
                ConvertFloatsToInt16Bytes(Pcm, 0, count, payload, pos);
                pos += pcmBytes;
            }
            else if (pcmBytes > 0)
            {
                Buffer.BlockCopy(Pcm, 0, payload, pos, pcmBytes);
                pos += pcmBytes;
            }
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
            return new Frame(MessageType.Transcribe, payload);
        }

        // Streams the Transcribe frame directly to the pipe in 64 KB chunks without allocating
        // large intermediate LOH byte[] copies of the PCM audio.
        internal void WriteTo(Stream stream)
        {
            int count = Pcm.Length;
            int width = WireFormat == AsrPcmFormat.Int16 ? 2 : 4;
            long pcmBytes = (long)count * width;
            string[] vocab = Vocabulary;
            int vocabCount = vocab == null ? 0 : vocab.Length;
            long payloadLen = 21L + pcmBytes + 4L;
            for (int i = 0; i < vocabCount; i++)
                payloadLen += 4L + Encoding.UTF8.GetByteCount(vocab[i] ?? "");
            long frameLen = payloadLen + 1L;
            if (frameLen > FrameIo.MaxFrameBytes)
                throw new ProtocolException("Frame is larger than the protocol limit.");

            const int ChunkBytes = 65536; // 64 KB (below 85 KB LOH threshold)
            byte[] buf = new byte[ChunkBytes];
            int pos = 0;
            WriteU32(buf, ref pos, (uint)frameLen);
            buf[pos++] = MessageType.Transcribe;
            WriteU64(buf, ref pos, Id);
            buf[pos++] = (byte)WireFormat;
            WriteU32(buf, ref pos, SampleRate);
            WriteU32(buf, ref pos, (uint)count);
            WriteU32(buf, ref pos, (uint)pcmBytes);
            stream.Write(buf, 0, pos);

            int samplesPerChunk = ChunkBytes / width;
            int sampleOffset = 0;
            while (sampleOffset < count)
            {
                int batch = Math.Min(samplesPerChunk, count - sampleOffset);
                int batchBytes = batch * width;
                if (WireFormat == AsrPcmFormat.Int16)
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
            if (pos > 0) stream.Write(buf, 0, pos);
            stream.Flush();
        }

        private static void WriteU32(byte[] dst, ref int pos, uint v)
        {
            dst[pos++] = (byte)v;
            dst[pos++] = (byte)(v >> 8);
            dst[pos++] = (byte)(v >> 16);
            dst[pos++] = (byte)(v >> 24);
        }

        private static void WriteU64(byte[] dst, ref int pos, ulong v)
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

        private static void ConvertFloatsToInt16Bytes(float[] pcm, int sampleOffset, int count, byte[] dst, int dstOffset)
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
        public string[] Vocabulary;

        internal Frame Encode()
        {
            int count = Pcm == null ? 0 : Pcm.Length;
            int width = WireFormat == AsrPcmFormat.Int16 ? 2 : 4;
            int pcmBytes = count * width;
            byte[] pcmData = new byte[pcmBytes];
            if (WireFormat == AsrPcmFormat.Int16)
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
                .U8((int)WireFormat)
                .U32(TranscribeRequest.SampleRate)
                .U32((uint)count)
                .Bytes(pcmData)
                .Strings(Vocabulary)
                .ToFrame(MessageType.Preview);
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
            r.End();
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
        public AsrWord[] Words;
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
        public bool Ok { get { return Error == AsrError.Ok; } }

        internal Frame Encode()
        {
            return new PayloadWriter().I32((int)Error).Str(Message).Str(BackendUsed).Bool(FellBackToCpu).Str(Arch).F64(LoadMs)
                .Bool(SupportsVocabulary).Bool(SupportsStyle).U64(PrivateBytes).ToFrame(MessageType.LoadReply);
        }
        internal static AsrLoadResult Decode(Frame f)
        {
            PayloadReader r = new PayloadReader(f);
            AsrLoadResult m = new AsrLoadResult();
            m.Error = (AsrError)r.I32(); m.Message = r.Str(); m.BackendUsed = r.Str(); m.FellBackToCpu = r.Bool(); m.Arch = r.Str();
            m.LoadMs = r.F64(); m.SupportsVocabulary = r.Bool(); m.SupportsStyle = r.Bool(); m.PrivateBytes = r.U64();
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
