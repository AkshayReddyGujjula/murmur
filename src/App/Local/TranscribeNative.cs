using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Murmur.App.Local
{
    // P/Invoke binding for transcribe.cpp v0.6.0 (transcribe.h, header_hash bbf5386cbd965136).
    // C99 bool fields are byte; bool returns use I1; strings are manual UTF-8 (see docs/TRANSCRIBE-CPP-SPIKE.md).
    internal static class TranscribeNative
    {
        internal const string DllName = "transcribe.dll";
        internal const string PinnedVersion = "0.6.0";
        internal const string PinnedHeaderHash = "bbf5386cbd965136";

        // Status codes (transcribe_status)
        internal const int TRANSCRIBE_OK = 0;
        internal const int TRANSCRIBE_ERR_INVALID_ARG = 1;
        internal const int TRANSCRIBE_ERR_NOT_IMPLEMENTED = 2;
        internal const int TRANSCRIBE_ERR_FILE_NOT_FOUND = 3;
        internal const int TRANSCRIBE_ERR_GGUF = 4;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_ARCH = 5;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_VARIANT = 6;
        internal const int TRANSCRIBE_ERR_OOM = 7;
        internal const int TRANSCRIBE_ERR_BACKEND = 8;
        internal const int TRANSCRIBE_ERR_SAMPLE_RATE = 9;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_LANGUAGE = 10;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_TASK = 11;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_TIMESTAMPS = 12;
        internal const int TRANSCRIBE_ERR_ABORTED = 13;
        internal const int TRANSCRIBE_ERR_BAD_STRUCT_SIZE = 14;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_PNC = 15;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_ITN = 16;
        internal const int TRANSCRIBE_ERR_INPUT_TOO_LONG = 17;
        internal const int TRANSCRIBE_ERR_OUTPUT_TRUNCATED = 18;
        internal const int TRANSCRIBE_ERR_OUTPUT_REPETITION = 19;
        internal const int TRANSCRIBE_ERR_UNSUPPORTED_ROLE = 20;
        internal const int TRANSCRIBE_ERR_INPUT_TOO_SHORT = 21;

        // ABI struct ids (transcribe_abi_struct)
        internal const int TRANSCRIBE_ABI_MODEL_LOAD_PARAMS = 0;
        internal const int TRANSCRIBE_ABI_SESSION_PARAMS = 1;
        internal const int TRANSCRIBE_ABI_RUN_PARAMS = 2;
        internal const int TRANSCRIBE_ABI_STREAM_PARAMS = 3;
        internal const int TRANSCRIBE_ABI_CAPABILITIES = 4;
        internal const int TRANSCRIBE_ABI_TIMINGS = 5;
        internal const int TRANSCRIBE_ABI_SEGMENT = 6;
        internal const int TRANSCRIBE_ABI_WORD = 7;
        internal const int TRANSCRIBE_ABI_TOKEN = 8;
        internal const int TRANSCRIBE_ABI_STREAM_UPDATE = 9;
        internal const int TRANSCRIBE_ABI_STREAM_TEXT = 10;
        internal const int TRANSCRIBE_ABI_SESSION_LIMITS = 11;
        internal const int TRANSCRIBE_ABI_EXT = 12;
        internal const int TRANSCRIBE_ABI_DEVICE_INFO = 13;
        internal const int TRANSCRIBE_ABI_BACKEND_INIT_PARAMS = 15;
        // include/transcribe/vad.h
        internal const int TRANSCRIBE_ABI_VAD_INFO = 24;
        internal const int TRANSCRIBE_ABI_VAD_SESSION_PARAMS = 25;
        internal const int TRANSCRIBE_ABI_VAD_PARAMS = 26;
        internal const int TRANSCRIBE_ABI_VAD_RESULT = 27;
        internal const int TRANSCRIBE_ABI_VAD_SEGMENT = 28;

        // Extension slots / kinds (docs/extension-kinds.md). 'PKST'/'PKBS'/'MSST' little-endian.
        internal const int TRANSCRIBE_EXT_SLOT_STREAM = 1;
        internal const uint TRANSCRIBE_EXT_KIND_PARAKEET_STREAM = 0x54534B50u;          // PKST
        internal const uint TRANSCRIBE_EXT_KIND_PARAKEET_BUFFERED_STREAM = 0x53424B50u; // PKBS
        internal const uint TRANSCRIBE_EXT_KIND_MOONSHINE_STREAMING_STREAM = 0x5453534Du; // MSST

        internal const int TRANSCRIBE_DEVICE_TYPE_GPU = 1;
        internal const int TRANSCRIBE_DEVICE_TYPE_IGPU = 2;
        internal const int TRANSCRIBE_STREAM_COMMIT_AUTO = 0;

        // Backend requests (transcribe_backend_request)
        internal const int TRANSCRIBE_BACKEND_AUTO = 0;
        internal const int TRANSCRIBE_BACKEND_CPU = 1;
        internal const int TRANSCRIBE_BACKEND_METAL = 2;
        internal const int TRANSCRIBE_BACKEND_VULKAN = 3;
        internal const int TRANSCRIBE_BACKEND_CPU_ACCEL = 4;
        internal const int TRANSCRIBE_BACKEND_CUDA = 5;
        internal const int TRANSCRIBE_BACKEND_ROCM = 6;

        // Allowed backend masks
        internal const uint TRANSCRIBE_BACKEND_MASK_CPU = 0x00000001u;
        internal const uint TRANSCRIBE_BACKEND_MASK_VULKAN = 0x00000004u;
        internal const uint TRANSCRIBE_BACKEND_MASK_ALL = 0xFFFFFFFFu;

        // Task
        internal const int TRANSCRIBE_TASK_TRANSCRIBE = 0;

        // Timestamps
        internal const int TRANSCRIBE_TIMESTAMPS_NONE = 0;
        internal const int TRANSCRIBE_TIMESTAMPS_AUTO = 1;
        internal const int TRANSCRIBE_TIMESTAMPS_SEGMENT = 2;
        internal const int TRANSCRIBE_TIMESTAMPS_WORD = 3;
        internal const int TRANSCRIBE_TIMESTAMPS_TOKEN = 4;

        // Transcript style
        internal const int TRANSCRIBE_TRANSCRIPT_STYLE_DEFAULT = 0;
        internal const int TRANSCRIBE_TRANSCRIPT_STYLE_VERBATIM = 1;
        internal const int TRANSCRIBE_TRANSCRIPT_STYLE_CLEAN = 2;

        // Features
        internal const int TRANSCRIBE_FEATURE_LONG_FORM = 2;
        internal const int TRANSCRIBE_FEATURE_CANCELLATION = 3;
        internal const int TRANSCRIBE_FEATURE_PNC = 4;
        internal const int TRANSCRIBE_FEATURE_ITN = 5;
        internal const int TRANSCRIBE_FEATURE_VOCABULARY = 7;
        internal const int TRANSCRIBE_FEATURE_CONTEXT_PROMPT = 8;
        internal const int TRANSCRIBE_FEATURE_TRANSCRIPT_STYLE = 11;

        // Log levels
        internal const int TRANSCRIBE_LOG_LEVEL_NONE = 0;
        internal const int TRANSCRIBE_LOG_LEVEL_INFO = 1;
        internal const int TRANSCRIBE_LOG_LEVEL_WARN = 2;
        internal const int TRANSCRIBE_LOG_LEVEL_ERROR = 3;
        internal const int TRANSCRIBE_LOG_LEVEL_DEBUG = 4;
        internal const int TRANSCRIBE_LOG_LEVEL_CONT = 5;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal delegate bool TranscribeAbortCallback(IntPtr userdata);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_set_abort_callback(IntPtr session, TranscribeAbortCallback cb, IntPtr userdata);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool transcribe_was_aborted(IntPtr session);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void TranscribeLogCallback(int level, IntPtr msg, IntPtr userdata);

        // NOTE: C99 bool is 1 byte (byte), NOT C# default 4-byte Win32 BOOL.
        // Using byte guarantees exact ABI layout and keeps structs blittable.

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeBackendInitParams
        {
            public ulong StructSize;
            public IntPtr ArtifactDir;
            public uint AllowedBackends;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeDeviceInfo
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
        internal struct TranscribeModelLoadParams
        {
            public ulong StructSize;
            public int Backend;
            public IntPtr Device;
            public byte NoMmap;
            public byte MetadataOnly;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeSessionParams
        {
            public ulong StructSize;
            public int NThreads;
            public int KvType;
            public int NCtx;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeRunParams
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
        internal struct TranscribeCapabilities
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
        internal struct TranscribeTimings
        {
            public ulong StructSize;
            public float LoadMs;
            public float MelMs;
            public float EncodeMs;
            public float DecodeMs;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeWord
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
        internal struct TranscribeSessionLimits
        {
            public ulong StructSize;
            public int EffectiveNCtx;
            public long EffectiveMaxAudioMs;
            public long MaxKvBytes;
        }

        // transcribe_ext: universal first field of every family extension struct.
        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeExt
        {
            public ulong Size;
            public uint Kind;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeStreamParams
        {
            public ulong StructSize;
            public IntPtr Family;
            public int CommitPolicy;
            public uint StablePrefixAgreementN;
        }

        // C99 bool fields are byte (see note above).
        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeStreamUpdate
        {
            public ulong StructSize;
            public byte ResultChanged;
            public byte IsFinal;
            public int Revision;
            public long InputReceivedMs;
            public long AudioCommittedMs;
            public long BufferedMs;
            public byte CommittedChanged;
            public byte TentativeChanged;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeStreamText
        {
            public ulong StructSize;
            public IntPtr FullText;
            public ulong FullTextBytes;
            public IntPtr CommittedText;
            public ulong CommittedTextBytes;
            public IntPtr TentativeText;
            public ulong TentativeTextBytes;
            public ulong RawTentativeStartBytes;
        }

        // include/transcribe/parakeet.h (PKST): cache-aware streaming (nemotron-speech-streaming).
        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeParakeetStreamExt
        {
            public TranscribeExt Ext;
            public int AttContextRight;
        }

        // include/transcribe/parakeet.h (PKBS): buffered streaming (parakeet-unified-en-0.6b).
        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeParakeetBufferedStreamExt
        {
            public TranscribeExt Ext;
            public int LeftMs;
            public int ChunkMs;
            public int RightMs;
        }

        // include/transcribe/moonshine_streaming.h (MSST).
        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeMoonshineStreamingStreamExt
        {
            public TranscribeExt Ext;
            public int MinDecodeIntervalMs;
        }

        // include/transcribe/vad.h
        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeVadInfo
        {
            public ulong StructSize;
            public int SampleRate;
            public int FrameSamples;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeVadSessionParams
        {
            public ulong StructSize;
            public int NThreads;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeVadParams
        {
            public ulong StructSize;
            public double Threshold;
            public double NegThreshold;
            public int MinSpeechMs;
            public int MinSilenceMs;
            public int SpeechPadMs;
            public int MaxSpeechMs;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeVadResult
        {
            public ulong StructSize;
            public int NProbs;
            public long FirstFrame;
            public int NSegments;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeVadSegment
        {
            public ulong StructSize;
            public long StartSample;
            public long EndSample;
        }

        // transcribe.dll exports
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_version();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_version_commit();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_status_string(int status);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern UIntPtr transcribe_abi_struct_size(int which);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern UIntPtr transcribe_abi_struct_align(int which);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_log_set(TranscribeLogCallback cb, IntPtr userdata);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_backend_init_params_init(ref TranscribeBackendInitParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_init_backends_ex(ref TranscribeBackendInitParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_init_backends(IntPtr artifactDir);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_device_count();

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_device_get(int index);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_device_info_init(ref TranscribeDeviceInfo p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_device_get_info(IntPtr device, ref TranscribeDeviceInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool transcribe_backend_available(int kind);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_model_device(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_model_load_params_init(ref TranscribeModelLoadParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_session_params_init(ref TranscribeSessionParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_run_params_init(ref TranscribeRunParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_capabilities_init(ref TranscribeCapabilities p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_timings_init(ref TranscribeTimings p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_word_init(ref TranscribeWord p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_session_limits_init(ref TranscribeSessionLimits p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_model_load_file(
            IntPtr pathUtf8,
            ref TranscribeModelLoadParams loadParams,
            out IntPtr outModel);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_model_free(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_model_get_capabilities(
            IntPtr model,
            ref TranscribeCapabilities outCaps);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool transcribe_model_supports(IntPtr model, int feature);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_model_arch_string(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_model_variant_string(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_model_backend(IntPtr model);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_session_init(
            IntPtr model,
            ref TranscribeSessionParams sessionParams,
            out IntPtr outSession);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_session_free(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_session_get_limits(
            IntPtr session,
            ref TranscribeSessionLimits outLimits);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_run(
            IntPtr session,
            IntPtr pcmFloat32,
            int nSamples,
            ref TranscribeRunParams runParams);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool transcribe_was_truncated(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_get_timings(IntPtr session, ref TranscribeTimings outTimings);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_full_text(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_raw_text(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_returned_timestamp_kind(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_n_segments(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_n_words(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_n_tokens(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_get_word(IntPtr session, int index, ref TranscribeWord outWord);

        // ---- Streaming (transcribe_stream_*) + family extensions ----------------------------------
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_stream_params_init(ref TranscribeStreamParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_stream_update_init(ref TranscribeStreamUpdate p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_stream_text_init(ref TranscribeStreamText p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        internal static extern bool transcribe_model_accepts_ext_kind(IntPtr model, int slot, uint kind);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_parakeet_stream_ext_init(ref TranscribeParakeetStreamExt p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_parakeet_buffered_stream_ext_init(ref TranscribeParakeetBufferedStreamExt p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_moonshine_streaming_stream_ext_init(ref TranscribeMoonshineStreamingStreamExt p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_begin(IntPtr session, ref TranscribeRunParams runParams, ref TranscribeStreamParams streamParams);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_feed(IntPtr session, IntPtr pcmFloat32, int nSamples, ref TranscribeStreamUpdate update);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_finalize(IntPtr session, ref TranscribeStreamUpdate update);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_stream_reset(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_get_state(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_revision(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_last_status(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_stream_get_text(IntPtr session, ref TranscribeStreamText outText);

        // ---- VAD (transcribe_vad_*, include/transcribe/vad.h) ---------------------------------------
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_info_init(ref TranscribeVadInfo p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_session_params_init(ref TranscribeVadSessionParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_params_init(ref TranscribeVadParams p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_result_init(ref TranscribeVadResult p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_segment_init(ref TranscribeVadSegment p);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_get_info(IntPtr model, ref TranscribeVadInfo outInfo);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_session_init(IntPtr model, ref TranscribeVadSessionParams sessionParams, out IntPtr outSession);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_session_free(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_set_abort_callback(IntPtr session, TranscribeAbortCallback cb, IntPtr userdata);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_run(IntPtr session, IntPtr pcmFloat32, int nSamples, ref TranscribeVadParams vadParams);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_stream_feed(IntPtr session, IntPtr pcmFloat32, int nSamples);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_stream_flush(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void transcribe_vad_stream_reset(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_get_result(IntPtr session, ref TranscribeVadResult outResult);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr transcribe_vad_probs(IntPtr session);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_get_segment(IntPtr session, int index, ref TranscribeVadSegment outSegment);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int transcribe_vad_get_timings(IntPtr session, ref TranscribeTimings outTimings);

        // ---- Safe loading -------------------------------------------------------------------

        private const uint LOAD_LIBRARY_SEARCH_USER_DIRS = 0x00000400;
        private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

        // The runtime reads its variables with getenv, which does not see a change made through
        // Environment.SetEnvironmentVariable. An empty value removes the variable.
        [DllImport("ucrtbase.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int _putenv_s(string name, string value);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDefaultDllDirectories(uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr AddDllDirectory(string directory);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr module);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetModuleFileNameW(IntPtr module, StringBuilder fileName, uint size);

        private static TranscribeLogCallback logPin;
        private static IntPtr module;
        private static string loadedDirectory;
        private static VerifiedRuntimeLock backendLock;

        // Reads contract.json next to the DLL; returns null when it matches the pinned build.
        internal static string CheckContract(string contractJson)
        {
            Match version = Regex.Match(contractJson ?? "", "\"version\"\\s*:\\s*\"([^\"]*)\"");
            Match hash = Regex.Match(contractJson ?? "", "\"header_hash\"\\s*:\\s*\"([^\"]*)\"");
            if (!version.Success || !hash.Success) return "contract.json is missing version or header_hash.";
            if (version.Groups[1].Value != PinnedVersion)
                return "transcribe.cpp " + version.Groups[1].Value + " found; Murmur needs " + PinnedVersion + ".";
            if (hash.Groups[1].Value != PinnedHeaderHash) return "transcribe.cpp header hash does not match this build of Murmur.";
            return null;
        }

        // Verifies every pinned native file (SHA-256 while held open with FileShare.Read only to
        // mitigate TOCTOU), restricts the worker's DLL search path to System32 + the verified dir,
        // loads core DLLs by absolute path, then checks version and every bound struct size.
        // module is set only when every check passed; on failure the handles taken here are freed,
        // so a later Hello re-runs every check.
        internal static string Load(string runtimeDirectory, TranscribeLogCallback log, out AsrError error)
        {
            error = AsrError.Ok;
            if (module != IntPtr.Zero) return null;

            // Prevent ggml from loading an out-of-tree backend DLL via environment override.
            _putenv_s("GGML_BACKEND_PATH", "");

            VerifiedRuntimeLock verified;
            string problem = RuntimeSecurity.VerifyAndLock(runtimeDirectory, out verified);
            if (problem != null)
            {
                error = AsrError.RuntimeVerificationFailed;
                return problem;
            }

            List<IntPtr> handles = new List<IntPtr>();
            bool succeeded = false;
            try
            {
                string contractProblem = CheckContract(verified.ContractJson);
                if (contractProblem != null)
                {
                    error = AsrError.RuntimeVerificationFailed;
                    return RuntimeSecurity.VerificationFailedMessage + ": " + contractProblem;
                }

                // Fail closed when another non-admin principal can write the folder or its DLLs: the
                // checks above are a snapshot, and the loader searches this folder (before System32)
                // for MSVCP140/VCRUNTIME140/vulkan-1 while ggml enumerates ggml-cpu-*.dll in it.
                string aclProblem = RuntimeSecurity.CheckDirectoryAcl(verified.Directory);
                if (aclProblem != null)
                {
                    error = AsrError.RuntimeVerificationFailed;
                    return aclProblem;
                }

                uint searchFlags = LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_USER_DIRS;
                if (!SetDefaultDllDirectories(searchFlags) || AddDllDirectory(verified.Directory) == IntPtr.Zero)
                {
                    error = AsrError.RuntimeMissing;
                    return "Could not restrict the DLL search path (" + Marshal.GetLastWin32Error() + ").";
                }

                // Load core DLLs in dependency order (ggml-base -> ggml -> transcribe) by absolute path
                // while their FileShare.Read handles remain held open.
                IntPtr transcribeHandle = IntPtr.Zero;
                for (int i = 0; i < RuntimeSecurity.PinnedFiles.Length; i++)
                {
                    PinnedRuntimeFile pin = RuntimeSecurity.PinnedFiles[i];
                    if (!pin.IsCoreDll) continue;
                    string dllPath = Path.Combine(verified.Directory, pin.Name);
                    IntPtr handle = LoadLibraryExW(dllPath, IntPtr.Zero, searchFlags);
                    if (handle == IntPtr.Zero)
                    {
                        error = AsrError.RuntimeMissing;
                        return pin.Name + " failed to load (" + Marshal.GetLastWin32Error() + ").";
                    }
                    handles.Add(handle);
                    StringBuilder loaded = new StringBuilder(1024);
                    uint length = GetModuleFileNameW(handle, loaded, (uint)loaded.Capacity);
                    if (length == 0 || length >= (uint)loaded.Capacity
                        || !String.Equals(Path.GetFullPath(loaded.ToString()), dllPath, StringComparison.OrdinalIgnoreCase))
                    {
                        error = AsrError.RuntimeVerificationFailed;
                        return RuntimeSecurity.VerificationFailedMessage + ": a different " + pin.Name + " is already loaded.";
                    }
                    if (String.Equals(pin.Name, DllName, StringComparison.OrdinalIgnoreCase))
                        transcribeHandle = handle;
                }

                // Core DLLs are now mapped by the OS loader; release their FileShare.Read handles while
                // keeping the backend DLL handles open until transcribe_init_backends_ex completes.
                verified.ReleaseCoreHandles();
                if (transcribeHandle == IntPtr.Zero)
                {
                    error = AsrError.RuntimeVerificationFailed;
                    return RuntimeSecurity.VerificationFailedMessage + ": transcribe.dll was not loaded.";
                }

                string runtimeVersion = PtrToUtf8String(transcribe_version());
                if (runtimeVersion != PinnedVersion)
                {
                    error = AsrError.VersionMismatch;
                    return "transcribe.dll reports version " + runtimeVersion + "; Murmur needs " + PinnedVersion + ".";
                }
                problem = VerifyAbiSizes();
                if (problem != null) { error = AsrError.AbiMismatch; return problem; }
                problem = DiarizeNative.VerifyExports(transcribeHandle);
                if (problem != null) { error = AsrError.AbiMismatch; return problem; }
                if (log != null)
                {
                    logPin = log;   // pinned for the process lifetime: native threads may log at any time
                    transcribe_log_set(logPin, IntPtr.Zero);
                }

                module = transcribeHandle;
                loadedDirectory = verified.Directory;
                backendLock = verified;
                verified = null;
                succeeded = true;
                return null;
            }
            finally
            {
                if (verified != null) verified.Dispose();
                if (!succeeded)
                    for (int i = handles.Count - 1; i >= 0; i--) FreeLibrary(handles[i]);
            }
        }

        // Re-checks the verified runtime directory right before transcribe_init_backends_ex loads
        // ggml-cpu-*.dll / ggml-vulkan.dll (whose FileShare.Read handles are still held open).
        internal static string PrepareBackendInit(string directory)
        {
            _putenv_s("GGML_BACKEND_PATH", "");
            // Fail closed: backend DLLs may only load while their verified FileShare.Read locks are held.
            if (backendLock == null)
                return RuntimeSecurity.VerificationFailedMessage + ": backend DLLs are no longer locked; restart the worker.";
            if (String.IsNullOrEmpty(loadedDirectory)
                || !String.Equals(Path.GetFullPath(directory ?? ""), loadedDirectory, StringComparison.OrdinalIgnoreCase))
                return RuntimeSecurity.VerificationFailedMessage + ": backend directory does not match verified runtime.";
            if (RuntimeSecurity.HasReparsePoint(loadedDirectory))
                return RuntimeSecurity.VerificationFailedMessage + ": runtime directory uses a reparse point.";
            return RuntimeSecurity.CheckNoUnexpectedDlls(loadedDirectory);
        }

        internal static void ReleaseBackendLocks()
        {
            VerifiedRuntimeLock held = backendLock;
            backendLock = null;
            if (held != null) held.Dispose();
        }

        internal static string VerifyAbiSizes()
        {
            string[] names = { "backend_init_params", "device_info", "model_load_params", "session_params", "run_params",
                "capabilities", "timings", "word", "session_limits", "stream_params", "stream_update", "stream_text", "ext",
                "vad_info", "vad_session_params", "vad_params", "vad_result", "vad_segment" };
            int[] ids = { TRANSCRIBE_ABI_BACKEND_INIT_PARAMS, TRANSCRIBE_ABI_DEVICE_INFO, TRANSCRIBE_ABI_MODEL_LOAD_PARAMS,
                TRANSCRIBE_ABI_SESSION_PARAMS, TRANSCRIBE_ABI_RUN_PARAMS, TRANSCRIBE_ABI_CAPABILITIES, TRANSCRIBE_ABI_TIMINGS,
                TRANSCRIBE_ABI_WORD, TRANSCRIBE_ABI_SESSION_LIMITS, TRANSCRIBE_ABI_STREAM_PARAMS, TRANSCRIBE_ABI_STREAM_UPDATE,
                TRANSCRIBE_ABI_STREAM_TEXT, TRANSCRIBE_ABI_EXT, TRANSCRIBE_ABI_VAD_INFO, TRANSCRIBE_ABI_VAD_SESSION_PARAMS,
                TRANSCRIBE_ABI_VAD_PARAMS, TRANSCRIBE_ABI_VAD_RESULT, TRANSCRIBE_ABI_VAD_SEGMENT };
            Type[] types = { typeof(TranscribeBackendInitParams), typeof(TranscribeDeviceInfo), typeof(TranscribeModelLoadParams),
                typeof(TranscribeSessionParams), typeof(TranscribeRunParams), typeof(TranscribeCapabilities), typeof(TranscribeTimings),
                typeof(TranscribeWord), typeof(TranscribeSessionLimits), typeof(TranscribeStreamParams), typeof(TranscribeStreamUpdate),
                typeof(TranscribeStreamText), typeof(TranscribeExt), typeof(TranscribeVadInfo), typeof(TranscribeVadSessionParams),
                typeof(TranscribeVadParams), typeof(TranscribeVadResult), typeof(TranscribeVadSegment) };
            for (int i = 0; i < ids.Length; i++)
            {
                ulong native = transcribe_abi_struct_size(ids[i]).ToUInt64();
                ulong managed = (ulong)Marshal.SizeOf(types[i]);
                if (native != managed)
                    return "ABI size mismatch for transcribe_" + names[i] + ": native " + native + ", managed " + managed + ".";
            }
            return null;
        }

        internal static IntPtr StringToUtf8Ptr(string s)
        {
            if (s == null) return IntPtr.Zero;
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            Marshal.WriteByte(ptr, bytes.Length, 0);
            return ptr;
        }

        internal static string PtrToUtf8String(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            int length = 0;
            while (Marshal.ReadByte(ptr, length) != 0) length++;
            byte[] bytes = new byte[length];
            Marshal.Copy(ptr, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        internal static string PtrToUtf8String(IntPtr ptr, ulong length)
        {
            if (ptr == IntPtr.Zero || length == 0) return "";
            byte[] bytes = new byte[(int)length];
            Marshal.Copy(ptr, bytes, 0, (int)length);
            return Encoding.UTF8.GetString(bytes);
        }

        internal static string StatusString(int status)
        {
            return PtrToUtf8String(transcribe_status_string(status));
        }
    }
}
