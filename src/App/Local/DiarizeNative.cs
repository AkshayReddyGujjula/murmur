using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Murmur.App.Local
{
    internal static class DiarizeNative
    {
        private const string DllName = "transcribe.dll";
        private static readonly string[] Exports =
        {
            "transcribe_diarize_run", "transcribe_diarize_session_params_init", "transcribe_diarize_session_init",
            "transcribe_diarize_session_free", "transcribe_diarize_set_abort_callback", "transcribe_diarize_stream_begin",
            "transcribe_diarize_stream_feed", "transcribe_diarize_stream_flush", "transcribe_diarize_n_segments",
            "transcribe_diarize_get_segment", "transcribe_speaker_segment_init"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct SessionParams
        {
            internal ulong StructSize;
            internal int Threads;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SpeakerSegment
        {
            internal ulong StructSize;
            internal long StartMs, EndMs;
            internal int Speaker;
            internal float Confidence;
        }

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void transcribe_diarize_session_params_init(ref SessionParams parameters);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int transcribe_diarize_session_init(IntPtr model, ref SessionParams parameters, out IntPtr session);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void transcribe_diarize_session_free(IntPtr session);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void transcribe_diarize_set_abort_callback(IntPtr session, TranscribeNative.TranscribeAbortCallback callback, IntPtr data);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int transcribe_diarize_stream_begin(IntPtr session, IntPtr parameters);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int transcribe_diarize_stream_feed(IntPtr session, [In] float[] audio, int samples);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int transcribe_diarize_stream_flush(IntPtr session);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int transcribe_diarize_n_segments(IntPtr session);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int transcribe_diarize_get_segment(IntPtr session, int index, ref SpeakerSegment segment);
        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void transcribe_speaker_segment_init(ref SpeakerSegment segment);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        internal static string VerifyExports(IntPtr module)
        {
            foreach (string name in Exports)
                if (GetProcAddress(module, name) == IntPtr.Zero) return "transcribe.dll is missing " + name + ".";
            return null;
        }

        internal static DiarizeResult Run(DiarizeRequest request, Func<bool> abort)
        {
            Stopwatch timer = Stopwatch.StartNew();
            IntPtr model = IntPtr.Zero, session = IntPtr.Zero;
            TranscribeNative.TranscribeAbortCallback callback = delegate { return abort(); };
            try
            {
                using (BinaryReader wav = OpenSystemWav(request.WavPath))
                {
                    long samples = (wav.BaseStream.Length - wav.BaseStream.Position) / 2;
                    if (samples < 160) throw new AsrException(AsrError.BadAudio, "system.wav contains too little audio.");
                    RuntimeSecurity.UsePinnedDiarizationModel(request.ModelPath, delegate(string path)
                    {
                        var parameters = new TranscribeNative.TranscribeModelLoadParams();
                        TranscribeNative.transcribe_model_load_params_init(ref parameters);
                        parameters.Backend = TranscribeNative.TRANSCRIBE_BACKEND_CPU;
                        IntPtr nativePath = TranscribeNative.StringToUtf8Ptr(path);
                        try { Check(TranscribeNative.transcribe_model_load_file(nativePath, ref parameters, out model), AsrError.LoadFailed); }
                        finally { Marshal.FreeHGlobal(nativePath); }
                    });
                    var sessionParams = new SessionParams();
                    transcribe_diarize_session_params_init(ref sessionParams);
                    sessionParams.Threads = Math.Max(1, Math.Min(6, Environment.ProcessorCount / 2));
                    Check(transcribe_diarize_session_init(model, ref sessionParams, out session), AsrError.LoadFailed);
                    transcribe_diarize_set_abort_callback(session, callback, IntPtr.Zero);
                    // The pinned Nemotron GGUF defaults to the 30.4 s offline operating point.
                    Check(transcribe_diarize_stream_begin(session, IntPtr.Zero), AsrError.RunFailed);
                    Feed(session, wav, samples, abort);
                    Check(transcribe_diarize_stream_flush(session), AsrError.RunFailed);
                    long audioMs = samples * 1000L / TranscribeRequest.SampleRate;
                    return new DiarizeResult { Id = request.Id, AudioMs = audioMs, Turns = ReadTurns(session, audioMs),
                        RunMs = timer.Elapsed.TotalMilliseconds };
                }
            }
            catch (IOException) { throw new AsrException(AsrError.BadAudio, "Could not read system.wav."); }
            catch (UnauthorizedAccessException) { throw new AsrException(AsrError.BadAudio, "Could not access system.wav."); }
            finally
            {
                if (session != IntPtr.Zero) transcribe_diarize_session_free(session);
                if (model != IntPtr.Zero) TranscribeNative.transcribe_model_free(model);
                GC.KeepAlive(callback);
            }
        }

        private static BinaryReader OpenSystemWav(string path)
        {
            string fullPath = null;
            try
            {
                string root = Path.GetPathRoot(path);
                if (!String.IsNullOrEmpty(root) && root.Length > 1
                    && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
                    fullPath = Path.GetFullPath(path);
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            if (String.IsNullOrEmpty(fullPath) || !String.Equals(Path.GetFileName(fullPath), "system.wav", StringComparison.OrdinalIgnoreCase)
                || RuntimeSecurity.IsReparsePoint(fullPath))
                throw new AsrException(AsrError.BadAudio, "The system.wav path is invalid.");
            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            var reader = new BinaryReader(stream);
            try
            {
                // CrashSafeWavWriter always emits the canonical 44-byte PCM header.
                if (reader.ReadUInt32() != 0x46464952 || reader.ReadUInt32() != stream.Length - 8
                    || reader.ReadUInt32() != 0x45564157 || reader.ReadUInt32() != 0x20746D66 || reader.ReadUInt32() != 16
                    || reader.ReadUInt16() != 1 || reader.ReadUInt16() != 1 || reader.ReadUInt32() != TranscribeRequest.SampleRate
                    || reader.ReadUInt32() != TranscribeRequest.SampleRate * 2 || reader.ReadUInt16() != 2 || reader.ReadUInt16() != 16
                    || reader.ReadUInt32() != 0x61746164 || reader.ReadUInt32() != stream.Length - 44 || (stream.Length & 1) != 0)
                    throw new AsrException(AsrError.BadAudio, "system.wav must be a finalized 16 kHz mono PCM meeting recording.");
                return reader;
            }
            catch { reader.Dispose(); throw; }
        }

        private static void Feed(IntPtr session, BinaryReader wav, long remaining, Func<bool> abort)
        {
            float[] audio = new float[30 * TranscribeRequest.SampleRate];
            byte[] pcm = new byte[audio.Length * 2];
            while (remaining > 0)
            {
                if (abort()) throw new AsrException(AsrError.Cancelled, "Cancelled.");
                int samples = (int)Math.Min(remaining, audio.Length);
                int bytes = samples * 2;
                for (int offset = 0; offset < bytes;)
                {
                    int read = wav.Read(pcm, offset, bytes - offset);
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                }
                for (int i = 0; i < samples; i++)
                    audio[i] = unchecked((short)(pcm[2 * i] | (pcm[2 * i + 1] << 8))) / 32768f;
                Check(transcribe_diarize_stream_feed(session, audio, samples), AsrError.RunFailed);
                remaining -= samples;
            }
        }

        private static DiarizeTurn[] ReadTurns(IntPtr session, long audioMs)
        {
            int count = transcribe_diarize_n_segments(session);
            if (count < 0 || count > DiarizeResult.MaxTurns)
                throw new AsrException(AsrError.RunFailed, "The speaker labeling result exceeded its turn limit.");
            var turns = new List<DiarizeTurn>(count);
            for (int i = 0; i < count; i++)
            {
                var segment = new SpeakerSegment();
                transcribe_speaker_segment_init(ref segment);
                Check(transcribe_diarize_get_segment(session, i, ref segment), AsrError.RunFailed);
                long end = Math.Min(audioMs, segment.EndMs);
                if (segment.StartMs >= 0 && end > segment.StartMs && segment.Speaker >= 1 && segment.Speaker <= 8)
                    turns.Add(new DiarizeTurn { StartMs = segment.StartMs, EndMs = end, SpeakerId = segment.Speaker });
            }
            return turns.ToArray();
        }

        private static void Check(int status, AsrError error)
        {
            if (status == TranscribeNative.TRANSCRIBE_OK) return;
            if (status == TranscribeNative.TRANSCRIBE_ERR_OOM) error = AsrError.InsufficientMemory;
            if (status == TranscribeNative.TRANSCRIBE_ERR_ABORTED) error = AsrError.Cancelled;
            throw new AsrException(error, "Speaker labeling failed: " + TranscribeNative.StatusString(status));
        }
    }
}
