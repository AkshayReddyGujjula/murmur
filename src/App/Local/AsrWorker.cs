using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace Murmur.App.Local
{
    // Entry point for `Murmur.exe --asr-worker <pipe-name>`.
    public static class AsrWorkerMain
    {
        public const int ExitOk = 0;
        public const int ExitBadArguments = 2;
        public const int ExitParentGone = 3;
        public const int ExitProtocol = 4;
        public const int ExitIdle = 5;
        public const int ExitMemoryLimit = 86;
        private static readonly Regex PipeName = new Regex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant);

        public static int Run(string[] args)
        {
            return Run(args, new TranscribeEngine());
        }

        internal static int Run(string[] args, IAsrEngine engine)
        {
            // The pipe name is always the last argument (the client appends it).
            string name = args == null || args.Length == 0 ? null : args[args.Length - 1];
            if (name == null || !PipeName.IsMatch(name)) return ExitBadArguments;
            NamedPipeClientStream pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous); // overlapped: reads and writes run concurrently
            try { pipe.Connect(10000); }
            catch (TimeoutException) { return ExitBadArguments; }
            catch (IOException) { return ExitBadArguments; }
            using (pipe) return new AsrWorker(pipe, engine).Serve();
        }
    }

    internal sealed partial class AsrWorker
    {
        private const double MaxChunkSeconds = AudioChunker.DefaultMaxSeconds;
        private const uint DefaultIdleExitSeconds = 1800;
        private const int GuardGraceMs = 5000;
        private const int PressureIdleMs = 5 * 60000;   // like the default idle stop
        private const double VadNoSpeechPeakDbfs = -44.0;   // aligned with HasSound so quiet one-word takes survive
        // Silero VAD pin, local to this module (the Local module must not reference VadModelPin.cs).
        internal const long VadModelSizeBytes = 1241056;
        internal const string VadModelSha256 = "0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6";

        private static readonly Frame PressureUnload = SimpleRequest.Empty(MessageType.Unload);   // queued by the memory guard

        private readonly Stream pipe;
        private readonly IAsrEngine engine;
        private readonly object writeLock = new object();
        private readonly object workLock = new object();
        private readonly Queue<Frame> work = new Queue<Frame>();
        private Frame pendingPreview;
        private readonly HashSet<ulong> cancelled = new HashSet<ulong>();
        private readonly Stopwatch idle = Stopwatch.StartNew();
        private bool initialized;
        private uint idleExitSeconds = DefaultIdleExitSeconds;
        private AsrLoadRequest loaded;
        private long limitBytes;
        private VadEngine vadEngine;
        private string vadLoadedPath;
        private volatile bool busy;
        private volatile bool memoryTripped;
        private volatile bool shuttingDown;   // a clean Shutdown closes the pipe; the reader must not report "parent gone"
        private long peakPrivate;
        private ulong currentId;
        private bool hasCurrent;
        private ulong currentPreviewId;
        private bool hasCurrentPreview;
        private string lastStreamCommitted = "";   // last committed text sent on the wire (delta base)

        internal AsrWorker(Stream pipe, IAsrEngine engine)
        {
            this.pipe = pipe;
            this.engine = engine;
        }

        internal int Serve()
        {
            DisableEcoQoS();
            // Every live decode is a few hundred short waits for the graphics card. With all cores taken by
            // other programs each wait ends in the queue for a core, so the two threads that serve requests
            // go first. They sleep when there is no request.
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            Thread reader = new Thread(ReadLoop);
            reader.IsBackground = true;
            reader.Name = "asr-reader";
            reader.Priority = ThreadPriority.AboveNormal;
            reader.Start();
            Thread guard = new Thread(GuardLoop);
            guard.IsBackground = true;
            guard.Name = "asr-memory-guard";
            guard.Start();

            while (true)
            {
                Frame frame;
                if (!TryDequeueWork((int)Math.Min(int.MaxValue, (long)idleExitSeconds * 1000), out frame))
                {
                    engine.Unload();
                    UnloadVad();
                    return AsrWorkerMain.ExitIdle;
                }
                idle.Restart();
                try
                {
                    if (frame.Type == MessageType.Shutdown)
                    {
                        shuttingDown = true;
                        engine.Unload();
                        UnloadVad();
                        Reply(ResultReply.Encode(MessageType.ShutdownReply, AsrError.Ok, ""));
                        return AsrWorkerMain.ExitOk;
                    }
                    Handle(frame);
                }
                catch (ProtocolException error)
                {
                    Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, error.Message));
                }
                catch (IOException)
                {
                    return AsrWorkerMain.ExitParentGone;
                }
                idle.Restart();
            }
        }

        private bool TryDequeueWork(int timeoutMs, out Frame frame)
        {
            Stopwatch wait = Stopwatch.StartNew();
            lock (workLock)
            {
                while (true)
                {
                    if (work.Count > 0)
                    {
                        frame = work.Dequeue();
                        return true;
                    }
                    if (pendingPreview != null)
                    {
                        frame = pendingPreview;
                        pendingPreview = null;
                        return true;
                    }
                    long left = (long)timeoutMs - wait.ElapsedMilliseconds;
                    if (left <= 0)
                    {
                        frame = null;
                        return false;
                    }
                    Monitor.Wait(workLock, (int)Math.Min(int.MaxValue, left));
                }
            }
        }

        private void Handle(Frame frame)
        {
            if (frame.Type == MessageType.Hello) { Reply(Hello(HelloRequest.Decode(frame)).Encode()); return; }
            if (!initialized)
            {
                Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.NotInitialized, "Send Hello first."));
                return;
            }
            switch (frame.Type)
            {
                case MessageType.Load:
                    Reply(Load(AsrLoadRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Transcribe:
                    Reply(Transcribe(TranscribeRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Diarize:
                    Reply(Diarize(DiarizeRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Preview:
                    Reply(Preview(PreviewRequest.Decode(frame)).Encode());
                    break;
                case MessageType.StreamBegin:
                    Reply(StreamBegin(StreamBeginRequest.Decode(frame)).Encode(MessageType.StreamBeginReply));
                    break;
                case MessageType.StreamFeed:
                    Reply(StreamFeed(StreamFeedRequest.Decode(frame)).Encode(MessageType.StreamFeedReply));
                    break;
                case MessageType.StreamFinalize:
                    Reply(StreamFinalize(SimpleRequest.DecodeOptionalId(frame)).Encode(MessageType.StreamFinalizeReply));
                    break;
                case MessageType.StreamReset:
                    SimpleRequest.DecodeEmpty(frame);
                    Reply(StreamReset().Encode(MessageType.StreamResetReply));
                    break;
                case MessageType.Unload:
                    SimpleRequest.DecodeEmpty(frame);
                    engine.Unload();
                    UnloadVad();
                    lastStreamCommitted = "";
                    loaded = null;
                    limitBytes = 0;
                    memoryTripped = false;
                    // Nobody asked for the guard's own unload: a reply would reach the client as the
                    // answer to its next request.
                    if (frame != PressureUnload) Reply(ResultReply.Encode(MessageType.UnloadReply, AsrError.Ok, ""));
                    break;
                default:
                    Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, "Unknown request type."));
                    break;
            }
        }

        private HelloReply Hello(HelloRequest request)
        {
            HelloReply reply = new HelloReply();
            reply.ProtocolVersion = HelloRequest.CurrentVersion;
            reply.ProcessId = Process.GetCurrentProcess().Id;
            reply.RuntimeVersion = reply.RuntimeCommit = reply.Message = "";
            if (request.ProtocolVersion != HelloRequest.CurrentVersion)
            {
                reply.Error = AsrError.VersionMismatch;
                reply.Message = "Protocol version mismatch.";
                return reply;
            }
            if (request.IdleExitSeconds > 0) idleExitSeconds = request.IdleExitSeconds;
            try
            {
                string[] version = engine.Initialize(request.RuntimeDirectory);
                reply.RuntimeVersion = version[0];
                reply.RuntimeCommit = version[1];
                initialized = true;
            }
            catch (AsrException error)
            {
                reply.Error = error.Code;
                reply.Message = error.Message;
            }
            return reply;
        }

        private AsrLoadResult Load(AsrLoadRequest request)
        {
            engine.Unload();
            lastStreamCommitted = "";
            loaded = null;
            memoryTripped = false;
            if (String.IsNullOrEmpty(request.ModelPath) || !Path.IsPathRooted(request.ModelPath) || !File.Exists(request.ModelPath))
                return AsrLoadResult.Failure(AsrError.ModelNotFound, "The model file does not exist.");
            long size = new FileInfo(request.ModelPath).Length;
            SetLimit(request, size, request.Backend == AsrBackend.Vulkan ? "vulkan" : "cpu");

            AsrLoadResult result = TryLoad(request, size);
            AsrLoadRequest effective = request;
            if (!result.Ok && request.Backend == AsrBackend.Vulkan && request.AllowCpuFallback
                && (result.Error == AsrError.BackendUnavailable || result.Error == AsrError.LoadFailed))
            {
                AsrLoadRequest cpuRequest = CpuCopy(request);
                AsrLoadResult cpu = TryLoad(cpuRequest, size);
                if (cpu.Ok)
                {
                    cpu.FellBackToCpu = true;
                    cpu.Message = "Vulkan failed (" + result.Message + "); using CPU.";
                    effective = cpuRequest;   // loaded must reflect the backend that actually loaded
                }
                result = cpu;
            }
            if (result.Ok) { loaded = effective; SetLimit(effective, size, result.BackendUsed); EnsureVadLoaded(effective); }
            else UnloadVad();
            result.PrivateBytes = LocalMemory.PrivateBytes();
            return result;
        }

        private void SetLimit(AsrLoadRequest request, long modelBytes, string backend)
        {
            if (request.MemoryLimitMB > 0)
            {
                limitBytes = (long)request.MemoryLimitMB * 1024 * 1024;
            }
            else
            {
                AsrBackend effective = String.Equals(backend, "vulkan", StringComparison.OrdinalIgnoreCase) ? AsrBackend.Vulkan : AsrBackend.Cpu;
                limitBytes = MemoryGate.MaxPrivateBytes(modelBytes, effective, request.IntegratedGpu);
            }
        }

        private static AsrLoadRequest CpuCopy(AsrLoadRequest request)
        {
            AsrLoadRequest copy = request.Clone();
            copy.Backend = AsrBackend.Cpu;
            return copy;
        }

        // The idle time counts from here: the memory guard would otherwise take a model that has just
        // finished a long run for one that nobody uses.
        private void EndRun()
        {
            idle.Restart();
            busy = false;
        }

        private AsrLoadResult TryLoad(AsrLoadRequest request, long size)
        {
            MemoryGateResult gate = LocalMemory.CheckSystem(MemoryGate.EstimateLoadBytes(size, request.Backend, request.IntegratedGpu), request.MaxSystemRamPercent);
            if (!gate.Allowed) return AsrLoadResult.Failure(AsrError.InsufficientMemory, gate.Message);
            busy = true;
            try { return engine.Load(request); }
            catch (AsrException error) { engine.Unload(); return AsrLoadResult.Failure(error.Code, error.Message); }
            finally { EndRun(); }
        }

        // Opts this process out of EcoQoS power throttling (PROCESS_POWER_THROTTLING_EXECUTION_SPEED):
        // Windows 11 must never park the worker on throttled efficiency cores, on battery or with
        // Battery Saver on. Best-effort: any failure (older Windows) is ignored.
        private static void DisableEcoQoS()
        {
            try
            {
                ProcessPowerThrottlingState state = new ProcessPowerThrottlingState();
                state.Version = 1;
                state.ControlMask = 1;   // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
                state.StateMask = 0;     // disabled
                int size = Marshal.SizeOf(typeof(ProcessPowerThrottlingState));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(state, ptr, false);
                    bool applied = SetProcessInformation(GetCurrentProcess(), 4, ptr, (uint)size);   // ProcessPowerThrottling
                    // False is expected on older Windows without power-throttling support:
                    // EcoQoS opt-out is best-effort and simply a no-op there.
                    if (!applied) { }
                }
                finally { Marshal.FreeHGlobal(ptr); }
            }
            catch (Exception) { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessPowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessInformation(IntPtr process, int processInformationClass, IntPtr processInformation, uint processInformationSize);

        // Lazily loads the optional Silero VAD model on CPU (2 threads on >= 4-core machines,
        // independent of the ASR model) when the load request carries a verified local file.
        // Never fails the ASR load.
        private void EnsureVadLoaded(AsrLoadRequest request)
        {
            if (request == null || String.IsNullOrEmpty(request.VadModelPath)) { UnloadVad(); return; }
            string path = request.VadModelPath;
            if (vadEngine != null && vadEngine.Loaded && String.Equals(vadLoadedPath, path, StringComparison.OrdinalIgnoreCase)) return;
            UnloadVad();
            try
            {
                if (!Path.IsPathRooted(path) || !File.Exists(path) || RuntimeSecurity.IsReparsePoint(path)) return;
                string directory, reason;
                string folder = Path.GetDirectoryName(path);
                if (folder == null || !RuntimeSecurity.TryValidateLocalDirectory(folder, out directory, out reason)) return;
                // Hash-verify against the built-in Silero pin (DiarizeModelSecurity discipline):
                // a tampered or unexpected file is rejected and ASR runs without VAD.
                if (!VerifyVadModelFile(path)) return;
                VadEngine vad = new VadEngine();
                try { vad.Load(path, Environment.ProcessorCount >= 4 ? 2 : 1); }
                catch (Exception) { try { vad.Dispose(); } catch (Exception) { } return; }
                if (!vad.Loaded) { vad.Dispose(); return; }
                vadEngine = vad;
                vadLoadedPath = path;
            }
            catch (Exception) { UnloadVad(); }
        }

        // Size + SHA-256 check against the local Silero pin. Any failure (missing, wrong size,
        // wrong hash, unreadable) rejects the file so the worker falls back to no-VAD decoding.
        internal static bool VerifyVadModelFile(string path)
        {
            try
            {
                if (String.IsNullOrEmpty(path)) return false;
                FileInfo info = new FileInfo(path);
                if (!info.Exists || info.Length != VadModelSizeBytes) return false;
                byte[] hash;
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                    hash = sha.ComputeHash(stream);
                return String.Equals(ToLowerHex(hash), VadModelSha256, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string ToLowerHex(byte[] bytes)
        {
            System.Text.StringBuilder builder = new System.Text.StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) builder.Append(bytes[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return builder.ToString();
        }

        // The preview silence short-circuit: only a loaded, successful VAD run with no speech
        // and no speech-level sound may skip the decode, and never when BypassVad is set
        // (shader warm-up must actually execute the Vulkan pipelines).
        internal static bool ShouldSkipPreviewForVad(bool bypassVad, bool vadOk, bool vadHasSpeech, bool hasSpeechLevelSound)
        {
            return !bypassVad && vadOk && !vadHasSpeech && !hasSpeechLevelSound;
        }

        // Keeps Words aligned with guarded Text: when the repetition guard truncates the text,
        // trailing repeated-loop words past the retained word count are dropped so the live
        // committer can never type words the guard already stripped.
        internal static List<AsrWord> TrimWordsToGuardedText(IList<AsrWord> words, string guardedText, bool suspect)
        {
            List<AsrWord> result = new List<AsrWord>();
            if (words == null) return result;
            int limit = words.Count;
            if (suspect) limit = Math.Min(limit, CountWords(guardedText));
            for (int i = 0; i < limit; i++) result.Add(words[i]);
            return result;
        }

        private void UnloadVad()
        {
            VadEngine vad = vadEngine;
            vadEngine = null;
            vadLoadedPath = null;
            if (vad != null) { try { vad.Dispose(); } catch (Exception) { } }
        }

        internal static double PeakDbfs(float[] pcm, int offset, int count)
        {
            if (pcm == null || count <= 0) return Double.NegativeInfinity;
            int start = Math.Max(0, offset);
            int end = Math.Min(pcm.Length, start + count);
            double peak = 0;
            for (int i = start; i < end; i++)
            {
                double a = Math.Abs((double)pcm[i]);
                if (a > peak) peak = a;
            }
            if (peak <= 0) return Double.NegativeInfinity;
            return 20.0 * Math.Log10(peak);
        }

        // [first speech - 250 ms, last speech end + 250 ms] clamped to the audio. False when
        // there is no usable speech segment (trim range then covers the whole input).
        internal static bool TryComputeVadTrim(VadSegmentInfo[] segments, int pcmLength, int sampleRate, out int trimStart, out int trimEnd)
        {
            trimStart = 0;
            trimEnd = Math.Max(0, pcmLength);
            if (segments == null || segments.Length == 0 || sampleRate <= 0 || pcmLength <= 0) return false;
            long first = long.MaxValue, last = long.MinValue;
            bool any = false;
            foreach (VadSegmentInfo segment in segments)
            {
                if (segment == null) continue;
                any = true;
                if (segment.StartSample < first) first = segment.StartSample;
                if (segment.EndSample > last) last = segment.EndSample;
            }
            if (!any) return false;
            long pad = 250L * sampleRate / 1000;
            long start = Math.Max(0L, Math.Min((long)pcmLength, first - pad));
            long end = Math.Max(0L, Math.Min((long)pcmLength, last + pad));
            if (end <= start) { trimStart = 0; trimEnd = pcmLength; return false; }
            trimStart = (int)start;
            trimEnd = (int)end;
            return true;
        }

        // Smart margin fast-skip for final decodes: on a tight single-chunk take whose first
        // AND last 450 ms both carry at least four speech-level (-36 dBFS) 20 ms frames, the
        // Silero trim span [first - 250 ms, last + 250 ms] is the whole clip anyway, so the
        // VAD pass can only cost time (~20 ms). Click-padded or quiet-edge takes have far
        // fewer than four speech frames in a margin and always run the full VAD.
        // Hum guard: a steady 60 Hz hum / fan tone has a near-constant frame RMS
        // (max/min ~1.0-1.05) across all 22 margin frames and must not skip the VAD, while
        // real speech fluctuates across syllables/consonants (max/min > 1.35).
        internal static bool HasSpeechAtBothMargins(float[] pcm, int sampleRate)
        {
            if (pcm == null || sampleRate <= 0) return false;
            if (pcm.Length < 2 * sampleRate || pcm.Length > 34 * sampleRate) return false;
            int frameSamples = sampleRate * 20 / 1000;
            if (frameSamples <= 0) return false;
            int marginSamples = sampleRate * 450 / 1000;
            int framesPerMargin = marginSamples / frameSamples;
            if (framesPerMargin <= 0) return false;
            if (!MarginHasModulatedSpeech(pcm, 0, framesPerMargin, frameSamples)) return false;
            int tailStart = pcm.Length - framesPerMargin * frameSamples;
            return MarginHasModulatedSpeech(pcm, tailStart, framesPerMargin, frameSamples);
        }

        private static bool MarginHasModulatedSpeech(float[] pcm, int startSample, int frameCount, int frameSamples)
        {
            int speech = 0;
            double maxFrameRms = 0;
            double minFrameRms = Double.MaxValue;
            for (int f = 0; f < frameCount; f++)
            {
                int start = startSample + f * frameSamples;
                double sum = 0;
                for (int i = start; i < start + frameSamples; i++)
                {
                    double v = pcm[i];
                    sum += v * v;
                }
                double rms = Math.Sqrt(sum / frameSamples);
                if (rms >= TranscriberPolicy.SpeechLevelThresholdRms) speech++;
                if (rms > maxFrameRms) maxFrameRms = rms;
                if (rms < minFrameRms) minFrameRms = rms;
            }
            return speech >= 4 && maxFrameRms > minFrameRms * 1.35;
        }

        internal static long VadTrailingSilenceMs(VadSegmentInfo[] segments, long audioMs)
        {
            if (segments == null || segments.Length == 0) return Math.Max(0, audioMs);
            long lastEnd = 0;
            foreach (VadSegmentInfo segment in segments)
                if (segment != null && segment.EndMs > lastEnd) lastEnd = segment.EndMs;
            return Math.Max(0, audioMs - lastEnd);
        }

        internal static bool SegmentHasSpeechLevelSound(float[] pcm, int startSample, int endSample)
        {
            if (pcm == null || endSample <= startSample) return false;
            int start = Math.Max(0, startSample);
            int end = Math.Min(pcm.Length, endSample);
            if (end <= start) return false;
            float[] segment = new float[end - start];
            Array.Copy(pcm, start, segment, 0, segment.Length);
            return TranscriberPolicy.HasSpeechLevelSound(segment);
        }

        private static int CountWords(string text)
        {
            if (String.IsNullOrEmpty(text)) return 0;
            return TextJoin.Words(text).Length;
        }

        private AsrTranscription Transcribe(TranscribeRequest request)
        {
            lock (cancelled) { currentId = request.Id; hasCurrent = true; }
            try { return TranscribeCore(request); }
            finally { lock (cancelled) { hasCurrent = false; cancelled.Remove(request.Id); } }
        }

        private AsrPreviewResult Preview(PreviewRequest request)
        {
            lock (cancelled)
            {
                currentId = request.Id;
                hasCurrent = true;
                currentPreviewId = request.Id;
                hasCurrentPreview = true;
            }
            try { return PreviewCore(request); }
            finally
            {
                lock (cancelled)
                {
                    hasCurrent = false;
                    hasCurrentPreview = false;
                    cancelled.Remove(request.Id);
                }
            }
        }

        private AsrPreviewResult PreviewCore(PreviewRequest request)
        {
            ulong id = request.Id;
            if (!engine.Loaded || loaded == null)
                return AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.NotLoaded, "No model is loaded.");
            if (request.Pcm.Length == 0)
                return AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.BadAudio, "No audio.");
            if (IsCancelled(id))
            {
                AsrPreviewResult skipped = AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.Cancelled, "Cancelled.");
                skipped.Aborted = true;
                return skipped;
            }
            AsrPreviewResult result = AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.Ok, "");
            result.AudioMs = request.Pcm.Length * 1000.0 / TranscribeRequest.SampleRate;
            Func<bool> abort = delegate { return memoryTripped || IsCancelled(id); };
            // Live VAD feedback runs before the GPU decode (~1-2 ms on a preview window): a
            // window with no speech and no speech-level sound skips the decode entirely, unless
            // BypassVad forces the decode (Vulkan shader warm-up). A failed VAD run (!Ok) falls
            // back to the full decode; it is never treated as silence.
            if (!request.BypassVad && vadEngine != null && vadEngine.Loaded)
            {
                VadRunResult vadResult = null;
                try { vadResult = vadEngine.RunSegments(request.Pcm, VadEngine.DefaultParams(), abort); }
                catch (Exception) { vadResult = null; }
                if (vadResult != null && vadResult.Ok)
                {
                    result.VadUsed = true;
                    result.VadHasSpeech = vadResult.Segments != null && vadResult.Segments.Length > 0;
                    result.VadTrailingSilenceMs = VadTrailingSilenceMs(vadResult.Segments, (long)result.AudioMs);
                    if (ShouldSkipPreviewForVad(request.BypassVad, true, result.VadHasSpeech, TranscriberPolicy.HasSpeechLevelSound(request.Pcm)))
                    {
                        result.RunMs = vadResult.RunMs;
                        return result;
                    }
                }
            }
            Stopwatch clock = Stopwatch.StartNew();
            ChunkOutput output;
            busy = true;
            AsrStyle previewStyle = request.StyleOverride == 2 ? AsrStyle.Verbatim
                : request.StyleOverride == 1 ? AsrStyle.Clean : loaded.Style;
            try { output = engine.RunPreview(request.Pcm, 0, request.Pcm.Length, request.Vocabulary, abort, previewStyle, request.StyleOverride != 0); }
            catch (AsrException error)
            {
                clock.Stop();
                EndRun();
                result.Error = error.Code;
                result.Message = error.Message;
                result.RunMs = clock.Elapsed.TotalMilliseconds;
                return result;
            }
            finally { clock.Stop(); EndRun(); }

            result.RunMs = clock.Elapsed.TotalMilliseconds;
            result.EncodeMs = output.EncodeMs;
            result.MelMs = output.MelMs;
            result.DecodeMs = output.DecodeMs;
            if (memoryTripped)
            {
                engine.Unload();
                UnloadVad();
                loaded = null;
                limitBytes = 0;
                memoryTripped = false;
                result.Error = AsrError.MemoryLimit;
                result.Message = "The worker exceeded its memory limit; the model was unloaded.";
                result.Aborted = true;
                return result;
            }
            if (output.Aborted || IsCancelled(id))
            {
                result.Error = AsrError.Cancelled;
                result.Message = "Cancelled.";
                result.Aborted = true;
                return result;
            }
            RepetitionResult guard = RepetitionGuard.Check(output.Text);
            result.Text = guard.Text;
            List<AsrWord> keptWords = TrimWordsToGuardedText(output.Words, guard.Text, guard.Suspect);
            AsrWord[] words = new AsrWord[keptWords.Count];
            for (int i = 0; i < keptWords.Count; i++)
            {
                AsrWord w = keptWords[i];
                AsrWord abs = new AsrWord();
                abs.StartMs = w.StartMs + request.WindowStartMs;
                abs.EndMs = w.EndMs + request.WindowStartMs;
                abs.Text = w.Text;
                words[i] = abs;
            }
            result.Words = words;
            return result;
        }

        private StreamUpdateResult StreamBegin(StreamBeginRequest request)
        {
            if (!engine.Loaded || loaded == null)
            {
                lastStreamCommitted = "";
                return StreamUpdateResult.Failure(request.Id, AsrError.NotLoaded, "No model is loaded.");
            }
            ulong id = request.Id;
            engine.StreamAbortCheck = delegate { return memoryTripped || (id != 0 && IsCancelled(id)); };
            busy = true;
            try
            {
                StreamUpdateResult result = engine.StreamBegin(request);
                result.Id = id;
                result.IsDelta = false;   // begin always sends a full snapshot
                lastStreamCommitted = result.Ok ? (result.CommittedText ?? "") : "";
                return result;
            }
            catch (AsrException error)
            {
                lastStreamCommitted = "";
                return StreamUpdateResult.Failure(id, error.Code, error.Message);
            }
            finally { EndRun(); engine.StreamAbortCheck = null; }
        }

        private StreamUpdateResult StreamFeed(StreamFeedRequest request)
        {
            lock (cancelled) { currentId = request.Id; hasCurrent = true; }
            try
            {
                if (!engine.Loaded || loaded == null)
                {
                    lastStreamCommitted = "";
                    return StreamUpdateResult.Failure(request.Id, AsrError.NotLoaded, "No model is loaded.");
                }
                if (request.Pcm == null || request.Pcm.Length == 0)
                {
                    lastStreamCommitted = "";
                    return StreamUpdateResult.Failure(request.Id, AsrError.BadAudio, "No audio.");
                }
                ulong id = request.Id;
                engine.StreamAbortCheck = delegate { return memoryTripped || IsCancelled(id); };
                busy = true;
                try
                {
                    StreamUpdateResult result = engine.StreamFeed(request.Pcm);
                    result.Id = id;
                    if (memoryTripped)
                    {
                        lastStreamCommitted = "";
                        engine.StreamReset();
                        engine.Unload();
                        UnloadVad();
                        loaded = null;
                        limitBytes = 0;
                        memoryTripped = false;
                        return StreamUpdateResult.Failure(id, AsrError.MemoryLimit, "The worker exceeded its memory limit; the model was unloaded.");
                    }
                    if (!result.Ok)
                    {
                        lastStreamCommitted = "";
                        result.IsDelta = false;
                        return result;
                    }
                    string committed = result.CommittedText ?? "";
                    if (!String.IsNullOrEmpty(lastStreamCommitted)
                        && committed.StartsWith(lastStreamCommitted, StringComparison.Ordinal))
                    {
                        // Incremental reply: only the extension past the last committed text
                        // travels; tentative text rides along for the client's FullText join.
                        result.CommittedDelta = committed.Substring(lastStreamCommitted.Length);
                        result.CommittedBaseLength = lastStreamCommitted.Length;
                        result.IsDelta = true;
                        result.CommittedText = "";
                        result.FullText = "";
                    }
                    else
                    {
                        result.IsDelta = false;
                        result.CommittedBaseLength = 0;
                        result.CommittedDelta = "";
                    }
                    lastStreamCommitted = committed;
                    return result;
                }
                catch (AsrException error)
                {
                    lastStreamCommitted = "";
                    return StreamUpdateResult.Failure(id, error.Code, error.Message);
                }
                finally { EndRun(); engine.StreamAbortCheck = null; }
            }
            finally { lock (cancelled) { hasCurrent = false; cancelled.Remove(request.Id); } }
        }

        private StreamUpdateResult StreamReset()
        {
            StreamUpdateResult result = engine.StreamReset();
            result.IsDelta = false;   // reset always sends a full snapshot (empty by contract)
            lastStreamCommitted = result.CommittedText ?? "";
            return result;
        }

        private StreamUpdateResult StreamFinalize(ulong id)
        {
            if (!engine.Loaded || loaded == null)
            {
                lastStreamCommitted = "";
                return StreamUpdateResult.Failure(id, AsrError.NotLoaded, "No model is loaded.");
            }
            // A minted finalize id (new clients) registers as the cancellable current request;
            // legacy empty frames carry id 0 and behave as before.
            lock (cancelled) { if (id != 0) { currentId = id; hasCurrent = true; } }
            try
            {
                engine.StreamAbortCheck = delegate { return memoryTripped || (id != 0 && IsCancelled(id)); };
                busy = true;
                try
                {
                    StreamUpdateResult result = engine.StreamFinalize();
                    if (id != 0) result.Id = id;
                    result.IsDelta = false;   // finalize always sends a full snapshot
                    lastStreamCommitted = result.CommittedText ?? "";
                    return result;
                }
                catch (AsrException error)
                {
                    lastStreamCommitted = "";
                    return StreamUpdateResult.Failure(id, error.Code, error.Message);
                }
                finally { EndRun(); engine.StreamAbortCheck = null; }
            }
            finally { lock (cancelled) { if (id != 0) { hasCurrent = false; cancelled.Remove(id); } } }
        }

        private bool IsCancelled(ulong id)
        {
            lock (cancelled) return cancelled.Contains(id);
        }

        private AsrTranscription TranscribeCore(TranscribeRequest request)
        {
            if (!engine.Loaded || loaded == null) return AsrTranscription.Failure(request.Id, AsrError.NotLoaded, "No model is loaded.");
            if (request.Pcm.Length == 0) return AsrTranscription.Failure(request.Id, AsrError.BadAudio, "No audio.");
            // Cohere (or any model reporting >= 34 s) chunks at 34 s (clamped to the 35 s hard limit);
            // everything else keeps the proven 30 s chunking.
            bool longChunks = (engine.Arch != null && engine.Arch.StartsWith("cohere", StringComparison.Ordinal))
                || engine.MaxAudioMs >= 34000;
            double chunkSeconds = longChunks ? Math.Min(34.0, AudioChunker.HardLimitSeconds) : MaxChunkSeconds;
            AsrTranscription result = AsrTranscription.Failure(request.Id, AsrError.Ok, "");
            result.AudioMs = request.Pcm.Length * 1000.0 / TranscribeRequest.SampleRate;
            ulong id = request.Id;
            Func<bool> abort = delegate { return memoryTripped || IsCancelled(id); };
            AsrStyle chunkStyle = request.HasOverrides ? request.Style : loaded.Style;
            AsrTimestamps chunkTimestamps = request.HasOverrides ? request.Timestamps : loaded.Timestamps;

            // Final Silero VAD trimming: decode only [first speech - 250 ms, last speech + 250 ms].
            // No VAD speech and a peak below -44 dBFS (clicks / fan / silence) returns empty Ok
            // without a GPU decode; loud audio the VAD missed is still decoded conservatively.
            // A failed VAD run (!Ok) falls back to the full untrimmed audio, never to silence.
            float[] decodePcm = request.Pcm;
            int trimStartSample = 0;
            // Final decode only: tight takes with speech at both margins skip the VAD pass
            // (identical [0 .. end] trim span); previews never skip (VAD gates clicks there).
            if (vadEngine != null && vadEngine.Loaded && request.Pcm.Length >= TranscribeRequest.SampleRate
                && !HasSpeechAtBothMargins(request.Pcm, TranscribeRequest.SampleRate))
            {
                VadRunResult vadResult = null;
                try { vadResult = vadEngine.RunSegments(request.Pcm, VadEngine.DefaultParams(), abort); }
                catch (Exception) { vadResult = null; }
                if (vadResult != null && vadResult.Ok)
                {
                    int trimStart, trimEnd;
                    if (TryComputeVadTrim(vadResult.Segments, request.Pcm.Length, TranscribeRequest.SampleRate, out trimStart, out trimEnd))
                    {
                        if (trimStart > 0 || trimEnd < request.Pcm.Length)
                        {
                            decodePcm = new float[trimEnd - trimStart];
                            Array.Copy(request.Pcm, trimStart, decodePcm, 0, decodePcm.Length);
                            trimStartSample = trimStart;
                        }
                    }
                    else if ((vadResult.Segments == null || vadResult.Segments.Length == 0)
                        && PeakDbfs(request.Pcm, 0, request.Pcm.Length) < VadNoSpeechPeakDbfs)
                    {
                        result.BackendUsed = engine.Backend ?? "";
                        result.PeakPrivateBytes = (ulong)Interlocked.Read(ref peakPrivate);
                        result.Text = "";
                        result.Words = new AsrWord[0];
                        return result;
                    }
                }
            }
            long trimStartMs = (long)trimStartSample * 1000 / TranscribeRequest.SampleRate;

            List<AudioChunk> chunks = AudioChunker.Plan(decodePcm, TranscribeRequest.SampleRate, chunkSeconds, AudioChunker.DefaultPaddingSeconds);
            List<AsrWord> words = new List<AsrWord>();
            string text = "";
            int prevSeamSilenceMs = -1;
            Stopwatch clock = new Stopwatch();
            bool retried = false;
            for (int c = 0; c < chunks.Count; c++)
            {
                if (abort()) break;
                AudioChunk chunk = chunks[c];
                ChunkOutput output;
                busy = true;
                clock.Start();
                try
                {
                    output = engine.Run(decodePcm, chunk.Start, chunk.Length, request.Vocabulary, abort,
                        chunkStyle, chunkTimestamps, request.HasOverrides);
                }
                catch (AsrException error)
                {
                    clock.Stop();
                    EndRun();
                    if (error.Code == AsrError.BackendUnavailable && !retried && loaded.Backend == AsrBackend.Vulkan && loaded.AllowCpuFallback)
                    {
                        retried = true;
                        long size = new FileInfo(loaded.ModelPath).Length;
                        AsrLoadRequest cpuRequest = CpuCopy(loaded);
                        AsrLoadResult cpu = TryLoad(cpuRequest, size);
                        if (cpu.Ok) { loaded = cpuRequest; SetLimit(loaded, size, "cpu"); c--; continue; }
                    }
                    return AsrTranscription.Failure(id, error.Code, error.Message);
                }
                finally { clock.Stop(); EndRun(); }
                if (output.Aborted) break;
                RepetitionResult guard = RepetitionGuard.Check(output.Text);
                string chunkText = guard.Text;
                bool chunkSuspect = guard.Suspect;
                bool chunkTruncated = output.Truncated;
                List<AsrWord> recoveredWords = null;
                // One bounded recovery for a truncated / looping chunk: split it in two at the
                // quietest point in its middle 40% and decode both halves (0.25 s padding).
                if ((chunkTruncated || chunkSuspect) && chunk.Length >= 6 * TranscribeRequest.SampleRate && !abort())
                {
                    string recoveredText = null;
                    List<AsrWord> recovered = null;
                    bool accepted = false;
                    clock.Start();
                    try
                    {
                        accepted = TryRecoverChunk(decodePcm, chunk, c == chunks.Count - 1, request.Vocabulary, abort,
                            chunkStyle, chunkTimestamps, request.HasOverrides, guard.Text, trimStartMs,
                            out recoveredText, out recovered);
                    }
                    catch (Exception) { accepted = false; }
                    finally { clock.Stop(); }
                    if (accepted)
                    {
                        chunkText = recoveredText;
                        recoveredWords = recovered;
                        chunkSuspect = false;
                        chunkTruncated = false;
                    }
                }
                if (chunkSuspect) result.Suspect = true;
                if (chunkTruncated) result.Truncated = true;
                text = TextJoin.Join(text, chunkText, prevSeamSilenceMs);
                prevSeamSilenceMs = String.IsNullOrWhiteSpace(chunkText) ? -1 : chunk.SeamSilenceMs;
                if (recoveredWords != null)
                {
                    words.AddRange(recoveredWords);
                }
                else
                {
                    double chunkMs = chunk.Start * 1000.0 / TranscribeRequest.SampleRate;
                    List<AsrWord> keptWords = TrimWordsToGuardedText(output.Words, chunkText, chunkSuspect);
                    foreach (AsrWord word in keptWords)
                    {
                        long relStartMs = word.StartMs + (long)chunkMs;
                        long relEndMs = word.EndMs + (long)chunkMs;
                        AsrWord absolute = new AsrWord();
                        absolute.StartMs = relStartMs + trimStartMs;
                        absolute.EndMs = relEndMs + trimStartMs;
                        absolute.Text = word.Text;
                        long middle = (relStartMs + relEndMs) / 2 * TranscribeRequest.SampleRate / 1000;
                        if (middle >= chunk.CoreStart && (middle < chunk.CoreEnd || c == chunks.Count - 1)) words.Add(absolute);
                    }
                }
                result.Chunks++;
            }
            result.RunMs = clock.Elapsed.TotalMilliseconds;
            result.PeakPrivateBytes = (ulong)Interlocked.Read(ref peakPrivate);
            result.BackendUsed = engine.Backend ?? "";
            if (memoryTripped)
            {
                engine.Unload();
                UnloadVad();
                loaded = null;
                limitBytes = 0;
                memoryTripped = false;
                return Failed(result, AsrError.MemoryLimit, "The worker exceeded its memory limit; the model was unloaded.");
            }
            if (IsCancelled(id)) return Failed(result, AsrError.Cancelled, "Cancelled.");
            result.Text = text;
            result.Words = words.ToArray();
            return result;
        }

        // Splits a truncated/looping chunk at its quietest middle-40% point and decodes both
        // halves. Accepted only when neither half is truncated/suspect and the joined text has
        // at least as many words as the chopped original; otherwise the caller keeps the original.
        private bool TryRecoverChunk(float[] decodePcm, AudioChunk chunk, bool isLastChunk, string[] vocabulary, Func<bool> abort,
            AsrStyle style, AsrTimestamps timestamps, bool hasOverrides, string originalGuardText, long trimStartMs,
            out string recoveredText, out List<AsrWord> recoveredWords)
        {
            recoveredText = null;
            recoveredWords = null;
            int chunkEnd = chunk.Start + chunk.Length;
            int searchStart = chunk.Start + (int)(chunk.Length * 0.30);
            int searchEnd = chunk.Start + (int)(chunk.Length * 0.70);
            int seamSilenceMs;
            int split = AudioChunker.FindQuietSplitWithSilence(decodePcm, searchStart, searchEnd,
                TranscribeRequest.SampleRate, out seamSilenceMs);
            if (split <= chunk.Start || split >= chunkEnd) return false;
            int pad = TranscribeRequest.SampleRate / 4;   // 0.25 s
            int subAStart = chunk.Start;
            int subAEnd = Math.Min(chunkEnd, split + pad);
            int subBStart = Math.Max(chunk.Start, split - pad);
            int subBEnd = chunkEnd;
            if (subAEnd <= subAStart || subBEnd <= subBStart) return false;

            ChunkOutput subA, subB;
            busy = true;
            try
            {
                subA = engine.Run(decodePcm, subAStart, subAEnd - subAStart, vocabulary, abort, style, timestamps, hasOverrides);
                if (subA.Aborted || abort()) return false;
                subB = engine.Run(decodePcm, subBStart, subBEnd - subBStart, vocabulary, abort, style, timestamps, hasOverrides);
                if (subB.Aborted || abort()) return false;
            }
            catch (AsrException) { return false; }
            finally { EndRun(); }

            RepetitionResult guardA = RepetitionGuard.Check(subA.Text);
            RepetitionResult guardB = RepetitionGuard.Check(subB.Text);
            if (subA.Truncated || subB.Truncated || guardA.Suspect || guardB.Suspect) return false;
            // Coverage: both halves should produce text. A one-sided recovery is accepted only
            // when the empty side's audio has no speech-level sound (the second half must cover
            // speech after the split whenever speech exists there).
            bool aEmpty = String.IsNullOrWhiteSpace(guardA.Text);
            bool bEmpty = String.IsNullOrWhiteSpace(guardB.Text);
            if (aEmpty && bEmpty) return false;
            if (aEmpty && SegmentHasSpeechLevelSound(decodePcm, chunk.Start, split)) return false;
            if (bEmpty && SegmentHasSpeechLevelSound(decodePcm, split, chunkEnd)) return false;
            string joined = TextJoin.Join(guardA.Text, guardB.Text, seamSilenceMs);
            if (CountWords(joined) < CountWords(originalGuardText)) return false;

            List<AsrWord> recovered = new List<AsrWord>();
            double subAMs = subAStart * 1000.0 / TranscribeRequest.SampleRate;
            foreach (AsrWord word in subA.Words)
            {
                long relStartMs = word.StartMs + (long)subAMs;
                long relEndMs = word.EndMs + (long)subAMs;
                long middle = (relStartMs + relEndMs) / 2 * TranscribeRequest.SampleRate / 1000;
                if (middle < chunk.CoreStart || middle >= split) continue;
                AsrWord absolute = new AsrWord();
                absolute.StartMs = relStartMs + trimStartMs;
                absolute.EndMs = relEndMs + trimStartMs;
                absolute.Text = word.Text;
                recovered.Add(absolute);
            }
            double subBMs = subBStart * 1000.0 / TranscribeRequest.SampleRate;
            foreach (AsrWord word in subB.Words)
            {
                long relStartMs = word.StartMs + (long)subBMs;
                long relEndMs = word.EndMs + (long)subBMs;
                long middle = (relStartMs + relEndMs) / 2 * TranscribeRequest.SampleRate / 1000;
                if (middle < split || (!isLastChunk && middle >= chunk.CoreEnd)) continue;
                AsrWord absolute = new AsrWord();
                absolute.StartMs = relStartMs + trimStartMs;
                absolute.EndMs = relEndMs + trimStartMs;
                absolute.Text = word.Text;
                recovered.Add(absolute);
            }
            // Sane bound: overlap padding must not inflate the word count past ~6 words/second
            // of chunk audio (plus slack), and the joined text can never exceed the halves sum.
            int maxSaneWords = (int)(chunk.Length * 6.0 / TranscribeRequest.SampleRate) + 12;
            if (CountWords(joined) > maxSaneWords || recovered.Count > maxSaneWords) return false;
            if (CountWords(joined) > CountWords(guardA.Text) + CountWords(guardB.Text)) return false;
            recoveredText = joined;
            recoveredWords = recovered;
            return true;
        }

        internal static float[] ApplyLeadingSilencePadding(float[] pcm, int sampleRate, int padMs, bool applyFade,
            out int prependedSamples)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            if (padMs < 0) throw new ArgumentOutOfRangeException("padMs");
            prependedSamples = checked((int)(padMs * (long)sampleRate / 1000));
            if (prependedSamples == 0) return pcm;

            float[] padded = new float[checked(prependedSamples + pcm.Length)];
            Array.Copy(pcm, 0, padded, prependedSamples, pcm.Length);
            if (applyFade)
            {
                int fadeSamples = Math.Min(pcm.Length, sampleRate / 200); // 5 ms
                for (int i = 0; i < fadeSamples; i++)
                    padded[prependedSamples + i] *= i / (float)fadeSamples;
            }
            return padded;
        }

        internal static AsrWord[] ShiftWordTimestamps(AsrWord[] words, long offsetMs)
        {
            if (words == null) return new AsrWord[0];
            AsrWord[] shifted = new AsrWord[words.Length];
            for (int i = 0; i < words.Length; i++)
            {
                AsrWord word = words[i];
                if (word == null) continue;
                shifted[i] = new AsrWord
                {
                    Text = word.Text,
                    StartMs = Math.Max(0, word.StartMs + offsetMs),
                    EndMs = Math.Max(0, word.EndMs + offsetMs)
                };
            }
            return shifted;
        }

        private static AsrTranscription Failed(AsrTranscription result, AsrError error, string message)
        {
            result.Error = error;
            result.Message = message;
            result.Text = "";
            result.Words = new AsrWord[0];
            return result;
        }

        private void ReadLoop()
        {
            try
            {
                while (true)
                {
                    Frame frame = FrameIo.Read(pipe);
                    if (frame == null) break;
                    if (frame.Type == MessageType.Cancel)
                    {
                        ulong id;
                        try { id = SimpleRequest.DecodeCancel(frame); }
                        catch (ProtocolException) { continue; }
                        lock (cancelled) cancelled.Add(hasCurrent && id == 0 ? currentId : id);
                        Frame dropped = null;
                        lock (workLock)
                        {
                            if (pendingPreview != null && (id == 0 || PreviewFrameId(pendingPreview) == id))
                            {
                                dropped = pendingPreview;
                                pendingPreview = null;
                            }
                        }
                        if (dropped != null) ReplyCancelledPreview(dropped);
                    }
                    else if (frame.Type == MessageType.Status)
                        Reply(Status().Encode());
                    else if (frame.Type == MessageType.Preview)
                    {
                        Frame dropped = null;
                        lock (workLock)
                        {
                            // Coalesce: keep only the newest pending preview window. The dropped
                            // window still gets a Cancelled reply so its caller never hangs.
                            dropped = pendingPreview;
                            pendingPreview = frame;
                            Monitor.Pulse(workLock);
                        }
                        if (dropped != null) ReplyCancelledPreview(dropped);
                    }
                    else
                    {
                        if (frame.Type == MessageType.Transcribe || frame.Type == MessageType.Diarize
                            || frame.Type == MessageType.Unload || frame.Type == MessageType.Load
                            || frame.Type == MessageType.Shutdown || frame.Type == MessageType.StreamBegin
                            || frame.Type == MessageType.StreamFeed || frame.Type == MessageType.StreamFinalize
                            || frame.Type == MessageType.StreamReset)
                        {
                            // Final transcription or lifecycle change preempts any in-flight or queued preview.
                            lock (cancelled) { if (hasCurrentPreview) cancelled.Add(currentPreviewId); }
                            Frame dropped = null;
                            lock (workLock)
                            {
                                dropped = pendingPreview;
                                pendingPreview = null;
                                work.Enqueue(frame);
                                Monitor.Pulse(workLock);
                            }
                            if (dropped != null) ReplyCancelledPreview(dropped);
                        }
                        else
                        {
                            lock (workLock)
                            {
                                work.Enqueue(frame);
                                Monitor.Pulse(workLock);
                            }
                        }
                    }
                }
            }
            catch (ProtocolException error)
            {
                // A corrupt length prefix cannot be resynchronised: report and exit.
                try { Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, error.Message)); }
                catch (IOException) { }
                Terminate(AsrWorkerMain.ExitProtocol);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            // The parent closed its end or died. Native code may be mid-call, so do not wait for it.
            // After a clean Shutdown the main thread is already returning ExitOk.
            if (!shuttingDown) Terminate(AsrWorkerMain.ExitParentGone);
        }

        private AsrStatus Status()
        {
            AsrStatus status = new AsrStatus();
            ulong privateBytes, workingSet, peakWorkingSet;
            LocalMemory.Current(out privateBytes, out workingSet, out peakWorkingSet);
            AsrLoadRequest model = loaded;
            status.Message = "";
            status.State = busy ? AsrWorkerState.Busy : model != null ? AsrWorkerState.Loaded : AsrWorkerState.Empty;
            status.ModelPath = model == null ? "" : model.ModelPath;
            status.BackendUsed = model == null ? "" : (engine.Backend ?? "");
            status.PrivateBytes = privateBytes;
            status.WorkingSetBytes = workingSet;
            status.PeakPrivateBytes = Math.Max(privateBytes, (ulong)Interlocked.Read(ref peakPrivate));
            status.IdleMs = busy ? 0 : idle.ElapsedMilliseconds;
            status.ProcessId = Process.GetCurrentProcess().Id;
            return status;
        }

        // True when the model's weights take system RAM: always, except on a graphics card with memory
        // of its own. There the whole worker holds about 0.2 GB of RAM, so dropping the model under RAM
        // pressure frees next to nothing, stops the live text of the take, and the reload has to pass
        // the RAM gate again.
        internal static bool HoldsSystemRam(AsrLoadRequest model)
        {
            return model != null && (model.Backend != AsrBackend.Vulkan || model.IntegratedGpu);
        }

        // What the guard should do about system RAM pressure.
        internal enum SystemPressureAction { None = 0, TripAndWait = 1, UnloadIdle = 2, ExitBusy = 3 }

        // Pure policy, split out so tests can drive every branch without filling the machine's RAM.
        // Other programs cause most of the pressure, and stopping a run gives little back, so work goes on:
        // - RAM is nearly full (>= 93%): only a model nobody has used for five minutes is unloaded. A
        //   shorter limit would hit a quiet stretch of a meeting, and the reload may then be refused.
        // - RAM is running out (>= 97% for 5 s, exhaustedMs): the model goes, used or not. A run is asked
        //   to stop, and the worker exits if it has not after 5 more seconds.
        internal static SystemPressureAction EvaluateSystemPressure(int systemPercent, bool isBusy, bool holdsRam, long idleMs, long exhaustedMs)
        {
            if (!holdsRam) return SystemPressureAction.None;
            if (exhaustedMs >= GuardGraceMs)
            {
                if (!isBusy) return SystemPressureAction.UnloadIdle;
                return exhaustedMs >= 2 * GuardGraceMs ? SystemPressureAction.ExitBusy : SystemPressureAction.TripAndWait;
            }
            return !isBusy && idleMs >= PressureIdleMs && MemoryGate.IsCriticalSystemLoad(systemPercent)
                ? SystemPressureAction.UnloadIdle : SystemPressureAction.None;
        }

        // Recovery: a passed spike must not poison future runs. Once RAM is below 93% while idle and
        // private bytes are back under the cap, clear the trip flag.
        internal static bool ShouldRecoverFromSystemPressure(int systemPercent, bool isBusy, long privateBytes, long limit)
        {
            return !isBusy && !MemoryGate.IsCriticalSystemLoad(systemPercent) && (limit <= 0 || privateBytes <= limit);
        }

        internal static Func<int> SystemLoadPercent = LocalMemory.SystemMemoryLoadPercent;   // tests fake the reading

        private void GuardLoop()
        {
            Stopwatch over = new Stopwatch();
            Stopwatch exhausted = new Stopwatch();   // continuous time at >= 97% with a model in RAM
            bool idleUnloadPosted = false;
            while (true)
            {
                long current = (long)LocalMemory.PrivateBytes();
                long peak = Interlocked.Read(ref peakPrivate);
                if (current > peak) Interlocked.Exchange(ref peakPrivate, current);
                long limit = limitBytes;
                int systemPercent = SystemLoadPercent();
                bool holdsRam = HoldsSystemRam(loaded);
                if (!holdsRam || systemPercent < MemoryGate.ExhaustedSystemMemoryPercent) exhausted.Reset();
                else exhausted.Start();
                SystemPressureAction action = EvaluateSystemPressure(systemPercent, busy, holdsRam, idle.ElapsedMilliseconds, exhausted.ElapsedMilliseconds);
                if (action == SystemPressureAction.UnloadIdle)
                {
                    // Prompt relief: hand the unload to the work queue (the guard thread must
                    // not unload a native model under the main loop) so the model's RAM
                    // returns to Windows immediately instead of sitting resident idle.
                    if (!idleUnloadPosted)
                    {
                        idleUnloadPosted = true;
                        lock (workLock)
                        {
                            work.Enqueue(PressureUnload);
                            Monitor.Pulse(workLock);
                        }
                    }
                }
                else if (action == SystemPressureAction.ExitBusy)
                {
                    // A stuck native call that never polls the abort flag must not swap the
                    // box forever: escalate exactly like the private-cap breach.
                    Terminate(AsrWorkerMain.ExitMemoryLimit);
                }
                else if (action == SystemPressureAction.TripAndWait)
                {
                    memoryTripped = true;   // the decoder polls this between steps and aborts
                }
                if (ShouldRecoverFromSystemPressure(systemPercent, busy, current, limit))
                {
                    memoryTripped = false;
                    idleUnloadPosted = false;
                }
                if (!holdsRam)
                    idleUnloadPosted = false;
                if (limit > 0 && current > limit)
                {
                    memoryTripped = true;   // the decoder polls this between steps and aborts
                    if (!over.IsRunning) over.Start();
                    else if (over.ElapsedMilliseconds > GuardGraceMs) Terminate(AsrWorkerMain.ExitMemoryLimit);
                }
                else over.Reset();
                Thread.Sleep(200);
            }
        }

        private static ulong PreviewFrameId(Frame frame)
        {
            return frame != null && frame.Payload != null && frame.Payload.Length >= 8
                ? BitConverter.ToUInt64(frame.Payload, 0) : 0UL;
        }

        // A queued preview that is overwritten, cancelled or preempted must still reply (Cancelled),
        // otherwise its caller waits out the full preview timeout for a reply that will never come.
        // Header: 8B id, 8B revision, 8B windowStartMs.
        private void ReplyCancelledPreview(Frame frame)
        {
            if (frame == null || frame.Payload == null || frame.Payload.Length < 24) return;
            ulong id = BitConverter.ToUInt64(frame.Payload, 0);
            ulong revision = BitConverter.ToUInt64(frame.Payload, 8);
            long windowStartMs = BitConverter.ToInt64(frame.Payload, 16);
            try
            {
                Reply(AsrPreviewResult.Failure(id, revision, windowStartMs, AsrError.Cancelled, "Cancelled.").WithAborted().Encode());
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private void Reply(Frame frame)
        {
            lock (writeLock) FrameIo.Write(pipe, frame);
        }

        internal static void Terminate(int code)
        {
            TerminateProcess(GetCurrentProcess(), (uint)code);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    }
}
