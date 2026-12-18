using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Murmur.App.Local
{
    public sealed class VadSegmentInfo
    {
        public long StartSample;
        public long EndSample;
        public long StartMs;
        public long EndMs;
    }

    // Public mirror of transcribe_vad_params (durations in ms, nonnegative).
    public sealed class VadParams
    {
        public double Threshold = 0.5;
        public double NegThreshold = -1;   // -1 (any negative) = use max(threshold - 0.15, 0.01)
        public int MinSpeechMs = 120;   // preserves short "yes"/"no" answers; still rejects ~8 ms clicks
        public int MinSilenceMs = 100;
        public int SpeechPadMs = 30;
        public int MaxSpeechMs = 0;
    }

    public sealed class VadRunResult
    {
        public bool Ok;
        public AsrError Error;
        public string Message = "";
        public float[] Probabilities = new float[0];
        public VadSegmentInfo[] Segments = new VadSegmentInfo[0];
        public double RunMs;
    }

    // Lightweight Silero VAD v6.2 wrapper over transcribe_vad_* (include/transcribe/vad.h).
    // Assumes the verified runtime is already loaded when used inside the worker; Initialize()
    // loads it for standalone hosts (same verification as TranscribeEngine).
    public sealed class VadEngine : IDisposable
    {
        private IntPtr model;
        private IntPtr session;
        private string runtimeDirectory;
        private static bool backendInitialized;
        private Func<bool> abortCheck;
        private readonly TranscribeNative.TranscribeAbortCallback abortPin;

        public VadEngine()
        {
            abortPin = OnAbort;
        }

        public bool Loaded { get { return session != IntPtr.Zero; } }
        public int SampleRate { get; private set; }
        public int FrameSamples { get; private set; }

        public Func<bool> AbortCheck
        {
            get { return abortCheck; }
            set { abortCheck = value; }
        }

        private bool OnAbort(IntPtr userdata)
        {
            Func<bool> check = abortCheck;
            return check != null && check();
        }

        public string[] Initialize(string runtimeDirectory)
        {
            AsrError error;
            string problem = TranscribeNative.Load(runtimeDirectory, null, out error);
            if (problem != null) throw new AsrException(error, problem);
            this.runtimeDirectory = Path.GetFullPath(runtimeDirectory);
            return new[] { TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_version()),
                TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_version_commit()) };
        }

        // Standalone hosts (no TranscribeEngine in this process) init the CPU backend here;
        // when the worker already did, this is a no-op.
        private void EnsureCpuBackend()
        {
            if (backendInitialized) return;
            if (TranscribeNative.transcribe_backend_available(TranscribeNative.TRANSCRIBE_BACKEND_CPU))
            {
                backendInitialized = true;
                return;
            }
            if (String.IsNullOrEmpty(runtimeDirectory))
                throw new AsrException(AsrError.NotInitialized, "Call Initialize with the runtime directory first.");
            string problem = TranscribeNative.PrepareBackendInit(runtimeDirectory);
            if (problem != null) throw new AsrException(AsrError.RuntimeVerificationFailed, problem);
            TranscribeNative.TranscribeBackendInitParams p = new TranscribeNative.TranscribeBackendInitParams();
            TranscribeNative.transcribe_backend_init_params_init(ref p);
            IntPtr dir = TranscribeNative.StringToUtf8Ptr(runtimeDirectory);
            try
            {
                p.ArtifactDir = dir;
                p.AllowedBackends = TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU;
                int status = TranscribeNative.transcribe_init_backends_ex(ref p);
                if (status != TranscribeNative.TRANSCRIBE_OK)
                    throw new AsrException(AsrError.BackendUnavailable, "Backend init failed: " + TranscribeNative.StatusString(status));
            }
            finally { Marshal.FreeHGlobal(dir); }
            TranscribeNative.ReleaseBackendLocks();
            backendInitialized = true;
        }

        public void Load(string modelPath, int threads)
        {
            Unload();
            EnsureCpuBackend();
            TranscribeNative.TranscribeModelLoadParams lp = new TranscribeNative.TranscribeModelLoadParams();
            TranscribeNative.transcribe_model_load_params_init(ref lp);
            lp.Backend = TranscribeNative.TRANSCRIBE_BACKEND_CPU;
            IntPtr path = TranscribeNative.StringToUtf8Ptr(modelPath);
            int status;
            try { status = TranscribeNative.transcribe_model_load_file(path, ref lp, out model); }
            finally { Marshal.FreeHGlobal(path); }
            if (status != TranscribeNative.TRANSCRIBE_OK || model == IntPtr.Zero)
            {
                model = IntPtr.Zero;
                throw new AsrException(status == TranscribeNative.TRANSCRIBE_ERR_BACKEND ? AsrError.BackendUnavailable : AsrError.LoadFailed,
                    "VAD model load failed: " + TranscribeNative.StatusString(status));
            }

            TranscribeNative.TranscribeVadInfo info = new TranscribeNative.TranscribeVadInfo();
            TranscribeNative.transcribe_vad_info_init(ref info);
            status = TranscribeNative.transcribe_vad_get_info(model, ref info);
            if (status != TranscribeNative.TRANSCRIBE_OK)
            {
                Unload();
                throw new AsrException(AsrError.LoadFailed, "Model is not a VAD model: " + TranscribeNative.StatusString(status));
            }
            SampleRate = info.SampleRate > 0 ? info.SampleRate : TranscribeRequest.SampleRate;
            FrameSamples = info.FrameSamples > 0 ? info.FrameSamples : 512;

            TranscribeNative.TranscribeVadSessionParams sp = new TranscribeNative.TranscribeVadSessionParams();
            TranscribeNative.transcribe_vad_session_params_init(ref sp);
            // Benchmarked: 2 threads cut Silero VAD time ~31% on >= 4-core machines.
            sp.NThreads = threads > 0 ? threads : (Environment.ProcessorCount >= 4 ? 2 : 1);
            status = TranscribeNative.transcribe_vad_session_init(model, ref sp, out session);
            if (status != TranscribeNative.TRANSCRIBE_OK || session == IntPtr.Zero)
            {
                session = IntPtr.Zero;
                Unload();
                throw new AsrException(AsrError.LoadFailed, "VAD session init failed: " + TranscribeNative.StatusString(status));
            }
            TranscribeNative.transcribe_vad_set_abort_callback(session, abortPin, IntPtr.Zero);
        }

        public VadRunResult Run(float[] pcm16k)
        {
            return Run(pcm16k, null);
        }

        // Whole-clip speech segments + per-frame probabilities in one native call.
        // Legacy overload: includes the full probability array (kept for existing callers).
        public VadRunResult Run(float[] pcm16k, VadParams vadParams)
        {
            return RunCore(pcm16k, vadParams, true, null);
        }

        // Production overload: includeProbabilities=false skips allocating/copying the whole
        // per-frame probability array when only segments are needed; shouldAbort (when given)
        // is wired into the native abort callback for the duration of the run so a cancelled
        // take/preview stops a long VAD pass immediately.
        public VadRunResult Run(float[] pcm16k, VadParams vadParams, bool includeProbabilities, Func<bool> shouldAbort)
        {
            return RunCore(pcm16k, vadParams, includeProbabilities, shouldAbort);
        }

        public VadRunResult Run(float[] pcm16k, VadParams vadParams, bool includeProbabilities)
        {
            return RunCore(pcm16k, vadParams, includeProbabilities, null);
        }

        public VadRunResult Run(float[] pcm16k, VadParams vadParams, Func<bool> shouldAbort)
        {
            return RunCore(pcm16k, vadParams, false, shouldAbort);
        }

        // Segments-only convenience for the worker's trim/silence checks.
        public VadRunResult RunSegments(float[] pcm16k)
        {
            return RunCore(pcm16k, null, false, null);
        }

        public VadRunResult RunSegments(float[] pcm16k, VadParams vadParams, Func<bool> shouldAbort)
        {
            return RunCore(pcm16k, vadParams, false, shouldAbort);
        }

        public VadRunResult RunSegments(float[] pcm16k, VadParams vadParams)
        {
            return RunCore(pcm16k, vadParams, false, null);
        }

        private VadRunResult RunCore(float[] pcm16k, VadParams vadParams, bool includeProbabilities, Func<bool> shouldAbort)
        {
            VadRunResult result = new VadRunResult();
            if (!Loaded) { result.Error = AsrError.NotLoaded; result.Message = "VAD model is not loaded."; return result; }
            if (pcm16k == null || pcm16k.Length == 0) { result.Error = AsrError.BadAudio; result.Message = "No audio."; return result; }
            if (shouldAbort != null && shouldAbort())
            {
                result.Error = AsrError.Cancelled;
                result.Message = "Cancelled.";
                return result;
            }
            TranscribeNative.TranscribeVadParams p = ToNativeParams(vadParams);
            GCHandle pin = GCHandle.Alloc(pcm16k, GCHandleType.Pinned);
            Stopwatch clock = Stopwatch.StartNew();
            int status;
            Func<bool> previousAbort = abortCheck;
            if (shouldAbort != null) abortCheck = shouldAbort;
            try { status = TranscribeNative.transcribe_vad_run(session, pin.AddrOfPinnedObject(), pcm16k.Length, ref p); }
            finally
            {
                abortCheck = previousAbort;
                pin.Free();
                clock.Stop();
            }
            result.RunMs = clock.Elapsed.TotalMilliseconds;
            if (status != TranscribeNative.TRANSCRIBE_OK)
            {
                result.Error = status == TranscribeNative.TRANSCRIBE_ERR_ABORTED ? AsrError.Cancelled : AsrError.RunFailed;
                result.Message = TranscribeNative.StatusString(status);
                return result;
            }
            // Fail-safe: Ok is set only after the native result reads back cleanly. A result
            // read failure is a VAD failure (Ok=false), never success-shaped silence.
            if (!ReadResult(result, includeProbabilities))
            {
                result.Ok = false;
                result.Error = AsrError.RunFailed;
                result.Message = "Failed to read the VAD result.";
                result.Probabilities = new float[0];
                result.Segments = new VadSegmentInfo[0];
                return result;
            }
            result.Ok = true;
            result.Error = AsrError.Ok;
            return result;
        }

        public static VadParams DefaultParams()
        {
            return new VadParams();
        }

        private static TranscribeNative.TranscribeVadParams ToNativeParams(VadParams vadParams)
        {
            TranscribeNative.TranscribeVadParams p = new TranscribeNative.TranscribeVadParams();
            TranscribeNative.transcribe_vad_params_init(ref p);
            if (vadParams != null)
            {
                p.Threshold = vadParams.Threshold;
                p.NegThreshold = vadParams.NegThreshold;
                p.MinSpeechMs = vadParams.MinSpeechMs;
                p.MinSilenceMs = vadParams.MinSilenceMs;
                p.SpeechPadMs = vadParams.SpeechPadMs;
                p.MaxSpeechMs = vadParams.MaxSpeechMs;
            }
            return p;
        }

        // Streaming: feed returns probabilities judged by this call; Flush judges leftovers.
        public VadRunResult StreamFeed(float[] pcm16k)
        {
            VadRunResult result = new VadRunResult();
            if (!Loaded) { result.Error = AsrError.NotLoaded; result.Message = "VAD model is not loaded."; return result; }
            Stopwatch clock = Stopwatch.StartNew();
            int status;
            if (pcm16k == null || pcm16k.Length == 0)
            {
                status = TranscribeNative.transcribe_vad_stream_feed(session, IntPtr.Zero, 0);
            }
            else
            {
                GCHandle pin = GCHandle.Alloc(pcm16k, GCHandleType.Pinned);
                try { status = TranscribeNative.transcribe_vad_stream_feed(session, pin.AddrOfPinnedObject(), pcm16k.Length); }
                finally { pin.Free(); }
            }
            clock.Stop();
            result.RunMs = clock.Elapsed.TotalMilliseconds;
            if (status != TranscribeNative.TRANSCRIBE_OK)
            {
                result.Error = status == TranscribeNative.TRANSCRIBE_ERR_ABORTED ? AsrError.Cancelled : AsrError.RunFailed;
                result.Message = TranscribeNative.StatusString(status);
                return result;
            }
            if (!ReadResult(result, true))
            {
                result.Ok = false;
                result.Error = AsrError.RunFailed;
                result.Message = "Failed to read the VAD result.";
                result.Probabilities = new float[0];
                result.Segments = new VadSegmentInfo[0];
                return result;
            }
            result.Ok = true;
            result.Error = AsrError.Ok;
            return result;
        }

        public VadRunResult StreamFlush()
        {
            VadRunResult result = new VadRunResult();
            if (!Loaded) { result.Error = AsrError.NotLoaded; result.Message = "VAD model is not loaded."; return result; }
            Stopwatch clock = Stopwatch.StartNew();
            int status = TranscribeNative.transcribe_vad_stream_flush(session);
            clock.Stop();
            result.RunMs = clock.Elapsed.TotalMilliseconds;
            if (status != TranscribeNative.TRANSCRIBE_OK)
            {
                result.Error = status == TranscribeNative.TRANSCRIBE_ERR_ABORTED ? AsrError.Cancelled : AsrError.RunFailed;
                result.Message = TranscribeNative.StatusString(status);
                return result;
            }
            if (!ReadResult(result, true))
            {
                result.Ok = false;
                result.Error = AsrError.RunFailed;
                result.Message = "Failed to read the VAD result.";
                result.Probabilities = new float[0];
                result.Segments = new VadSegmentInfo[0];
                return result;
            }
            result.Ok = true;
            result.Error = AsrError.Ok;
            return result;
        }

        public void StreamReset()
        {
            if (session != IntPtr.Zero) TranscribeNative.transcribe_vad_stream_reset(session);
        }

        // True only when the native result and every segment read succeeded. Callers must not
        // report Ok on a failed read (VAD failure falls back to untrimmed ASR in the worker).
        internal static bool ReadSucceeded(int resultStatus, int segmentFailures)
        {
            return resultStatus == TranscribeNative.TRANSCRIBE_OK && segmentFailures == 0;
        }

        private bool ReadResult(VadRunResult result, bool includeProbabilities)
        {
            TranscribeNative.TranscribeVadResult native = new TranscribeNative.TranscribeVadResult();
            TranscribeNative.transcribe_vad_result_init(ref native);
            int resultStatus = TranscribeNative.transcribe_vad_get_result(session, ref native);
            if (resultStatus != TranscribeNative.TRANSCRIBE_OK) return false;
            int rate = SampleRate > 0 ? SampleRate : TranscribeRequest.SampleRate;
            int segmentFailures = 0;
            if (includeProbabilities && native.NProbs > 0)
            {
                IntPtr probs = TranscribeNative.transcribe_vad_probs(session);
                if (probs == IntPtr.Zero) return false;
                result.Probabilities = new float[native.NProbs];
                Marshal.Copy(probs, result.Probabilities, 0, native.NProbs);
            }
            if (native.NSegments > 0)
            {
                List<VadSegmentInfo> segments = new List<VadSegmentInfo>(native.NSegments);
                for (int i = 0; i < native.NSegments; i++)
                {
                    TranscribeNative.TranscribeVadSegment seg = new TranscribeNative.TranscribeVadSegment();
                    TranscribeNative.transcribe_vad_segment_init(ref seg);
                    if (TranscribeNative.transcribe_vad_get_segment(session, i, ref seg) != TranscribeNative.TRANSCRIBE_OK)
                    {
                        segmentFailures++;
                        continue;
                    }
                    VadSegmentInfo info = new VadSegmentInfo();
                    info.StartSample = seg.StartSample;
                    info.EndSample = seg.EndSample;
                    info.StartMs = seg.StartSample * 1000L / rate;
                    info.EndMs = seg.EndSample * 1000L / rate;
                    segments.Add(info);
                }
                result.Segments = segments.ToArray();
            }
            return ReadSucceeded(resultStatus, segmentFailures);
        }

        public void Unload()
        {
            if (session != IntPtr.Zero) { TranscribeNative.transcribe_vad_session_free(session); session = IntPtr.Zero; }
            if (model != IntPtr.Zero) { TranscribeNative.transcribe_model_free(model); model = IntPtr.Zero; }
            SampleRate = 0;
            FrameSamples = 0;
        }

        public void Dispose()
        {
            Unload();
        }
    }

    public sealed class SpeechPauseResult
    {
        public bool HasSpeech;
        public bool PauseDetected;       // trailing silence >= PauseMsForPreview (250 ms)
        public bool SpeculativePause;    // trailing silence >= PauseMsForSpeculativeFinalize (400 ms)
        public long TrailingSilenceMs;
        public long TotalAudioMs;
    }

    // Pure energy-based pause detector (no model file needed): 20 ms frames, RMS above the
    // sound threshold counts as speech. Onset debounce requires 2 consecutive loud frames
    // before speech registers (single clicks do not reset the silence timer); hangover keeps
    // brief dips below threshold from ending speech until the pause threshold is reached.
    public sealed class SpeechPauseDetector
    {
        public const int PauseMsForPreview = 250;
        public const int PauseMsForSpeculativeFinalize = 400;
        public const int FrameMs = 20;

        private readonly int sampleRate;
        private readonly double thresholdRms;
        private readonly int pauseMs;
        private readonly int speculativeMs;
        private long totalMs;
        private long lastSpeechEndMs = -1;
        private int consecutiveLoudFrames;

        public SpeechPauseDetector()
            : this(TranscribeRequest.SampleRate, TranscriberPolicy.SoundThresholdRms, PauseMsForPreview, PauseMsForSpeculativeFinalize)
        {
        }

        public SpeechPauseDetector(int sampleRate, double thresholdRms, int pauseMs, int speculativeMs)
        {
            this.sampleRate = sampleRate > 0 ? sampleRate : TranscribeRequest.SampleRate;
            this.thresholdRms = thresholdRms > 0 ? thresholdRms : TranscriberPolicy.SoundThresholdRms;
            this.pauseMs = pauseMs > 0 ? pauseMs : PauseMsForPreview;
            this.speculativeMs = speculativeMs > 0 ? speculativeMs : PauseMsForSpeculativeFinalize;
        }

        public bool HasSpeech { get { return lastSpeechEndMs >= 0; } }
        public long TrailingSilenceMs { get { return lastSpeechEndMs < 0 ? totalMs : Math.Max(0, totalMs - lastSpeechEndMs); } }
        public bool IsPauseDetected { get { return HasSpeech && TrailingSilenceMs >= pauseMs; } }
        public bool IsSpeculativePause { get { return HasSpeech && TrailingSilenceMs >= speculativeMs; } }

        public void Reset()
        {
            totalMs = 0;
            lastSpeechEndMs = -1;
            consecutiveLoudFrames = 0;
        }

        public SpeechPauseResult Feed(float[] pcm16k)
        {
            if (pcm16k != null && pcm16k.Length > 0)
            {
                int frameSamples = Math.Max(1, sampleRate * FrameMs / 1000);
                int frames = (pcm16k.Length + frameSamples - 1) / frameSamples;
                for (int f = 0; f < frames; f++)
                {
                    int start = f * frameSamples;
                    int count = Math.Min(frameSamples, pcm16k.Length - start);
                    bool loud = FrameRms(pcm16k, start, count) >= thresholdRms;
                    if (loud)
                    {
                        consecutiveLoudFrames++;
                        // Onset debounce + hangover: speech only registers after 2 loud frames,
                        // and lastSpeechEndMs only advances on confirmed speech.
                        if (consecutiveLoudFrames >= 2)
                            lastSpeechEndMs = totalMs + (long)count * 1000 / sampleRate;
                    }
                    else
                    {
                        consecutiveLoudFrames = 0;
                    }
                    totalMs += (long)count * 1000 / sampleRate;
                }
            }
            SpeechPauseResult result = new SpeechPauseResult();
            result.HasSpeech = HasSpeech;
            result.TrailingSilenceMs = TrailingSilenceMs;
            result.TotalAudioMs = totalMs;
            result.PauseDetected = IsPauseDetected;
            result.SpeculativePause = IsSpeculativePause;
            return result;
        }

        // One-shot: trailing silence of a window with no streaming state.
        public static long DetectTrailingSilenceMs(float[] pcm16k, double thresholdRms)
        {
            if (pcm16k == null || pcm16k.Length == 0) return 0;
            double threshold = thresholdRms > 0 ? thresholdRms : TranscriberPolicy.SoundThresholdRms;
            int frameSamples = Math.Max(1, TranscribeRequest.SampleRate * FrameMs / 1000);
            long silenceMs = 0;
            int end = pcm16k.Length;
            while (end > 0)
            {
                int start = Math.Max(0, end - frameSamples);
                int count = end - start;
                if (FrameRms(pcm16k, start, count) >= threshold) break;
                silenceMs += (long)count * 1000 / TranscribeRequest.SampleRate;
                end = start;
            }
            return silenceMs;
        }

        public static bool HasPauseAtEnd(float[] pcm16k, int pauseMs)
        {
            SpeechPauseDetector detector = new SpeechPauseDetector(TranscribeRequest.SampleRate,
                TranscriberPolicy.SoundThresholdRms, pauseMs, PauseMsForSpeculativeFinalize);
            SpeechPauseResult result = detector.Feed(pcm16k);
            return result.PauseDetected;
        }

        private static double FrameRms(float[] pcm, int start, int count)
        {
            if (count <= 0) return 0;
            double sum = 0;
            for (int i = start; i < start + count; i++) sum += (double)pcm[i] * pcm[i];
            return Math.Sqrt(sum / count);
        }
    }
}
