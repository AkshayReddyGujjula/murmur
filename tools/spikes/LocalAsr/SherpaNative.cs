// Throwaway Phase 0 spike. Minimal P/Invoke surface for the sherpa-onnx C API.
// Field order is copied from sherpa-onnx v2.0.4 include/sherpa-onnx/c-api/c-api.h.
// Any sherpa-onnx upgrade MUST re-check every struct below: a single added field
// shifts all later offsets and the native side then reads garbage (no error).
// All strings are IntPtr to NUL-terminated UTF-8 owned by Utf8Strings; a NULL
// pointer means "use the native default" (the C API wraps them in SHERPA_ONNX_OR).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.Spikes.LocalAsr
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct FeatureConfig { public int SampleRate; public int FeatureDim; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineTransducerModelConfig { public IntPtr Encoder; public IntPtr Decoder; public IntPtr Joiner; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OneModel { public IntPtr Model; } // paraformer, nemo_ctc, tdnn, dolphin, zipformer_ctc, wenet_ctc, omnilingual, medasr, fire_red_asr_ctc, w2v_bert_ctc, kaldi(model_dir)

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineWhisperModelConfig
    {
        public IntPtr Encoder; public IntPtr Decoder; public IntPtr Language; public IntPtr Task;
        public int TailPaddings; public int EnableTokenTimestamps; public int EnableSegmentTimestamps;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineSenseVoiceModelConfig { public IntPtr Model; public IntPtr Language; public int UseItn; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineMoonshineModelConfig
    {
        public IntPtr Preprocessor; public IntPtr Encoder; public IntPtr UncachedDecoder; public IntPtr CachedDecoder; public IntPtr MergedDecoder;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineFireRedAsrModelConfig { public IntPtr Encoder; public IntPtr Decoder; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineCanaryModelConfig { public IntPtr Encoder; public IntPtr Decoder; public IntPtr SrcLang; public IntPtr TgtLang; public int UsePnc; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineFunAsrNanoModelConfig
    {
        public IntPtr EncoderAdaptor; public IntPtr Llm; public IntPtr Embedding; public IntPtr Tokenizer;
        public IntPtr SystemPrompt; public IntPtr UserPrompt; public int MaxNewTokens; public float Temperature;
        public float TopP; public int Seed; public IntPtr Language; public int Itn; public IntPtr Hotwords;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineQwen3AsrModelConfig
    {
        public IntPtr ConvFrontend; public IntPtr Encoder; public IntPtr Decoder; public IntPtr Tokenizer;
        public int MaxTotalLen; public int MaxNewTokens; public float Temperature; public float TopP; public int Seed; public IntPtr Hotwords;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineCohereTranscribeModelConfig { public IntPtr Encoder; public IntPtr Decoder; public IntPtr Language; public int UsePunct; public int UseItn; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineModelConfig
    {
        public OfflineTransducerModelConfig Transducer;
        public OneModel Paraformer;
        public OneModel NemoCtc;
        public OfflineWhisperModelConfig Whisper;
        public OneModel Tdnn;
        public IntPtr Tokens;
        public int NumThreads;
        public int Debug;
        public IntPtr Provider;
        public IntPtr ModelType;
        public IntPtr ModelingUnit;
        public IntPtr BpeVocab;
        public IntPtr TeleSpeechCtc;
        public OfflineSenseVoiceModelConfig SenseVoice;
        public OfflineMoonshineModelConfig Moonshine;
        public OfflineFireRedAsrModelConfig FireRedAsr;
        public OneModel Dolphin;
        public OneModel ZipformerCtc;
        public OfflineCanaryModelConfig Canary;
        public OneModel WenetCtc;
        public OneModel Omnilingual;
        public OneModel MedAsr;
        public OfflineFunAsrNanoModelConfig FunAsrNano;
        public OneModel FireRedAsrCtc;
        public OfflineQwen3AsrModelConfig Qwen3Asr;
        public OfflineCohereTranscribeModelConfig CohereTranscribe;
        public OneModel W2vBertCtc;
        public OneModel Kaldi;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineLmConfig { public IntPtr Model; public float Scale; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HomophoneReplacerConfig { public IntPtr DictDir; public IntPtr Lexicon; public IntPtr RuleFsts; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineCtcFstDecoderConfig { public IntPtr Graph; public int MaxActive; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OfflineRecognizerConfig
    {
        public FeatureConfig FeatConfig;
        public OfflineModelConfig ModelConfig;
        public OfflineLmConfig LmConfig;
        public IntPtr DecodingMethod;
        public int MaxActivePaths;
        public IntPtr HotwordsFile;
        public float HotwordsScore;
        public IntPtr RuleFsts;
        public IntPtr RuleFars;
        public float BlankPenalty;
        public HomophoneReplacerConfig Hr;
        public OfflineCtcFstDecoderConfig CtcFstDecoderConfig;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SileroVadModelConfig
    {
        public IntPtr Model; public float Threshold; public float MinSilenceDuration; public float MinSpeechDuration;
        public int WindowSize; public float MaxSpeechDuration;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct VadModelConfig
    {
        public SileroVadModelConfig SileroVad;
        public int SampleRate;
        public int NumThreads;
        public IntPtr Provider;
        public int Debug;
        public SileroVadModelConfig TenVad; // SherpaOnnxTenVadModelConfig has the identical layout
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpeechSegment { public long Start; public IntPtr Samples; public int N; }

    internal static class SherpaNative
    {
        private const string Dll = "sherpa-onnx-c-api.dll";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        // Load onnxruntime first, then the C API, from an explicit folder so DllImport
        // binds to these exact modules regardless of PATH or the current directory.
        public static void Preload(string runtimeDir)
        {
            foreach (string name in new[] { "onnxruntime.dll", "sherpa-onnx-c-api.dll" })
            {
                string path = System.IO.Path.Combine(runtimeDir, name);
                if (LoadLibraryW(path) == IntPtr.Zero)
                    throw new InvalidOperationException("LoadLibrary failed for " + path + " (Win32 error " + Marshal.GetLastWin32Error() + ")");
            }
        }

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxGetVersionStr();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxGetGitSha1();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxCreateOfflineRecognizer(ref OfflineRecognizerConfig config);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxDestroyOfflineRecognizer(IntPtr recognizer);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxCreateOfflineStream(IntPtr recognizer);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxDestroyOfflineStream(IntPtr stream);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxAcceptWaveformOffline(IntPtr stream, int sampleRate, float[] samples, int n);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxDecodeOfflineStream(IntPtr recognizer, IntPtr stream);
        // Returns SherpaOnnxOfflineRecognizerResult*; its first field is `const char *text`.
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxGetOfflineStreamResult(IntPtr stream);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxDestroyOfflineRecognizerResult(IntPtr result);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxCreateVoiceActivityDetector(ref VadModelConfig config, float bufferSizeInSeconds);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxDestroyVoiceActivityDetector(IntPtr vad);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxVoiceActivityDetectorAcceptWaveform(IntPtr vad, float[] samples, int n);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int SherpaOnnxVoiceActivityDetectorEmpty(IntPtr vad);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxVoiceActivityDetectorPop(IntPtr vad);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SherpaOnnxVoiceActivityDetectorFront(IntPtr vad);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxDestroySpeechSegment(IntPtr segment);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxVoiceActivityDetectorFlush(IntPtr vad);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void SherpaOnnxVoiceActivityDetectorReset(IntPtr vad);

        public static string FromUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            int len = 0;
            while (Marshal.ReadByte(p, len) != 0) len++;
            byte[] bytes = new byte[len];
            Marshal.Copy(p, bytes, 0, len);
            return Encoding.UTF8.GetString(bytes);
        }
    }

    // Owns native UTF-8 copies of config strings for as long as the native object may read them.
    internal sealed class Utf8Strings : IDisposable
    {
        private readonly List<IntPtr> owned = new List<IntPtr>();

        public IntPtr Get(string value)
        {
            if (value == null) return IntPtr.Zero;
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            IntPtr p = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            Marshal.WriteByte(p, bytes.Length, 0);
            owned.Add(p);
            return p;
        }

        public void Dispose()
        {
            foreach (IntPtr p in owned) Marshal.FreeHGlobal(p);
            owned.Clear();
        }
    }
}
