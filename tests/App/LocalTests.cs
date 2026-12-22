using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Murmur.App.Local;
using Murmur.App;

namespace Murmur.Tests.App
{
    public static class LocalTests
    {
        private static string self;

        public static int Main(string[] args)
        {
            // This exe doubles as the worker test host: real worker or a worker with a fake engine.
            if (args.Length > 0 && args[0] == "--asr-worker") return AsrWorkerMain.Run(args);
            if (args.Length > 1 && args[0] == "--fake-worker") return AsrWorkerMain.Run(args, new FakeEngine(args));

            self = Process.GetCurrentProcess().MainModule.FileName;
            try
            {
                TestFraming();
                TestDiarizationProtocol();
                TestMalformedPayloads();
                TestChunker();
                TestLongRequestSeams();
                TestLeadingSilencePadding();
                TestJoin();
                TestRepetitionGuard();
                TestWer();
                TestMemoryGate();
                TestIdlePolicy();
                TestVocabularyAndContract();
                TestBenchStore();
                TestTranscriberPolicy();
                TestModelScanAndRuntime();
                TestRuntimeSecurityOffline();
                TestRuntimeCopyVerification();
                TestModelResolver();
                TestHardwareFacts();
                TestLocalTranscriber();
                TestLocalTranscriberConcurrency();
                TestTakeCancelSparesDiarization();
                TestClientHappyPath();
                TestClientReloadsDroppedModel();
                TestClientPayloadRejects();
                TestClientFallbackAndLocked();
                TestClientHangRestart();
                TestClientCrashRestart();
                TestClientCancel();
                TestClientMemoryGuard();
                TestClientIdleAndStartFailures();
                TestWorkerPipeEdges();
                TestPreviewProtocolRoundTrip();
                TestLocalAgreementCommitter();
                TestLivePreviewSchedulerAndGuardrails();
                TestPreviewAbortAtKeyUp();
                TestVulkanEmptyRetryAndBenchRecovery();
                TestStreamClientWithFake();
                TestSpeechPauseDetector();
                TestStreamResetGuard();
                TestIntegratedGpuWiring();
                TestVulkanVerifiedWorkingGate();
                TestPreviewErrorStreak();
                TestLivePreviewUnderLoad();
                TestVerySlowCatchUp();
                TestWordsAtTheEndOfAPart();
                TestRecycleAfterResume();
                TestNoteWorkerModelUnloaded();
                TestPreviewDropRepliesCancelled();
                TestStreamBeginMintsFreshId();
                TestPrewarmSkipsWarmupOnFakeWorker();
                TestModelPresets();
                TestAutoUnderMemoryPressure();
                TestAutoStaysWithItsModel();
                TestAutoRecoverAndTruncatedPropagation();
                TestVadHelpersAndLiveSmoke();
                TestInt16DirectTransport();
                TestIncrementalStreamDeltas();
                TestVadFastSkipMargins();
                TestHardeningBucketA();
                TestSegmentWriterFailureRetiresWorker();
                TestSupersededWriterKeepsPipeInStep();
                TestStreamDeltaInvalidation();
                TestSystemPressurePolicy();
                TestWorkUnderSystemPressure();
                Console.WriteLine("PASS: local ASR protocol, chunker, guards, worker process, client policies and live preview.");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
            }
            if (Environment.GetEnvironmentVariable("MURMUR_LIVE_ASR") == "1")
            {
                try
                {
                    string diarizationWav = Environment.GetEnvironmentVariable("MURMUR_DIARIZE_WAV");
                    if (!String.IsNullOrEmpty(diarizationWav)) LiveDiarization(diarizationWav);
                    Live();
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine("FAIL (live): " + error);
                    return 1;
                }
            }
            return 0;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        // ---- Protocol -------------------------------------------------------------------------

        private static Frame RoundTrip(Frame frame)
        {
            MemoryStream stream = new MemoryStream();
            FrameIo.Write(stream, frame);
            stream.Position = 0;
            Frame back = FrameIo.Read(stream);
            Check(FrameIo.Read(stream) == null, "clean end of stream after a frame");
            return back;
        }

        private static void TestDiarizationProtocol()
        {
            var request = new DiarizeRequest { Id = 123, ModelPath = @"D:\Model folder\model.gguf",
                WavPath = @"D:\Meeting folder\system.wav", MaxSystemRamPercent = 89 };
            Frame requestFrame = RoundTrip(request.Encode());
            DiarizeRequest decoded = DiarizeRequest.Decode(requestFrame);
            Check(requestFrame.Type == MessageType.Diarize && decoded.Id == 123 && decoded.ModelPath == request.ModelPath
                && decoded.WavPath == request.WavPath && decoded.MaxSystemRamPercent == 89, "diarization request round trip");

            var result = new DiarizeResult { Id = 123, AudioMs = 95000, RunMs = 1650.25,
                Turns = new[] { new DiarizeTurn { StartMs = 375, EndMs = 32765, SpeakerId = 8 } } };
            Frame resultFrame = RoundTrip(result.Encode());
            DiarizeResult restored = DiarizeResult.Decode(resultFrame);
            Check(resultFrame.Type == MessageType.DiarizeReply && restored.Ok && restored.Id == 123 && restored.AudioMs == 95000
                && restored.RunMs == 1650.25 && restored.Turns.Single().SpeakerId == 8
                && restored.Turns[0].StartMs == 375 && restored.Turns[0].EndMs == 32765, "diarization reply round trip");
            DiarizeResult failure = DiarizeResult.Decode(RoundTrip(DiarizeResult.Failure(42, AsrError.MemoryLimit, "limit").Encode()));
            Check(failure.Id == 42 && failure.Error == AsrError.MemoryLimit && failure.Message == "limit" && failure.Turns.Length == 0,
                "diarization failure round trip");
            result.Turns[0].SpeakerId = 9;
            bool rejected = false;
            try { DiarizeResult.Decode(result.Encode()); }
            catch (ProtocolException) { rejected = true; }
            Check(rejected, "diarization result rejects out-of-range speaker IDs");
        }

        private static void LiveDiarization(string wav)
        {
            string runtime = Environment.GetEnvironmentVariable("MURMUR_ASR_RUNTIME")
                ?? @"D:\murmur-dev\runtime-private\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan";
            string model = Environment.GetEnvironmentVariable("MURMUR_DIARIZE_MODEL")
                ?? Path.Combine(@"D:\murmur-dev\models\nemotron-3-diarization", DiarizationModelPin.FileName);
            using (var client = new AsrClient(new AsrClientOptions { WorkerPath = self, RuntimeDirectory = runtime }))
            {
                string models = Environment.GetEnvironmentVariable("MURMUR_ASR_MODELS") ?? @"D:\murmur-dev\models";
                var load = new AsrLoadRequest { Backend = AsrBackend.Cpu, Timestamps = AsrTimestamps.Word, MaxSystemRamPercent = 88,
                    ModelPath = Path.Combine(models, "cohere-transcribe-2.0-nano", "cohere-transcribe-2.0-nano-Q8_0.gguf") };
                AsrLoadResult loaded = client.Load(load);
                Check(loaded.Ok, "load word-timestamp ASR before diarization: " + loaded.Message);
                float[] audio = WavReader.Read16kMono(wav, 13);
                AsrTranscription transcript = client.Transcribe(audio, null);
                Check(transcript.Ok, "run ASR before diarization: " + transcript.Message);
                int timedWords = transcript.Words.Count(word => word.EndMs > word.StartMs);
                Console.WriteLine("LIVE DIARIZATION: ASR returned {0} timed words before speaker labeling.", timedWords);
                int pid = client.WorkerProcessId;
                Stopwatch timer = Stopwatch.StartNew();
                DiarizeResult result = client.Diarize(model, wav, 88);
                timer.Stop();
                Check(result.Ok, "live diarization: " + result.Error + " " + result.Message);
                var speakers = result.Turns.GroupBy(turn => turn.SpeakerId)
                    .Select(group => new { Id = group.Key, Ms = group.Sum(turn => turn.EndMs - turn.StartMs) }).ToArray();
                int retained = speakers.Count(speaker => speaker.Ms >= 10000);
                Console.WriteLine("LIVE DIARIZATION: {0} speaker IDs ({1}), {2} with >= 10 s, {3} turns, {4:F2} s audio, {5:F2} s run, {6:F2} s wall, {7:F1}x real time",
                    speakers.Length, String.Join(", ", speakers.Select(speaker => String.Format("{0}={1:F2}s", speaker.Id, speaker.Ms / 1000.0))),
                    retained, result.Turns.Length, result.AudioMs / 1000.0, result.RunMs / 1000.0, timer.Elapsed.TotalSeconds,
                    result.AudioMs / timer.Elapsed.TotalMilliseconds);
                Check(retained == 2, "live two-speaker fixture yields two retained speakers");
                Check(client.WorkerProcessId == pid, "diarization reused the worker after speech recognition");
                Check(client.Transcribe(audio, null).Ok, "speech recognition reloads after diarization");
            }
        }

        private static void TestFraming()
        {
            HelloRequest hello = new HelloRequest();
            hello.ProtocolVersion = 1; hello.RuntimeDirectory = @"D:\runtime\ü"; hello.IdleExitSeconds = 360;
            HelloRequest h2 = HelloRequest.Decode(RoundTrip(hello.Encode()));
            Check(h2.RuntimeDirectory == hello.RuntimeDirectory && h2.IdleExitSeconds == 360, "hello round trip");

            AsrLoadRequest load = new AsrLoadRequest();
            load.ModelPath = @"D:\m\cohere.gguf"; load.Backend = AsrBackend.Vulkan; load.Threads = 6; load.Style = AsrStyle.Verbatim;
            load.Timestamps = AsrTimestamps.Word; load.MemoryLimitMB = 3584; load.MaxSystemRamPercent = 88; load.AllowCpuFallback = false;
            load.IntegratedGpu = true;
            load.VadModelPath = @"D:\m\silero-vad-v6.2-F32\silero-vad-v6.2-F32.gguf";
            Check(AsrLoadRequest.Decode(RoundTrip(load.Encode())).SameAs(load), "load round trip");
            Check(AsrLoadRequest.Decode(RoundTrip(load.Encode())).VadModelPath == load.VadModelPath, "load round trip carries the VAD model path");
            Check(load.Clone().IntegratedGpu && load.Clone().VadModelPath == load.VadModelPath && !load.Clone().SameAs(new AsrLoadRequest { ModelPath = load.ModelPath, Backend = load.Backend, Threads = load.Threads, Style = load.Style, Timestamps = load.Timestamps, MemoryLimitMB = load.MemoryLimitMB, MaxSystemRamPercent = load.MaxSystemRamPercent, AllowCpuFallback = false }), "load clone copies integrated/VAD fields and SameAs compares them");
            // Legacy payloads end after AllowCpuFallback (4 bytes of empty VAD string + the bool go missing).
            AsrLoadRequest noVad = load.Clone(); noVad.VadModelPath = null;
            byte[] legacyPayload = new byte[noVad.Encode().Payload.Length - 5];
            Buffer.BlockCopy(noVad.Encode().Payload, 0, legacyPayload, 0, legacyPayload.Length);
            AsrLoadRequest legacy = AsrLoadRequest.Decode(new Frame(MessageType.Load, legacyPayload));
            Check(!legacy.IntegratedGpu && legacy.AllowCpuFallback == load.AllowCpuFallback && String.IsNullOrEmpty(legacy.VadModelPath), "legacy load payload without trailing fields defaults to false/no VAD");

            float[] pcm = { 0f, 0.5f, -0.25f, 1f, -1f };
            TranscribeRequest t = new TranscribeRequest();
            t.Id = 42; t.Pcm = pcm; t.WireFormat = AsrPcmFormat.Float32; t.Vocabulary = new[] { "Murmur", "kubectl" };
            TranscribeRequest t2 = TranscribeRequest.Decode(RoundTrip(t.Encode()));
            Check(t2.Id == 42 && t2.Pcm.Length == 5 && t2.Pcm[2] == -0.25f && t2.Vocabulary[1] == "kubectl", "float transcribe round trip");
            t.WireFormat = AsrPcmFormat.Int16;
            TranscribeRequest t3 = TranscribeRequest.Decode(RoundTrip(t.Encode()));
            Check(Math.Abs(t3.Pcm[1] - 0.5f) < 0.0001 && Math.Abs(t3.Pcm[3] - 1f) < 0.0001 && t3.Pcm[4] == -1f, "s16 transcribe round trip");
            t.HasOverrides = true; t.Style = AsrStyle.Verbatim; t.Timestamps = AsrTimestamps.Word;
            TranscribeRequest t4 = TranscribeRequest.Decode(RoundTrip(t.Encode()));
            Check(t4.HasOverrides && t4.Style == AsrStyle.Verbatim && t4.Timestamps == AsrTimestamps.Word, "per-run style/timestamps round trip");

            // Streamed WriteTo must be byte-for-byte identical to FrameIo.Write(Encode()) across chunk boundaries (> 64 KB).
            float[] bigPcm = new float[50000];
            for (int i = 0; i < bigPcm.Length; i++) bigPcm[i] = (float)Math.Sin(i * 0.01);
            foreach (AsrPcmFormat fmt in new[] { AsrPcmFormat.Float32, AsrPcmFormat.Int16 })
            {
                TranscribeRequest big = new TranscribeRequest { Id = 99, Pcm = bigPcm, WireFormat = fmt, Vocabulary = new[] { "Murmur", "héllo", "kubectl" } };
                MemoryStream a = new MemoryStream();
                FrameIo.Write(a, big.Encode());
                MemoryStream b = new MemoryStream();
                big.WriteTo(b);
                byte[] ab = a.ToArray();
                byte[] bb = b.ToArray();
                Check(ab.Length == bb.Length, "streamed WriteTo wire length matches Encode (" + fmt + ")");
                for (int i = 0; i < ab.Length; i++) Check(ab[i] == bb[i], "streamed WriteTo byte " + i + " matches Encode (" + fmt + ")");
                b.Position = 0;
                TranscribeRequest decoded = TranscribeRequest.Decode(FrameIo.Read(b));
                Check(decoded.Id == 99 && decoded.Pcm.Length == bigPcm.Length && decoded.Vocabulary.Length == 3 && decoded.Vocabulary[1] == "héllo", "streamed WriteTo decodes cleanly (" + fmt + ")");
            }

            AsrTranscription r = AsrTranscription.Failure(9, AsrError.Ok, "");
            r.Text = "héllo world"; r.Suspect = true; r.Chunks = 3; r.RunMs = 12.5; r.BackendUsed = "vulkan";
            AsrWord w = new AsrWord(); w.StartMs = 100; w.EndMs = 300; w.Text = "héllo";
            r.Words = new[] { w };
            AsrTranscription r2 = AsrTranscription.Decode(RoundTrip(r.Encode()));
            Check(r2.Id == 9 && r2.Text == r.Text && r2.Suspect && r2.Chunks == 3 && r2.Words[0].EndMs == 300 && r2.Words[0].Text == "héllo", "reply round trip");

            AsrLoadResult lr = AsrLoadResult.Failure(AsrError.InsufficientMemory, "nope");
            lr.SupportsStreaming = true; lr.MaxAudioMs = 34000;
            AsrLoadResult lr2 = AsrLoadResult.Decode(RoundTrip(lr.Encode()));
            Check(lr2.Error == AsrError.InsufficientMemory && lr2.SupportsStreaming && lr2.MaxAudioMs == 34000, "load reply round trip with streaming caps");
            AsrStatus s = new AsrStatus(); s.Message = s.ModelPath = s.BackendUsed = ""; s.State = AsrWorkerState.Busy; s.PrivateBytes = 123;
            Check(AsrStatus.Decode(RoundTrip(s.Encode())).State == AsrWorkerState.Busy, "status round trip");
            string message;
            Check(ResultReply.Decode(RoundTrip(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, "bad")), out message) == AsrError.Protocol && message == "bad", "error reply");
            Check(SimpleRequest.DecodeCancel(RoundTrip(SimpleRequest.Cancel(77))) == 77, "cancel round trip");
        }

        private static void ExpectProtocolError(Action action, string what)
        {
            try { action(); }
            catch (ProtocolException) { return; }
            throw new Exception("expected a protocol error: " + what);
        }

        private static void TestMalformedPayloads()
        {
            ExpectProtocolError(delegate { FrameIo.Read(new MemoryStream(new byte[] { 1, 0 })); }, "short header");
            ExpectProtocolError(delegate { FrameIo.Read(new MemoryStream(new byte[] { 0, 0, 0, 0 })); }, "zero length");
            ExpectProtocolError(delegate { FrameIo.Read(new MemoryStream(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 1 })); }, "huge length");
            ExpectProtocolError(delegate { FrameIo.Read(new MemoryStream(new byte[] { 5, 0, 0, 0, 1, 2 })); }, "truncated body");
            Check(FrameIo.Read(new MemoryStream(new byte[0])) == null, "empty stream is a clean end");

            Frame hello = new HelloRequest { ProtocolVersion = 1, RuntimeDirectory = "x" }.Encode();
            byte[] extra = new byte[hello.Payload.Length + 1];
            Buffer.BlockCopy(hello.Payload, 0, extra, 0, hello.Payload.Length);
            ExpectProtocolError(delegate { HelloRequest.Decode(new Frame(MessageType.Hello, extra)); }, "trailing bytes");
            ExpectProtocolError(delegate { HelloRequest.Decode(new Frame(MessageType.Hello, new byte[] { 1, 0, 0, 0, 9, 0, 0, 0 })); }, "string past end");
            ExpectProtocolError(delegate { HelloRequest.Decode(new Frame(MessageType.Hello, new byte[] { 1, 0, 0, 0, 2, 0, 0, 0, 0xC3, 0x28, 0, 0, 0, 0 })); }, "bad UTF-8");

            AsrLoadRequest load = new AsrLoadRequest { ModelPath = "m" };
            byte[] bad = load.Encode().Payload;
            bad[17] = 2;   // AllowCpuFallback (after path string, backend, threads, style, timestamps, limit, RAM%): must be 0 or 1
            ExpectProtocolError(delegate { AsrLoadRequest.Decode(new Frame(MessageType.Load, bad)); }, "bool out of range");
            bad = load.Encode().Payload;
            bad[5] = 7;                // backend enum
            ExpectProtocolError(delegate { AsrLoadRequest.Decode(new Frame(MessageType.Load, bad)); }, "enum out of range");

            TranscribeRequest t = new TranscribeRequest { Id = 1, Pcm = new float[] { 0.1f, 0.2f }, WireFormat = AsrPcmFormat.Float32 };
            byte[] p = t.Encode().Payload;
            p[13] = 3;                 // sample count 2 -> 3 with 8 audio bytes
            ExpectProtocolError(delegate { TranscribeRequest.Decode(new Frame(MessageType.Transcribe, p)); }, "count mismatch");
            p = t.Encode().Payload;
            p[9] = 0x22;               // sample rate 16000 -> 8738
            ExpectProtocolError(delegate { TranscribeRequest.Decode(new Frame(MessageType.Transcribe, p)); }, "sample rate");
            t.Pcm = new[] { Single.NaN };
            ExpectProtocolError(delegate { TranscribeRequest.Decode(t.Encode()); }, "NaN audio");
        }

        // ---- Chunker, join, guards ---------------------------------------------------------------

        private static float[] Speech(double seconds, double[][] silences)
        {
            float[] pcm = new float[(int)(seconds * 16000)];
            Random random = new Random(7);
            for (int i = 0; i < pcm.Length; i++)
            {
                double t = i / 16000.0;
                bool quiet = false;
                foreach (double[] s in silences) if (t >= s[0] && t < s[1]) quiet = true;
                pcm[i] = quiet ? (float)((random.NextDouble() - 0.5) * 0.001) : (float)(0.4 * Math.Sin(2 * Math.PI * 220 * t) + (random.NextDouble() - 0.5) * 0.2);
            }
            return pcm;
        }

        private static void TestChunker()
        {
            double[][] silences = { new[] { 26.0, 26.4 }, new[] { 52.0, 52.5 }, new[] { 70.0, 70.3 } };
            float[] pcm = Speech(81.0, silences);
            List<AudioChunk> chunks = AudioChunker.Plan(pcm, 16000, 30.0, 0.25);
            Check(chunks.Count == 3, "81 s splits into 3 chunks, got " + chunks.Count);
            int expected = 0;
            for (int i = 0; i < chunks.Count; i++)
            {
                AudioChunk c = chunks[i];
                Check(c.Length <= 30 * 16000 && c.Length <= AudioChunker.HardLimitSeconds * 16000, "chunk within limits");
                Check(c.CoreStart == expected, "cores tile the input without gaps");
                Check(c.Start <= c.CoreStart && c.Start + c.Length >= c.CoreEnd, "chunk covers its core");
                if (i > 0) Check(c.Start == c.CoreStart - 4000, "0.25 s lead-in overlap");
                if (i < chunks.Count - 1)
                {
                    double cut = c.CoreEnd / 16000.0;
                    bool inSilence = false;
                    foreach (double[] s in silences) if (cut >= s[0] && cut <= s[1]) inSilence = true;
                    Check(inSilence, "cut at low energy, got " + cut.ToString("F2") + " s");
                    Check(c.Start + c.Length == c.CoreEnd + 4000, "0.25 s tail overlap");
                }
                expected = c.CoreEnd;
            }
            Check(expected == pcm.Length, "cores end at the input end");

            List<AudioChunk> noisy = AudioChunker.Plan(Speech(100.0, new double[0][]), 16000, 35.0, 0.25);
            foreach (AudioChunk c in noisy) Check(c.Length <= 35 * 16000, "no-silence chunks stay <= 35 s");
            Check(AudioChunker.Plan(new float[16000 * 5], 16000, 30.0, 0.25).Count == 1, "short audio is one chunk");
            Check(AudioChunker.Plan(new float[0], 16000, 30.0, 0.25).Count == 0, "empty audio has no chunks");
            try { AudioChunker.Plan(pcm, 16000, 36.0, 0.25); throw new Exception("36 s chunks must be refused"); }
            catch (ArgumentOutOfRangeException) { }

            // FindQuietSplit: the centre of a sustained quiet run in the search range.
            int split = AudioChunker.FindQuietSplit(pcm, 25 * 16000, 28 * 16000, 16000);
            Check(split >= 26 * 16000 && split <= 27 * 16000, "FindQuietSplit lands in the 26.0-26.4 s silence, got " + split / 16000.0 + " s");

            // PlanCompletedChunk chains exactly like Plan (same energy-split algorithm).
            AudioChunk first = AudioChunker.PlanCompletedChunk(pcm, 0, 16000, 30.0, 0.25);
            Check(first.CoreStart == chunks[0].CoreStart && first.CoreEnd == chunks[0].CoreEnd && first.Start == chunks[0].Start && first.Length == chunks[0].Length, "PlanCompletedChunk first chunk matches Plan");
            AudioChunk second = AudioChunker.PlanCompletedChunk(pcm, first.CoreEnd, 16000, 30.0, 0.25);
            Check(second.CoreStart == chunks[1].CoreStart && second.CoreEnd == chunks[1].CoreEnd && second.Start == chunks[1].Start && second.Length == chunks[1].Length, "PlanCompletedChunk second chunk matches Plan");
            AudioChunk tail = AudioChunker.PlanCompletedChunk(pcm, chunks[2].CoreStart, 16000, 30.0, 0.25);
            Check(tail.CoreEnd == pcm.Length && tail.Length == chunks[2].Length, "PlanCompletedChunk tail runs to the end");
            Check(first.SeamSilenceMs == 400 && second.SeamSilenceMs == 500 && tail.SeamSilenceMs == -1,
                "chunk plans report the measured quiet span at each non-final seam");

            float[] dips = new float[2000];
            for (int i = 0; i < dips.Length; i++) dips[i] = 0.15f;
            Array.Clear(dips, 200, 100);
            for (int i = 1000; i < 1400; i++) dips[i] = 0.02f;
            int silenceMs;
            Check(AudioChunker.FindQuietSplitWithSilence(dips, 0, 1900, 1000, out silenceMs) == 1200 && silenceMs == 400,
                "a 400 ms noisy-room pause wins over a quieter 100 ms dip");
            Check(AudioChunker.FindQuietSplitWithSilence(dips, 0, 800, 1000, out silenceMs) == 250 && silenceMs == 100,
                "fallback reports the measured short dip");
            Check(AudioChunker.FindQuietSplitWithSilence(new float[600], 0, 500, 1000, out silenceMs) == 300 && silenceMs == 600,
                "all-silence searches deterministically return the midpoint");
        }

        private static void TestLongRequestSeams()
        {
            int rate = TranscribeRequest.SampleRate;
            int max = TranscribeRequest.MaxSamples;
            int total = max + rate;
            int searchStart = max - rate / 8 - 5 * rate;
            short[] search16 = new short[total - searchStart];
            float[] pcm = new float[total];
            for (int i = 0; i < search16.Length; i++)
            {
                search16[i] = (short)(i >= rate && i < rate + 2 * rate / 5 ? 0 : 4096);
                pcm[searchStart + i] = search16[i] / 32768.0f;
            }
            Int16SegmentWriter source = delegate(Action<short[], int, int> emit)
            {
                // The planner reads only the search range. Mark the preceding samples with
                // a reused block and break the measured pause across two emitted segments.
                short[] block = new short[65536];
                for (int position = 0; position < searchStart; position += block.Length)
                    emit(block, 0, Math.Min(block.Length, searchStart - position));
                int cut = rate + rate / 10;
                emit(search16, 0, cut);
                emit(search16, cut, search16.Length - cut);
            };
            AudioChunk first = LocalTranscriber.PlanRequestChunk(pcm, null, total, 0);
            AudioChunk streamed = LocalTranscriber.PlanRequestChunk(null, source, total, 0);
            Check(first.CoreEnd == searchStart + 6 * rate / 5 && first.SeamSilenceMs == 400,
                "long float requests split at the midpoint of the measured pause");
            Check(streamed.CoreEnd == first.CoreEnd && streamed.Length == first.Length && streamed.SeamSilenceMs == 400,
                "segmented Int16 and float request plans agree");
            AudioChunk last = LocalTranscriber.PlanRequestChunk(null, source, total, streamed.CoreEnd);
            Check(first.Length <= max && last.Length <= max && first.Length - last.Start == rate / 4
                && last.CoreStart == first.CoreEnd && last.CoreEnd == total && last.SeamSilenceMs == -1,
                "request plans tile the take, share 250 ms and stay within the wire limit");
        }

        private static void TestJoin()
        {
            Check(TextJoin.Join("the quick brown", "brown fox") == "the quick brown fox", "one-word overlap");
            Check(TextJoin.Join("a b c", "b c d") == "a b c d", "two-word overlap");
            Check(TextJoin.Join("It was set to 4096.", "4096 instead of") == "It was set to 4096. instead of", "punctuation-insensitive overlap");
            Check(TextJoin.Join("one two", "Three four") == "one two Three four", "no overlap");
            Check(TextJoin.Join("", "x") == "x" && TextJoin.Join("x", " ") == "x", "empty sides");
            Check(TextJoin.Join("same", "same") == "same", "fully duplicated chunk");
            Check(TextJoin.Join("in terms of.", "Corrections", 80) == "in terms of corrections", "short seam heals an incomplete clause");
            Check(TextJoin.Join("dictation.", "and okay", 80) == "dictation and okay", "short seam heals a lowercase continuation");
            Check(TextJoin.Join("in terms of.", "terms of Corrections", 80) == "in terms of corrections",
                "healing looks at the first word after overlap deduplication");
            Check(TextJoin.Join("dictation.", "and okay", 500) == "dictation. and okay"
                && TextJoin.Join("dictation.", "and okay", 350) == "dictation. and okay"
                && TextJoin.Join("dictation.", "and okay", -1) == "dictation. and okay", "long or unmeasured pauses preserve periods");
            Check(TextJoin.Join("Yes.", "That works.", 80) == "Yes. That works.", "short seam preserves a complete sentence");
            Check(TextJoin.Join("Install Node.js.", "Then", 80) == "Install Node.js. Then"
                && TextJoin.Join("Version 2.0.", "That works.", 80) == "Version 2.0. That works."
                && TextJoin.Join("Version 2.0.", "and next", 80) == "Version 2.0. and next"
                && TextJoin.Join("Install Node.js.", "then", 80) == "Install Node.js. then", "versions and dotted identifiers are preserved");
            foreach (string abbreviation in new[] { "Dr.", "Mr.", "Mrs.", "Ms.", "etc.", "e.g.", "i.e.", "vs.", "U.S.", "Well...", "Really?", "Stop!" })
                Check(TextJoin.Join(abbreviation, "and then", 80) == abbreviation + " and then", "short seam preserves " + abbreviation);
            foreach (string next in new[] { "I", "API", "GPU", "Monday", "January,", "Node.js", "GetValue" })
                Check(TextJoin.Join("in terms of.", next, 80) == "in terms of. " + next, "short seam does not lowercase " + next);
        }

        private static void TestLeadingSilencePadding()
        {
            float[] pcm = new float[100];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = 0.5f;
            int prepended;
            Check(Object.ReferenceEquals(AsrWorker.ApplyLeadingSilencePadding(pcm, 16000, 0, true, out prepended), pcm)
                && prepended == 0, "zero padding leaves the input untouched");
            float[] padded = AsrWorker.ApplyLeadingSilencePadding(pcm, 16000, 100, false, out prepended);
            Check(prepended == 1600 && padded.Length == 1700 && padded.Take(prepended).All(delegate(float v) { return v == 0; })
                && padded.Skip(prepended).SequenceEqual(pcm), "100 ms padding adds silence without altering the source");
            float[] faded = AsrWorker.ApplyLeadingSilencePadding(pcm, 16000, 200, true, out prepended);
            Check(prepended == 3200 && faded.Length == 3300 && faded[3200] == 0 && faded[3240] == 0.25f
                && faded[3280] == 0.5f && pcm[0] == 0.5f, "200 ms padding optionally fades in the first 5 ms of a copy");

            AsrWord[] words = { Word(10, 50, "one"), Word(80, 160, "two"), Word(220, 400, "three") };
            AsrWord[] shifted = AsrWorker.ShiftWordTimestamps(words, -100);
            Check(shifted[0].StartMs == 0 && shifted[0].EndMs == 0 && shifted[1].StartMs == 0 && shifted[1].EndMs == 60
                && shifted[2].StartMs == 120 && shifted[2].EndMs == 300 && shifted[1].Text == "two" && words[1].StartMs == 80,
                "timestamp shifts subtract padding, clamp to zero and preserve the original words");
            shifted = AsrWorker.ShiftWordTimestamps(words, 100);
            Check(shifted[0].StartMs == 110 && shifted[0].EndMs == 150, "positive shifts are supported");
        }

        private static void TestRepetitionGuard()
        {
            RepetitionResult loop = RepetitionGuard.Check("So I went to the store. I went to the store, I went to the store I went to the store I went to the store and then");
            Check(loop.Suspect, "5-gram x4 is a loop");
            Check(loop.Text == "So I went to the store.", "loop truncated after first copy: " + loop.Text);
            Check(!RepetitionGuard.Check("the latency was like 300 milliseconds, which is, which is pretty good").Suspect, "natural repeat is fine");
            Check(!RepetitionGuard.Check("a b c a b c a b c d").Suspect, "three repeats is not a loop");
            Check(RepetitionGuard.Check("x y z x y z x y z x y z").Suspect, "3-gram x4 is a loop");
            Check(RepetitionGuard.Check("").Text == "", "empty text");
        }

        private static void TestWer()
        {
            Check(WordErrorRate.Compute("Hello world", "hello, world!") == 0, "normalised equal");
            Check(Math.Abs(WordErrorRate.Compute("a b c d", "a x c") - 0.5) < 1e-9, "1 sub + 1 del of 4");
            Check(WordErrorRate.Compute("Next.js on localhost:3000 with 16,000", "next js on localhost 3000 with 16000") == 0, "separators");
            Check(WordErrorRate.Compute("one two", "") == 1, "empty hypothesis");
        }

        private static void TestMemoryGate()
        {
            const ulong GB = 1024UL * 1024 * 1024;
            Check(MemoryGate.Check(16 * GB, 6 * GB, 2 * (long)GB, 88).Allowed, "75% projected is fine");
            MemoryGateResult tight = MemoryGate.Check(16 * GB, 2 * GB, (long)GB, 88);
            Check(!tight.Allowed && tight.ProjectedPercent > 93, "93.75% projected is refused");
            Check(!MemoryGate.Check(0, 0, 0, 90).Allowed, "unknown memory is refused");
            // Faked readings: a PC with 31.5 GB and shared graphics, and the 1.31 GiB model.
            ulong shared = 63 * GB / 2;
            long compact = (long)(1.31 * GB), needed = MemoryGate.EstimateLoadBytes(compact, AsrBackend.Vulkan, true);
            Func<ulong, double, MemoryGateResult> loadAt = delegate(ulong ram, double usedPercent)
            {
                return MemoryGate.Check(ram, (ulong)(ram * (100 - usedPercent) / 100), needed, 0);
            };
            Check(Math.Abs(loadAt(shared, 85).ProjectedPercent - 90.4) < 0.1, "the model adds 5.4% there: " + loadAt(shared, 85).Message);
            Check(loadAt(shared, 85).Allowed && loadAt(shared, 89.5).Allowed && !loadAt(shared, 90).Allowed, "it loads with up to 89.5% in use");
            Check(new LocalEngineConfig().MaxSystemRamPercent == 95 && MemoryGate.DefaultMaxSystemPercent == 95, "dictation and meetings load up to 95%");
            Check(AsrWorker.SpeakerLabelCeiling(0) == 90 && AsrWorker.SpeakerLabelCeiling(95) == 90 && AsrWorker.SpeakerLabelCeiling(80) == 80, "speaker labels keep to 90%");
            Check(!MemoryGate.Check(16 * GB, 16 * GB / 100 * 9, 0, 90).Allowed, "a limit of 90% is still 90%");
            // The guard leaves alone whatever the gate lets in, also once the model really runs (2092 MiB measured).
            foreach (ulong size in new[] { 8 * GB, 16 * GB, shared, 64 * GB })
                for (double used = 60; used < 100; used += 0.1)
                {
                    MemoryGateResult gate = loadAt(size, used);
                    double running = used + 100.0 * 2092 * 1024 * 1024 / size;
                    if (gate.Allowed) Check(running < MemoryGate.ExhaustedSystemMemoryPercent
                        && AsrWorker.EvaluateSystemPressure((int)running, false, true, 0, 0) == AsrWorker.SystemPressureAction.None, "a model loaded at " + used + "% stays loaded");
                    else Check(gate.ProjectedPercent > 90, "nothing that 90% let in is refused");
                }
            Check(MemoryGate.DefaultPrivateLimitMB(2352361856L) == 3584 && MemoryGate.DefaultPrivateLimitMB(527797280L) == 1536, "private limits");
            Check(MemoryGate.DefaultPrivateLimitMB(2352361856L, "cpu") == 3584 && MemoryGate.DefaultPrivateLimitMB(2352361856L, "vulkan") == 3584 + 2243 + 1024, "vulkan limit covers the WDDM mirror");
            // Strict budget: models <= 1.6 GiB (Cohere 2B Q4_K_M ~1.31 GiB) cap at 2304 MiB on CPU
            // and 3328 MiB on Vulkan (covers measured 2780 MiB WDDM private commit / 2092 MiB WS),
            // not the ~5.9 GiB the uncapped Vulkan mirror formula would allow.
            long q4Bytes = 1400000000L;
            Check(MemoryGate.MaxPrivateBytes(q4Bytes, AsrBackend.Vulkan, false) == 3328L * 1024 * 1024, "compact model Vulkan private cap is 3328 MiB");
            Check(MemoryGate.MaxPrivateBytes(q4Bytes, AsrBackend.Cpu, false) == 2304L * 1024 * 1024, "compact model CPU private cap is 2304 MiB");
            Check(MemoryGate.DefaultPrivateLimitMB(q4Bytes, "vulkan") == 3328, "default Vulkan limit is capped for compact models");
            Check(MemoryGate.MaxPrivateBytes(2352361856L, AsrBackend.Vulkan, false) == (3584L + 2243 + 1024) * 1024 * 1024, "large model keeps the mirror-aware limit");
            Check(MemoryGate.MaxPrivateBytes(527797280L, AsrBackend.Cpu, false) == 1536L * 1024 * 1024, "small model limit unchanged under the cap");
            Check(MemoryGate.IsCriticalSystemLoad(93) && MemoryGate.IsCriticalSystemLoad(100) && !MemoryGate.IsCriticalSystemLoad(92), "system RAM guard trips at >= 93%");
            int loadPercent = LocalMemory.SystemMemoryLoadPercent();
            Check(loadPercent >= 0 && loadPercent <= 100, "system memory load percent is readable: " + loadPercent);
            Check(MemoryGate.SystemMemoryLoadPercent() >= 0 && MemoryGate.SystemMemoryLoadPercent() <= 100, "MemoryGate.SystemMemoryLoadPercent forwards to GlobalMemoryStatusEx");
            Check(MemoryGate.EstimateLoadBytes(2352361856L, AsrBackend.Cpu) > MemoryGate.EstimateLoadBytes(2352361856L, AsrBackend.Vulkan), "CPU costs more RAM");
            Check(MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Vulkan, true) == 1073741824L + 384L * 1024 * 1024, "integrated Vulkan counts full weights against RAM");
            Check(MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Vulkan, false) == MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Vulkan), "discrete Vulkan estimate unchanged");
            Check(MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Cpu, true) == MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Cpu), "integrated flag does not change CPU estimate");
            ulong total, available;
            Check(LocalMemory.TryGetSystem(out total, out available) && total > available && available > 0, "system memory readable");
            Check(LocalMemory.PrivateBytes() > 0, "private bytes readable");
        }

        private static void TestIdlePolicy()
        {
            DateTime t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            AsrIdlePolicy policy = new AsrIdlePolicy(TimeSpan.FromMinutes(5), t0);
            Check(!policy.Expired(t0.AddMinutes(4.9)), "not idle yet");
            Check(policy.Expired(t0.AddMinutes(5)), "idle at 5 min");
            policy.Touch(t0.AddMinutes(4));
            Check(!policy.Expired(t0.AddMinutes(8.9)) && policy.Expired(t0.AddMinutes(9)), "touch restarts the clock");
            policy.Touch(t0);
            Check(policy.Expired(t0.AddMinutes(9)), "older touches are ignored");
            Check(!new AsrIdlePolicy(TimeSpan.Zero, t0).Expired(t0.AddDays(1)), "zero disables");
        }

        private static void TestVocabularyAndContract()
        {
            List<string> usable = VocabularyFilter.Usable(new[] { "Murmur", " kubectl ", "localhost:3000", "team@example.com", "", "Murmur", "GTX 1660 Ti" });
            Check(String.Join("|", usable.ToArray()) == "Murmur|kubectl|GTX 1660 Ti", "vocabulary filter: " + String.Join("|", usable.ToArray()));
            Check(TranscribeNative.CheckContract("{\"version\": \"0.6.0\", \"header_hash\": \"bbf5386cbd965136\"}") == null, "pinned contract accepted");
            Check(TranscribeNative.CheckContract("{\"version\": \"0.7.0\", \"header_hash\": \"bbf5386cbd965136\"}") != null, "other version refused");
            Check(TranscribeNative.CheckContract("{\"version\": \"0.6.0\", \"header_hash\": \"0000\"}") != null, "other header refused");
            Check(TranscribeNative.CheckContract("{}") != null, "empty contract refused");
        }

        private static void TestBenchStore()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-bench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                BenchStore store = new BenchStore(root);
                store.Put("gtx1660ti|32.0.15", "cohere-transcribe-2.0-Q8_0", AsrBackend.Vulkan, new BenchRecord { Status = "bad", Reason = "Garbled \"quote\" \\ path\nline2", LatencyMs = 3.5, LoadMs = 120.25, Wer = 0.75, CheckedUtc = "2026-12-10T14:00:00Z" });
                store.Put("gtx1660ti|32.0.15", "cohere-transcribe-2.0-Q8_0", AsrBackend.Cpu, new BenchRecord { Status = "ok", LatencyMs = 1500 });
                BenchStore again = new BenchStore(root);
                BenchRecord vk = again.Get("gtx1660ti|32.0.15", "cohere-transcribe-2.0-Q8_0", AsrBackend.Vulkan);
                Check(vk != null && vk.Status == "bad" && vk.Reason == "Garbled \"quote\" \\ path\nline2" && vk.LatencyMs == 3.5 && vk.LoadMs == 120.25 && vk.Wer == 0.75, "bench vulkan record with escapes");
                Check(again.Get("gtx1660ti|32.0.15", "cohere-transcribe-2.0-Q8_0", AsrBackend.Cpu).LatencyMs == 1500, "bench cpu record");
                Check(again.Get("other", "x", AsrBackend.Cpu) == null, "missing record");
                // Null or non-object values are absent (they used to be stored as null and throw in Get/Put).
                File.WriteAllText(Path.Combine(root, BenchStore.FileName),
                    "{\"hw\": null, \"n\": 3, \"k\": {\"m\": null, \"m2\": {\"vulkan\": null, \"x\": \"s\", \"cpu\": {\"Status\": \"ok\"}}}}");
                BenchStore nulls = new BenchStore(root);
                Check(nulls.Get("hw", "m", AsrBackend.Cpu) == null && nulls.Get("k", "m", AsrBackend.Cpu) == null
                    && nulls.Get("k", "m2", AsrBackend.Vulkan) == null && nulls.Get("k", "m2", AsrBackend.Cpu).Status == "ok", "null bench.json values read as absent");
                nulls.Put("hw", "m", AsrBackend.Vulkan, new BenchRecord { Status = "bad" });
                nulls.Put("k", "m", AsrBackend.Vulkan, new BenchRecord { Status = "bad" });
                Check(new BenchStore(root).Get("hw", "m", AsrBackend.Vulkan).Status == "bad"
                    && new BenchStore(root).Get("k", "m2", AsrBackend.Cpu).Status == "ok", "Put over null bench.json values");
                File.WriteAllText(Path.Combine(root, BenchStore.FileName), "{not json");
                Check(new BenchStore(root).Get("gtx1660ti|32.0.15", "cohere-transcribe-2.0-Q8_0", AsrBackend.Cpu) == null, "corrupt bench.json is ignored");

                DateTime now = DateTime.UtcNow;
                string eightDaysAgo = now.AddDays(-8).ToString("o", CultureInfo.InvariantCulture);
                string twoDaysAgo = now.AddDays(-2).ToString("o", CultureInfo.InvariantCulture);
                Check(BenchStore.IsBadExpired(new BenchRecord { Status = "bad", CheckedUtc = eightDaysAgo }, now), "bad record older than 7 days expires");
                Check(!BenchStore.IsBadExpired(new BenchRecord { Status = "bad", CheckedUtc = twoDaysAgo }, now), "recent bad record does not expire");
                Check(!BenchStore.IsBadExpired(new BenchRecord { Status = "bad" }, now), "missing CheckedUtc never expires");
                Check(!BenchStore.IsBadExpired(new BenchRecord { Status = "bad", CheckedUtc = "not-a-date" }, now), "unparseable CheckedUtc never expires");
                Check(!BenchStore.IsBadExpired(new BenchRecord { Status = "ok", CheckedUtc = eightDaysAgo }, now), "only bad records expire");
                Check(BenchStore.IsBadUnexpired(new BenchRecord { Status = "bad", CheckedUtc = twoDaysAgo }, now)
                    && !BenchStore.IsBadUnexpired(new BenchRecord { Status = "bad", CheckedUtc = eightDaysAgo }, now), "IsBadUnexpired mirrors expiry");
            }
            finally { Directory.Delete(root, true); }
        }

        // ---- Transcriber selection, model resolution and the tray-side controller ---------------

        private static void TestTranscriberPolicy()
        {
            float[] quiet = new float[16000];
            for (int i = 0; i < quiet.Length; i++) quiet[i] = 0.001f * (i % 2 == 0 ? 1 : -1);
            Check(!TranscriberPolicy.HasSound(quiet), "-60 dBFS is silence");
            Check(!TranscriberPolicy.HasSound(null) && !TranscriberPolicy.HasSound(new float[0]), "no audio is silence");
            quiet[8000] = 0.9f; quiet[8001] = -0.9f; quiet[8002] = 0.9f;
            Check(TranscriberPolicy.HasSound(quiet), "a loud 100 ms window counts");
            // Speech-level gate (-36 dBFS): room noise passes HasSound but must not count as speech.
            float[] roomNoise = new float[16000];
            for (int i = 0; i < roomNoise.Length; i++) roomNoise[i] = (float)(0.011 * Math.Sin(i * 0.05));
            Check(TranscriberPolicy.HasSound(roomNoise) && !TranscriberPolicy.HasSpeechLevelSound(roomNoise)
                && TranscriberPolicy.SpeechLevelSoundMs(roomNoise) == 0, "-45 dBFS room noise is sound but not speech-level");
            float[] loud = LoudSpeech(16000);
            Check(TranscriberPolicy.HasSpeechLevelSound(loud) && TranscriberPolicy.SpeechLevelSoundMs(loud) == 1000, "1 s at speech level counts 1000 ms");
            float[] burst100 = new float[16000];
            Array.Copy(LoudSpeech(1600), burst100, 1600);
            Check(!TranscriberPolicy.HasSpeechLevelSound(burst100) && TranscriberPolicy.SpeechLevelSoundMs(burst100) == 100, "a single 100 ms burst is below the 200 ms speech-level minimum");
            float[] clickOnly = new float[16000];
            clickOnly[0] = 0.9f; clickOnly[1] = -0.9f; clickOnly[2] = 0.9f;
            Check(!TranscriberPolicy.HasSpeechLevelSound(clickOnly), "a click alone is not speech-level");
            Check(!TranscriberPolicy.HasSpeechLevelSound(null) && TranscriberPolicy.SpeechLevelSoundMs(new float[0]) == 0, "no audio has no speech-level sound");
        }

        private static string LocalScratch()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-local-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static void Touch(string path, int bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[bytes]);
        }

        private static void TestModelScanAndRuntime()
        {
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                Touch(Path.Combine(models, "cohere-transcribe-2.0", "cohere-transcribe-2.0-Q8_0.gguf"), 300);
                Touch(Path.Combine(models, "cohere-transcribe-2.0-nano", "cohere-transcribe-2.0-nano-Q8_0.gguf"), 200);
                Touch(Path.Combine(models, "parakeet-unified-en-0.6b", "parakeet-unified-en-0.6b-Q8_0.gguf"), 100);
                Touch(Path.Combine(models, "silero-vad-v6.2-F32", "silero-vad-v6.2-F32.gguf"), 42);
                Touch(Path.Combine(models, "two", "a.gguf"), 10);
                Touch(Path.Combine(models, "two", "b.gguf"), 10);
                Touch(Path.Combine(models, "nested", "deeper", "c.gguf"), 10);
                Touch(Path.Combine(models, "onnx", "encoder.onnx"), 10);
                Touch(Path.Combine(models, ".deleting-0123", "parakeet-unified-en-0.6b-Q4_K_M.gguf"), 10);
                Touch(Path.Combine(models, ".import-0123", "whisper.gguf"), 10);
                IList<LocalModelInfo> found = LocalModels.Scan(models);
                Check(found.Count == 3, "one-gguf folders are models (imported, no .complete marker); others, store work folders and the Silero VAD model are skipped");
                Check(LocalModels.FindVadModelPath(models) == Path.Combine(models, "silero-vad-v6.2-F32", "silero-vad-v6.2-F32.gguf"), "Silero VAD path is found for the worker without being listed as an ASR model");
                Check(LocalModels.FindVadModelPath(Path.Combine(root, "missing")) == null && LocalModels.FindVadModelPath(null) == null, "no VAD model beside a missing/empty root");
                Check(found[0].Id == "cohere-transcribe-2.0-nano-Q8_0" && found[0].Tier == LocalModelTier.CohereNano && found[0].SizeBytes == 200, "nano id, tier, size");
                Check(found[1].Tier == LocalModelTier.Cohere2B && found[2].Tier == LocalModelTier.Parakeet, "2B and Parakeet tiers");
                Check(LocalModels.TierOf("whisper-small") == LocalModelTier.Other, "unknown family");
                Check(LocalModels.Scan(Path.Combine(root, "missing")).Count == 0 && LocalModels.Scan(null).Count == 0, "missing root is empty");

                string fakeAppData = Path.Combine(root, "appdata");
                Check(LocalRuntime.Resolve(null, models, fakeAppData) == null, "no runtime anywhere");

                // Parent-directory fallback MUST be removed (runtime beside models root is NOT resolved).
                string parentPlatform = Path.Combine(root, "runtime", LocalRuntime.FolderName, "transcribe-native-windows-x86_64-cpu-vulkan");
                Touch(Path.Combine(parentPlatform, "transcribe.dll"), 1);
                Directory.CreateDirectory(Path.Combine(root, "runtime", LocalRuntime.FolderName, "ref"));
                Check(LocalRuntime.Resolve(null, models, fakeAppData) == null, "parent-directory fallback must be removed");

                // Resolution order: explicit -> <models>\runtime\transcribe-cpp-0.6.0 -> %LOCALAPPDATA%\Murmur\runtime\transcribe-cpp-0.6.0.
                string appDataPlatform = Path.Combine(fakeAppData, "Murmur", "runtime", LocalRuntime.FolderName, "transcribe-native-windows-x86_64-cpu-vulkan");
                Touch(Path.Combine(appDataPlatform, "transcribe.dll"), 1);
                Check(LocalRuntime.Resolve(null, models, fakeAppData) == appDataPlatform, "falls back to LocalAppData runtime when models runtime is absent");

                string inside = Path.Combine(models, "runtime", LocalRuntime.FolderName);
                Touch(Path.Combine(inside, "transcribe.dll"), 1);
                Check(LocalRuntime.Resolve(null, models, fakeAppData) == inside, "<models>\\runtime\\transcribe-cpp-0.6.0 wins over LocalAppData");

                Check(LocalRuntime.Resolve(Path.Combine(root, "runtime", LocalRuntime.FolderName), models, fakeAppData) == parentPlatform, "configured folder wins over defaults");
                Check(LocalRuntime.Resolve(Path.Combine(root, "nowhere"), models, fakeAppData) == null, "a configured folder never falls back");

                // Reject relative, drive-relative, root-relative, UNC, extended, and device paths.
                Check(LocalRuntime.Resolve("relative\\path", models, fakeAppData) == null, "relative runtime refused");
                Check(LocalRuntime.Resolve("C:relative", models, fakeAppData) == null, "drive-relative runtime refused");
                Check(LocalRuntime.Resolve("\\root-relative", models, fakeAppData) == null, "root-relative runtime refused");
                Check(LocalRuntime.Resolve(@"\\server\share\runtime", models, fakeAppData) == null, "UNC runtime refused");
                Check(LocalRuntime.Resolve("//server/share/runtime", models, fakeAppData) == null, "forward-slash UNC runtime refused");
                Check(LocalRuntime.Resolve(@"\\?\" + inside, models, fakeAppData) == null, "extended device path refused");
                Check(LocalRuntime.Resolve(@"\\.\" + inside, models, fakeAppData) == null, "Win32 device path refused");

                Touch(Path.Combine(root, "runtime", LocalRuntime.FolderName, "second", "transcribe.dll"), 1);
                Check(LocalRuntime.Resolve(Path.Combine(root, "runtime", LocalRuntime.FolderName), null, fakeAppData) == null, "two candidate subfolders are ambiguous");
                Check(LocalModels.Scan(models).Count == 3, "the runtime folder is not a model");

                // Reject reparse points (direct junction, junction ancestor, and junction platform subfolder).
                string realTarget = Path.Combine(root, "real-target");
                Touch(Path.Combine(realTarget, "transcribe.dll"), 1);
                Touch(Path.Combine(realTarget, "sub", "transcribe.dll"), 1);
                string junction = Path.Combine(root, "runtime-junction");
                string parentWithJunctionChild = Path.Combine(root, "junction-holder");
                Directory.CreateDirectory(parentWithJunctionChild);
                string childJunction = Path.Combine(parentWithJunctionChild, "platform-link");
                CreateJunction(junction, realTarget);
                CreateJunction(childJunction, realTarget);
                try
                {
                    Check(LocalRuntime.Resolve(junction, null, null) == null, "direct reparse-point runtime rejected");
                    Check(LocalRuntime.Resolve(Path.Combine(junction, "sub"), null, null) == null, "ancestor reparse-point runtime rejected");
                    Check(LocalRuntime.Resolve(parentWithJunctionChild, null, null) == null, "reparse-point platform subfolder rejected");
                }
                finally
                {
                    if (Directory.Exists(childJunction)) Directory.Delete(childJunction, false);
                    if (Directory.Exists(junction)) Directory.Delete(junction, false);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void CreateJunction(string linkPath, string targetPath)
        {
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + linkPath + "\" \"" + targetPath + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit(5000);
                Check(p.ExitCode == 0, "mklink /J failed: " + p.StandardError.ReadToEnd());
            }
        }

        private static HelloReply ProbeRealWorkerHello(string runtimeDir)
        {
            string name = "murmur-asr-sec-" + Guid.NewGuid().ToString("N");
            using (NamedPipeServerStream pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None))
            {
                ProcessStartInfo start = new ProcessStartInfo(self, "--asr-worker " + name);
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.RedirectStandardError = true;
                start.RedirectStandardOutput = true;
                using (Process process = Process.Start(start))
                {
                    process.ErrorDataReceived += delegate { };
                    process.OutputDataReceived += delegate { };
                    process.BeginErrorReadLine();
                    process.BeginOutputReadLine();
                    pipe.WaitForConnection();
                    FrameIo.Write(pipe, new HelloRequest { ProtocolVersion = HelloRequest.CurrentVersion, RuntimeDirectory = runtimeDir, IdleExitSeconds = 60 }.Encode());
                    HelloReply reply = HelloReply.Decode(FrameIo.Read(pipe));
                    FrameIo.Write(pipe, SimpleRequest.Empty(MessageType.Shutdown));
                    FrameIo.Read(pipe);
                    Check(process.WaitForExit(5000), "real worker exited cleanly after shutdown");
                    return reply;
                }
            }
        }

        private static void TestRuntimeSecurityOffline()
        {
            // Manifest sanity check: all 14 files from transcribe.cpp 0.6.0 windows-x86_64-cpu-vulkan.
            Check(RuntimeSecurity.PinnedFiles.Length == 14, "expected 14 pinned runtime files");
            for (int i = 0; i < RuntimeSecurity.PinnedFiles.Length; i++)
            {
                PinnedRuntimeFile pin = RuntimeSecurity.PinnedFiles[i];
                Check(pin.SizeBytes > 0 && pin.Sha256 != null && pin.Sha256.Length == 64, "valid pin entry for " + pin.Name);
            }

            string root = LocalScratch();
            try
            {
                string dir = Path.Combine(root, "fake-runtime");
                Directory.CreateDirectory(dir);
                VerifiedRuntimeLock locked;

                // Missing files refused.
                Touch(Path.Combine(dir, "transcribe.dll"), 16);
                string missing = RuntimeSecurity.VerifyAndLock(dir, out locked);
                Check(missing != null && missing.Contains(RuntimeSecurity.VerificationFailedMessage) && locked == null, "missing runtime files refused: " + missing);

                // Wrong size / mismatched hash refused.
                for (int i = 0; i < RuntimeSecurity.PinnedFiles.Length; i++)
                    Touch(Path.Combine(dir, RuntimeSecurity.PinnedFiles[i].Name), 16);
                string mismatch = RuntimeSecurity.VerifyAndLock(dir, out locked);
                Check(mismatch != null && mismatch.Contains(RuntimeSecurity.VerificationFailedMessage) && locked == null, "mismatched runtime files refused: " + mismatch);

                // Unexpected DLL refused.
                Touch(Path.Combine(dir, "evil.dll"), 16);
                string extra = RuntimeSecurity.CheckNoUnexpectedDlls(dir);
                Check(extra != null && extra.Contains(RuntimeSecurity.VerificationFailedMessage), "unexpected DLL refused: " + extra);
                File.Delete(Path.Combine(dir, "evil.dll"));

                // Real worker refuses tampered/missing synthetic directory over IPC.
                HelloReply reply = ProbeRealWorkerHello(dir);
                Check(reply.Error == AsrError.RuntimeVerificationFailed
                    && reply.Message.Contains(RuntimeSecurity.VerificationFailedMessage),
                    "real worker refuses unverified runtime: " + reply.Error + " " + reply.Message);

                // Reparse point refused by VerifyAndLock and real worker.
                string junction = Path.Combine(root, "sec-junction");
                CreateJunction(junction, dir);
                try
                {
                    string repErr = RuntimeSecurity.VerifyAndLock(junction, out locked);
                    Check(repErr != null && repErr.Contains(RuntimeSecurity.VerificationFailedMessage) && locked == null, "VerifyAndLock refuses reparse point");
                    HelloReply repReply = ProbeRealWorkerHello(junction);
                    Check(repReply.Error == AsrError.RuntimeVerificationFailed, "real worker refuses reparse point: " + repReply.Error);
                }
                finally { if (Directory.Exists(junction)) Directory.Delete(junction, false); }

                // UNC path refused by VerifyAndLock.
                string uncErr = RuntimeSecurity.VerifyAndLock(@"\\server\share\runtime", out locked);
                Check(uncErr != null && uncErr.Contains(RuntimeSecurity.VerificationFailedMessage), "VerifyAndLock refuses UNC path");

                // Fail-closed DACL check: tight ACL -> null; writable by Authenticated Users -> refusal.
                string aclDir = Path.Combine(root, "acl-test");
                Directory.CreateDirectory(aclDir);
                DirectorySecurity tight = new DirectorySecurity();
                tight.SetAccessRuleProtection(true, false);
                SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User;
                SecurityIdentifier systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                SecurityIdentifier adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                SecurityIdentifier authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                SecurityIdentifier usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
                tight.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                tight.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                tight.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(aclDir, tight);
                Touch(Path.Combine(aclDir, "transcribe.dll"), 4);
                Check(RuntimeSecurity.CheckDirectoryAcl(aclDir) == null, "tight ACL passes");

                // Read-only for Users is still tight (no write rights).
                tight.AddAccessRule(new FileSystemAccessRule(usersSid, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(aclDir, tight);
                Check(RuntimeSecurity.CheckDirectoryAcl(aclDir) == null, "read-only Users ACL passes");

                // TrustedInstaller may write (it owns Windows system files).
                SecurityIdentifier trustedInstaller = new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
                tight.AddAccessRule(new FileSystemAccessRule(trustedInstaller, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(aclDir, tight);
                Check(RuntimeSecurity.CheckDirectoryAcl(aclDir) == null, "TrustedInstaller write access passes");

                // Granting Modify to Authenticated Users is refused, with advice on how to fix it.
                tight.AddAccessRule(new FileSystemAccessRule(authUsersSid, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.SetAccessControl(aclDir, tight);
                string aclRefusal = RuntimeSecurity.CheckDirectoryAcl(aclDir);
                Check(aclRefusal != null && aclRefusal.StartsWith(RuntimeSecurity.VerificationFailedMessage, StringComparison.Ordinal)
                    && aclRefusal.Contains("can be changed by other users") && aclRefusal.Contains("Download the best for this PC"),
                    "permissive ACL is refused: " + aclRefusal);
                Check(RuntimeSecurity.CheckDirectoryAcl(Path.Combine(root, "no-such-folder")) != null, "an uncheckable folder is refused");
            }
            finally { Directory.Delete(root, true); }
        }

        private static void CreatePrivateDirectory(string path)
        {
            DirectorySecurity security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (SecurityIdentifier sid in new[] { WindowsIdentity.GetCurrent().User,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(path, security);
        }

        private static void TestRuntimeCopyVerification()
        {
            string source = Environment.GetEnvironmentVariable("MURMUR_ASR_RUNTIME")
                ?? @"D:\murmur-dev\runtime\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan";
            if (!Directory.Exists(source) || !File.Exists(Path.Combine(source, "transcribe.dll"))) return;

            string tempRoot = Directory.Exists(@"D:\murmur-dev") ? @"D:\murmur-dev\tmp" : Path.GetTempPath();
            string copyDir = Path.Combine(tempRoot, "runtime-test-" + Guid.NewGuid().ToString("N"));   // unique: parallel test runs share tempRoot
            if (Directory.Exists(copyDir)) Directory.Delete(copyDir, true);
            CreatePrivateDirectory(copyDir);   // the worker refuses a runtime other users can write
            string modelsDir = Path.Combine(tempRoot, "runtime-test-models-" + Guid.NewGuid().ToString("N"));
            try
            {
                // Copy only the 14 pinned runtime files (read-only from source; never touch real runtime folder).
                for (int i = 0; i < RuntimeSecurity.PinnedFiles.Length; i++)
                {
                    string name = RuntimeSecurity.PinnedFiles[i].Name;
                    File.Copy(Path.Combine(source, name), Path.Combine(copyDir, name), true);
                }

                // 1. Correct copy passes verification and loads in a real --asr-worker process.
                Check(RuntimeSecurity.QuickCheckLayout(copyDir) == null, "correct copy passes QuickCheckLayout");
                VerifiedRuntimeLock locked;
                string verifyErr = RuntimeSecurity.VerifyAndLock(copyDir, out locked);
                Check(verifyErr == null && locked != null, "correct copy passes VerifyAndLock: " + verifyErr);
                locked.Dispose();

                HelloReply good = ProbeRealWorkerHello(copyDir);
                Check(good.Error == AsrError.Ok && good.RuntimeVersion == TranscribeNative.PinnedVersion,
                    "real worker accepts verified runtime copy: " + good.Error + " " + good.Message);

                // 1b. The same verified files in a folder other users can write -> refused before any DLL loads.
                DirectorySecurity open = Directory.GetAccessControl(copyDir);
                FileSystemAccessRule authUsersModify = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
                open.AddAccessRule(authUsersModify);
                Directory.SetAccessControl(copyDir, open);
                HelloReply writable = ProbeRealWorkerHello(copyDir);
                Check(writable.Error == AsrError.RuntimeVerificationFailed && writable.Message.Contains("can be changed by other users")
                    && writable.Message.Contains("Download the best for this PC"),
                    "real worker refuses a runtime folder other users can write: " + writable.Error + " " + writable.Message);
                open.RemoveAccessRule(authUsersModify);
                Directory.SetAccessControl(copyDir, open);
                Check(RuntimeSecurity.CheckDirectoryAcl(copyDir) == null, "private again after removing the rule");

                // 2. Flip 1 byte in transcribe.dll (same file size) -> worker refuses to load;
                //    LocalTranscriber reports failure and marks local unavailable for Auto mode.
                string copyDll = Path.Combine(copyDir, "transcribe.dll");
                byte[] originalDll = File.ReadAllBytes(copyDll);
                byte[] tamperedDll = (byte[])originalDll.Clone();
                tamperedDll[tamperedDll.Length / 2] ^= 0x01;
                File.WriteAllBytes(copyDll, tamperedDll);

                HelloReply badCore = ProbeRealWorkerHello(copyDir);
                Check(badCore.Error == AsrError.RuntimeVerificationFailed
                    && badCore.Message.Contains(RuntimeSecurity.VerificationFailedMessage),
                    "1-byte tampered transcribe.dll refused: " + badCore.Error + " " + badCore.Message);

                Touch(Path.Combine(modelsDir, "dummy", "cohere-transcribe-2.0-nano-Q8_0.gguf"), 1024);
                LocalEngineConfig cfg = new LocalEngineConfig();
                cfg.WorkerPath = self;
                cfg.WorkerArguments = new[] { "--asr-worker" };
                cfg.ModelsRoot = modelsDir;
                cfg.RuntimeDirectory = copyDir;
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(false, -1); }))
                {
                    local.Configure(cfg);
                    float[] speech = new float[16000];
                    for (int i = 0; i < speech.Length; i++) speech[i] = 0.2f * (float)Math.Sin(i * 0.05);
                    LocalOutcome outcome = local.Transcribe(speech, null);
                    Check(!outcome.Ok && outcome.Error == AsrError.RuntimeVerificationFailed
                        && outcome.Message.Contains(RuntimeSecurity.VerificationFailedMessage),
                        "LocalTranscriber refuses tampered runtime: " + outcome.Error + " " + outcome.Message);
                    string why;
                    bool ready = local.IsReady(out why);
                    Check(!ready && why != null && why.Contains(RuntimeSecurity.VerificationFailedMessage),
                        "LocalTranscriber marks local unavailable after verification failure: " + why);
                }
                File.WriteAllBytes(copyDll, originalDll);

                // 3. Flip 1 byte in a backend DLL (ggml-cpu-x64.dll) -> worker refuses to load.
                string copyCpu = Path.Combine(copyDir, "ggml-cpu-x64.dll");
                byte[] originalCpu = File.ReadAllBytes(copyCpu);
                byte[] tamperedCpu = (byte[])originalCpu.Clone();
                tamperedCpu[tamperedCpu.Length / 2] ^= 0x01;
                File.WriteAllBytes(copyCpu, tamperedCpu);
                HelloReply badBackend = ProbeRealWorkerHello(copyDir);
                Check(badBackend.Error == AsrError.RuntimeVerificationFailed
                    && badBackend.Message.Contains(RuntimeSecurity.VerificationFailedMessage),
                    "1-byte tampered backend DLL refused: " + badBackend.Error + " " + badBackend.Message);
                File.WriteAllBytes(copyCpu, originalCpu);

                // 4. Planted extra DLL -> worker refuses to load.
                string planted = Path.Combine(copyDir, "ggml-cpu-evil.dll");
                File.WriteAllBytes(planted, new byte[] { 0x4D, 0x5A });
                HelloReply plantedReply = ProbeRealWorkerHello(copyDir);
                Check(plantedReply.Error == AsrError.RuntimeVerificationFailed
                    && plantedReply.Message.Contains(RuntimeSecurity.VerificationFailedMessage),
                    "extra planted DLL refused: " + plantedReply.Error + " " + plantedReply.Message);
                File.Delete(planted);

                // 5. Missing file -> worker refuses to load.
                File.Delete(Path.Combine(copyDir, "ggml-cpu-sse42.dll"));
                HelloReply missingReply = ProbeRealWorkerHello(copyDir);
                Check(missingReply.Error == AsrError.RuntimeVerificationFailed
                    && missingReply.Message.Contains(RuntimeSecurity.VerificationFailedMessage),
                    "missing backend DLL refused: " + missingReply.Error + " " + missingReply.Message);
            }
            finally
            {
                try { if (Directory.Exists(copyDir)) Directory.Delete(copyDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                try { if (Directory.Exists(modelsDir)) Directory.Delete(modelsDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static LocalModelInfo Model(string id, long size)
        {
            return new LocalModelInfo { Id = id, FilePath = "C:\\m\\" + id + ".gguf", SizeBytes = size, Tier = LocalModels.TierOf(id) };
        }

        private static LocalHardwareFacts Gpu(bool vulkan, long freeMiB)
        {
            return new LocalHardwareFacts { Known = true, VulkanUsable = vulkan, FreeVramMiB = freeMiB, Key = "test" };
        }

        private static void TestModelResolver()
        {
            const long MiB = 1024L * 1024L;
            LocalModelInfo big = Model("cohere-transcribe-2.0-Q8_0", 2400 * MiB), bigQ4 = Model("cohere-transcribe-2.0-Q4_K_M", 1450 * MiB),
                nano = Model("cohere-transcribe-2.0-nano-Q8_0", 990 * MiB),
                nanoQ4 = Model("cohere-transcribe-2.0-nano-Q4_K_M", 610 * MiB), para = Model("parakeet-unified-en-0.6b-Q8_0", 730 * MiB);
            List<LocalModelInfo> all = new List<LocalModelInfo> { para, nanoQ4, big, nano, bigQ4 };
            Func<LocalPlan, string, AsrBackend, bool> is_ = delegate(LocalPlan p, string id, AsrBackend b) { return p != null && p.Model.Id == id && p.Backend == b; };
            // The legacy 5-arg overload delegates to Auto with unknown RAM stats: the compact
            // 2B Q4_K_M wins on Vulkan whenever Vulkan is usable.
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 6000), null), bigQ4.Id, AsrBackend.Vulkan), "Auto: dGPU -> compact 2B Q4_K_M on Vulkan");
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 3000), null), bigQ4.Id, AsrBackend.Vulkan), "Auto: compact 2B needs no 4 GB VRAM gate (RAM gate applies)");
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 1000), null), bigQ4.Id, AsrBackend.Vulkan), "Auto: Vulkan usable -> compact 2B Q4_K_M");
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(false, -1), null), nano.Id, AsrBackend.Cpu), "CPU only -> Nano on CPU");
            Check(is_(LocalModelResolver.Resolve(all, "", null, null, null), bigQ4.Id, AsrBackend.Vulkan), "unknown hardware -> compact 2B, try Vulkan (worker falls back)");
            Func<string, bool> bigQ4Bad = delegate(string id) { return id == bigQ4.Id; };
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 6000), bigQ4Bad), nano.Id, AsrBackend.Vulkan), "compact 2B Vulkan marked bad -> Nano");
            Func<string, bool> allBad = delegate(string id) { return true; };
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 6000), allBad), nano.Id, AsrBackend.Cpu), "Vulkan bad everywhere -> CPU");
            Check(is_(LocalModelResolver.Resolve(all, null, AsrBackend.Cpu, Gpu(true, 6000), null), nano.Id, AsrBackend.Cpu), "forced CPU never picks 2B in Auto");
            Check(is_(LocalModelResolver.Resolve(all, null, AsrBackend.Vulkan, Gpu(true, 6000), allBad), bigQ4.Id, AsrBackend.Vulkan), "forced Vulkan ignores bench");
            Check(is_(LocalModelResolver.Resolve(new List<LocalModelInfo> { para }, null, null, Gpu(true, 6000), null), para.Id, AsrBackend.Vulkan), "only Parakeet installed");
            Check(is_(LocalModelResolver.Resolve(new List<LocalModelInfo> { big }, null, null, Gpu(false, -1), null), big.Id, AsrBackend.Cpu), "only 2B Q8_0, no GPU -> 2B on CPU");
            LocalPlan chosen = LocalModelResolver.Resolve(all, "PARAKEET-unified-en-0.6b-Q8_0", null, Gpu(false, -1), null);
            Check(is_(chosen, para.Id, AsrBackend.Cpu) && chosen.Reason == "chosen in Settings", "chosen model wins (case-insensitive)");
            Check(is_(LocalModelResolver.Resolve(all, big.Id, AsrBackend.Cpu, Gpu(true, 6000), null), big.Id, AsrBackend.Cpu), "chosen model + forced backend");
            LocalPlan missing = LocalModelResolver.Resolve(all, "deleted-model", null, Gpu(true, 6000), null);
            Check(is_(missing, bigQ4.Id, AsrBackend.Vulkan) && missing.Reason.StartsWith("chosen model not found"), "missing chosen model falls back to the recommendation");
            Check(LocalModelResolver.Resolve(new List<LocalModelInfo>(), null, null, null, null) == null && LocalModelResolver.Resolve(null, null, null, null, null) == null, "nothing installed");
        }

        // Which model Auto takes on PCs with the compact 2B and nano, by RAM use (the loaded model included).
        private static void TestAutoUnderMemoryPressure()
        {
            const double GiB = 1024.0 * 1024 * 1024;
            LocalModelInfo good = Model("cohere-transcribe-2.0-Q4_K_M", (long)(1.31 * GiB)), small = Model("cohere-transcribe-2.0-nano-Q8_0", (long)(0.97 * GiB)),
                q8 = Model("cohere-transcribe-2.0-Q8_0", 2352361856L);
            List<LocalModelInfo> both = new List<LocalModelInfo> { good, small };
            LocalHardwareFacts shared = new LocalHardwareFacts { Known = true, VulkanUsable = true, IntegratedGpu = true, FreeVramMiB = 8192, Key = "test" };
            Func<IList<LocalModelInfo>, LocalHardwareFacts, double, double, LocalModelInfo, bool, LocalPlan> auto = delegate(IList<LocalModelInfo> installed,
                LocalHardwareFacts facts, double ramGiB, double used, LocalModelInfo resident, bool keepSmaller)
            {
                ulong total = (ulong)(ramGiB * GiB);
                return LocalModelResolver.Resolve(installed, "", null, facts, null, LocalModelPreset.Auto, (ulong)(total * (100 - used) / 100), total,
                    resident == null ? null : resident.Id, 0, keepSmaller);
            };
            // RAM in GiB, use in percent, and what Auto takes with nothing loaded and with nano loaded.
            object[][] cases =
            {
                new object[] { 31.5, 80, good }, new object[] { 31.5, 86, good }, new object[] { 31.5, 89, good }, new object[] { 31.5, 92, small },
                new object[] { 16.0, 80, good }, new object[] { 16.0, 86, small }, new object[] { 16.0, 92, small },
                new object[] { 8.0, 70, good }, new object[] { 8.0, 80, small }, new object[] { 8.0, 86, small }
            };
            foreach (object[] c in cases)
            {
                double ram = (double)c[0], used = (int)c[1];
                string at = ram + " GB at " + used + "%";
                foreach (LocalModelInfo resident in new[] { null, small })
                {
                    LocalPlan plan = auto(both, shared, ram, used, resident, false);
                    Check(plan.Model == c[2] && plan.Backend == AsrBackend.Vulkan && plan.ShortOfMemory == (c[2] == small), at + ": " + plan.Model.Id);
                    ulong total = (ulong)(ram * GiB);
                    Check(plan.Model == small || MemoryGate.Check(total, (ulong)(total * (100 - used) / 100),
                        MemoryGate.EstimateLoadBytes(good.SizeBytes, AsrBackend.Vulkan, true), 0).Allowed, at + ": the load gate lets the choice in");
                    Check(auto(both, shared, ram, used, resident, true).Model == small, at + ": within a take that began with nano, nano stays");
                }
                foreach (bool keep in new[] { false, true })
                    Check(auto(both, shared, ram, used, good, keep).Model == good && auto(both, shared, ram, 99, good, keep).Model == good, at + ": a loaded good model stays");
            }
            // 17 GB, GTX 1660 Ti: the only model, on the card, whatever the RAM use is.
            foreach (int used in new[] { 80, 86, 89, 92 })
                foreach (LocalModelInfo resident in new[] { null, q8 })
                {
                    LocalPlan plan = auto(new List<LocalModelInfo> { q8 }, Gpu(true, 5800), 15.9, used, resident, false);
                    Check(plan.Model == q8 && plan.Backend == AsrBackend.Vulkan && !plan.ShortOfMemory, "home PC at " + used + "%");
                }
        }

        // The same in a real worker process, with faked RAM readings on both sides.
        private static void TestAutoStaysWithItsModel()
        {
            const string good = "cohere-transcribe-2.0-Q4_K_M", small = "cohere-transcribe-2.0-nano-Q8_0";
            const ulong GiB = 1024UL * 1024 * 1024;
            string root = LocalScratch(), percent = Path.Combine(root, "percent");
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                File.Delete(Path.Combine(models, "m", "fake-model.gguf"));
                Touch(Path.Combine(models, "a", good + ".gguf"), 1024);
                Touch(Path.Combine(models, "b", small + ".gguf"), 1024);
                LocalHardwareFacts facts = new LocalHardwareFacts { Known = true, VulkanUsable = true, IntegratedGpu = true, FreeVramMiB = 8192, Key = "test" };
                using (LocalTranscriber local = new LocalTranscriber(delegate { return facts; }))
                {
                    int used = 0;
                    Action<int> ram = delegate(int value) { used = value; File.WriteAllText(percent, value.ToString(CultureInfo.InvariantCulture)); };
                    local.SystemMemory = delegate(out ulong total, out ulong available) { total = 8 * GiB; available = total * (ulong)(100 - used) / 100; return true; };
                    LocalEngineConfig config = FakeLocalConfig("pressure", models);
                    config.WorkerArguments = new[] { "--fake-worker", "pressure", percent };
                    local.Configure(config);
                    int loads = 0;
                    local.Diagnostic += delegate(string line) { if (line.StartsWith("Local model ", StringComparison.Ordinal)) loads++; };
                    short[] speech = FloatsToInt16(LoudSpeech(16000));
                    Action<string, string> takes = delegate(string model, string what)
                    {
                        LocalOutcome one = local.Transcribe(LoudSpeech(16000), null), two = local.TranscribeInt16(speech, 0, speech.Length, null);
                        Check(one.Ok && one.ModelId == model && two.Ok && two.ModelId == model && !two.RetriedOnCpu,
                            what + ": " + one.ModelId + " " + one.Error + " " + one.Message + ", " + two.ModelId + " " + two.Error);
                    };
                    ram(80);
                    takes(good, "with enough memory Auto takes the good model");
                    ram(96);
                    local.StartNewJob();
                    takes(good, "and keeps it at 96%");
                    Check(loads == 1, "without another load: " + loads);
                    ram(98);
                    Thread.Sleep(6500);   // the memory guard unloads the idle model and tells nobody
                    ram(94);
                    takes(small, "a refused reload gives the audio to the small model");
                    ram(60);
                    loads = 0;
                    takes(small, "which stays for the rest of the take or meeting");
                    Check(loads == 0, "without a load: " + loads);
                    local.StartNewJob();
                    takes(good, "the next one goes back to the good model");
                    for (int i = 0; i < 6; i++)
                    {
                        ram(i % 2 == 0 ? 94 : 60);
                        local.StartNewJob();
                        takes(good, "RAM around the limit changes nothing");
                    }
                    Check(loads == 1, "one load for all of it: " + loads);
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private static void TestModelPresets()
        {
            const long MiB = 1024L * 1024L;
            const ulong GiB = 1024UL * 1024 * 1024;
            LocalModelInfo bigQ8 = Model("cohere-transcribe-2.0-Q8_0", 2400 * MiB), bigQ4 = Model("cohere-transcribe-2.0-Q4_K_M", 1450 * MiB),
                nanoQ8 = Model("cohere-transcribe-2.0-nano-Q8_0", 990 * MiB), nanoQ4 = Model("cohere-transcribe-2.0-nano-Q4_K_M", 610 * MiB),
                paraStream = Model("parakeet-unified-en-0.6b-Q8_0", 730 * MiB), nemoStream = Model("nemotron-speech-streaming-en-0.6b-Q4_K_M", 650 * MiB),
                other = Model("whisper-large-v3-turbo", 500 * MiB);
            List<LocalModelInfo> all = new List<LocalModelInfo> { other, nanoQ4, bigQ8, nemoStream, nanoQ8, paraStream, bigQ4 };
            List<LocalModelInfo> noBigQ4 = new List<LocalModelInfo> { bigQ8, nanoQ8, paraStream };
            List<LocalModelInfo> noStreamers = new List<LocalModelInfo> { bigQ8, bigQ4, nanoQ8, other };
            LocalHardwareFacts integrated = new LocalHardwareFacts { Known = true, VulkanUsable = true, IntegratedGpu = true, FreeVramMiB = 8192, Key = "test" };
            ulong healthyAvail = 24 * GiB, healthyTotal = 32 * GiB, tightAvail = 1 * GiB, tightTotal = 16 * GiB;
            Func<LocalPlan, string, AsrBackend, bool> is_ = delegate(LocalPlan p, string id, AsrBackend b) { return p != null && p.Model.Id == id && p.Backend == b; };

            Check(new LocalEngineConfig().Preset == LocalModelPreset.Auto, "Preset defaults to Auto");

            // Auto: compact 2B Q4_K_M on Vulkan when RAM allows (discrete and integrated alike).
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto, healthyAvail, healthyTotal), bigQ4.Id, AsrBackend.Vulkan), "Auto + healthy RAM -> 2B Q4_K_M");
            Check(is_(LocalModelResolver.Resolve(all, "", null, integrated, null, LocalModelPreset.Auto, healthyAvail, healthyTotal), bigQ4.Id, AsrBackend.Vulkan), "Auto + integrated GPU + healthy RAM -> 2B Q4_K_M");
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto, tightAvail, tightTotal), nanoQ8.Id, AsrBackend.Vulkan), "Auto + tight RAM (over the load gate) -> Nano Q8_0");
            Check(is_(LocalModelResolver.Resolve(all, "", null, integrated, null, LocalModelPreset.Auto, tightAvail, tightTotal), nanoQ8.Id, AsrBackend.Vulkan), "Auto + integrated + tight RAM -> Nano Q8_0");
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(false, -1), null, LocalModelPreset.Auto, healthyAvail, healthyTotal), nanoQ8.Id, AsrBackend.Cpu), "Auto + no Vulkan -> Nano on CPU");
            Check(is_(LocalModelResolver.Resolve(noBigQ4, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto, healthyAvail, healthyTotal), nanoQ8.Id, AsrBackend.Vulkan), "Auto + no compact 2B installed -> Nano before 2B Q8_0");
            Check(is_(LocalModelResolver.Resolve(all, "", AsrBackend.Cpu, Gpu(true, 6000), null, LocalModelPreset.Auto, healthyAvail, healthyTotal), nanoQ8.Id, AsrBackend.Cpu), "Auto + forced CPU -> Nano on CPU");
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto), bigQ4.Id, AsrBackend.Vulkan), "Auto + unknown RAM stats -> compact 2B (worker gate still applies)");

            // Fastest: streaming-native first, then Nano -> Parakeet -> Other -> 2B.
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(true, 6000), null, LocalModelPreset.Fastest), paraStream.Id, AsrBackend.Vulkan), "Fastest -> Parakeet Unified streaming");
            List<LocalModelInfo> noParaStream = new List<LocalModelInfo> { bigQ8, bigQ4, nanoQ8, nemoStream, other };
            Check(is_(LocalModelResolver.Resolve(noParaStream, "", null, Gpu(true, 6000), null, LocalModelPreset.Fastest), nemoStream.Id, AsrBackend.Vulkan), "Fastest without Parakeet Unified -> Nemotron streaming");
            Check(is_(LocalModelResolver.Resolve(noStreamers, "", null, Gpu(true, 6000), null, LocalModelPreset.Fastest), nanoQ8.Id, AsrBackend.Vulkan), "Fastest without streamers -> Nano");
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(false, -1), null, LocalModelPreset.Fastest), paraStream.Id, AsrBackend.Cpu), "Fastest on CPU -> Parakeet Unified");

            // BestQuality: largest 2B on discrete >= 4 GB; compact 2B on integrated/CPU.
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(true, 6000), null, LocalModelPreset.BestQuality, healthyAvail, healthyTotal), bigQ8.Id, AsrBackend.Vulkan), "BestQuality + discrete >= 4 GB -> largest 2B Q8_0");
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(true, 3000), null, LocalModelPreset.BestQuality, healthyAvail, healthyTotal), bigQ4.Id, AsrBackend.Vulkan), "BestQuality + discrete < 4 GB -> compact 2B Q4_K_M");
            Check(is_(LocalModelResolver.Resolve(all, "", null, integrated, null, LocalModelPreset.BestQuality, healthyAvail, healthyTotal), bigQ4.Id, AsrBackend.Vulkan), "BestQuality + integrated -> compact 2B Q4_K_M");
            Check(is_(LocalModelResolver.Resolve(all, "", null, Gpu(false, -1), null, LocalModelPreset.BestQuality, healthyAvail, healthyTotal), bigQ4.Id, AsrBackend.Cpu), "BestQuality + CPU only -> compact 2B on CPU");
            Check(is_(LocalModelResolver.Resolve(noBigQ4, "", null, integrated, null, LocalModelPreset.BestQuality, healthyAvail, healthyTotal), nanoQ8.Id, AsrBackend.Vulkan), "BestQuality + integrated + no compact -> Nano (never Q8_0 on an iGPU when alternatives exist)");
            Check(is_(LocalModelResolver.Resolve(noBigQ4, "", null, integrated, null, LocalModelPreset.BestQuality, tightAvail, tightTotal), nanoQ8.Id, AsrBackend.Vulkan), "BestQuality + integrated + no compact + tight RAM -> Nano");

            // Specific pins the chosen model; other presets ignore a stale modelId entirely.
            // (Only the legacy 5-arg overload, which carries no preset, treats a non-empty
            // modelId as Specific.)
            LocalPlan specific = LocalModelResolver.Resolve(all, nanoQ4.Id, null, Gpu(true, 6000), null, LocalModelPreset.Specific);
            Check(is_(specific, nanoQ4.Id, AsrBackend.Vulkan) && specific.Reason == "chosen in Settings", "Specific pins the chosen model");
            Check(is_(LocalModelResolver.Resolve(all, paraStream.Id, AsrBackend.Cpu, Gpu(true, 6000), null, LocalModelPreset.Specific), paraStream.Id, AsrBackend.Cpu), "Specific + forced CPU pins model and backend");
            Check(is_(LocalModelResolver.Resolve(all, paraStream.Id, null, Gpu(true, 6000), null, LocalModelPreset.Auto, healthyAvail, healthyTotal), bigQ4.Id, AsrBackend.Vulkan), "Auto ignores a stale modelId and follows the preset");
            Check(is_(LocalModelResolver.Resolve(all, paraStream.Id, null, Gpu(false, -1), null), paraStream.Id, AsrBackend.Cpu), "legacy 5-arg non-empty modelId still pins (Specific)");
        }

        private static void TestHardwareFacts()
        {
            LocalHardwareFacts facts = new LocalHardwareFacts { Known = true, VulkanUsable = true, FreeVramMiB = 5021, Key = "NVIDIA GeForce GTX 1660 Ti|10de:2182" };
            LocalHardwareFacts parsed = LocalHardwareFacts.Parse(facts.Format());
            Check(parsed.Known && parsed.VulkanUsable && parsed.FreeVramMiB == 5021 && parsed.Key == facts.Key, "facts round-trip");
            Check(!LocalHardwareFacts.Parse("vulkan=1\nkey=x\n").Known, "partial output is unknown");
            LocalHardwareFacts unknown = LocalHardwareFacts.Parse("garbage");
            Check(!unknown.Known && unknown.VulkanUsable && unknown.FreeVramMiB == -1 && unknown.Key == "unknown", "unknown defaults");
            Check(LocalHardwareFacts.Parse("vulkan=0\r\nfreeVramMiB=-1\r\nkey=cpu|x\r\n").Known, "CRLF output parses");
            Check(LocalHardwareFacts.Parse(new LocalHardwareFacts { Key = "a\nb" }.Format()).Key == "a b", "key stays one line");
            LocalHardwareFacts integrated = new LocalHardwareFacts { Known = true, VulkanUsable = true, IntegratedGpu = true, FreeVramMiB = 8192, Key = "Arc 140V|8086:7d51" };
            LocalHardwareFacts integratedParsed = LocalHardwareFacts.Parse(integrated.Format());
            Check(integratedParsed.Known && integratedParsed.IntegratedGpu, "integrated flag round-trips through Format/Parse");
            Check(integrated.Format().Contains("integrated=1"), "integrated=1 is serialized");
            LocalHardwareFacts legacyFacts = LocalHardwareFacts.Parse("vulkan=1\nfreeVramMiB=5021\nkey=test\n");
            Check(legacyFacts.Known && !legacyFacts.IntegratedGpu, "legacy facts without integrated line parse as discrete (optional field)");
        }

        private static void TestLocalTranscriber()
        {
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                Touch(Path.Combine(models, "broken", "fake-vulkan-broken-model.gguf"), 1024);
                Touch(Path.Combine(models, "runtime", LocalRuntime.FolderName, "win-x64", "transcribe.dll"), 1);
                LocalEngineConfig config = new LocalEngineConfig();
                config.WorkerPath = self;
                config.WorkerArguments = new[] { "--fake-worker", "ok" };
                config.ModelsRoot = models;
                config.IdleMinutes = 1;
                LocalHardwareFacts facts = Gpu(true, 2000);
                List<string> log = new List<string>();
                using (LocalTranscriber local = new LocalTranscriber(delegate { return facts; }))
                {
                    local.Diagnostic += delegate(string line) { lock (log) log.Add(line); };
                    string why;
                    Check(!local.IsReady(out why), "unconfigured engine is not ready");
                    local.Configure(config);
                    Check(local.IsReady(out why), "ready with a runtime and an imported model: " + why);
                    float[] speech = new float[16000];
                    for (int i = 0; i < speech.Length; i++) speech[i] = (float)(0.2 * Math.Sin(i * 0.05));
                    LocalOutcome first = local.Transcribe(speech, new[] { "Kubernetes" });
                    Check(first.Ok && first.Text.StartsWith("chunk") && first.Backend == "cpu", "Vulkan load fell back to CPU and still transcribed: " + first.Message);
                    BenchStore bench = new BenchStore(models);
                    Check(bench.Get("test", "fake-vulkan-broken-model", AsrBackend.Vulkan) == null, "one strike does not mark Vulkan bad");
                    LocalOutcome second = local.Transcribe(speech, null);
                    Check(second.Ok, "second take ok");
                    BenchRecord record = new BenchStore(models).Get("test", "fake-vulkan-broken-model", AsrBackend.Vulkan);
                    Check(record != null && record.Status == "bad", "two strikes mark Vulkan bad in bench.json");
                    LocalOutcome third = local.Transcribe(speech, null);
                    Check(third.Ok && third.Backend == "cpu" && !third.RetriedOnCpu, "later takes plan CPU directly");
                    Check(local.IsWorkerRunning, "worker stays warm between takes");
                    local.Stop();
                    Check(!local.IsWorkerRunning, "Stop ends the worker");
                    LocalOutcome restarted = local.Transcribe(speech, null);
                    Check(restarted.Ok, "next take restarts the worker");
                    config.ModelsRoot = Path.Combine(root, "empty");
                    local.Configure(config);
                    LocalOutcome none = local.Transcribe(speech, null);
                    Check(!none.Ok && none.Error == AsrError.ModelNotFound, "no model -> clear failure, no throw");
                }
                config.ModelsRoot = models;
                LocalOutcome test = LocalTranscriber.SelfTest(config, Gpu(false, -1));
                Check(test.Ok && test.Backend == "cpu" && test.ModelId == "fake-vulkan-broken-model", "self-test loads and runs a tone: " + test.Message);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // Configure never waits for a running load/transcription, and a Cancel() is not undone by a
        // later caller (e.g. a meeting chunk) starting its own transcription.
        private static void TestLocalTranscriberConcurrency()
        {
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                Touch(Path.Combine(models, "m", "fake-model.gguf"), 1024);
                Touch(Path.Combine(models, "runtime", LocalRuntime.FolderName, "transcribe.dll"), 1);
                LocalEngineConfig slow = new LocalEngineConfig();
                slow.WorkerPath = self;
                slow.WorkerArguments = new[] { "--fake-worker", "slow" };   // 10 s per chunk unless cancelled
                slow.ModelsRoot = models;
                slow.IdleMinutes = 1;
                LocalEngineConfig quick = slow.Clone();
                quick.WorkerArguments = new[] { "--fake-worker", "ok" };
                float[] audio = new float[16000];
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(false, -1); }))
                {
                    local.Configure(slow);
                    LocalOutcome running = null, waiting = null, later = null;
                    Thread first = new Thread(delegate () { running = local.Transcribe(audio, null); });
                    first.Start();
                    Stopwatch clock = Stopwatch.StartNew();
                    while (!local.IsWorkerRunning && clock.ElapsedMilliseconds < 10000) Thread.Sleep(20);
                    Thread.Sleep(500);   // load done, the slow run is in the worker
                    Check(local.IsWorkerRunning && running == null, "slow transcription is running");

                    clock.Restart();
                    local.Configure(quick);
                    Check(clock.ElapsedMilliseconds < 1000, "Configure does not wait for the running transcription: " + clock.ElapsedMilliseconds + " ms");

                    Thread second = new Thread(delegate () { waiting = local.Transcribe(audio, null); });
                    second.Start();
                    Thread.Sleep(200);   // waiting for the running call
                    local.Cancel();
                    Thread third = new Thread(delegate () { later = local.Transcribe(audio, null); });
                    third.Start();
                    Check(first.Join(10000) && second.Join(10000) && third.Join(15000), "transcriptions finish");
                    Check(running.Error == AsrError.Cancelled, "running call cancelled: " + running.Error);
                    Check(waiting.Error == AsrError.Cancelled, "a call waiting when Cancel was issued stays cancelled: " + waiting.Error + " " + waiting.Text);
                    Check(later.Ok && later.Text.StartsWith("chunk", StringComparison.Ordinal),
                        "a call started after Cancel runs, on the newly configured worker: " + later.Error + " " + later.Message);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // Regression: Esc (LocalTranscriber.Cancel) during a post-meeting labelling pass must not cancel it
        // and silently drop the speaker labels; a take that was waiting still ends as cancelled.
        private static void TestTakeCancelSparesDiarization()
        {
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                Touch(Path.Combine(models, "m", "fake-model.gguf"), 1024);
                Touch(Path.Combine(models, "runtime", LocalRuntime.FolderName, "transcribe.dll"), 1);
                string wav = Path.Combine(root, "system.wav");
                Touch(wav, 32000);
                LocalEngineConfig slow = new LocalEngineConfig();
                slow.WorkerPath = self;
                slow.WorkerArguments = new[] { "--fake-worker", "slow" };
                slow.ModelsRoot = models;
                slow.IdleMinutes = 1;
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(false, -1); }))
                {
                    local.Configure(slow);
                    DiarizeResult labels = null;
                    LocalOutcome take = null;
                    Thread labelling = new Thread(delegate () { labels = local.Diarize(Path.Combine(root, "diarize.gguf"), wav); });
                    labelling.Start();
                    Stopwatch clock = Stopwatch.StartNew();
                    while (!local.IsWorkerRunning && clock.ElapsedMilliseconds < 10000) Thread.Sleep(20);
                    Thread.Sleep(500);   // the fake labelling run is in the worker
                    Thread waiting = new Thread(delegate () { take = local.Transcribe(new float[16000], null); });
                    waiting.Start();
                    Thread.Sleep(200);
                    local.Cancel();      // Esc on the waiting dictation take
                    Check(labelling.Join(15000) && waiting.Join(15000), "labelling and the take finish");
                    Check(labels.Ok && labels.Turns.Length == 1, "take cancel does not cancel speaker labelling: " + labels.Error + " " + labels.Message);
                    Check(take.Error == AsrError.Cancelled, "the waiting take is still cancelled: " + take.Error);
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // ---- Client against fake workers (real process boundary) ---------------------------------

        private static string fakeModel;

        private static AsrClient Fake(string mode, string extra = null, int transcribeTimeoutMs = 1500)
        {
            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = self;
            options.WorkerArguments = extra == null ? new[] { "--fake-worker", mode } : new[] { "--fake-worker", mode, extra };
            options.RuntimeDirectory = "fake-runtime";
            options.MinTranscribeTimeoutMs = transcribeTimeoutMs;
            options.TranscribeTimeoutPerAudioSecond = 0.01;
            options.ConnectTimeoutMs = 10000;
            return new AsrClient(options);
        }

        private static AsrLoadRequest LoadFor(AsrBackend backend, string path = null)
        {
            if (fakeModel == null)
            {
                fakeModel = Path.Combine(Path.GetTempPath(), "murmur-fake-model.gguf");
                File.WriteAllBytes(fakeModel, new byte[1024]);
            }
            AsrLoadRequest load = new AsrLoadRequest();
            load.ModelPath = path ?? fakeModel;
            load.Backend = backend;
            return load;
        }

        private static void WaitExit(int pid, int ms, string what)
        {
            if (pid == 0) return;
            try
            {
                using (Process p = Process.GetProcessById(pid)) Check(p.WaitForExit(ms), what + ": process " + pid + " still running");
            }
            catch (ArgumentException) { }
        }

        private static void TestClientHappyPath()
        {
            using (AsrClient client = Fake("ok"))
            {
                AsrTranscription early = client.Transcribe(new float[16000], null);
                Check(early.Error == AsrError.NotLoaded, "transcribe before load is a structured error");
                AsrLoadResult load = client.Load(LoadFor(AsrBackend.Cpu));
                Check(load.Ok && load.BackendUsed == "cpu", "fake load: " + load.Error + " " + load.Message);
                int pid = client.WorkerProcessId;
                AsrTranscription result = client.Transcribe(Speech(40.0, new[] { new[] { 20.0, 20.5 } }), new[] { "Murmur" });
                Check(result.Ok && result.Chunks == 2 && !result.Restarted, "two-chunk transcription: " + result.Error + " " + result.Message);
                Check(result.Text.StartsWith("chunk0", StringComparison.Ordinal) && result.Text.Contains("chunk1") && result.Text.Contains("vocab1"), "joined text: " + result.Text);
                AsrStatus status = client.Status();
                Check(status.Error == AsrError.Ok && status.State == AsrWorkerState.Loaded && status.ProcessId == pid && status.PrivateBytes > 0, "status");

                RepetitionCheck(client);

                client.Prewarm(LoadFor(AsrBackend.Cpu));
                Check(client.Transcribe(new float[16000], null).Ok, "transcribe after prewarm");
                Check(client.WorkerProcessId == pid, "prewarm with the same model reuses the worker");
                using (Process worker = Process.GetProcessById(pid))
                {
                    int raised = 0;
                    foreach (ProcessThread thread in worker.Threads)
                        if (thread.PriorityLevel == ThreadPriorityLevel.AboveNormal) raised++;
                    Check(raised == 2, "only the two request threads are raised: " + raised);
                }
                Check(client.Unload() == AsrError.Ok, "unload");
                AsrTranscription reload = client.Transcribe(new float[16000], null);
                Check(reload.Ok, "transcribe after unload reloads the last model");
                client.Stop();
                WaitExit(pid, 5000, "stop");
                Check(!client.IsRunning, "stopped");
            }
        }

        // The worker can unload its model while idle (critical system RAM) without the client noticing.
        private static void TestClientReloadsDroppedModel()
        {
            using (AsrClient client = Fake("drop-model"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "drop-model load");
                int pid = client.WorkerProcessId;
                Check(client.Transcribe(new float[16000], null).Ok, "take before the model is dropped");
                AsrTranscription after = client.Transcribe(new float[16000], null);
                Check(after.Ok && !after.Restarted && client.WorkerProcessId == pid,
                    "a dropped model is reloaded in the same worker: " + after.Error + " " + after.Message);
            }
        }

        // NaN/infinity are zeroed before sending; a payload the worker rejects (ErrorReply) is not
        // a crash, so the worker is not restarted and the request is not resent.
        private static void TestClientPayloadRejects()
        {
            using (AsrClient client = Fake("ok"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "payload load");
                int pid = client.WorkerProcessId;
                float[] glitch = new float[16000];
                glitch[10] = Single.NaN;
                glitch[20] = Single.PositiveInfinity;
                glitch[30] = Single.NegativeInfinity;
                AsrTranscription cleaned = client.Transcribe(glitch, null);
                Check(cleaned.Ok && !cleaned.Restarted && client.WorkerProcessId == pid, "non-finite samples are zeroed: " + cleaned.Error + " " + cleaned.Message);
                Check(Single.IsNaN(glitch[10]), "the caller's buffer is not modified");
                string[] tooMany = new string[1025];
                for (int i = 0; i < tooMany.Length; i++) tooMany[i] = "t" + i;
                AsrTranscription rejected = client.Transcribe(new float[16000], tooMany);
                Check(rejected.Error == AsrError.Protocol && !rejected.Restarted && client.WorkerProcessId == pid,
                    "worker-rejected payload does not restart the worker: " + rejected.Error + " restarted=" + rejected.Restarted);
                Check(client.Transcribe(new float[16000], null).Ok && client.WorkerProcessId == pid, "worker keeps serving after a rejected payload");
            }
        }

        private static void RepetitionCheck(AsrClient client)
        {
            float[] marker = new float[16000];
            marker[0] = 0.75f;   // the fake engine loops on this marker
            AsrTranscription looped = client.Transcribe(marker, null);
            Check(looped.Ok && looped.Suspect && looped.Text == "we need to deploy now", "worker repetition guard: " + looped.Text);
        }

        private static void TestClientFallbackAndLocked()
        {
            using (AsrClient client = Fake("ok"))
            {
                string broken = Path.Combine(Path.GetTempPath(), "murmur-fake-vulkan-broken.gguf");
                File.WriteAllBytes(broken, new byte[16]);
                AsrLoadResult fallback = client.Load(LoadFor(AsrBackend.Vulkan, broken));
                Check(fallback.Ok && fallback.FellBackToCpu && fallback.BackendUsed == "cpu", "vulkan failure falls back to CPU");
                AsrLoadRequest strict = LoadFor(AsrBackend.Vulkan, broken);
                strict.AllowCpuFallback = false;
                Check(client.Load(strict).Error == AsrError.BackendUnavailable, "no fallback when disallowed");
                File.Delete(broken);

                // A CPU-only worker cannot add Vulkan; the client restarts the worker transparently.
                using (AsrClient cpuFirst = Fake("ok"))
                {
                    Check(cpuFirst.Load(LoadFor(AsrBackend.Cpu)).Ok, "cpu load");
                    int pid = cpuFirst.WorkerProcessId;
                    AsrLoadResult vulkan = cpuFirst.Load(LoadFor(AsrBackend.Vulkan));
                    Check(vulkan.Ok && vulkan.BackendUsed == "vulkan" && cpuFirst.WorkerProcessId != pid, "backend lock restarts the worker");
                    WaitExit(pid, 5000, "old worker after backend lock");
                }
                Check(client.Load(LoadFor(AsrBackend.Cpu, @"C:\does\not\exist.gguf")).Error == AsrError.ModelNotFound, "missing model");
            }
        }

        private static void TestClientHangRestart()
        {
            using (AsrClient client = Fake("hang"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "hang load");
                int first = client.WorkerProcessId;
                Stopwatch clock = Stopwatch.StartNew();
                AsrTranscription result = client.Transcribe(new float[16000 * 2], null);
                Check(result.Error == AsrError.Timeout && result.Restarted, "hang -> timeout after one restart: " + result.Error);
                Check(clock.ElapsedMilliseconds < 15000, "hang detection is bounded");
                WaitExit(first, 5000, "hung worker killed");
                Check(!client.IsRunning, "second hung worker killed");
            }
        }

        private static void TestClientCrashRestart()
        {
            string marker = Path.Combine(Path.GetTempPath(), "murmur-fake-crash-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (AsrClient client = Fake("crash-once", marker))
                {
                    Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "crash load");
                    int first = client.WorkerProcessId;
                    AsrTranscription result = client.Transcribe(new float[16000], null);
                    Check(result.Ok && result.Restarted && client.WorkerProcessId != first, "crash -> restart -> success: " + result.Error + " " + result.Message);
                }
            }
            finally { if (File.Exists(marker)) File.Delete(marker); }
        }

        private static void TestClientCancel()
        {
            using (AsrClient client = Fake("slow"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "slow load");
                client.Cancel();   // nothing in flight: no-op
                Thread canceller = new Thread(delegate () { Thread.Sleep(400); client.Cancel(); });
                canceller.Start();
                Stopwatch clock = Stopwatch.StartNew();
                AsrTranscription result = client.Transcribe(new float[16000], null);
                canceller.Join();
                Check(result.Error == AsrError.Cancelled && !result.Restarted && clock.ElapsedMilliseconds < 5000, "cancel: " + result.Error);
                Check(client.IsRunning, "worker survives a cancel");
            }
        }

        private static void TestClientMemoryGuard()
        {
            // The fake engine allocates 300 MB inside Run; the limit is 150 MB.
            using (AsrClient client = Fake("hog-slow"))
            {
                AsrLoadRequest load = LoadFor(AsrBackend.Cpu);
                load.MemoryLimitMB = 150;
                Check(client.Load(load).Ok, "guarded load");
                AsrTranscription soft = client.Transcribe(new float[16000], null);
                Check(soft.Error == AsrError.MemoryLimit && !soft.Restarted, "abortable run -> MemoryLimit: " + soft.Error + " " + soft.Message);
                Check(client.IsRunning, "worker survives a soft memory abort");
            }
            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = self;
            options.WorkerArguments = new[] { "--fake-worker", "hog-hang" };
            options.RuntimeDirectory = "fake-runtime";
            options.MinTranscribeTimeoutMs = 20000;
            using (AsrClient hard = new AsrClient(options))
            {
                AsrLoadRequest load = LoadFor(AsrBackend.Cpu);
                load.MemoryLimitMB = 150;
                Check(hard.Load(load).Ok, "guarded hang load");
                int pid = hard.WorkerProcessId;
                Stopwatch clock = Stopwatch.StartNew();
                AsrTranscription killed = hard.Transcribe(new float[16000], null);
                Check(killed.Error == AsrError.MemoryLimit && !killed.Restarted, "stuck run -> worker self-kill -> MemoryLimit: " + killed.Error + " " + killed.Message);
                Check(clock.ElapsedMilliseconds < 15000, "self-kill within the grace period");
                WaitExit(pid, 3000, "self-killed worker");
            }
        }

        private static void TestClientIdleAndStartFailures()
        {
            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = self;
            options.WorkerArguments = new[] { "--fake-worker", "ok" };
            options.RuntimeDirectory = "fake-runtime";
            options.IdleUnload = TimeSpan.FromSeconds(1);
            options.IdleCheckMs = 200;
            using (AsrClient client = new AsrClient(options))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "idle load");
                int pid = client.WorkerProcessId;
                Stopwatch clock = Stopwatch.StartNew();
                while (client.IsRunning && clock.ElapsedMilliseconds < 6000) Thread.Sleep(100);
                Check(!client.IsRunning, "idle policy stops the worker");
                WaitExit(pid, 3000, "idle worker exit");
                Check(client.Transcribe(new float[16000], null).Ok, "transcribe after idle stop restarts and reloads");
            }

            options = new AsrClientOptions();
            options.WorkerPath = self;
            options.WorkerArguments = new[] { "--fake-worker", "ok" };
            options.RuntimeDirectory = "bad";
            using (AsrClient client = new AsrClient(options))
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Error == AsrError.RuntimeMissing, "bad runtime reported from Hello");

            options.WorkerPath = Path.Combine(Path.GetTempPath(), "no-such-worker.exe");
            using (AsrClient client = new AsrClient(options))
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Error == AsrError.WorkerStartFailed, "missing worker exe");
        }

        // ---- Worker edges over a raw pipe ----------------------------------------------------------

        private static Process StartRaw(out NamedPipeServerStream pipe)
        {
            string name = "murmur-asr-test-" + Guid.NewGuid().ToString("N");
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None);
            ProcessStartInfo start = new ProcessStartInfo(self, "--fake-worker ok " + name);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            Process process = Process.Start(start);
            pipe.WaitForConnection();
            return process;
        }

        private static void TestWorkerPipeEdges()
        {
            NamedPipeServerStream pipe;
            using (Process process = StartRaw(out pipe))
            {
                FrameIo.Write(pipe, new AsrLoadRequest { ModelPath = "x" }.Encode());
                string message;
                Frame reply = FrameIo.Read(pipe);
                Check(reply.Type == MessageType.ErrorReply && ResultReply.Decode(reply, out message) == AsrError.NotInitialized, "request before hello");
                FrameIo.Write(pipe, new HelloRequest { ProtocolVersion = 1, RuntimeDirectory = "fake-runtime" }.Encode());
                Check(HelloReply.Decode(FrameIo.Read(pipe)).Error == AsrError.Ok, "hello");
                FrameIo.Write(pipe, new Frame(0x55, new byte[] { 1, 2, 3 }));
                reply = FrameIo.Read(pipe);
                Check(reply.Type == MessageType.ErrorReply && ResultReply.Decode(reply, out message) == AsrError.Protocol, "unknown type is reported");
                FrameIo.Write(pipe, new Frame(MessageType.Load, new byte[] { 9 }));
                reply = FrameIo.Read(pipe);
                Check(reply.Type == MessageType.ErrorReply, "malformed payload is reported and the worker keeps serving");
                FrameIo.Write(pipe, SimpleRequest.Empty(MessageType.Shutdown));
                Check(FrameIo.Read(pipe).Type == MessageType.ShutdownReply, "shutdown reply");
                bool exited = process.WaitForExit(15000);
                Check(exited && process.ExitCode == AsrWorkerMain.ExitOk,
                    "clean shutdown exit (" + (exited ? "code " + process.ExitCode : "still running after 15 s") + ")");
                pipe.Dispose();
            }

            using (Process process = StartRaw(out pipe))
            {
                pipe.Write(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F }, 0, 4);   // corrupt length prefix
                pipe.Flush();
                Frame reply = FrameIo.Read(pipe);
                Check(reply != null && reply.Type == MessageType.ErrorReply, "corrupt length reported");
                Check(process.WaitForExit(5000) && process.ExitCode == AsrWorkerMain.ExitProtocol, "corrupt length -> exit");
                pipe.Dispose();
            }

            using (Process process = StartRaw(out pipe))
            {
                FrameIo.Write(pipe, new HelloRequest { ProtocolVersion = 1, RuntimeDirectory = "fake-runtime" }.Encode());
                FrameIo.Read(pipe);
                pipe.Dispose();   // the parent "dies"
                Check(process.WaitForExit(5000) && process.ExitCode == AsrWorkerMain.ExitParentGone, "worker exits when the parent goes away");
            }

            using (Process process = Process.Start(new ProcessStartInfo(self, "--fake-worker ok bad/name") { UseShellExecute = false, CreateNoWindow = true }))
                Check(process.WaitForExit(5000) && process.ExitCode == AsrWorkerMain.ExitBadArguments, "invalid pipe name refused");
        }

        // ---- Live preview offline tests -----------------------------------------------------------

        private sealed class FakePowerProvider : IPowerStateProvider
        {
            public PowerState Current;
            public int ReadCount;
            public PowerState Read() { ReadCount++; return Current; }
        }

        private static AsrWord Word(long startMs, long endMs, string text)
        {
            return new AsrWord { StartMs = startMs, EndMs = endMs, Text = text };
        }

        private static void TestPreviewProtocolRoundTrip()
        {
            float[] pcm = { 0f, 0.25f, -0.5f, 0.75f, -1f };
            PreviewRequest req = new PreviewRequest();
            req.Id = 101;
            req.Revision = 7;
            req.WindowStartMs = 3200;
            req.Pcm = pcm;
            req.WireFormat = AsrPcmFormat.Float32;
            req.Vocabulary = new[] { "Murmur", "Tahoe" };
            Frame f32Frame = RoundTrip(req.Encode());
            Check(f32Frame.Type == MessageType.Preview && (byte)f32Frame.Type == 0x09 && f32Frame.Type != MessageType.Diarize, "preview opcode is 0x09 (distinct from diarize)");
            PreviewRequest decF32 = PreviewRequest.Decode(f32Frame);
            Check(decF32.Id == 101 && decF32.Revision == 7 && decF32.WindowStartMs == 3200
                && decF32.Pcm.Length == 5 && decF32.Pcm[2] == -0.5f && decF32.Vocabulary[1] == "Tahoe", "preview f32 round trip");

            req.WireFormat = AsrPcmFormat.Int16;
            PreviewRequest decS16 = PreviewRequest.Decode(RoundTrip(req.Encode()));
            Check(decS16.Id == 101 && decS16.Revision == 7 && decS16.WindowStartMs == 3200
                && Math.Abs(decS16.Pcm[1] - 0.25f) < 0.0002f && decS16.Pcm[4] == -1f, "preview s16 round trip");

            AsrPreviewResult rep = AsrPreviewResult.Failure(101, 7, 3200, AsrError.Ok, "");
            rep.Text = "hello world";
            rep.Aborted = false;
            rep.RunMs = 142.5;
            rep.EncodeMs = 88.2;
            rep.AudioMs = 5000.0;
            rep.VadUsed = true;
            rep.VadHasSpeech = true;
            rep.VadTrailingSilenceMs = 1234;
            rep.Words = new[] { Word(3200, 3500, "hello"), Word(3550, 3900, "world") };
            Frame repFrame = RoundTrip(rep.Encode());
            Check(repFrame.Type == MessageType.PreviewReply && (byte)repFrame.Type == 0x89 && repFrame.Type != MessageType.DiarizeReply, "preview reply opcode is 0x89 (distinct from diarize reply)");
            AsrPreviewResult decRep = AsrPreviewResult.Decode(repFrame);
            Check(decRep.Id == 101 && decRep.Revision == 7 && decRep.WindowStartMs == 3200 && decRep.Ok
                && decRep.Text == "hello world" && !decRep.Aborted && Math.Abs(decRep.RunMs - 142.5) < 1e-6
                && Math.Abs(decRep.EncodeMs - 88.2) < 1e-6 && decRep.Words.Length == 2
                && decRep.Words[1].StartMs == 3550 && decRep.Words[1].EndMs == 3900 && decRep.Words[1].Text == "world", "preview reply round trip");
            Check(decRep.VadUsed && decRep.VadHasSpeech && decRep.VadTrailingSilenceMs == 1234, "preview reply carries VAD fields");
            // Legacy preview replies end after DecodeMs (bool+bool+i64 of VAD fields missing): defaults apply.
            byte[] legacyRepPayload = new byte[rep.Encode().Payload.Length - 10];
            Buffer.BlockCopy(rep.Encode().Payload, 0, legacyRepPayload, 0, legacyRepPayload.Length);
            AsrPreviewResult legacyRep = AsrPreviewResult.Decode(new Frame(MessageType.PreviewReply, legacyRepPayload));
            Check(!legacyRep.VadUsed && !legacyRep.VadHasSpeech && legacyRep.VadTrailingSilenceMs == 0 && legacyRep.Text == "hello world", "legacy preview reply defaults VAD fields to false/false/0");

            // Malformed preview payloads.
            PreviewRequest bad = new PreviewRequest { Id = 1, Revision = 1, WindowStartMs = -10, Pcm = new float[] { 0.1f }, WireFormat = AsrPcmFormat.Float32 };
            ExpectProtocolError(delegate { PreviewRequest.Decode(bad.Encode()); }, "negative window start rejected");
            bad.WindowStartMs = 0;
            bad.Pcm = new float[] { Single.NaN };
            ExpectProtocolError(delegate { PreviewRequest.Decode(bad.Encode()); }, "preview NaN rejected");

            // Streamed Preview WriteTo must be byte-for-byte identical to FrameIo.Write(Encode()).
            float[] bigPcm = new float[40000];
            for (int i = 0; i < bigPcm.Length; i++) bigPcm[i] = (float)Math.Sin(i * 0.01);
            foreach (AsrPcmFormat fmt in new[] { AsrPcmFormat.Float32, AsrPcmFormat.Int16 })
            {
                PreviewRequest big = new PreviewRequest { Id = 55, Revision = 3, WindowStartMs = 1200, Pcm = bigPcm, WireFormat = fmt, Vocabulary = new[] { "Murmur", "héllo" } };
                MemoryStream a = new MemoryStream();
                FrameIo.Write(a, big.Encode());
                MemoryStream b = new MemoryStream();
                big.WriteTo(b);
                byte[] ab = a.ToArray();
                byte[] bb = b.ToArray();
                Check(ab.Length == bb.Length, "preview WriteTo wire length matches Encode (" + fmt + ")");
                for (int i = 0; i < ab.Length; i++) Check(ab[i] == bb[i], "preview WriteTo byte " + i + " matches Encode (" + fmt + ")");
                b.Position = 0;
                PreviewRequest decodedBig = PreviewRequest.Decode(FrameIo.Read(b));
                Check(decodedBig.Id == 55 && decodedBig.Pcm.Length == bigPcm.Length && decodedBig.Vocabulary[1] == "héllo", "preview WriteTo decodes cleanly (" + fmt + ")");
            }

            // Native streaming protocol round trips.
            StreamBeginRequest begin = new StreamBeginRequest();
            begin.Id = 77; begin.Style = AsrStyle.Clean; begin.Timestamps = AsrTimestamps.Word; begin.Vocabulary = new[] { "Murmur" };
            Frame beginFrame = RoundTrip(begin.Encode());
            StreamBeginRequest beginBack = StreamBeginRequest.Decode(beginFrame);
            Check(beginFrame.Type == MessageType.StreamBegin && (byte)beginFrame.Type == 0x0A
                && beginBack.Id == 77 && beginBack.HasOverrides && beginBack.Timestamps == AsrTimestamps.Word
                && beginBack.AttContextRight == 6 && beginBack.BufferedLeftMs == 5600 && beginBack.BufferedChunkMs == 320
                && beginBack.BufferedRightMs == 320 && beginBack.MoonshineMinDecodeIntervalMs == 120
                && beginBack.Vocabulary[0] == "Murmur", "stream begin round trip with optimal ext defaults");

            StreamFeedRequest feed = new StreamFeedRequest { Id = 78, Pcm = new float[] { 0f, 0.5f, -1f }, WireFormat = AsrPcmFormat.Int16 };
            Frame feedFrame = RoundTrip(feed.Encode());
            StreamFeedRequest feedBack = StreamFeedRequest.Decode(feedFrame);
            Check(feedFrame.Type == MessageType.StreamFeed && feedBack.Id == 78 && feedBack.Pcm.Length == 3 && Math.Abs(feedBack.Pcm[1] - 0.5f) < 0.0001, "stream feed s16 round trip");

            StreamUpdateResult upd = new StreamUpdateResult();
            upd.Id = 78; upd.CommittedText = "hello"; upd.TentativeText = "wor"; upd.FullText = "hello wor";
            upd.Revision = 4; upd.RunMs = 12.5; upd.IsFinal = true;
            foreach (byte replyType in new byte[] { MessageType.StreamBeginReply, MessageType.StreamFeedReply, MessageType.StreamFinalizeReply, MessageType.StreamResetReply })
            {
                Frame updFrame = RoundTrip(upd.Encode(replyType));
                StreamUpdateResult updBack = StreamUpdateResult.Decode(updFrame);
                Check(updFrame.Type == replyType && updBack.Id == 78 && updBack.CommittedText == "hello"
                    && updBack.TentativeText == "wor" && updBack.FullText == "hello wor" && updBack.Revision == 4
                    && updBack.IsFinal && Math.Abs(updBack.RunMs - 12.5) < 1e-6, "stream update round trip type 0x" + replyType.ToString("X2", CultureInfo.InvariantCulture));
            }
            Check((byte)MessageType.StreamFeedReply == 0x8B && (byte)MessageType.StreamFinalizeReply == 0x8C, "stream reply opcodes");
        }

        private static void TestLocalAgreementCommitter()
        {
            LocalAgreementCommitter committer = new LocalAgreementCommitter();

            // Update 1 at 2.5 s: no prior hypothesis -> nothing committed yet, all tentative.
            LiveAgreementUpdate u1 = committer.Update(new[] {
                Word(200, 500, "Best"), Word(550, 950, "hiking"), Word(1000, 1450, "trails"), Word(1500, 2350, "near")
            }, null, 0, 2500, 10000);
            Check(!u1.CommittedChanged && u1.CommittedText == "" && u1.TentativeText == "Best hiking trails near", "update 1 stays tentative: " + u1.TentativeText);

            // Update 2 at 3.7 s: agrees on "Best hiking trails near"; "tahoe" ends at 3550 (> 3400 stability margin) so stays tentative.
            LiveAgreementUpdate u2 = committer.Update(new[] {
                Word(200, 500, "Best"), Word(550, 950, "hiking"), Word(1000, 1450, "trails"),
                Word(1500, 2350, "near"), Word(2400, 2900, "Lake"), Word(3000, 3550, "Tahoe")
            }, null, 0, 3700, 10000);
            Check(u2.CommittedChanged && u2.CommittedText == "Best hiking trails near"
                && u2.NewlyCommittedText == "Best hiking trails near" && u2.CommittedEndMs == 2350
                && u2.TentativeText == "Lake Tahoe", "update 2 commits agreed prefix: " + u2.CommittedText + " | " + u2.TentativeText);
            Check(u2.LatestHypothesisText == "Best hiking trails near Lake Tahoe"
                && committer.LatestHypothesisText == "Best hiking trails near Lake Tahoe", "latest hypothesis joins committed + tentative");

            // Update 3 at 4.9 s: rolling window starts at 1350 (1 s overlap) and repeats "trails near" before "Lake Tahoe in".
            // Overlap words and punctuation/case differences on agreement are handled cleanly; committed is append-only.
            LiveAgreementUpdate u3 = committer.Update(new[] {
                Word(1400, 1800, "trails"), Word(1850, 2350, "near"),
                Word(2400, 2900, "lake,"), Word(3000, 3550, "Tahoe"), Word(3600, 4100, "in"), Word(4200, 4750, "October")
            }, null, 1350, 4900, 10000);
            Check(u3.CommittedChanged && u3.NewlyCommittedText == "lake, Tahoe"
                && u3.CommittedText == "Best hiking trails near lake, Tahoe"
                && u3.TentativeText == "in October", "update 3 deduplicates overlap & appends: " + u3.CommittedText + " | " + u3.TentativeText);

            // Tail stability margin: a word ending within 300 ms of windowEndMs cannot commit even if it agreed.
            LocalAgreementCommitter tailTest = new LocalAgreementCommitter();
            tailTest.Update(new[] { Word(100, 500, "hello"), Word(600, 2400, "world") }, null, 0, 2500, 10000);
            LiveAgreementUpdate tailU2 = tailTest.Update(new[] { Word(100, 500, "hello"), Word(600, 2400, "world") }, null, 0, 2550, 10000);
            Check(tailU2.CommittedText == "hello" && tailU2.TentativeText == "world", "300 ms live-edge word stays tentative");

            LocalAgreementCommitter fast = new LocalAgreementCommitter(180);
            AsrWord[] fastWords = { Word(120, 380, "red"), Word(400, 950, "blue") };
            Check(!fast.Update(fastWords, null, 0, 1100, 5000).CommittedChanged, "fast preview still needs two observations");
            Check(fast.Update(fastWords, null, 0, 1150, 5000).CommittedText == "red blue", "shorter GPU margin commits an agreed word sooner");

            // Forced commit when window hits W_max with non-agreeing hypotheses so rolling window slides.
            LocalAgreementCommitter forced = new LocalAgreementCommitter();
            forced.Update(new[] { Word(100, 1000, "alpha"), Word(1100, 2000, "beta") }, null, 0, 5000, 10000);
            LiveAgreementUpdate f2 = forced.Update(new[] { Word(100, 1000, "gamma"), Word(1100, 2000, "delta"), Word(9800, 10100, "tail") }, null, 0, 10200, 10000);
            Check(f2.ForcedCommit && f2.CommittedText == "gamma delta" && f2.TentativeText == "tail", "forced commit at W_max");

            // Forced at a stop: the decode that has the word after it decides about the stop.
            foreach (string end in new[] { "to.", "to" })
            {
                LocalAgreementCommitter forcedStop = new LocalAgreementCommitter();
                forcedStop.Update(new[] { Word(100, 1000, "We"), Word(1100, 2000, "go") }, null, 0, 5000, 10000);
                LiveAgreementUpdate at = forcedStop.Update(new[] { Word(100, 1000, "I"), Word(1100, 2000, "went"), Word(2100, 3000, "to."), Word(9900, 10150, "London") }, null, 0, 10200, 10000);
                Check(at.ForcedCommit && at.CommittedText == "I went to" && at.TentativeText == "London", "forced at a stop, which waits (" + at.CommittedText + "|" + at.TentativeText + ")");
                AsrWord[] both = { Word(2100, 3000, end), Word(9900, 10150, "London"), Word(10200, 10500, "then") };
                forcedStop.Update(both, null, 1000, 11000, 10000);
                string now = forcedStop.Update(both, null, 1000, 11200, 10000).CommittedText;
                Check(now == "I went " + end + " London then", "and goes out with the next word or not at all (" + now + ")");
            }

            // Fallback when model returns text without word timestamps.
            LocalAgreementCommitter noTs = new LocalAgreementCommitter();
            noTs.Update(null, "red blue green", 0, 3000, 10000);
            LiveAgreementUpdate noTs2 = noTs.Update(null, "red blue green white", 0, 4200, 10000);
            Check(noTs2.CommittedText.StartsWith("red blue", StringComparison.Ordinal), "fallback text without timestamps still commits");

            // Standalone punctuation tokens must not stall LocalAgreement-2.
            LocalAgreementCommitter punct = new LocalAgreementCommitter();
            punct.Update(new[] { Word(100, 400, "Hello"), Word(410, 450, ","), Word(500, 900, "world"), Word(910, 950, ".") }, null, 0, 2500, 10000);
            LiveAgreementUpdate punctU2 = punct.Update(new[] { Word(100, 400, "Hello,"), Word(500, 900, "world"), Word(910, 950, "."), Word(1000, 2400, "Next") }, null, 0, 2600, 10000);
            Check(punctU2.CommittedChanged && punctU2.CommittedText == "Hello, world." && !punctU2.ForcedCommit,
                "standalone left-attaching punctuation attaches and agrees without stalling: " + punctU2.CommittedText);

            LocalAgreementCommitter dash = new LocalAgreementCommitter();
            dash.Update(new[] { Word(100, 400, "alpha"), Word(450, 550, "—"), Word(600, 900, "beta") }, null, 0, 2500, 10000);
            LiveAgreementUpdate dashU2 = dash.Update(new[] { Word(100, 400, "alpha"), Word(450, 550, "—"), Word(600, 900, "beta"), Word(1000, 2400, "gamma") }, null, 0, 2600, 10000);
            Check(dashU2.CommittedChanged && dashU2.CommittedText == "alpha — beta" && !dashU2.ForcedCommit,
                "standalone non-attaching punctuation token agrees via raw text without stalling: " + dashU2.CommittedText);

            // Seam dotted-prefix: committed "Next." must not swallow a later "Next.js" at the seam
            // (only exact normalised duplicates are dropped), or the ".js" suffix would be lost.
            LocalAgreementCommitter seam = new LocalAgreementCommitter();
            seam.Update(new[] { Word(100, 400, "Use"), Word(500, 900, "Next.") }, null, 0, 2500, 10000);
            LiveAgreementUpdate seamU2 = seam.Update(new[] { Word(100, 400, "Use"), Word(500, 900, "Next."), Word(1000, 1400, "Runtime") }, null, 0, 2600, 10000);
            Check(seamU2.CommittedText == "Use Next.", "seam fixture commits the dotted word: " + seamU2.CommittedText);
            LiveAgreementUpdate seamU3 = seam.Update(new[] { Word(950, 1350, "Next.js"), Word(1400, 1800, "runtime") }, null, 0, 2700, 10000);
            Check(seamU3.TentativeText.Contains("Next.js") && seamU3.LatestHypothesisText.Contains("Next.js"),
                "dot-extension at the seam is kept intact, not dropped as a duplicate: " + seamU3.LatestHypothesisText);

            LocalAgreementCommitter disagree = new LocalAgreementCommitter();
            disagree.Update(new[] { Word(100, 350, "Between"), Word(400, 750, "dictation.") }, null, 0, 1100, 4500);
            LiveAgreementUpdate bare = disagree.Update(new[] { Word(100, 350, "Between"), Word(400, 750, "dictation"),
                Word(800, 900, "and") }, null, 0, 1200, 4500);
            Check(bare.CommittedText == "Between dictation", "lexical agreement survives disagreement on a terminal period");
            LiveAgreementUpdate lower = disagree.Update(new[] { Word(100, 350, "Between"), Word(400, 750, "dictation."),
                Word(800, 900, "and"), Word(950, 1150, "okay") }, null, 0, 1500, 4500);
            Check(lower.CommittedText == "Between dictation and", "a lowercase continuation clears unconfirmed punctuation");
            Check(disagree.Update(new[] { Word(400, 750, "dictation."), Word(800, 900, "and"), Word(950, 1150, "okay") },
                null, 0, 1600, 4500).CommittedText == "Between dictation and okay", "cleared punctuation cannot attach to a later word");

            LocalAgreementCommitter delayed = new LocalAgreementCommitter();
            AsrWord[] yes = { Word(100, 500, "Yes.") };
            delayed.Update(yes, null, 0, 850, 4500);
            Check(delayed.Update(yes, null, 0, 900, 4500).CommittedText == "Yes", "a matching edge period without context stays pending");
            LiveAgreementUpdate confirmed = delayed.Update(new[] { yes[0], Word(560, 700, "That"), Word(720, 900, "works.") },
                null, 0, 1250, 4500);
            Check(confirmed.CommittedText == "Yes." && confirmed.NewlyCommittedText == "." && confirmed.CommittedChanged
                && confirmed.CommittedEndMs == 500 && delayed.CommittedWordCount == 1, "matching re-emitted punctuation attaches without committing a word");
            AsrWord[] sentence = { yes[0], Word(560, 700, "That"), Word(720, 900, "works.") };
            LiveAgreementUpdate paused = delayed.Update(sentence, null, 0, 1400, 4500, true, true);
            Check(paused.CommittedText == "Yes. That works.", "two matching periods and a real pause confirm the final sentence");

            LocalAgreementCommitter firstSingle = new LocalAgreementCommitter();
            firstSingle.Update(new[] { Word(100, 320, "And.") }, null, 0, 700, 4500);
            Check(firstSingle.Update(new[] { Word(100, 320, "And."), Word(350, 580, "Also.") },
                null, 0, 850, 4500).CommittedText == "And", "right context alone cannot punctuate the first single committed word");
            Check(firstSingle.Update(new[] { Word(100, 320, "And."), Word(350, 580, "also."), Word(610, 850, "whatever") },
                null, 0, 1200, 4500).CommittedText == "And also", "lowercase right context vetoes matching periods");

            LocalAgreementCommitter timing = new LocalAgreementCommitter();
            AsrWord[] closing = { Word(100, 350, "That's"), Word(400, 650, "enough.") };
            timing.Update(closing, null, 0, 1000, 4500, false, true);
            Check(timing.Update(closing, null, 0, 1100, 4500, false, true).CommittedText == "That's enough",
                "matching terminal punctuation waits at the edge");
            AsrWord[] continuation = { Word(1000, 1350, "Next") };
            Check(timing.Update(continuation, null, 900, 1600, 4500, true, false).CommittedText == "That's enough",
                "synthetic timestamps cannot confirm an acoustic pause");
            Check(timing.Update(continuation, null, 900, 1700, 4500, true, true).NewlyCommittedText == ". Next",
                "a measured gap and capitalized continuation can restore a pending period without re-emitting the boundary word");
            LocalAgreementCommitter pauseOnly = new LocalAgreementCommitter();
            pauseOnly.Update(closing, null, 0, 1000, 4500, false, true);
            Check(pauseOnly.Update(closing, null, 0, 1100, 4500, true, false).CommittedText == "That's enough",
                "an explicit pause needs real timestamps even when punctuation matches");
            Check(pauseOnly.Update(closing, null, 0, 1200, 4500, true, true).NewlyCommittedText == ".",
                "re-emitted punctuation can commit on a genuine pause without right context");
            LocalAgreementCommitter fallbackPause = new LocalAgreementCommitter();
            fallbackPause.Update(null, "That's enough.", 0, 1000, 4500, true, false);
            Check(fallbackPause.Update(null, "That's enough.", 0, 1100, 4500, true, false).CommittedText == "That's",
                "fallback's evenly distributed edge stays tentative despite the pause flag");

            LocalAgreementCommitter dotted = new LocalAgreementCommitter();
            AsrWord[] dottedWords = { Word(100, 300, "Use"), Word(310, 560, "Node.js"), Word(570, 790, "2.0"),
                Word(800, 950, "e.g."), Word(960, 1120, "U.S."), Word(1130, 1300, "docs...") };
            dotted.Update(dottedWords, null, 0, 1600, 4500);
            Check(dotted.Update(dottedWords, null, 0, 1700, 4500).CommittedText == "Use Node.js 2.0 e.g. U.S. docs",
                "internal dots and abbreviations are lexical text, and an ellipsis waits for the next word like a full stop");

            // A stop settled in a pause was heard without the words after it: until the next word is settled, the newest decode decides.
            foreach (string stop in new[] { ".", "...", "\u2026" })
            {
                foreach (bool ends in new[] { false, true })
                {
                    LocalAgreementCommitter thinking = new LocalAgreementCommitter();
                    AsrWord[] before = { Word(100, 300, "We"), Word(310, 500, "went"), Word(510, 700, "to" + stop) };
                    thinking.Update(before, null, 0, 1200, 4500, true, true);
                    Check(thinking.Update(before, null, 0, 1300, 4500, true, true).CommittedText == "We went to" + stop, "the pause settles " + stop);
                    Check(thinking.Update(before, null, 0, 2400, 4500, true, true).CommittedText == "We went to" + stop, "and keeps it");
                    AsrWord[] after = { before[0], before[1], Word(510, 700, ends ? "to" + stop : "to"), Word(2600, 2900, "London"), Word(2950, 3300, "then") };
                    string expected = ends ? "We went to" + stop : "We went to";
                    string now = thinking.Update(after, null, 0, 3100, 4500, false, true).CommittedText;
                    Check(now == expected, stop + " the next word decides (" + now + ")");
                    now = thinking.Update(after, null, 0, 3700, 4500, false, true).CommittedText;
                    Check(now == expected + " London then", stop + " and then it stays (" + now + ")");
                }
            }
            // The first decode with the word after the pause may be wrong: one more word decides about the stop and the capital.
            // A comma then is a full stop when nothing else was heard in the whole pause, for 1.5 s at least. No stop at all is none.
            foreach (string[] c in new[] {
                new[] { "home", "then", "home.", "Then", "We went home. Then it", "home." }, new[] { "home.", "Then", "home,", "then", "We went home. Then it", "home." },
                new[] { "home,", "then", "home,", "then", "We went home. Then it", "home." }, new[] { "home.", "Then", "home", "then", "We went home then it", "home." },
                new[] { "home.", "Then", "home,", "then", "We went home, then it", "home..." }, new[] { "home.", "Then", "home,", "then", "We went home, then it", "home," },
                new[] { "home.", "Then", "home,", "then", "We went home, then it", "home.", "breath" },
                new[] { "home.", "then", "home.", "then", "We went home. then it", "home." }, new[] { "home.", "iPhone", "home,", "iPhone", "We went home. iPhone it", "home." } })
            {
                LocalAgreementCommitter open = new LocalAgreementCommitter();
                AsrWord[] end = { Word(100, 300, "We"), Word(310, 500, "went"), Word(510, 700, "home.") };
                open.Update(end, null, 0, 1200, 4500, true, true);
                open.Update(end, null, 0, 1300, 4500, true, true);
                open.Update(new[] { end[0], end[1], Word(510, 700, c[5]) }, null, 0, 1600, 4500, true, true);
                if (c.Length == 6) open.Update(end, null, 0, 2200, 4500, true, true);
                AsrWord[] first = { end[0], end[1], Word(510, 700, c[0]), Word(2600, 2900, c[1]), Word(2950, 3300, "it") };
                open.Update(first, null, 0, 3100, 4500, false, true);
                LiveAgreementUpdate one = open.Update(first, null, 0, 3300, 4500, false, true);
                string settled = c[5] == "home." && c[0] == "home," ? "home. Then" : c[0] + " " + c[1];
                Check(one.CommittedText == "We went " + settled && one.OpenFrom == "We went home".Length, "the word after the pause leaves the stop open (" + one.CommittedText + ")");
                AsrWord[] second = { end[0], end[1], Word(510, 700, c[2]), Word(2600, 2900, c[3]), Word(2950, 3300, "it"), Word(3350, 3600, "rained") };
                LiveAgreementUpdate two = open.Update(second, null, 0, 3800, 4500, false, true);
                Check(two.CommittedText == c[4] && two.OpenFrom == -1, "the next one settles it (" + two.CommittedText + ")");
            }
            // The window slides on until only a piece of the last word is left: that says nothing about its stop.
            foreach (string stop in new[] { "...", "." })
            {
                LocalAgreementCommitter piece = new LocalAgreementCommitter();
                AsrWord[] whole = { Word(100, 300, "We"), Word(310, 500, "went"), Word(510, 700, "home" + stop) };
                for (int at = 1200; at <= 2400; at += 400) piece.Update(whole, null, 0, at, 4500, true, true);
                piece.Update(new[] { Word(600, 700, stop == "." ? "ome..." : "ome.") }, null, 600, 2800, 4500, true, true);
                AsrWord[] later = { whole[0], whole[1], Word(510, 700, "home,"), Word(3100, 3400, "then"), Word(3450, 3800, "it") };
                piece.Update(later, null, 0, 3900, 4500, false, true);
                string after = piece.Update(later, null, 0, 4300, 4500, false, true).CommittedText;
                Check(after.StartsWith(stop == "." ? "We went home. Then" : "We went home, then"), "a piece of the word changes nothing (" + after + ")");
            }
            LocalAgreementCommitter sameWords = new LocalAgreementCommitter();
            AsrWord[] same = { Word(100, 300, "We"), Word(310, 500, "want"), Word(510, 700, "it."), Word(2600, 2800, "It"), Word(2850, 3050, "it") };
            AsrWord[] beforeIt = { same[0], same[1], same[2] };
            sameWords.Update(beforeIt, null, 0, 1200, 4500, true, true);
            sameWords.Update(beforeIt, null, 0, 1300, 4500, true, true);
            sameWords.Update(new[] { same[0], same[1], same[2], same[3] }, null, 0, 3200, 4500, false, true);
            sameWords.Update(same, null, 0, 3500, 4500, false, true);
            string said = sameWords.Update(same, null, 0, 3800, 4500, false, true).CommittedText;
            Check(said == "We want it. It it", "the stop stands behind the first of the same words (" + said + ")");
            LocalAgreementCommitter longPause = new LocalAgreementCommitter();
            AsrWord[] home = { Word(100, 300, "We"), Word(310, 500, "went"), Word(510, 700, "home.") };
            longPause.Update(home, null, 0, 1200, 4500, true, true);
            longPause.Update(home, null, 0, 1300, 4500, true, true);
            AsrWord[] late2 = { Word(9000, 9300, "Then"), Word(9350, 9600, "we") };
            longPause.Update(late2, null, 5500, 10000, 4500, false, true);
            Check(longPause.Update(late2, null, 5600, 10100, 4500, false, true).CommittedText == "We went home. Then we", "a window that has lost the words before the pause keeps their stop");

            // Word times as Cohere 2B gives them next to a pause (invented sentences, real decodes).
            LocalAgreementCommitter late = new LocalAgreementCommitter(320);
            AsrWord[] three = { Word(3330, 3620, "before"), Word(3620, 3900, "half"), Word(3910, 4260, "past"), Word(4260, 4620, "three.") };
            late.Update(three, null, 2610, 4960, 4500);
            Check(late.Update(three, null, 2610, 5070, 4500).CommittedText == "before half past three", "the words before the pause are committed");
            late.Update(new[] { Word(3620, 3910, "Half"), Word(3930, 4260, "past"), Word(5050, 5130, "three.") }, null, 3620, 6510, 4500);
            LiveAgreementUpdate again = late.Update(new[] { Word(3620, 3910, "Half"), Word(3930, 4260, "past"), Word(5050, 5130, "three."),
                Word(6580, 6660, "I"), Word(6660, 6870, "am.") }, null, 3620, 6870, 4500);
            Check(again.LatestHypothesisText.Replace(".", "") == "before half past three I am", "the last word before a pause that moves into the silence is not new: " + again.LatestHypothesisText);

            LocalAgreementCommitter early = new LocalAgreementCommitter(320);
            AsrWord[] door = { Word(2510, 2750, "not"), Word(2750, 2840, "the"), Word(2840, 3130, "right"), Word(3140, 3510, "door.") };
            early.Update(door, null, 2510, 4200, 4500);
            early.Update(door, null, 2510, 4560, 4500);
            early.Update(new[] { Word(2510, 2750, "Not"), Word(2750, 2830, "the"), Word(2830, 3080, "right"), Word(3080, 3140, "door."),
                Word(3140, 3500, "It"), Word(5520, 5620, "was"), Word(5780, 6000, "very.") }, null, 2510, 6000, 4500);
            LiveAgreementUpdate kept = early.Update(new[] { Word(2860, 3100, "Right"), Word(3140, 3250, "door."), Word(3250, 3500, "It"),
                Word(5500, 5650, "was"), Word(5850, 6220, "very.") }, null, 2860, 6360, 4500);
            Check(kept.LatestHypothesisText.Replace(".", "") == "not the right door It was very", "the first word after a pause that moves before it is not lost: " + kept.LatestHypothesisText);

            // Really said twice across the pause: the second one is new.
            LocalAgreementCommitter twice = new LocalAgreementCommitter(320);
            AsrWord[] no = { Word(500, 650, "I"), Word(650, 950, "said"), Word(960, 1300, "no.") };
            twice.Update(no, null, 0, 1700, 4500);
            twice.Update(no, null, 0, 2000, 4500);
            Check(twice.Update(new[] { Word(650, 950, "Said"), Word(960, 1300, "no."), Word(3300, 3600, "No"), Word(3650, 3900, "wait.") },
                null, 300, 4000, 4500).LatestHypothesisText.Replace(".", "") == "I said no No wait", "a word repeated after the pause is kept");

            // Without a pause the times decide, whatever the text looks like.
            LocalAgreementCommitter close = new LocalAgreementCommitter(320);
            AsrWord[] was = { Word(500, 700, "it"), Word(700, 900, "was"), Word(900, 1200, "very") };
            close.Update(was, null, 0, 1600, 4500);
            close.Update(was, null, 0, 1700, 4500);
            Check(close.Update(new[] { Word(500, 700, "it"), Word(700, 900, "was"), Word(900, 1200, "very"), Word(1250, 1550, "very"), Word(1560, 1990, "cold") },
                null, 0, 2000, 4500).TentativeText == "very cold", "a word said twice without a pause is kept");

            // A number waits for the word after it: "one" becomes "112" while it is being said.
            LocalAgreementCommitter number = new LocalAgreementCommitter(320);
            number.Update(new[] { Word(270, 450, "had"), Word(450, 850, "counted"), Word(850, 1050, "one") }, null, 50, 1400, 4500);
            Check(number.Update(new[] { Word(270, 450, "had"), Word(450, 850, "counted"), Word(850, 1050, "one"), Word(1050, 1400, "hundred") },
                null, 50, 1520, 4500).CommittedText == "had counted", "an agreed number stays tentative until the next word is agreed: " + number.CommittedText + " | " + number.TentativeText);
            AsrWord[] visitors = { Word(270, 450, "had"), Word(450, 850, "counted"), Word(850, 1940, "112"), Word(1940, 2240, "visitors") };
            number.Update(visitors, null, 50, 2300, 4500);
            Check(number.Update(visitors, null, 50, 2600, 4500).CommittedText == "had counted 112 visitors", "the number is committed once, as it was heard last");
            LocalAgreementCommitter price = new LocalAgreementCommitter(320);
            AsrWord[] ticket = { Word(60, 370, "was"), Word(370, 860, "sixteen"), Word(870, 1260, "pounds"), Word(1260, 1650, "forty.") };
            price.Update(ticket, null, 0, 2000, 4500);
            Check(price.Update(ticket, null, 0, 2300, 4500).CommittedText == "was", "an amount is one number: \"16.40\" may still replace it");
            Check(price.Update(ticket, null, 0, 2400, 4500, true, true).CommittedText == "was", "a short pause does not end an amount");
            price.Update(ticket, null, 0, 2700, 4500, true, true);
            Check(price.CommittedText == "was sixteen pounds forty.", "1 s of silence ends it: " + price.CommittedText);
            LocalAgreementCommitter lastNumber = new LocalAgreementCommitter(320);
            AsrWord[] seven = { Word(100, 300, "seven"), Word(300, 600, "thirty.") };
            lastNumber.Update(seven, null, 0, 4400, 4500);
            Check(lastNumber.Update(seven, null, 0, 4600, 4500).CommittedText.StartsWith("seven thirty", StringComparison.Ordinal), "a number at the window limit is committed all the same");
        }

        private static float[] SpeechWithGap(int samples, int gapStart, int gapEnd)
        {
            float[] pcm = new float[samples];
            for (int i = 0; i < pcm.Length; i++)
                pcm[i] = i >= gapStart && i < gapEnd ? 0.001f : (float)(0.3 * Math.Sin(i * 0.05));
            return pcm;
        }

        private static void TestAutoRecoverAndTruncatedPropagation()
        {
            // A >= 6 s chunk whose decode truncates/loops is split at its quietest middle-40%
            // point, both halves decode cleanly, and the recovered text clears both flags.
            float[] tenSeconds = SpeechWithGap(10 * 16000, 76800, 83200);   // silence at 4.8-5.2 s (middle 40%)
            using (AsrClient client = Fake("auto-recover"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "auto-recover load");
                AsrTranscription res = client.Transcribe(tenSeconds, null);
                Check(res.Ok && res.Text == "alpha bravo charlie delta echo foxtrot golf hotel india juliet kilo lima",
                    "auto-recovery joins both halves: " + res.Text);
                Check(!res.Truncated && !res.Suspect && res.Chunks == 1, "accepted recovery clears Truncated/Suspect for the chunk");
            }

            // Recovery rejected (halves also truncated): original text and flags are preserved.
            using (AsrClient client = Fake("truncated"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "truncated load");
                AsrTranscription res = client.Transcribe(tenSeconds, null);
                Check(res.Ok && res.Truncated && !res.Suspect && res.Text.StartsWith("chunk", StringComparison.Ordinal),
                    "rejected recovery keeps the original truncated chunk");
            }

            // LocalOutcome.Truncated propagates through LocalTranscriber, and the 4-arg
            // TryGetPlanInfo reports the resolved model for the preset.
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(false, -1); }))
                {
                    local.Configure(FakeLocalConfig("truncated", models));
                    LocalOutcome outcome = local.Transcribe(LoudSpeech(16000), null);
                    Check(outcome.Ok && outcome.Truncated && !outcome.Suspect, "LocalOutcome.Truncated propagates from the worker");
                    LocalModelTier tier; AsrBackend backend; long freeVramMiB; string modelId;
                    Check(local.TryGetPlanInfo(out tier, out backend, out freeVramMiB, out modelId)
                        && tier == LocalModelTier.Other && backend == AsrBackend.Cpu && freeVramMiB == -1 && modelId == "fake-model",
                        "TryGetPlanInfo 4-arg reports tier/backend/VRAM/model: " + tier + "/" + backend + "/" + freeVramMiB + "/" + modelId);
                    LocalModelTier tier3; AsrBackend backend3; long free3;
                    Check(local.TryGetPlanInfo(out tier3, out backend3, out free3) && tier3 == tier && backend3 == backend && free3 == freeVramMiB,
                        "TryGetPlanInfo 3-arg still works");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private static void TestVadHelpersAndLiveSmoke()
        {
            // Trim range: [first speech - 250 ms, last speech end + 250 ms], clamped.
            int trimStart, trimEnd;
            VadSegmentInfo[] segments = { new VadSegmentInfo { StartSample = 32000, EndSample = 48000, StartMs = 2000, EndMs = 3000 } };
            Check(AsrWorker.TryComputeVadTrim(segments, 80000, 16000, out trimStart, out trimEnd) && trimStart == 28000 && trimEnd == 52000,
                "VAD trim pads speech by 250 ms each side: " + trimStart + "-" + trimEnd);
            Check(!AsrWorker.TryComputeVadTrim(new VadSegmentInfo[0], 80000, 16000, out trimStart, out trimEnd) && trimStart == 0 && trimEnd == 80000,
                "no VAD segments -> no trim");
            VadSegmentInfo[] edge = { new VadSegmentInfo { StartSample = 0, EndSample = 1600, StartMs = 0, EndMs = 100 } };
            Check(AsrWorker.TryComputeVadTrim(edge, 80000, 16000, out trimStart, out trimEnd) && trimStart == 0 && trimEnd == 5600,
                "VAD trim clamps to the audio start");

            // Trailing silence from the last VAD segment end.
            Check(AsrWorker.VadTrailingSilenceMs(segments, 5000) == 2000, "trailing silence = window end - last speech end");
            Check(AsrWorker.VadTrailingSilenceMs(new VadSegmentInfo[0], 5000) == 5000, "no VAD speech -> whole window is trailing silence");
            Check(AsrWorker.VadTrailingSilenceMs(null, 5000) == 5000, "null VAD segments -> whole window is trailing silence");

            // Peak energy gate for the no-speech fast path (-44 dBFS ~= 0.0063 peak).
            float[] quiet = new float[16000];
            for (int i = 0; i < quiet.Length; i++) quiet[i] = 0.002f;
            Check(AsrWorker.PeakDbfs(quiet, 0, quiet.Length) < -44.0, "0.002 peak is below -44 dBFS");
            float[] soft = new float[16000];
            for (int i = 0; i < soft.Length; i++) soft[i] = 0.01f;
            Check(AsrWorker.PeakDbfs(soft, 0, soft.Length) > -44.0 && AsrWorker.PeakDbfs(soft, 0, soft.Length) < -32.0, "0.01 peak (-40 dBFS) now survives the -44 dBFS gate (quiet one-word takes are not dropped)");
            float[] loudPcm = LoudSpeech(16000);
            Check(AsrWorker.PeakDbfs(loudPcm, 0, loudPcm.Length) > -44.0, "speech-level audio is above -44 dBFS");
            Check(AsrWorker.PeakDbfs(new float[16000], 0, 16000) == Double.NegativeInfinity, "silence peaks at -infinity dBFS");

            // Live smoke only when a real Silero VAD model + runtime + ASR model are present.
            string modelsRoot = Environment.GetEnvironmentVariable("MURMUR_ASR_MODELS") ?? @"D:\murmur-dev\models";
            string vadPath = Environment.GetEnvironmentVariable("MURMUR_VAD_MODEL");
            if (String.IsNullOrEmpty(vadPath)) vadPath = LocalModels.FindVadModelPath(modelsRoot);
            string runtime = Environment.GetEnvironmentVariable("MURMUR_ASR_RUNTIME")
                ?? @"D:\murmur-dev\runtime-private\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan";
            string asrModel = Environment.GetEnvironmentVariable("MURMUR_ASR_MODEL")
                ?? Path.Combine(modelsRoot, "cohere-transcribe-2.0-nano", "cohere-transcribe-2.0-nano-Q8_0.gguf");
            if (String.IsNullOrEmpty(vadPath) || !File.Exists(vadPath) || !File.Exists(asrModel) || !Directory.Exists(runtime))
            {
                Console.WriteLine("SKIP silero live smoke: VAD/ASR model or runtime not present on this machine.");
                return;
            }
            using (AsrClient client = new AsrClient(new AsrClientOptions { WorkerPath = self, RuntimeDirectory = runtime, ConnectTimeoutMs = 10000 }))
            {
                AsrLoadRequest load = new AsrLoadRequest { ModelPath = asrModel, Backend = AsrBackend.Cpu, VadModelPath = vadPath, MaxSystemRamPercent = 90 };
                AsrLoadResult loaded = client.Load(load);
                Check(loaded.Ok, "live VAD load: " + loaded.Message);
                AsrPreviewResult silent = client.Preview(new float[32000], 0, 1, null, 30000);
                Check(silent.Ok && silent.VadUsed && !silent.VadHasSpeech && silent.VadTrailingSilenceMs == 2000 && silent.Text == "",
                    "live VAD preview on silence: used=" + silent.VadUsed + " speech=" + silent.VadHasSpeech + " trailing=" + silent.VadTrailingSilenceMs);
                float[] speech = new float[48000];
                Array.Copy(LoudSpeech(32000), speech, 32000);
                AsrPreviewResult loudPreview = client.Preview(speech, 0, 2, null, 30000);
                Check(loudPreview.Ok && loudPreview.VadUsed, "live VAD preview reports VadUsed on every window");
                AsrTranscription trimmed = client.Transcribe(speech, null);
                Check(trimmed.Ok, "live VAD-trimmed final transcribe succeeds: " + trimmed.Message);
            }
        }

        // ---- Wave 3: direct Int16 transport, incremental stream replies, VAD fast-skip ---------

        private static short[] FloatsToInt16(float[] pcm)
        {
            short[] result = new short[pcm.Length];
            for (int i = 0; i < pcm.Length; i++)
            {
                float v = pcm[i] * 32768f;
                result[i] = v >= 32767f ? (short)32767 : v <= -32768f ? (short)-32768 : (short)Math.Round(v);
            }
            return result;
        }

        private static Int16SegmentWriter SegmentWriterOf(short[] data, int offset, int count, int[] pieceSizes)
        {
            short[] capturedData = data;
            int capturedOffset = offset;
            int capturedCount = count;
            int[] capturedPieces = pieceSizes;
            return delegate(Action<short[], int, int> emit)
            {
                int done = 0;
                int pieceIndex = 0;
                while (done < capturedCount)
                {
                    int piece = capturedPieces[pieceIndex % capturedPieces.Length];
                    pieceIndex++;
                    if (piece <= 0) piece = 1;
                    int batch = Math.Min(piece, capturedCount - done);
                    emit(capturedData, capturedOffset + done, batch);
                    done += batch;
                }
            };
        }

        private static void CheckBytesEqual(byte[] a, byte[] b, string what)
        {
            Check(a.Length == b.Length, what + " length: " + a.Length + " vs " + b.Length);
            for (int i = 0; i < a.Length; i++) Check(a[i] == b[i], what + " byte " + i);
        }

        private static void CheckPcmWithinLsb(float[] decoded, float[] source, string what)
        {
            Check(decoded.Length == source.Length, what + " sample count");
            for (int i = 0; i < source.Length; i++)
                Check(Math.Abs(decoded[i] - source[i]) <= 0.00004f, what + " sample " + i + " within 1 LSB");
        }

        private static byte[] StreamedBytes(Action<Stream> write)
        {
            MemoryStream stream = new MemoryStream();
            write(stream);
            return stream.ToArray();
        }

        private static void TestInt16DirectTransport()
        {
            float[] pcm = new float[5000];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (float)(0.8 * Math.Sin(i * 0.013));
            pcm[0] = 1f; pcm[1] = -1f; pcm[4999] = 0.123456f;
            short[] pcm16 = FloatsToInt16(pcm);
            int[] pieces = { 1, 7, 333, 1024, 65 };

            // Transcribe: float Int16 wire, direct short[] slice, and segment writer are byte-identical.
            TranscribeRequest floatReq = new TranscribeRequest { Id = 501, Pcm = pcm, WireFormat = AsrPcmFormat.Int16, Vocabulary = new[] { "Murmur", "héllo" } };
            TranscribeRequest arrayReq = new TranscribeRequest { Id = 501, Pcm16 = pcm16, Pcm16Offset = 0, Pcm16Count = pcm16.Length, Vocabulary = new[] { "Murmur", "héllo" } };
            TranscribeRequest segmentReq = new TranscribeRequest { Id = 501, Pcm16Segments = SegmentWriterOf(pcm16, 0, pcm16.Length, pieces), Pcm16SegmentSampleCount = pcm16.Length, Vocabulary = new[] { "Murmur", "héllo" } };
            Frame floatFrame = floatReq.Encode();
            CheckBytesEqual(arrayReq.Encode().Payload, floatFrame.Payload, "transcribe Int16 array Encode parity");
            CheckBytesEqual(segmentReq.Encode().Payload, floatFrame.Payload, "transcribe Int16 segment Encode parity");
            float[] floatDecoded = TranscribeRequest.Decode(RoundTrip(floatFrame)).Pcm;
            TranscribeRequest arrayDecoded = TranscribeRequest.Decode(RoundTrip(arrayReq.Encode()));
            TranscribeRequest segmentDecoded = TranscribeRequest.Decode(RoundTrip(segmentReq.Encode()));
            Check(arrayDecoded.WireFormat == AsrPcmFormat.Int16 && segmentDecoded.WireFormat == AsrPcmFormat.Int16, "direct Int16 sources force the Int16 wire format");
            CheckPcmWithinLsb(arrayDecoded.Pcm, pcm, "transcribe array round trip");
            CheckPcmWithinLsb(segmentDecoded.Pcm, pcm, "transcribe segment round trip");
            CheckPcmWithinLsb(floatDecoded, arrayDecoded.Pcm, "transcribe float vs array decode");
            CheckBytesEqual(arrayReq.Encode().Payload, segmentReq.Encode().Payload, "transcribe array vs segment Encode");
            MemoryStream framed = new MemoryStream();
            FrameIo.Write(framed, floatFrame);
            CheckBytesEqual(StreamedBytes(delegate(Stream s) { arrayReq.WriteTo(s); }), framed.ToArray(), "transcribe array WriteTo parity");
            CheckBytesEqual(StreamedBytes(delegate(Stream s) { segmentReq.WriteTo(s); }), framed.ToArray(), "transcribe segment WriteTo parity");
            // Offset slice into a padded array encodes only the slice.
            short[] padded = new short[pcm16.Length + 10];
            for (int i = 0; i < padded.Length; i++) padded[i] = 12345;
            Array.Copy(pcm16, 0, padded, 5, pcm16.Length);
            TranscribeRequest sliceReq = new TranscribeRequest { Id = 501, Pcm16 = padded, Pcm16Offset = 5, Pcm16Count = pcm16.Length, Vocabulary = new[] { "Murmur", "héllo" } };
            CheckBytesEqual(sliceReq.Encode().Payload, floatFrame.Payload, "transcribe offset slice parity");

            // Preview: same three-way parity.
            PreviewRequest previewFloat = new PreviewRequest { Id = 502, Revision = 9, WindowStartMs = 1200, Pcm = pcm, WireFormat = AsrPcmFormat.Int16, Vocabulary = new[] { "Murmur" } };
            PreviewRequest previewArray = new PreviewRequest { Id = 502, Revision = 9, WindowStartMs = 1200, Pcm16 = pcm16, Pcm16Offset = 0, Pcm16Count = pcm16.Length, Vocabulary = new[] { "Murmur" } };
            PreviewRequest previewSegment = new PreviewRequest { Id = 502, Revision = 9, WindowStartMs = 1200, Pcm16Segments = SegmentWriterOf(pcm16, 0, pcm16.Length, pieces), Pcm16SegmentSampleCount = pcm16.Length, Vocabulary = new[] { "Murmur" } };
            CheckBytesEqual(previewArray.Encode().Payload, previewFloat.Encode().Payload, "preview Int16 array Encode parity");
            CheckBytesEqual(previewSegment.Encode().Payload, previewFloat.Encode().Payload, "preview Int16 segment Encode parity");
            CheckBytesEqual(StreamedBytes(delegate(Stream s) { previewSegment.WriteTo(s); }),
                StreamedBytes(delegate(Stream s) { FrameIo.Write(s, previewFloat.Encode()); }), "preview segment WriteTo parity");
            PreviewRequest previewDecoded = PreviewRequest.Decode(RoundTrip(previewSegment.Encode()));
            Check(previewDecoded.Id == 502 && previewDecoded.Revision == 9 && previewDecoded.WindowStartMs == 1200, "preview segment round trip fields");
            CheckPcmWithinLsb(previewDecoded.Pcm, pcm, "preview segment round trip");

            // StreamFeed: existing format byte carries Int16 cleanly; float32 legacy still decodes.
            StreamFeedRequest feedFloat = new StreamFeedRequest { Id = 503, Pcm = pcm, WireFormat = AsrPcmFormat.Int16 };
            StreamFeedRequest feedArray = new StreamFeedRequest { Id = 503, Pcm16 = pcm16, Pcm16Offset = 0, Pcm16Count = pcm16.Length };
            StreamFeedRequest feedSegment = new StreamFeedRequest { Id = 503, Pcm16Segments = SegmentWriterOf(pcm16, 0, pcm16.Length, pieces), Pcm16SegmentSampleCount = pcm16.Length };
            CheckBytesEqual(feedArray.Encode().Payload, feedFloat.Encode().Payload, "stream feed Int16 array Encode parity");
            CheckBytesEqual(feedSegment.Encode().Payload, feedFloat.Encode().Payload, "stream feed Int16 segment Encode parity");
            CheckBytesEqual(StreamedBytes(delegate(Stream s) { feedSegment.WriteTo(s); }),
                StreamedBytes(delegate(Stream s) { FrameIo.Write(s, feedFloat.Encode()); }), "stream feed segment WriteTo parity");
            StreamFeedRequest feedDecoded = StreamFeedRequest.Decode(RoundTrip(feedSegment.Encode()));
            Check(feedDecoded.Id == 503 && feedDecoded.WireFormat == AsrPcmFormat.Int16, "stream feed segment round trip fields");
            CheckPcmWithinLsb(feedDecoded.Pcm, pcm, "stream feed segment round trip");
            StreamFeedRequest legacyFeed = new StreamFeedRequest { Id = 504, Pcm = new float[] { 0f, 0.25f, -1f }, WireFormat = AsrPcmFormat.Float32 };
            StreamFeedRequest legacyBack = StreamFeedRequest.Decode(RoundTrip(legacyFeed.Encode()));
            Check(legacyBack.Pcm.Length == 3 && legacyBack.Pcm[1] == 0.25f && legacyBack.Pcm[2] == -1f, "legacy float32 stream feed still decodes");

            // Broken segment writers and out-of-range slices fail as protocol errors, never silently.
            TranscribeRequest shortWriter = new TranscribeRequest { Id = 505, Pcm16Segments = SegmentWriterOf(pcm16, 0, 100, pieces), Pcm16SegmentSampleCount = pcm16.Length };
            ExpectProtocolError(delegate { shortWriter.Encode(); }, "segment writer short count rejected on Encode");
            ExpectProtocolError(delegate { shortWriter.WriteTo(new MemoryStream()); }, "segment writer short count rejected on WriteTo");
            TranscribeRequest badSlice = new TranscribeRequest { Id = 506, Pcm16 = pcm16, Pcm16Offset = pcm16.Length, Pcm16Count = 10 };
            ExpectProtocolError(delegate { badSlice.Encode(); }, "Int16 slice past the array rejected");

            // Round trip through the real client/worker process boundary (fake engine).
            using (AsrClient client = Fake("ok"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "int16 transport load");
                float[] speech = LoudSpeech(16000);
                short[] speech16 = FloatsToInt16(speech);
                AsrTranscription byArray = client.Transcribe(speech16, 0, speech16.Length, null);
                Check(byArray.Ok && byArray.Text.StartsWith("chunk0", StringComparison.Ordinal), "client Transcribe Int16 array: " + byArray.Error + " " + byArray.Message);
                AsrTranscription bySegment = client.Transcribe(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length, null);
                Check(bySegment.Ok && bySegment.Text.StartsWith("chunk", StringComparison.Ordinal), "client Transcribe Int16 segments: " + bySegment.Error + " " + bySegment.Message);
                TranscribeRequest requestObject = new TranscribeRequest();
                requestObject.Pcm16 = speech16;
                requestObject.Pcm16Count = speech16.Length;
                Check(client.Transcribe(requestObject).Ok, "client Transcribe request-object Int16");
                AsrPreviewResult previewBySegment = client.Preview(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length, 0, 3, null, 8000);
                Check(previewBySegment.Ok && previewBySegment.Text == "preview hello world", "client Preview Int16 segments: " + previewBySegment.Error + " " + previewBySegment.Message);
                AsrPreviewResult previewByArray = client.PreviewInt16(speech16, 0, speech16.Length, 0, 4, null, 8000);
                Check(previewByArray.Ok && previewByArray.Text == "preview hello world", "client PreviewInt16 array");
                PreviewRequest previewObject = new PreviewRequest();
                previewObject.Revision = 5;
                previewObject.Pcm16 = speech16;
                previewObject.Pcm16Count = speech16.Length;
                Check(client.Preview(previewObject, 8000).Ok, "client Preview request-object Int16");
                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "int16 transport stream begin");
                StreamUpdateResult clientFeedArray = client.StreamFeedInt16(speech16, 0, speech16.Length);
                Check(clientFeedArray.Ok && clientFeedArray.CommittedText == "fake" && clientFeedArray.FullText == "fake stream", "client StreamFeedInt16 array: " + clientFeedArray.Error + " " + clientFeedArray.Message);
                StreamUpdateResult clientFeedSegment = client.StreamFeed(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length);
                Check(clientFeedSegment.Ok && clientFeedSegment.IsDelta && clientFeedSegment.CommittedText == "fake" && clientFeedSegment.FullText == "fake stream",
                    "client StreamFeed segments reconstructs the repeated committed text as a delta");
                Check(client.StreamFinalize().Ok, "int16 transport stream finalize");
                Check(client.StreamReset().Ok, "int16 transport stream reset");
            }

            // LocalTranscriber Int16 entry points over the fake worker.
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(false, -1); }))
                {
                    local.Configure(FakeLocalConfig("ok", models));
                    float[] speech = LoudSpeech(16000);
                    short[] speech16 = FloatsToInt16(speech);
                    LocalOutcome bySegment = local.TranscribeInt16(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length, null);
                    Check(bySegment.Ok && bySegment.Text.StartsWith("chunk0", StringComparison.Ordinal), "LocalTranscriber.TranscribeInt16 segments: " + bySegment.Error + " " + bySegment.Message);
                    LocalOutcome byArray = local.TranscribeInt16(speech16, 0, speech16.Length, null);
                    Check(byArray.Ok && byArray.Text.StartsWith("chunk", StringComparison.Ordinal), "LocalTranscriber.TranscribeInt16 array");
                    // Over 10 minutes: chunked through range writers; the odd piece size makes
                    // source segments straddle the 10-minute boundary.
                    float[] longSpeech = LoudSpeech(601 * 16000);
                    short[] long16 = FloatsToInt16(longSpeech);
                    LocalOutcome longOutcome = local.TranscribeInt16(SegmentWriterOf(long16, 0, long16.Length, new[] { 999983, 17, 12345 }), long16.Length, null);
                    Check(longOutcome.Ok && longOutcome.Text.Contains("chunk") && longOutcome.AudioSeconds == 601.0,
                        "LocalTranscriber.TranscribeInt16 over 10 minutes chunks cleanly: " + longOutcome.Error + " " + longOutcome.Message);
                    AsrPreviewResult preview = local.PreviewInt16(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length, 0, 7, null, 8000);
                    Check(preview.Ok && preview.Text == "preview hello world", "LocalTranscriber.PreviewInt16 segments: " + preview.Error + " " + preview.Message);
                    AsrPreviewResult previewShort = local.PreviewInt16(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length, 8, null);
                    Check(previewShort.Ok && previewShort.Text == "preview hello world", "LocalTranscriber.PreviewInt16 convenience shape");
                    Check(local.StreamBegin(new StreamBeginRequest()).Ok, "LocalTranscriber Int16 stream begin");
                    Check(local.StreamFeedInt16(SegmentWriterOf(speech16, 0, speech16.Length, pieces), speech16.Length).Ok, "LocalTranscriber.StreamFeedInt16 segments");
                    Check(local.StreamFeedInt16(speech16, 0, speech16.Length).Ok, "LocalTranscriber.StreamFeedInt16 array");
                    Check(local.StreamFinalize().Ok, "LocalTranscriber Int16 stream finalize");
                    Check(local.StreamReset().Ok, "LocalTranscriber Int16 stream reset");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private static void TestIncrementalStreamDeltas()
        {
            // Wire level: a delta payload carries only the extension and round-trips its fields.
            StreamUpdateResult full = new StreamUpdateResult();
            full.Id = 78; full.CommittedText = "alpha bravo"; full.TentativeText = "tent2"; full.FullText = "alpha bravo tent2";
            full.Revision = 2; full.RunMs = 1.0;
            StreamUpdateResult delta = new StreamUpdateResult();
            delta.Id = 78; delta.CommittedText = ""; delta.TentativeText = "tent2"; delta.FullText = "";
            delta.IsDelta = true; delta.CommittedBaseLength = 5; delta.CommittedDelta = " bravo";
            delta.Revision = 2; delta.RunMs = 1.0;
            Check(delta.Encode().Payload.Length < full.Encode().Payload.Length, "delta payload is smaller than the full snapshot");
            StreamUpdateResult deltaBack = StreamUpdateResult.Decode(RoundTrip(delta.Encode()));
            Check(deltaBack.IsDelta && deltaBack.CommittedBaseLength == 5 && deltaBack.CommittedDelta == " bravo"
                && deltaBack.CommittedText == "" && deltaBack.TentativeText == "tent2", "delta wire round trip");
            // Legacy payloads end after IsFinal (bool + i32 + empty string = 9 trailing bytes missing).
            byte[] legacyPayload = new byte[full.Encode().Payload.Length - 9];
            Buffer.BlockCopy(full.Encode().Payload, 0, legacyPayload, 0, legacyPayload.Length);
            StreamUpdateResult legacy = StreamUpdateResult.Decode(new Frame(MessageType.StreamFeedReply, legacyPayload));
            Check(!legacy.IsDelta && legacy.CommittedBaseLength == 0 && legacy.CommittedDelta == "" && legacy.CommittedText == "alpha bravo",
                "legacy stream payload defaults delta fields to false/0/empty");

            // Evolving feeds: first is full, later ones are deltas the client reconstructs exactly.
            using (AsrClient client = Fake("stream-evolve"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "delta evolve load");
                StreamUpdateResult begin = client.StreamBegin(new StreamBeginRequest());
                Check(begin.Ok && !begin.IsDelta, "stream begin is a full snapshot");
                StreamUpdateResult feed1 = client.StreamFeed(new float[16000]);
                Check(feed1.Ok && !feed1.IsDelta && feed1.CommittedText == "alpha" && feed1.FullText == "alpha tent1", "first feed is full: " + feed1.CommittedText);
                StreamUpdateResult feed2 = client.StreamFeed(new float[16000]);
                Check(feed2.Ok && feed2.IsDelta && feed2.CommittedBaseLength == 5 && feed2.CommittedDelta == " bravo"
                    && feed2.CommittedText == "alpha bravo" && feed2.FullText == "alpha bravo tent2",
                    "second feed is a reconstructed delta: base=" + feed2.CommittedBaseLength + " delta=" + feed2.CommittedDelta + " committed=" + feed2.CommittedText);
                StreamUpdateResult feed3 = client.StreamFeed(new float[16000]);
                Check(feed3.Ok && feed3.IsDelta && feed3.CommittedDelta == " charlie" && feed3.CommittedText == "alpha bravo charlie"
                    && feed3.FullText == "alpha bravo charlie tent3", "third feed extends the delta chain");
                StreamUpdateResult final = client.StreamFinalize();
                Check(final.Ok && !final.IsDelta && final.IsFinal && final.CommittedText == "alpha bravo charlie"
                    && final.TentativeText == "" && final.FullText == "alpha bravo charlie", "finalize always sends a full snapshot");
                Check(client.StreamReset().Ok, "delta evolve reset");
                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "delta evolve re-begin");
                StreamUpdateResult afterReset = client.StreamFeed(new float[16000]);
                Check(afterReset.Ok && !afterReset.IsDelta && afterReset.CommittedText == "alpha", "feed after reset falls back to a full snapshot");
            }

            // Diverging committed text cannot delta: full snapshot, then extension deltas resume.
            using (AsrClient client = Fake("stream-diverge"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "delta diverge load");
                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "delta diverge begin");
                StreamUpdateResult feed1 = client.StreamFeed(new float[16000]);
                Check(feed1.Ok && !feed1.IsDelta && feed1.CommittedText == "alpha bravo", "diverge first feed full");
                StreamUpdateResult feed2 = client.StreamFeed(new float[16000]);
                Check(feed2.Ok && !feed2.IsDelta && feed2.CommittedDelta == "" && feed2.CommittedText == "gamma delta"
                    && feed2.FullText == "gamma delta tent2", "diverged feed falls back to a full snapshot: " + feed2.CommittedText);
                StreamUpdateResult feed3 = client.StreamFeed(new float[16000]);
                Check(feed3.Ok && feed3.IsDelta && feed3.CommittedBaseLength == 11 && feed3.CommittedDelta == " echo"
                    && feed3.CommittedText == "gamma delta echo", "extension after divergence deltas again");
                Check(client.StreamFinalize().Ok && client.StreamReset().Ok, "delta diverge finalize/reset");
            }

            // LocalTranscriber streaming passthrough with Int16 feeds reconstructs harness-side too.
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig("stream-evolve", models));
                    float[] speech = LoudSpeech(16000);
                    short[] speech16 = FloatsToInt16(speech);
                    Check(local.StreamBegin(new StreamBeginRequest()).Ok, "local delta begin");
                    StreamUpdateResult first = local.StreamFeedInt16(SegmentWriterOf(speech16, 0, speech16.Length, new[] { 4096, 17 }), speech16.Length);
                    Check(first.Ok && !first.IsDelta && first.CommittedText == "alpha", "local Int16 first feed full");
                    StreamUpdateResult second = local.StreamFeedInt16(speech16, 0, speech16.Length);
                    Check(second.Ok && second.IsDelta && second.CommittedText == "alpha bravo" && second.FullText == "alpha bravo tent2",
                        "local Int16 second feed reconstructed delta: " + second.CommittedText);
                    StreamUpdateResult final = local.StreamFinalize();
                    Check(final.Ok && !final.IsDelta && final.CommittedText == "alpha bravo", "local finalize is a full snapshot");
                    Check(local.StreamReset().Ok, "local delta reset");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private static void TestVadFastSkipMargins()
        {
            // Tight speech everywhere: both margins are fully voiced, so the skip fires.
            // (Modulated speech: frame RMS fluctuates like real syllables, unlike a steady tone.)
            Check(AsrWorker.HasSpeechAtBothMargins(ModulatedSpeech(3 * 16000), 16000), "tight 3 s speech skips VAD");
            Check(AsrWorker.HasSpeechAtBothMargins(ModulatedSpeech(34 * 16000), 16000), "34 s boundary still skips");
            Check(!AsrWorker.HasSpeechAtBothMargins(LoudSpeech(35 * 16000), 16000), "over 34 s never skips");
            Check(!AsrWorker.HasSpeechAtBothMargins(LoudSpeech(16000), 16000), "under 2 s never skips");
            Check(!AsrWorker.HasSpeechAtBothMargins(null, 16000) && !AsrWorker.HasSpeechAtBothMargins(new float[0], 16000), "no audio never skips");

            // Hum guard: a constant 60 Hz sine at -28 dBFS peak has speech-level RMS in every
            // margin frame but a flat frame-RMS envelope (max/min ~1.1), so it must NOT skip
            // the VAD, while modulated speech at both margins still skips.
            double humAmplitude = Math.Pow(10.0, -28.0 / 20.0);
            float[] hum = new float[3 * 16000];
            for (int i = 0; i < hum.Length; i++) hum[i] = (float)(humAmplitude * Math.Sin(2.0 * Math.PI * 60.0 * i / 16000.0));
            Check(!AsrWorker.HasSpeechAtBothMargins(hum, 16000), "constant 60 Hz hum at -28 dBFS does not skip VAD");
            Check(AsrWorker.HasSpeechAtBothMargins(ModulatedSpeech(3 * 16000), 16000), "modulated speech at both margins skips VAD");

            // Click-padded take: 2.5 s of quiet noise, one 8 ms click at 0.40 s inside the head
            // margin (a single speech frame), then speech. Must run the full VAD.
            float[] padded = new float[5 * 16000];
            for (int i = 0; i < padded.Length; i++) padded[i] = (float)(0.0008 * Math.Sin(i * 0.11));
            for (int i = 6400; i < 6400 + 128; i++) padded[i] = (i % 2 == 0) ? 0.9f : -0.9f;
            Array.Copy(LoudSpeech(40000), 0, padded, 40000, 40000);
            Check(!AsrWorker.HasSpeechAtBothMargins(padded, 16000), "single click in the head margin does not skip");

            // Quiet leading / trailing edges never skip.
            float[] quietLead = new float[4 * 16000];
            Array.Copy(LoudSpeech(3 * 16000), 0, quietLead, 16000, 3 * 16000);
            Check(!AsrWorker.HasSpeechAtBothMargins(quietLead, 16000), "1 s quiet lead-in does not skip");
            float[] quietTrail = new float[4 * 16000];
            Array.Copy(LoudSpeech(3 * 16000), 0, quietTrail, 0, 3 * 16000);
            Check(!AsrWorker.HasSpeechAtBothMargins(quietTrail, 16000), "1 s quiet tail does not skip");

            // Exactly four speech frames in each margin is the threshold (four 20 ms frames = 80 ms).
            float[] exactFour = new float[3 * 16000];
            FillLoud(exactFour, 0, 1280);
            FillLoud(exactFour, 16000, 16000);
            FillLoud(exactFour, exactFour.Length - 1280, 1280);
            Check(AsrWorker.HasSpeechAtBothMargins(exactFour, 16000), "four speech frames per margin skips");
            float[] onlyThree = new float[3 * 16000];
            FillLoud(onlyThree, 0, 960);
            FillLoud(onlyThree, 16000, 16000);
            FillLoud(onlyThree, onlyThree.Length - 1280, 1280);
            Check(!AsrWorker.HasSpeechAtBothMargins(onlyThree, 16000), "three head-margin speech frames does not skip");
        }

        private static void FillLoud(float[] pcm, int start, int count)
        {
            for (int i = 0; i < count; i++) pcm[start + i] = (float)(0.2 * Math.Sin((start + i) * 0.05));
        }

        // Speech-like stand-in at 16 kHz: the amplitude alternates every 20 ms frame between
        // 0.25 and 0.07, so frame RMS fluctuates (max/min ~3.6) like real syllable energy
        // instead of staying flat like a steady tone.
        private static float[] ModulatedSpeech(int samples)
        {
            float[] speech = new float[samples];
            for (int i = 0; i < speech.Length; i++)
            {
                double amplitude = ((i / 320) % 2 == 0) ? 0.25 : 0.07;
                speech[i] = (float)(amplitude * Math.Sin(i * 0.05));
            }
            return speech;
        }

        private static void TestLivePreviewSchedulerAndGuardrails()
        {
            // Tier selection.
            LivePreviewProfile cpu2B = LivePreviewScheduler.SelectProfile(LocalModelTier.Cohere2B, AsrBackend.Cpu, -1);
            Check(!cpu2B.Allowed, "2B on CPU is disabled");

            LivePreviewProfile gpu2B = LivePreviewScheduler.SelectProfile(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000);
            Check(gpu2B.Allowed && gpu2B.WindowMs == 3500 && gpu2B.MaxWindowMs == 4500 && gpu2B.StrideMs == 360 && gpu2B.FirstPreviewMs == 600
                && gpu2B.OverlapMs == 1000 && gpu2B.PollIntervalMs == 30 && gpu2B.TailStabilityMarginMs == 320, "2B on fast Vulkan keeps its cadence with a 320 ms stability margin");
            LivePreviewProfile gpu2BUnknown = LivePreviewScheduler.SelectProfile(LocalModelTier.Cohere2B, AsrBackend.Vulkan, -1);
            Check(gpu2BUnknown.Allowed && gpu2BUnknown.WindowMs == 3500 && gpu2BUnknown.MaxWindowMs == 4500 && gpu2BUnknown.StrideMs == 360 && gpu2BUnknown.FirstPreviewMs == 600, "2B on Vulkan with unknown VRAM uses the 3.5s/360ms cadence");
            Check(LivePreviewScheduler.MaxDuty == 0.45, "duty cap is 45%");

            LivePreviewProfile igpuNano = LivePreviewScheduler.SelectProfile(LocalModelTier.CohereNano, AsrBackend.Vulkan, 2048);
            Check(igpuNano.Allowed && igpuNano.WindowMs == 4500 && igpuNano.StrideMs == 350 && igpuNano.FirstPreviewMs == 650, "fast unified-memory GPU (>= MinSmallVramMiB): 4.5s/350ms");

            LivePreviewProfile lowVram = LivePreviewScheduler.SelectProfile(LocalModelTier.CohereNano, AsrBackend.Vulkan, 1024);
            Check(lowVram.Allowed && lowVram.WindowMs == 4500 && lowVram.MaxWindowMs == 6000 && lowVram.StrideMs == 650 && lowVram.FirstPreviewMs == 950
                && lowVram.PollIntervalMs == 40 && lowVram.TailStabilityMarginMs == 180, "low-VRAM iGPU: 4.5s/650ms, first at 950 ms");

            LivePreviewProfile cpuNano = LivePreviewScheduler.SelectProfile(LocalModelTier.CohereNano, AsrBackend.Cpu, -1);
            Check(cpuNano.Allowed && cpuNano.WindowMs == 4500 && cpuNano.MaxWindowMs == 5000 && cpuNano.StrideMs == 450 && cpuNano.FirstPreviewMs == 750
                && cpuNano.OverlapMs == 1100 && cpuNano.PollIntervalMs == 35 && cpuNano.TailStabilityMarginMs == 150, "CPU Nano: 4.5s/450ms, starts at 750 ms");

            // Power guardrails with injectable IPowerStateProvider.
            FakePowerProvider power = new FakePowerProvider();
            LivePreviewScheduler sched = new LivePreviewScheduler(power, false);
            string reason;

            // Zero battery throttling: power state never pauses live preview, at any charge
            // level, on battery or with Battery Saver on.
            string powerReason;
            Check(LivePreviewScheduler.CheckPower(new PowerState { OnAc = false, BatteryPercent = 5, BatterySaver = true }, false, out powerReason) && powerReason == "", "CheckPower always passes (battery, <25%, Battery Saver)");
            Check(LivePreviewScheduler.CheckPower(new PowerState { OnAc = false, BatteryPercent = null, BatterySaver = true }, true, out powerReason) && powerReason == "", "CheckPower always passes with allowOnBattery too");
            Check(LivePreviewScheduler.CheckPower(new PowerState(), false, out powerReason) && powerReason == "", "CheckPower always passes with unknown power");

            power.Current = new PowerState { OnAc = false, BatteryPercent = 80, BatterySaver = false };
            Check(sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason) && reason == "", "allowed on battery");

            power.Current = new PowerState { OnAc = true, BatteryPercent = 90, BatterySaver = true };
            Check(sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "allowed with Battery Saver on");

            power.Current = new PowerState { OnAc = true, BatteryPercent = 24, BatterySaver = false };
            Check(sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "allowed below 25% battery");

            power.Current = new PowerState { OnAc = true, BatteryPercent = 50, BatterySaver = false };
            Check(!sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, true, out reason), "disabled during meeting");
            Check(sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "allowed on AC");

            Check(!sched.PlanNext(599, 0, false, false).ShouldRun, "no GPU preview before 600 ms (2B)");
            PreviewWindowPlan p1 = sched.PlanNext(600, 0, false, false);
            Check(p1.ShouldRun && p1.WindowStartMs == 0 && p1.WindowEndMs == 600 && p1.SampleCount == 9600, "first 2B GPU preview at 600 ms");
            Check(!sched.PlanNext(959, 0, false, false).ShouldRun, "waits for the 360 ms stride");
            Check(!sched.PlanNext(960, 0, true, false).ShouldRun, "skips while preview in flight");
            Check(sched.PlanNext(960, 0, false, false).ShouldRun, "next GPU preview at the 360 ms stride");
            PreviewWindowPlan p2 = sched.PlanNext(4200, 3000, false, false);
            Check(p2.ShouldRun && p2.WindowStartMs == 2000 && p2.WindowEndMs == 4200, "retains 1.0 s of committed audio and trims the rest");

            // After a pause (3-6 s) the window hears 1.5 s of the words before it and 800 ms of the pause.
            PreviewWindowPlan memory = new PreviewWindowPlan { WindowStartMs = 4000, StartSample = 64000, SampleCount = 41600 };
            memory.AddMemory(48000, 96000, 0, 3500 * 16);
            Check(memory.WindowStartMs == 1500 && memory.StartSample == 24000 && memory.SampleCount == 81600
                && memory.CutStart == 51200 && memory.CutCount == 35200, "memory before the pause, and only 800 ms of the pause");
            AsrPreviewResult heard = new AsrPreviewResult { Words = new[] { new AsrWord { Text = "before", StartMs = 2600, EndMs = 3250 }, new AsrWord { Text = "after", StartMs = 3400, EndMs = 3700 } } };
            memory.ToTakeTime(heard);
            Check(heard.LeftOutMs == 2200 && heard.Words[0].StartMs == 2600 && heard.Words[0].EndMs == 3200
                && heard.Words[1].StartMs == 5600 && heard.Words[1].EndMs == 5900, "words go back to where they were said");
            PreviewWindowPlan full = new PreviewWindowPlan { WindowStartMs = 4000, StartSample = 64000, SampleCount = 48000 };
            full.AddMemory(48000, 96000, 0, 3500 * 16);
            Check(full.SampleCount - full.CutCount == 24000 + 12800 + 16000 && full.SampleCount - full.CutCount <= 3500 * 16, "a window with memory is not longer than one without");
            PreviewWindowPlan tight = new PreviewWindowPlan { WindowStartMs = 4000, StartSample = 64000, SampleCount = 60000 };
            tight.AddMemory(48000, 96000, 0, 3500 * 16);
            Check(tight.CutCount > 0 && tight.SampleCount - tight.CutCount == 60000, "it hears less of the words before rather than get longer");
            PreviewWindowPlan same = new PreviewWindowPlan { WindowStartMs = 6100, StartSample = 97600, SampleCount = 41600 };
            same.AddMemory(48000, 96000, 0, 3500 * 16);
            PreviewWindowPlan enough = new PreviewWindowPlan { WindowStartMs = 1000, StartSample = 16000, SampleCount = 84800 };
            enough.AddMemory(48000, 96000, 0, 3500 * 16);
            Check(same.StartSample == 97600 && same.CutCount == 0 && enough.StartSample == 16000 && enough.CutCount == 0,
                "a window behind the pause, or with enough words before it, stays as it is");

            // Mid-take unplugging / Battery Saver / low battery never pause preview.
            power.Current = new PowerState { OnAc = false, BatteryPercent = 10, BatterySaver = true };
            Check(sched.PlanNext(5500, 2000, false, false).ShouldRun && !sched.DisabledForTake, "unplugging mid-take (with Battery Saver, low battery) never pauses preview");

            // Duty > 45% backoff: increases stride, then shrinks window, then disables.
            power.Current = new PowerState { OnAc = true, BatteryPercent = 100, BatterySaver = false };
            LivePreviewScheduler dutySched = new LivePreviewScheduler(power, false);
            Check(dutySched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "duty test start");
            int initialStride = dutySched.CurrentStrideMs;
            Check(dutySched.PlanNext(1100, 0, false, false).ShouldRun, "starts a timed preview");
            dutySched.RecordObservation(450.0, 1100.0, true, false);
            Check(dutySched.CurrentStrideMs == 1000 && !dutySched.DisabledForTake, "backs off to keep the measured cost within 45%");
            Check(!dutySched.PlanNext(2099, 0, false, false).ShouldRun && dutySched.PlanNext(2100, 0, false, false).ShouldRun,
                "honors the full duty cooldown before decoding again");
            for (int i = 0; i < 15; i++) dutySched.RecordObservation(80, 1100, true, false);
            Check(dutySched.CurrentStrideMs == initialStride, "healthy decodes recover from one-time session warm-up");

            // However slow every decode is, the preview goes on at the pace it can carry, and one cheap decode ends the wait.
            LivePreviewScheduler slowPc = new LivePreviewScheduler(power, false);
            Check(slowPc.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "slow PC test start");
            for (int i = 0; i < 20; i++) slowPc.RecordObservation(2400, 5000, true, false);
            Check(!slowPc.DisabledForTake && slowPc.CurrentStrideMs == 5334, "twenty slow decodes only pay the duty cooldown, stride=" + slowPc.CurrentStrideMs);
            slowPc.RecordObservation(80, 4500, true, false);
            Check(slowPc.CurrentStrideMs == 350, "the first cheap decode restores the cadence, stride=" + slowPc.CurrentStrideMs);

            LivePreviewScheduler coverage = new LivePreviewScheduler(power, false);
            Check(coverage.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "coverage test start");
            Check(coverage.PlanNext(3350, 0, false, false).WindowStartMs == 0, "nominal window starts at the beginning");
            coverage.RecordObservation(150.0, 3350.0, true, false);
            PreviewWindowPlan expanded = coverage.PlanNext(3900, 0, false, false);
            Check(expanded.ShouldRun && expanded.WindowStartMs == 0 && expanded.SampleCount == 62400, "window grows beyond 3.5 seconds without sliding");
            PreviewWindowPlan cap = coverage.PlanNext(4500, 0, false, false);
            Check(cap.ShouldRun && cap.WindowStartMs == 0 && cap.SampleCount == 72000, "force-commit window covers the entire first 4.5 seconds");
            coverage.RecordObservation(150.0, 4500.0, true, false);
            LocalAgreementCommitter stalled = new LocalAgreementCommitter(coverage.TailStabilityMarginMs);
            stalled.Update(new[] { Word(100, 800, "alpha") }, null, expanded.WindowStartMs, expanded.WindowEndMs, coverage.MaxWindowMs);
            LiveAgreementUpdate forced = stalled.Update(new[] { Word(100, 800, "beta") }, null, cap.WindowStartMs, cap.WindowEndMs, coverage.MaxWindowMs);
            Check(forced.ForcedCommit && forced.CommittedText == "beta", "first-word disagreement still has audio available at force commit");
            Check(coverage.PlanNext(4920, 800, false, false).WindowStartMs == 420, "expansion retains useful overlap behind a nonzero frontier");
            coverage.RecordObservation(150.0, 4500.0, true, false);
            Check(coverage.PlanNext(5380, 800, false, false).WindowStartMs == 800, "first stride past the force deadline still covers the frontier");

            // A cheap first window must not make normal full windows look like a slowdown.
            LivePreviewScheduler cpuSched = new LivePreviewScheduler(power, false);
            Check(cpuSched.BeginTake(LocalModelTier.CohereNano, AsrBackend.Cpu, -1, false, out reason), "CPU drift test start");
            cpuSched.RecordObservation(90.0, 1100.0, true, false);
            cpuSched.RecordObservation(120.0, 1800.0, true, false);
            for (int i = 0; i < 12; i++) cpuSched.RecordObservation(300.0, 5000.0, true, false);
            Check(!cpuSched.DisabledForTake && cpuSched.CurrentStrideMs == 667, "normal full windows only pay the duty cooldown, stride=" + cpuSched.CurrentStrideMs);

            // One CPU spike pays its cooldown, then the cadence and the skipped audio both recover.
            LivePreviewScheduler spike = new LivePreviewScheduler(power, false);
            Check(spike.BeginTake(LocalModelTier.CohereNano, AsrBackend.Cpu, -1, false, out reason), "spike test start");
            Check(spike.PlanNext(10000, 9000, false, false).WindowStartMs == 7900, "normal CPU window keeps 1.1 s of context");
            spike.RecordObservation(1200.0, 2300.0, true, false);
            Check(!spike.PlanNext(12666, 9000, false, false).ShouldRun, "the spike still pays its 2.7 s cooldown");
            PreviewWindowPlan afterSpike = spike.PlanNext(12667, 9000, false, false);
            Check(afterSpike.ShouldRun && afterSpike.WindowStartMs == 7900, "a late decode reaches back to the commit frontier, start=" + afterSpike.WindowStartMs);
            spike.RecordObservation(200.0, 6900.0, true, false);
            Check(spike.CurrentStrideMs == 450 && !spike.DisabledForTake, "one cheap decode restores the cadence: stride=" + spike.CurrentStrideMs);

            // CancelLastTrigger reverts the trigger so a silent window does not burn the stride, and
            // sets a 150 ms silence backoff so silent polls do not re-snapshot every 30 ms.
            LivePreviewScheduler cancelSched = new LivePreviewScheduler(power, false);
            Check(cancelSched.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "cancel test start");
            Check(cancelSched.PlanNext(650, 0, false, false).ShouldRun, "cancel test first trigger");
            cancelSched.CancelLastTrigger();
            Check(cancelSched.SilenceCooldownUntilAudioMs == 800, "cancel sets silenceCooldownUntilAudioMs = totalAudioMs + 150");
            Check(!cancelSched.PlanNext(650, 0, false, false).ShouldRun, "silence backoff blocks an immediate re-plan at the same audio point");
            Check(!cancelSched.PlanNext(799, 0, false, false).ShouldRun, "silence backoff holds until 150 ms of audio later");
            Check(cancelSched.PlanNext(800, 0, false, false).ShouldRun, "silence backoff expires after 150 ms");
            Check(cancelSched.PlanNext(1150, 0, false, false).ShouldRun, "second trigger at the stride");
            cancelSched.CancelLastTrigger(1150);
            Check(cancelSched.SilenceCooldownUntilAudioMs == 1300, "explicit totalAudioMs overload sets the backoff from that point");
            Check(!cancelSched.PlanNext(1299, 0, false, false).ShouldRun, "reverted trigger held by the silence backoff");
            Check(cancelSched.PlanNext(1300, 0, false, false).ShouldRun, "reverted trigger fires again when the backoff expires");
            cancelSched.CancelLastTrigger();
            Check(cancelSched.SilenceCooldownUntilAudioMs == 1450, "no-arg cancel backoffs from the last trigger point");

            // Windows without sound, or that the worker skipped: they continue a pause that was heard, they never begin one.
            foreach (AsrPreviewResult unheard in new[] { null, new AsrPreviewResult { VadUsed = true } })
                foreach (int silence in new[] { 300, 900 })
                {
                    LivePreviewScheduler quietSched = new LivePreviewScheduler(power, false);
                    Check(quietSched.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "quiet voice test start");
                    quietSched.NoteSilence(3100, 3100 + silence, new AsrPreviewResult { VadUsed = true, VadHasSpeech = true });
                    for (int end = 4000; end <= 6000; end += 500) quietSched.NoteSilence(end - 3500, end, unheard);
                    int pauseStart, pauseEnd, soundStart;
                    bool found = quietSched.LastPause(out pauseStart, out pauseEnd, out soundStart);
                    Check(silence > 600 ? found && pauseStart == 3100 * 16 && pauseEnd == 6000 * 16 : !found,
                        "a quiet voice is no pause (" + found + ", " + pauseStart / 16 + "-" + pauseEnd / 16 + ")");
                }

            // Pause-triggered preview: a detected pause fires after 120 ms instead of the stride.
            LivePreviewScheduler pauseSched = new LivePreviewScheduler(power, false);
            Check(pauseSched.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "pause test start");
            Check(pauseSched.PlanNext(650, 0, false, false).ShouldRun, "pause test first trigger");
            Check(!pauseSched.PlanNext(800, 0, false, false).ShouldRun, "150 ms is inside the 350 ms stride without a pause");
            Check(pauseSched.PlanNext(800, 0, false, false, true).ShouldRun, "pause fires the preview after 120 ms");

            // First-commit accelerator: the 2nd decode may fire after max(200 ms, dutyCooldown).
            LivePreviewScheduler accel = new LivePreviewScheduler(power, false);
            Check(accel.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "accelerator test start");
            Check(accel.PlanNext(650, 0, false, false).ShouldRun, "accelerator first trigger");
            accel.RecordObservation(80.0, 1100.0, true, false);   // dutyCooldown 178 ms, calibrationCount 1
            Check(!accel.PlanNext(849, 0, false, false).ShouldRun, "accelerator still honors max(200 ms, dutyCooldown) (199 < 200)");
            Check(accel.PlanNext(850, 0, false, false).ShouldRun, "accelerator fires the 2nd decode at 200 ms, before the 350 ms stride");

            // The model is still loading when the take starts (first take after the idle unload, a slow or busy PC).
            foreach (int ready in new[] { 5000, 8000, 12000, 25000, 35000 })
            {
                string hole = LateEngine(LocalModelTier.Cohere2B, AsrBackend.Vulkan, ready, 0.045);
                Check(hole == "", "every word is committed when the engine is ready after " + ready + " ms: " + hole);
                hole = LateEngine(LocalModelTier.CohereNano, AsrBackend.Cpu, ready, 0.077);
                Check(hole == "", "and on the CPU profile: " + hole);
            }

            // The long first decode of a slow PC neither stops the preview nor delays the next one for seconds.
            LivePreviewScheduler slow = new LivePreviewScheduler(power, false);
            Check(slow.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "slow start test");
            slow.PlanNext(600, 0, false, false);
            PreviewWindowPlan catchUp = slow.PlanNext(20000, 0, false, false);
            Check(catchUp.ShouldRun && catchUp.WindowStartMs == 0 && catchUp.WindowEndMs == 20000, "the first decode takes the whole take");
            slow.RecordObservation(4000.0, 20000.0, true, false);
            Check(!slow.DisabledForTake && slow.CurrentWindowMs == 3500 && slow.CurrentStrideMs < 1600, "one long decode does not count as a slow pace, stride=" + slow.CurrentStrideMs);
            PreviewWindowPlan afterCatchUp = slow.PlanNext(24000, 19600, false, false);
            Check(afterCatchUp.ShouldRun && afterCatchUp.WindowStartMs == 18600, "the next one takes what was said meanwhile, start=" + afterCatchUp.WindowStartMs);
            PreviewWindowPlan normal = slow.PlanNext(25600, 23000, false, false);
            Check(normal.ShouldRun && normal.WindowStartMs == 22000 && normal.WindowEndMs == 25600, "then the window is the normal one");

            // Two sentences while the model loads, then silence: only a few long decodes.
            LivePreviewScheduler quiet = new LivePreviewScheduler(power, false);
            Check(quiet.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "silence after a late start");
            quiet.PlanNext(600, 0, false, false);
            int longOnes = 0;
            for (int at = 9000; at < 29000; at += 360)
            {
                PreviewWindowPlan p = quiet.PlanNext(at, at < 9300 ? 0 : 5000, false, false);
                if (!p.ShouldRun) continue;
                quiet.RecordObservation(150.0, p.WindowEndMs - p.WindowStartMs, true, false);
                if (p.WindowEndMs - p.WindowStartMs > 7000) longOnes++;
            }
            Check(longOnes <= 4, "silence does not make every window longer, long decodes=" + longOnes);

            // A user who is silent first is no late start: the window slides as always.
            LivePreviewScheduler silent = new LivePreviewScheduler(power, false);
            Check(silent.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "silent start test");
            for (int at = 600; at < 9000; at += 160)
                if (silent.PlanNext(at, 0, false, false).ShouldRun) silent.CancelLastTrigger(at);
            PreviewWindowPlan spoke = silent.PlanNext(9200, 0, false, false);
            Check(spoke.ShouldRun && spoke.WindowStartMs == 4700, "silence at the start keeps the normal window, start=" + spoke.WindowStartMs);
            TestLateEngineAfterSilence();
        }

        // Nothing is said for longer than the longest window, and then the engine is late or its first decode is aborted.
        private static void TestLateEngineAfterSilence()
        {
            foreach (int silence in new[] { 8000, 29000, 32000, 45000, 100000 })
            foreach (int lateMs in new[] { 0, 2000, 12000 }) // 0: ready, but the first decode is aborted
            foreach (bool cpu in new[] { false, true })
            {
                string name = " (" + silence + " ms of silence, engine late by " + lateMs + " ms, " + (cpu ? "CPU" : "GPU") + ")", reason;
                LivePreviewScheduler scheduler = new LivePreviewScheduler(new FakePowerProvider(), false);
                scheduler.BeginTake(cpu ? LocalModelTier.CohereNano : LocalModelTier.Cohere2B, cpu ? AsrBackend.Cpu : AsrBackend.Vulkan, 6000, false, out reason);
                LocalAgreementCommitter committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
                int firstDecodeMs = 0, tries = 0;
                for (int now = 30; now <= silence + 30000; now += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(now, committer.CommittedEndMs, false, false);
                    if (!plan.ShouldRun) continue;
                    if (plan.WindowEndMs <= silence)
                    {
                        scheduler.CancelLastTrigger(now);
                        continue;
                    }
                    if (tries++ == 0 || now < silence + lateMs) continue;
                    if (firstDecodeMs == 0) firstDecodeMs = now;
                    List<AsrWord> heard = new List<AsrWord>();
                    for (int i = 0; silence + i * 400 + 350 <= plan.WindowEndMs; i++)
                        if (silence + i * 400 >= plan.WindowStartMs) heard.Add(Word(silence + i * 400, silence + i * 400 + 350, "w" + i));
                    double audioMs = plan.WindowEndMs - plan.WindowStartMs, runMs = Math.Max(100, audioMs * (cpu ? 0.077 : 0.045));
                    now += (int)(runMs / 30) * 30;
                    scheduler.RecordObservation(runMs, audioMs, true, false);
                    committer.Update(heard.ToArray(), null, plan.WindowStartMs, plan.WindowEndMs, scheduler.MaxWindowMs);
                }
                Check(firstDecodeMs > 0 && firstDecodeMs <= silence + lateMs + 1000, "a decode starts soon after the first sound: " + (firstDecodeMs - silence) + " ms" + name);
                string[] got = committer.LatestHypothesisText.Split(' ');
                for (int i = 0; i < got.Length; i++) Check(got[i] == "w" + i, "word " + i + " is " + got[i] + name);
                Check(got.Length > 60, "live words go on: " + got.Length + name);
            }
        }

        // One word every 400 ms for 45 s, an engine that answers "busy" until it is ready; returns the words that were never committed.
        private static string LateEngine(LocalModelTier tier, AsrBackend backend, int readyMs, double rtf)
        {
            LivePreviewScheduler scheduler = new LivePreviewScheduler(new FakePowerProvider(), false);
            string reason;
            scheduler.BeginTake(tier, backend, 6000, false, out reason);
            LocalAgreementCommitter committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
            for (int now = 30; now <= 45000; now += 30)
            {
                PreviewWindowPlan plan = scheduler.PlanNext(now, committer.CommittedEndMs, false, false);
                if (!plan.ShouldRun || now < readyMs) continue;
                double audioMs = plan.WindowEndMs - plan.WindowStartMs, runMs = Math.Max(100, audioMs * rtf);
                List<AsrWord> heard = new List<AsrWord>();
                for (int i = 0; i * 400 + 350 <= plan.WindowEndMs; i++)
                    if (i * 400 >= plan.WindowStartMs) heard.Add(Word(i * 400, i * 400 + 350, "w" + i));
                now += (int)(runMs / 30) * 30;
                scheduler.RecordObservation(runMs, audioMs, true, false);
                if (scheduler.DisabledForTake) return scheduler.DisabledReason;
                committer.Update(heard.ToArray(), null, plan.WindowStartMs, plan.WindowEndMs, scheduler.MaxWindowMs);
            }
            string[] got = committer.LatestHypothesisText.Split(' ');
            for (int i = 0; i < got.Length; i++)
                if (got[i] != "w" + i) return "word " + i + " is " + got[i];
            return got.Length < 95 ? "only " + got.Length + " words" : "";
        }

        private static void TestPreviewAbortAtKeyUp()
        {
            // Happy path on fake "ok" worker: preview returns words shifted by WindowStartMs.
            using (AsrClient okClient = Fake("ok"))
            {
                Check(okClient.Load(LoadFor(AsrBackend.Cpu)).Ok, "preview ok load");
                AsrPreviewResult cancelled = okClient.Preview(new float[16000], 0, 0, null, 5000, new CancellationToken(true));
                Check(cancelled.Aborted && cancelled.Error == AsrError.Cancelled, "a queued preview cancelled at key-up never starts");
                AsrPreviewResult res = okClient.Preview(new float[16000 * 3], 2000, 1, new[] { "Murmur" }, 5000);
                Check(res.Ok && !res.Aborted && res.Revision == 1 && res.WindowStartMs == 2000
                    && res.Words.Length >= 2 && res.Words[0].StartMs >= 2000, "preview returns shifted word timestamps");
            }

            // Abort-at-key-up path: preview runs slowly (10 s unless aborted), final Transcribe is fast.
            // Calling Transcribe (or CancelPreview + Transcribe) aborts the in-flight preview quickly so final is not delayed.
            using (AsrClient client = Fake("preview-slow"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "preview-slow load");
                AsrPreviewResult previewRes = null;
                ManualResetEventSlim started = new ManualResetEventSlim(false);
                Thread previewThread = new Thread(delegate ()
                {
                    started.Set();
                    previewRes = client.Preview(new float[16000 * 3], 0, 1, null, 15000);
                });
                previewThread.Start();
                started.Wait(5000);
                Thread.Sleep(250); // preview is now inside FakeEngine.RunPreview loop

                Stopwatch keyUp = Stopwatch.StartNew();
                client.CancelPreview();
                AsrTranscription finalRes = client.Transcribe(new float[16000 * 2], null);
                keyUp.Stop();
                Check(previewThread.Join(5000), "aborted preview thread exited");
                Check(previewRes != null && previewRes.Aborted && previewRes.Error == AsrError.Cancelled,
                    "in-flight preview was aborted: " + (previewRes == null ? "null" : previewRes.Error + " aborted=" + previewRes.Aborted));
                Check(finalRes.Ok && finalRes.Text.StartsWith("chunk", StringComparison.Ordinal),
                    "final transcribe succeeded right after abort: " + finalRes.Error + " " + finalRes.Message);
                Check(keyUp.ElapsedMilliseconds < 2500, "abort + final completed rapidly: " + keyUp.ElapsedMilliseconds + " ms");
            }
        }

        private static LocalEngineConfig FakeLocalConfig(string mode, string models)
        {
            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = self;
            config.WorkerArguments = new[] { "--fake-worker", mode };
            config.ModelsRoot = models;
            config.IdleMinutes = 1;
            return config;
        }

        private static void SetupFakeModels(string root, string models)
        {
            Touch(Path.Combine(models, "m", "fake-model.gguf"), 1024);
            Touch(Path.Combine(models, "runtime", LocalRuntime.FolderName, "transcribe.dll"), 1);
        }

        private static float[] LoudSpeech(int samples)
        {
            float[] speech = new float[samples];
            for (int i = 0; i < speech.Length; i++) speech[i] = (float)(0.2 * Math.Sin(i * 0.05));
            return speech;
        }

        private static void TestVulkanEmptyRetryAndBenchRecovery()
        {
            // Vulkan returns empty on sound, CPU finds text: only then is Vulkan struck.
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig("vulkan-empty", models));
                    LocalOutcome first = local.Transcribe(LoudSpeech(16000), null);
                    Check(first.Ok && first.Text.StartsWith("chunk", StringComparison.Ordinal) && first.Backend == "cpu" && first.RetriedOnCpu,
                        "vulkan-empty retries on CPU and returns its text: " + first.Error + " " + first.Message);
                    Check(new BenchStore(models).Get("test", "fake-model", AsrBackend.Vulkan) == null, "one confirmed strike does not mark Vulkan bad");
                    LocalOutcome second = local.Transcribe(LoudSpeech(16000), null);
                    Check(second.Ok && second.RetriedOnCpu, "second vulkan-empty take retries on CPU");
                    BenchRecord record = new BenchStore(models).Get("test", "fake-model", AsrBackend.Vulkan);
                    Check(record != null && record.Status == "bad", "two confirmed strikes mark Vulkan bad");
                    LocalOutcome third = local.Transcribe(LoudSpeech(16000), null);
                    Check(third.Ok && third.Backend == "cpu" && !third.RetriedOnCpu, "bad Vulkan plans CPU directly");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

            // Both backends empty (non-speech noise): never strike Vulkan.
            string root2 = LocalScratch();
            try
            {
                string models = Path.Combine(root2, "models");
                SetupFakeModels(root2, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig("empty-all", models));
                    for (int i = 0; i < 3; i++)
                    {
                        LocalOutcome outcome = local.Transcribe(LoudSpeech(16000), null);
                        Check(outcome.Ok && outcome.Text == "" && outcome.RetriedOnCpu, "empty on both backends returns the empty CPU outcome");
                    }
                    Check(new BenchStore(models).Get("test", "fake-model", AsrBackend.Vulkan) == null, "non-speech noise never marks Vulkan bad");
                }
            }
            finally { try { Directory.Delete(root2, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

            // An expired "bad" record lets Vulkan retry, and success overwrites it with "ok".
            string root3 = LocalScratch();
            try
            {
                string models = Path.Combine(root3, "models");
                SetupFakeModels(root3, models);
                BenchRecord stale = new BenchRecord();
                stale.Status = "bad";
                stale.Reason = "old failure";
                stale.CheckedUtc = DateTime.UtcNow.AddDays(-8).ToString("o", CultureInfo.InvariantCulture);
                new BenchStore(models).Put("test", "fake-model", AsrBackend.Vulkan, stale);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig("ok", models));
                    LocalOutcome outcome = local.Transcribe(LoudSpeech(16000), null);
                    Check(outcome.Ok && outcome.Backend == "vulkan", "expired bad record allows Vulkan again: " + outcome.Error + " " + outcome.Message);
                    BenchRecord recovered = new BenchStore(models).Get("test", "fake-model", AsrBackend.Vulkan);
                    Check(recovered != null && recovered.Status == "ok", "Vulkan success overwrites stale bad with ok");
                }
            }
            finally { try { Directory.Delete(root3, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private static void TestStreamClientWithFake()
        {
            using (AsrClient client = Fake("ok"))
            {
                AsrLoadResult loaded = client.Load(LoadFor(AsrBackend.Cpu));
                Check(loaded.Ok && loaded.SupportsStreaming, "fake load reports streaming support");
                StreamUpdateResult begin = client.StreamBegin(new StreamBeginRequest());
                Check(begin.Ok && begin.Id != 0, "stream begin ok");
                StreamUpdateResult feed = client.StreamFeed(new float[16000]);
                Check(feed.Ok && feed.Id != 0 && feed.Id != begin.Id && feed.CommittedText == "fake" && feed.TentativeText == "stream"
                    && feed.FullText == "fake stream" && feed.Revision > begin.Revision, "stream feed returns committed/tentative/full");
                StreamUpdateResult final = client.StreamFinalize();
                Check(final.Ok && final.IsFinal && final.TentativeText == "" && final.CommittedText == "fake stream", "stream finalize commits all text");
                Check(client.StreamReset().Ok, "stream reset ok");
            }

            // LocalTranscriber passthrough loads on demand at begin.
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig("ok", models));
                    StreamUpdateResult begin = local.StreamBegin(new StreamBeginRequest());
                    Check(begin.Ok && local.SupportsStreaming, "local stream begin loads and streams: " + begin.Message);
                    Check(local.StreamFeed(new float[16000]).Ok, "local stream feed ok");
                    Check(local.StreamFinalize().Ok, "local stream finalize ok");
                    Check(local.StreamReset().Ok, "local stream reset ok");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        // Finding #14: an abandoned stream is reset inside the engine before Run/RunPreview.
        private static void TestStreamResetGuard()
        {
            TranscribeEngine engine = new TranscribeEngine();
            FieldInfo streamActive = typeof(TranscribeEngine).GetField("streamActive", BindingFlags.NonPublic | BindingFlags.Instance);
            Check(streamActive != null, "TranscribeEngine tracks streamActive");
            streamActive.SetValue(engine, true);
            bool notLoaded = false;
            try { engine.Run(new float[16000], 0, 16000, null, delegate { return false; }); }
            catch (AsrException error) { notLoaded = error.Code == AsrError.NotLoaded; }
            Check(notLoaded && !(bool)streamActive.GetValue(engine), "Run resets an active stream before decoding (and clears the flag)");

            streamActive.SetValue(engine, true);
            notLoaded = false;
            try { engine.RunPreview(new float[16000], 0, 16000, null, delegate { return false; }); }
            catch (AsrException error) { notLoaded = error.Code == AsrError.NotLoaded; }
            Check(notLoaded && !(bool)streamActive.GetValue(engine), "RunPreview resets an active stream before decoding (and clears the flag)");

            streamActive.SetValue(engine, true);
            engine.StreamReset();
            Check(!(bool)streamActive.GetValue(engine), "StreamReset clears streamActive");
            streamActive.SetValue(engine, true);
            engine.Unload();
            Check(!(bool)streamActive.GetValue(engine), "Unload clears streamActive");
        }

        // Finding #17: IntegratedGpu reaches the worker memory gate (unit-level estimates are in
        // TestMemoryGate; here the load request itself carries the flag to the worker unchanged).
        private static void TestIntegratedGpuWiring()
        {
            using (AsrClient client = Fake("ok"))
            {
                AsrLoadRequest load = LoadFor(AsrBackend.Vulkan);
                load.IntegratedGpu = true;
                Check(client.Load(load).Ok && client.LastLoad != null && client.LastLoad.IntegratedGpu,
                    "IntegratedGpu survives Load and is recorded as the last load request");
            }
            Check(MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Vulkan, true)
                > MemoryGate.EstimateLoadBytes(1073741824L, AsrBackend.Vulkan, false),
                "integrated Vulkan estimate counts full weights against RAM");
        }

        // Finding #19: quiet noise never swaps Vulkan->CPU; once Vulkan has produced text, a short
        // empty clip is trusted as non-speech, but a substantial speech-level clip still cross-checks.
        // Vulkan timeout/OOM always retry on CPU.
        private static void TestVulkanVerifiedWorkingGate()
        {
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    float[] roomNoise = new float[16000];
                    for (int i = 0; i < roomNoise.Length; i++) roomNoise[i] = (float)(0.011 * Math.Sin(i * 0.05));
                    local.Configure(FakeLocalConfig("vulkan-empty", models));
                    LocalOutcome noise = local.Transcribe(roomNoise, null);
                    Check(noise.Ok && noise.Text == "" && noise.Backend == "vulkan" && !noise.RetriedOnCpu,
                        "sub-speech-level noise returns the empty Vulkan outcome without a CPU swap: backend=" + noise.Backend + " retried=" + noise.RetriedOnCpu);

                    local.Configure(FakeLocalConfig("ok", models));
                    LocalOutcome spoken = local.Transcribe(LoudSpeech(16000), null);
                    Check(spoken.Ok && spoken.Backend == "vulkan" && spoken.Text.StartsWith("chunk", StringComparison.Ordinal),
                        "Vulkan success establishes the verified-working flag");

                    local.Configure(FakeLocalConfig("vulkan-empty", models));
                    LocalOutcome shortEmpty = local.Transcribe(LoudSpeech(16000), null);
                    Check(shortEmpty.Ok && shortEmpty.Text == "" && shortEmpty.Backend == "vulkan" && !shortEmpty.RetriedOnCpu,
                        "verified Vulkan returning empty on a short clip is trusted, no swap ping-pong");

                    LocalOutcome longEmpty = local.Transcribe(LoudSpeech(32000), null);
                    Check(longEmpty.Ok && longEmpty.RetriedOnCpu && longEmpty.Backend == "cpu" && longEmpty.Text.StartsWith("chunk", StringComparison.Ordinal),
                        "verified Vulkan returning empty on a >=1.5s speech-level clip still cross-checks on CPU");
                    BenchRecord record = new BenchStore(models).Get("test", "fake-model", AsrBackend.Vulkan);
                    Check(record == null || record.Status != "bad", "one confirmed miss does not mark Vulkan bad");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

            foreach (string mode in new[] { "vulkan-oom", "vulkan-timeout" })
            {
                string modeRoot = LocalScratch();
                try
                {
                    string models = Path.Combine(modeRoot, "models");
                    SetupFakeModels(modeRoot, models);
                    using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                    {
                        local.Configure(FakeLocalConfig(mode, models));
                        LocalOutcome outcome = local.Transcribe(LoudSpeech(16000), null);
                        Check(outcome.Ok && outcome.RetriedOnCpu && outcome.Backend == "cpu"
                            && outcome.Text.StartsWith("chunk", StringComparison.Ordinal),
                            mode + " on Vulkan retries cleanly on CPU: " + outcome.Error + " " + outcome.Message);
                    }
                }
                finally { try { Directory.Delete(modeRoot, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }
        }

        // ---- Resume recycle and transient worker hiccups ------------------------------------------

        private static void TestPreviewErrorStreak()
        {
            LivePreviewScheduler sched = new LivePreviewScheduler(new FakePowerProvider(), false);
            string reason;
            Check(sched.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "error-streak take begins");
            int stride = sched.CurrentStrideMs;
            sched.RecordObservation(0, 1100, false, false);
            Check(sched.CurrentStrideMs == stride, "one worker error does not slow live preview down");
            for (int i = 0; i < 40; i++) sched.RecordObservation(0, 1100, false, false);
            Check(!sched.DisabledForTake && sched.CurrentStrideMs == LivePreviewScheduler.MaxErrorWaitMs, "errors never end it, it tries every two seconds: " + sched.CurrentStrideMs);
            sched.RecordObservation(80, 1100, true, false);
            Check(sched.CurrentStrideMs == stride, "a success ends the wait");
            sched.RecordObservation(8000, 0, false, false);
            Check(sched.CurrentStrideMs == 17778, "a decode that timed out is paid for: " + sched.CurrentStrideMs);
        }

        // One word every 400 ms for 60 s. The engine is slow for a while or always, or gone for a while.
        private static void TestLivePreviewUnderLoad()
        {
            // Letters: a word with a digit waits for the one after it.
            Func<int, string> name = delegate(int i) { return "w" + (char)('a' + i / 26) + (char)('a' + i % 26); };
            foreach (bool cpu in new[] { false, true })
            foreach (double factor in new[] { 1.0, 3, 5, 10, 0 })   // 0: the model is gone
            foreach (int loadMs in new[] { 5000, 20000, 60000 })
            {
                if (factor == 0 && loadMs == 60000) continue;
                string about = " (" + factor + "x for " + loadMs + " ms, " + (cpu ? "CPU" : "GPU") + ")", reason;
                LivePreviewScheduler scheduler = new LivePreviewScheduler(new FakePowerProvider(), false);
                scheduler.BeginTake(cpu ? LocalModelTier.CohereNano : LocalModelTier.Cohere2B, cpu ? AsrBackend.Cpu : AsrBackend.Vulkan, 6000, false, out reason);
                LocalAgreementCommitter committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
                int from = loadMs == 60000 ? 0 : 12000, to = from + loadMs, decodesAfter = 0;
                double busyMs = 0;
                for (int now = 30; now <= 60000; now += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(now, committer.CommittedEndMs, false, false);
                    if (!plan.ShouldRun) continue;
                    bool load = now >= from && now < to;
                    if (load && factor == 0) { scheduler.RecordObservation(0, 0, false, false); continue; }
                    double audioMs = plan.WindowEndMs - plan.WindowStartMs, runMs = (60 + audioMs * (cpu ? 0.056 : 0.035)) * (load ? factor : 1);
                    Check(runMs < 8000, "a decode ends before its time limit: " + runMs + about);
                    List<AsrWord> heard = new List<AsrWord>();
                    for (int i = 0; i * 400 + 350 <= plan.WindowEndMs; i++)
                        if (i * 400 >= plan.WindowStartMs) heard.Add(Word(i * 400, i * 400 + 350, name(i)));
                    now += (int)(runMs / 30) * 30;
                    busyMs += runMs;
                    scheduler.RecordObservation(runMs, audioMs, true, false);
                    Hear(scheduler, committer, plan, heard);
                    if (now > to && ++decodesAfter == 5)
                        Check(now - committer.CommittedEndMs < 4000 && scheduler.CurrentStrideMs < 900, "it has caught up five decodes after the load: " + (now - committer.CommittedEndMs) + " ms behind" + about);
                }
                Check(!scheduler.DisabledForTake && busyMs < 0.47 * 60000 + 4000, "it goes on, within its share of the time: " + busyMs + about);
                string[] got = committer.LatestHypothesisText.Split(' ');
                for (int i = 0; i < got.Length; i++) Check(got[i] == name(i), "word " + i + " is " + got[i] + about);
                Check(got.Length > (loadMs == 60000 && factor > 3 ? 60 : 130), "live words go on: " + got.Length + about);
            }
        }

        // As OnLivePreviewResult does it.
        private static void Hear(LivePreviewScheduler scheduler, LocalAgreementCommitter committer, PreviewWindowPlan plan, List<AsrWord> heard)
        {
            if (scheduler.HeardPart) committer.UpdatePart(heard.ToArray(), null, plan.WindowStartMs, plan.WindowEndMs, scheduler.MaxWindowMs, false, true);
            else committer.Update(heard.ToArray(), null, plan.WindowStartMs, plan.WindowEndMs, scheduler.MaxWindowMs);
            scheduler.UnsettledFromMs = committer.TentativeStartMs;
        }

        // A part of the audio ends within a word, and the recognizer puts the half word earlier than it was said.
        private static void TestWordsAtTheEndOfAPart()
        {
            LocalAgreementCommitter committer = new LocalAgreementCommitter();
            LiveAgreementUpdate update = committer.UpdatePart(new[] { Word(500, 900, "an"), Word(3000, 3400, "inter") }, null, 0, 4000, 30000, false, true);
            Check(update.CommittedText == "an" && update.CommittedChanged && update.NewlyCommittedText.Length > 0 && update.TentativeText == "inter", "a half word at the cut waits: " + update.CommittedText);
            update = committer.UpdatePart(new[] { Word(500, 900, "an"), Word(3000, 4300, "international"), Word(4400, 4800, "team"), Word(5000, 5400, "met") }, null, 0, 6500, 30000, false, true);
            Check(update.CommittedText == "an international team met", "the next part has all of it: " + update.CommittedText);

            // After 27 s unheard: everything in the first part is said in its last second, or it is one long word.
            foreach (int first in new[] { 0, 600, 5000, 7900, 8100, 8600 })
            foreach (int length in new[] { 350, 3000, 8300 })
            {
                string reason, about = " (first word at " + first + " ms, " + length + " ms long)";
                LivePreviewScheduler scheduler = new LivePreviewScheduler(new FakePowerProvider(), false);
                scheduler.BeginTake(LocalModelTier.CohereNano, AsrBackend.Cpu, 6000, false, out reason);
                committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
                int parts = 0, same = 0;
                long start = -1;
                for (int now = 750; now <= 90000; now += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(now, committer.CommittedEndMs, false, false);
                    if (!plan.ShouldRun) continue;
                    if (now > 3000 && now < 30000) { scheduler.RecordObservation(0, 0, false, true); continue; }
                    double audioMs = plan.WindowEndMs - plan.WindowStartMs;
                    scheduler.RecordObservation(audioMs * 0.7, audioMs, true, false);
                    List<AsrWord> heard = new List<AsrWord>();
                    for (int i = 0; first + i * (length + 50) < plan.WindowEndMs - 100; i++)
                    {
                        int from = first + i * (length + 50), to = from + length;
                        if (to > plan.WindowStartMs + 100) heard.Add(Word((int)Math.Max(from, plan.WindowStartMs), (int)Math.Min(to, plan.WindowEndMs), "w" + (char)('a' + i / 26) + (char)('a' + i % 26)));
                    }
                    if (scheduler.HeardPart)
                    {
                        parts++;
                        same = plan.WindowStartMs == start ? same + 1 : 0;
                        start = plan.WindowStartMs;
                        Check(same < 2, "the same part is not heard again and again" + about);
                    }
                    Hear(scheduler, committer, plan, heard);
                    now += (int)(audioMs * 0.7);
                }
                Check(parts > 1 && committer.CommittedEndMs > 20000, "it goes on: " + parts + " parts, to " + committer.CommittedEndMs + about);
            }
        }

        // Decoding takes almost as long as the audio, after a gap of 12 s: a part has to be short enough to be finished in time.
        private static void TestVerySlowCatchUp()
        {
            foreach (double cost in new[] { 0.9, 1.2 })
            {
                string reason;
                LivePreviewScheduler scheduler = new LivePreviewScheduler(new FakePowerProvider(), false);
                scheduler.BeginTake(LocalModelTier.CohereNano, AsrBackend.Cpu, 6000, false, out reason);
                LocalAgreementCommitter committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
                int late = 0;
                long gapEnd = 0;
                for (int now = 30; now <= 180000; now += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(now, committer.CommittedEndMs, false, false);
                    if (!plan.ShouldRun) continue;
                    if (now > 8000 && now < 20000) { scheduler.RecordObservation(0, 0, false, true); continue; }
                    double audioMs = plan.WindowEndMs - plan.WindowStartMs, runMs = audioMs * (now < 8000 ? 0.1 : cost);
                    if (now >= 20000 && gapEnd == 0) gapEnd = committer.CommittedEndMs;
                    now += (int)Math.Min(runMs, 8000);
                    if (runMs > 8000)
                    {
                        late++;
                        scheduler.RecordObservation(8000, 0, false, false);
                        continue;
                    }
                    scheduler.RecordObservation(runMs, audioMs, true, false);
                    List<AsrWord> heard = new List<AsrWord>();
                    for (int i = 0; i * 400 + 350 <= plan.WindowEndMs; i++)
                        if (i * 400 >= plan.WindowStartMs) heard.Add(Word(i * 400, i * 400 + 350, "w" + (char)('a' + i / 26) + (char)('a' + i % 26)));
                    Hear(scheduler, committer, plan, heard);
                }
                Check(late <= 3 && committer.CommittedEndMs > gapEnd + 20000, "the same audio is not decoded for ever: " + late + " decodes given up, words from " + gapEnd + " to " + committer.CommittedEndMs + " (" + cost + ")");
            }
        }

        // A LocalTranscriber on one scripted fake worker, so behaviour changes between takes
        // without Configure (which would replace the worker).
        private sealed class ScriptedLocal : IDisposable
        {
            private readonly string root;
            private readonly string script;
            private readonly List<string> log = new List<string>();
            internal readonly string Models;
            internal readonly LocalTranscriber Local;

            internal ScriptedLocal(string modelName)
            {
                root = LocalScratch();
                Models = Path.Combine(root, "models");
                Touch(Path.Combine(Models, "m", modelName + ".gguf"), 1024);
                Touch(Path.Combine(Models, "runtime", LocalRuntime.FolderName, "transcribe.dll"), 1);
                script = Path.Combine(root, "script.txt");
                Script("ok");
                LocalEngineConfig config = FakeLocalConfig("scripted", Models);
                config.WorkerArguments = new[] { "--fake-worker", "scripted", script };
                Local = new LocalTranscriber(delegate { return Gpu(true, 2000); });
                Local.Diagnostic += delegate(string line) { lock (log) log.Add(line); };
                Local.Configure(config);
            }

            // With no model installed the follow-up Prewarm cannot load, so cleared fields stay visible.
            internal void RemoveModelAndMarkWarmed()
            {
                Directory.Delete(Path.Combine(Models, "m"), true);
                typeof(LocalTranscriber).GetField("warmedKey", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(Local, "warmed");
            }

            internal bool LoadCacheCleared
            {
                get
                {
                    return Field("loadedKey") == null && Field("loadedModelId") == null && (long)Field("loadedModelBytes") == 0
                        && Field("warmedKey") == null;
                }
            }

            internal void Script(string behaviour) { File.WriteAllText(script, behaviour); }

            internal int Logged(string part) { lock (log) return log.Count(delegate(string line) { return line.Contains(part); }); }
            internal int Strikes { get { return Logged("/" + LocalTranscriber.VulkanStrikes + "): "); } }

            internal object Field(string name)
            {
                return typeof(LocalTranscriber).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(Local);
            }

            internal bool Exempt { get { return (bool)Field("skipNextVulkanStrike"); } }
            internal AsrClient Client { get { return (AsrClient)Field("client"); } }

            internal void WaitUntil(Func<bool> done, string what)
            {
                Stopwatch clock = Stopwatch.StartNew();
                while (!done())
                {
                    Check(clock.ElapsedMilliseconds < 15000, "timed out: " + what);
                    Thread.Sleep(10);
                }
            }

            internal void Recycle()
            {
                Local.RecycleAfterResume();
                WaitUntil(delegate { return (int)Field("recycleInFlight") == 0; }, "recycle finishes");
            }

            internal void Warm()
            {
                Local.Prewarm();
                WaitUntil(delegate { return Local.IsWorkerRunning && Field("loadedKey") != null; }, "prewarm finishes");
            }

            // Runs the action while another thread holds the transcriber's gate (Monitor is reentrant).
            internal void WhileGateHeld(Action action)
            {
                object gate = Field("gate");
                using (ManualResetEventSlim held = new ManualResetEventSlim(false))
                using (ManualResetEventSlim release = new ManualResetEventSlim(false))
                {
                    Thread holder = new Thread(delegate () { lock (gate) { held.Set(); release.Wait(30000); } });
                    holder.IsBackground = true;
                    holder.Start();
                    Check(held.Wait(5000), "gate holder started");
                    try { action(); }
                    finally { release.Set(); holder.Join(5000); }
                }
            }

            public void Dispose()
            {
                Local.Dispose();
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static void CheckCpuText(LocalOutcome outcome, string what)
        {
            Check(outcome.Ok && outcome.RetriedOnCpu && outcome.Backend == "cpu" && outcome.Text.StartsWith("chunk", StringComparison.Ordinal),
                what + ": error=" + outcome.Error + " backend=" + outcome.Backend + " retried=" + outcome.RetriedOnCpu);
        }

        private static void TestRecycleAfterResume()
        {
            float[] loud = LoudSpeech(16000);
            using (ScriptedLocal t = new ScriptedLocal("fake-model"))
            {
                // Nothing warm: never started, stopped by the user, or idle-unloaded.
                t.Recycle();
                Check(!t.Exempt && t.Client == null, "recycle without a worker does nothing");
                Check(t.Local.Transcribe(loud, null).Backend == "vulkan", "take before stop runs on Vulkan");
                t.Local.Stop();
                t.Recycle();
                Check(!t.Exempt && t.Client == null, "recycle after Stop does nothing");
                Check(t.Local.Transcribe(loud, null).Ok, "take before idle unload");
                t.Client.Stop();   // what the idle timer does
                int loads = t.Logged("load on");
                t.Recycle();
                Thread.Sleep(300);
                Check(!t.Exempt && !t.Local.IsWorkerRunning && t.Logged("load on") == loads && t.Logged("recycled") == 0,
                    "recycle never resurrects a stopped or idle-unloaded engine");

                // Warm worker: the call returns at once even while gate is held, and is single-flight.
                t.Warm();
                AsrClient old = t.Client;
                object oldLoad = t.Field("lastLoad");
                int oldPid = old.WorkerProcessId;
                loads = t.Logged("load on");
                t.WhileGateHeld(delegate
                {
                    Stopwatch clock = Stopwatch.StartNew();
                    t.Local.RecycleAfterResume();
                    t.Local.RecycleAfterResume();
                    Check(clock.ElapsedMilliseconds < 1000, "recycle does not block its caller: " + clock.ElapsedMilliseconds + " ms");
                    Check(t.Client == old, "recycle waits for the running work");
                });
                t.WaitUntil(delegate { return t.Logged("load on") > loads; }, "the model is reloaded after a recycle");
                t.WaitUntil(delegate { return (int)t.Field("recycleInFlight") == 0; }, "recycle finishes");
                Check(t.Logged("recycled") == 1, "overlapping resume events recycle once");
                WaitExit(oldPid, 5000, "the stale worker exits");
                Check(t.Client != null && t.Client != old && t.Client.WorkerProcessId != oldPid
                    && t.Field("lastLoad") != oldLoad, "a fresh worker with a fresh load replaces the stale one");
                Check(t.Exempt, "the next Vulkan verdict is exempt");

                // A cancelled take does not use up the exemption.
                t.Script("slow");
                LocalOutcome cancelled = null;
                Thread running = new Thread(delegate () { cancelled = t.Local.Transcribe(loud, null); });
                running.Start();
                Thread.Sleep(500);
                t.Client.Cancel();   // worker-level cancel: the reply alone says Cancelled, the epoch does not move
                Check(running.Join(10000) && cancelled.Error == AsrError.Cancelled, "post-resume take cancelled");
                Check(t.Exempt, "a cancelled take keeps the exemption");

                // Hard failure: CPU text, no strike; the second one strikes.
                t.Script("fail");
                CheckCpuText(t.Local.Transcribe(loud, null), "post-resume Vulkan failure still returns the CPU text");
                Check(t.Strikes == 0 && !t.Exempt, "the first failure after resume is not struck and uses up the exemption");
                CheckCpuText(t.Local.Transcribe(loud, null), "second Vulkan failure returns the CPU text");
                Check(t.Strikes == 1 && t.Logged("(1/2)") == 1, "the second failure is struck");

                // A good take after a recycle clears the earlier strike and uses up the exemption.
                t.Recycle();
                t.Script("ok");
                Check(t.Local.Transcribe(loud, null).Backend == "vulkan" && !t.Exempt, "a good post-resume take uses up the exemption");
                t.Script("fail");
                CheckCpuText(t.Local.Transcribe(loud, null), "later failure returns the CPU text");
                Check(t.Strikes == 2 && t.Logged("(1/2)") == 2, "the good take cleared the earlier strike, so counting restarts");

                // Empty on sound (at least 1.5 s of it, as Vulkan has worked before): same exemption, then the second confirmed strike marks Vulkan bad.
                t.Recycle();
                t.Script("empty");
                CheckCpuText(t.Local.Transcribe(LoudSpeech(32000), null), "post-resume empty Vulkan take returns the CPU text");
                BenchRecord record = new BenchStore(t.Models).Get("test", "fake-model", AsrBackend.Vulkan);
                Check(t.Strikes == 2 && !t.Exempt && record.Status == "ok", "an empty take right after resume is not struck");
                CheckCpuText(t.Local.Transcribe(LoudSpeech(32000), null), "next empty Vulkan take returns the CPU text");
                record = new BenchStore(t.Models).Get("test", "fake-model", AsrBackend.Vulkan);
                Check(t.Strikes == 3 && record.Status == "bad", "the next one is struck as usual");
            }

            using (ScriptedLocal t = new ScriptedLocal("fake-model"))
            {
                t.Warm();
                t.RemoveModelAndMarkWarmed();
                t.Recycle();
                Check(t.LoadCacheCleared && t.Field("lastLoad") == null && t.Client == null, "recycle forgets the whole cached load");
            }

            // Vulkan refuses to load right after resume: the CPU-fallback load is not cached, so
            // the next take tries Vulkan again instead of being struck for the old failure.
            using (ScriptedLocal t = new ScriptedLocal("fake-vulkan-broken-model"))
            {
                t.Warm();
                t.Recycle();
                t.WaitUntil(delegate { return t.Logged("load on vulkan") == 2; }, "reload after the recycle");
                Check(t.Local.Transcribe(loud, null).Backend == "cpu" && t.Strikes == 0, "a failed post-resume Vulkan load is not struck");
                Check(t.Local.Transcribe(loud, null).Ok && t.Logged("load on vulkan") == 3, "the next take tries Vulkan again");
                Check(t.Strikes == 1, "and is struck when Vulkan is still broken");
            }
        }

        private static void TestNoteWorkerModelUnloaded()
        {
            using (ScriptedLocal t = new ScriptedLocal("fake-model"))
            {
                t.Local.NoteWorkerModelUnloaded();
                Thread.Sleep(300);
                Check(t.Client == null && t.Logged("load on") == 0, "an engine that was never started stays stopped");

                t.Warm();
                object key = t.Field("loadedKey");
                t.WhileGateHeld(delegate
                {
                    Stopwatch clock = Stopwatch.StartNew();
                    t.Local.NoteWorkerModelUnloaded();
                    Check(clock.ElapsedMilliseconds < 1000, "the note never waits for gate: " + clock.ElapsedMilliseconds + " ms");
                    Check(t.Field("loadedKey") == key, "a busy engine is left alone");
                });

                AsrClient client = t.Client;
                int pid = client.WorkerProcessId;
                Check(client.Unload() == AsrError.Ok, "fake memory-pressure unload");
                int loads = t.Logged("load on");
                // Cleared keys are only observable through the reload they cause (a cached load logs nothing).
                t.Local.NoteWorkerModelUnloaded();
                t.WaitUntil(delegate { return t.Logged("load on") > loads; }, "the model reloads in the background");
                Check(t.Client == client && client.WorkerProcessId == pid, "the running worker is kept");
                Check(client.Preview(new float[16000], 0, 1, null, 5000).Ok, "previews work again after the reload");
                Check(t.Logged("load on") == loads + 1, "exactly one reload");

                t.RemoveModelAndMarkWarmed();
                t.Local.NoteWorkerModelUnloaded();
                Check(t.LoadCacheCleared && t.Client == client, "the note clears the load cache and keeps the client");
            }
        }

        private static PreviewRequest PreviewForTest(ulong id, ulong revision, long windowStartMs)
        {
            PreviewRequest request = new PreviewRequest();
            request.Id = id; request.Revision = revision; request.WindowStartMs = windowStartMs;
            request.Pcm = new float[16000]; request.WireFormat = AsrPcmFormat.Int16; request.Vocabulary = new string[0];
            return request;
        }

        private static Frame ReadFrameWithTimeout(Stream pipe, int timeoutMs, string what)
        {
            Frame result = null;
            Exception error = null;
            Thread reader = new Thread(delegate()
            {
                try { result = FrameIo.Read(pipe); }
                catch (Exception readError) { error = readError; }
            });
            reader.IsBackground = true;
            reader.Start();
            Check(reader.Join(timeoutMs), what + " never hangs (no reply within " + timeoutMs + " ms)");
            Check(error == null, what + " read failed: " + error);
            Check(result != null, what + " got a clean end of stream instead of a reply");
            return result;
        }

        private static AsrPreviewResult ReadPreviewReplyWithTimeout(Stream pipe, int timeoutMs, string what)
        {
            Frame frame = ReadFrameWithTimeout(pipe, timeoutMs, what);
            Check(frame.Type == MessageType.PreviewReply, what + " got reply type " + frame.Type + " instead of PreviewReply");
            return AsrPreviewResult.Decode(frame);
        }

        // Finding #20: a queued preview that is cancelled, overwritten or preempted still replies
        // Cancelled promptly, so its caller never waits out the preview timeout.
        private static void TestPreviewDropRepliesCancelled()
        {
            // Client level: rapid preview + immediate cancel returns promptly (never hangs).
            using (AsrClient client = Fake("preview-slow"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "drop-test client load");
                AsrPreviewResult previewRes = null;
                Thread previewThread = new Thread(delegate () { previewRes = client.Preview(new float[16000 * 3], 0, 1, null, 15000); });
                previewThread.Start();
                Thread.Sleep(250);
                Stopwatch clock = Stopwatch.StartNew();
                client.CancelPreview();
                Check(previewThread.Join(5000), "rapid preview+cancel thread finished instead of hanging");
                clock.Stop();
                Check(previewRes != null && previewRes.Aborted && previewRes.Error == AsrError.Cancelled,
                    "rapid preview+cancel replies Cancelled/aborted");
                Check(clock.ElapsedMilliseconds < 4000, "rapid preview+cancel is prompt: " + clock.ElapsedMilliseconds + " ms");
            }

            // Worker level (raw pipe): preview #1 occupies the worker, so #2/#3/#4 stay queued and
            // are dropped by Cancel, overwrite and Transcribe preemption respectively.
            string name = "murmur-asr-drop-" + Guid.NewGuid().ToString("N");
            using (NamedPipeServerStream pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None))
            {
                Process process = null;
                try
                {
                    ProcessStartInfo start = new ProcessStartInfo(self, "--fake-worker preview-slow " + name);
                    start.UseShellExecute = false;
                    start.CreateNoWindow = true;
                    start.RedirectStandardError = true;
                    start.RedirectStandardOutput = true;
                    process = Process.Start(start);
                    process.ErrorDataReceived += delegate { };
                    process.OutputDataReceived += delegate { };
                    process.BeginErrorReadLine();
                    process.BeginOutputReadLine();
                    pipe.WaitForConnection();
                    FrameIo.Write(pipe, new HelloRequest { ProtocolVersion = HelloRequest.CurrentVersion, RuntimeDirectory = "fake-runtime", IdleExitSeconds = 60 }.Encode());
                    Check(HelloReply.Decode(FrameIo.Read(pipe)).Error == AsrError.Ok, "drop-test hello");
                    FrameIo.Write(pipe, LoadFor(AsrBackend.Cpu).Encode());
                    Check(AsrLoadResult.Decode(FrameIo.Read(pipe)).Ok, "drop-test load");

                    FrameIo.Write(pipe, PreviewForTest(101, 1, 0).Encode());   // slow, in flight
                    Thread.Sleep(300);
                    FrameIo.Write(pipe, PreviewForTest(102, 2, 1000).Encode()); // queued behind #1
                    Thread.Sleep(100);
                    FrameIo.Write(pipe, SimpleRequest.Cancel(102));
                    AsrPreviewResult cancelledQueued = ReadPreviewReplyWithTimeout(pipe, 5000, "cancelled queued preview #102");
                    Check(cancelledQueued.Id == 102 && cancelledQueued.Revision == 2 && cancelledQueued.WindowStartMs == 1000
                        && cancelledQueued.Error == AsrError.Cancelled && cancelledQueued.Aborted,
                        "queued preview dropped by Cancel replies Cancelled with its header ids");

                    FrameIo.Write(pipe, PreviewForTest(103, 3, 2000).Encode()); // queued
                    Thread.Sleep(100);
                    FrameIo.Write(pipe, PreviewForTest(104, 4, 3000).Encode()); // overwrites #103
                    AsrPreviewResult overwritten = ReadPreviewReplyWithTimeout(pipe, 5000, "overwritten queued preview #103");
                    Check(overwritten.Id == 103 && overwritten.Revision == 3 && overwritten.Error == AsrError.Cancelled && overwritten.Aborted,
                        "queued preview overwritten by a newer preview replies Cancelled");

                    TranscribeRequest transcribe = new TranscribeRequest();
                    transcribe.Id = 201; transcribe.Pcm = new float[16000]; transcribe.WireFormat = AsrPcmFormat.Int16;
                    FrameIo.Write(pipe, transcribe.Encode());   // preempts queued #104 and in-flight #101
                    List<AsrPreviewResult> previews = new List<AsrPreviewResult>();
                    AsrTranscription final = null;
                    for (int i = 0; i < 3; i++)
                    {
                        Frame reply = ReadFrameWithTimeout(pipe, 8000, "preempted replies");
                        if (reply.Type == MessageType.PreviewReply) previews.Add(AsrPreviewResult.Decode(reply));
                        else if (reply.Type == MessageType.TranscribeReply) final = AsrTranscription.Decode(reply);
                        else Check(false, "unexpected reply type " + reply.Type + " during preemption");
                    }
                    Check(previews.Count == 2 && previews.Exists(delegate(AsrPreviewResult p) { return p.Id == 104 && p.Error == AsrError.Cancelled && p.Aborted; }),
                        "queued preview dropped by Transcribe preemption replies Cancelled");
                    Check(previews.Exists(delegate(AsrPreviewResult p) { return p.Id == 101 && p.Error == AsrError.Cancelled && p.Aborted; }),
                        "in-flight preview preempted by Transcribe replies Cancelled");
                    Check(final != null && final.Id == 201 && final.Ok, "preempting transcribe still completes");

                    FrameIo.Write(pipe, SimpleRequest.Empty(MessageType.Status));
                    Check(AsrStatus.Decode(ReadFrameWithTimeout(pipe, 5000, "status after drops")).Error == AsrError.Ok, "worker keeps serving after preview drops");
                    FrameIo.Write(pipe, SimpleRequest.Empty(MessageType.Shutdown));
                    ReadFrameWithTimeout(pipe, 5000, "shutdown after drops");
                    Check(process.WaitForExit(5000), "drop-test worker exits after shutdown");
                }
                finally
                {
                    if (process != null)
                    {
                        try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { }
                        process.Dispose();
                    }
                }
            }
        }

        // P2: StreamBegin always mints a fresh nextId instead of trusting a caller revision id.
        private static void TestStreamBeginMintsFreshId()
        {
            using (AsrClient client = Fake("ok"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "stream-id load");
                StreamBeginRequest request = new StreamBeginRequest();
                request.Id = 999999;
                StreamUpdateResult begin = client.StreamBegin(request);
                Check(begin.Ok && begin.Id != 0 && begin.Id != 999999 && request.Id == begin.Id,
                    "StreamBegin ignores the caller-supplied id and mints a fresh one: got " + begin.Id);
                Check(client.StreamReset().Ok, "stream reset after id minting");
            }
        }

        // Vulkan warm-up on Prewarm must never run on a fake worker (and so never slows one down).
        private static void TestPrewarmSkipsWarmupOnFakeWorker()
        {
            string root = LocalScratch();
            try
            {
                string models = Path.Combine(root, "models");
                SetupFakeModels(root, models);
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig("preview-slow", models));
                    local.Prewarm();
                    LocalOutcome outcome = local.Transcribe(LoudSpeech(16000), null);
                    Check(outcome.Ok && outcome.Backend == "vulkan", "prewarm+transcribe on a fake worker still works");
                    FieldInfo warmed = typeof(LocalTranscriber).GetField("warmedKey", BindingFlags.NonPublic | BindingFlags.Instance);
                    Check(warmed != null && warmed.GetValue(local) == null, "no shader warm-up is attempted on a fake worker");
                }
            }
            finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        // GPT-6.3 Astra Bucket-A hardening: VAD bypass/fail-safe, guarded-word trimming,
        // cancellable stream finalize, no-strike OOM, strict RAM/preset gates, warm-up
        // generation scoping, preview style freshness, and dead power polling removal.
        private static void TestHardeningBucketA()
        {
            // --- Preview protocol: BypassVad + StyleOverride trailing fields -------------------
            PreviewRequest req = new PreviewRequest { Id = 301, Revision = 4, WindowStartMs = 1000,
                Pcm = new float[] { 0f, 0.5f, -0.5f }, WireFormat = AsrPcmFormat.Float32,
                Vocabulary = new[] { "Murmur" }, BypassVad = true, StyleOverride = 2 };
            PreviewRequest dec = PreviewRequest.Decode(RoundTrip(req.Encode()));
            Check(dec.BypassVad && dec.StyleOverride == 2, "preview BypassVad/StyleOverride round trip");
            MemoryStream streamA = new MemoryStream();
            FrameIo.Write(streamA, req.Encode());
            MemoryStream streamB = new MemoryStream();
            req.WriteTo(streamB);
            Check(streamA.Length == streamB.Length, "preview WriteTo length matches Encode with trailing fields");
            byte[] bytesA = streamA.ToArray(), bytesB = streamB.ToArray();
            for (int i = 0; i < bytesA.Length; i++) Check(bytesA[i] == bytesB[i], "preview WriteTo byte " + i + " matches Encode with trailing fields");
            // Legacy payloads (trailing fields stripped) decode with safe defaults.
            byte[] payload = req.Encode().Payload;
            byte[] legacyPayload = new byte[payload.Length - 2];
            Buffer.BlockCopy(payload, 0, legacyPayload, 0, legacyPayload.Length);
            PreviewRequest decLegacy = PreviewRequest.Decode(new Frame(MessageType.Preview, legacyPayload));
            Check(!decLegacy.BypassVad && decLegacy.StyleOverride == 0, "legacy preview payload defaults BypassVad=false, StyleOverride=0");
            PreviewRequest badStyle = new PreviewRequest { Id = 302, Revision = 1, WindowStartMs = 0,
                Pcm = new float[] { 0.1f }, WireFormat = AsrPcmFormat.Float32, StyleOverride = 3 };
            ExpectProtocolError(delegate { PreviewRequest.Decode(badStyle.Encode()); }, "preview style override out of range");

            // --- VAD fail-safe defaults, result mapping, pin verification -----------------------
            Check(new VadParams().MinSpeechMs == 120 && VadEngine.DefaultParams().MinSpeechMs == 120, "VAD MinSpeechMs default is 120 ms (short answers preserved)");
            Check(VadEngine.ReadSucceeded(TranscribeNative.TRANSCRIBE_OK, 0)
                && !VadEngine.ReadSucceeded(1, 0) && !VadEngine.ReadSucceeded(TranscribeNative.TRANSCRIBE_OK, 1),
                "VAD result mapping: any native read failure is not success");
            using (VadEngine vad = new VadEngine())
            {
                VadRunResult notLoaded = vad.RunSegments(new float[16000]);
                Check(!notLoaded.Ok && notLoaded.Error == AsrError.NotLoaded, "unloaded VAD run is !Ok (never success-shaped silence)");
            }
            Check(AsrWorker.VadModelSizeBytes == 1241056
                && AsrWorker.VadModelSha256 == "0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6", "local Silero pin constants match VadModelPin");
            Check(!AsrWorker.ShouldSkipPreviewForVad(true, true, false, false), "BypassVad=true never skips the preview decode");
            Check(AsrWorker.ShouldSkipPreviewForVad(false, true, false, false), "successful no-speech VAD skips the preview decode");
            Check(!AsrWorker.ShouldSkipPreviewForVad(false, false, false, false), "failed VAD run falls back to a full decode");
            Check(!AsrWorker.ShouldSkipPreviewForVad(false, true, false, true), "speech-level sound defeats the preview skip");
            FieldInfo peakField = typeof(AsrWorker).GetField("VadNoSpeechPeakDbfs", BindingFlags.NonPublic | BindingFlags.Static);
            Check(peakField != null && Math.Abs((double)peakField.GetValue(null) - (-44.0)) < 1e-9, "final VAD silence-rejection peak gate is -44 dBFS");
            string vadRoot = LocalScratch();
            try
            {
                string wrongSize = Path.Combine(vadRoot, "vad-wrong-size.gguf");
                File.WriteAllBytes(wrongSize, new byte[100]);
                Check(!AsrWorker.VerifyVadModelFile(wrongSize), "VAD file with wrong size is rejected");
                string wrongHash = Path.Combine(vadRoot, "vad-wrong-hash.gguf");
                Touch(wrongHash, (int)AsrWorker.VadModelSizeBytes);
                Check(!AsrWorker.VerifyVadModelFile(wrongHash), "VAD file with hash mismatch is rejected");
                Check(!AsrWorker.VerifyVadModelFile(Path.Combine(vadRoot, "missing.gguf")), "missing VAD file is rejected");
            }
            finally { try { Directory.Delete(vadRoot, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

            // --- Guarded words trimming (helper level) -------------------------------------------
            List<AsrWord> loopWords = new List<AsrWord>();
            for (int i = 0; i < 10; i++) loopWords.Add(Word(i * 100, i * 100 + 80, "w" + i));
            Check(AsrWorker.TrimWordsToGuardedText(loopWords, "So I went to the store.", true).Count == 6,
                "suspect guard trims words to the retained text prefix");
            Check(AsrWorker.TrimWordsToGuardedText(loopWords, "So I went to the store.", false).Count == 10,
                "non-suspect guard leaves words untouched");
            Check(AsrWorker.TrimWordsToGuardedText(null, "x", true).Count == 0, "null words trim to empty");

            // --- Warm-up: BypassVad reaches RunPreview; restart invalidates via generation -------
            using (AsrClient client = Fake("ok"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "warm-up plumbing load");
                int generation1 = client.WorkerGeneration;
                int pid1 = client.WorkerProcessId;
                Check(generation1 > 0 && pid1 > 0, "worker generation and pid recorded after spawn");
                AsrPreviewResult warmed = client.Preview(new float[8000], 0, 0, null, 5000, default(CancellationToken), true);
                Check(warmed.Ok && !warmed.VadUsed && warmed.Text == "preview hello world",
                    "BypassVad preview actually decodes a silent window (shader warm-up path): " + warmed.Error + " " + warmed.Text);
                client.Stop();
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "reload after stop");
                Check(client.WorkerGeneration > generation1 && client.WorkerProcessId != pid1,
                    "worker restart increments the generation, invalidating any warmed cache");
            }
            Check(LocalTranscriber.WarmedKeyFor("key", 2) == "key|2"
                && LocalTranscriber.IsWarmed("key|2", "key", 2)
                && !LocalTranscriber.IsWarmed("key|1", "key", 2)
                && !LocalTranscriber.IsWarmed(null, "key", 2), "warmed key is scoped to the worker generation");

            // --- Preview style override reaches the engine ----------------------------------------
            using (AsrClient client = Fake("preview-style"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "preview-style load");
                Check(client.Preview(new float[16000], 0, 1, null, 5000, default(CancellationToken), false, 2).Text == "verbatim",
                    "preview style override Verbatim reaches RunPreview");
                Check(client.Preview(new float[16000], 0, 2, null, 5000, default(CancellationToken), false, 1).Text == "clean",
                    "preview style override Clean reaches RunPreview");
                Check(client.Preview(new float[16000], 0, 3, null, 5000).Text == "clean",
                    "preview without override uses the loaded style");
            }

            // --- RepetitionGuard trims preview and final Words ------------------------------------
            using (AsrClient client = Fake("loop-preview"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "loop-preview load");
                AsrPreviewResult res = client.Preview(new float[16000 * 3], 0, 1, null, 5000);
                Check(res.Ok && res.Text == "So I went to the store." && res.Words.Length == 6,
                    "preview Words trimmed with guarded Text: " + res.Text + " / " + res.Words.Length + " words");
            }
            using (AsrClient client = Fake("loop-words"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "loop-words load");
                AsrTranscription res = client.Transcribe(new float[32000], null);
                Check(res.Ok && res.Suspect && res.Text == "So I went to the store." && res.Words.Length == 6,
                    "final Words trimmed with guarded Text: " + res.Text + " / " + res.Words.Length + " words");
            }

            // --- Recovery requires both halves (or speech-free empty side) ------------------------
            float[] tenSeconds = SpeechWithGap(10 * 16000, 76800, 83200);
            using (AsrClient client = Fake("recover-one-sided"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "recover-one-sided load");
                AsrTranscription res = client.Transcribe(tenSeconds, null);
                Check(res.Ok && res.Suspect && res.Text == "we need to deploy now",
                    "one-sided recovery with speech after the split is rejected, guarded original kept: " + res.Text);
            }

            // --- StreamFinalize mints a cancellable id; StreamSnapshot fails loudly ----------------
            using (AsrClient client = Fake("ok"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "finalize-id load");
                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "finalize-id begin");
                Check(client.StreamFeed(new float[16000]).Ok, "finalize-id feed");
                StreamUpdateResult final = client.StreamFinalize();
                Check(final.Ok && final.IsFinal && final.Id != 0, "StreamFinalize mints a non-zero request id: " + final.Id);
            }
            using (AsrClient client = Fake("finalize-slow"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "finalize-slow load");
                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "finalize-slow begin");
                Check(client.StreamFeed(new float[16000]).Ok, "finalize-slow feed");
                StreamUpdateResult finalRes = null;
                Exception threadError = null;
                Thread finalThread = new Thread(delegate()
                {
                    try { finalRes = client.StreamFinalize(); }
                    catch (Exception error) { threadError = error; }
                });
                finalThread.Start();
                Thread.Sleep(300);
                client.Cancel();
                Check(finalThread.Join(5000), "cancelled finalize thread exited");
                Check(threadError == null && finalRes != null && finalRes.Error == AsrError.Cancelled && finalRes.Id != 0,
                    "Cancel() aborts an in-flight StreamFinalize via its minted id: " + (finalRes == null ? "null" : finalRes.Error + " id=" + finalRes.Id));
            }
            TranscribeEngine engine = new TranscribeEngine();
            MethodInfo snapshot = typeof(TranscribeEngine).GetMethod("StreamSnapshot", BindingFlags.NonPublic | BindingFlags.Instance);
            Check(snapshot != null, "TranscribeEngine.StreamSnapshot exists");
            StreamUpdateResult snap = (StreamUpdateResult)snapshot.Invoke(engine, new object[] { (ulong)7, 0.0, false });
            Check(snap != null && !snap.Ok && snap.Error == AsrError.NotLoaded, "StreamSnapshot without a session returns !Ok, not empty success");

            // --- InsufficientMemory and MemoryLimit retry CPU without a Vulkan strike --------------
            string oomRoot = LocalScratch();
            try
            {
                string models = Path.Combine(oomRoot, "models");
                SetupFakeModels(oomRoot, models);
                foreach (string oomMode in new[] { "vulkan-oom", "vulkan-memlimit" })
                using (LocalTranscriber local = new LocalTranscriber(delegate { return Gpu(true, 2000); }))
                {
                    local.Configure(FakeLocalConfig(oomMode, models));
                    for (int i = 0; i < 2; i++)
                    {
                        LocalOutcome outcome = local.Transcribe(LoudSpeech(16000), null);
                        Check(outcome.Ok && outcome.RetriedOnCpu && outcome.Backend == "cpu",
                            oomMode + " on Vulkan retries on CPU: " + outcome.Error + " " + outcome.Message);
                    }
                    Check(new BenchStore(models).Get("test", "fake-model", AsrBackend.Vulkan) == null,
                        oomMode + " records no Vulkan bench strike after two takes");
                }
            }
            finally { try { Directory.Delete(oomRoot, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

            // --- Resident-model discount, preset-over-stale-id, >1.6 GiB gates ---------------------
            const long MiB = 1024L * 1024L;
            const ulong GiB = 1024UL * 1024 * 1024;
            LocalModelInfo bigQ8 = Model("cohere-transcribe-2.0-Q8_0", 2400 * MiB), bigQ4 = Model("cohere-transcribe-2.0-Q4_K_M", 1450 * MiB),
                nanoQ8 = Model("cohere-transcribe-2.0-nano-Q8_0", 990 * MiB),
                paraStream = Model("parakeet-unified-en-0.6b-Q8_0", 730 * MiB);
            List<LocalModelInfo> allModels = new List<LocalModelInfo> { bigQ8, bigQ4, nanoQ8, paraStream };
            Func<LocalPlan, string, AsrBackend, bool> isPlan = delegate(LocalPlan p, string id, AsrBackend b) { return p != null && p.Model.Id == id && p.Backend == b; };
            ulong tightTotal = 16 * GiB, tightAvail = 5 * GiB / 4;   // 92.2% already used
            Check(isPlan(LocalModelResolver.Resolve(allModels, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto, tightAvail, tightTotal), nanoQ8.Id, AsrBackend.Vulkan),
                "tight RAM without resident discount falls back from compact 2B to Nano");
            Check(isPlan(LocalModelResolver.Resolve(allModels, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto, tightAvail, tightTotal, bigQ4.Id, bigQ4.SizeBytes), bigQ4.Id, AsrBackend.Vulkan),
                "resident compact 2B is not double-counted near the limit");
            Check(isPlan(LocalModelResolver.Resolve(allModels, bigQ8.Id, null, Gpu(true, 6000), null, LocalModelPreset.Auto, 24 * GiB, 32 * GiB), bigQ4.Id, AsrBackend.Vulkan),
                "Auto ignores a stale Q8 modelId and follows the preset");
            Check(isPlan(LocalModelResolver.Resolve(allModels, bigQ8.Id, null, Gpu(true, 6000), null, LocalModelPreset.Fastest), paraStream.Id, AsrBackend.Vulkan),
                "Fastest ignores a stale Q8 modelId and follows the preset");
            LocalHardwareFacts integratedFacts = new LocalHardwareFacts { Known = true, VulkanUsable = true, IntegratedGpu = true, FreeVramMiB = 8192, Key = "test" };
            Check(isPlan(LocalModelResolver.Resolve(allModels, "", null, integratedFacts, null, LocalModelPreset.BestQuality, 24 * GiB, 32 * GiB), bigQ4.Id, AsrBackend.Vulkan),
                "BestQuality never picks Q8_0 on an integrated GPU when Q4 exists");
            Check(isPlan(LocalModelResolver.Resolve(allModels, "", null, Gpu(true, 6000), null, LocalModelPreset.BestQuality, tightAvail, tightTotal), bigQ4.Id, AsrBackend.Vulkan),
                "BestQuality with discrete GPU but RAM over 85% projected falls back to compact 2B");
            Check(isPlan(LocalModelResolver.Resolve(new List<LocalModelInfo> { bigQ8 }, "", null, Gpu(true, 6000), null, LocalModelPreset.Auto), bigQ8.Id, AsrBackend.Vulkan),
                "Auto may pick a >1.6 GiB model only when it is the only installed model");

            // --- LivePreviewScheduler no longer polls power at runtime ------------------------------
            FakePowerProvider power = new FakePowerProvider { Current = new PowerState { OnAc = false, BatteryPercent = 5, BatterySaver = true } };
            LivePreviewScheduler scheduler = new LivePreviewScheduler(power, false);
            string reason;
            Check(scheduler.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason) && reason == "", "BeginTake succeeds without power polling");
            Check(scheduler.PlanNext(650, 0, false, false).ShouldRun, "PlanNext succeeds without power polling");
            Check(power.ReadCount == 0, "scheduler never polls the power provider at runtime");
        }

        // P1 #2: an over-emitting segment writer must not put excess bytes on the pipe, and a
        // writer that throws mid-frame must retire the worker connection (structured failure,
        // fresh worker on the next call) instead of desyncing or throwing at the caller.
        private static void TestSegmentWriterFailureRetiresWorker()
        {
            short[] data = new short[1000];
            for (int i = 0; i < data.Length; i++) data[i] = (short)(i % 32767);

            // Over-emission past the declared count (60 + 60 > 100): rejected before the
            // second segment's bytes are written (header 26 B + first segment 120 B only).
            Int16SegmentWriter overWriter = delegate(Action<short[], int, int> emit)
            {
                emit(data, 0, 60);
                emit(data, 60, 60);
            };
            TranscribeRequest overRequest = new TranscribeRequest { Id = 910, Pcm16Segments = overWriter, Pcm16SegmentSampleCount = 100, Vocabulary = new string[0] };
            MemoryStream overStream = new MemoryStream();
            bool overThrew = false;
            try { overRequest.WriteTo(overStream); }
            catch (InvalidDataException) { overThrew = true; }
            Check(overThrew, "over-emitting segment writer throws InvalidDataException");
            Check(overStream.Length == 26 + 60 * 2, "no excess segment bytes written, stream length " + overStream.Length);

            // A writer throwing a custom exception mid-stream propagates that exception at the
            // protocol layer with only the already-emitted segment on the wire.
            Int16SegmentWriter throwingWriter = delegate(Action<short[], int, int> emit)
            {
                emit(data, 0, 50);
                throw new InvalidOperationException("boom mid-stream");
            };
            TranscribeRequest throwingRequest = new TranscribeRequest { Id = 911, Pcm16Segments = throwingWriter, Pcm16SegmentSampleCount = 100, Vocabulary = new string[0] };
            MemoryStream throwingStream = new MemoryStream();
            bool throwingCaught = false;
            try { throwingRequest.WriteTo(throwingStream); }
            catch (InvalidOperationException) { throwingCaught = true; }
            Check(throwingCaught, "throwing segment writer propagates InvalidOperationException");
            Check(throwingStream.Length == 26 + 50 * 2, "only the emitted segment precedes the throw, stream length " + throwingStream.Length);

            // Client layer: the same throwing writer yields a structured failure (never an
            // exception), the poisoned connection is retired, and the next call restarts
            // cleanly on a fresh worker without pipe desync.
            using (AsrClient client = Fake("ok"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "segment-retire load");
                int generationBefore = client.WorkerGeneration;
                float[] speech = LoudSpeech(16000);
                short[] speech16 = FloatsToInt16(speech);
                Int16SegmentWriter brokenWriter = delegate(Action<short[], int, int> emit)
                {
                    emit(speech16, 0, 100);
                    throw new InvalidOperationException("boom mid-stream");
                };
                AsrTranscription failed = client.Transcribe(brokenWriter, speech16.Length, null);
                Check(!failed.Ok && (failed.Error == AsrError.WorkerCrashed || failed.Error == AsrError.Protocol),
                    "broken segment writer fails structured, not thrown: " + failed.Error + " " + failed.Message);
                Check(!client.IsRunning, "broken segment writer retired the worker connection");
                AsrTranscription next = client.Transcribe(SegmentWriterOf(speech16, 0, speech16.Length, new[] { 4096, 17 }), speech16.Length, null);
                Check(next.Ok, "next call restarts cleanly without pipe desync: " + next.Error + " " + next.Message);
                Check(client.WorkerGeneration > generationBefore, "restarted worker has a fresh generation");
            }
        }

        // A take can end after the frame header went out, or between the two pieces of a window with a
        // pause cut out. The frame is completed, so the same worker goes on serving.
        private static void TestSupersededWriterKeepsPipeInStep()
        {
            short[] speech = FloatsToInt16(LoudSpeech(48000));
            foreach (int firstPiece in new[] { 0, 9000 })
            {
                Int16SegmentWriter superseded = delegate(Action<short[], int, int> emit)
                {
                    if (firstPiece > 0) emit(speech, 0, firstPiece);
                    throw new OperationCanceledException("Take superseded.");
                };
                PreviewRequest request = new PreviewRequest { Id = 7, Pcm16Segments = superseded, Pcm16SegmentSampleCount = speech.Length, Vocabulary = new[] { "murmur" } };
                MemoryStream wire = new MemoryStream();
                request.WriteTo(wire);
                wire.Position = 0;
                PreviewRequest decoded = PreviewRequest.Decode(FrameIo.Read(wire));
                Check(request.Superseded && wire.Position == wire.Length && decoded.Pcm.Length == speech.Length && decoded.Vocabulary.Length == 1,
                    "superseded frame is complete");
                Check(decoded.Pcm.Skip(firstPiece).All(v => v == 0f), "the missing part is silence");

                using (AsrClient client = Fake("stream-evolve"))
                {
                    Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "superseded load");
                    int pid = client.WorkerProcessId;
                    AsrPreviewResult preview = client.PreviewInt16(superseded, speech.Length, 0, 1, null, 5000);
                    Check(preview.Error == AsrError.Cancelled, "superseded preview is cancelled: " + preview.Error);
                    Check(client.PreviewInt16(speech, 0, speech.Length, 0, 2, null, 5000).Ok, "the next preview gets its own reply");
                    Check(client.Transcribe(superseded, speech.Length, null).Error == AsrError.Cancelled, "superseded transcription is cancelled");
                    Check(client.StreamBegin(new StreamBeginRequest()).Ok, "stream begins after a superseded transcription");
                    Check(client.StreamFeed(superseded, speech.Length).Error == AsrError.Cancelled, "superseded feed is cancelled");
                    Check(client.Transcribe(speech, 0, speech.Length, null).Ok, "the next transcription gets its own reply");
                    Check(client.WorkerProcessId == pid, "no superseded request costs a worker restart");
                }
            }
        }

        // P1 #3: a delta-base mismatch invalidates the reconstructed stream; further feeds are
        // rejected client-side until a fresh StreamBegin/StreamReset resyncs the base.
        private static void TestStreamDeltaInvalidation()
        {
            FieldInfo committedField = typeof(AsrClient).GetField("lastClientStreamCommitted", BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo invalidatedField = typeof(AsrClient).GetField("streamInvalidated", BindingFlags.NonPublic | BindingFlags.Instance);
            Check(committedField != null && invalidatedField != null, "client stream state fields exist");

            using (AsrClient client = Fake("stream-evolve"))
            {
                Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "delta-invalidate load");
                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "delta-invalidate begin");
                StreamUpdateResult first = client.StreamFeed(new float[16000]);
                Check(first.Ok && first.CommittedText == "alpha", "first feed establishes the delta base");
                Check((string)committedField.GetValue(client) == "alpha", "client base tracks the first feed");
                Check(!(bool)invalidatedField.GetValue(client), "stream starts valid");

                // Corrupt the reconstructed base length; the worker's next delta (base 5)
                // can no longer match the client's expectation (19).
                committedField.SetValue(client, "alpha bravo charlie");
                StreamUpdateResult mismatched = client.StreamFeed(new float[16000]);
                Check(!mismatched.Ok && mismatched.Error == AsrError.Protocol && mismatched.Message.Contains("delta base mismatch"),
                    "delta-base mismatch fails as a protocol error: " + mismatched.Error + " " + mismatched.Message);
                Check((bool)invalidatedField.GetValue(client), "mismatch invalidates the stream");
                Check((string)committedField.GetValue(client) == "", "mismatch clears the reconstructed base");

                int pid = client.WorkerProcessId;
                StreamUpdateResult rejected = client.StreamFeed(new float[16000]);
                Check(!rejected.Ok && rejected.Error == AsrError.Protocol && rejected.Message.Contains("StreamBegin"),
                    "feed after invalidation is rejected until StreamBegin/StreamReset: " + rejected.Error + " " + rejected.Message);
                Check(client.WorkerProcessId == pid, "rejected feed never reaches the worker");

                Check(client.StreamBegin(new StreamBeginRequest()).Ok, "StreamBegin after invalidation");
                Check(!(bool)invalidatedField.GetValue(client), "StreamBegin clears invalidation");
                StreamUpdateResult afterBegin = client.StreamFeed(new float[16000]);
                Check(afterBegin.Ok && !afterBegin.IsDelta && afterBegin.CommittedText == "alpha",
                    "feed after re-begin resyncs with a full snapshot");

                // Same poison-and-recover cycle through StreamReset.
                committedField.SetValue(client, "x");
                StreamUpdateResult mismatchedAgain = client.StreamFeed(new float[16000]);
                Check(!mismatchedAgain.Ok && mismatchedAgain.Error == AsrError.Protocol, "second mismatch fails as a protocol error");
                Check((bool)invalidatedField.GetValue(client), "second mismatch invalidates again");
                Check(client.StreamReset().Ok, "StreamReset after invalidation");
                Check(!(bool)invalidatedField.GetValue(client), "StreamReset clears invalidation");
                StreamUpdateResult afterReset = client.StreamFeed(new float[16000]);
                Check(afterReset.Ok && afterReset.CommittedText == "alpha", "feed after reset works again");
                Check(client.StreamFinalize().Ok, "delta-invalidate finalize");
            }
        }

        // System RAM pressure policy: work goes on, an unused model is unloaded at >= 93%, a run is
        // stopped only at >= 97% for 5 s, and recovery needs an idle worker under the private cap.
        private static void TestSystemPressurePolicy()
        {
            Check(!AsrWorker.HoldsSystemRam(null) && AsrWorker.HoldsSystemRam(new AsrLoadRequest { Backend = AsrBackend.Cpu }), "a CPU model takes system RAM");
            Check(AsrWorker.HoldsSystemRam(new AsrLoadRequest { Backend = AsrBackend.Vulkan, IntegratedGpu = true }), "so does a model on a graphics chip that shares it");
            Check(!AsrWorker.HoldsSystemRam(new AsrLoadRequest { Backend = AsrBackend.Vulkan }), "a model on a graphics card with its own memory stays loaded");
            const AsrWorker.SystemPressureAction none = AsrWorker.SystemPressureAction.None, unload = AsrWorker.SystemPressureAction.UnloadIdle;
            Check(AsrWorker.EvaluateSystemPressure(96, true, true, 0, 0) == none, "a run goes on while RAM is nearly full");
            Check(AsrWorker.EvaluateSystemPressure(96, false, true, 299999, 0) == none, "a model used in the last five minutes stays loaded");
            Check(AsrWorker.EvaluateSystemPressure(93, false, true, 300000, 0) == unload, "an unused model is unloaded at 93%");
            Check(AsrWorker.EvaluateSystemPressure(92, false, true, 600000, 0) == none, "92% is no pressure");
            Check(AsrWorker.EvaluateSystemPressure(100, true, true, 0, 4999) == none, "a spike to 100% stops nothing");
            Check(AsrWorker.EvaluateSystemPressure(97, false, true, 0, 5000) == unload, "RAM running out unloads the model at once");
            Check(AsrWorker.EvaluateSystemPressure(97, true, true, 0, 5000) == AsrWorker.SystemPressureAction.TripAndWait, "and asks a run to stop");
            Check(AsrWorker.EvaluateSystemPressure(97, true, true, 0, 10000) == AsrWorker.SystemPressureAction.ExitBusy, "and ends one that does not");
            Check(AsrWorker.EvaluateSystemPressure(100, false, false, 600000, 60000) == none, "no model in RAM means nothing to do");

            // Idle time starts when a run ends, not when its request came in.
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            AsrWorker worker = new AsrWorker(new MemoryStream(), new FakeEngine(new[] { "", "ok" }));
            Stopwatch idle = (Stopwatch)typeof(AsrWorker).GetField("idle", hidden).GetValue(worker);
            FieldInfo busy = typeof(AsrWorker).GetField("busy", hidden);
            busy.SetValue(worker, true);
            Thread.Sleep(300);
            typeof(AsrWorker).GetMethod("EndRun", hidden).Invoke(worker, null);
            Check(!(bool)busy.GetValue(worker) && idle.ElapsedMilliseconds < 250, "the end of a run starts the idle time: " + idle.ElapsedMilliseconds);

            Check(AsrWorker.ShouldRecoverFromSystemPressure(92, false, 100, 1000), "idle below 93% under the private cap recovers");
            Check(AsrWorker.ShouldRecoverFromSystemPressure(0, false, 0, 0), "idle with no cap set recovers");
            Check(!AsrWorker.ShouldRecoverFromSystemPressure(93, false, 100, 1000), "no recovery while RAM is nearly full");
            Check(!AsrWorker.ShouldRecoverFromSystemPressure(89, true, 100, 1000),
                "no recovery while a run is active");
            Check(!AsrWorker.ShouldRecoverFromSystemPressure(89, false, 2000, 1000),
                "no recovery while private bytes exceed the cap");
        }

        // The same through a real worker process whose memory reading comes from a file.
        private static void TestWorkUnderSystemPressure()
        {
            string percent = Path.Combine(Path.GetTempPath(), "murmur-pressure-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(percent, "95");
            try
            {
                using (AsrClient client = Fake("pressure", percent, 15000))
                {
                    short[] speech = FloatsToInt16(LoudSpeech(16000));
                    Check(client.Load(LoadFor(AsrBackend.Cpu)).Ok, "pressure load");
                    int pid = client.WorkerProcessId;
                    for (int i = 0; i < 5; i++)
                    {
                        Thread.Sleep(300);
                        AsrPreviewResult live = client.PreviewInt16(speech, 0, speech.Length, 0, (ulong)i + 1, null, 5000);
                        Check(live.Ok, "live decodes go on at 95%: " + live.Error);
                    }
                    Check(client.Transcribe(speech, 0, speech.Length, null).Ok, "a final decode works at 95%");
                    File.WriteAllText(percent, "98");
                    Stopwatch clock = Stopwatch.StartNew();
                    AsrTranscription stopped = client.Transcribe(new short[17 * 16000], 0, 17 * 16000, null);
                    Check(stopped.Error == AsrError.MemoryLimit && clock.ElapsedMilliseconds >= 4500 && clock.ElapsedMilliseconds < 9000,
                        "98% for 5 s stops a run: " + stopped.Error + " after " + clock.ElapsedMilliseconds + " ms");
                    File.WriteAllText(percent, "80");
                    Check(client.Transcribe(speech, 0, speech.Length, null).Ok, "the next run reloads the model once RAM is back");
                    Check(client.WorkerProcessId == pid, "the worker lived through it");
                }
            }
            finally { File.Delete(percent); }
        }

        private static void TestSpeechPauseDetector()
        {
            SpeechPauseDetector detector = new SpeechPauseDetector();
            SpeechPauseResult loud = detector.Feed(LoudSpeech(16000));
            Check(loud.HasSpeech && !loud.PauseDetected && loud.TrailingSilenceMs == 0, "1 s of speech is not a pause");
            SpeechPauseResult shortSilence = detector.Feed(new float[3200]);   // 200 ms
            Check(!shortSilence.PauseDetected && shortSilence.TrailingSilenceMs >= 200 && shortSilence.TrailingSilenceMs < 250, "200 ms trailing silence is below the preview pause");
            SpeechPauseResult pause = detector.Feed(new float[1600]);          // +100 ms = 300 ms
            Check(pause.PauseDetected && !pause.SpeculativePause, "300 ms trailing silence is a preview pause but not speculative");
            SpeechPauseResult speculative = detector.Feed(new float[3200]);    // +200 ms = 500 ms
            Check(speculative.SpeculativePause, "500 ms trailing silence is a speculative pause");

            // Onset debounce: a single loud 20 ms frame (click) never registers as speech.
            SpeechPauseDetector clicks = new SpeechPauseDetector();
            SpeechPauseResult click = clicks.Feed(LoudSpeech(320));
            Check(!click.HasSpeech, "single loud frame does not register speech");
            SpeechPauseResult afterClick = clicks.Feed(new float[4800]);
            Check(!afterClick.PauseDetected && !afterClick.HasSpeech, "click plus silence is not a speech pause");

            float[] window = new float[16000 + 4800];
            Array.Copy(LoudSpeech(16000), window, 16000);
            long trailing = SpeechPauseDetector.DetectTrailingSilenceMs(window, 0);
            Check(trailing >= 300 && trailing < 400, "static trailing silence measures the silent tail: " + trailing);
            Check(!SpeechPauseDetector.HasPauseAtEnd(window, 400), "300 ms tail is not a 400 ms pause");
            Check(SpeechPauseDetector.HasPauseAtEnd(window, 250), "300 ms tail is a 250 ms pause");
        }

        // ---- Live (opt-in) ------------------------------------------------------------------------------

        private static void Live()
        {
            // The worker refuses a runtime other users can write, so the default is a RuntimeInstaller
            // copy with a private DACL (D:\murmur-dev\runtime inherits Authenticated Users: Modify).
            string runtime = Environment.GetEnvironmentVariable("MURMUR_ASR_RUNTIME")
                ?? @"D:\murmur-dev\runtime-private\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan";
            string models = Environment.GetEnvironmentVariable("MURMUR_ASR_MODELS") ?? @"D:\murmur-dev\models";
            string wav = Environment.GetEnvironmentVariable("MURMUR_ASR_WAV") ?? @"D:\murmur-dev\audio\user\take1.wav";
            float[] take = WavReader.Read16kMono(wav, 0);
            Console.WriteLine("LIVE: {0} ({1:F2} s)", wav, take.Length / 16000.0);

            if (Environment.GetEnvironmentVariable("MURMUR_LIVE_PREVIEW_ONLY") == "1")
            {
                LivePreviewBenchmark(runtime, models, take);
                return;
            }

            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = self;
            options.RuntimeDirectory = runtime;
            string[][] runs = {
                new[] { "cohere-transcribe-2.0-nano", "cohere-transcribe-2.0-nano-Q8_0.gguf", "cpu" },
                new[] { "cohere-transcribe-2.0", "cohere-transcribe-2.0-Q8_0.gguf", "vulkan" },
            };
            using (AsrClient client = new AsrClient(options))
            {
                foreach (string[] run in runs)
                {
                    ulong total, available;
                    LocalMemory.TryGetSystem(out total, out available);
                    Console.WriteLine("LIVE: system RAM before load {0:F1}% used", 100.0 * (total - available) / total);
                    AsrLoadRequest load = new AsrLoadRequest();
                    load.ModelPath = Path.Combine(models, run[0], run[1]);
                    load.Backend = run[2] == "vulkan" ? AsrBackend.Vulkan : AsrBackend.Cpu;
                    load.Threads = 6;
                    load.Style = AsrStyle.Clean;
                    load.MaxSystemRamPercent = 88;
                    AsrLoadResult loaded = client.Load(load);
                    Console.WriteLine("LIVE: load {0} on {1}: {2} {3} backend={4} fallback={5} arch={6} loadMs={7:F0} worker={8}",
                        run[1], run[2], loaded.Error, loaded.Message, loaded.BackendUsed, loaded.FellBackToCpu, loaded.Arch, loaded.LoadMs, client.WorkerProcessId);
                    Check(loaded.Ok, "live load");
                    AsrTranscription result = client.Transcribe(take, null);
                    Check(result.Ok, "live transcribe: " + result.Error + " " + result.Message);
                    AsrStatus status = client.Status();
                    Console.WriteLine("LIVE: chunks={0} runMs={1:F0} totalMs={2:F0} audioMs={3:F0} RTF={4:F4} backend={5} suspect={6} truncated={7}",
                        result.Chunks, result.RunMs, result.TotalMs, result.AudioMs, result.RunMs / result.AudioMs, result.BackendUsed, result.Suspect, result.Truncated);
                    Console.WriteLine("LIVE: worker private={0:F0} MiB working set={1:F0} MiB peak private={2:F0} MiB",
                        status.PrivateBytes / 1048576.0, status.WorkingSetBytes / 1048576.0, status.PeakPrivateBytes / 1048576.0);
                    Console.WriteLine("LIVE TEXT: " + result.Text);
                }
                int pid = client.WorkerProcessId;
                client.Stop();
                WaitExit(pid, 10000, "live worker exit");
                Console.WriteLine("LIVE: worker {0} exited after Shutdown; running={1}", pid, client.IsRunning);
                ulong t2, a2;
                LocalMemory.TryGetSystem(out t2, out a2);
                Console.WriteLine("LIVE: system RAM after worker exit {0:F1}% used", 100.0 * (t2 - a2) / t2);
            }

            // The tray's controller on the real developer layout: explicit runtime directory (parent
            // fallback is disabled for security), recommended model (hardware unknown -> Nano, Vulkan with CPU fallback).
            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = self;
            config.ModelsRoot = models;
            config.RuntimeDirectory = runtime;
            config.IdleMinutes = 1;
            Console.WriteLine("LIVE CONTROLLER: runtime resolved to " + LocalRuntime.Resolve(runtime, models));
            LocalOutcome selfTest = LocalTranscriber.SelfTest(config, null);
            Console.WriteLine("LIVE CONTROLLER self-test: ok={0} {1} model={2} backend={3} load={4:F0} ms run={5:F0} ms",
                selfTest.Ok, selfTest.Error, selfTest.ModelId, selfTest.Backend, selfTest.LoadMs, selfTest.RunMs);
            Check(selfTest.Ok, "live self-test: " + selfTest.Message);
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                local.Diagnostic += delegate(string line) { Console.WriteLine("LIVE CONTROLLER log: " + line); };
                local.Configure(config);
                string why;
                Check(local.IsReady(out why), "live controller ready: " + why);
                LocalOutcome outcome = local.Transcribe(take, new[] { "Kubernetes", "PyTorch" });
                Console.WriteLine("LIVE CONTROLLER take: ok={0} model={1} backend={2} run={3:F0} ms audio={4:F1} s cpuRetry={5}",
                    outcome.Ok, outcome.ModelId, outcome.Backend, outcome.RunMs, outcome.AudioSeconds, outcome.RetriedOnCpu);
                Console.WriteLine("LIVE CONTROLLER TEXT: " + outcome.Text);
                Check(outcome.Ok && outcome.Text.Length > 20, "live controller transcribe");
            }

            LivePreviewBenchmark(runtime, models, take);

            if (Environment.GetEnvironmentVariable("MURMUR_LIVE_VALIDATE") == "1")
            {
                string scratch = Path.Combine(Path.GetTempPath(), "murmur-bench-live");
                Directory.CreateDirectory(scratch);
                using (AsrClient client = new AsrClient(options))
                {
                    ValidationResult validation = BackendValidator.Validate(client,
                        Path.Combine(models, "cohere-transcribe-2.0-nano", "cohere-transcribe-2.0-nano-Q8_0.gguf"), wav, null, "live-test", scratch, 6);
                    Console.WriteLine("LIVE VALIDATE: recommended={0} vulkan={1} {2:F0} ms wer={3:F2} {4}; cpu={5} {6:F0} ms",
                        validation.Recommended, validation.Vulkan.Status, validation.Vulkan.LatencyMs, validation.Vulkan.Wer, validation.Vulkan.Reason,
                        validation.Cpu == null ? "-" : validation.Cpu.Status, validation.Cpu == null ? 0 : validation.Cpu.LatencyMs);
                    Console.WriteLine("LIVE VALIDATE bench.json: " + File.ReadAllText(Path.Combine(scratch, BenchStore.FileName)));
                }
            }
        }

        // Replays a local WAV in real time and measures the live commit frontier, the number
        // of words/chars each decode commits, preview duty, and final decode time after key-up.
        private static void LivePreviewBenchmark(string runtime, string models, float[] take)
        {
            bool largeModel = Environment.GetEnvironmentVariable("MURMUR_LIVE_PREVIEW_2B") == "1";
            string modelId = largeModel ? "cohere-transcribe-2.0" : "cohere-transcribe-2.0-nano";
            string modelPath = Path.Combine(models, modelId, modelId + "-Q8_0.gguf");
            if (!File.Exists(modelPath)) modelPath = Path.Combine(models, modelId + "-Q8_0", modelId + "-Q8_0.gguf"); // the app's own layout
            AsrBackend backend = Environment.GetEnvironmentVariable("MURMUR_LIVE_PREVIEW_CPU") == "1" ? AsrBackend.Cpu : AsrBackend.Vulkan;
            LocalModelTier tier = largeModel ? LocalModelTier.Cohere2B : LocalModelTier.CohereNano;
            Check(File.Exists(modelPath), "live preview model exists: " + modelPath);

            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = self;
            options.RuntimeDirectory = runtime;
            using (AsrClient client = new AsrClient(options))
            {
                AsrLoadRequest load = new AsrLoadRequest();
                load.ModelPath = modelPath;
                load.Backend = backend;
                load.Threads = backend == AsrBackend.Cpu ? 0 : 6; // CPU: the app's own default
                load.Style = AsrStyle.Clean;
                load.MaxSystemRamPercent = 90;
                AsrLoadResult loaded = client.Load(load);
                Check(loaded.Ok && String.Equals(loaded.BackendUsed, backend == AsrBackend.Cpu ? "cpu" : "vulkan", StringComparison.OrdinalIgnoreCase),
                    "live preview " + backend + " load: " + loaded.Error + " " + loaded.Message);

                // Warm up once, then measure no-preview final baseline.
                Check(client.Transcribe(take, null).Ok, "live preview warmup transcribe");
                Stopwatch baseClock = Stopwatch.StartNew();
                AsrTranscription baseline = client.Transcribe(take, null);
                baseClock.Stop();
                Check(baseline.Ok, "live preview baseline transcribe");

                // Stream the fixture at real-time pace into the preview scheduler and committer.
                FakePowerProvider ac = new FakePowerProvider { Current = new PowerState { OnAc = true, BatteryPercent = 100, BatterySaver = false } };
                LivePreviewScheduler scheduler = new LivePreviewScheduler(ac, false);
                string why;
                Check(scheduler.BeginTake(tier, backend, 6000, false, out why), "live preview scheduler begin: " + why);
                LocalAgreementCommitter committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);

                long totalAudioMs = take.Length * 1000L / TranscribeRequest.SampleRate;
                List<double> commitLags = new List<double>();
                List<double> previewRunMs = new List<double>();
                List<int> wordsPerCommit = new List<int>();
                List<int> charsPerCommit = new List<int>();
                ulong revision = 0;
                int abortedCount = 0;
                int committedBefore = 0;
                long firstCommitMs = 0;

                Stopwatch takeClock = Stopwatch.StartNew();
                while (true)
                {
                    long elapsedMs = takeClock.ElapsedMilliseconds;
                    if (elapsedMs >= totalAudioMs) break;
                    PreviewWindowPlan plan = scheduler.PlanNext(elapsedMs, committer.CommittedEndMs, false, false);
                    if (plan.ShouldRun)
                    {
                        int availableSamples = Math.Min(take.Length, plan.StartSample + plan.SampleCount);
                        int count = availableSamples - plan.StartSample;
                        if (count > 0)
                        {
                            float[] slice = new float[count];
                            Array.Copy(take, plan.StartSample, slice, 0, count);
                            AsrPreviewResult res = client.Preview(slice, plan.WindowStartMs, ++revision, null, 8000);
                            if (res.Aborted) abortedCount++;
                            else if (res.Ok)
                            {
                                previewRunMs.Add(res.RunMs);
                                scheduler.RecordObservation(res.RunMs, res.AudioMs, res.Ok, res.Aborted);
                                LiveAgreementUpdate upd = committer.Update(res.Words, res.Text, plan.WindowStartMs, plan.WindowEndMs, scheduler.MaxWindowMs);
                                if (upd.CommittedChanged && committer.CommittedWordCount > committedBefore)
                                {
                                    long nowMs = takeClock.ElapsedMilliseconds;
                                    if (commitLags.Count == 0) firstCommitMs = nowMs;
                                    double lagMs = Math.Max(0, nowMs - upd.CommittedEndMs);
                                    commitLags.Add(lagMs);
                                    wordsPerCommit.Add(committer.CommittedWordCount - committedBefore);
                                    charsPerCommit.Add(upd.NewlyCommittedText.Length);
                                    committedBefore = committer.CommittedWordCount;
                                }
                            }
                        }
                    }
                    Thread.Sleep(40);
                }

                // Simulate key-up with an in-flight preview: launch one last preview on a background thread,
                // wait briefly so it enters native decode, then abort at key-up and run final Transcribe.
                int lastStart = Math.Max(0, take.Length - 8 * TranscribeRequest.SampleRate);
                float[] tailSlice = new float[take.Length - lastStart];
                Array.Copy(take, lastStart, tailSlice, 0, tailSlice.Length);
                AsrPreviewResult keyUpPreview = null;
                ManualResetEventSlim keyUpStarted = new ManualResetEventSlim(false);
                Thread keyUpThread = new Thread(delegate ()
                {
                    keyUpStarted.Set();
                    keyUpPreview = client.Preview(tailSlice, lastStart * 1000L / TranscribeRequest.SampleRate, ++revision, null, 8000);
                });
                keyUpThread.Start();
                keyUpStarted.Wait(2000);
                Thread.Sleep(50);

                Stopwatch finalClock = Stopwatch.StartNew();
                client.CancelPreview();
                AsrTranscription finalRes = client.Transcribe(take, null);
                finalClock.Stop();
                keyUpThread.Join(5000);
                if (keyUpPreview != null && keyUpPreview.Aborted) abortedCount++;
                Check(finalRes.Ok, "live preview final transcribe: " + finalRes.Error + " " + finalRes.Message);
                Check(finalRes.Text == baseline.Text, "preview leaves the final transcript unchanged");

                double avgRun = 0, avgLag = 0, maxLag = 0, medianLag = 0;
                for (int i = 0; i < previewRunMs.Count; i++) avgRun += previewRunMs[i];
                if (previewRunMs.Count > 0) avgRun /= previewRunMs.Count;
                for (int i = 0; i < commitLags.Count; i++) { avgLag += commitLags[i]; if (commitLags[i] > maxLag) maxLag = commitLags[i]; }
                if (commitLags.Count > 0)
                {
                    avgLag /= commitLags.Count;
                    commitLags.Sort();
                    medianLag = commitLags[commitLags.Count / 2];
                }
                double dutyPct = totalAudioMs > 0 ? 100.0 * (avgRun * previewRunMs.Count) / totalAudioMs : 0;

                Console.WriteLine("LIVE PREVIEW ({0}, backend={1}, audio={2:F2}s): updates={3} avgPreviewMs={4:F1} duty={5:F1}% commits={6} medianCommitLagMs={7:F0} avgCommitLagMs={8:F0} maxCommitLagMs={9:F0} aborted={10} stride={11}ms window={12}ms disabled={13} ({14})",
                    Path.GetFileName(modelPath), loaded.BackendUsed, totalAudioMs / 1000.0, previewRunMs.Count, avgRun, dutyPct, commitLags.Count, medianLag, avgLag, maxLag, abortedCount,
                    scheduler.CurrentStrideMs, scheduler.CurrentWindowMs, scheduler.DisabledForTake, scheduler.DisabledReason);
                wordsPerCommit.Sort();
                charsPerCommit.Sort();
                if (wordsPerCommit.Count > 0)
                    Console.WriteLine("LIVE PREVIEW BURST: firstCommitMs={0} medianWords={1} maxWords={2} medianChars={3} maxChars={4}",
                        firstCommitMs, wordsPerCommit[wordsPerCommit.Count / 2], wordsPerCommit[wordsPerCommit.Count - 1],
                        charsPerCommit[charsPerCommit.Count / 2], charsPerCommit[charsPerCommit.Count - 1]);
                Console.WriteLine("LIVE PREVIEW FINAL DELAY: baseline={0:F0} ms, afterPreview={1:F0} ms, delta={2:+0;-0;0} ms (keyUpPreview={3})",
                    baseClock.ElapsedMilliseconds, finalClock.ElapsedMilliseconds, finalClock.ElapsedMilliseconds - baseClock.ElapsedMilliseconds,
                    keyUpPreview == null ? "none" : (keyUpPreview.Aborted ? "aborted" : keyUpPreview.Error.ToString()));
                // What live typing has to repair after key-up: typed characters past the first difference.
                int same = 0;
                while (same < committer.CommittedText.Length && same < finalRes.Text.Length && committer.CommittedText[same] == finalRes.Text[same]) same++;
                Console.WriteLine("LIVE PREVIEW RECONCILE: typed={0} backspaces={1} retype={2}",
                    committer.CommittedText.Length, committer.CommittedText.Length - same, finalRes.Text.Length - same);
                Console.WriteLine("LIVE PREVIEW COMMITTED: " + committer.CommittedText);
                Console.WriteLine("LIVE PREVIEW TENTATIVE: " + committer.TentativeText);
                Console.WriteLine("LIVE PREVIEW FINAL:     " + finalRes.Text);
                Check(previewRunMs.Count >= 10 && committer.CommittedText.Length > 100,
                    "live preview streamed and committed across the fixture: updates=" + previewRunMs.Count + " committedLen=" + committer.CommittedText.Length);
            }
        }
    }

    // A worker engine with scripted behaviour, run inside this exe at the real process boundary.
    internal sealed class FakeEngine : IAsrEngine, IAsrDiarizer
    {
        // "slow": ~3 s of speaker labelling that stops early only when aborted.
        public DiarizeResult Diarize(DiarizeRequest request, Func<bool> abort)
        {
            for (int i = 0; mode == "slow" && i < 60; i++)
            {
                if (abort()) return DiarizeResult.Failure(request.Id, AsrError.Cancelled, "fake: aborted");
                Thread.Sleep(50);
            }
            return new DiarizeResult { Id = request.Id, AudioMs = 1000,
                Turns = new[] { new DiarizeTurn { StartMs = 0, EndMs = 1000, SpeakerId = 1 } } };
        }

        private readonly string mode;
        private readonly string marker;
        private bool vulkanAllowed;
        private bool initialized;

        internal FakeEngine(string[] args)
        {
            mode = args[1];
            marker = args.Length > 3 ? args[2] : null;
            if (mode == "pressure")
                AsrWorker.SystemLoadPercent = delegate { try { return Int32.Parse(File.ReadAllText(marker)); } catch (IOException) { return 0; } catch (FormatException) { return 0; } };
        }

        public bool Loaded { get; private set; }
        public string Backend { get; private set; }
        public string Arch { get; private set; }
        public bool SupportsStreaming { get { return true; } }
        public long MaxAudioMs { get { return 0; } }
        public Func<bool> StreamAbortCheck { get; set; }
        public AsrStyle LastStyle { get; private set; }
        public AsrStyle LastPreviewStyle { get; private set; }
        public bool LastPreviewStyleOverride { get; private set; }
        public AsrTimestamps LastTimestamps { get; private set; }
        public bool LastHasOverrides { get; private set; }
        private int streamRevision;

        public string[] Initialize(string runtimeDirectory)
        {
            if (runtimeDirectory == "bad") throw new AsrException(AsrError.RuntimeMissing, "fake runtime missing");
            return new[] { "fake", "0" };
        }

        public AsrLoadResult Load(AsrLoadRequest request)
        {
            if (!initialized) { initialized = true; vulkanAllowed = request.Backend == AsrBackend.Vulkan; }
            else if (request.Backend == AsrBackend.Vulkan && !vulkanAllowed) throw new AsrException(AsrError.BackendLocked, "locked");
            if (request.Backend == AsrBackend.Vulkan && request.ModelPath.Contains("vulkan-broken"))
                throw new AsrException(AsrError.BackendUnavailable, "fake vulkan broken");
            if (mode == "pressure" && request.ModelPath.EndsWith("2.0-Q4_K_M.gguf", StringComparison.Ordinal) && AsrWorker.SystemLoadPercent() > 88)
                throw new AsrException(AsrError.InsufficientMemory, "fake: the gate refuses it");
            Loaded = true;
            Backend = request.Backend == AsrBackend.Vulkan ? "vulkan" : "cpu";
            Arch = "fake";
            streamRevision = 0;
            AsrLoadResult result = AsrLoadResult.Failure(AsrError.Ok, "");
            result.BackendUsed = Backend;
            result.Arch = Arch;
            result.SupportsStreaming = true;
            return result;
        }

        private int calls;
        private static byte[] hog;

        public ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
            if (count > 35 * 16000) throw new AsrException(AsrError.BadAudio, "fake: chunk over 35 s");
            ChunkOutput output = new ChunkOutput();
            if (mode == "hang") { Thread.Sleep(Timeout.Infinite); }
            if (mode == "crash-once" && marker != null && !File.Exists(marker))
            {
                File.WriteAllText(marker, "crashed");
                Environment.Exit(7);
            }
            if (mode.StartsWith("hog", StringComparison.Ordinal))
            {
                hog = new byte[300 * 1024 * 1024];
                for (int i = 0; i < hog.Length; i += 4096) hog[i] = 1;
                if (mode == "hog-hang") Thread.Sleep(Timeout.Infinite);
            }
            if (mode == "slow" || mode == "hog-slow" || (mode == "pressure" && count > 16 * 16000))
            {
                for (int i = 0; i < 200; i++)
                {
                    if (abort()) { output.Aborted = true; output.Text = ""; return output; }
                    Thread.Sleep(50);
                }
            }
            if (mode == "scripted")
            {
                // The marker file says how this run behaves, so one worker can change between takes.
                string script = File.ReadAllText(marker);
                bool vulkan = Backend == "vulkan";
                if (script == "fail" && vulkan)
                    throw new AsrException(AsrError.RunFailed, "fake: scripted failure");
                for (int i = 0; script == "slow" && vulkan && i < 200; i++)
                {
                    if (abort()) { output.Aborted = true; output.Text = ""; return output; }
                    Thread.Sleep(50);
                }
                if (script == "empty" && vulkan)
                {
                    output.Text = "";
                    return output;
                }
            }
            if (mode == "vulkan-timeout" && Backend == "vulkan") throw new AsrException(AsrError.Timeout, "fake vulkan timeout");
            if (mode == "vulkan-oom" && Backend == "vulkan") throw new AsrException(AsrError.InsufficientMemory, "fake vulkan oom");
            if (mode == "vulkan-memlimit" && Backend == "vulkan") throw new AsrException(AsrError.MemoryLimit, "fake vulkan memory limit");
            if (mode == "drop-model") Loaded = false; // this take finishes, the next finds no model
            if (mode == "empty-all" || (mode == "vulkan-empty" && Backend == "vulkan"))
            {
                output.Text = "";
                return output;
            }
            if (mode == "truncated")
            {
                // Every decode (including recovery halves) truncates: recovery must be rejected.
                output.Truncated = true;
                output.Text = "chunk" + calls++;
                return output;
            }
            if (mode == "auto-recover")
            {
                // The long chunk truncates with a looping text; shorter halves decode cleanly.
                if (count >= 6 * 16000)
                {
                    output.Truncated = true;
                    output.Text = "we need to deploy now we need to deploy now we need to deploy now we need to deploy now we need to deploy now";
                    return output;
                }
                output.Text = offset == 0 ? "alpha bravo charlie delta echo foxtrot" : "golf hotel india juliet kilo lima";
                return output;
            }
            if (mode == "loop-words")
            {
                // Looping decode with word timestamps: the worker must trim Words with Text.
                output.Text = "So I went to the store. I went to the store, I went to the store I went to the store I went to the store and then";
                string[] tokens = output.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < tokens.Length; i++)
                    output.Words.Add(new AsrWord { StartMs = i * 100, EndMs = i * 100 + 80, Text = tokens[i] });
                return output;
            }
            if (mode == "recover-one-sided")
            {
                // Long chunk truncates/loops; recovery halves: first decodes, second is empty
                // despite speech-level audio after the split, so recovery must be rejected.
                if (count >= 6 * 16000)
                {
                    output.Truncated = true;
                    output.Text = "we need to deploy now we need to deploy now we need to deploy now we need to deploy now we need to deploy now";
                    return output;
                }
                output.Text = offset == 0 ? "alpha bravo charlie delta echo foxtrot" : "";
                return output;
            }
            if (pcm[offset] == 0.75f)
            {
                output.Text = "we need to deploy now we need to deploy now we need to deploy now we need to deploy now we need to deploy now";
                return output;
            }
            StringBuilder text = new StringBuilder("chunk" + calls++);
            if (vocabulary != null && vocabulary.Length > 0) text.Append(" vocab" + vocabulary.Length);
            output.Text = text.ToString();
            return output;
        }

        public ChunkOutput Run(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort,
            AsrStyle style, AsrTimestamps timestamps, bool hasOverrides)
        {
            LastStyle = style;
            LastTimestamps = timestamps;
            LastHasOverrides = hasOverrides;
            return Run(pcm, offset, count, vocabulary, abort);
        }

        public StreamUpdateResult StreamBegin(StreamBeginRequest request)
        {
            if (!Loaded) throw new AsrException(AsrError.NotLoaded, "fake: no stream model loaded");
            streamRevision = 0;
            StreamUpdateResult result = StreamUpdateResult.Failure(request == null ? 0 : request.Id, AsrError.Ok, "");
            result.Revision = streamRevision;
            return result;
        }

        // Evolving committed text per feed: "evolve" extends the previous prefix (delta
        // eligible); "diverge" rewrites it on feed 2, then extends again.
        private static string EvolveCommitted(string evolveMode, int revision)
        {
            int index = revision < 1 ? 1 : (revision > 3 ? 3 : revision);
            if (evolveMode == "stream-diverge")
                return new[] { "alpha bravo", "gamma delta", "gamma delta echo" }[index - 1];
            return new[] { "alpha", "alpha bravo", "alpha bravo charlie" }[index - 1];
        }

        public StreamUpdateResult StreamFeed(float[] pcm16k)
        {
            if (!Loaded) throw new AsrException(AsrError.NotLoaded, "fake: no stream model loaded");
            if (mode == "stream-evolve" || mode == "stream-diverge")
            {
                StreamUpdateResult evolved = new StreamUpdateResult();
                evolved.CommittedText = EvolveCommitted(mode, streamRevision + 1);
                evolved.TentativeText = "tent" + (streamRevision + 1);
                evolved.FullText = evolved.CommittedText + " " + evolved.TentativeText;
                evolved.Revision = ++streamRevision;
                evolved.RunMs = 1.0;
                return evolved;
            }
            StreamUpdateResult result = new StreamUpdateResult();
            result.CommittedText = "fake";
            result.TentativeText = "stream";
            result.FullText = "fake stream";
            result.Revision = ++streamRevision;
            result.RunMs = 1.0;
            return result;
        }

        public StreamUpdateResult StreamFinalize()
        {
            if (mode == "finalize-slow")
            {
                for (int i = 0; i < 200; i++)
                {
                    if (StreamAbortCheck != null && StreamAbortCheck())
                        return StreamUpdateResult.Failure(0, AsrError.Cancelled, "fake: aborted");
                    Thread.Sleep(25);
                }
            }
            if (mode == "stream-evolve" || mode == "stream-diverge")
            {
                StreamUpdateResult evolvedFinal = new StreamUpdateResult();
                evolvedFinal.CommittedText = EvolveCommitted(mode, streamRevision);
                evolvedFinal.FullText = evolvedFinal.CommittedText;
                evolvedFinal.Revision = ++streamRevision;
                evolvedFinal.IsFinal = true;
                return evolvedFinal;
            }
            StreamUpdateResult result = new StreamUpdateResult();
            result.CommittedText = "fake stream";
            result.FullText = "fake stream";
            result.Revision = ++streamRevision;
            result.IsFinal = true;
            return result;
        }

        public StreamUpdateResult StreamReset()
        {
            streamRevision = 0;
            return StreamUpdateResult.Failure(0, AsrError.Ok, "");
        }

        public ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
            return RunPreview(pcm, offset, count, vocabulary, abort, AsrStyle.Clean, false);
        }

        public ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort,
            AsrStyle style, bool hasStyleOverride)
        {
            LastPreviewStyle = style;
            LastPreviewStyleOverride = hasStyleOverride;
            if (count > 35 * 16000) throw new AsrException(AsrError.BadAudio, "fake: preview over 35 s");
            ChunkOutput output = new ChunkOutput();
            if (mode == "preview-slow" || mode == "slow")
            {
                for (int i = 0; i < 200; i++)
                {
                    if (abort()) { output.Aborted = true; output.Text = ""; return output; }
                    Thread.Sleep(25);
                }
            }
            if (mode == "loop-preview")
            {
                output.Text = "So I went to the store. I went to the store, I went to the store I went to the store I went to the store and then";
                string[] tokens = output.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < tokens.Length; i++)
                    output.Words.Add(new AsrWord { StartMs = i * 100, EndMs = i * 100 + 80, Text = tokens[i] });
                return output;
            }
            if (mode == "preview-style")
            {
                output.Text = style == AsrStyle.Verbatim ? "verbatim" : "clean";
                output.Words.Add(new AsrWord { StartMs = 100, EndMs = 450, Text = output.Text });
                return output;
            }
            output.Text = "preview hello world";
            output.EncodeMs = 12.0;
            output.Words.Add(new AsrWord { StartMs = 100, EndMs = 450, Text = "preview" });
            output.Words.Add(new AsrWord { StartMs = 500, EndMs = 900, Text = "hello" });
            output.Words.Add(new AsrWord { StartMs = 950, EndMs = 1400, Text = "world" });
            return output;
        }

        public void Unload() { Loaded = false; Backend = ""; }
    }
}
