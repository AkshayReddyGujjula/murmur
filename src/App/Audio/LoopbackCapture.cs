using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Audio
{
    public sealed class AudioEndpointInfo
    {
        public string DeviceId;
        public string FriendlyName;
        public AudioFormat Format;
        public bool IsBluetoothHandsFree;

        public static bool DetectBluetoothHandsFree(string friendlyName)
        {
            if (string.IsNullOrEmpty(friendlyName)) return false;
            string lower = friendlyName.ToLowerInvariant();
            if (lower.IndexOf("hands-free", StringComparison.Ordinal) >= 0) return true;
            if (lower.IndexOf("handsfree", StringComparison.Ordinal) >= 0) return true;
            if (lower.IndexOf("ag audio", StringComparison.Ordinal) >= 0) return true;
            if (lower.IndexOf("(hfp", StringComparison.Ordinal) >= 0) return true;
            if (lower.IndexOf(" hfp", StringComparison.Ordinal) >= 0) return true;
            return false;
        }
    }

    // Pure timeline aligner for a 16 kHz mono track. Keeps mic and loopback aligned to a shared
    // wall-clock anchor by inserting zero samples across loopback silence or device outages while
    // tolerating normal WASAPI packet jitter.
    public sealed class TrackTimelineAligner
    {
        public const int DefaultSampleRate = 16000;
        public const double DefaultJitterToleranceMs = 80.0;
        public const double DefaultIdleCushionMs = 120.0;
        public const double DefaultIdleStepMs = 250.0;

        private readonly int sampleRate;
        private readonly long jitterToleranceSamples;
        private long writtenSamples;

        public TrackTimelineAligner()
            : this(DefaultSampleRate, DefaultJitterToleranceMs)
        {
        }

        public TrackTimelineAligner(int sampleRate, double jitterToleranceMs)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            if (jitterToleranceMs < 0.0) throw new ArgumentOutOfRangeException("jitterToleranceMs");
            this.sampleRate = sampleRate;
            this.jitterToleranceSamples = (long)Math.Round(jitterToleranceMs * sampleRate / 1000.0);
        }

        public int SampleRate { get { return sampleRate; } }
        public long WrittenSamples { get { return writtenSamples; } }
        public double WrittenMs { get { return (double)writtenSamples * 1000.0 / (double)sampleRate; } }

        public void RecordWritten(long count)
        {
            if (count > 0) writtenSamples += count;
        }

        public long ComputePadBeforePacket(double packetStartMs)
        {
            if (packetStartMs <= 0.0 || double.IsNaN(packetStartMs) || double.IsInfinity(packetStartMs))
            {
                return 0;
            }
            long targetStart = (long)Math.Round(packetStartMs * sampleRate / 1000.0);
            long diff = targetStart - writtenSamples;
            if (diff > jitterToleranceSamples)
            {
                return diff;
            }
            return 0;
        }

        public long ComputeIdlePad(double nowMs)
        {
            return ComputeIdlePad(nowMs, DefaultIdleCushionMs, DefaultIdleStepMs);
        }

        public long ComputeIdlePad(double nowMs, double cushionMs, double minStepMs)
        {
            if (nowMs <= cushionMs || double.IsNaN(nowMs) || double.IsInfinity(nowMs))
            {
                return 0;
            }
            long target = (long)Math.Round((nowMs - cushionMs) * sampleRate / 1000.0);
            long diff = target - writtenSamples;
            long minStep = (long)Math.Round(minStepMs * sampleRate / 1000.0);
            if (diff >= minStep)
            {
                return diff;
            }
            return 0;
        }

        public long ComputeFinalPad(double endMs)
        {
            if (endMs <= 0.0 || double.IsNaN(endMs) || double.IsInfinity(endMs))
            {
                return 0;
            }
            long target = (long)Math.Round(endMs * sampleRate / 1000.0);
            long diff = target - writtenSamples;
            return diff > 0 ? diff : 0;
        }

        public static double ResolvePacketStartMs(
            ulong qpcPosition100Ns,
            bool timestampError,
            long anchorHns,
            double nowMs,
            double packetDurationMs)
        {
            double wallStart = nowMs - packetDurationMs;
            if (wallStart < 0.0) wallStart = 0.0;
            if (timestampError || qpcPosition100Ns == 0 || anchorHns <= 0)
            {
                return wallStart;
            }
            double qpcStart = ((double)qpcPosition100Ns - (double)anchorHns) / 10000.0;
            // Reject bogus driver QPC epochs that disagree wildly with the wall clock.
            if (qpcStart < -500.0 || Math.Abs(qpcStart - wallStart) > 5000.0)
            {
                return wallStart;
            }
            return qpcStart < 0.0 ? 0.0 : qpcStart;
        }
    }

    public interface IAudioStreamBackend
    {
        int Open(bool loopback, AutoResetEvent callbackEvent, out AudioEndpointInfo info, out string error);
        int Start();
        WasapiPacketStatus ReadNextPacket(
            ref byte[] buffer,
            out int byteCount,
            out int frameCount,
            out bool silent,
            out bool discontinuity,
            out ulong qpcPosition100Ns,
            out bool timestampError,
            out int hresult);
        void Stop();
        void Close();
    }

    // Shared-mode WASAPI stream backend supporting both default capture (mic) and default render loopback.
    // All methods must be called from the single owning MTA thread.
    public sealed class WasapiAudioStreamBackend : IAudioStreamBackend
    {
        private WasapiNative.IMMDeviceEnumerator enumerator;
        private WasapiNative.IMMDevice device;
        private WasapiNative.IAudioClient audioClient;
        private WasapiNative.IAudioCaptureClient captureClient;
        private AudioFormat openFormat;
        private bool started;

        public int Open(bool loopback, AutoResetEvent callbackEvent, out AudioEndpointInfo info, out string error)
        {
            info = null;
            error = null;
            IntPtr mixFormatPtr = IntPtr.Zero;

            try
            {
                enumerator = (WasapiNative.IMMDeviceEnumerator)new WasapiNative.MMDeviceEnumeratorComObject();
                int dataFlow = loopback ? WasapiNative.EDataFlowRender : WasapiNative.EDataFlowCapture;
                int hr = enumerator.GetDefaultAudioEndpoint(dataFlow, WasapiNative.ERoleConsole, out device);
                if (hr < 0 || device == null)
                {
                    error = hr == WasapiNative.ErrorNotFound
                        ? (loopback ? "No default output audio device was found." : "No default capture microphone was found.")
                        : "GetDefaultAudioEndpoint failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }

                string deviceId = null;
                try { device.GetId(out deviceId); }
                catch (Exception) { deviceId = null; }
                string friendlyName = WasapiNative.TryGetDeviceFriendlyName(device);

                Guid iidClient = WasapiNative.IidAudioClient;
                object clientObj;
                hr = device.Activate(ref iidClient, WasapiNative.ClsCtxAll, IntPtr.Zero, out clientObj);
                if (hr < 0 || clientObj == null)
                {
                    error = "IMMDevice.Activate(IAudioClient) failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }
                audioClient = (WasapiNative.IAudioClient)clientObj;

                hr = audioClient.GetMixFormat(out mixFormatPtr);
                if (hr < 0 || mixFormatPtr == IntPtr.Zero)
                {
                    error = "IAudioClient.GetMixFormat failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }

                string parseError;
                if (!AudioFormat.TryParse(mixFormatPtr, out openFormat, out parseError))
                {
                    error = "Unsupported WASAPI mix format: " + parseError;
                    Close();
                    return -1;
                }

                long defaultPeriod = 0;
                long minPeriod = 0;
                audioClient.GetDevicePeriod(out defaultPeriod, out minPeriod);
                long bufferDuration = loopback ? 1000000L : WasapiNative.TargetBufferDurationHns;
                if (defaultPeriod > 0)
                {
                    long minSuggested = loopback ? defaultPeriod * 4L : defaultPeriod;
                    if (minSuggested > bufferDuration) bufferDuration = minSuggested;
                }

                uint streamFlags = loopback
                    ? WasapiNative.AudclntStreamFlagsLoopback
                    : (callbackEvent != null ? WasapiNative.AudclntStreamFlagsEventCallback : 0u);

                hr = audioClient.Initialize(
                    WasapiNative.AudclntShareModeShared,
                    streamFlags,
                    bufferDuration,
                    0L,
                    mixFormatPtr,
                    IntPtr.Zero);
                if (hr < 0)
                {
                    error = hr == WasapiNative.AudclntEDeviceInUse
                        ? "Audio device is in exclusive use by another app (" + WasapiNative.FormatHr(hr) + ")."
                        : "IAudioClient.Initialize failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr;
                }

                if (!loopback && callbackEvent != null)
                {
                    IntPtr eventHandle = callbackEvent.SafeWaitHandle.DangerousGetHandle();
                    hr = audioClient.SetEventHandle(eventHandle);
                    if (hr < 0)
                    {
                        error = "IAudioClient.SetEventHandle failed (" + WasapiNative.FormatHr(hr) + ").";
                        Close();
                        return hr;
                    }
                }

                Guid iidCapture = WasapiNative.IidAudioCaptureClient;
                object captureObj;
                hr = audioClient.GetService(ref iidCapture, out captureObj);
                if (hr < 0 || captureObj == null)
                {
                    error = "IAudioClient.GetService(IAudioCaptureClient) failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }
                captureClient = (WasapiNative.IAudioCaptureClient)captureObj;

                info = new AudioEndpointInfo();
                info.DeviceId = deviceId ?? "";
                info.FriendlyName = friendlyName ?? "";
                info.Format = openFormat;
                info.IsBluetoothHandsFree = AudioEndpointInfo.DetectBluetoothHandsFree(friendlyName);
                return 0;
            }
            catch (Exception ex)
            {
                error = "WASAPI open failed (" + ex.GetType().Name + ").";
                Close();
                return ex is COMException ? ((COMException)ex).ErrorCode : -1;
            }
            finally
            {
                if (mixFormatPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(mixFormatPtr);
                }
            }
        }

        public int Start()
        {
            if (audioClient == null) return -1;
            int hr = audioClient.Start();
            if (hr >= 0) started = true;
            return hr;
        }

        public WasapiPacketStatus ReadNextPacket(
            ref byte[] buffer,
            out int byteCount,
            out int frameCount,
            out bool silent,
            out bool discontinuity,
            out ulong qpcPosition100Ns,
            out bool timestampError,
            out int hresult)
        {
            byteCount = 0;
            frameCount = 0;
            silent = false;
            discontinuity = false;
            qpcPosition100Ns = 0;
            timestampError = false;
            hresult = 0;

            if (captureClient == null || openFormat == null)
            {
                hresult = -1;
                return WasapiPacketStatus.Error;
            }

            uint nextPacketFrames;
            int hr = captureClient.GetNextPacketSize(out nextPacketFrames);
            if (hr == WasapiNative.AudclntEDeviceInvalidated)
            {
                hresult = hr;
                return WasapiPacketStatus.DeviceInvalidated;
            }
            if (hr < 0)
            {
                hresult = hr;
                return WasapiPacketStatus.Error;
            }
            if (nextPacketFrames == 0)
            {
                return WasapiPacketStatus.Empty;
            }

            IntPtr dataPtr;
            uint numFrames;
            uint flags;
            ulong devicePos;
            ulong qpcPos;
            hr = captureClient.GetBuffer(out dataPtr, out numFrames, out flags, out devicePos, out qpcPos);
            if (hr == WasapiNative.AudclntSBufferEmpty)
            {
                return WasapiPacketStatus.Empty;
            }
            if (hr == WasapiNative.AudclntEDeviceInvalidated)
            {
                hresult = hr;
                return WasapiPacketStatus.DeviceInvalidated;
            }
            if (hr < 0)
            {
                hresult = hr;
                return WasapiPacketStatus.Error;
            }

            try
            {
                if (numFrames == 0)
                {
                    return WasapiPacketStatus.Empty;
                }
                if (numFrames > (uint)(int.MaxValue / openFormat.BlockAlign))
                {
                    hresult = -1;
                    return WasapiPacketStatus.Error;
                }

                frameCount = (int)numFrames;
                silent = (flags & WasapiNative.AudclntBufferFlagsSilent) != 0;
                discontinuity = (flags & WasapiNative.AudclntBufferFlagsDataDiscontinuity) != 0;
                timestampError = (flags & WasapiNative.AudclntBufferFlagsTimestampError) != 0;
                qpcPosition100Ns = qpcPos;

                if (!silent)
                {
                    int needed = frameCount * openFormat.BlockAlign;
                    if (dataPtr == IntPtr.Zero)
                    {
                        silent = true;
                    }
                    else
                    {
                        if (buffer == null || buffer.Length < needed)
                        {
                            buffer = new byte[needed];
                        }
                        Marshal.Copy(dataPtr, buffer, 0, needed);
                        byteCount = needed;
                    }
                }
                return WasapiPacketStatus.Data;
            }
            finally
            {
                try { captureClient.ReleaseBuffer(numFrames); }
                catch (Exception) { }
            }
        }

        public void Stop()
        {
            if (audioClient != null && started)
            {
                started = false;
                try { audioClient.Stop(); }
                catch (Exception) { }
            }
        }

        public void Close()
        {
            Stop();
            ReleaseCom(ref captureClient);
            ReleaseCom(ref audioClient);
            ReleaseCom(ref device);
            ReleaseCom(ref enumerator);
            openFormat = null;
        }

        private static void ReleaseCom<T>(ref T instance) where T : class
        {
            T local = instance;
            instance = null;
            if (local == null) return;
            try
            {
                if (Marshal.IsComObject(local)) Marshal.FinalReleaseComObject(local);
            }
            catch (Exception) { }
        }
    }

    // Runs one independent audio track (Mic or Loopback) on a dedicated MTA thread, resampling
    // to 16 kHz mono s16, zero-filling silence/gaps against a shared clock anchor, and recovering
    // from device changes with exponential backoff. Never stops sibling tracks on failure.
    public sealed class MeetingAudioStream : IDisposable
    {
        public const int OutputSampleRate = 16000;
        private const int MaxZeroChunk = 4096;
        private const int LoopbackPollMs = 15;
        private const int MicEventWaitMs = 100;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, [MarshalAs(UnmanagedType.Bool)] bool bWaitAll, uint dwMilliseconds);

        private readonly bool loopback;
        private readonly string label;
        private readonly Func<IAudioStreamBackend> backendFactory;
        private readonly Func<double> elapsedMsProvider;
        private readonly long anchorHns;
        private readonly Action<short[], int, int> onSamples;
        private readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
        private readonly TrackTimelineAligner aligner = new TrackTimelineAligner(OutputSampleRate, TrackTimelineAligner.DefaultJitterToleranceMs);
        private readonly short[] zeroChunk = new short[MaxZeroChunk];

        private Thread worker;
        private volatile bool stopping;
        private bool started;
        private bool disposed;

        public event Action<float> Level;
        public event Action<AudioEndpointInfo> DeviceOpened;
        public event Action<long, long, string> GapRecorded;
        public event Action<string> Diagnostic;

        public MeetingAudioStream(
            bool loopback,
            string label,
            long anchorStopwatchTicks,
            Action<short[], int, int> onSamples)
            : this(
                loopback,
                label,
                CreateDefaultBackend,
                CreateStopwatchClock(anchorStopwatchTicks),
                StopwatchTicksToHns(anchorStopwatchTicks),
                onSamples)
        {
        }

        public MeetingAudioStream(
            bool loopback,
            string label,
            Func<IAudioStreamBackend> backendFactory,
            Func<double> elapsedMsProvider,
            long anchorHns,
            Action<short[], int, int> onSamples)
        {
            if (backendFactory == null) throw new ArgumentNullException("backendFactory");
            if (elapsedMsProvider == null) throw new ArgumentNullException("elapsedMsProvider");
            if (onSamples == null) throw new ArgumentNullException("onSamples");
            this.loopback = loopback;
            this.label = string.IsNullOrEmpty(label) ? (loopback ? "Them" : "You") : label;
            this.backendFactory = backendFactory;
            this.elapsedMsProvider = elapsedMsProvider;
            this.anchorHns = anchorHns;
            this.onSamples = onSamples;
        }

        public static long StopwatchTicksToHns(long ticks)
        {
            return (long)((double)ticks * (10000000.0 / (double)Stopwatch.Frequency));
        }

        private static Func<double> CreateStopwatchClock(long anchorTicks)
        {
            double freqMs = (double)Stopwatch.Frequency / 1000.0;
            return delegate
            {
                long delta = Stopwatch.GetTimestamp() - anchorTicks;
                return delta > 0 ? (double)delta / freqMs : 0.0;
            };
        }

        private static IAudioStreamBackend CreateDefaultBackend()
        {
            return new WasapiAudioStreamBackend();
        }

        public long WrittenSamples { get { return aligner.WrittenSamples; } }

        public void Start()
        {
            if (started || disposed) return;
            started = true;
            worker = new Thread(RunLoop);
            worker.IsBackground = true;
            worker.Name = "MeetingAudio-" + label;
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        public void Stop(int joinTimeoutMs)
        {
            stopping = true;
            try { stopEvent.Set(); }
            catch (ObjectDisposedException) { }
            Thread w = worker;
            if (w != null && w.IsAlive && Thread.CurrentThread != w)
            {
                try { w.Join(joinTimeoutMs > 0 ? joinTimeoutMs : 4000); }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Stop(4000);
            try { stopEvent.Close(); }
            catch (Exception) { }
        }

        private void RunLoop()
        {
            int backoffMs = 250;
            bool inGap = false;
            long gapStartMs = 0;
            string gapReason = null;

            while (!stopping)
            {
                IAudioStreamBackend backend = null;
                AutoResetEvent readyEvent = null;
                try
                {
                    backend = backendFactory();
                    if (backend == null)
                    {
                        EnterGap(ref inGap, ref gapStartMs, ref gapReason, "Audio backend unavailable");
                        WaitBackoff(ref backoffMs);
                        continue;
                    }

                    if (!loopback) readyEvent = new AutoResetEvent(false);
                    AudioEndpointInfo info;
                    string openError;
                    int openHr = backend.Open(loopback, readyEvent, out info, out openError);
                    if (stopping) break;
                    if (openHr != 0 || info == null || info.Format == null)
                    {
                        string reason = string.IsNullOrEmpty(openError)
                            ? "Open failed (" + WasapiNative.FormatHr(openHr) + ")"
                            : openError;
                        Log(label + " stream open failed: " + reason);
                        EnterGap(ref inGap, ref gapStartMs, ref gapReason, reason);
                        WaitBackoff(ref backoffMs);
                        continue;
                    }

                    int startHr = backend.Start();
                    if (stopping) break;
                    if (startHr != 0)
                    {
                        string reason = "Start failed (" + WasapiNative.FormatHr(startHr) + ")";
                        Log(label + " stream start failed: " + reason);
                        EnterGap(ref inGap, ref gapStartMs, ref gapReason, reason);
                        WaitBackoff(ref backoffMs);
                        continue;
                    }

                    // Connected (or reconnected): close any open outage gap.
                    backoffMs = 250;
                    if (inGap)
                    {
                        long gapEnd = CurrentMs();
                        PadZeros(aligner.ComputePadBeforePacket(gapEnd));
                        RaiseGap(gapStartMs, gapEnd, gapReason);
                        inGap = false;
                        gapReason = null;
                    }

                    Log(label + " stream started: " + (string.IsNullOrEmpty(info.FriendlyName) ? "(default)" : info.FriendlyName)
                        + " (" + info.Format.ToString() + ").");
                    RaiseDeviceOpened(info);

                    string failureReason;
                    bool failed = CaptureLoop(backend, info.Format, readyEvent, out failureReason);
                    if (stopping) break;
                    if (failed)
                    {
                        Log(label + " stream interrupted: " + failureReason + "; reopening...");
                        EnterGap(ref inGap, ref gapStartMs, ref gapReason, failureReason);
                        WaitBackoff(ref backoffMs);
                    }
                }
                catch (Exception ex)
                {
                    if (stopping) break;
                    string reason = "Capture error (" + ex.GetType().Name + ")";
                    Log(label + " stream error: " + reason);
                    EnterGap(ref inGap, ref gapStartMs, ref gapReason, reason);
                    WaitBackoff(ref backoffMs);
                }
                finally
                {
                    if (backend != null)
                    {
                        try { backend.Close(); }
                        catch (Exception) { }
                    }
                    if (readyEvent != null)
                    {
                        try { readyEvent.Close(); }
                        catch (Exception) { }
                    }
                }
            }

            // Stopping: finalize any open gap and pad timeline to stop timestamp.
            double endMs = elapsedMsProvider();
            PadZeros(aligner.ComputeFinalPad(endMs));
            if (inGap)
            {
                RaiseGap(gapStartMs, (long)Math.Round(endMs), gapReason);
            }
            EmitLevel(0f);
        }

        private bool CaptureLoop(IAudioStreamBackend backend, AudioFormat format, AutoResetEvent readyEvent, out string failureReason)
        {
            failureReason = null;
            PcmResampler resampler = new PcmResampler(format.SampleRate, OutputSampleRate);
            int initialBytes = format.BlockAlign * Math.Max(format.SampleRate / 25, 256);
            if (initialBytes < 4096) initialBytes = 4096;
            byte[] raw = new byte[initialBytes];
            float[] mono = new float[2048];
            short[] resampled = new short[2048];

            double levelSumSq = 0.0;
            int levelSamples = 0;
            double lastLevelMs = elapsedMsProvider() - 40.0;

            bool stopRef = false;
            bool readyRef = false;
            IntPtr[] waitHandles = null;
            try
            {
                if (readyEvent != null)
                {
                    stopEvent.SafeWaitHandle.DangerousAddRef(ref stopRef);
                    readyEvent.SafeWaitHandle.DangerousAddRef(ref readyRef);
                    waitHandles = new IntPtr[]
                    {
                        stopEvent.SafeWaitHandle.DangerousGetHandle(),
                        readyEvent.SafeWaitHandle.DangerousGetHandle()
                    };
                }

                while (!stopping)
                {
                    if (waitHandles != null)
                    {
                        WaitForMultipleObjects(2u, waitHandles, false, (uint)MicEventWaitMs);
                    }
                    else
                    {
                        stopEvent.WaitOne(LoopbackPollMs);
                    }
                    if (stopping) break;

                    bool gotPacket = false;
                    while (!stopping)
                    {
                        int byteCount;
                        int frameCount;
                        bool silent;
                        bool discontinuity;
                        ulong qpcPos;
                        bool timestampError;
                        int hr;
                        WasapiPacketStatus status = backend.ReadNextPacket(
                            ref raw,
                            out byteCount,
                            out frameCount,
                            out silent,
                            out discontinuity,
                            out qpcPos,
                            out timestampError,
                            out hr);

                        if (status == WasapiPacketStatus.Empty) break;
                        if (status == WasapiPacketStatus.DeviceInvalidated)
                        {
                            FlushResampler(resampler, ref resampled);
                            failureReason = "Device disconnected or changed (" + WasapiNative.FormatHr(hr) + ")";
                            return true;
                        }
                        if (status == WasapiPacketStatus.Error)
                        {
                            FlushResampler(resampler, ref resampled);
                            failureReason = "Capture read failed (" + WasapiNative.FormatHr(hr) + ")";
                            return true;
                        }
                        if (frameCount <= 0) continue;

                        gotPacket = true;
                        double nowMs = elapsedMsProvider();
                        double packetDurationMs = (double)frameCount * 1000.0 / (double)format.SampleRate;
                        double packetStartMs = TrackTimelineAligner.ResolvePacketStartMs(
                            qpcPos, timestampError, anchorHns, nowMs, packetDurationMs);

                        long padSamples = aligner.ComputePadBeforePacket(packetStartMs);
                        if (padSamples > 0)
                        {
                            FlushResampler(resampler, ref resampled);
                            resampler.Reset();
                            PadZeros(padSamples);
                        }

                        if (mono.Length < frameCount) mono = new float[frameCount];
                        int monoFrames;
                        if (silent)
                        {
                            Array.Clear(mono, 0, frameCount);
                            monoFrames = frameCount;
                        }
                        else
                        {
                            monoFrames = PcmConverter.DecodeAndDownmixToMono(format, raw, byteCount, mono, frameCount);
                        }
                        if (monoFrames <= 0) continue;

                        if (!silent)
                        {
                            double sumSq = levelSumSq;
                            for (int i = 0; i < monoFrames; i++)
                            {
                                double v = (double)mono[i];
                                sumSq += v * v;
                            }
                            levelSumSq = sumSq;
                        }
                        levelSamples += monoFrames;

                        int maxOut = resampler.MaxOutputSamples(monoFrames);
                        if (resampled.Length < maxOut) resampled = new short[maxOut];
                        int outSamples = resampler.Process(mono, 0, monoFrames, resampled, 0);
                        if (outSamples > 0)
                        {
                            EmitSamples(resampled, 0, outSamples);
                        }

                        if (nowMs - lastLevelMs >= 40.0)
                        {
                            lastLevelMs = nowMs;
                            double rms = levelSamples > 0 ? Math.Sqrt(levelSumSq / (double)levelSamples) : 0.0;
                            levelSumSq = 0.0;
                            levelSamples = 0;
                            if (rms > 1.0) rms = 1.0;
                            if (rms < 0.0 || double.IsNaN(rms)) rms = 0.0;
                            EmitLevel(LevelMath.ToMeter((float)rms));
                        }
                    }

                    if (!gotPacket && !stopping)
                    {
                        double nowMs = elapsedMsProvider();
                        long idlePad = aligner.ComputeIdlePad(nowMs);
                        if (idlePad > 0)
                        {
                            PadZeros(idlePad);
                        }
                        if (nowMs - lastLevelMs >= 80.0)
                        {
                            lastLevelMs = nowMs;
                            levelSumSq = 0.0;
                            levelSamples = 0;
                            EmitLevel(0f);
                        }
                    }
                }

                FlushResampler(resampler, ref resampled);
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (readyRef) readyEvent.SafeWaitHandle.DangerousRelease();
                if (stopRef) stopEvent.SafeWaitHandle.DangerousRelease();
            }
        }

        private void FlushResampler(PcmResampler resampler, ref short[] resampled)
        {
            if (resampler == null) return;
            int maxFlush = resampler.MaxOutputSamples(resampler.HalfTaps + 16);
            if (maxFlush <= 0) return;
            if (resampled.Length < maxFlush) resampled = new short[maxFlush];
            int flushed = resampler.Flush(resampled, 0);
            if (flushed > 0)
            {
                EmitSamples(resampled, 0, flushed);
            }
        }

        private void PadZeros(long sampleCount)
        {
            long remaining = sampleCount;
            while (remaining > 0)
            {
                int chunk = remaining > MaxZeroChunk ? MaxZeroChunk : (int)remaining;
                EmitSamples(zeroChunk, 0, chunk);
                remaining -= chunk;
            }
        }

        private void EmitSamples(short[] samples, int offset, int count)
        {
            if (count <= 0) return;
            aligner.RecordWritten(count);
            try { onSamples(samples, offset, count); }
            catch (Exception) { }
        }

        private void EnterGap(ref bool inGap, ref long gapStartMs, ref string gapReason, string reason)
        {
            if (!inGap)
            {
                inGap = true;
                gapStartMs = CurrentMs();
                gapReason = reason;
            }
            else if (string.IsNullOrEmpty(gapReason))
            {
                gapReason = reason;
            }
            EmitLevel(0f);
        }

        private void WaitBackoff(ref int backoffMs)
        {
            int remaining = backoffMs;
            while (remaining > 0 && !stopping)
            {
                int step = remaining > 250 ? 250 : remaining;
                stopEvent.WaitOne(step);
                remaining -= step;
                if (!stopping)
                {
                    long idlePad = aligner.ComputeIdlePad(elapsedMsProvider());
                    if (idlePad > 0) PadZeros(idlePad);
                }
            }
            backoffMs = Math.Min(4000, backoffMs * 2);
        }

        private long CurrentMs()
        {
            double ms = elapsedMsProvider();
            return ms > 0.0 ? (long)Math.Round(ms) : 0L;
        }

        private void EmitLevel(float value)
        {
            Action<float> handler = Level;
            if (handler == null) return;
            try { handler(value); }
            catch (Exception) { }
        }

        private void RaiseDeviceOpened(AudioEndpointInfo info)
        {
            Action<AudioEndpointInfo> handler = DeviceOpened;
            if (handler == null) return;
            try { handler(info); }
            catch (Exception) { }
        }

        private void RaiseGap(long startMs, long endMs, string reason)
        {
            if (endMs < startMs) endMs = startMs;
            Log(label + " audio gap " + startMs + ".." + endMs + " ms (" + (reason ?? "interrupted") + ").");
            Action<long, long, string> handler = GapRecorded;
            if (handler == null) return;
            try { handler(startMs, endMs, reason ?? "interrupted"); }
            catch (Exception) { }
        }

        private void Log(string message)
        {
            Action<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(message); }
            catch (Exception) { }
        }
    }
}
