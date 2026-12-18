using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Murmur.App.Local
{
    public sealed class ChunkOutput
    {
        public string Text;
        public bool Truncated;
        public bool Aborted;
        public double EncodeMs;
        public double MelMs;
        public double DecodeMs;
        public List<AsrWord> Words = new List<AsrWord>();   // times relative to the chunk start
    }

    // One loaded model. Offline final + rolling-window preview share one session (transcribe.cpp
    // serializes compute per model); a dedicated session exists only for native streaming.
    // Every method runs on the worker's single work thread.
    public interface IAsrEngine
    {
        // Loads the runtime; returns the runtime version and commit, or throws AsrException.
        string[] Initialize(string runtimeDirectory);
        AsrLoadResult Load(AsrLoadRequest request);
        // One native call. count is always <= 35 s of 16 kHz audio. abort is polled by the decoder.
        ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort);
        // Per-run style/timestamps overload: hasOverrides applies style/timestamps to this run only.
        ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort,
            AsrStyle style, AsrTimestamps timestamps, bool hasOverrides);
        // Rolling-window preview call with word timestamps enabled.
        ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort);
        // Preview with a per-run style override: hasStyleOverride applies style to this run only.
        ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort,
            AsrStyle style, bool hasStyleOverride);
        // Native streaming (transcribe_stream_*). StreamAbortCheck is polled by the running feed.
        StreamUpdateResult StreamBegin(StreamBeginRequest request);
        StreamUpdateResult StreamFeed(float[] pcm16k);
        StreamUpdateResult StreamFinalize();
        StreamUpdateResult StreamReset();
        Func<bool> StreamAbortCheck { get; set; }
        void Unload();
        bool Loaded { get; }
        string Backend { get; }
        string Arch { get; }
        bool SupportsStreaming { get; }
        long MaxAudioMs { get; }
    }

    internal sealed class TranscribeEngine : IAsrEngine, IAsrDiarizer
    {
        private const int MaxCallSamples = 35 * TranscribeRequest.SampleRate;
        private IntPtr model, session, streamSession, language;
        private string runtimeDirectory;
        private uint backendMask;
        private string arch = "";
        private AsrLoadRequest current;
        private int sessionThreads;
        private bool supportsStyle, supportsVocabulary, supportsWordTimestamps;
        private bool supportsStreaming;
        private long maxAudioMs;
        private bool streamActive;
        private Func<bool> abortCheck;
        private Func<bool> streamAbortCheck;
        private readonly TranscribeNative.TranscribeAbortCallback abortPin;
        private readonly TranscribeNative.TranscribeAbortCallback streamAbortPin;

        internal TranscribeEngine()
        {
            abortPin = OnAbort;
            streamAbortPin = OnStreamAbort;
        }

        public bool Loaded { get { return session != IntPtr.Zero; } }
        public string Backend { get; private set; }
        public string Arch { get { return arch; } }
        public bool SupportsStreaming { get { return supportsStreaming; } }
        public long MaxAudioMs { get { return maxAudioMs; } }
        public Func<bool> StreamAbortCheck
        {
            get { return streamAbortCheck; }
            set { streamAbortCheck = value; }
        }

        public string[] Initialize(string runtimeDirectory)
        {
            AsrError error;
            string problem = TranscribeNative.Load(runtimeDirectory, OnLog, out error);
            if (problem != null) throw new AsrException(error, problem);
            this.runtimeDirectory = Path.GetFullPath(runtimeDirectory);
            return new[] { TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_version()),
                TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_version_commit()) };
        }

        private static void OnLog(int level, IntPtr message, IntPtr userdata)
        {
            // Native WARN/ERROR lines go to stderr (the client discards it); never transcript text.
            if (level != TranscribeNative.TRANSCRIBE_LOG_LEVEL_WARN && level != TranscribeNative.TRANSCRIBE_LOG_LEVEL_ERROR) return;
            try { Console.Error.Write(TranscribeNative.PtrToUtf8String(message)); }
            catch (IOException) { }
        }

        private bool OnAbort(IntPtr userdata)
        {
            Func<bool> check = abortCheck;
            return check != null && check();
        }

        private bool OnStreamAbort(IntPtr userdata)
        {
            Func<bool> check = streamAbortCheck;
            return check != null && check();
        }

        private void InitBackends(uint mask, string directory)
        {
            if (backendMask != 0)
            {
                if ((backendMask & mask) != mask)
                    throw new AsrException(AsrError.BackendLocked, "This worker was started without that backend; restart it.");
                return;
            }
            // The verified backend locks stay held until an init succeeds, so a retry (e.g. the
            // CPU fallback after a failed Vulkan init) still loads only verified, locked DLLs.
            string problem = TranscribeNative.PrepareBackendInit(directory);
            if (problem != null) throw new AsrException(AsrError.RuntimeVerificationFailed, problem);
            TranscribeNative.TranscribeBackendInitParams p = new TranscribeNative.TranscribeBackendInitParams();
            TranscribeNative.transcribe_backend_init_params_init(ref p);
            IntPtr dir = TranscribeNative.StringToUtf8Ptr(directory);
            try
            {
                p.ArtifactDir = dir;
                p.AllowedBackends = mask;
                int status = TranscribeNative.transcribe_init_backends_ex(ref p);
                if (status != TranscribeNative.TRANSCRIBE_OK)
                    throw new AsrException(AsrError.BackendUnavailable, "Backend init failed: " + TranscribeNative.StatusString(status));
            }
            finally
            {
                Marshal.FreeHGlobal(dir);
            }
            // Backends are loaded and mapped; only now drop the verification locks.
            TranscribeNative.ReleaseBackendLocks();
            backendMask = mask;
        }

        public DiarizeResult Diarize(DiarizeRequest request, Func<bool> abort)
        {
            InitBackends(TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU, runtimeDirectory);
            return DiarizeNative.Run(request, abort);
        }

        public AsrLoadResult Load(AsrLoadRequest request)
        {
            Unload();
            uint mask = request.Backend == AsrBackend.Vulkan
                ? TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU | TranscribeNative.TRANSCRIBE_BACKEND_MASK_VULKAN
                : TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU;
            InitBackends(mask, runtimeDirectory);
            if (request.Backend == AsrBackend.Vulkan && !TranscribeNative.transcribe_backend_available(TranscribeNative.TRANSCRIBE_BACKEND_VULKAN))
                throw new AsrException(AsrError.BackendUnavailable, "No usable Vulkan device.");

            Stopwatch clock = Stopwatch.StartNew();
            TranscribeNative.TranscribeModelLoadParams lp = new TranscribeNative.TranscribeModelLoadParams();
            TranscribeNative.transcribe_model_load_params_init(ref lp);
            lp.Backend = request.Backend == AsrBackend.Vulkan ? TranscribeNative.TRANSCRIBE_BACKEND_VULKAN : TranscribeNative.TRANSCRIBE_BACKEND_CPU;
            if (request.Backend == AsrBackend.Vulkan) lp.Device = PickVulkanDevice();
            IntPtr path = TranscribeNative.StringToUtf8Ptr(request.ModelPath);
            int status;
            try { status = TranscribeNative.transcribe_model_load_file(path, ref lp, out model); }
            finally { Marshal.FreeHGlobal(path); }
            if (status != TranscribeNative.TRANSCRIBE_OK || model == IntPtr.Zero)
            {
                model = IntPtr.Zero;
                AsrError code = status == TranscribeNative.TRANSCRIBE_ERR_OOM ? AsrError.InsufficientMemory
                    : status == TranscribeNative.TRANSCRIBE_ERR_BACKEND ? AsrError.BackendUnavailable : AsrError.LoadFailed;
                throw new AsrException(code, "Model load failed: " + TranscribeNative.StatusString(status));
            }

            arch = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_model_arch_string(model));
            supportsStyle = TranscribeNative.transcribe_model_supports(model, TranscribeNative.TRANSCRIBE_FEATURE_TRANSCRIPT_STYLE);
            supportsVocabulary = TranscribeNative.transcribe_model_supports(model, TranscribeNative.TRANSCRIBE_FEATURE_VOCABULARY);
            TranscribeNative.TranscribeCapabilities caps = new TranscribeNative.TranscribeCapabilities();
            TranscribeNative.transcribe_capabilities_init(ref caps);
            bool capsOk = TranscribeNative.transcribe_model_get_capabilities(model, ref caps) == TranscribeNative.TRANSCRIBE_OK;
            supportsWordTimestamps = capsOk && caps.MaxTimestampKind >= TranscribeNative.TRANSCRIBE_TIMESTAMPS_WORD;
            supportsStreaming = capsOk && caps.SupportsStreaming != 0;
            maxAudioMs = capsOk ? caps.MaxAudioMs : 0;
            Backend = DeviceKind(TranscribeNative.transcribe_model_device(model));

            TranscribeNative.TranscribeSessionParams sp = new TranscribeNative.TranscribeSessionParams();
            TranscribeNative.transcribe_session_params_init(ref sp);
            sessionThreads = request.Threads > 0 ? request.Threads : Math.Max(1, Math.Min(6, Environment.ProcessorCount / 2));
            sp.NThreads = sessionThreads;
            status = TranscribeNative.transcribe_session_init(model, ref sp, out session);
            if (status != TranscribeNative.TRANSCRIBE_OK || session == IntPtr.Zero)
            {
                session = IntPtr.Zero;
                Unload();
                throw new AsrException(AsrError.LoadFailed, "Session init failed: " + TranscribeNative.StatusString(status));
            }
            TranscribeNative.transcribe_set_abort_callback(session, abortPin, IntPtr.Zero);
            if (arch.StartsWith("cohere", StringComparison.Ordinal)) language = TranscribeNative.StringToUtf8Ptr("en");
            current = request;

            AsrLoadResult result = AsrLoadResult.Failure(AsrError.Ok, "");
            result.BackendUsed = Backend;
            result.Arch = arch;
            result.LoadMs = clock.Elapsed.TotalMilliseconds;
            result.SupportsStyle = supportsStyle;
            result.SupportsVocabulary = supportsVocabulary;
            result.SupportsStreaming = supportsStreaming;
            result.MaxAudioMs = maxAudioMs;
            return result;
        }

        // Prefer a discrete Vulkan device (DeviceType GPU) so an iGPU never wins by registry order;
        // otherwise the first Vulkan device (fast unified-memory GPUs such as Arc 140V qualify).
        private static IntPtr PickVulkanDevice()
        {
            IntPtr firstVulkan = IntPtr.Zero;
            try
            {
                int count = TranscribeNative.transcribe_device_count();
                for (int i = 0; i < count; i++)
                {
                    IntPtr device = TranscribeNative.transcribe_device_get(i);
                    if (device == IntPtr.Zero) continue;
                    TranscribeNative.TranscribeDeviceInfo info = new TranscribeNative.TranscribeDeviceInfo();
                    TranscribeNative.transcribe_device_info_init(ref info);
                    if (TranscribeNative.transcribe_device_get_info(device, ref info) != TranscribeNative.TRANSCRIBE_OK) continue;
                    string kind = TranscribeNative.PtrToUtf8String(info.Kind);
                    if (!String.Equals(kind, "vulkan", StringComparison.OrdinalIgnoreCase)) continue;
                    if (firstVulkan == IntPtr.Zero) firstVulkan = device;
                    if (info.DeviceType == TranscribeNative.TRANSCRIBE_DEVICE_TYPE_GPU) return device;
                }
            }
            catch (Exception) { }
            return firstVulkan;
        }

        private static string DeviceKind(IntPtr device)
        {
            if (device == IntPtr.Zero) return "cpu";
            TranscribeNative.TranscribeDeviceInfo info = new TranscribeNative.TranscribeDeviceInfo();
            TranscribeNative.transcribe_device_info_init(ref info);
            if (TranscribeNative.transcribe_device_get_info(device, ref info) != TranscribeNative.TRANSCRIBE_OK) return "unknown";
            return TranscribeNative.PtrToUtf8String(info.Kind).ToLowerInvariant();
        }

        public ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
            return Run(pcm, offset, count, vocabulary, abort, current == null ? AsrStyle.Clean : current.Style,
                current == null ? AsrTimestamps.None : current.Timestamps, false);
        }

        public ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort,
            AsrStyle style, AsrTimestamps timestamps, bool hasOverrides)
        {
            ResetActiveStreamIfAny();
            AsrStyle effectiveStyle = hasOverrides ? style : (current == null ? AsrStyle.Clean : current.Style);
            bool wordTimestamps = hasOverrides ? timestamps == AsrTimestamps.Word
                : current != null && current.Timestamps == AsrTimestamps.Word;
            return RunOnSession(session, wordTimestamps, effectiveStyle, pcm, offset, count, vocabulary, abort);
        }

        public ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
            return RunPreview(pcm, offset, count, vocabulary, abort, current == null ? AsrStyle.Clean : current.Style, false);
        }

        public ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort,
            AsrStyle style, bool hasStyleOverride)
        {
            ResetActiveStreamIfAny();
            if (!Loaded) throw new AsrException(AsrError.NotLoaded, "No model is loaded.");
            // Preview always reuses the main session: RunPreview resets any active stream first
            // and the worker serializes preview vs final work, so a dedicated preview session
            // (and its ~256 MiB headroom) is unreachable dead weight.
            AsrStyle effectiveStyle = hasStyleOverride ? style : (current == null ? AsrStyle.Clean : current.Style);
            return RunOnSession(session, supportsWordTimestamps, effectiveStyle, pcm, offset, count, vocabulary, abort);
        }

        // An abandoned native stream must never corrupt a later offline decode: reset it first
        // and swallow non-fatal errors so Run/RunPreview always start from a clean session.
        private void ResetActiveStreamIfAny()
        {
            if (!streamActive) return;
            try { StreamReset(); }
            catch (Exception)
            {
                streamActive = false;
                streamAbortCheck = null;
            }
        }

        private ChunkOutput RunOnSession(IntPtr targetSession, bool requestWordTimestamps, AsrStyle effectiveStyle, float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
            if (!Loaded || targetSession == IntPtr.Zero) throw new AsrException(AsrError.NotLoaded, "No model is loaded.");
            if (count <= 0 || count > MaxCallSamples || offset < 0 || offset + count > pcm.Length)
                throw new AsrException(AsrError.BadAudio, "A native call must receive 1 sample to 35 s of audio.");

            TranscribeNative.TranscribeRunParams rp = new TranscribeNative.TranscribeRunParams();
            TranscribeNative.transcribe_run_params_init(ref rp);
            rp.Task = TranscribeNative.TRANSCRIBE_TASK_TRANSCRIBE;
            rp.Timestamps = requestWordTimestamps ? TranscribeNative.TRANSCRIBE_TIMESTAMPS_WORD : TranscribeNative.TRANSCRIBE_TIMESTAMPS_NONE;
            rp.Language = language;
            if (supportsStyle)
                rp.TranscriptStyle = effectiveStyle == AsrStyle.Verbatim
                    ? TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_VERBATIM : TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_CLEAN;

            List<IntPtr> terms = new List<IntPtr>();
            IntPtr termArray = IntPtr.Zero;
            GCHandle pin = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            try
            {
                if (supportsVocabulary && vocabulary != null)
                {
                    foreach (string term in VocabularyFilter.Usable(vocabulary)) terms.Add(TranscribeNative.StringToUtf8Ptr(term));
                    if (terms.Count > 0)
                    {
                        termArray = Marshal.AllocHGlobal(IntPtr.Size * terms.Count);
                        for (int i = 0; i < terms.Count; i++) Marshal.WriteIntPtr(termArray, i * IntPtr.Size, terms[i]);
                        rp.Vocabulary = termArray;
                        rp.NVocabulary = terms.Count;
                    }
                }
                abortCheck = abort;
                IntPtr start = new IntPtr(pin.AddrOfPinnedObject().ToInt64() + (long)offset * 4);
                int status = TranscribeNative.transcribe_run(targetSession, start, count, ref rp);
                if (status == TranscribeNative.TRANSCRIBE_ERR_UNSUPPORTED_TIMESTAMPS && requestWordTimestamps)
                {
                    rp.Timestamps = TranscribeNative.TRANSCRIBE_TIMESTAMPS_NONE;
                    requestWordTimestamps = false;
                    status = TranscribeNative.transcribe_run(targetSession, start, count, ref rp);
                }
                abortCheck = null;

                ChunkOutput output = new ChunkOutput();
                output.Aborted = status == TranscribeNative.TRANSCRIBE_ERR_ABORTED;
                output.Truncated = status == TranscribeNative.TRANSCRIBE_ERR_OUTPUT_TRUNCATED
                    || status == TranscribeNative.TRANSCRIBE_ERR_OUTPUT_REPETITION || TranscribeNative.transcribe_was_truncated(targetSession);
                if (status == TranscribeNative.TRANSCRIBE_ERR_BACKEND)
                    throw new AsrException(AsrError.BackendUnavailable, "Backend error during decoding.");
                if (status != TranscribeNative.TRANSCRIBE_OK && !output.Aborted && !output.Truncated)
                    throw new AsrException(status == TranscribeNative.TRANSCRIBE_ERR_OOM ? AsrError.InsufficientMemory : AsrError.RunFailed,
                        "Decoding failed: " + TranscribeNative.StatusString(status));
                TranscribeNative.TranscribeTimings timings = new TranscribeNative.TranscribeTimings();
                TranscribeNative.transcribe_timings_init(ref timings);
                if (TranscribeNative.transcribe_get_timings(targetSession, ref timings) == TranscribeNative.TRANSCRIBE_OK)
                {
                    output.MelMs = timings.MelMs;
                    output.EncodeMs = timings.EncodeMs;
                    output.DecodeMs = timings.DecodeMs;
                }
                output.Text = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_full_text(targetSession)).Trim();
                if (requestWordTimestamps)
                {
                    int n = TranscribeNative.transcribe_n_words(targetSession);
                    for (int i = 0; i < n; i++)
                    {
                        TranscribeNative.TranscribeWord w = new TranscribeNative.TranscribeWord();
                        TranscribeNative.transcribe_word_init(ref w);
                        if (TranscribeNative.transcribe_get_word(targetSession, i, ref w) != TranscribeNative.TRANSCRIBE_OK) continue;
                        AsrWord word = new AsrWord();
                        word.StartMs = w.T0Ms; word.EndMs = w.T1Ms; word.Text = TranscribeNative.PtrToUtf8String(w.Text).Trim();
                        output.Words.Add(word);
                    }
                }
                return output;
            }
            finally
            {
                abortCheck = null;
                pin.Free();
                foreach (IntPtr term in terms) Marshal.FreeHGlobal(term);
                if (termArray != IntPtr.Zero) Marshal.FreeHGlobal(termArray);
            }
        }

        // ---- Native streaming ---------------------------------------------------------------

        private void EnsureStreamSession()
        {
            if (streamSession != IntPtr.Zero) return;
            TranscribeNative.TranscribeSessionParams sp = new TranscribeNative.TranscribeSessionParams();
            TranscribeNative.transcribe_session_params_init(ref sp);
            sp.NThreads = sessionThreads > 0 ? sessionThreads : Math.Max(1, Math.Min(6, Environment.ProcessorCount / 2));
            int status = TranscribeNative.transcribe_session_init(model, ref sp, out streamSession);
            if (status != TranscribeNative.TRANSCRIBE_OK || streamSession == IntPtr.Zero)
            {
                streamSession = IntPtr.Zero;
                throw new AsrException(AsrError.RunFailed, "Stream session init failed: " + TranscribeNative.StatusString(status));
            }
            TranscribeNative.transcribe_set_abort_callback(streamSession, streamAbortPin, IntPtr.Zero);
        }

        private static AsrError MapStreamStatus(int status)
        {
            if (status == TranscribeNative.TRANSCRIBE_OK) return AsrError.Ok;
            if (status == TranscribeNative.TRANSCRIBE_ERR_ABORTED) return AsrError.Cancelled;
            if (status == TranscribeNative.TRANSCRIBE_ERR_BACKEND) return AsrError.BackendUnavailable;
            if (status == TranscribeNative.TRANSCRIBE_ERR_OOM) return AsrError.InsufficientMemory;
            if (status == TranscribeNative.TRANSCRIBE_ERR_INVALID_ARG) return AsrError.BadAudio;
            return AsrError.RunFailed;
        }

        private StreamUpdateResult StreamSnapshot(ulong id, double runMs, bool isFinal)
        {
            StreamUpdateResult result = new StreamUpdateResult();
            result.Id = id;
            result.RunMs = runMs;
            result.IsFinal = isFinal;
            if (streamSession == IntPtr.Zero)
            {
                result.Error = AsrError.NotLoaded;
                result.Message = "No stream session.";
                return result;
            }
            TranscribeNative.TranscribeStreamText text = new TranscribeNative.TranscribeStreamText();
            TranscribeNative.transcribe_stream_text_init(ref text);
            int textStatus = TranscribeNative.transcribe_stream_get_text(streamSession, ref text);
            if (textStatus == TranscribeNative.TRANSCRIBE_OK)
            {
                result.FullText = TranscribeNative.PtrToUtf8String(text.FullText, text.FullTextBytes).Trim();
                result.CommittedText = TranscribeNative.PtrToUtf8String(text.CommittedText, text.CommittedTextBytes).Trim();
                result.TentativeText = TranscribeNative.PtrToUtf8String(text.TentativeText, text.TentativeTextBytes).Trim();
            }
            else
            {
                // Never return success-shaped empty text for a native read failure.
                result.Error = MapStreamStatus(textStatus);
                result.Message = "Failed to read stream text: " + TranscribeNative.StatusString(textStatus);
            }
            result.Revision = TranscribeNative.transcribe_stream_revision(streamSession);
            return result;
        }

        // Applies the optimal family extension when the loaded model accepts its kind on the
        // STREAM slot: PKST att_context_right=6 (nemotron), PKBS 4000/240/240 on Vulkan else
        // 5600/320/320 (parakeet-unified), MSST min_decode_interval_ms=120 (moonshine-streaming).
        // Returns an unmanaged buffer the caller frees after transcribe_stream_begin (the
        // library copies values out).
        private IntPtr BuildStreamExt(StreamBeginRequest request)
        {
            if (TranscribeNative.transcribe_model_accepts_ext_kind(model, TranscribeNative.TRANSCRIBE_EXT_SLOT_STREAM,
                TranscribeNative.TRANSCRIBE_EXT_KIND_PARAKEET_STREAM))
            {
                TranscribeNative.TranscribeParakeetStreamExt ext = new TranscribeNative.TranscribeParakeetStreamExt();
                TranscribeNative.transcribe_parakeet_stream_ext_init(ref ext);
                ext.AttContextRight = request == null ? 6 : request.AttContextRight;
                IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TranscribeNative.TranscribeParakeetStreamExt)));
                Marshal.StructureToPtr(ext, ptr, false);
                return ptr;
            }
            if (TranscribeNative.transcribe_model_accepts_ext_kind(model, TranscribeNative.TRANSCRIBE_EXT_SLOT_STREAM,
                TranscribeNative.TRANSCRIBE_EXT_KIND_PARAKEET_BUFFERED_STREAM))
            {
                TranscribeNative.TranscribeParakeetBufferedStreamExt ext = new TranscribeNative.TranscribeParakeetBufferedStreamExt();
                TranscribeNative.transcribe_parakeet_buffered_stream_ext_init(ref ext);
                // Explicit caller values win; otherwise Vulkan uses the benchmarked
                // 4000/240/240 lookahead (all multiples of 80 ms) and CPU keeps 5600/320/320.
                bool customBuffered = request != null
                    && (request.BufferedLeftMs != 5600 || request.BufferedChunkMs != 320 || request.BufferedRightMs != 320);
                if (customBuffered)
                {
                    ext.LeftMs = request.BufferedLeftMs;
                    ext.ChunkMs = request.BufferedChunkMs;
                    ext.RightMs = request.BufferedRightMs;
                }
                else if (String.Equals(Backend, "vulkan", StringComparison.OrdinalIgnoreCase))
                {
                    ext.LeftMs = 4000;
                    ext.ChunkMs = 240;
                    ext.RightMs = 240;
                }
                else
                {
                    ext.LeftMs = 5600;
                    ext.ChunkMs = 320;
                    ext.RightMs = 320;
                }
                IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TranscribeNative.TranscribeParakeetBufferedStreamExt)));
                Marshal.StructureToPtr(ext, ptr, false);
                return ptr;
            }
            if (TranscribeNative.transcribe_model_accepts_ext_kind(model, TranscribeNative.TRANSCRIBE_EXT_SLOT_STREAM,
                TranscribeNative.TRANSCRIBE_EXT_KIND_MOONSHINE_STREAMING_STREAM))
            {
                TranscribeNative.TranscribeMoonshineStreamingStreamExt ext = new TranscribeNative.TranscribeMoonshineStreamingStreamExt();
                TranscribeNative.transcribe_moonshine_streaming_stream_ext_init(ref ext);
                ext.MinDecodeIntervalMs = request == null ? 120 : request.MoonshineMinDecodeIntervalMs;
                IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TranscribeNative.TranscribeMoonshineStreamingStreamExt)));
                Marshal.StructureToPtr(ext, ptr, false);
                return ptr;
            }
            return IntPtr.Zero;
        }

        public StreamUpdateResult StreamBegin(StreamBeginRequest request)
        {
            if (!Loaded) throw new AsrException(AsrError.NotLoaded, "No model is loaded.");
            if (!supportsStreaming) throw new AsrException(AsrError.RunFailed, "This model does not support streaming.");
            if (request == null) request = new StreamBeginRequest();
            EnsureStreamSession();
            if (streamActive) TranscribeNative.transcribe_stream_reset(streamSession);

            TranscribeNative.TranscribeRunParams rp = new TranscribeNative.TranscribeRunParams();
            TranscribeNative.transcribe_run_params_init(ref rp);
            rp.Task = TranscribeNative.TRANSCRIBE_TASK_TRANSCRIBE;
            bool wordTimestamps = request.HasOverrides ? request.Timestamps == AsrTimestamps.Word
                : current != null && current.Timestamps == AsrTimestamps.Word;
            rp.Timestamps = wordTimestamps ? TranscribeNative.TRANSCRIBE_TIMESTAMPS_WORD : TranscribeNative.TRANSCRIBE_TIMESTAMPS_NONE;
            rp.Language = language;
            AsrStyle effectiveStyle = request.HasOverrides ? request.Style : (current == null ? AsrStyle.Clean : current.Style);
            if (supportsStyle)
                rp.TranscriptStyle = effectiveStyle == AsrStyle.Verbatim
                    ? TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_VERBATIM : TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_CLEAN;

            TranscribeNative.TranscribeStreamParams sp = new TranscribeNative.TranscribeStreamParams();
            TranscribeNative.transcribe_stream_params_init(ref sp);
            sp.CommitPolicy = TranscribeNative.TRANSCRIBE_STREAM_COMMIT_AUTO;

            List<IntPtr> terms = new List<IntPtr>();
            IntPtr termArray = IntPtr.Zero;
            IntPtr extPtr = IntPtr.Zero;
            try
            {
                if (supportsVocabulary && request.Vocabulary != null)
                {
                    foreach (string term in VocabularyFilter.Usable(request.Vocabulary)) terms.Add(TranscribeNative.StringToUtf8Ptr(term));
                    if (terms.Count > 0)
                    {
                        termArray = Marshal.AllocHGlobal(IntPtr.Size * terms.Count);
                        for (int i = 0; i < terms.Count; i++) Marshal.WriteIntPtr(termArray, i * IntPtr.Size, terms[i]);
                        rp.Vocabulary = termArray;
                        rp.NVocabulary = terms.Count;
                    }
                }
                extPtr = BuildStreamExt(request);
                sp.Family = extPtr;
                int status = TranscribeNative.transcribe_stream_begin(streamSession, ref rp, ref sp);
                streamActive = status == TranscribeNative.TRANSCRIBE_OK;
                if (!streamActive)
                {
                    StreamUpdateResult failed = StreamSnapshot(request.Id, 0, false);
                    failed.Error = MapStreamStatus(status);
                    failed.Message = TranscribeNative.StatusString(status);
                    return failed;
                }
            }
            finally
            {
                foreach (IntPtr term in terms) Marshal.FreeHGlobal(term);
                if (termArray != IntPtr.Zero) Marshal.FreeHGlobal(termArray);
                if (extPtr != IntPtr.Zero) Marshal.FreeHGlobal(extPtr);
            }
            return StreamSnapshot(request.Id, 0, false);
        }

        public StreamUpdateResult StreamFeed(float[] pcm16k)
        {
            return StreamFeed(pcm16k, 0);
        }

        internal StreamUpdateResult StreamFeed(float[] pcm16k, ulong id)
        {
            if (!Loaded || streamSession == IntPtr.Zero || !streamActive)
                return StreamUpdateResult.Failure(id, AsrError.NotLoaded, "No active stream; call stream_begin first.");
            if (pcm16k == null || pcm16k.Length == 0)
                return StreamUpdateResult.Failure(id, AsrError.BadAudio, "No audio.");
            GCHandle pin = GCHandle.Alloc(pcm16k, GCHandleType.Pinned);
            TranscribeNative.TranscribeStreamUpdate update = new TranscribeNative.TranscribeStreamUpdate();
            TranscribeNative.transcribe_stream_update_init(ref update);
            Stopwatch clock = Stopwatch.StartNew();
            int status;
            try { status = TranscribeNative.transcribe_stream_feed(streamSession, pin.AddrOfPinnedObject(), pcm16k.Length, ref update); }
            finally { pin.Free(); clock.Stop(); }
            if (status != TranscribeNative.TRANSCRIBE_OK) streamActive = false;
            StreamUpdateResult result = StreamSnapshot(id, clock.Elapsed.TotalMilliseconds, false);
            if (status != TranscribeNative.TRANSCRIBE_OK)
            {
                result.Error = MapStreamStatus(status);
                result.Message = TranscribeNative.StatusString(status);
            }
            return result;
        }

        public StreamUpdateResult StreamFinalize()
        {
            return StreamFinalize(0);
        }

        internal StreamUpdateResult StreamFinalize(ulong id)
        {
            if (!Loaded || streamSession == IntPtr.Zero || !streamActive)
                return StreamUpdateResult.Failure(id, AsrError.NotLoaded, "No active stream; call stream_begin first.");
            TranscribeNative.TranscribeStreamUpdate update = new TranscribeNative.TranscribeStreamUpdate();
            TranscribeNative.transcribe_stream_update_init(ref update);
            Stopwatch clock = Stopwatch.StartNew();
            int status = TranscribeNative.transcribe_stream_finalize(streamSession, ref update);
            clock.Stop();
            streamActive = false;
            StreamUpdateResult result = StreamSnapshot(id, clock.Elapsed.TotalMilliseconds, true);
            if (status != TranscribeNative.TRANSCRIBE_OK)
            {
                result.Error = MapStreamStatus(status);
                result.Message = TranscribeNative.StatusString(status);
                result.IsFinal = true;
            }
            return result;
        }

        public StreamUpdateResult StreamReset()
        {
            if (streamSession != IntPtr.Zero) TranscribeNative.transcribe_stream_reset(streamSession);
            streamActive = false;
            streamAbortCheck = null;
            return StreamUpdateResult.Failure(0, AsrError.Ok, "");
        }

        public void Unload()
        {
            if (streamSession != IntPtr.Zero && streamActive) TranscribeNative.transcribe_stream_reset(streamSession);
            streamActive = false;
            streamAbortCheck = null;
            if (streamSession != IntPtr.Zero) { TranscribeNative.transcribe_session_free(streamSession); streamSession = IntPtr.Zero; }
            if (session != IntPtr.Zero) { TranscribeNative.transcribe_session_free(session); session = IntPtr.Zero; }
            if (model != IntPtr.Zero) { TranscribeNative.transcribe_model_free(model); model = IntPtr.Zero; }
            if (language != IntPtr.Zero) { Marshal.FreeHGlobal(language); language = IntPtr.Zero; }
            current = null;
            Backend = "";
            supportsStreaming = false;
            maxAudioMs = 0;
        }
    }

    public static class VocabularyFilter
    {
        public const int MaxTerms = 256;

        // Parakeet's boosting mishandles punctuation-heavy terms (localhost:3000 lost "3000";
        // e-mail addresses are skipped). Those are left to the text pipeline instead.
        public static List<string> Usable(IEnumerable<string> terms)
        {
            List<string> result = new List<string>();
            foreach (string raw in terms)
            {
                string term = (raw ?? "").Trim();
                if (term.Length == 0 || term.Length > 64 || term.IndexOfAny(new[] { ':', '@', '/', '\\', '\r', '\n' }) >= 0) continue;
                if (!result.Contains(term)) result.Add(term);
                if (result.Count == MaxTerms) break;
            }
            return result;
        }
    }
}
