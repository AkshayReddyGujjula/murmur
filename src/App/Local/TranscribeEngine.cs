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
        public List<AsrWord> Words = new List<AsrWord>();   // times relative to the chunk start
    }

    // One loaded model and up to two sessions (final + lazy preview). Every method runs on the worker's single work thread.
    public interface IAsrEngine
    {
        // Loads the runtime; returns the runtime version and commit, or throws AsrException.
        string[] Initialize(string runtimeDirectory);
        AsrLoadResult Load(AsrLoadRequest request);
        // One native call. count is always <= 35 s of 16 kHz audio. abort is polled by the decoder.
        ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort);
        // Rolling-window preview call on the dedicated preview session with word timestamps enabled.
        ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort);
        void Unload();
        bool Loaded { get; }
        string Backend { get; }
    }

    internal sealed class TranscribeEngine : IAsrEngine, IAsrDiarizer
    {
        private const int MaxCallSamples = 35 * TranscribeRequest.SampleRate;
        private IntPtr model, session, previewSession, language;
        private string runtimeDirectory;
        private uint backendMask;
        private string arch = "";
        private AsrLoadRequest current;
        private int sessionThreads;
        private bool supportsStyle, supportsVocabulary, supportsWordTimestamps;
        private Func<bool> abortCheck;
        private Func<bool> previewAbortCheck;
        private readonly TranscribeNative.TranscribeAbortCallback abortPin;
        private readonly TranscribeNative.TranscribeAbortCallback previewAbortPin;

        internal TranscribeEngine()
        {
            abortPin = OnAbort;
            previewAbortPin = OnPreviewAbort;
        }

        public bool Loaded { get { return session != IntPtr.Zero; } }
        public string Backend { get; private set; }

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

        private bool OnPreviewAbort(IntPtr userdata)
        {
            Func<bool> check = previewAbortCheck;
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
            supportsWordTimestamps = TranscribeNative.transcribe_model_get_capabilities(model, ref caps) == TranscribeNative.TRANSCRIBE_OK
                && caps.MaxTimestampKind >= TranscribeNative.TRANSCRIBE_TIMESTAMPS_WORD;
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
            return result;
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
            return RunOnSession(session, false, current != null && current.Timestamps == AsrTimestamps.Word, pcm, offset, count, vocabulary, abort);
        }

        public ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
            if (!Loaded) throw new AsrException(AsrError.NotLoaded, "No model is loaded.");
            if (previewSession == IntPtr.Zero)
            {
                TranscribeNative.TranscribeSessionParams sp = new TranscribeNative.TranscribeSessionParams();
                TranscribeNative.transcribe_session_params_init(ref sp);
                sp.NThreads = sessionThreads > 0 ? sessionThreads : Math.Max(1, Math.Min(6, Environment.ProcessorCount / 2));
                int status = TranscribeNative.transcribe_session_init(model, ref sp, out previewSession);
                if (status != TranscribeNative.TRANSCRIBE_OK || previewSession == IntPtr.Zero)
                {
                    previewSession = IntPtr.Zero;
                    throw new AsrException(AsrError.RunFailed, "Preview session init failed: " + TranscribeNative.StatusString(status));
                }
                TranscribeNative.transcribe_set_abort_callback(previewSession, previewAbortPin, IntPtr.Zero);
            }
            return RunOnSession(previewSession, true, supportsWordTimestamps, pcm, offset, count, vocabulary, abort);
        }

        private ChunkOutput RunOnSession(IntPtr targetSession, bool isPreview, bool requestWordTimestamps, float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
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
                rp.TranscriptStyle = current.Style == AsrStyle.Verbatim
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
                if (isPreview) previewAbortCheck = abort; else abortCheck = abort;
                IntPtr start = new IntPtr(pin.AddrOfPinnedObject().ToInt64() + (long)offset * 4);
                int status = TranscribeNative.transcribe_run(targetSession, start, count, ref rp);
                if (status == TranscribeNative.TRANSCRIBE_ERR_UNSUPPORTED_TIMESTAMPS && requestWordTimestamps)
                {
                    rp.Timestamps = TranscribeNative.TRANSCRIBE_TIMESTAMPS_NONE;
                    requestWordTimestamps = false;
                    status = TranscribeNative.transcribe_run(targetSession, start, count, ref rp);
                }
                if (isPreview) previewAbortCheck = null; else abortCheck = null;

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
                    output.EncodeMs = timings.EncodeMs;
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
                if (isPreview) previewAbortCheck = null; else abortCheck = null;
                pin.Free();
                foreach (IntPtr term in terms) Marshal.FreeHGlobal(term);
                if (termArray != IntPtr.Zero) Marshal.FreeHGlobal(termArray);
            }
        }

        public void Unload()
        {
            if (previewSession != IntPtr.Zero) { TranscribeNative.transcribe_session_free(previewSession); previewSession = IntPtr.Zero; }
            if (session != IntPtr.Zero) { TranscribeNative.transcribe_session_free(session); session = IntPtr.Zero; }
            if (model != IntPtr.Zero) { TranscribeNative.transcribe_model_free(model); model = IntPtr.Zero; }
            if (language != IntPtr.Zero) { Marshal.FreeHGlobal(language); language = IntPtr.Zero; }
            current = null;
            Backend = "";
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
