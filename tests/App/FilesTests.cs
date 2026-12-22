using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Local;
using Murmur.App.Meetings;

namespace Murmur.Tests.App
{
    public static class FilesTests
    {
        private static string self;
        private static string scratch;

        public static int Main(string[] args)
        {
            // This exe doubles as the ASR worker host for the live test.
            if (args.Length > 0 && args[0] == "--asr-worker") return AsrWorkerMain.Run(args);
            // Stands in for the GUI Murmur.exe's --transcribe console hookup (see TestCliConsole).
            if (args.Length > 0 && args[0] == "--cli-console-probe")
            {
                CliConsole.Connect();
                Console.Out.WriteLine("probe-out");
                Console.Error.WriteLine("probe-err");
                return 42;
            }

            self = Process.GetCurrentProcess().MainModule.FileName;
            scratch = Path.Combine(Path.GetTempPath(), "murmur-files-tests-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(scratch);
            try
            {
                TestPropVariantBuffer();
                TestDecoderFixtures();
                TestChunkingBoundaries();
                TestExportFormats();
                TestCliParsingAndExits();
                TestJobWithFakeTranscriber();
                TestQuietFileTrimsOverlap();
                TestFailedChunkIsTriedAgain();
                TestCancel();
                TestScratchLocationAndSweep();
                TestMeetingRetryPolicy();
                TestCliConsole();
                TestFaithfulRules();
                TestMemoryGateOffline();
                TestModelChoiceReachesFiles();
                Console.WriteLine("PASS: media decoding, chunking, export formats, CLI parsing/exits, cancel, faithful rules, memory gate.");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
            }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch (Exception) { }
            }
            if (Environment.GetEnvironmentVariable("MURMUR_LIVE_ASR") == "1")
            {
                try { Live(); }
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

        // ---- Decoder fixtures (ffmpeg creates them; skipped with a note when unavailable) ------

        private static string FindFfmpeg()
        {
            string fromEnv = Environment.GetEnvironmentVariable("MURMUR_FFMPEG");
            if (!String.IsNullOrEmpty(fromEnv) && File.Exists(fromEnv)) return fromEnv;
            string tools = @"D:\murmur-dev\tools";
            try
            {
                if (Directory.Exists(tools))
                {
                    string[] found = Directory.GetFiles(tools, "ffmpeg.exe", SearchOption.AllDirectories);
                    if (found.Length > 0) return found[0];
                }
            }
            catch (Exception) { }
            return "ffmpeg"; // PATH lookup; Process.Start will throw if missing
        }

        private static bool RunFfmpeg(string ffmpeg, string arguments)
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(ffmpeg, arguments);
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                using (Process child = Process.Start(info))
                {
                    child.StandardOutput.ReadToEnd();
                    child.StandardError.ReadToEnd();
                    if (!child.WaitForExit(60000)) { try { child.Kill(); } catch (Exception) { } return false; }
                    return child.ExitCode == 0;
                }
            }
            catch (Exception) { return false; }
        }

        private static string Quoted(string path) { return "\"" + path + "\""; }

        // Mirror of the Windows PROPVARIANT layout: vt + 3 reserved WORDs, then a union whose
        // largest members (DECIMAL / BLOB) are 16 bytes on x64.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct PropVariantMirror
        {
            public ushort vt;
            public ushort reserved1, reserved2, reserved3;
            public IntPtr union1;
            public IntPtr union2;
        }

        private static void TestPropVariantBuffer()
        {
            // Regression: the duration read once passed a 16-byte buffer, and the x64 callee wrote 24.
            int size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(PropVariantMirror));
            Check(IntPtr.Size == 8 && size == 24, "x64 PROPVARIANT is 24 bytes (got " + size + ")");
            Check(MediaFoundationDecoder.PropVariantBytes >= size, "duration buffer holds a whole PROPVARIANT");
        }

        private static void TestDecoderFixtures()
        {
            string ffmpeg = FindFfmpeg();
            string wav = Path.Combine(scratch, "tone44.wav");
            bool made = RunFfmpeg(ffmpeg,
                "-y -loglevel error -f lavfi -i \"sine=frequency=440:duration=3\" -ar 44100 -ac 2 " + Quoted(wav));
            if (!made || !File.Exists(wav))
            {
                Console.WriteLine("SKIP: decoder fixtures (ffmpeg not available to create synthetic tone files).");
                return;
            }

            // Resample correctness on the WAV itself: 3.000 s at 44.1 kHz stereo -> 48000 samples.
            double wavPeak;
            long wavSamples = DecodeAll(wav, out wavPeak);
            Check(Math.Abs(wavSamples - 48000) <= 480, "wav resample duration within 1% (got " + wavSamples + " samples)");
            Check(wavPeak > 0.01, "wav tone decoded with real signal (peak " + wavPeak + ")");

            DecodedAudioInfo info = MediaFoundationDecoder.Probe(wav);
            Check(info.DurationSeconds > 2.9 && info.DurationSeconds < 3.1, "wav probe duration ~3s (got " + info.DurationSeconds + ")");
            Check(info.SampleRate == 44100 && info.Channels == 2, "wav probe reports native format");

            string[][] cases = {
                new[] { "tone.mp3", "-c:a libmp3lame", "0.05" },
                new[] { "tone.m4a", "-c:a aac", "0.05" },
                new[] { "tone.flac", "-c:a flac", "0.01" },
            };
            for (int i = 0; i < cases.Length; i++)
            {
                string output = Path.Combine(scratch, cases[i][0]);
                bool ok = RunFfmpeg(ffmpeg, "-y -loglevel error -i " + Quoted(wav) + " " + cases[i][1] + " " + Quoted(output));
                Check(ok && File.Exists(output), "ffmpeg made " + cases[i][0]);
                double peak;
                long samples = DecodeAll(output, out peak);
                double tolerance = Double.Parse(cases[i][2], System.Globalization.CultureInfo.InvariantCulture);
                double seconds = samples / 16000.0;
                Check(Math.Abs(seconds - 3.0) / 3.0 <= tolerance,
                    cases[i][0] + " decoded duration within " + tolerance + " of 3s (got " + seconds + ")");
                Check(peak > 0.01, cases[i][0] + " decoded with real signal");
            }

            // MP4 (video + AAC audio): only the audio is read.
            string mp4 = Path.Combine(scratch, "tone.mp4");
            bool mp4Ok = RunFfmpeg(ffmpeg,
                "-y -loglevel error -f lavfi -i \"color=black:s=320x240:r=5:d=3\" -i " + Quoted(wav)
                + " -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest " + Quoted(mp4));
            if (mp4Ok && File.Exists(mp4))
            {
                double peak;
                long samples = DecodeAll(mp4, out peak);
                double seconds = samples / 16000.0;
                Check(Math.Abs(seconds - 3.0) / 3.0 <= 0.05, "mp4 decoded duration within 5% of 3s (got " + seconds + ")");
                Check(peak > 0.01, "mp4 audio decoded with real signal");
            }
            else
            {
                Console.WriteLine("SKIP: mp4 fixture (ffmpeg could not encode it here).");
            }

            // Garbage bytes are a clear decode error, not a crash.
            string garbage = Path.Combine(scratch, "garbage.wav");
            File.WriteAllBytes(garbage, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
            bool threw = false;
            try { double ignored; DecodeAll(garbage, out ignored); }
            catch (MediaDecodeException error)
            {
                threw = true;
                Check(error.Message.IndexOf("can't transcribe", StringComparison.Ordinal) >= 0,
                    "garbage file error is user-facing: " + error.Message);
            }
            Check(threw, "garbage file raises MediaDecodeException");
        }

        private static long DecodeAll(string path, out double peak)
        {
            peak = 0;
            DecodedAudioInfo info;
            long total = 0;
            double localPeak = 0;
            total = MediaFoundationDecoder.DecodeTo16kS16(path, delegate(short[] buf, int offset, int count)
            {
                for (int i = offset; i < offset + count; i++)
                {
                    double v = Math.Abs(buf[i] / 32768.0);
                    if (v > localPeak) localPeak = v;
                }
            }, null, null, out info);
            peak = localPeak;
            return total;
        }

        // ---- Chunking ---------------------------------------------------------------------------

        private static void TestChunkingBoundaries()
        {
            // 65 s of continuous loud tone: hard cap splits it, cores tile without overlap.
            MeetingChunker chunker = new MeetingChunker("You");
            List<MeetingChunkSpec> specs = new List<MeetingChunkSpec>();
            short[] loud = new short[16000]; // 1 s blocks
            for (int i = 0; i < loud.Length; i++) loud[i] = (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / 16000.0));
            for (int sec = 0; sec < 65; sec++)
            {
                List<MeetingChunkSpec> emitted = chunker.Feed(loud, 0, loud.Length);
                if (emitted != null) specs.AddRange(emitted);
            }
            MeetingChunkSpec tail = chunker.Flush();
            if (tail != null) specs.Add(tail);
            Check(specs.Count >= 2, "65s continuous speech splits into multiple chunks (got " + specs.Count + ")");
            long previousEnd = 0;
            for (int i = 0; i < specs.Count; i++)
            {
                MeetingChunkSpec spec = specs[i];
                Check(spec.CoreEndSample - spec.CoreStartSample <= 31L * 16000, "chunk " + i + " core <= ~30s");
                Check(spec.ReadSampleCount <= 35 * 16000, "chunk " + i + " read <= 35s engine cap");
                Check(spec.CoreStartSample >= previousEnd, "chunk " + i + " does not overlap the previous core");
                previousEnd = spec.CoreEndSample;
            }
            Check(specs[specs.Count - 1].CoreEndSample >= 60L * 16000, "chunks cover the continuous tone to its end");
        }

        // ---- Export formats ---------------------------------------------------------------------

        private static void TestExportFormats()
        {
            List<TranscriptSegment> segments = new List<TranscriptSegment>();
            segments.Add(new TranscriptSegment("You", 1000, 2500, "hello   world"));
            segments.Add(new TranscriptSegment("You", 61000, 62500, "second line <tag>"));

            string txt = FileExporter.RenderTxt(segments);
            Check(txt.Contains("[00:00:01] hello world"), "txt has bracketed timestamps and collapsed text");
            Check(txt.Contains("[00:01:01]"), "txt second segment timestamp");

            string md = FileExporter.RenderMarkdown("my recording", "my recording", segments, 65000, "fake-model");
            Check(md.StartsWith("# my recording"), "md title");
            Check(md.Contains("- **Duration:** 00:01:05"), "md duration");
            Check(md.Contains("**00:00:01**"), "md segment timestamp");

            string srt = FileExporter.RenderSrt(segments);
            Check(srt.Contains("1\r\n00:00:01,000 --> 00:00:02,500"), "srt cue timing");
            Check(srt.Contains("hello world"), "srt text");
            Check(srt.IndexOf("You:", StringComparison.Ordinal) < 0, "srt has no speaker label for files");
            Check(srt.Contains("&lt;tag&gt;"), "srt escapes angle brackets");

            string vtt = FileExporter.RenderVtt(segments);
            Check(vtt.StartsWith("WEBVTT"), "vtt header");
            Check(vtt.Contains("00:00:01.000 --> 00:00:02.500"), "vtt cue timing");

            // WriteAll: unique stem on collision, only requested formats written.
            string dir = Path.Combine(scratch, "export");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "clip.txt"), "old");
            List<string> paths = FileExporter.WriteAll(dir, "clip", segments, 65000, "fake-model", FileOutputFormats.Txt | FileOutputFormats.Srt);
            Check(paths.Count == 2, "WriteAll wrote txt+srt only");
            Check(paths[0].EndsWith("clip (2).txt", StringComparison.OrdinalIgnoreCase), "collision gets (2) stem: " + paths[0]);
            Check(File.Exists(paths[1]), "srt written next to txt with same stem");
            Check(File.ReadAllText(Path.Combine(dir, "clip.txt")) == "old", "existing transcript never overwritten");
        }

        // ---- CLI --------------------------------------------------------------------------------

        private static void TestCliParsingAndExits()
        {
            FileTranscriptionCliOptions options;
            Check(FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav" }, out options)
                && options.InputPath == "a.wav" && options.Formats == (FileOutputFormats.Txt | FileOutputFormats.Markdown) && !options.Help,
                "cli default output is txt and md");
            Check(FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "--format", "all" }, out options)
                && options.Formats == FileOutputFormats.All, "cli --format all keeps every format available");
            Check(FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "--out", "out", "--format", "txt,srt" }, out options)
                && options.OutputDirectory == "out" && options.Formats == (FileOutputFormats.Txt | FileOutputFormats.Srt),
                "cli --out/--format list");
            Check(FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "--format=md" }, out options)
                && options.Formats == FileOutputFormats.Markdown, "cli --format=md");
            Check(FileTranscriptionCli.TryParse(new[] { "--transcribe", "--help" }, out options) && options.Help, "cli help");
            Check(!FileTranscriptionCli.TryParse(new[] { "--transcribe" }, out options) && options == null
                && FileTranscriptionCli.LastError != null, "cli bare --transcribe is a usage error");
            Check(!FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "--bogus" }, out options), "cli unknown option rejected");
            Check(!FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "--format", "bogus" }, out options), "cli bad format rejected");
            Check(!FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "b.wav" }, out options), "cli extra positional rejected");
            Check(!FileTranscriptionCli.TryParse(new[] { "--transcribe", "a.wav", "--out" }, out options), "cli missing --out value rejected");
            Check(StartupArguments.IsTranscribe(new[] { "--transcribe" }), "startup recognises bare --transcribe");
            Check(StartupArguments.IsTranscribe(new[] { "--transcribe", "x.wav" }), "startup recognises --transcribe <file>");
            Check(!StartupArguments.IsTranscribe(new[] { "--transcribe-file" }), "startup rejects lookalike switch");

            // Exit codes through the testable core with a fake engine.
            string wav = WriteToneWav(Path.Combine(scratch, "cli.wav"), 3, 0);
            StringWriter stdout = new StringWriter();
            StringWriter stderr = new StringWriter();
            int code = FileTranscriptionCli.Run(new[] { "--transcribe", wav, "--format", "txt" },
                delegate { return new FakeTranscriber(); }, null, null, stdout, stderr);
            Check(code == FileTranscriptionCli.ExitOk, "cli success exit 0 (stderr: " + stderr + ")");
            Check(stdout.ToString().Contains("Done."), "cli prints completion to stdout");

            string defaultDir = Path.Combine(scratch, "cli-default");
            Directory.CreateDirectory(defaultDir);
            code = FileTranscriptionCli.Run(new[] { "--transcribe", wav, "--out", defaultDir },
                delegate { return new FakeTranscriber(); }, null, null, new StringWriter(), new StringWriter());
            Check(code == FileTranscriptionCli.ExitOk
                && File.Exists(Path.Combine(defaultDir, "cli.txt"))
                && File.Exists(Path.Combine(defaultDir, "cli.md"))
                && !File.Exists(Path.Combine(defaultDir, "cli.srt"))
                && !File.Exists(Path.Combine(defaultDir, "cli.vtt")),
                "cli without --format writes only txt and md");

            code = FileTranscriptionCli.Run(new[] { "--transcribe", Path.Combine(scratch, "missing.wav") },
                delegate { return new FakeTranscriber(); }, null, null, new StringWriter(), new StringWriter());
            Check(code == FileTranscriptionCli.ExitInputNotFound, "cli missing file exit 2 (got " + code + ")");

            code = FileTranscriptionCli.Run(new[] { "--transcribe", wav, "--format", "bogus" },
                delegate { return new FakeTranscriber(); }, null, null, new StringWriter(), new StringWriter());
            Check(code == FileTranscriptionCli.ExitUsage, "cli bad format exit 1 (got " + code + ")");

            code = FileTranscriptionCli.Run(new[] { "--transcribe", "--help" },
                delegate { return new FakeTranscriber(); }, null, null, new StringWriter(), new StringWriter());
            Check(code == FileTranscriptionCli.ExitOk, "cli help exit 0");

            code = FileTranscriptionCli.Run(new[] { "--transcribe", wav },
                delegate { return new FakeTranscriber(false); }, null, null, new StringWriter(), new StringWriter());
            Check(code == FileTranscriptionCli.ExitEngineNotReady, "cli not-ready engine exit 4 (got " + code + ")");

            string garbage = Path.Combine(scratch, "cli-garbage.wav");
            File.WriteAllBytes(garbage, new byte[] { 9, 9, 9, 9 });
            code = FileTranscriptionCli.Run(new[] { "--transcribe", garbage },
                delegate { return new FakeTranscriber(); }, null, null, new StringWriter(), new StringWriter());
            Check(code == FileTranscriptionCli.ExitDecodeFailed, "cli decode failure exit 3 (got " + code + ")");
        }

        // ---- Job with fake engine ---------------------------------------------------------------

        private sealed class FakeTranscriber : IFileTranscriber
        {
            private readonly bool ready;
            public int Calls;
            public Action OnTranscribe;
            public string[] Texts;
            public int FailCalls;          // the first calls fail
            public bool MayWorkLater;

            public FakeTranscriber() : this(true) { }
            public FakeTranscriber(bool ready) { this.ready = ready; }

            public bool IsReady(out string reason)
            {
                reason = ready ? null : "No local model installed - see Settings > Advanced";
                return ready;
            }

            public FileTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary)
            {
                Calls++;
                if (OnTranscribe != null) OnTranscribe();
                FileTranscribeOutcome outcome = new FileTranscribeOutcome();
                outcome.Ok = Calls > FailCalls;
                outcome.MayWorkLater = MayWorkLater;
                outcome.Text = Texts != null ? Texts[Calls - 1] : "chunk speech " + Calls;
                outcome.ModelId = "fake-model";
                outcome.RunMs = 50;
                return outcome;
            }

            public void Cancel() { }
        }

        private static string WriteToneWav(string path, int seconds, int pauseAtSecond)
        {
            using (CrashSafeWavWriter writer = new CrashSafeWavWriter(path))
            {
                short[] block = new short[16000];
                for (int sec = 0; sec < seconds; sec++)
                {
                    for (int i = 0; i < block.Length; i++)
                    {
                        block[i] = sec == pauseAtSecond
                            ? (short)0
                            : (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / 16000.0));
                    }
                    writer.Write(block, 0, block.Length);
                }
            }
            return path;
        }

        private static void TestJobWithFakeTranscriber()
        {
            // 7 s of tone, 8 s of silence and 7 s of tone: the long pause makes two chunks.
            string dir = Path.Combine(scratch, "job");
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "meeting.wav");
            using (CrashSafeWavWriter writer = new CrashSafeWavWriter(wav))
            {
                WriteSeconds(writer, 7, true);
                WriteSeconds(writer, 8, false);
                WriteSeconds(writer, 7, true);
            }

            FakeTranscriber fake = new FakeTranscriber();
            List<FileTranscriptionProgress> seen = new List<FileTranscriptionProgress>();
            FileTranscriptionResult result = RunJob(fake, wav, dir, delegate(FileTranscriptionProgress p)
            {
                lock (seen) seen.Add(p);
            });
            Check(result.Ok, "job succeeds with fake engine: " + result.Error);
            Check(fake.Calls >= 2, "job transcribed at least 2 chunks (got " + fake.Calls + ")");
            Check(result.Segments.Count == fake.Calls, "one segment per chunk");
            Check(result.OutputPaths.Count == 4, "all four formats written");
            for (int i = 0; i < result.OutputPaths.Count; i++)
                Check(File.Exists(result.OutputPaths[i]), "output exists: " + result.OutputPaths[i]);
            Check(result.Segments[0].StartMs >= 0 && result.Segments[result.Segments.Count - 1].EndMs <= 22500,
                "segment timestamps inside the file");
            Check(seen.Count > 0 && seen[seen.Count - 1].Fraction >= 0.99, "progress reaches the end");
            for (int i = 1; i < seen.Count; i++)
                Check(seen[i].Fraction >= seen[i - 1].Fraction && seen[i].Fraction <= 1, "progress never goes back (" + seen[i - 1].Fraction + " then " + seen[i].Fraction + ")");

            string txt = File.ReadAllText(result.OutputPaths[0]);
            Check(txt.Contains("chunk speech"), "txt output contains transcribed text");
            Check(File.ReadAllText(result.OutputPaths[2]).StartsWith("1"), "srt output written");

            // Unique stem: running again next to the same source must not clobber the first run.
            FileTranscriptionResult second = RunJob(new FakeTranscriber(), wav, dir, null);
            Check(second.Ok && second.OutputPaths[0] != result.OutputPaths[0], "second run gets a fresh stem");
        }

        // Too quiet for the chunker: the 25 s tiles read past each edge, so both hear the boundary words.
        private static void TestQuietFileTrimsOverlap()
        {
            string dir = Path.Combine(scratch, "quiet");
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "quiet.wav");
            using (CrashSafeWavWriter writer = new CrashSafeWavWriter(wav)) WriteSeconds(writer, 30, false);

            FakeTranscriber fake = new FakeTranscriber();
            fake.Texts = new[] { "one two three", "two three four" };
            FileTranscriptionResult result = RunJob(fake, wav, dir, null);
            Check(result.Ok && fake.Calls == 2, "a quiet 30 s file is transcribed as two tiles (got " + fake.Calls + ")");
            Check(result.Segments.Count == 2 && result.Segments[0].Text == "one two three" && result.Segments[1].Text == "four",
                "words heard by both tiles appear once");
        }

        private static void TestFailedChunkIsTriedAgain()
        {
            string dir = Path.Combine(scratch, "failed");
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "failed.wav");
            using (CrashSafeWavWriter writer = new CrashSafeWavWriter(wav)) WriteSeconds(writer, 3, true);
            FileTranscriptionOptions options = new FileTranscriptionOptions();
            options.SourcePath = wav;
            options.OutputDirectory = dir;
            options.ScratchDirectory = Path.Combine(scratch, "scratch");

            FakeTranscriber passing = new FakeTranscriber { FailCalls = 3, MayWorkLater = true };
            FileTranscriptionResult result = new FileTranscriptionJob { RetryDelaysMs = new[] { 0, 1, 1, 1 } }.Run(passing, options, null);
            Check(result.Ok && passing.Calls == 4 && result.Segments.Count == 1, "a chunk that failed for a passing reason is tried again (" + passing.Calls + ")");
            FakeTranscriber lasting = new FakeTranscriber { FailCalls = 99, MayWorkLater = true };
            result = new FileTranscriptionJob { RetryDelaysMs = new[] { 0, 1, 1, 1 } }.Run(lasting, options, null);
            Check(result.Status == FileTranscriptionStatus.EngineFailed && lasting.Calls == 5, "and then the job fails (" + lasting.Calls + ")");
            FakeTranscriber broken = new FakeTranscriber { FailCalls = 99 };
            result = new FileTranscriptionJob().Run(broken, options, null);
            Check(result.Status == FileTranscriptionStatus.EngineFailed && broken.Calls == 1, "a chunk the engine cannot take fails at once");
            FileTranscriptionJob waiting = new FileTranscriptionJob { RetryDelaysMs = new[] { 60000 } };
            FakeTranscriber stuck = new FakeTranscriber { FailCalls = 99, MayWorkLater = true };
            stuck.OnTranscribe = delegate { ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(100); waiting.Cancel(); }); };
            Check(waiting.Run(stuck, options, null).Status == FileTranscriptionStatus.Cancelled, "cancel works while waiting");
        }

        private static void WriteSeconds(CrashSafeWavWriter writer, int seconds, bool loud)
        {
            short[] block = new short[16000];
            for (int sec = 0; sec < seconds; sec++)
            {
                for (int i = 0; i < block.Length; i++)
                    block[i] = loud ? (short)(12000 * Math.Sin(2 * Math.PI * 440 * i / 16000.0)) : (short)0;
                writer.Write(block, 0, block.Length);
            }
        }

        private static FileTranscriptionResult RunJob(IFileTranscriber transcriber, string source, string outputDir, Action<FileTranscriptionProgress> progress)
        {
            FileTranscriptionJob job = new FileTranscriptionJob();
            FileTranscriptionOptions options = new FileTranscriptionOptions();
            options.SourcePath = source;
            options.OutputDirectory = outputDir;
            options.Formats = FileOutputFormats.All;
            options.ScratchDirectory = Path.Combine(scratch, "scratch");
            return job.Run(transcriber, options, progress);
        }

        private static void TestCancel()
        {
            string dir = Path.Combine(scratch, "cancel");
            Directory.CreateDirectory(dir);
            string wav = Path.Combine(dir, "cancel.wav");
            using (CrashSafeWavWriter writer = new CrashSafeWavWriter(wav))
            {
                WriteSeconds(writer, 7, true);
                WriteSeconds(writer, 2, false);
                WriteSeconds(writer, 7, true);
            }

            // Cancel from inside the first chunk: the job must stop before writing any output.
            FileTranscriptionJob job = new FileTranscriptionJob();
            FakeTranscriber fake = new FakeTranscriber();
            fake.OnTranscribe = delegate { job.Cancel(); };
            FileTranscriptionOptions options = new FileTranscriptionOptions();
            options.SourcePath = wav;
            options.OutputDirectory = dir;
            options.Formats = FileOutputFormats.All;
            options.ScratchDirectory = Path.Combine(scratch, "scratch");
            FileTranscriptionResult result = job.Run(fake, options, null);
            Check(result.Status == FileTranscriptionStatus.Cancelled, "mid-run cancel reports Cancelled (got " + result.Status + ")");
            Check(result.OutputPaths.Count == 0, "cancelled run writes no outputs");
            Check(Directory.GetFiles(dir, "*.txt").Length == 0, "no txt left behind after cancel");

            // Cancel before starting: decode aborts immediately.
            FileTranscriptionJob preCancelled = new FileTranscriptionJob();
            preCancelled.Cancel();
            FileTranscriptionResult early = preCancelled.Run(new FakeTranscriber(), options, null);
            Check(early.Status == FileTranscriptionStatus.Cancelled, "pre-cancelled job reports Cancelled");
        }

        // Regression: the decoded scratch WAV no longer lands in %TEMP% (C:); it goes to a hidden
        // ".murmur-tmp" next to the output and is removed afterwards; crash leftovers are swept.
        private static void TestScratchLocationAndSweep()
        {
            string previous = Environment.GetEnvironmentVariable("MURMUR_FILES_SCRATCH");
            Environment.SetEnvironmentVariable("MURMUR_FILES_SCRATCH", null);
            try
            {
                string dir = Path.Combine(scratch, "scratch-location");
                string output = Path.Combine(dir, "out");
                Directory.CreateDirectory(output);
                string wav = Path.Combine(dir, "source.wav");
                using (CrashSafeWavWriter writer = new CrashSafeWavWriter(wav)) WriteSeconds(writer, 3, true);
                string expected = Path.Combine(output, FileTranscriptionEngine.ScratchFolderName);
                Check(FileTranscriptionEngine.ResolveScratchDirectory(output) == expected, "default scratch is next to the output");

                string seenScratch = null;
                bool hidden = false;
                FakeTranscriber fake = new FakeTranscriber();
                fake.OnTranscribe = delegate
                {
                    if (!Directory.Exists(expected)) return;
                    string[] files = Directory.GetFiles(expected, "murmur-file-*.wav");
                    if (files.Length == 1) seenScratch = files[0];
                    hidden = (new DirectoryInfo(expected).Attributes & FileAttributes.Hidden) != 0;
                };
                FileTranscriptionJob job = new FileTranscriptionJob();
                FileTranscriptionOptions options = new FileTranscriptionOptions();
                options.SourcePath = wav;
                options.OutputDirectory = output;
                options.Formats = FileOutputFormats.All;
                FileTranscriptionResult result = job.Run(fake, options, null);
                Check(result.Ok, "job with default scratch succeeds: " + result.Error);
                Check(seenScratch != null && hidden, "scratch WAV was in the hidden .murmur-tmp folder during the run");
                Check(!Directory.Exists(expected), "the .murmur-tmp folder is removed when the run ends");

                // Sweep: only murmur-file-*.wav older than an hour goes; fresh runs and other files stay.
                string leftovers = Path.Combine(dir, "leftovers", FileTranscriptionEngine.ScratchFolderName);
                Directory.CreateDirectory(leftovers);
                string stale = Path.Combine(leftovers, "murmur-file-stale.wav");
                string fresh = Path.Combine(leftovers, "murmur-file-fresh.wav");
                string other = Path.Combine(leftovers, "keep-me.wav");
                File.WriteAllText(stale, "x"); File.WriteAllText(fresh, "x"); File.WriteAllText(other, "x");
                File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
                File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddHours(-2));
                Check(FileTranscriptionEngine.SweepStaleScratch(leftovers) == 1, "one stale scratch file swept");
                Check(!File.Exists(stale) && File.Exists(fresh) && File.Exists(other), "sweep keeps fresh and foreign files");
                File.Delete(fresh); File.Delete(other);
                File.WriteAllText(stale, "x");
                File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));
                FileTranscriptionEngine.SweepStaleScratch(leftovers);
                Check(!Directory.Exists(leftovers), "an emptied .murmur-tmp folder is removed by the sweep");
                Check(FileTranscriptionEngine.SweepStaleScratch(Path.Combine(dir, "missing")) == 0, "missing folder is a no-op");
            }
            finally { Environment.SetEnvironmentVariable("MURMUR_FILES_SCRATCH", previous); }
        }

        // Regression: Murmur.exe is /target:winexe, so a console that runs `--transcribe` gave it no
        // stdout/stderr. Redirected streams must still be used as is; missing ones attach to the parent
        // console. MURMUR_CLI_EXE=<path to build\Murmur.exe> runs the attach case against the real exe.
        private static void TestCliConsole()
        {
            Check(CliConsole.NeedsParentConsole(IntPtr.Zero, 0), "missing std handle attaches");
            Check(CliConsole.NeedsParentConsole(new IntPtr(-1), 0), "invalid std handle attaches");
            Check(CliConsole.NeedsParentConsole(new IntPtr(8), CliConsole.FileTypeUnknown), "unknown handle attaches");
            Check(!CliConsole.NeedsParentConsole(new IntPtr(8), 3) && !CliConsole.NeedsParentConsole(new IntPtr(8), 1)
                && !CliConsole.NeedsParentConsole(new IntPtr(8), 2), "pipe, file and console handles are kept");

            ProcessStartInfo info = new ProcessStartInfo(self, "--cli-console-probe");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            using (Process child = Process.Start(info))
            {
                string output = child.StandardOutput.ReadToEnd();
                string error = child.StandardError.ReadToEnd();
                child.WaitForExit();
                Check(output.Trim() == "probe-out" && error.Trim() == "probe-err" && child.ExitCode == 42,
                    "redirected streams are kept (" + output.Trim() + "|" + error.Trim() + "|" + child.ExitCode + ")");
            }

            using (SafeConsoleBuffer console = SafeConsoleBuffer.Open())
            {
                if (console == null) { Console.WriteLine("SKIP: CLI console attach (this test process has no console)."); return; }
                // Windows does not let a low-integrity process write to its parent's console.
                int integrity = AutoPaste.CurrentIntegrity();
                if (integrity >= 0 && integrity < 0x2000) { Console.WriteLine("SKIP: CLI console attach (this test process runs at low integrity)."); return; }
                string real = Environment.GetEnvironmentVariable("MURMUR_CLI_EXE");
                string exe = String.IsNullOrEmpty(real) ? self : real;
                string arguments = String.IsNullOrEmpty(real) ? "--cli-console-probe" : "--transcribe --help";
                string expectOut = String.IsNullOrEmpty(real) ? "probe-out" : "Usage: Murmur.exe --transcribe";
                string expectErr = String.IsNullOrEmpty(real) ? "probe-err" : "start \"\" /wait";
                int exit = NativeLaunch.RunWithoutStdHandles(exe, arguments, String.IsNullOrEmpty(real));
                string screen = console.ReadAll();
                Check(exit == (String.IsNullOrEmpty(real) ? 42 : 0), "attached run exit code " + exit);
                Check(screen.Contains(expectOut) && screen.Contains(expectErr), "output reaches the parent console after AttachConsole");
                Console.WriteLine("CLI console attach verified against " + Path.GetFileName(exe) + ".");
            }
        }

        private sealed class SafeConsoleBuffer : IDisposable
        {
            private readonly Microsoft.Win32.SafeHandles.SafeFileHandle handle;
            private SafeConsoleBuffer(Microsoft.Win32.SafeHandles.SafeFileHandle handle) { this.handle = handle; }

            internal static SafeConsoleBuffer Open()
            {
                var h = NativeLaunch.CreateFile("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); return null; }
                return new SafeConsoleBuffer(h);
            }

            internal string ReadAll()
            {
                NativeLaunch.ScreenBufferInfo info;
                if (!NativeLaunch.GetConsoleScreenBufferInfo(handle, out info)) return "";
                int length = info.SizeX * info.SizeY;
                StringBuilder text = new StringBuilder(length);
                int read;
                NativeLaunch.ReadConsoleOutputCharacter(handle, text, length, 0, out read);
                return text.ToString();
            }

            public void Dispose() { handle.Dispose(); }
        }

        private static class NativeLaunch
        {
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            internal struct ScreenBufferInfo
            {
                public short SizeX, SizeY, CursorX, CursorY;
                public ushort Attributes;
                public short Left, Top, Right, Bottom, MaxX, MaxY;
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private struct StartupInfo
            {
                public int cb; public string lpReserved, lpDesktop, lpTitle;
                public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
                public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
            private struct ProcessInformation { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

            // Like a console launching a GUI exe: no std handles; DETACHED_PROCESS makes a console-subsystem
            // stand-in start without a console of its own.
            internal static int RunWithoutStdHandles(string exe, string arguments, bool detach)
            {
                StartupInfo si = new StartupInfo();
                si.cb = System.Runtime.InteropServices.Marshal.SizeOf(typeof(StartupInfo));
                si.dwFlags = 0x100 | 0x1;   // STARTF_USESTDHANDLES (all null) | STARTF_USESHOWWINDOW
                si.wShowWindow = 7;          // SW_SHOWMINNOACTIVE
                ProcessInformation pi;
                StringBuilder command = new StringBuilder("\"" + exe + "\" " + arguments);
                if (!CreateProcess(null, command, IntPtr.Zero, IntPtr.Zero, true, detach ? 0x8u : 0u, IntPtr.Zero, null, ref si, out pi))
                    throw new Exception("CreateProcess failed: " + System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                try
                {
                    if (WaitForSingleObject(pi.hProcess, 60000) != 0) throw new Exception("console probe timed out");
                    uint code;
                    GetExitCodeProcess(pi.hProcess, out code);
                    return (int)code;
                }
                finally { CloseHandle(pi.hProcess); CloseHandle(pi.hThread); }
            }

            [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            private static extern bool CreateProcess(string app, StringBuilder command, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                IntPtr env, string dir, ref StartupInfo si, out ProcessInformation pi);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);
            [System.Runtime.InteropServices.DllImport("kernel32.dll")]
            private static extern bool CloseHandle(IntPtr handle);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            internal static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa,
                uint creation, uint flags, IntPtr template);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
            internal static extern bool GetConsoleScreenBufferInfo(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out ScreenBufferInfo info);
            [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
            internal static extern bool ReadConsoleOutputCharacter(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StringBuilder text,
                int length, int coord, out int read);
        }

        private static void TestMeetingRetryPolicy()
        {
            Check(LocalMeetingTranscriber.IsTransientFailure(new LocalOutcome { Error = AsrError.WorkerCrashed }),
                "a crash without a CPU retry is retried");
            Check(!LocalMeetingTranscriber.IsTransientFailure(new LocalOutcome { Error = AsrError.WorkerCrashed, RetriedOnCpu = true }),
                "a crash already retried on CPU is not run again");
            Check(LocalMeetingTranscriber.IsTransientFailure(new LocalOutcome { Error = AsrError.Cancelled, RetriedOnCpu = true }),
                "a cancelled chunk is always retried");
        }

        private static void TestFaithfulRules()
        {
            TextRules rules = new TextRules();
            rules.Replacements = new List<ReplacementRule>();
            ReplacementRule replacement = new ReplacementRule();
            replacement.From = "kubernetis";
            replacement.To = "Kubernetes";
            replacement.Enabled = true;
            rules.Replacements.Add(replacement);
            rules.Vocabulary = new List<VocabularyRule>();
            rules.Snippets = new List<SnippetRule>();
            SnippetRule snippet = new SnippetRule();
            snippet.Trigger = "magic phrase";
            snippet.Text = "EXPANDED";
            snippet.Enabled = true;
            rules.Snippets.Add(snippet);
            rules.RemoveFillers = true;
            rules.FixSelfCorrections = true;

            TextPipeline safe = FileTranscriptionEngine.CreateFaithfulPipeline(rules, PunctuationMode.FewerBreaks);
            Check(safe.Apply("kubernetis") == "Kubernetes", "faithful rules keep replacements");
            Check(safe.Apply("um, hello there") == "um, hello there", "faithful rules keep fillers (no removal)");
            Check(safe.Apply("magic phrase") == "magic phrase", "faithful rules disable snippets");
            Check(safe.Apply("Tuesday, sorry, Wednesday") == "Tuesday, sorry, Wednesday",
                "faithful rules disable self-correction fixes");
            string breaks = "So, we met. And, then, we left.";
            foreach (PunctuationMode mode in new[] { PunctuationMode.FewerBreaks, PunctuationMode.Balanced })
                Check(FileTranscriptionEngine.CreateFaithfulPipeline(new TextRules(), mode).Apply(breaks) == TextPipeline.ApplyPunctuation(breaks, mode),
                    "files and meetings follow the punctuation setting (" + mode + ")");
        }

        private static void TestMemoryGateOffline()
        {
            string emptyRoot = Path.Combine(scratch, "no-models");
            Directory.CreateDirectory(emptyRoot);
            LocalEngineConfig config = new LocalEngineConfig();
            config.ModelsRoot = emptyRoot;
            config.RuntimeDirectory = Path.Combine(scratch, "no-runtime");
            string message, modelId;
            Check(!FileTranscriptionEngine.CheckMemory(config, LocalHardwareFacts.Unknown(), out message, out modelId),
                "memory gate refuses when no runtime/model exists");
            Check(message != null && message.Length > 0, "memory gate explains the refusal");
        }

        // Files load the model chosen for dictation, and the memory check looks at that one.
        private static void TestModelChoiceReachesFiles()
        {
            const string small = "cohere-transcribe-2.0-nano-Q8_0", stream = "parakeet-unified-en-0.6b-Q8_0", other = "whisper-large-v3-turbo";
            string models = Path.Combine(scratch, "choice");
            foreach (string id in new[] { small, stream, other })
            {
                Directory.CreateDirectory(Path.Combine(models, id));
                File.WriteAllBytes(Path.Combine(models, id, id + ".gguf"), new byte[1024]);
            }
            string runtime = Path.Combine(models, "runtime", LocalRuntime.FolderName);
            Directory.CreateDirectory(runtime);
            File.WriteAllBytes(Path.Combine(runtime, LocalRuntime.LibraryName), new byte[1]);
            AppSettings settings = new AppSettings { ModelsDirectory = models, LocalModelId = other };
            Action<LocalModelMode, string> picks = delegate(LocalModelMode mode, string expected)
            {
                settings.LocalModelMode = mode;
                LocalEngineConfig config = FileTranscriptionEngine.BuildConfig(settings, null, self);
                string message, modelId, loaded;
                FileTranscriptionEngine.CheckMemory(config, LocalHardwareFacts.Unknown(), out message, out modelId);
                using (LocalTranscriber local = new LocalTranscriber(null))
                {
                    LocalModelTier tier;
                    AsrBackend backend;
                    long vram;
                    local.Configure(config);
                    local.TryGetPlanInfo(out tier, out backend, out vram, out loaded);
                }
                Check(modelId == expected && loaded == expected, mode + " checks " + modelId + " and loads " + loaded);
            };
            picks(LocalModelMode.Auto, small);
            picks(LocalModelMode.Fastest, stream);
            picks(LocalModelMode.Specific, other);
        }

        // ---- Live (MURMUR_LIVE_ASR=1) ---------------------------------------------------------

        private static void Live()
        {
            string runtime = Environment.GetEnvironmentVariable("MURMUR_ASR_RUNTIME")
                ?? @"D:\murmur-dev\runtime-private\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan";
            string models = Environment.GetEnvironmentVariable("MURMUR_ASR_MODELS") ?? @"D:\murmur-dev\models";
            string wav = Environment.GetEnvironmentVariable("MURMUR_ASR_WAV");
            if (String.IsNullOrEmpty(wav))
            {
                // Speech test asset (LibriSpeech slice), never the user's own recordings folder.
                string libri = @"D:\murmur-dev\audio\libri";
                if (Directory.Exists(libri))
                {
                    string[] files = Directory.GetFiles(libri, "*.wav");
                    if (files.Length > 0) wav = files[0];
                }
            }
            Check(!String.IsNullOrEmpty(wav) && File.Exists(wav), "live wav exists: " + wav);
            Console.WriteLine("LIVE FILES: {0}", wav);

            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = self;
            config.ModelsRoot = models;
            config.RuntimeDirectory = runtime;
            config.IdleMinutes = 1;
            config.MaxSystemRamPercent = FileTranscriptionEngine.MaxSystemRamPercent;
            string message, modelId;
            Check(FileTranscriptionEngine.CheckMemory(config, LocalHardwareFacts.Unknown(), out message, out modelId),
                "live memory gate passes: " + message);
            Console.WriteLine("LIVE FILES: model={0}", modelId);

            string outputDir = Path.Combine(scratch, "live-out");
            Directory.CreateDirectory(outputDir);
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                local.Diagnostic += delegate(string line) { Console.WriteLine("LIVE FILES log: " + line); };
                local.Configure(config);
                FileTranscriptionJob job = new FileTranscriptionJob();
                FileTranscriptionOptions options = new FileTranscriptionOptions();
                options.SourcePath = wav;
                options.OutputDirectory = outputDir;
                options.Formats = FileOutputFormats.All;
                options.ScratchDirectory = Path.Combine(scratch, "live-scratch");
                FileTranscriptionResult result = job.Run(new LocalFileTranscriber(local), options,
                    delegate(FileTranscriptionProgress p) { Console.WriteLine("LIVE FILES progress: {0} {1:P0}", p.Stage, p.Fraction); });
                Console.WriteLine("LIVE FILES result: ok={0} status={1} audio={2:F1}s run={3:F1}s RTF={4:F3} chunks={5} model={6}",
                    result.Ok, result.Status, result.AudioSeconds, result.RunSeconds, result.Rtf, result.ChunkCount, result.ModelId);
                Check(result.Ok, "live file transcription succeeds: " + result.Error);
                Check(result.Segments.Count > 0, "live transcription produced segments");
                Check(result.OutputPaths.Count == 4, "live run wrote all four formats");
                Console.WriteLine("LIVE FILES TEXT: " + result.Segments[0].Text);
                Check(result.Rtf < 5.0, "live RTF sane (got " + result.Rtf + ")");
            }
        }
    }
}
