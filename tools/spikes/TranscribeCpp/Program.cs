using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TranscribeBench
{
    internal sealed class ChunkInfo
    {
        public int Index;
        public double StartSec;
        public double EndSec;
        public int OffsetSamples;
        public int LengthSamples;
    }

    internal sealed class ChunkRunResult
    {
        public int ChunkIndex;
        public double StartSec;
        public double EndSec;
        public int Status;
        public string StatusName;
        public bool WasTruncated;
        public double WallMs;
        public float MelMs;
        public float EncodeMs;
        public float DecodeMs;
        public int WordCount;
        public string Text;
        public bool RepetitionDetected;
        public string RepetitionDetail;
    }

    internal sealed class FullRunResult
    {
        public int RunIndex;
        public bool IsWarmup;
        public double TotalWallMs;
        public double Rtf;
        public double AudioSec;
        public int ErrorCount;
        public bool AnyTruncated;
        public bool RepetitionDetected;
        public string RepetitionDetail;
        public string Text;
        public List<ChunkRunResult> Chunks;
    }

    internal static class Program
    {
        private const string DefaultRuntimeDir = @"D:\murmur-dev\runtime\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan";
        private static readonly object LogLock = new object();
        private static readonly List<string> NativeWarnings = new List<string>();
        private static bool QuietNative = false;
        // Keep static reference so GC never collects the native callback delegate!
        private static TranscribeNative.TranscribeLogCallback LogCallbackPin;

        private static int Main(string[] args)
        {
            string modelPath = null;
            string backendStr = "cpu";
            int threads = 6;
            string wavPath = null;
            string styleStr = "default";
            string vocabPath = null;
            double chunkSeconds = 30.0;
            int runs = 3;
            string languageArg = null;
            string timestampsStr = "auto";
            double startSeconds = 0.0;
            double sliceSeconds = 0.0;
            string splitMode = "energy";
            string runtimeDir = DefaultRuntimeDir;
            bool noMmap = false;
            string jsonOut = null;
            bool printWords = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--model" && i + 1 < args.Length) { modelPath = args[++i]; }
                else if (a == "--backend" && i + 1 < args.Length) { backendStr = args[++i].ToLowerInvariant(); }
                else if (a == "--threads" && i + 1 < args.Length) { threads = int.Parse(args[++i], CultureInfo.InvariantCulture); }
                else if (a == "--wav" && i + 1 < args.Length) { wavPath = args[++i]; }
                else if (a == "--style" && i + 1 < args.Length) { styleStr = args[++i].ToLowerInvariant(); }
                else if (a == "--vocab" && i + 1 < args.Length) { vocabPath = args[++i]; }
                else if (a == "--chunk-seconds" && i + 1 < args.Length) { chunkSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture); }
                else if (a == "--runs" && i + 1 < args.Length) { runs = int.Parse(args[++i], CultureInfo.InvariantCulture); }
                else if (a == "--language" && i + 1 < args.Length) { languageArg = args[++i]; }
                else if (a == "--timestamps" && i + 1 < args.Length) { timestampsStr = args[++i].ToLowerInvariant(); }
                else if (a == "--start-seconds" && i + 1 < args.Length) { startSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture); }
                else if (a == "--slice-seconds" && i + 1 < args.Length) { sliceSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture); }
                else if (a == "--split-mode" && i + 1 < args.Length) { splitMode = args[++i].ToLowerInvariant(); }
                else if (a == "--runtime-dir" && i + 1 < args.Length) { runtimeDir = args[++i]; }
                else if (a == "--no-mmap") { noMmap = true; }
                else if (a == "--json-out" && i + 1 < args.Length) { jsonOut = args[++i]; }
                else if (a == "--quiet-native") { QuietNative = true; }
                else if (a == "--print-words") { printWords = true; }
                else if (a == "--help" || a == "-h") { PrintUsage(); return 0; }
                else
                {
                    Console.Error.WriteLine("Unknown or incomplete argument: " + a);
                    PrintUsage();
                    return 2;
                }
            }

            if (string.IsNullOrEmpty(modelPath) || string.IsNullOrEmpty(wavPath))
            {
                Console.Error.WriteLine("Error: --model and --wav are required.");
                PrintUsage();
                return 2;
            }
            if (chunkSeconds <= 0.0 || chunkSeconds > 35.0)
            {
                Console.Error.WriteLine("Error: --chunk-seconds must be in (0, 35] to respect the hard chunk cap.");
                return 2;
            }
            if (runs < 1) runs = 1;

            int backendReq;
            uint allowedMask;
            if (backendStr == "cpu")
            {
                backendReq = TranscribeNative.TRANSCRIBE_BACKEND_CPU;
                allowedMask = TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU;
            }
            else if (backendStr == "cpu_accel")
            {
                backendReq = TranscribeNative.TRANSCRIBE_BACKEND_CPU_ACCEL;
                allowedMask = TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU;
            }
            else if (backendStr == "vulkan")
            {
                backendReq = TranscribeNative.TRANSCRIBE_BACKEND_VULKAN;
                allowedMask = TranscribeNative.TRANSCRIBE_BACKEND_MASK_CPU | TranscribeNative.TRANSCRIBE_BACKEND_MASK_VULKAN;
            }
            else if (backendStr == "auto")
            {
                backendReq = TranscribeNative.TRANSCRIBE_BACKEND_AUTO;
                allowedMask = TranscribeNative.TRANSCRIBE_BACKEND_MASK_ALL;
            }
            else
            {
                Console.Error.WriteLine("Error: unsupported --backend " + backendStr);
                return 2;
            }

            int styleEnum;
            if (styleStr == "default") styleEnum = TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_DEFAULT;
            else if (styleStr == "verbatim") styleEnum = TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_VERBATIM;
            else if (styleStr == "clean") styleEnum = TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_CLEAN;
            else
            {
                Console.Error.WriteLine("Error: unsupported --style " + styleStr);
                return 2;
            }

            int tsEnum;
            if (timestampsStr == "auto") tsEnum = TranscribeNative.TRANSCRIBE_TIMESTAMPS_AUTO;
            else if (timestampsStr == "none") tsEnum = TranscribeNative.TRANSCRIBE_TIMESTAMPS_NONE;
            else if (timestampsStr == "word") tsEnum = TranscribeNative.TRANSCRIBE_TIMESTAMPS_WORD;
            else
            {
                Console.Error.WriteLine("Error: unsupported --timestamps " + timestampsStr);
                return 2;
            }

            // Load WAV
            float[] allSamples;
            int sampleRate;
            ReadWav16BitMono(wavPath, out allSamples, out sampleRate);
            if (sampleRate != 16000)
            {
                Console.Error.WriteLine("Error: expected 16000 Hz WAV, got " + sampleRate);
                return 2;
            }

            int startSample = (int)Math.Round(startSeconds * sampleRate);
            if (startSample < 0) startSample = 0;
            if (startSample >= allSamples.Length)
            {
                Console.Error.WriteLine("Error: --start-seconds past end of WAV.");
                return 2;
            }
            int sampleCount = allSamples.Length - startSample;
            if (sliceSeconds > 0.0)
            {
                int wanted = (int)Math.Round(sliceSeconds * sampleRate);
                if (wanted < sampleCount) sampleCount = wanted;
            }
            float[] pcm = new float[sampleCount];
            Array.Copy(allSamples, startSample, pcm, 0, sampleCount);
            allSamples = null;
            double audioSec = (double)pcm.Length / sampleRate;

            List<ChunkInfo> chunks = BuildChunks(pcm, sampleRate, chunkSeconds, splitMode);

            // Load vocab terms if specified
            List<string> vocabTerms = new List<string>();
            if (!string.IsNullOrEmpty(vocabPath))
            {
                string[] lines = File.ReadAllLines(vocabPath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string t = lines[i].Trim();
                    if (t.Length > 0 && !t.StartsWith("#"))
                    {
                        vocabTerms.Add(t);
                    }
                }
            }

            // Configure native DLL directory
            if (!Directory.Exists(runtimeDir))
            {
                Console.Error.WriteLine("Error: runtime directory not found: " + runtimeDir);
                return 2;
            }
            if (!TranscribeNative.SetDllDirectory(runtimeDir))
            {
                Console.Error.WriteLine("Error: SetDllDirectory failed: " + Marshal.GetLastWin32Error());
                return 2;
            }

            // Install log callback ONCE before backend init or model load
            LogCallbackPin = new TranscribeNative.TranscribeLogCallback(OnNativeLog);
            TranscribeNative.transcribe_log_set(LogCallbackPin, IntPtr.Zero);

            string libVersion = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_version());
            string libCommit = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_version_commit());
            Console.WriteLine(string.Format("transcribe.cpp version={0} commit={1}", libVersion, libCommit));

            // Verify C# struct layouts against native ABI before calling any *_init
            TranscribeNative.VerifyAbiSizes();
            Console.WriteLine("ABI struct sizes verified: OK");

            // Initialize dynamic backends
            IntPtr dirPtr = TranscribeNative.StringToUtf8Ptr(runtimeDir);
            try
            {
                TranscribeNative.TranscribeBackendInitParams bParams = new TranscribeNative.TranscribeBackendInitParams();
                TranscribeNative.transcribe_backend_init_params_init(ref bParams);
                bParams.ArtifactDir = dirPtr;
                bParams.AllowedBackends = allowedMask;
                int bStatus = TranscribeNative.transcribe_init_backends_ex(ref bParams);
                if (bStatus != TranscribeNative.TRANSCRIBE_OK)
                {
                    Console.Error.WriteLine(string.Format("transcribe_init_backends_ex failed: {0} ({1})",
                        bStatus, TranscribeNative.StatusString(bStatus)));
                    return 1;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(dirPtr);
            }

            // Enumerate registered devices & capture Vulkan VRAM before load
            int devCount = TranscribeNative.transcribe_device_count();
            IntPtr vulkanDev = IntPtr.Zero;
            ulong vramTotalBytes = 0;
            ulong vramFreeBeforeLoad = 0;
            string vulkanDevName = "";
            for (int d = 0; d < devCount; d++)
            {
                IntPtr dev = TranscribeNative.transcribe_device_get(d);
                TranscribeNative.TranscribeDeviceInfo dInfo = new TranscribeNative.TranscribeDeviceInfo();
                TranscribeNative.transcribe_device_info_init(ref dInfo);
                if (TranscribeNative.transcribe_device_get_info(dev, ref dInfo) == TranscribeNative.TRANSCRIBE_OK)
                {
                    string dName = TranscribeNative.PtrToUtf8String(dInfo.Name);
                    string dDesc = TranscribeNative.PtrToUtf8String(dInfo.Description);
                    string dKind = TranscribeNative.PtrToUtf8String(dInfo.Kind);
                    Console.WriteLine(string.Format("Device[{0}]: kind={1} type={2} name={3} desc=\"{4}\" mem={5:F0}/{6:F0} MiB",
                        d, dKind, dInfo.DeviceType, dName, dDesc,
                        dInfo.MemoryFree / (1024.0 * 1024.0),
                        dInfo.MemoryTotal / (1024.0 * 1024.0)));
                    if (dKind == "vulkan" && vulkanDev == IntPtr.Zero)
                    {
                        vulkanDev = dev;
                        vramTotalBytes = dInfo.MemoryTotal;
                        vramFreeBeforeLoad = dInfo.MemoryFree;
                        vulkanDevName = dDesc;
                    }
                }
            }

            if (!TranscribeNative.transcribe_backend_available(backendReq))
            {
                Console.Error.WriteLine("Error: requested backend is not available: " + backendStr);
                return 1;
            }

            // Sample baseline process memory
            ulong peakPrivateBytes = 0;
            ulong peakWorkingSetBytes = 0;
            ulong peakPagefileBytes = 0;
            SampleProcessMemory(ref peakPrivateBytes, ref peakWorkingSetBytes, ref peakPagefileBytes);

            IntPtr model = IntPtr.Zero;
            IntPtr session = IntPtr.Zero;
            double loadWallMs = 0.0;
            float nativeLoadMs = 0.0f;
            ulong vramFreeAfterLoad = 0;
            ulong vramFreeMin = ulong.MaxValue;
            string arch = "";
            string variant = "";
            string actualBackend = "";
            bool supportsVocab = false;
            bool supportsStyle = false;
            bool supportsStreaming = false;
            bool supportsLongForm = false;
            int maxTsKind = 0;
            long maxAudioMs = 0;

            List<FullRunResult> allRuns = new List<FullRunResult>();
            List<string> firstRunWords = new List<string>();

            try
            {
                // Load model
                TranscribeNative.TranscribeModelLoadParams loadParams = new TranscribeNative.TranscribeModelLoadParams();
                TranscribeNative.transcribe_model_load_params_init(ref loadParams);
                loadParams.Backend = backendReq;
                loadParams.NoMmap = noMmap ? (byte)1 : (byte)0;

                IntPtr modelPathPtr = TranscribeNative.StringToUtf8Ptr(modelPath);
                Stopwatch loadSw = Stopwatch.StartNew();
                int loadStatus;
                try
                {
                    loadStatus = TranscribeNative.transcribe_model_load_file(modelPathPtr, ref loadParams, out model);
                }
                finally
                {
                    Marshal.FreeHGlobal(modelPathPtr);
                }
                loadSw.Stop();
                loadWallMs = loadSw.Elapsed.TotalMilliseconds;

                if (loadStatus != TranscribeNative.TRANSCRIBE_OK || model == IntPtr.Zero)
                {
                    Console.Error.WriteLine(string.Format("transcribe_model_load_file failed: {0} ({1})",
                        loadStatus, TranscribeNative.StatusString(loadStatus)));
                    return 1;
                }

                SampleProcessMemory(ref peakPrivateBytes, ref peakWorkingSetBytes, ref peakPagefileBytes);

                arch = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_model_arch_string(model));
                variant = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_model_variant_string(model));
                actualBackend = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_model_backend(model));
                supportsVocab = TranscribeNative.transcribe_model_supports(model, TranscribeNative.TRANSCRIBE_FEATURE_VOCABULARY);
                supportsStyle = TranscribeNative.transcribe_model_supports(model, TranscribeNative.TRANSCRIBE_FEATURE_TRANSCRIPT_STYLE);
                supportsLongForm = TranscribeNative.transcribe_model_supports(model, TranscribeNative.TRANSCRIBE_FEATURE_LONG_FORM);

                TranscribeNative.TranscribeCapabilities caps = new TranscribeNative.TranscribeCapabilities();
                TranscribeNative.transcribe_capabilities_init(ref caps);
                if (TranscribeNative.transcribe_model_get_capabilities(model, ref caps) == TranscribeNative.TRANSCRIBE_OK)
                {
                    supportsStreaming = caps.SupportsStreaming != 0;
                    maxTsKind = caps.MaxTimestampKind;
                    maxAudioMs = caps.MaxAudioMs;
                }

                // Sample VRAM on model's device after load
                IntPtr modelDev = TranscribeNative.transcribe_model_device(model);
                bool isVulkan = actualBackend.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase);
                if (modelDev != IntPtr.Zero && isVulkan)
                {
                    TranscribeNative.TranscribeDeviceInfo mdInfo = new TranscribeNative.TranscribeDeviceInfo();
                    TranscribeNative.transcribe_device_info_init(ref mdInfo);
                    if (TranscribeNative.transcribe_device_get_info(modelDev, ref mdInfo) == TranscribeNative.TRANSCRIBE_OK)
                    {
                        vramTotalBytes = mdInfo.MemoryTotal;
                        vramFreeAfterLoad = mdInfo.MemoryFree;
                        if (vramFreeAfterLoad < vramFreeMin) vramFreeMin = vramFreeAfterLoad;
                    }
                }

                Console.WriteLine(string.Format(
                    "Model loaded: arch={0} variant={1} backend={2} load_ms={3:F1} max_audio_ms={4} max_ts={5} streaming={6} vocab={7} style={8} long_form={9}",
                    arch, variant, actualBackend, loadWallMs, maxAudioMs, maxTsKind,
                    supportsStreaming, supportsVocab, supportsStyle, supportsLongForm));

                // Create session
                TranscribeNative.TranscribeSessionParams sessParams = new TranscribeNative.TranscribeSessionParams();
                TranscribeNative.transcribe_session_params_init(ref sessParams);
                sessParams.NThreads = threads;
                int sessStatus = TranscribeNative.transcribe_session_init(model, ref sessParams, out session);
                if (sessStatus != TranscribeNative.TRANSCRIBE_OK || session == IntPtr.Zero)
                {
                    Console.Error.WriteLine(string.Format("transcribe_session_init failed: {0} ({1})",
                        sessStatus, TranscribeNative.StatusString(sessStatus)));
                    return 1;
                }

                // Read native load_ms
                TranscribeNative.TranscribeTimings initTimings = new TranscribeNative.TranscribeTimings();
                TranscribeNative.transcribe_timings_init(ref initTimings);
                if (TranscribeNative.transcribe_get_timings(session, ref initTimings) == TranscribeNative.TRANSCRIBE_OK)
                {
                    nativeLoadMs = initTimings.LoadMs;
                }

                // Determine language parameter
                string effectiveLang = languageArg;
                if (effectiveLang == null)
                {
                    if (arch == "cohere_v2" || arch == "cohere")
                    {
                        effectiveLang = "en";
                    }
                }
                else if (effectiveLang.Equals("auto", StringComparison.OrdinalIgnoreCase) || effectiveLang.Length == 0)
                {
                    effectiveLang = null;
                }

                Console.WriteLine(string.Format(
                    "Audio: {0:F2}s ({1} samples), chunks={2} (max={3:F1}s, mode={4}), threads={5}, lang={6}, style={7}, vocab={8}",
                    audioSec, pcm.Length, chunks.Count, chunkSeconds, splitMode, threads,
                    effectiveLang ?? "NULL(default)", styleStr, vocabTerms.Count));
                for (int c = 0; c < chunks.Count; c++)
                {
                    Console.WriteLine(string.Format("  Chunk[{0}]: {1:F2}s .. {2:F2}s ({3:F2}s, {4} samples)",
                        c, chunks[c].StartSec, chunks[c].EndSec, chunks[c].EndSec - chunks[c].StartSec, chunks[c].LengthSamples));
                }

                // Prepare native strings for run params
                IntPtr langPtr = TranscribeNative.StringToUtf8Ptr(effectiveLang);
                IntPtr vocabArrayPtr = IntPtr.Zero;
                IntPtr[] vocabItemPtrs = null;
                if (vocabTerms.Count > 0)
                {
                    vocabItemPtrs = new IntPtr[vocabTerms.Count];
                    vocabArrayPtr = Marshal.AllocHGlobal(IntPtr.Size * vocabTerms.Count);
                    for (int v = 0; v < vocabTerms.Count; v++)
                    {
                        vocabItemPtrs[v] = TranscribeNative.StringToUtf8Ptr(vocabTerms[v]);
                        Marshal.WriteIntPtr(vocabArrayPtr, v * IntPtr.Size, vocabItemPtrs[v]);
                    }
                }

                GCHandle pcmPin = GCHandle.Alloc(pcm, GCHandleType.Pinned);
                try
                {
                    IntPtr pcmBase = pcmPin.AddrOfPinnedObject();
                    int totalIterations = runs + 1; // run 0 is warmup, runs 1..runs are warm timed runs

                    for (int iter = 0; iter < totalIterations; iter++)
                    {
                        bool isWarmup = (iter == 0);
                        FullRunResult runRes = new FullRunResult();
                        runRes.RunIndex = iter;
                        runRes.IsWarmup = isWarmup;
                        runRes.AudioSec = audioSec;
                        runRes.Chunks = new List<ChunkRunResult>();

                        StringBuilder joined = new StringBuilder();
                        double totalMs = 0.0;

                        for (int c = 0; c < chunks.Count; c++)
                        {
                            ChunkInfo ci = chunks[c];
                            IntPtr chunkPtr = new IntPtr(pcmBase.ToInt64() + (long)ci.OffsetSamples * 4L);

                            TranscribeNative.TranscribeRunParams rp = new TranscribeNative.TranscribeRunParams();
                            TranscribeNative.transcribe_run_params_init(ref rp);
                            rp.Task = TranscribeNative.TRANSCRIBE_TASK_TRANSCRIBE;
                            rp.Timestamps = tsEnum;
                            rp.Language = langPtr;
                            if (supportsStyle || styleEnum != TranscribeNative.TRANSCRIBE_TRANSCRIPT_STYLE_DEFAULT)
                            {
                                rp.TranscriptStyle = styleEnum;
                            }
                            if (vocabTerms.Count > 0)
                            {
                                rp.Vocabulary = vocabArrayPtr;
                                rp.NVocabulary = vocabTerms.Count;
                            }

                            Stopwatch sw = Stopwatch.StartNew();
                            int st = TranscribeNative.transcribe_run(session, chunkPtr, ci.LengthSamples, ref rp);
                            sw.Stop();

                            SampleProcessMemory(ref peakPrivateBytes, ref peakWorkingSetBytes, ref peakPagefileBytes);
                            if (modelDev != IntPtr.Zero && isVulkan)
                            {
                                TranscribeNative.TranscribeDeviceInfo mdInfo = new TranscribeNative.TranscribeDeviceInfo();
                                TranscribeNative.transcribe_device_info_init(ref mdInfo);
                                if (TranscribeNative.transcribe_device_get_info(modelDev, ref mdInfo) == TranscribeNative.TRANSCRIBE_OK)
                                {
                                    if (mdInfo.MemoryFree < vramFreeMin) vramFreeMin = mdInfo.MemoryFree;
                                }
                            }

                            TranscribeNative.TranscribeTimings t = new TranscribeNative.TranscribeTimings();
                            TranscribeNative.transcribe_timings_init(ref t);
                            TranscribeNative.transcribe_get_timings(session, ref t);

                            bool trunc = TranscribeNative.transcribe_was_truncated(session);
                            string text = TranscribeNative.PtrToUtf8String(TranscribeNative.transcribe_full_text(session)).Trim();
                            int nWords = TranscribeNative.transcribe_n_words(session);

                            if (printWords && iter == 1 && nWords > 0)
                            {
                                for (int w = 0; w < nWords; w++)
                                {
                                    TranscribeNative.TranscribeWord wd = new TranscribeNative.TranscribeWord();
                                    TranscribeNative.transcribe_word_init(ref wd);
                                    if (TranscribeNative.transcribe_get_word(session, w, ref wd) == TranscribeNative.TRANSCRIBE_OK && wd.Text != IntPtr.Zero)
                                    {
                                        string wText = TranscribeNative.PtrToUtf8String(wd.Text);
                                        long absT0 = wd.T0Ms + (long)Math.Round(ci.StartSec * 1000.0);
                                        long absT1 = wd.T1Ms + (long)Math.Round(ci.StartSec * 1000.0);
                                        firstRunWords.Add(string.Format("{0}-{1}ms: {2}", absT0, absT1, wText));
                                    }
                                }
                            }

                            string repDetail;
                            bool repHit = CheckRepetitionGuard(text, out repDetail);

                            ChunkRunResult cr = new ChunkRunResult();
                            cr.ChunkIndex = c;
                            cr.StartSec = ci.StartSec;
                            cr.EndSec = ci.EndSec;
                            cr.Status = st;
                            cr.StatusName = TranscribeNative.StatusString(st);
                            cr.WasTruncated = trunc;
                            cr.WallMs = sw.Elapsed.TotalMilliseconds;
                            cr.MelMs = t.MelMs;
                            cr.EncodeMs = t.EncodeMs;
                            cr.DecodeMs = t.DecodeMs;
                            cr.WordCount = nWords;
                            cr.Text = text;
                            cr.RepetitionDetected = repHit;
                            cr.RepetitionDetail = repDetail;
                            runRes.Chunks.Add(cr);

                            totalMs += cr.WallMs;
                            if (st != TranscribeNative.TRANSCRIBE_OK) runRes.ErrorCount++;
                            if (trunc) runRes.AnyTruncated = true;
                            if (repHit)
                            {
                                runRes.RepetitionDetected = true;
                                runRes.RepetitionDetail = string.Format("chunk[{0}]: {1}", c, repDetail);
                            }

                            if (text.Length > 0)
                            {
                                if (joined.Length > 0) joined.Append(' ');
                                joined.Append(text);
                            }
                        }

                        runRes.Text = joined.ToString();
                        runRes.TotalWallMs = totalMs;
                        runRes.Rtf = (audioSec > 0.0) ? ((totalMs / 1000.0) / audioSec) : 0.0;

                        if (!runRes.RepetitionDetected)
                        {
                            string fullRepDetail;
                            if (CheckRepetitionGuard(runRes.Text, out fullRepDetail))
                            {
                                runRes.RepetitionDetected = true;
                                runRes.RepetitionDetail = "full: " + fullRepDetail;
                            }
                        }

                        allRuns.Add(runRes);

                        Console.WriteLine(string.Format(
                            "Run {0} ({1}): total_ms={2:F1} RTF={3:F4} ({4:F1}x RT) errors={5} truncated={6} rep_flag={7}",
                            iter, isWarmup ? "WARMUP" : "WARM", runRes.TotalWallMs, runRes.Rtf,
                            runRes.Rtf > 0 ? (1.0 / runRes.Rtf) : 0.0,
                            runRes.ErrorCount, runRes.AnyTruncated, runRes.RepetitionDetected));
                        for (int c = 0; c < runRes.Chunks.Count; c++)
                        {
                            ChunkRunResult cr = runRes.Chunks[c];
                            Console.WriteLine(string.Format(
                                "  chunk[{0}] {1:F1}-{2:F1}s: wall={3:F1}ms (mel={4:F1} enc={5:F1} dec={6:F1}) status={7}({8}) trunc={9} words={10} rep={11}",
                                cr.ChunkIndex, cr.StartSec, cr.EndSec, cr.WallMs, cr.MelMs, cr.EncodeMs, cr.DecodeMs,
                                cr.Status, cr.StatusName, cr.WasTruncated, cr.WordCount, cr.RepetitionDetected));
                        }
                        if (runRes.RepetitionDetected)
                        {
                            Console.WriteLine("  [REPETITION_GUARD] " + runRes.RepetitionDetail);
                        }
                    }
                }
                finally
                {
                    pcmPin.Free();
                    if (langPtr != IntPtr.Zero) Marshal.FreeHGlobal(langPtr);
                    if (vocabItemPtrs != null)
                    {
                        for (int v = 0; v < vocabItemPtrs.Length; v++)
                        {
                            if (vocabItemPtrs[v] != IntPtr.Zero) Marshal.FreeHGlobal(vocabItemPtrs[v]);
                        }
                    }
                    if (vocabArrayPtr != IntPtr.Zero) Marshal.FreeHGlobal(vocabArrayPtr);
                }
            }
            finally
            {
                if (session != IntPtr.Zero) TranscribeNative.transcribe_session_free(session);
                if (model != IntPtr.Zero) TranscribeNative.transcribe_model_free(model);
            }

            // Compute warm summary
            FullRunResult warmupRun = allRuns.Count > 0 ? allRuns[0] : null;
            double warmSum = 0.0;
            double warmMin = double.MaxValue;
            double warmMax = 0.0;
            int warmCount = 0;
            for (int i = 1; i < allRuns.Count; i++)
            {
                double ms = allRuns[i].TotalWallMs;
                warmSum += ms;
                if (ms < warmMin) warmMin = ms;
                if (ms > warmMax) warmMax = ms;
                warmCount++;
            }
            double warmMeanMs = warmCount > 0 ? (warmSum / warmCount) : (warmupRun != null ? warmupRun.TotalWallMs : 0.0);
            double warmRtf = (audioSec > 0.0) ? ((warmMeanMs / 1000.0) / audioSec) : 0.0;
            FullRunResult refRun = allRuns.Count > 1 ? allRuns[1] : warmupRun;

            double peakPrivMiB = peakPrivateBytes / (1024.0 * 1024.0);
            double peakWsMiB = peakWorkingSetBytes / (1024.0 * 1024.0);
            double peakPfMiB = peakPagefileBytes / (1024.0 * 1024.0);
            double vramDeltaMiB = 0.0;
            bool isVulkanFinal = actualBackend.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase);
            if (isVulkanFinal && vramFreeBeforeLoad > 0 && vramFreeMin != ulong.MaxValue && vramFreeBeforeLoad >= vramFreeMin)
            {
                vramDeltaMiB = (vramFreeBeforeLoad - vramFreeMin) / (1024.0 * 1024.0);
            }

            Console.WriteLine("=== SUMMARY ===");
            Console.WriteLine(string.Format("Model: {0} ({1}/{2})", Path.GetFileName(modelPath), arch, variant));
            Console.WriteLine(string.Format("Backend: requested={0} actual={1} threads={2}", backendStr, actualBackend, threads));
            Console.WriteLine(string.Format("Load ms: wall={0:F1} native={1:F1}", loadWallMs, nativeLoadMs));
            Console.WriteLine(string.Format("Warmup ms: {0:F1} (RTF={1:F4})", warmupRun != null ? warmupRun.TotalWallMs : 0.0, warmupRun != null ? warmupRun.Rtf : 0.0));
            Console.WriteLine(string.Format("Warm ms ({0} runs): mean={1:F1} min={2:F1} max={3:F1} RTF={4:F4} ({5:F2}x RT)",
                warmCount, warmMeanMs, warmCount > 0 ? warmMin : 0.0, warmMax, warmRtf, warmRtf > 0 ? (1.0 / warmRtf) : 0.0));
            Console.WriteLine(string.Format("Memory: peak_private={0:F1} MiB peak_ws={1:F1} MiB peak_commit={2:F1} MiB vram_delta={3:F1} MiB",
                peakPrivMiB, peakWsMiB, peakPfMiB, vramDeltaMiB));
            Console.WriteLine(string.Format("RepetitionGuard: {0} ({1})",
                refRun != null && refRun.RepetitionDetected,
                refRun != null ? (refRun.RepetitionDetail ?? "none") : "none"));
            Console.WriteLine("TRANSCRIPT_START");
            Console.WriteLine(refRun != null ? refRun.Text : "");
            Console.WriteLine("TRANSCRIPT_END");

            if (printWords && firstRunWords.Count > 0)
            {
                Console.WriteLine("WORDS_START");
                for (int w = 0; w < firstRunWords.Count; w++)
                {
                    Console.WriteLine(firstRunWords[w]);
                }
                Console.WriteLine("WORDS_END");
            }

            if (!string.IsNullOrEmpty(jsonOut))
            {
                string outDir = Path.GetDirectoryName(Path.GetFullPath(jsonOut));
                if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }
                string json = BuildJsonReport(
                    libVersion, libCommit, modelPath, arch, variant, backendStr, actualBackend,
                    threads, styleStr, vocabPath, vocabTerms.Count, wavPath, startSeconds, audioSec,
                    chunkSeconds, splitMode, loadWallMs, nativeLoadMs,
                    warmupRun != null ? warmupRun.TotalWallMs : 0.0,
                    warmMeanMs, warmCount > 0 ? warmMin : 0.0, warmMax, warmRtf,
                    peakPrivateBytes, peakWorkingSetBytes, peakPagefileBytes,
                    vramTotalBytes, vramFreeBeforeLoad, vramFreeAfterLoad,
                    vramFreeMin == ulong.MaxValue ? 0UL : vramFreeMin,
                    vramDeltaMiB, vulkanDevName,
                    supportsStreaming, supportsVocab, supportsStyle, supportsLongForm, maxTsKind, maxAudioMs,
                    allRuns, NativeWarnings);
                File.WriteAllText(jsonOut, json, Encoding.UTF8);
                Console.WriteLine("JSON written: " + jsonOut);
            }

            return 0;
        }

        private static void OnNativeLog(int level, IntPtr msgPtr, IntPtr userdata)
        {
            string msg = TranscribeNative.PtrToUtf8String(msgPtr);
            if (msg == null) return;
            string trimmed = msg.TrimEnd('\r', '\n');
            if (trimmed.Length == 0) return;

            string levelStr = "INFO";
            if (level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_WARN) levelStr = "WARN";
            else if (level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_ERROR) levelStr = "ERROR";
            else if (level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_DEBUG) levelStr = "DEBUG";
            else if (level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_CONT) levelStr = "CONT";

            lock (LogLock)
            {
                if (level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_WARN || level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_ERROR)
                {
                    NativeWarnings.Add("[" + levelStr + "] " + trimmed);
                }
                if (!QuietNative || level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_WARN || level == TranscribeNative.TRANSCRIBE_LOG_LEVEL_ERROR)
                {
                    Console.Error.WriteLine("[native:" + levelStr + "] " + trimmed);
                }
            }
        }

        private static void SampleProcessMemory(ref ulong peakPriv, ref ulong peakWs, ref ulong peakPf)
        {
            TranscribeNative.PROCESS_MEMORY_COUNTERS_EX pmc;
            uint cb = (uint)Marshal.SizeOf(typeof(TranscribeNative.PROCESS_MEMORY_COUNTERS_EX));
            if (TranscribeNative.GetProcessMemoryInfo(Process.GetCurrentProcess().Handle, out pmc, cb))
            {
                ulong priv = pmc.PrivateUsage.ToUInt64();
                ulong ws = pmc.PeakWorkingSetSize.ToUInt64();
                ulong pf = pmc.PeakPagefileUsage.ToUInt64();
                if (priv > peakPriv) peakPriv = priv;
                if (ws > peakWs) peakWs = ws;
                if (pf > peakPf) peakPf = pf;
            }
        }

        private static void ReadWav16BitMono(string path, out float[] samples, out int sampleRate)
        {
            sampleRate = 0;
            short channels = 0;
            short bitsPerSample = 0;
            byte[] rawData = null;

            using (FileStream fs = File.OpenRead(path))
            using (BinaryReader br = new BinaryReader(fs))
            {
                string riff = new string(br.ReadChars(4));
                br.ReadInt32();
                string wave = new string(br.ReadChars(4));
                if (riff != "RIFF" || wave != "WAVE")
                {
                    throw new InvalidDataException("Not a valid RIFF/WAVE file: " + path);
                }

                while (fs.Position + 8 <= fs.Length)
                {
                    string chunkId = new string(br.ReadChars(4));
                    int chunkSize = br.ReadInt32();
                    if (chunkId == "fmt ")
                    {
                        short audioFormat = br.ReadInt16();
                        channels = br.ReadInt16();
                        sampleRate = br.ReadInt32();
                        br.ReadInt32(); // byte rate
                        br.ReadInt16(); // block align
                        bitsPerSample = br.ReadInt16();
                        if (audioFormat != 1)
                        {
                            throw new InvalidDataException("Only PCM WAV (format=1) supported, got " + audioFormat);
                        }
                        if (chunkSize > 16)
                        {
                            fs.Seek(chunkSize - 16, SeekOrigin.Current);
                        }
                    }
                    else if (chunkId == "data")
                    {
                        rawData = br.ReadBytes(chunkSize);
                        break;
                    }
                    else
                    {
                        fs.Seek(chunkSize, SeekOrigin.Current);
                    }
                    if ((chunkSize & 1) == 1 && fs.Position < fs.Length)
                    {
                        fs.Seek(1, SeekOrigin.Current);
                    }
                }
            }

            if (rawData == null || channels != 1 || bitsPerSample != 16)
            {
                throw new InvalidDataException(string.Format(
                    "Expected 16-bit mono PCM WAV; got channels={0}, bits={1}, hasData={2}",
                    channels, bitsPerSample, rawData != null));
            }

            int n = rawData.Length / 2;
            samples = new float[n];
            for (int i = 0; i < n; i++)
            {
                short s = (short)(rawData[i * 2] | (rawData[i * 2 + 1] << 8));
                samples[i] = s / 32768.0f;
            }
        }

        private static List<ChunkInfo> BuildChunks(float[] pcm, int sampleRate, double maxChunkSec, string splitMode)
        {
            List<ChunkInfo> list = new List<ChunkInfo>();
            int total = pcm.Length;
            int maxSamples = (int)Math.Floor(maxChunkSec * sampleRate);
            int searchBackSamples = (int)Math.Floor(5.0 * sampleRate);
            int winSamples = (int)Math.Floor(0.1 * sampleRate); // 100 ms energy window
            int stepSamples = (int)Math.Floor(0.02 * sampleRate); // 20 ms hop
            int minChunkSamples = (int)Math.Floor(0.5 * sampleRate);

            int pos = 0;
            int idx = 0;
            while (pos < total)
            {
                int remaining = total - pos;
                int end;
                if (remaining <= maxSamples)
                {
                    end = total;
                }
                else if (splitMode == "fixed" || maxSamples <= searchBackSamples + winSamples)
                {
                    end = pos + maxSamples;
                }
                else
                {
                    // Search lowest-energy 100 ms window in [pos + maxSamples - 5s, pos + maxSamples]
                    int searchStart = pos + maxSamples - searchBackSamples;
                    int searchEnd = pos + maxSamples - winSamples;
                    double bestEnergy = double.MaxValue;
                    int bestCut = pos + maxSamples;
                    for (int w = searchStart; w <= searchEnd; w += stepSamples)
                    {
                        double e = 0.0;
                        for (int k = 0; k < winSamples; k++)
                        {
                            double v = pcm[w + k];
                            e += v * v;
                        }
                        if (e < bestEnergy)
                        {
                            bestEnergy = e;
                            bestCut = w + winSamples / 2;
                        }
                    }
                    end = bestCut;
                    if (end - pos < minChunkSamples) end = pos + maxSamples;
                }

                ChunkInfo ci = new ChunkInfo();
                ci.Index = idx++;
                ci.OffsetSamples = pos;
                ci.LengthSamples = end - pos;
                ci.StartSec = (double)pos / sampleRate;
                ci.EndSec = (double)end / sampleRate;
                list.Add(ci);
                pos = end;
            }
            return list;
        }

        // Repetition guard: detect any 3+-gram repeated >= 4 times in a row.
        private static bool CheckRepetitionGuard(string text, out string detail)
        {
            detail = null;
            if (string.IsNullOrEmpty(text)) return false;

            string[] raw = text.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> tokens = new List<string>(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                string t = raw[i].Trim(',', '.', ';', ':', '!', '?', '"', '\'', '(', ')', '[', ']').ToLowerInvariant();
                if (t.Length > 0) tokens.Add(t);
            }

            int total = tokens.Count;
            if (total < 12) return false; // min 3 * 4 = 12 words

            int maxN = total / 4;
            if (maxN > 20) maxN = 20;

            for (int n = 3; n <= maxN; n++)
            {
                int limit = total - 4 * n;
                for (int i = 0; i <= limit; i++)
                {
                    int reps = 1;
                    while (i + (reps + 1) * n <= total)
                    {
                        bool same = true;
                        for (int k = 0; k < n; k++)
                        {
                            if (!string.Equals(tokens[i + k], tokens[i + reps * n + k], StringComparison.Ordinal))
                            {
                                same = false;
                                break;
                            }
                        }
                        if (!same) break;
                        reps++;
                    }
                    if (reps >= 4)
                    {
                        StringBuilder phrase = new StringBuilder();
                        for (int k = 0; k < n; k++)
                        {
                            if (k > 0) phrase.Append(' ');
                            phrase.Append(tokens[i + k]);
                        }
                        detail = string.Format("{0}-gram repeated {1}x at word {2}: \"{3}\"",
                            n, reps, i, phrase.ToString());
                        return true;
                    }
                }
            }
            return false;
        }

        private static string JsonEscape(string s)
        {
            if (s == null) return "null";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\b') sb.Append("\\b");
                else if (c == '\f') sb.Append("\\f");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                else sb.Append(c);
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string FmtD(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "0";
            return v.ToString("0.####", CultureInfo.InvariantCulture);
        }

        private static string BuildJsonReport(
            string libVersion, string libCommit, string modelPath, string arch, string variant,
            string backendReq, string actualBackend, int threads, string style, string vocabPath,
            int vocabCount, string wavPath, double startSec, double audioSec, double chunkSec,
            string splitMode, double loadWallMs, float nativeLoadMs, double warmupMs,
            double warmMeanMs, double warmMinMs, double warmMaxMs, double warmRtf,
            ulong peakPriv, ulong peakWs, ulong peakPf,
            ulong vramTotal, ulong vramFreeBefore, ulong vramFreeAfterLoad, ulong vramFreeMin,
            double vramDeltaMiB, string vulkanDevName,
            bool supportsStreaming, bool supportsVocab, bool supportsStyle, bool supportsLongForm,
            int maxTsKind, long maxAudioMs,
            List<FullRunResult> runs, List<string> warnings)
        {
            FullRunResult refRun = runs.Count > 1 ? runs[1] : (runs.Count > 0 ? runs[0] : null);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"libraryVersion\": " + JsonEscape(libVersion) + ",");
            sb.AppendLine("  \"libraryCommit\": " + JsonEscape(libCommit) + ",");
            sb.AppendLine("  \"modelFile\": " + JsonEscape(Path.GetFileName(modelPath)) + ",");
            sb.AppendLine("  \"modelPath\": " + JsonEscape(modelPath) + ",");
            sb.AppendLine("  \"arch\": " + JsonEscape(arch) + ",");
            sb.AppendLine("  \"variant\": " + JsonEscape(variant) + ",");
            sb.AppendLine("  \"backendRequested\": " + JsonEscape(backendReq) + ",");
            sb.AppendLine("  \"backendActual\": " + JsonEscape(actualBackend) + ",");
            sb.AppendLine("  \"threads\": " + threads + ",");
            sb.AppendLine("  \"style\": " + JsonEscape(style) + ",");
            sb.AppendLine("  \"vocabPath\": " + JsonEscape(vocabPath) + ",");
            sb.AppendLine("  \"vocabCount\": " + vocabCount + ",");
            sb.AppendLine("  \"wavPath\": " + JsonEscape(wavPath) + ",");
            sb.AppendLine("  \"startSec\": " + FmtD(startSec) + ",");
            sb.AppendLine("  \"audioSec\": " + FmtD(audioSec) + ",");
            sb.AppendLine("  \"chunkSeconds\": " + FmtD(chunkSec) + ",");
            sb.AppendLine("  \"splitMode\": " + JsonEscape(splitMode) + ",");
            sb.AppendLine("  \"capabilities\": {");
            sb.AppendLine("    \"supportsStreaming\": " + (supportsStreaming ? "true" : "false") + ",");
            sb.AppendLine("    \"supportsVocabulary\": " + (supportsVocab ? "true" : "false") + ",");
            sb.AppendLine("    \"supportsTranscriptStyle\": " + (supportsStyle ? "true" : "false") + ",");
            sb.AppendLine("    \"supportsLongForm\": " + (supportsLongForm ? "true" : "false") + ",");
            sb.AppendLine("    \"maxTimestampKind\": " + maxTsKind + ",");
            sb.AppendLine("    \"maxAudioMs\": " + maxAudioMs);
            sb.AppendLine("  },");
            sb.AppendLine("  \"loadWallMs\": " + FmtD(loadWallMs) + ",");
            sb.AppendLine("  \"loadNativeMs\": " + FmtD(nativeLoadMs) + ",");
            sb.AppendLine("  \"warmupMs\": " + FmtD(warmupMs) + ",");
            sb.AppendLine("  \"warmMeanMs\": " + FmtD(warmMeanMs) + ",");
            sb.AppendLine("  \"warmMinMs\": " + FmtD(warmMinMs) + ",");
            sb.AppendLine("  \"warmMaxMs\": " + FmtD(warmMaxMs) + ",");
            sb.AppendLine("  \"warmRtf\": " + FmtD(warmRtf) + ",");
            sb.AppendLine("  \"peakPrivateBytes\": " + peakPriv + ",");
            sb.AppendLine("  \"peakPrivateMiB\": " + FmtD(peakPriv / (1024.0 * 1024.0)) + ",");
            sb.AppendLine("  \"peakWorkingSetBytes\": " + peakWs + ",");
            sb.AppendLine("  \"peakWorkingSetMiB\": " + FmtD(peakWs / (1024.0 * 1024.0)) + ",");
            sb.AppendLine("  \"peakPagefileBytes\": " + peakPf + ",");
            sb.AppendLine("  \"vramDevice\": " + JsonEscape(vulkanDevName) + ",");
            sb.AppendLine("  \"vramTotalMiB\": " + FmtD(vramTotal / (1024.0 * 1024.0)) + ",");
            sb.AppendLine("  \"vramFreeBeforeMiB\": " + FmtD(vramFreeBefore / (1024.0 * 1024.0)) + ",");
            sb.AppendLine("  \"vramFreeAfterLoadMiB\": " + FmtD(vramFreeAfterLoad / (1024.0 * 1024.0)) + ",");
            sb.AppendLine("  \"vramFreeMinMiB\": " + FmtD(vramFreeMin / (1024.0 * 1024.0)) + ",");
            sb.AppendLine("  \"vramDeltaMiB\": " + FmtD(vramDeltaMiB) + ",");
            sb.AppendLine("  \"repetitionDetected\": " + ((refRun != null && refRun.RepetitionDetected) ? "true" : "false") + ",");
            sb.AppendLine("  \"repetitionDetail\": " + JsonEscape(refRun != null ? refRun.RepetitionDetail : null) + ",");
            sb.AppendLine("  \"anyTruncated\": " + ((refRun != null && refRun.AnyTruncated) ? "true" : "false") + ",");
            sb.AppendLine("  \"errorCount\": " + (refRun != null ? refRun.ErrorCount : 0) + ",");
            sb.AppendLine("  \"transcript\": " + JsonEscape(refRun != null ? refRun.Text : "") + ",");
            sb.AppendLine("  \"nativeWarnings\": [");
            for (int i = 0; i < warnings.Count; i++)
            {
                sb.Append("    " + JsonEscape(warnings[i]));
                if (i + 1 < warnings.Count) sb.Append(',');
                sb.AppendLine();
            }
            sb.AppendLine("  ],");
            sb.AppendLine("  \"runs\": [");
            for (int r = 0; r < runs.Count; r++)
            {
                FullRunResult fr = runs[r];
                sb.AppendLine("    {");
                sb.AppendLine("      \"runIndex\": " + fr.RunIndex + ",");
                sb.AppendLine("      \"isWarmup\": " + (fr.IsWarmup ? "true" : "false") + ",");
                sb.AppendLine("      \"totalWallMs\": " + FmtD(fr.TotalWallMs) + ",");
                sb.AppendLine("      \"rtf\": " + FmtD(fr.Rtf) + ",");
                sb.AppendLine("      \"errorCount\": " + fr.ErrorCount + ",");
                sb.AppendLine("      \"anyTruncated\": " + (fr.AnyTruncated ? "true" : "false") + ",");
                sb.AppendLine("      \"repetitionDetected\": " + (fr.RepetitionDetected ? "true" : "false") + ",");
                sb.AppendLine("      \"chunks\": [");
                for (int c = 0; c < fr.Chunks.Count; c++)
                {
                    ChunkRunResult cr = fr.Chunks[c];
                    sb.Append("        { \"index\": " + cr.ChunkIndex);
                    sb.Append(", \"startSec\": " + FmtD(cr.StartSec));
                    sb.Append(", \"endSec\": " + FmtD(cr.EndSec));
                    sb.Append(", \"wallMs\": " + FmtD(cr.WallMs));
                    sb.Append(", \"melMs\": " + FmtD(cr.MelMs));
                    sb.Append(", \"encodeMs\": " + FmtD(cr.EncodeMs));
                    sb.Append(", \"decodeMs\": " + FmtD(cr.DecodeMs));
                    sb.Append(", \"status\": " + cr.Status);
                    sb.Append(", \"statusName\": " + JsonEscape(cr.StatusName));
                    sb.Append(", \"wasTruncated\": " + (cr.WasTruncated ? "true" : "false"));
                    sb.Append(", \"wordCount\": " + cr.WordCount);
                    sb.Append(", \"rep\": " + (cr.RepetitionDetected ? "true" : "false"));
                    sb.Append(" }");
                    if (c + 1 < fr.Chunks.Count) sb.Append(',');
                    sb.AppendLine();
                }
                sb.AppendLine("      ]");
                sb.Append("    }");
                if (r + 1 < runs.Count) sb.Append(',');
                sb.AppendLine();
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage: TranscribeBench.exe --model <gguf> --backend cpu|vulkan --threads N --wav <16k mono wav>");
            Console.WriteLine("  [--style verbatim|clean|default] [--vocab <file>] [--chunk-seconds 30] [--runs 3]");
            Console.WriteLine("  [--language <code|auto>] [--timestamps auto|none|word] [--start-seconds 0] [--slice-seconds 0]");
            Console.WriteLine("  [--split-mode energy|fixed] [--runtime-dir <dir>] [--no-mmap] [--json-out <path>] [--quiet-native] [--print-words]");
        }
    }
}
