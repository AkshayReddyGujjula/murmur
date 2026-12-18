using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Audio
{
    public sealed class MicLevelMeter : IDisposable
    {
        // Stop/Dispose drain in-flight callbacks. Handlers must stay short and
        // must not synchronously marshal to a UI thread which may be stopping us.
        public event Action<float> Level;
        public event Action<string> Error;
        public event Action<string> Diagnostic;
        public event Action ClippingDetected;
        public event Action CaptureStarted;

        private const uint WhdrDone = 0x1;
        private const int BufferCount = 4;
        private const int BufferBytes = 1024;
        private const int CallbackWaitMs = 200;
        private const int CaptureDrainTimeoutMs = 50;
        private const int MaxDrainPackets = 8;

        private static readonly int WaveHdrSize = Marshal.SizeOf(typeof(WAVEHDR));
        private static readonly int WaveHdrOffsetLpData = Marshal.OffsetOf(typeof(WAVEHDR), "lpData").ToInt32();
        private static readonly int WaveHdrOffsetBytesRecorded = Marshal.OffsetOf(typeof(WAVEHDR), "dwBytesRecorded").ToInt32();
        private static readonly int WaveHdrOffsetFlags = Marshal.OffsetOf(typeof(WAVEHDR), "dwFlags").ToInt32();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, [MarshalAs(UnmanagedType.Bool)] bool bWaitAll, uint dwMilliseconds);

        // One physical worker and at most one replaceable pending request. A
        // hung driver must never accumulate waiting threads on repeated takes.
        private sealed class Session
        {
            public readonly ManualResetEvent Cancel = new ManualResetEvent(false);
            public readonly object DrainSync = new object();
            public volatile bool Cancelled;
            public volatile bool StopRequested;
            public volatile bool OutputActive = true;
            public volatile bool Sealed;
            public bool CaptureActive;
            public bool CaptureCompleted;
            public Thread Worker;
            public bool ReleaseFailed;
            public bool FaultReported;
            public bool CaptureStartedRaised;
        }

        // If a driver refuses Close it may still signal this callback handle.
        // Keep it rooted until process exit rather than let its OS value be reused.
        private static readonly List<AutoResetEvent> retainedCallbacks = new List<AutoResetEvent>();

        private readonly object gate = new object();
        private readonly object emitGate = new object();
        private readonly Func<IWasapiCapture> wasapiFactory;
        private readonly Func<IMicNative> nativeFactory;
        private readonly TakeAudioBuffer takeBuffer;
        private readonly Func<int> ticks;
        private bool disposed;
        private bool running;
        private volatile bool enableDsp = true;
        private volatile Action<short[], int> backupSink;
        private Session current;
        private Session active;
        private Session blocked;

        public MicLevelMeter() : this((TakeAudioBuffer)null)
        {
        }

        public MicLevelMeter(TakeAudioBuffer takeBuffer)
            : this(CreateDefaultWasapi, CreateDefaultWaveIn, takeBuffer, DefaultTicks)
        {
        }

        internal MicLevelMeter(Func<IMicNative> nativeFactory)
            : this(nativeFactory, DefaultTicks)
        {
        }

        internal MicLevelMeter(Func<IMicNative> nativeFactory, Func<int> ticks)
            : this(null, nativeFactory != null ? nativeFactory : (Func<IMicNative>)CreateDefaultWaveIn, null, ticks)
        {
        }

        internal MicLevelMeter(
            Func<IWasapiCapture> wasapiFactory,
            Func<IMicNative> fallbackFactory,
            TakeAudioBuffer takeBuffer,
            Func<int> ticks)
        {
            if (ticks == null) throw new ArgumentNullException("ticks");
            this.wasapiFactory = wasapiFactory;
            this.nativeFactory = fallbackFactory;
            this.takeBuffer = takeBuffer;
            this.ticks = ticks;
        }

        private static IWasapiCapture CreateDefaultWasapi()
        {
            return new WasapiCapture();
        }

        private static IMicNative CreateDefaultWaveIn()
        {
            return new WaveInMicNative();
        }

        private static int DefaultTicks()
        {
            return unchecked((int)(long)((double)Stopwatch.GetTimestamp() * 1000.0 / (double)Stopwatch.Frequency));
        }

        // True once Start is accepted and until Stop, Dispose or a driver fault,
        // even while the worker is still opening or releasing the driver.
        public bool IsRunning
        {
            get
            {
                lock (gate)
                {
                    return running;
                }
            }
        }

        // Enables smart downmix + MicAudioProcessor DSP before resampling (default true).
        public bool EnableDsp
        {
            get { return enableDsp; }
            set { enableDsp = value; }
        }

        // Optional synchronous sink for each published 16 kHz PCM packet (including the
        // resampler flush tail). Implementations must copy and must not perform disk I/O.
        public Action<short[], int> BackupSink
        {
            get { return backupSink; }
            set { backupSink = value; }
        }

        public void SetBackupSink(Action<short[], int> sink)
        {
            backupSink = sink;
        }

        public void Start()
        {
            Session session = null;
            bool launch = false;
            lock (gate)
            {
                if (disposed || running)
                {
                    return;
                }
                if (blocked == null)
                {
                    running = true;
                    if (current != null && current != active) current.Cancel.Close();
                    session = new Session();
                    current = session;
                    launch = active == null;
                    if (launch) active = session;
                }
            }
            if (session == null) { ReportBlockedRequest(); return; }
            if (launch) StartWorker(session);
        }

        private void StartWorker(Session session)
        {
            try
            {
                session.Worker = new Thread(delegate() { SessionLoop(session); });
                session.Worker.IsBackground = true;
                session.Worker.Name = "MicLevelMeter";
                session.Worker.SetApartmentState(ApartmentState.MTA);
                session.Worker.Start();
            }
            catch (Exception)
            {
                RaiseErrorIfLive(session, "Microphone could not be opened.");
                MarkStartFailed(session);
                FinishSession(session);
            }
        }

        public void Stop()
        {
            Session session;
            lock (gate)
            {
                if (running)
                {
                    running = false;
                    if (current != null)
                    {
                        // Graceful stop: let the worker drain already-queued
                        // packets and flush the resampler tail before exiting.
                        current.StopRequested = true;
                        current.Cancel.Set();
                    }
                }
                session = current;
            }

            // Wait only for the bounded drain (never for a new WASAPI event or
            // for slow device close), unless Stop is called from the worker itself.
            if (session != null && session.Worker != Thread.CurrentThread)
            {
                WaitForCaptureDrain(session);
            }

            // Seal once the bounded drain window ends so a late driver packet
            // after a drain timeout can never reach a newer take's buffer.
            if (session != null)
            {
                lock (gate)
                {
                    session.Sealed = true;
                    session.OutputActive = false;
                }
            }

            // Suppress levels and buffer appends before returning. The worker still
            // owns device stop/reset/close and may take as long as the driver takes.
            lock (emitGate)
            {
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (!disposed)
                {
                    disposed = true;
                    running = false;
                    if (active != null)
                    {
                        active.Cancelled = true;
                        active.OutputActive = false;
                        active.Cancel.Set();
                    }
                    if (current != null && current != active)
                    {
                        current.Cancelled = true;
                        current.OutputActive = false;
                        current.Cancel.Close();
                        current = active;
                    }
                }
            }
            lock (emitGate)
            {
            }
        }

        private void SessionLoop(Session session)
        {
            bool faultReported = false;
            try
            {
                if (IsCancelled(session))
                {
                    return;
                }

                if (wasapiFactory != null)
                {
                    if (TryRunWasapiSession(session, out faultReported))
                    {
                        return;
                    }
                    if (IsCancelled(session))
                    {
                        return;
                    }
                    if (nativeFactory == null)
                    {
                        faultReported = true;
                        RaiseErrorIfLive(session, "Microphone could not be opened.");
                        MarkStartFailed(session);
                        return;
                    }
                }

                RunWaveInSession(session, ref faultReported);
            }
            catch (Exception)
            {
                if (!faultReported)
                {
                    faultReported = true;
                    RaiseErrorIfLive(session, "Microphone could not be opened.");
                }
                MarkStartFailed(session);
            }
            finally
            {
                session.FaultReported = faultReported;
                FinishSession(session);
            }
        }

        // Returns true if WASAPI handled (or cancelled) this session; returns false if WASAPI
        // initialization failed and the caller should fall back to waveIn.
        private bool TryRunWasapiSession(Session session, out bool faultReported)
        {
            faultReported = false;
            IWasapiCapture wasapi = null;
            AutoResetEvent ready = null;
            try
            {
                try
                {
                    wasapi = wasapiFactory();
                }
                catch (Exception ex)
                {
                    FallbackFromWasapi(session, "WASAPI factory failed (" + ex.GetType().Name + ").");
                    return false;
                }
                if (wasapi == null)
                {
                    FallbackFromWasapi(session, "WASAPI capture backend was null.");
                    return false;
                }

                ready = new AutoResetEvent(false);
                AudioFormat format;
                string openError;
                int openResult;
                Stopwatch openClock = Stopwatch.StartNew();
                try
                {
                    openResult = wasapi.Open(ready, out format, out openError);
                }
                catch (Exception ex)
                {
                    openResult = -1;
                    format = null;
                    openError = "WASAPI open threw " + ex.GetType().Name + ".";
                }
                double openMs = openClock.Elapsed.TotalMilliseconds;

                if (IsCancelled(session))
                {
                    return true;
                }
                if (openResult != 0 || format == null)
                {
                    string reason = !string.IsNullOrEmpty(openError)
                        ? openError
                        : "WASAPI open failed (" + WasapiNative.FormatHr(openResult) + ").";
                    FallbackFromWasapi(session, reason);
                    return false;
                }

                int startResult;
                Stopwatch startClock = Stopwatch.StartNew();
                try
                {
                    startResult = wasapi.Start();
                }
                catch (Exception ex)
                {
                    FallbackFromWasapi(session, "WASAPI start threw " + ex.GetType().Name + ".");
                    return false;
                }
                double startMs = startClock.Elapsed.TotalMilliseconds;

                if (IsCancelled(session))
                {
                    return true;
                }
                if (startResult != 0)
                {
                    FallbackFromWasapi(session, "WASAPI start failed (" + WasapiNative.FormatHr(startResult) + ").");
                    return false;
                }

                RaiseDiagnostic("WASAPI capture started (" + format.ToString() + ").");

                if (WasapiCaptureLoop(session, wasapi, format, ready, openMs, startMs))
                {
                    faultReported = true;
                }
                return true;
            }
            finally
            {
                if (wasapi != null)
                {
                    try { wasapi.Close(); }
                    catch (Exception) { }
                }
                if (ready != null)
                {
                    try { ready.Close(); }
                    catch (Exception) { }
                }
            }
        }

        private void FallbackFromWasapi(Session session, string reason)
        {
            if (takeBuffer != null && IsLive(session))
            {
                takeBuffer.MarkUnavailable(reason);
            }
            if (nativeFactory != null)
            {
                RaiseDiagnostic("WASAPI capture unavailable (" + reason + "); falling back to waveIn meter.");
            }
            else
            {
                RaiseDiagnostic("WASAPI capture unavailable (" + reason + ").");
            }
        }

        private bool WasapiCaptureLoop(Session session, IWasapiCapture wasapi, AudioFormat format, AutoResetEvent ready, double openMs, double startMs)
        {
            PcmResampler resampler = new PcmResampler(format.SampleRate, TakeAudioBuffer.SampleRate);
            MicAudioProcessor dsp = null;
            MultiChannelDownmixer downmixer = null;
            if (enableDsp)
            {
                dsp = new MicAudioProcessor(format.SampleRate);
                dsp.ClippingWarning += delegate { RaiseClippingDetected(session); };
                dsp.Reset();
                downmixer = new MultiChannelDownmixer();
            }
            int initialRawBytes = format.BlockAlign * Math.Max(format.SampleRate / 50, 256);
            if (initialRawBytes < 4096) initialRawBytes = 4096;
            byte[] raw = new byte[initialRawBytes];
            float[] mono = new float[2048];
            short[] resampled = new short[2048];
            double levelSumSq = 0.0;
            int levelSamples = 0;
            int localLastLevelTick = unchecked(ticks() - 33);

            if (!BeginCapture(session))
            {
                return false;
            }
            RaiseCaptureStarted(session);
            Stopwatch firstPacketClock = Stopwatch.StartNew();
            bool readinessLogged = false;

            try
            {
                bool cancelRef = false;
                bool readyRef = false;
                try
                {
                    session.Cancel.SafeWaitHandle.DangerousAddRef(ref cancelRef);
                    ready.SafeWaitHandle.DangerousAddRef(ref readyRef);
                    IntPtr[] nativeHandles = new IntPtr[]
                    {
                        session.Cancel.SafeWaitHandle.DangerousGetHandle(),
                        ready.SafeWaitHandle.DangerousGetHandle()
                    };

                    bool captureStopped = false;
                    bool skipWait = false;
                    while (!IsAborted(session))
                    {
                        if (!session.StopRequested && !skipWait)
                        {
                            WaitForMultipleObjects(2u, nativeHandles, false, (uint)CallbackWaitMs);
                            if (IsAborted(session))
                            {
                                break;
                            }
                        }

                        // Drain already-queued packets, bounded per pass. A graceful
                        // StopRequested pauses the capture client first so no new
                        // packets arrive while draining, and keeps the packet currently
                        // being processed plus the resampler tail.
                        int drainedPackets = 0;
                        while (!IsAborted(session) && drainedPackets < MaxDrainPackets)
                        {
                            if (session.StopRequested)
                            {
                                StopWasapiCaptureForDrain(wasapi, ref captureStopped);
                            }

                            int byteCount;
                            int frameCount;
                            bool silent;
                            int hr;
                            WasapiPacketStatus status;
                            try
                            {
                                status = wasapi.ReadNextPacket(ref raw, out byteCount, out frameCount, out silent, out hr);
                            }
                            catch (Exception)
                            {
                                RaiseErrorIfLive(session, "Microphone capture stopped unexpectedly.");
                                MarkStartFailed(session);
                                return true;
                            }

                            if (status == WasapiPacketStatus.Empty)
                            {
                                break;
                            }
                            if (status == WasapiPacketStatus.DeviceInvalidated)
                            {
                                RaiseDiagnostic("WASAPI capture device invalidated (" + WasapiNative.FormatHr(hr) + ").");
                                RaiseErrorIfLive(session, "Microphone disconnected or changed.");
                                MarkStartFailed(session);
                                return true;
                            }
                            if (status == WasapiPacketStatus.Error)
                            {
                                RaiseErrorIfLive(session, "Microphone capture stopped (" + WasapiNative.FormatHr(hr) + ").");
                                MarkStartFailed(session);
                                return true;
                            }
                            drainedPackets++;
                            if (frameCount <= 0)
                            {
                                continue;
                            }
                            if (!readinessLogged)
                            {
                                readinessLogged = true;
                                double firstPacketMs = firstPacketClock.Elapsed.TotalMilliseconds;
                                RaiseDiagnostic("WASAPI readiness: openMs="
                                    + openMs.ToString("0.0", CultureInfo.InvariantCulture)
                                    + ", startMs=" + startMs.ToString("0.0", CultureInfo.InvariantCulture)
                                    + ", firstPacketMs=" + firstPacketMs.ToString("0.0", CultureInfo.InvariantCulture) + ".");
                            }

                            if (mono.Length < frameCount)
                            {
                                mono = new float[frameCount];
                            }

                            int monoFrames;
                            double packetSumSq = 0.0;
                            if (silent)
                            {
                                Array.Clear(mono, 0, frameCount);
                                monoFrames = frameCount;
                                if (dsp != null)
                                {
                                    // Do not let a stale filter tail leak into the silence,
                                    // but keep the per-take clipping latch intact.
                                    dsp.ResetSignalState();
                                }
                            }
                            else if (dsp != null)
                            {
                                monoFrames = downmixer.Process(format, raw, byteCount, mono, frameCount, out packetSumSq);
                                if (monoFrames > 0)
                                {
                                    if (downmixer.LastRejectedClippedSamples > 0)
                                    {
                                        dsp.NotifyPreGainClipping(downmixer.LastRejectedClippedSamples);
                                    }
                                    dsp.ProcessInPlace(mono, monoFrames);
                                }
                            }
                            else
                            {
                                monoFrames = PcmConverter.DecodeAndDownmixToMono(format, raw, byteCount, mono, frameCount, out packetSumSq);
                            }
                            if (monoFrames <= 0)
                            {
                                continue;
                            }

                            if (!silent)
                            {
                                levelSumSq += packetSumSq;
                            }
                            levelSamples += monoFrames;

                            int maxOut = resampler.MaxOutputSamples(monoFrames);
                            if (resampled.Length < maxOut)
                            {
                                resampled = new short[maxOut];
                            }
                            int outSamples = resampler.Process(mono, 0, monoFrames, resampled, 0);

                            if (IsAborted(session))
                            {
                                break;
                            }

                            PublishWasapiPacket(session, resampled, outSamples, ref levelSumSq, ref levelSamples, ref localLastLevelTick);
                        }

                        if (IsAborted(session))
                        {
                            break;
                        }
                        if (session.StopRequested)
                        {
                            break;
                        }
                        skipWait = drainedPackets >= MaxDrainPackets;
                    }

                    if (session.StopRequested && !IsAborted(session))
                    {
                        StopWasapiCaptureForDrain(wasapi, ref captureStopped);
                        // Flush the resampler's filter delay so the final packet's
                        // trailing samples are published to the take buffer.
                        int flushCap = resampled.Length;
                        if (resampler.HalfTaps > 0 && resampler.InputRate != resampler.OutputRate)
                        {
                            long estimate = ((long)(resampler.HalfTaps + 2) * (long)resampler.OutputRate) / (long)resampler.InputRate + 16L;
                            if (estimate > (long)flushCap)
                            {
                                flushCap = estimate > (long)int.MaxValue ? int.MaxValue : (int)estimate;
                            }
                        }
                        if (resampled.Length < flushCap)
                        {
                            resampled = new short[flushCap];
                        }
                        int tailSamples = resampler.Flush(resampled, 0);
                        PublishWasapiPacket(session, resampled, tailSamples, ref levelSumSq, ref levelSamples, ref localLastLevelTick);
                    }
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
                finally
                {
                    if (readyRef) ready.SafeWaitHandle.DangerousRelease();
                    if (cancelRef) session.Cancel.SafeWaitHandle.DangerousRelease();
                }
                return false;
            }
            finally
            {
                CompleteCaptureDrain(session);
            }
        }

        private void PublishWasapiPacket(Session session, short[] pcm16, int sampleCount, ref double levelSumSq, ref int levelSamples, ref int localLastLevelTick)
        {
            lock (emitGate)
            {
                if (!IsOutputLive(session))
                {
                    return;
                }

                if (takeBuffer != null && sampleCount > 0)
                {
                    try
                    {
                        takeBuffer.Append(pcm16, 0, sampleCount);
                    }
                    catch (Exception)
                    {
                    }
                }

                if (sampleCount > 0)
                {
                    Action<short[], int> sink = backupSink;
                    if (sink != null)
                    {
                        try
                        {
                            sink(pcm16, sampleCount);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }

                if (levelSamples <= 0)
                {
                    return;
                }

                int now = ticks();
                if (unchecked(now - localLastLevelTick) < 33)
                {
                    return;
                }
                localLastLevelTick = now;

                double rms = Math.Sqrt(levelSumSq / (double)levelSamples);
                levelSumSq = 0.0;
                levelSamples = 0;
                if (rms > 1.0) rms = 1.0;
                if (rms < 0.0 || double.IsNaN(rms)) rms = 0.0;

                Action<float> handler = Level;
                if (handler == null)
                {
                    return;
                }
                try
                {
                    handler(LevelMath.ToMeter((float)rms));
                }
                catch (Exception)
                {
                }
            }
        }

        private void RunWaveInSession(Session session, ref bool faultReported)
        {
            IMicNative native = null;
            IntPtr handle = IntPtr.Zero;
            AutoResetEvent ready = null;
            IntPtr[] headers = new IntPtr[BufferCount];
            IntPtr[] data = new IntPtr[BufferCount];
            bool[] prepared = new bool[BufferCount];
            int headerSize = WaveHdrSize;

            try
            {
                if (IsCancelled(session))
                {
                    return;
                }

                try
                {
                    native = nativeFactory != null ? nativeFactory() : new WaveInMicNative();
                }
                catch (Exception)
                {
                    faultReported = true;
                    RaiseErrorIfLive(session, "Microphone could not be opened.");
                    MarkStartFailed(session);
                    return;
                }
                if (native == null)
                {
                    faultReported = true;
                    RaiseErrorIfLive(session, "Microphone could not be opened.");
                    MarkStartFailed(session);
                    return;
                }

                ready = new AutoResetEvent(false);
                int openResult = native.Open(out handle, ready);
                if (openResult != 0 || handle == IntPtr.Zero)
                {
                    handle = IntPtr.Zero;
                    faultReported = true;
                    RaiseErrorIfLive(session, "Microphone could not be opened (error " + openResult + ").");
                    MarkStartFailed(session);
                    return;
                }
                if (IsCancelled(session))
                {
                    return;
                }

                for (int i = 0; i < BufferCount; i++)
                {
                    headers[i] = Marshal.AllocHGlobal(headerSize);
                    data[i] = Marshal.AllocHGlobal(BufferBytes);

                    WAVEHDR header = new WAVEHDR();
                    header.lpData = data[i];
                    header.dwBufferLength = (uint)BufferBytes;
                    header.dwBytesRecorded = 0;
                    header.dwUser = IntPtr.Zero;
                    header.dwFlags = 0;
                    header.dwLoops = 0;
                    header.lpNext = IntPtr.Zero;
                    header.reserved = IntPtr.Zero;
                    Marshal.StructureToPtr(header, headers[i], false);

                    int prepareResult = native.PrepareHeader(handle, headers[i], headerSize);
                    if (prepareResult != 0)
                    {
                        faultReported = true;
                        RaiseErrorIfLive(session, "Microphone could not be opened (error " + prepareResult + ").");
                        MarkStartFailed(session);
                        return;
                    }
                    prepared[i] = true;

                    if (IsCancelled(session))
                    {
                        return;
                    }

                    int addResult = native.AddBuffer(handle, headers[i], headerSize);
                    if (addResult != 0)
                    {
                        faultReported = true;
                        RaiseErrorIfLive(session, "Microphone could not be opened (error " + addResult + ").");
                        MarkStartFailed(session);
                        return;
                    }
                    if (IsCancelled(session))
                    {
                        return;
                    }
                }

                int startResult = native.Start(handle);
                if (startResult != 0)
                {
                    faultReported = true;
                    RaiseErrorIfLive(session, "Microphone could not be opened (error " + startResult + ").");
                    MarkStartFailed(session);
                    return;
                }

                if (WaveInCaptureLoop(session, native, handle, ready, headers))
                {
                    faultReported = true;
                }
            }
            finally
            {
                try
                {
                    CleanupDevice(session, native, handle, ready, headers, data, prepared);
                }
                catch (Exception)
                {
                }
            }
        }

        private bool WaveInCaptureLoop(Session session, IMicNative native, IntPtr handle, AutoResetEvent ready, IntPtr[] headers)
        {
            byte[] copy = new byte[BufferBytes];
            int headerSize = WaveHdrSize;
            int localLastLevelTick = unchecked(ticks() - 33);

            if (!BeginCapture(session))
            {
                return false;
            }

            try
            {
                bool cancelRef = false;
                bool readyRef = false;
                try
                {
                    session.Cancel.SafeWaitHandle.DangerousAddRef(ref cancelRef);
                    ready.SafeWaitHandle.DangerousAddRef(ref readyRef);
                    IntPtr[] nativeHandles = new IntPtr[]
                    {
                        session.Cancel.SafeWaitHandle.DangerousGetHandle(),
                        ready.SafeWaitHandle.DangerousGetHandle()
                    };

                    while (!IsCancelled(session))
                    {
                        WaitForMultipleObjects(2u, nativeHandles, false, (uint)CallbackWaitMs);
                        if (IsCancelled(session))
                        {
                            break;
                        }

                        for (int i = 0; i < headers.Length; i++)
                        {
                            if (IsCancelled(session))
                            {
                                break;
                            }
                            IntPtr headerPtr = headers[i];
                            if (headerPtr == IntPtr.Zero)
                            {
                                continue;
                            }

                            uint flags = unchecked((uint)Marshal.ReadInt32(headerPtr, WaveHdrOffsetFlags));
                            if ((flags & WhdrDone) == 0)
                            {
                                continue;
                            }

                            uint recorded = unchecked((uint)Marshal.ReadInt32(headerPtr, WaveHdrOffsetBytesRecorded));
                            if (recorded > 0)
                            {
                                uint toCopy = recorded;
                                if (toCopy > (uint)BufferBytes)
                                {
                                    toCopy = (uint)BufferBytes;
                                }
                                try
                                {
                                    IntPtr dataPtr = Marshal.ReadIntPtr(headerPtr, WaveHdrOffsetLpData);
                                    Marshal.Copy(dataPtr, copy, 0, (int)toCopy);
                                }
                                catch (Exception)
                                {
                                    continue;
                                }
                                float rms = LevelMath.Rms16(copy, (int)toCopy);
                                EmitLevel(session, LevelMath.ToMeter(rms), ref localLastLevelTick);
                            }

                            if (IsCancelled(session))
                            {
                                break;
                            }

                            int addResult = native.AddBuffer(handle, headerPtr, headerSize);
                            if (addResult != 0)
                            {
                                // One rearm failure ends this capture session; the finally
                                // block still resets, unprepares and closes the device.
                                RaiseErrorIfLive(session, "Microphone level meter stopped (error " + addResult + ").");
                                MarkStartFailed(session);
                                return true;
                            }
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
                finally
                {
                    if (readyRef) ready.SafeWaitHandle.DangerousRelease();
                    if (cancelRef) session.Cancel.SafeWaitHandle.DangerousRelease();
                }
                return false;
            }
            finally
            {
                CompleteCaptureDrain(session);
            }
        }

        private void CleanupDevice(Session session, IMicNative native, IntPtr handle, AutoResetEvent ready, IntPtr[] headers, IntPtr[] data, bool[] prepared)
        {
            int headerSize = WaveHdrSize;

            if (native != null && handle != IntPtr.Zero)
            {
                try
                {
                    native.Reset(handle);
                }
                catch (Exception)
                {
                }

                for (int i = 0; i < headers.Length; i++)
                {
                    if (prepared[i])
                    {
                        ReleasePreparedBuffer(native, handle, headers[i], data[i], headerSize);
                    }
                    else
                    {
                        FreeBuffer(headers[i], data[i]);
                    }
                }

                int closeResult = -1;
                try
                {
                    closeResult = native.Close(handle);
                }
                catch (Exception)
                {
                    closeResult = -1;
                }
                if (closeResult != 0)
                {
                    session.ReleaseFailed = true;
                    lock (retainedCallbacks) retainedCallbacks.Add(ready);
                    ready = null;
                }
            }

            if (ready != null)
            {
                try
                {
                    ready.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        private static void ReleasePreparedBuffer(IMicNative native, IntPtr handle, IntPtr headerPtr, IntPtr dataPtr, int headerSize)
        {
            if (headerPtr == IntPtr.Zero)
            {
                return;
            }

            int result;
            try
            {
                result = native.UnprepareHeader(handle, headerPtr, headerSize);
            }
            catch (Exception)
            {
                result = -1;
            }

            int retries = 0;
            while (MeterTeardown.ShouldRetryUnprepare(result, retries))
            {
                Thread.Sleep(MeterTeardown.RetryDelayMs);
                try
                {
                    result = native.UnprepareHeader(handle, headerPtr, headerSize);
                }
                catch (Exception)
                {
                    result = -1;
                    break;
                }
                retries++;
            }

            if (!MeterTeardown.MayFreeBuffer(result))
            {
                // The driver may still reference this block; leak it rather than
                // freeing memory we do not own.
                return;
            }

            FreeBuffer(headerPtr, dataPtr);
        }

        private static void FreeBuffer(IntPtr headerPtr, IntPtr dataPtr)
        {
            if (headerPtr != IntPtr.Zero)
            {
                try
                {
                    Marshal.FreeHGlobal(headerPtr);
                }
                catch (Exception)
                {
                }
            }
            if (dataPtr != IntPtr.Zero)
            {
                try
                {
                    Marshal.FreeHGlobal(dataPtr);
                }
                catch (Exception)
                {
                }
            }
        }

        private void EmitLevel(Session session, float value, ref int localLastLevelTick)
        {
            lock (emitGate)
            {
                if (!IsLive(session))
                {
                    return;
                }

                int now = ticks();
                if (unchecked(now - localLastLevelTick) < 33)
                {
                    return;
                }
                localLastLevelTick = now;

                Action<float> handler = Level;
                if (handler == null)
                {
                    return;
                }
                try
                {
                    handler(value);
                }
                catch (Exception)
                {
                }
            }
        }

        private void RaiseCaptureStarted(Session session)
        {
            bool raise = false;
            lock (gate)
            {
                if (!disposed
                    && current == session
                    && !session.Sealed
                    && (running || session.OutputActive)
                    && !session.CaptureStartedRaised)
                {
                    session.CaptureStartedRaised = true;
                    raise = true;
                }
            }
            if (!raise) return;
            Action handler = CaptureStarted;
            if (handler == null) return;
            try { handler(); }
            catch (Exception) { }
        }

        private void RaiseErrorIfLive(Session session, string message)
        {
            lock (emitGate)
            {
                if (!IsLive(session))
                {
                    return;
                }
                Action<string> handler = Error;
                if (handler == null)
                {
                    return;
                }
                try
                {
                    handler(message);
                }
                catch (Exception)
                {
                }
            }
        }

        private void RaiseClippingDetected(Session session)
        {
            lock (emitGate)
            {
                if (!IsLive(session))
                {
                    return;
                }
                Action handler = ClippingDetected;
                if (handler == null)
                {
                    return;
                }
                try
                {
                    handler();
                }
                catch (Exception)
                {
                }
            }
        }

        private void RaiseDiagnostic(string message)
        {
            Action<string> handler = Diagnostic;
            if (handler == null)
            {
                return;
            }
            try
            {
                handler(message);
            }
            catch (Exception)
            {
            }
        }

        private void MarkStartFailed(Session session)
        {
            lock (gate)
            {
                if (current == session && running)
                {
                    running = false;
                }
            }
        }

        private bool IsLive(Session session)
        {
            lock (gate)
            {
                return !disposed && running && current == session;
            }
        }

        private bool IsOutputLive(Session session)
        {
            lock (gate)
            {
                return !disposed && current == session && !session.Sealed && (running || session.OutputActive);
            }
        }

        private bool IsCancelled(Session session)
        {
            return session.Cancelled || session.StopRequested;
        }

        private bool IsAborted(Session session)
        {
            return session.Cancelled;
        }

        private bool BeginCapture(Session session)
        {
            lock (session.DrainSync)
            {
                if (session.Cancelled || session.StopRequested)
                {
                    session.CaptureCompleted = true;
                    return false;
                }
                session.CaptureActive = true;
                session.CaptureCompleted = false;
                return true;
            }
        }

        private void CompleteCaptureDrain(Session session)
        {
            lock (gate)
            {
                session.OutputActive = false;
                session.Sealed = true;
            }
            lock (session.DrainSync)
            {
                session.CaptureActive = false;
                session.CaptureCompleted = true;
                Monitor.PulseAll(session.DrainSync);
            }
        }

        private static void StopWasapiCaptureForDrain(IWasapiCapture wasapi, ref bool captureStopped)
        {
            if (captureStopped)
            {
                return;
            }
            captureStopped = true;
            try
            {
                wasapi.Stop();
            }
            catch (Exception)
            {
            }
        }

        private static void WaitForCaptureDrain(Session session)
        {
            Stopwatch watch = Stopwatch.StartNew();
            lock (session.DrainSync)
            {
                while (session.CaptureActive && !session.CaptureCompleted)
                {
                    long remainingMs = (long)CaptureDrainTimeoutMs - watch.ElapsedMilliseconds;
                    if (remainingMs <= 0)
                    {
                        break;
                    }
                    Monitor.Wait(session.DrainSync, (int)remainingMs);
                }
            }
        }

        private void FinishSession(Session session)
        {
            session.OutputActive = false;
            if (session.ReleaseFailed)
            {
                Session affected;
                lock (gate) { blocked = session; affected = current; }
                if (affected != null && (affected != session || !session.FaultReported))
                    RaiseErrorIfLive(affected, "Microphone meter could not release its device; restart Murmur before trying again.");
            }
            Session next = null;
            lock (gate)
            {
                if (active == session) active = null;
                if (current == session)
                {
                    current = null;
                    running = false;
                }
                else if (!disposed && blocked == null && running && current != null)
                {
                    next = current;
                    active = next;
                }
                else if (current != null && active == null)
                {
                    current.Cancel.Close();
                    current = null;
                    running = false;
                }
                session.Cancel.Close();
            }
            if (next != null) StartWorker(next);
        }

        private void ReportBlockedRequest()
        {
            lock (emitGate)
            {
                lock (gate) { if (disposed) return; }
                Action<string> handler = Error;
                if (handler != null)
                    try { handler("Microphone meter could not release its device; restart Murmur before trying again."); }
                    catch (Exception) { }
            }
        }
    }
}
