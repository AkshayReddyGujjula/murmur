using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TranscribeBench
{
    internal static class TranscribeNative
    {
        private const string DllName = "transcribe.dll";

        // Status codes (transcribe_status)
        public const int TRANSCRIBE_OK = 0;
        public const int TRANSCRIBE_ERR_INVALID_ARG = 1;
        public const int TRANSCRIBE_ERR_NOT_IMPLEMENTED = 2;
        public const int TRANSCRIBE_ERR_FILE_NOT_FOUND = 3;
        public const int TRANSCRIBE_ERR_GGUF = 4;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_ARCH = 5;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_VARIANT = 6;
        public const int TRANSCRIBE_ERR_OOM = 7;
        public const int TRANSCRIBE_ERR_BACKEND = 8;
        public const int TRANSCRIBE_ERR_SAMPLE_RATE = 9;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_LANGUAGE = 10;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_TASK = 11;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_TIMESTAMPS = 12;
        public const int TRANSCRIBE_ERR_ABORTED = 13;
        public const int TRANSCRIBE_ERR_BAD_STRUCT_SIZE = 14;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_PNC = 15;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_ITN = 16;
        public const int TRANSCRIBE_ERR_INPUT_TOO_LONG = 17;
        public const int TRANSCRIBE_ERR_OUTPUT_TRUNCATED = 18;
        public const int TRANSCRIBE_ERR_OUTPUT_REPETITION = 19;
        public const int TRANSCRIBE_ERR_UNSUPPORTED_ROLE = 20;
        public const int TRANSCRIBE_ERR_INPUT_TOO_SHORT = 21;

        // ABI struct ids (transcribe_abi_struct)
        public const int TRANSCRIBE_ABI_MODEL_LOAD_PARAMS = 0;
        public const int TRANSCRIBE_ABI_SESSION_PARAMS = 1;
        public const int TRANSCRIBE_ABI_RUN_PARAMS = 2;
        public const int TRANSCRIBE_ABI_STREAM_PARAMS = 3;
        public const int TRANSCRIBE_ABI_CAPABILITIES = 4;
        public const int TRANSCRIBE_ABI_TIMINGS = 5;
        public const int TRANSCRIBE_ABI_SEGMENT = 6;
        public const int TRANSCRIBE_ABI_WORD = 7;
        public const int TRANSCRIBE_ABI_TOKEN = 8;
        public const int TRANSCRIBE_ABI_SESSION_LIMITS = 11;
        public const int TRANSCRIBE_ABI_DEVICE_INFO = 13;
        public const int TRANSCRIBE_ABI_BACKEND_INIT_PARAMS = 15;

        // Backend requests (transcribe_backend_request)
        public const int TRANSCRIBE_BACKEND_AUTO = 0;
        public const int TRANSCRIBE_BACKEND_CPU = 1;
        public const int TRANSCRIBE_BACKEND_METAL = 2;
        public const int TRANSCRIBE_BACKEND_VULKAN = 3;
        public const int TRANSCRIBE_BACKEND_CPU_ACCEL = 4;
        public const int TRANSCRIBE_BACKEND_CUDA = 5;
        public const int TRANSCRIBE_BACKEND_ROCM = 6;

        // Allowed backend masks
        public const uint TRANSCRIBE_BACKEND_MASK_CPU = 0x00000001u;
        public const uint TRANSCRIBE_BACKEND_MASK_VULKAN = 0x00000004u;
        public const uint TRANSCRIBE_BACKEND_MASK_ALL = 0xFFFFFFFFu;

        // Task
        public const int TRANSCRIBE_TASK_TRANSCRIBE = 0;

        // Timestamps
        public const int TRANSCRIBE_TIMESTAMPS_NONE = 0;
        public const int TRANSCRIBE_TIMESTAMPS_AUTO = 1;
        public const int TRANSCRIBE_TIMESTAMPS_SEGMENT = 2;
        public const int TRANSCRIBE_TIMESTAMPS_WORD = 3;
        public const int TRANSCRIBE_TIMESTAMPS_TOKEN = 4;

        // Transcript style
        public const int TRANSCRIBE_TRANSCRIPT_STYLE_DEFAULT = 0;
        public const int TRANSCRIBE_TRANSCRIPT_STYLE_VERBATIM = 1;
        public const int TRANSCRIBE_TRANSCRIPT_STYLE_CLEAN = 2;

        // Features
        public const int TRANSCRIBE_FEATURE_LONG_FORM = 2;
        public const int TRANSCRIBE_FEATURE_CANCELLATION = 3;
        public const int TRANSCRIBE_FEATURE_PNC = 4;
        public const int TRANSCRIBE_FEATURE_ITN = 5;
        public const int TRANSCRIBE_FEATURE_VOCABULARY = 7;
        public const int TRANSCRIBE_FEATURE_CONTEXT_PROMPT = 8;
        public const int TRANSCRIBE_FEATURE_TRANSCRIPT_STYLE = 11;

        // Log levels
        public const int TRANSCRIBE_LOG_LEVEL_NONE = 0;
        public const int TRANSCRIBE_LOG_LEVEL_INFO = 1;
        public const int TRANSCRIBE_LOG_LEVEL_WARN = 2;
        public const int TRANSCRIBE_LOG_LEVEL_ERROR = 3;
        public const int TRANSCRIBE_LOG_LEVEL_DEBUG = 4;
        public const int TRANSCRIBE_LOG_LEVEL_CONT = 5;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void TranscribeLogCallback(int level, IntPtr msg, IntPtr userdata);

        // NOTE: C99 bool is 1 byte (byte), NOT C# default 4-byte Win32 BOOL.
        // Using byte guarantees exact ABI layout and keeps structs blittable.

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeBackendInitParams
        {
            public ulong StructSize;
            public IntPtr ArtifactDir;
            public uint AllowedBackends;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeDeviceInfo
        {
            public ulong StructSize;
            public IntPtr Name;
            public IntPtr Description;
            public IntPtr Kind;
            public IntPtr DeviceId;
            public ulong MemoryTotal;
            public ulong MemoryFree;
            public int DeviceType;
            public IntPtr DeviceUuid;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeModelLoadParams
        {
            public ulong StructSize;
            public int Backend;
            public IntPtr Device;
            public byte NoMmap;
            public byte MetadataOnly;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeSessionParams
        {
            public ulong StructSize;
            public int NThreads;
            public int KvType;
            public int NCtx;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeRunParams
        {
            public ulong StructSize;
            public int Task;
            public int Timestamps;
            public int Pnc;
            public int Itn;
            public int Diarize;
            public IntPtr Language;
            public IntPtr TargetLanguage;
            public byte KeepSpecialTags;
            public IntPtr Family;
            public int SpecKDrafts;
            public IntPtr Vocabulary;
            public int NVocabulary;
            public IntPtr Prompt;
            public IntPtr Prefix;
            public int TranscriptStyle;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeCapabilities
        {
            public ulong StructSize;
            public int NativeSampleRate;
            public int NLanguages;
            public IntPtr Languages;
            public int MaxTimestampKind;
            public byte SupportsLanguageDetect;
            public byte SupportsTranslate;
            public byte SupportsStreaming;
            public byte SupportsSpecDecode;
            public long MaxAudioMs;
            public int NTranslateTargetLanguages;
            public IntPtr TranslateTargetLanguages;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeTimings
        {
            public ulong StructSize;
            public float LoadMs;
            public float MelMs;
            public float EncodeMs;
            public float DecodeMs;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeWord
        {
            public ulong StructSize;
            public long T0Ms;
            public long T1Ms;
            public int SegIndex;
            public int FirstToken;
            public int NTokens;
            public IntPtr Text;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TranscribeSessionLimits
        {
            public ulong StructSize;
            public int EffectiveNCtx;
            public long EffectiveMaxAudioMs;
            public long MaxKvBytes;
        }

        // Win32 helpers for DLL directory and process memory
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetDllDirectory(string lpPathName);

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_MEMORY_COUNTERS_EX
        {
            public uint cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
            public UIntPtr PrivateUsage;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        public static extern bool GetProcessMemoryInfo(
            IntPtr hProcess,
            out PROCESS_MEMORY_COUNTERS_EX counters,
            uint cb);

        // transcribe.dll exports
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_version();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_version_commit();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_status_string(int status);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern UIntPtr transcribe_abi_struct_size(int which);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern UIntPtr transcribe_abi_struct_align(int which);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_log_set(TranscribeLogCallback cb, IntPtr userdata);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_backend_init_params_init(ref TranscribeBackendInitParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_init_backends_ex(ref TranscribeBackendInitParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_init_backends(IntPtr artifactDir);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_device_count();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_device_get(int index);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_device_info_init(ref TranscribeDeviceInfo p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_device_get_info(IntPtr device, ref TranscribeDeviceInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool transcribe_backend_available(int kind);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_model_device(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_model_load_params_init(ref TranscribeModelLoadParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_session_params_init(ref TranscribeSessionParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_run_params_init(ref TranscribeRunParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_capabilities_init(ref TranscribeCapabilities p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_timings_init(ref TranscribeTimings p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_word_init(ref TranscribeWord p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_session_limits_init(ref TranscribeSessionLimits p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_model_load_file(
            IntPtr pathUtf8,
            ref TranscribeModelLoadParams loadParams,
            out IntPtr outModel);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_model_free(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_model_get_capabilities(
            IntPtr model,
            ref TranscribeCapabilities outCaps);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool transcribe_model_supports(IntPtr model, int feature);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_model_arch_string(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_model_variant_string(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_model_backend(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_session_init(
            IntPtr model,
            ref TranscribeSessionParams sessionParams,
            out IntPtr outSession);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void transcribe_session_free(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_session_get_limits(
            IntPtr session,
            ref TranscribeSessionLimits outLimits);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_run(
            IntPtr session,
            IntPtr pcmFloat32,
            int nSamples,
            ref TranscribeRunParams runParams);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool transcribe_was_truncated(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_get_timings(IntPtr session, ref TranscribeTimings outTimings);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_full_text(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr transcribe_raw_text(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_returned_timestamp_kind(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_n_segments(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_n_words(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_n_tokens(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int transcribe_get_word(IntPtr session, int index, ref TranscribeWord outWord);

        // UTF-8 marshaling helpers for .NET Framework 4.8 (no Marshal.PtrToStringUTF8)
        public static IntPtr StringToUtf8Ptr(string s)
        {
            if (s == null) return IntPtr.Zero;
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            if (bytes.Length > 0)
            {
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
            }
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }

        public static string PtrToUtf8String(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return string.Empty;
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0)
            {
                len++;
            }
            if (len == 0) return string.Empty;
            byte[] bytes = new byte[len];
            Marshal.Copy(ptr, bytes, 0, len);
            return Encoding.UTF8.GetString(bytes);
        }

        public static string StatusString(int status)
        {
            return PtrToUtf8String(transcribe_status_string(status));
        }

        public static void VerifyAbiSizes()
        {
            CheckSize("transcribe_backend_init_params", TRANSCRIBE_ABI_BACKEND_INIT_PARAMS, typeof(TranscribeBackendInitParams));
            CheckSize("transcribe_device_info", TRANSCRIBE_ABI_DEVICE_INFO, typeof(TranscribeDeviceInfo));
            CheckSize("transcribe_model_load_params", TRANSCRIBE_ABI_MODEL_LOAD_PARAMS, typeof(TranscribeModelLoadParams));
            CheckSize("transcribe_session_params", TRANSCRIBE_ABI_SESSION_PARAMS, typeof(TranscribeSessionParams));
            CheckSize("transcribe_run_params", TRANSCRIBE_ABI_RUN_PARAMS, typeof(TranscribeRunParams));
            CheckSize("transcribe_capabilities", TRANSCRIBE_ABI_CAPABILITIES, typeof(TranscribeCapabilities));
            CheckSize("transcribe_timings", TRANSCRIBE_ABI_TIMINGS, typeof(TranscribeTimings));
            CheckSize("transcribe_word", TRANSCRIBE_ABI_WORD, typeof(TranscribeWord));
            CheckSize("transcribe_session_limits", TRANSCRIBE_ABI_SESSION_LIMITS, typeof(TranscribeSessionLimits));
        }

        private static void CheckSize(string name, int abiId, Type managedType)
        {
            ulong nativeSize = transcribe_abi_struct_size(abiId).ToUInt64();
            ulong managedSize = (ulong)Marshal.SizeOf(managedType);
            if (nativeSize == 0)
            {
                throw new InvalidOperationException(string.Format(
                    "Native ABI returned size 0 for {0} (id={1}).", name, abiId));
            }
            if (nativeSize != managedSize)
            {
                throw new InvalidOperationException(string.Format(
                    "ABI struct size mismatch for {0}: managed={1} bytes, native={2} bytes.",
                    name, managedSize, nativeSize));
            }
        }
    }
}
