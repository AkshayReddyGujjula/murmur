using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Murmur.App.Audio;

namespace Murmur.App.Files
{
    // What the decoder found in a file before any samples are read.
    public sealed class DecodedAudioInfo
    {
        public double DurationSeconds;   // 0 when the file does not report one
        public int SampleRate;           // native rate (16000 when MF converted for us)
        public int Channels;
        public int BitsPerSample;
        public bool ConvertedTo16kMonoFloat; // the source reader did rate/channel/float conversion
    }

    public sealed class MediaDecodeException : Exception
    {
        public readonly int HResultCode;

        public MediaDecodeException(string message, int hresult)
            : base(message)
        {
            HResultCode = hresult;
        }
    }

    // Streaming decoder built on Windows Media Foundation (IMFSourceReader, in mfreadwrite.dll,
    // part of Windows 10/11 - Murmur bundles no ffmpeg). Samples are converted to 16 kHz mono
    // signed-16 PCM and handed to the sink in small chunks, so a long file is never held in RAM.
    // All COM work runs on a dedicated MTA thread created here: MF wants MTA, and callers here
    // range from an STA tray/settings thread to a plain console thread.
    public static class MediaFoundationDecoder
    {
        public const int OutputRate = 16000;

        // MF_SOURCE_READER flags (mfreadwrite.h MF_SOURCE_READER_FLAG).
        private const uint ReaderError = 0x00000001;
        private const uint ReaderEndOfStream = 0x00000002;
        private const uint ReaderNativeTypeChanged = 0x00000010;
        private const uint ReaderCurrentTypeChanged = 0x00000020;

        private const uint FirstAudioStream = 0xFFFFFFFD;
        private const uint AllStreams = 0xFFFFFFFE;
        private const uint MediaSourceStream = 0xFFFFFFFF;

        private const uint MfVersion = 0x00020070; // MF_VERSION (Windows SDK 8+ layout)
        private const short VtUi8 = 21;

        internal static readonly Guid AudioMajorType = new Guid("73647561-0000-0010-8000-00AA00389B71"); // MFMediaType_Audio ('auds')
        internal static readonly Guid PcmSubtype = new Guid("00000001-0000-0010-8000-00AA00389B71");     // MFAudioFormat_PCM
        internal static readonly Guid FloatSubtype = new Guid("00000003-0000-0010-8000-00AA00389B71");   // MFAudioFormat_IEEE_Float

        private static readonly Guid MtMajorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MtSubtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MtAudioChannels = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        private static readonly Guid MtAudioRate = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        private static readonly Guid MtAudioBits = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        private static readonly Guid MtAudioBlockAlign = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
        private static readonly Guid PdDuration = new Guid("6c990d33-bb8e-477a-8598-0d5d96fcd88a");

        // Reads only the header facts (duration / format); used for early, clear errors.
        public static DecodedAudioInfo Probe(string path)
        {
            if (String.IsNullOrEmpty(path)) throw new ArgumentException("A file path is required.", "path");
            DecodedAudioInfo info = null;
            Exception failure = null;
            Thread thread = new Thread(delegate()
            {
                try { info = ProbeOnThread(path); }
                catch (Exception error) { failure = error; }
            });
            thread.Name = "Murmur MF probe";
            thread.SetApartmentState(ApartmentState.MTA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();
            if (failure != null) throw failure;
            return info;
        }

        // Decodes the whole file, streaming 16 kHz mono s16 blocks to sink. Returns the total
        // number of output samples. progressSeconds (when given) receives decoded input seconds.
        public static long DecodeTo16kS16(string path, Action<short[], int, int> sink, Func<bool> isCancelled, Action<double> progressSeconds, out DecodedAudioInfo info)
        {
            if (String.IsNullOrEmpty(path)) throw new ArgumentException("A file path is required.", "path");
            if (sink == null) throw new ArgumentNullException("sink");
            DecodedAudioInfo captured = null;
            long total = 0;
            Exception failure = null;
            Thread thread = new Thread(delegate()
            {
                try { total = DecodeOnThread(path, sink, isCancelled, progressSeconds, out captured); }
                catch (Exception error) { failure = error; }
            });
            thread.Name = "Murmur MF decode";
            thread.SetApartmentState(ApartmentState.MTA);
            thread.IsBackground = true;
            thread.Start();
            thread.Join();
            info = captured;
            if (failure != null) throw failure;
            return total;
        }

        private static DecodedAudioInfo ProbeOnThread(string path)
        {
            Session session = new Session(path);
            session.Open(false);
            try
            {
                DecodedAudioInfo info = new DecodedAudioInfo();
                info.DurationSeconds = session.DurationSeconds;
                info.SampleRate = session.Rate;
                info.Channels = session.Channels;
                info.BitsPerSample = session.Bits;
                info.ConvertedTo16kMonoFloat = session.Converted;
                return info;
            }
            finally { session.Dispose(); }
        }

        private static long DecodeOnThread(string path, Action<short[], int, int> sink, Func<bool> isCancelled, Action<double> progressSeconds, out DecodedAudioInfo info)
        {
            Session session = new Session(path);
            session.Open(true);
            try
            {
                info = new DecodedAudioInfo();
                info.DurationSeconds = session.DurationSeconds;
                info.SampleRate = session.Rate;
                info.Channels = session.Channels;
                info.BitsPerSample = session.Bits;
                info.ConvertedTo16kMonoFloat = session.Converted;
                long total = session.DecodeAll(sink, isCancelled, progressSeconds);
                info.SampleRate = session.Converted ? OutputRate : session.Rate;
                info.Channels = session.Converted ? 1 : session.Channels;
                info.BitsPerSample = session.Converted ? 32 : session.Bits;
                return total;
            }
            finally { session.Dispose(); }
        }

        internal static MediaDecodeException DecodeFailure(string path, int hr)
        {
            string file = String.IsNullOrEmpty(path) ? "this file" : "'" + Path.GetFileName(path) + "'";
            string detail;
            if (hr == unchecked((int)0xC00D36E6)) detail = "it has no audio stream Murmur can read";
            else if (hr == unchecked((int)0xC00D36B4)) detail = "Windows doesn't support this audio/video format";
            else if (hr == unchecked((int)0x80070002)) detail = "the file could not be found";
            else if (hr == unchecked((int)0x80070005)) detail = "access was denied (the file may be locked or protected)";
            else detail = "Windows Media Foundation could not decode it - the format may be unsupported, the file may be damaged, or it may be protected (DRM)";
            return new MediaDecodeException(
                "Murmur can't transcribe " + file + ": " + detail + " (0x" + hr.ToString("X8") + ").", hr);
        }

        // One open IMFSourceReader plus its resolved output format. Manual vtable calls are used
        // instead of RCW interfaces: slot numbers below are the documented COM orders
        // (IMFAttributes: GetUINT32=7, GetUINT64=8, GetGUID=10, SetUINT32=21, SetGUID=24;
        // IMFMediaType adds GetMajorType=33; IMFSourceReader: GetStreamSelection=3,
        // SetStreamSelection=4, GetCurrentMediaType=6, SetCurrentMediaType=7, ReadSample=9,
        // GetPresentationAttribute=12; IMFSample: ConvertToContiguousBuffer=41;
        // IMFMediaBuffer: Lock=3, Unlock=4).
        private sealed class Session : IDisposable
        {
            private readonly string path;
            private IntPtr reader;
            private bool started;
            private bool converted;
            private int rate;
            private int channels;
            private int bits;
            private Guid subtype;
            private PcmResampler resampler;
            private float[] floatScratch;
            private short[] shortScratch;

            internal Session(string path) { this.path = path; }

            internal double DurationSeconds { get; private set; }
            internal bool Converted { get { return converted; } }
            internal int Rate { get { return converted ? OutputRate : rate; } }
            internal int Channels { get { return converted ? 1 : channels; } }
            internal int Bits { get { return converted ? 32 : bits; } }

            internal void Open(bool tryConvert)
            {
                int hr = MFStartup(MfVersion, 0);
                if (hr != 0) throw DecodeFailure(path, hr);
                started = true;
                hr = MFCreateSourceReaderFromURL(path, IntPtr.Zero, out reader);
                if (hr != 0) { Dispose(); throw DecodeFailure(path, hr); }
                // Audio only: deselect everything, then the first audio stream.
                CallSetStreamSelection(reader, AllStreams, 0);
                CallSetStreamSelection(reader, FirstAudioStream, 1);
                DurationSeconds = ReadDuration(reader);
                if (tryConvert && TrySelectConvertedType()) { converted = true; return; }
                ReadNativeFormat(tryConvert);
            }

            private bool TrySelectConvertedType()
            {
                IntPtr type = IntPtr.Zero;
                int hr = MFCreateMediaType(out type);
                if (hr != 0 || type == IntPtr.Zero) return false;
                try
                {
                    using (GuidPin major = new GuidPin(MtMajorType))
                    using (GuidPin audio = new GuidPin(AudioMajorType))
                    using (GuidPin sub = new GuidPin(MtSubtype))
                    using (GuidPin floatSub = new GuidPin(FloatSubtype))
                    using (GuidPin chKey = new GuidPin(MtAudioChannels))
                    using (GuidPin rateKey = new GuidPin(MtAudioRate))
                    using (GuidPin bitsKey = new GuidPin(MtAudioBits))
                    using (GuidPin alignKey = new GuidPin(MtAudioBlockAlign))
                    {
                        if (CallSetGUID(type, major.Ptr, audio.Ptr) != 0) return false;
                        if (CallSetGUID(type, sub.Ptr, floatSub.Ptr) != 0) return false;
                        if (CallSetUINT32(type, chKey.Ptr, 1) != 0) return false;
                        if (CallSetUINT32(type, rateKey.Ptr, (uint)OutputRate) != 0) return false;
                        if (CallSetUINT32(type, bitsKey.Ptr, 32) != 0) return false;
                        if (CallSetUINT32(type, alignKey.Ptr, 4) != 0) return false;
                    }
                    return CallSetCurrentMediaType(reader, FirstAudioStream, type) == 0;
                }
                finally { Release(type); }
            }

            private void ReadNativeFormat(bool strictPcm)
            {
                IntPtr type = IntPtr.Zero;
                int hr = CallGetCurrentMediaType(reader, FirstAudioStream, out type);
                if (hr != 0 || type == IntPtr.Zero) throw DecodeFailure(path, hr);
                try
                {
                    Guid major;
                    if (CallGetMajorType(type, out major) != 0 || major != AudioMajorType)
                        throw new MediaDecodeException(
                            "Murmur can't transcribe '" + Path.GetFileName(path) + "': this file has no audio stream.", unchecked((int)0xC00D36E6));
                    if (CallGetGUID(type, MtSubtype, out subtype) != 0)
                        throw DecodeFailure(path, unchecked((int)0xC00D36B4));
                    uint value;
                    rate = CallGetUINT32(type, MtAudioRate, out value) == 0 ? (int)value : 0;
                    channels = CallGetUINT32(type, MtAudioChannels, out value) == 0 ? (int)value : 0;
                    bits = CallGetUINT32(type, MtAudioBits, out value) == 0 ? (int)value : 0;
                }
                finally { Release(type); }
                if (rate <= 0)
                    throw new MediaDecodeException(
                        "Murmur can't transcribe '" + Path.GetFileName(path) + "': Windows reported no audio sample rate for this file.", unchecked((int)0xC00D36B4));
                if (channels <= 0) channels = 1;
                if (strictPcm && subtype != PcmSubtype && subtype != FloatSubtype)
                    throw new MediaDecodeException(
                        "Murmur can't transcribe '" + Path.GetFileName(path) + "': Windows didn't decode this audio to PCM (the codec may be unsupported or the file may be protected).", unchecked((int)0xC00D36B4));
                if (bits <= 0) bits = subtype == FloatSubtype ? 32 : 16;
                resampler = rate == OutputRate ? null : new PcmResampler(rate, OutputRate);
            }

            private double ReadDuration(IntPtr sourceReader)
            {
                // A PROPVARIANT is 24 bytes on x64 (vt + 3 reserved WORDs + a 16-byte union), so the
                // callee may write all 24 bytes; a smaller buffer is overrun.
                IntPtr value = Marshal.AllocHGlobal(PropVariantBytes);
                try
                {
                    for (int i = 0; i < PropVariantBytes; i++) Marshal.WriteByte(value, i, 0);
                    using (GuidPin key = new GuidPin(PdDuration))
                    {
                        int hr = CallGetPresentationAttribute(sourceReader, MediaSourceStream, key.Ptr, value);
                        if (hr != 0) return 0;
                    }
                    if (Marshal.ReadInt16(value, 0) != VtUi8) return 0;
                    long hundredNs = Marshal.ReadInt64(value, 8);
                    return hundredNs > 0 ? hundredNs / 10000000.0 : 0;
                }
                finally
                {
                    PropVariantClear(value);
                    Marshal.FreeHGlobal(value);
                }
            }

            internal long DecodeAll(Action<short[], int, int> sink, Func<bool> isCancelled, Action<double> progressSeconds)
            {
                long totalOut = 0;
                while (true)
                {
                    if (isCancelled != null && isCancelled()) throw new OperationCanceledException();
                    uint actual, flags;
                    long timestamp;
                    IntPtr sample = IntPtr.Zero;
                    int hr = CallReadSample(reader, FirstAudioStream, 0, out actual, out flags, out timestamp, out sample);
                    if (hr != 0) throw DecodeFailure(path, hr);
                    if ((flags & ReaderError) != 0)
                    {
                        Release(sample);
                        throw DecodeFailure(path, unchecked((int)0xC00D36B4));
                    }
                    if ((flags & (ReaderNativeTypeChanged | ReaderCurrentTypeChanged)) != 0 && !converted)
                    {
                        ReadNativeFormat(true);
                    }
                    if (sample != IntPtr.Zero)
                    {
                        try { totalOut += EmitSample(sample, sink); }
                        finally { Release(sample); }
                        if (progressSeconds != null) progressSeconds(totalOut / (double)OutputRate);
                    }
                    if ((flags & ReaderEndOfStream) != 0) break;
                }
                if (resampler != null)
                {
                    short[] tail = new short[8192];
                    int flushed = resampler.Flush(tail, 0);
                    if (flushed > 0) { sink(tail, 0, flushed); totalOut += flushed; }
                }
                return totalOut;
            }

            private long EmitSample(IntPtr sample, Action<short[], int, int> sink)
            {
                IntPtr bufferPtr = IntPtr.Zero;
                int hr = CallConvertToContiguousBuffer(sample, out bufferPtr);
                if (hr != 0 || bufferPtr == IntPtr.Zero) return 0;
                try
                {
                    IntPtr data;
                    uint maxLen, curLen;
                    if (CallLock(bufferPtr, out data, out maxLen, out curLen) != 0 || data == IntPtr.Zero) return 0;
                    try
                    {
                        if (curLen == 0) return 0;
                        byte[] bytes = new byte[curLen];
                        Marshal.Copy(data, bytes, 0, (int)curLen);
                        return EmitBytes(bytes, sink);
                    }
                    finally { CallUnlock(bufferPtr); }
                }
                finally { Release(bufferPtr); }
            }

            private long EmitBytes(byte[] bytes, Action<short[], int, int> sink)
            {
                int ch = converted ? 1 : channels;
                float[] mono = BytesToMonoFloat(bytes, ch);
                if (mono.Length == 0) return 0;
                if (converted)
                {
                    short[] output = FloatsToShorts(mono, mono.Length);
                    sink(output, 0, mono.Length);
                    return mono.Length;
                }
                if (resampler == null) // already 16 kHz: passthrough
                {
                    short[] output = FloatsToShorts(mono, mono.Length);
                    sink(output, 0, mono.Length);
                    return mono.Length;
                }
                int capacity = resampler.MaxOutputSamples(mono.Length) + 16;
                if (shortScratch == null || shortScratch.Length < capacity) shortScratch = new short[capacity];
                int written = resampler.Process(mono, 0, mono.Length, shortScratch, 0);
                if (written > 0) sink(shortScratch, 0, written);
                return written;
            }

            private short[] FloatsToShorts(float[] mono, int count)
            {
                if (shortScratch == null || shortScratch.Length < count) shortScratch = new short[count];
                // Use a fresh array for the sink: scratch reuse would corrupt held blocks.
                // (Sinks here write through immediately, but keep the contract simple.)
                short[] output = new short[count];
                for (int i = 0; i < count; i++) output[i] = PcmResampler.FloatToInt16(mono[i]);
                return output;
            }

            private float[] BytesToMonoFloat(byte[] bytes, int ch)
            {
                if (floatScratch == null || floatScratch.Length < 16384) floatScratch = new float[16384];
                bool isFloat = converted || subtype == FloatSubtype;
                int bytesPerSample = isFloat ? 4 : (bits + 7) / 8;
                if (bytesPerSample <= 0 || ch <= 0) return new float[0];
                int frameBytes = bytesPerSample * ch;
                int frames = bytes.Length / frameBytes;
                if (frames == 0) return new float[0];
                if (floatScratch.Length < frames) floatScratch = new float[frames];
                float[] mono = floatScratch;
                for (int f = 0; f < frames; f++)
                {
                    int baseIndex = f * frameBytes;
                    float sum = 0f;
                    for (int c = 0; c < ch; c++)
                    {
                        int o = baseIndex + c * bytesPerSample;
                        sum += DecodeOne(bytes, o, isFloat);
                    }
                    mono[f] = sum / ch;
                }
                float[] copy = new float[frames];
                Array.Copy(mono, 0, copy, 0, frames);
                return copy;
            }

            private float DecodeOne(byte[] bytes, int o, bool isFloat)
            {
                if (isFloat)
                {
                    float v = BitConverter.ToSingle(bytes, o);
                    if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
                    return v;
                }
                switch (bits)
                {
                    case 8:
                        return (bytes[o] - 128) / 128f;
                    case 16:
                        return (short)(bytes[o] | (bytes[o + 1] << 8)) / 32768f;
                    case 24:
                        int v24 = bytes[o] | (bytes[o + 1] << 8) | (bytes[o + 2] << 16);
                        if ((v24 & 0x800000) != 0) v24 -= 0x1000000;
                        return v24 / 8388608f;
                    case 32:
                        return BitConverter.ToInt32(bytes, o) / 2147483648f;
                    default:
                        return 0f;
                }
            }

            public void Dispose()
            {
                Release(reader);
                reader = IntPtr.Zero;
                if (started) { MFShutdown(); started = false; }
            }
        }

        // ---- Manual COM plumbing -------------------------------------------------------------

        private sealed class GuidPin : IDisposable
        {
            private readonly byte[] bytes;
            private GCHandle handle;

            internal GuidPin(Guid guid)
            {
                bytes = guid.ToByteArray();
                handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            }

            internal IntPtr Ptr { get { return handle.AddrOfPinnedObject(); } }

            public void Dispose()
            {
                if (handle.IsAllocated) handle.Free();
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetUINT32Fn(IntPtr self, IntPtr key, out uint value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetUINT32Fn(IntPtr self, IntPtr key, uint value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetGUIDFn(IntPtr self, IntPtr key, out Guid value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetGUIDFn(IntPtr self, IntPtr key, IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetMajorTypeFn(IntPtr self, out Guid value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetStreamSelectionFn(IntPtr self, uint index, int selected);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetCurrentMediaTypeFn(IntPtr self, uint index, out IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetCurrentMediaTypeFn(IntPtr self, uint index, IntPtr reserved, IntPtr type);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadSampleFn(IntPtr self, uint index, uint flags, out uint actual, out uint streamFlags, out long timestamp, out IntPtr sample);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetPresentationAttributeFn(IntPtr self, uint index, IntPtr key, IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ConvertContiguousFn(IntPtr self, out IntPtr buffer);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int LockFn(IntPtr self, out IntPtr data, out uint maxLength, out uint currentLength);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UnlockFn(IntPtr self);

        private static T Function<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(obj);
            IntPtr address = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
        }

        private static void Release(IntPtr obj)
        {
            if (obj == IntPtr.Zero) return;
            try { Function<ReleaseFn>(obj, 2)(obj); } catch (Exception) { }
        }

        private static int CallGetUINT32(IntPtr obj, Guid key, out uint value)
        {
            using (GuidPin pin = new GuidPin(key)) return Function<GetUINT32Fn>(obj, 7)(obj, pin.Ptr, out value);
        }

        private static int CallSetUINT32(IntPtr obj, IntPtr keyPtr, uint value)
        {
            return Function<SetUINT32Fn>(obj, 21)(obj, keyPtr, value);
        }

        private static int CallGetGUID(IntPtr obj, Guid key, out Guid value)
        {
            using (GuidPin pin = new GuidPin(key)) return Function<GetGUIDFn>(obj, 10)(obj, pin.Ptr, out value);
        }

        private static int CallSetGUID(IntPtr obj, IntPtr keyPtr, IntPtr valuePtr)
        {
            return Function<SetGUIDFn>(obj, 24)(obj, keyPtr, valuePtr);
        }

        private static int CallGetMajorType(IntPtr obj, out Guid value)
        {
            return Function<GetMajorTypeFn>(obj, 33)(obj, out value);
        }

        private static int CallSetStreamSelection(IntPtr obj, uint index, int selected)
        {
            return Function<SetStreamSelectionFn>(obj, 4)(obj, index, selected);
        }

        private static int CallGetCurrentMediaType(IntPtr obj, uint index, out IntPtr value)
        {
            return Function<GetCurrentMediaTypeFn>(obj, 6)(obj, index, out value);
        }

        private static int CallSetCurrentMediaType(IntPtr obj, uint index, IntPtr type)
        {
            return Function<SetCurrentMediaTypeFn>(obj, 7)(obj, index, IntPtr.Zero, type);
        }

        private static int CallReadSample(IntPtr obj, uint index, uint flags, out uint actual, out uint streamFlags, out long timestamp, out IntPtr sample)
        {
            return Function<ReadSampleFn>(obj, 9)(obj, index, flags, out actual, out streamFlags, out timestamp, out sample);
        }

        private static int CallGetPresentationAttribute(IntPtr obj, uint index, IntPtr keyPtr, IntPtr valuePtr)
        {
            return Function<GetPresentationAttributeFn>(obj, 12)(obj, index, keyPtr, valuePtr);
        }

        private static int CallConvertToContiguousBuffer(IntPtr obj, out IntPtr buffer)
        {
            return Function<ConvertContiguousFn>(obj, 41)(obj, out buffer);
        }

        private static int CallLock(IntPtr obj, out IntPtr data, out uint maxLength, out uint currentLength)
        {
            return Function<LockFn>(obj, 3)(obj, out data, out maxLength, out currentLength);
        }

        private static int CallUnlock(IntPtr obj)
        {
            return Function<UnlockFn>(obj, 4)(obj);
        }

        // sizeof(PROPVARIANT) for this x64 build.
        internal const int PropVariantBytes = 24;

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int PropVariantClear(IntPtr value);

        [DllImport("mfplat.dll", PreserveSig = true)]
        private static extern int MFStartup(uint version, uint flags);

        [DllImport("mfplat.dll", PreserveSig = true)]
        private static extern int MFShutdown();

        [DllImport("mfplat.dll", PreserveSig = true)]
        private static extern int MFCreateMediaType(out IntPtr mediaType);

        [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int MFCreateSourceReaderFromURL(string url, IntPtr attributes, out IntPtr reader);
    }
}
