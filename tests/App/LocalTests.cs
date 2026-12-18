using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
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
                TestJoin();
                TestRepetitionGuard();
                TestWer();
                TestMemoryGate();
                TestIdlePolicy();
                TestVocabularyAndContract();
                TestBenchStore();
                TestTranscriberPolicy();
                TestClaudeHealth();
                TestModelScanAndRuntime();
                TestRuntimeSecurityOffline();
                TestRuntimeCopyVerification();
                TestModelResolver();
                TestHardwareFacts();
                TestLocalTranscriber();
                TestLocalTranscriberConcurrency();
                TestTakeCancelSparesDiarization();
                TestClientHappyPath();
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
            Check(AsrLoadRequest.Decode(RoundTrip(load.Encode())).SameAs(load), "load round trip");

            float[] pcm = { 0f, 0.5f, -0.25f, 1f, -1f };
            TranscribeRequest t = new TranscribeRequest();
            t.Id = 42; t.Pcm = pcm; t.WireFormat = AsrPcmFormat.Float32; t.Vocabulary = new[] { "Murmur", "kubectl" };
            TranscribeRequest t2 = TranscribeRequest.Decode(RoundTrip(t.Encode()));
            Check(t2.Id == 42 && t2.Pcm.Length == 5 && t2.Pcm[2] == -0.25f && t2.Vocabulary[1] == "kubectl", "float transcribe round trip");
            t.WireFormat = AsrPcmFormat.Int16;
            TranscribeRequest t3 = TranscribeRequest.Decode(RoundTrip(t.Encode()));
            Check(Math.Abs(t3.Pcm[1] - 0.5f) < 0.0001 && Math.Abs(t3.Pcm[3] - 1f) < 0.0001 && t3.Pcm[4] == -1f, "s16 transcribe round trip");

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
            Check(AsrLoadResult.Decode(RoundTrip(lr.Encode())).Error == AsrError.InsufficientMemory, "load reply round trip");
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
            bad[bad.Length - 1] = 2;   // AllowCpuFallback must be 0 or 1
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
        }

        private static void TestJoin()
        {
            Check(TextJoin.Join("the quick brown", "brown fox") == "the quick brown fox", "one-word overlap");
            Check(TextJoin.Join("a b c", "b c d") == "a b c d", "two-word overlap");
            Check(TextJoin.Join("It was set to 4096.", "4096 instead of") == "It was set to 4096. instead of", "punctuation-insensitive overlap");
            Check(TextJoin.Join("one two", "Three four") == "one two Three four", "no overlap");
            Check(TextJoin.Join("", "x") == "x" && TextJoin.Join("x", " ") == "x", "empty sides");
            Check(TextJoin.Join("same", "same") == "same", "fully duplicated chunk");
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
            Check(MemoryGate.Check(16 * GB, 2 * GB, 0, 0).ProjectedPercent < 90 == MemoryGate.Check(16 * GB, 2 * GB, 0, 0).Allowed, "default limit 90%");
            Check(MemoryGate.DefaultPrivateLimitMB(2352361856L) == 3584 && MemoryGate.DefaultPrivateLimitMB(527797280L) == 1536, "private limits");
            Check(MemoryGate.DefaultPrivateLimitMB(2352361856L, "cpu") == 3584 && MemoryGate.DefaultPrivateLimitMB(2352361856L, "vulkan") == 3584 + 2243 + 1024, "vulkan limit covers the WDDM mirror");
            Check(MemoryGate.EstimateLoadBytes(2352361856L, AsrBackend.Cpu) > MemoryGate.EstimateLoadBytes(2352361856L, AsrBackend.Vulkan), "CPU costs more RAM");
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
            }
            finally { Directory.Delete(root, true); }
        }

        // ---- Transcriber selection, model resolution and the tray-side controller ---------------

        private static void TestTranscriberPolicy()
        {
            // RouteAtStart(claudeAllowed, localAllowed, claudeUsable, localReady)
            Check(TranscriberPolicy.RouteAtStart(true, true, true, true) == TakeRoute.Claude, "Auto + healthy Claude -> Claude");
            Check(TranscriberPolicy.RouteAtStart(true, true, false, true) == TakeRoute.Local, "Auto + Claude missing/offline -> Local");
            Check(TranscriberPolicy.RouteAtStart(true, true, false, false) == TakeRoute.Claude, "Auto + nothing local -> Claude reports its own problem");
            Check(TranscriberPolicy.RouteAtStart(false, true, true, true) == TakeRoute.Local, "Local only never starts Claude");
            Check(TranscriberPolicy.RouteAtStart(false, true, true, false) == TakeRoute.None, "Local only without a model -> None (not Claude)");
            Check(TranscriberPolicy.RouteAtStart(true, false, false, true) == TakeRoute.Claude, "Claude only ignores a ready local engine");
            Check(TranscriberPolicy.RouteAtStart(true, false, true, true) == TakeRoute.Claude, "Claude only + healthy -> Claude");
            // ShouldRescue(localAllowed, localReady, cancelledByUser, audioSeconds, hasSound)
            Check(TranscriberPolicy.ShouldRescue(true, true, false, 4, true), "Auto + failed take -> rescue");
            Check(!TranscriberPolicy.ShouldRescue(false, true, false, 4, true), "Claude only -> no fallback");
            Check(!TranscriberPolicy.ShouldRescue(true, false, false, 4, true), "no local model -> no rescue");
            Check(!TranscriberPolicy.ShouldRescue(true, true, true, 4, true), "user cancel -> no rescue");
            Check(!TranscriberPolicy.ShouldRescue(true, true, false, 0.1, true), "a tap -> no rescue");
            Check(!TranscriberPolicy.ShouldRescue(true, true, false, 4, false), "silence -> no rescue");
            float[] quiet = new float[16000];
            for (int i = 0; i < quiet.Length; i++) quiet[i] = 0.001f * (i % 2 == 0 ? 1 : -1);
            Check(!TranscriberPolicy.HasSound(quiet), "-60 dBFS is silence");
            Check(!TranscriberPolicy.HasSound(null) && !TranscriberPolicy.HasSound(new float[0]), "no audio is silence");
            quiet[8000] = 0.9f; quiet[8001] = -0.9f; quiet[8002] = 0.9f;
            Check(TranscriberPolicy.HasSound(quiet), "a loud 100 ms window counts");
        }

        private static void TestClaudeHealth()
        {
            ClaudeHealth health = new ClaudeHealth();
            DateTime now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            string why;
            Check(health.IsUsable(now, out why) && why == null, "healthy by default");
            health.Suspect("offline", now);
            Check(!health.IsUsable(now.AddMinutes(1), out why) && why == "offline", "cooldown after a failed start");
            Check(health.IsUsable(now + ClaudeHealth.Cooldown, out why), "cooldown expires");
            health.Block("sign in");
            Check(!health.IsUsable(now.AddDays(1), out why) && why == "sign in", "a block is sticky");
            health.Suspect("offline", now);
            Check(!health.IsUsable(now.AddDays(1), out why) && why == "sign in", "a cooldown never shortens a block");
            health.Clear();
            Check(health.IsUsable(now, out why), "clear restores Claude");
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
                Touch(Path.Combine(models, "two", "a.gguf"), 10);
                Touch(Path.Combine(models, "two", "b.gguf"), 10);
                Touch(Path.Combine(models, "nested", "deeper", "c.gguf"), 10);
                Touch(Path.Combine(models, "onnx", "encoder.onnx"), 10);
                Touch(Path.Combine(models, ".deleting-0123", "parakeet-unified-en-0.6b-Q4_K_M.gguf"), 10);
                Touch(Path.Combine(models, ".import-0123", "whisper.gguf"), 10);
                IList<LocalModelInfo> found = LocalModels.Scan(models);
                Check(found.Count == 3, "one-gguf folders are models (imported, no .complete marker); others and store work folders are skipped");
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
                    && aclRefusal.Contains("can be changed by other users") && aclRefusal.Contains("Download recommended model"),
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
                    && writable.Message.Contains("Download recommended model"),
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
                    Check(TranscriberPolicy.RouteAtStart(true, true, false, ready) == TakeRoute.Claude,
                        "Auto transcriber treats local as unavailable when verification failed");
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
            LocalModelInfo big = Model("cohere-transcribe-2.0-Q8_0", 2400), nano = Model("cohere-transcribe-2.0-nano-Q8_0", 530),
                nanoQ4 = Model("cohere-transcribe-2.0-nano-Q4_K_M", 335), para = Model("parakeet-unified-en-0.6b-Q8_0", 730);
            List<LocalModelInfo> all = new List<LocalModelInfo> { para, nanoQ4, big, nano };
            Func<LocalPlan, string, AsrBackend, bool> is_ = delegate(LocalPlan p, string id, AsrBackend b) { return p != null && p.Model.Id == id && p.Backend == b; };
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 6000), null), big.Id, AsrBackend.Vulkan), "dGPU >= 4 GB free -> 2B on Vulkan");
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 3000), null), nano.Id, AsrBackend.Vulkan), "1.5-3.9 GB -> Nano on Vulkan (Q8_0 before Q4)");
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 1000), null), nano.Id, AsrBackend.Cpu), "< 1.5 GB -> Nano on CPU");
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(false, -1), null), nano.Id, AsrBackend.Cpu), "CPU only -> Nano on CPU");
            Check(is_(LocalModelResolver.Resolve(all, "", null, null, null), nano.Id, AsrBackend.Vulkan), "unknown hardware -> Nano, try Vulkan (worker falls back)");
            Func<string, bool> bigBad = delegate(string id) { return id == big.Id; };
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 6000), bigBad), nano.Id, AsrBackend.Vulkan), "2B Vulkan marked bad -> Nano");
            Func<string, bool> allBad = delegate(string id) { return true; };
            Check(is_(LocalModelResolver.Resolve(all, null, null, Gpu(true, 6000), allBad), nano.Id, AsrBackend.Cpu), "Vulkan bad everywhere -> CPU");
            Check(is_(LocalModelResolver.Resolve(all, null, AsrBackend.Cpu, Gpu(true, 6000), null), nano.Id, AsrBackend.Cpu), "forced CPU never picks 2B");
            Check(is_(LocalModelResolver.Resolve(all, null, AsrBackend.Vulkan, Gpu(true, 6000), allBad), big.Id, AsrBackend.Vulkan), "forced Vulkan ignores bench");
            Check(is_(LocalModelResolver.Resolve(new List<LocalModelInfo> { para }, null, null, Gpu(true, 6000), null), para.Id, AsrBackend.Vulkan), "only Parakeet installed");
            Check(is_(LocalModelResolver.Resolve(new List<LocalModelInfo> { big }, null, null, Gpu(false, -1), null), big.Id, AsrBackend.Cpu), "only 2B, no GPU -> 2B on CPU");
            LocalPlan chosen = LocalModelResolver.Resolve(all, "PARAKEET-unified-en-0.6b-Q8_0", null, Gpu(false, -1), null);
            Check(is_(chosen, para.Id, AsrBackend.Cpu) && chosen.Reason == "chosen in Settings", "chosen model wins (case-insensitive)");
            Check(is_(LocalModelResolver.Resolve(all, big.Id, AsrBackend.Cpu, Gpu(true, 6000), null), big.Id, AsrBackend.Cpu), "chosen model + forced backend");
            LocalPlan missing = LocalModelResolver.Resolve(all, "deleted-model", null, Gpu(true, 6000), null);
            Check(is_(missing, big.Id, AsrBackend.Vulkan) && missing.Reason.StartsWith("chosen model not found"), "missing chosen model falls back to the recommendation");
            Check(LocalModelResolver.Resolve(new List<LocalModelInfo>(), null, null, null, null) == null && LocalModelResolver.Resolve(null, null, null, null, null) == null, "nothing installed");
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

        private static AsrClient Fake(string mode, string extra = null)
        {
            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = self;
            options.WorkerArguments = extra == null ? new[] { "--fake-worker", mode } : new[] { "--fake-worker", mode, extra };
            options.RuntimeDirectory = "fake-runtime";
            options.MinTranscribeTimeoutMs = 1500;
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
                Check(client.Unload() == AsrError.Ok, "unload");
                AsrTranscription reload = client.Transcribe(new float[16000], null);
                Check(reload.Ok, "transcribe after unload reloads the last model");
                client.Stop();
                WaitExit(pid, 5000, "stop");
                Check(!client.IsRunning, "stopped");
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
            public PowerState Read() { return Current; }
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
            rep.Words = new[] { Word(3200, 3500, "hello"), Word(3550, 3900, "world") };
            Frame repFrame = RoundTrip(rep.Encode());
            Check(repFrame.Type == MessageType.PreviewReply && (byte)repFrame.Type == 0x89 && repFrame.Type != MessageType.DiarizeReply, "preview reply opcode is 0x89 (distinct from diarize reply)");
            AsrPreviewResult decRep = AsrPreviewResult.Decode(repFrame);
            Check(decRep.Id == 101 && decRep.Revision == 7 && decRep.WindowStartMs == 3200 && decRep.Ok
                && decRep.Text == "hello world" && !decRep.Aborted && Math.Abs(decRep.RunMs - 142.5) < 1e-6
                && Math.Abs(decRep.EncodeMs - 88.2) < 1e-6 && decRep.Words.Length == 2
                && decRep.Words[1].StartMs == 3550 && decRep.Words[1].EndMs == 3900 && decRep.Words[1].Text == "world", "preview reply round trip");

            // Malformed preview payloads.
            PreviewRequest bad = new PreviewRequest { Id = 1, Revision = 1, WindowStartMs = -10, Pcm = new float[] { 0.1f }, WireFormat = AsrPcmFormat.Float32 };
            ExpectProtocolError(delegate { PreviewRequest.Decode(bad.Encode()); }, "negative window start rejected");
            bad.WindowStartMs = 0;
            bad.Pcm = new float[] { Single.NaN };
            ExpectProtocolError(delegate { PreviewRequest.Decode(bad.Encode()); }, "preview NaN rejected");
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
            AsrWord[] fastWords = { Word(120, 380, "one"), Word(400, 950, "two") };
            Check(!fast.Update(fastWords, null, 0, 1100, 5000).CommittedChanged, "fast preview still needs two observations");
            Check(fast.Update(fastWords, null, 0, 1150, 5000).CommittedText == "one two", "shorter GPU margin commits an agreed word sooner");

            // Forced commit when window hits W_max with non-agreeing hypotheses so rolling window slides.
            LocalAgreementCommitter forced = new LocalAgreementCommitter();
            forced.Update(new[] { Word(100, 1000, "alpha"), Word(1100, 2000, "beta") }, null, 0, 5000, 10000);
            LiveAgreementUpdate f2 = forced.Update(new[] { Word(100, 1000, "gamma"), Word(1100, 2000, "delta"), Word(9800, 10100, "tail") }, null, 0, 10200, 10000);
            Check(f2.ForcedCommit && f2.CommittedText == "gamma delta" && f2.TentativeText == "tail", "forced commit at W_max");

            // Fallback when model returns text without word timestamps.
            LocalAgreementCommitter noTs = new LocalAgreementCommitter();
            noTs.Update(null, "one two three", 0, 3000, 10000);
            LiveAgreementUpdate noTs2 = noTs.Update(null, "one two three four", 0, 4200, 10000);
            Check(noTs2.CommittedText.StartsWith("one two", StringComparison.Ordinal), "fallback text without timestamps still commits");

            // Standalone punctuation tokens must not stall LocalAgreement-2.
            LocalAgreementCommitter punct = new LocalAgreementCommitter();
            punct.Update(new[] { Word(100, 400, "Hello"), Word(410, 450, ","), Word(500, 900, "world"), Word(910, 950, ".") }, null, 0, 2500, 10000);
            LiveAgreementUpdate punctU2 = punct.Update(new[] { Word(100, 400, "Hello,"), Word(500, 900, "world"), Word(910, 950, "."), Word(1000, 2400, "next") }, null, 0, 2600, 10000);
            Check(punctU2.CommittedChanged && punctU2.CommittedText == "Hello, world." && !punctU2.ForcedCommit,
                "standalone left-attaching punctuation attaches and agrees without stalling: " + punctU2.CommittedText);

            LocalAgreementCommitter dash = new LocalAgreementCommitter();
            dash.Update(new[] { Word(100, 400, "alpha"), Word(450, 550, "—"), Word(600, 900, "beta") }, null, 0, 2500, 10000);
            LiveAgreementUpdate dashU2 = dash.Update(new[] { Word(100, 400, "alpha"), Word(450, 550, "—"), Word(600, 900, "beta"), Word(1000, 2400, "gamma") }, null, 0, 2600, 10000);
            Check(dashU2.CommittedChanged && dashU2.CommittedText == "alpha — beta" && !dashU2.ForcedCommit,
                "standalone non-attaching punctuation token agrees via raw text without stalling: " + dashU2.CommittedText);
        }

        private static void TestLivePreviewSchedulerAndGuardrails()
        {
            // Tier selection.
            LivePreviewProfile cpu2B = LivePreviewScheduler.SelectProfile(LocalModelTier.Cohere2B, AsrBackend.Cpu, -1);
            Check(!cpu2B.Allowed, "2B on CPU is disabled");

            LivePreviewProfile gpu2B = LivePreviewScheduler.SelectProfile(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000);
            Check(gpu2B.Allowed && gpu2B.WindowMs == 5000 && gpu2B.StrideMs == 550 && gpu2B.FirstPreviewMs == 1100
                && gpu2B.PollIntervalMs == 50 && gpu2B.TailStabilityMarginMs == 180, "discrete GPU uses faster preview cadence");

            LivePreviewProfile igpuNano = LivePreviewScheduler.SelectProfile(LocalModelTier.CohereNano, AsrBackend.Vulkan, 2048);
            Check(igpuNano.Allowed && igpuNano.WindowMs == 6000 && igpuNano.StrideMs == 1500 && igpuNano.FirstPreviewMs == 2500, "iGPU Nano: 6s/1.5s");

            LivePreviewProfile cpuNano = LivePreviewScheduler.SelectProfile(LocalModelTier.CohereNano, AsrBackend.Cpu, -1);
            Check(cpuNano.Allowed && cpuNano.WindowMs == 5000 && cpuNano.StrideMs == 700 && cpuNano.FirstPreviewMs == 1100
                && cpuNano.PollIntervalMs == 50 && cpuNano.TailStabilityMarginMs == 180, "CPU Nano: 5s/700ms, starts at 1.1 s");

            // Power guardrails with injectable IPowerStateProvider.
            FakePowerProvider power = new FakePowerProvider();
            LivePreviewScheduler sched = new LivePreviewScheduler(power, false);
            string reason;

            power.Current = new PowerState { OnAc = false, BatteryPercent = 80, BatterySaver = false };
            Check(!sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason) && reason.Contains("battery"), "disabled on battery");

            power.Current = new PowerState { OnAc = true, BatteryPercent = 90, BatterySaver = true };
            Check(!sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason) && reason.Contains("Battery Saver"), "disabled on Battery Saver");

            power.Current = new PowerState { OnAc = true, BatteryPercent = 24, BatterySaver = false };
            Check(!sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason) && reason.Contains("25%"), "disabled below 25% battery");

            power.Current = new PowerState { OnAc = true, BatteryPercent = 50, BatterySaver = false };
            Check(!sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, true, out reason), "disabled during meeting");
            Check(sched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "allowed on AC with >= 25% battery");

            Check(!sched.PlanNext(1099, 0, false, false).ShouldRun, "no GPU preview before 1.1 s");
            PreviewWindowPlan p1 = sched.PlanNext(1100, 0, false, false);
            Check(p1.ShouldRun && p1.WindowStartMs == 0 && p1.WindowEndMs == 1100 && p1.SampleCount == 17600, "first GPU preview at 1.1 s");
            Check(!sched.PlanNext(1649, 0, false, false).ShouldRun, "waits for the 550 ms stride");
            Check(!sched.PlanNext(1650, 0, true, false).ShouldRun, "skips while preview in flight");
            Check(sched.PlanNext(1650, 0, false, false).ShouldRun, "next GPU preview at the 550 ms stride");
            PreviewWindowPlan p2 = sched.PlanNext(4200, 3000, false, false);
            Check(p2.ShouldRun && p2.WindowStartMs == 1700 && p2.WindowEndMs == 4200, "retains 1.3 s of committed audio and trims the rest");

            // Mid-take unplugging pauses preview immediately.
            power.Current = new PowerState { OnAc = false, BatteryPercent = 50, BatterySaver = false };
            Check(!sched.PlanNext(5500, 2000, false, false).ShouldRun && sched.DisabledForTake, "unplugging mid-take disables preview");

            // Duty > 30% backoff: increases stride, then shrinks window, then disables.
            power.Current = new PowerState { OnAc = true, BatteryPercent = 100, BatterySaver = false };
            LivePreviewScheduler dutySched = new LivePreviewScheduler(power, false);
            Check(dutySched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "duty test start");
            int initialStride = dutySched.CurrentStrideMs;
            Check(dutySched.PlanNext(1100, 0, false, false).ShouldRun, "starts a timed preview");
            dutySched.RecordObservation(450.0, 1100.0, true, false);
            Check(dutySched.CurrentStrideMs == 1500 && !dutySched.DisabledForTake, "backs off to keep the measured cost within 30%");
            Check(!dutySched.PlanNext(2599, 0, false, false).ShouldRun && dutySched.PlanNext(2600, 0, false, false).ShouldRun,
                "honors the full duty cooldown before decoding again");
            for (int i = 0; i < 15; i++) dutySched.RecordObservation(80, 1100, true, false);
            Check(dutySched.CurrentStrideMs == initialStride, "healthy decodes recover from one-time session warm-up");

            LivePreviewScheduler overBudget = new LivePreviewScheduler(power, false);
            Check(overBudget.BeginTake(LocalModelTier.CohereNano, AsrBackend.Vulkan, 6000, false, out reason), "window backoff test start");
            overBudget.RecordObservation(1600, 5000, true, false);
            Check(overBudget.CurrentWindowMs < 5000 && !overBudget.DisabledForTake, "shrinks the window when stride hits its cap");
            overBudget.RecordObservation(1600, 3750, true, false);
            overBudget.RecordObservation(1600, 3500, true, false);
            Check(overBudget.DisabledForTake, "exhausting stride and window headroom disables preview");

            // Short initial windows must calibrate cleanly despite fixed overhead.
            LivePreviewScheduler calibSched = new LivePreviewScheduler(power, false);
            Check(calibSched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "calib test start");
            calibSched.RecordObservation(400.0, 2500.0, true, false); // update 1: calibrates (0.08) & backs off stride for >30% duty
            calibSched.RecordObservation(380.0, 3800.0, true, false); // update 2: refines baseline to 0.076
            Check(!calibSched.DisabledForTake && calibSched.CurrentStrideMs > 1200, "calibration adapts without false drift disable");
            // Sustained mild drift (> 1.5x calibrated) for 3 consecutive updates backs off stride.
            int strideBeforeMild = calibSched.CurrentStrideMs;
            calibSched.RecordObservation(650.0, 5000.0, true, false); // 0.13 > 0.114 (streak 1)
            calibSched.RecordObservation(650.0, 5000.0, true, false); // streak 2
            calibSched.RecordObservation(650.0, 5000.0, true, false); // streak 3 -> backoff
            Check(calibSched.CurrentStrideMs > strideBeforeMild, "3x mild drift backs off stride");

            // A cheap first window must not make normal full windows look like a slowdown.
            LivePreviewScheduler cpuSched = new LivePreviewScheduler(power, false);
            Check(cpuSched.BeginTake(LocalModelTier.CohereNano, AsrBackend.Cpu, -1, false, out reason), "CPU drift test start");
            cpuSched.RecordObservation(90.0, 1100.0, true, false);
            cpuSched.RecordObservation(120.0, 1800.0, true, false);
            for (int i = 0; i < 12; i++) cpuSched.RecordObservation(300.0, 5000.0, true, false);
            Check(!cpuSched.DisabledForTake && cpuSched.CurrentStrideMs == 1000, "normal full windows only pay the duty cooldown, stride=" + cpuSched.CurrentStrideMs);

            // One CPU spike pays its cooldown, then the cadence and the skipped audio both recover.
            LivePreviewScheduler spike = new LivePreviewScheduler(power, false);
            Check(spike.BeginTake(LocalModelTier.CohereNano, AsrBackend.Cpu, -1, false, out reason), "spike test start");
            Check(spike.PlanNext(10000, 9000, false, false).WindowStartMs == 7700, "normal CPU window keeps 1.3 s of context");
            spike.RecordObservation(1200.0, 2300.0, true, false);
            Check(!spike.PlanNext(13900, 9000, false, false).ShouldRun, "the spike still pays its 4 s cooldown");
            PreviewWindowPlan afterSpike = spike.PlanNext(14600, 9000, false, false);
            Check(afterSpike.ShouldRun && afterSpike.WindowStartMs == 7700, "a late decode reaches back to the commit frontier, start=" + afterSpike.WindowStartMs);
            spike.RecordObservation(200.0, 6900.0, true, false);
            Check(spike.CurrentStrideMs == 700 && !spike.DisabledForTake, "one cheap decode restores the cadence");

            // Sustained severe RTF drift (> 2.5x calibrated) disables after 2 updates.
            LivePreviewScheduler driftSched = new LivePreviewScheduler(power, false);
            Check(driftSched.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 6000, false, out reason), "drift test start");
            driftSched.RecordObservation(140.0, 5000.0, true, false); // calibrate at 0.028
            driftSched.RecordObservation(140.0, 5000.0, true, false);
            driftSched.RecordObservation(420.0, 5000.0, true, false); // 0.084 = 3x baseline (streak 1)
            Check(!driftSched.DisabledForTake, "single spike does not kill session");
            driftSched.RecordObservation(420.0, 5000.0, true, false); // streak 2 -> disabled
            Check(driftSched.DisabledForTake, "2 consecutive > 2.5x RTF spikes disable preview");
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
        }

        public bool Loaded { get; private set; }
        public string Backend { get; private set; }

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
            Loaded = true;
            Backend = request.Backend == AsrBackend.Vulkan ? "vulkan" : "cpu";
            AsrLoadResult result = AsrLoadResult.Failure(AsrError.Ok, "");
            result.BackendUsed = Backend;
            result.Arch = "fake";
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
            if (mode == "slow" || mode == "hog-slow")
            {
                for (int i = 0; i < 200; i++)
                {
                    if (abort()) { output.Aborted = true; output.Text = ""; return output; }
                    Thread.Sleep(50);
                }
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

        public ChunkOutput RunPreview(float[] pcm, int offset, int count, string[] vocabulary, Func<bool> abort)
        {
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
