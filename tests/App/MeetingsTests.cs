using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Meetings;
using CrashSafeWavWriter = Murmur.App.Audio.CrashSafeWavWriter;

namespace Murmur.Tests.App
{
    internal static class MeetingsTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                CheckTimelineAlignmentAndBluetooth();
                CheckStreamInvalidationAndIndependentTracks();
                CheckWavHeaderRewriteAndRepair();
                CheckPromotedWavWriterAndBackup();
                CheckManifestRoundTrip();
                CheckChunkerBoundaries();
                CheckTranscriptLines();
                CheckChunkerResumeSeam();
                CheckTransientRetry();
                CheckJsonlAndExportRendering();
                CheckSpeakerAssignmentAndRewrite();
                CheckEchoDeduplication();
                CheckRecoveryFlowWithTruncatedWav();
                CheckRetentionSelectionAndApply();
                CheckSettingsDefaultsAndMeetingTextRules();
                CheckClaudeSkill();
                CheckBacklogQueueAndSlowTranscriberSession();
                CheckFailedPieces();
                CheckRecoveryKeepsEachPartOnce();
                CheckClosingEarly();
                Console.WriteLine("PASS: Meetings timeline alignment, WAV rewrite/repair, manifest, chunker, export, echo dedup, recovery, retention, settings and backlog queue (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static string NewTempDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "murmur-meetings-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CheckSpeakerAssignmentAndRewrite()
        {
            var turns = new[]
            {
                new SpeakerTurn { Id = 6, StartMs = 0, EndMs = 12000 },
                new SpeakerTurn { Id = 3, StartMs = 11000, EndMs = 27000 },
                new SpeakerTurn { Id = 3, StartMs = 15000, EndMs = 30000 },
                new SpeakerTurn { Id = 1, StartMs = 30000, EndMs = 38000 },
                new SpeakerTurn { Id = 1, StartMs = 34000, EndMs = 39000 }
            };
            var assignment = new DiarizationAssignment(turns);
            Check(assignment.BestLabel(0, 10000) == "Them 2", "first speaker renumbered by total speech");
            Check(assignment.BestLabel(10000, 12000) == "Them 2" && assignment.BestLabel(11000, 12000) == "Them 1",
                "greatest overlap wins with a stable rank tie-break");
            Check(assignment.BestLabel(31000, 37000) == null, "cluster under ten seconds of distinct audio dropped");
            Check(assignment.BestLabel(0, 27000) == "Them 1", "whole ASR segment uses maximum overlap");

            var remote = new TranscriptSegment("Them", 9000, 15000, "Earlier, later!");
            remote.Words = DiarizationAssignment.AlignWords(remote, new[]
            {
                new TranscriptWord { StartMs = 25, EndMs = 70, Text = "padding" },
                new TranscriptWord { StartMs = 300, EndMs = 1700, Text = "earlier" },
                new TranscriptWord { StartMs = 3300, EndMs = 5250, Text = "later" }
            }, 9000);
            Check(remote.Words != null && remote.Words[1].StartMs == 12300, "word times include original WAV offset");
            var mic = new TranscriptSegment("You", 2000, 6000, "Local voice here") { Speaker = "Them 1" };
            var raw = new[] { remote, mic, new TranscriptSegment("Them", 20000, 25000, "Segment without word timestamps.") };
            var resolved = assignment.Apply(raw);
            Check(resolved.Count == 4 && resolved[0].Speaker == "Them 2" && resolved[0].Text == "Earlier,"
                && resolved[0].EndMs == 12300 && resolved[1].StartMs == 12300 && resolved[1].Speaker == "Them 1"
                && resolved[1].Text == "later!" && Object.ReferenceEquals(resolved[2], mic), "split at a word boundary and leave You intact");

            string folder = NewTempDir("speaker-labels");
            string[] names = { MeetingPaths.MarkdownName, MeetingPaths.SrtName, MeetingPaths.VttName, MeetingPaths.TranscriptJsonlName };
            string[] paths = names.Select(name => Path.Combine(folder, name)).ToArray();
            try
            {
                var manifest = new MeetingManifest { Status = MeetingManifest.StatusFinished, DurationMs = 40000 };
                foreach (TranscriptSegment row in raw) MeetingTranscriptStore.AppendSegment(paths[3], row);
                MeetingExporter.WriteAll(folder, manifest, raw, false);
                string[] original = paths.Select(path => File.ReadAllText(path)).ToArray();

                using (var lockJsonl = new FileStream(paths[3], FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    bool failed = false;
                    try { DiarizationRewrite.Apply(folder, manifest, false, false, wav => turns); }
                    catch (IOException) { failed = true; }
                    Check(failed && paths.Select(path => File.ReadAllText(path)).SequenceEqual(original),
                        "locked JSONL fails after export replacement and restores all four originals");
                }

                // A crash after the first replacement leaves all original bytes in the journal.
                string stage = Path.Combine(folder, ".speaker-labels");
                Directory.CreateDirectory(stage);
                for (int i = 0; i < names.Length; i++) File.Copy(paths[i], Path.Combine(stage, names[i] + ".old"));
                File.WriteAllText(Path.Combine(stage, "pending"), "rollback");
                File.WriteAllText(paths[0], "Partial rewrite");
                DiarizationRewrite.RecoverPending(Path.GetDirectoryName(folder), null);
                Check(!Directory.Exists(stage) && paths.Select(path => File.ReadAllText(path)).SequenceEqual(original), "crash rollback");

                string status = DiarizationRewrite.Apply(folder, manifest, false, false, wav =>
                {
                    Check(wav == Path.Combine(folder, MeetingPaths.SystemWavName), "only the system recording reaches the diarizer");
                    return turns;
                });
                string[] updated = paths.Select(path => File.ReadAllText(path)).ToArray();
                Check(status == "Speaker labels saved." && updated[0].Contains("**Them 2:**") && updated[0].Contains("**You**"),
                    "Markdown speaker labels");
                Check(updated[1].Contains("Them 1: later!") && updated[1].Contains("You: Local voice here"), "SRT speaker labels");
                Check(updated[2].Contains("<v Them 2>Them 2: Earlier,") && updated[2].Contains("<v You>Local voice here"), "VTT speaker labels");
                List<TranscriptSegment> loaded = MeetingTranscriptStore.ReadSegments(paths[3]);
                Check(loaded.Count == 4 && loaded[0].Track == "Them" && loaded[0].Speaker == "Them 2"
                    && loaded[1].Speaker == "Them 1" && loaded[2].Track == "You" && loaded[2].Speaker == null
                    && loaded[3].Speaker == "Them 1", "JSONL retains channels and persists only remote labels");
                DiarizationRewrite.Apply(folder, manifest, false, false, wav => { throw new Exception("already labeled"); });
                Check(paths.Select(path => File.ReadAllText(path)).SequenceEqual(updated), "successful retry is byte-for-byte idempotent");
            }
            finally { DeleteDirSafe(folder); }
        }

        private static void DeleteDirSafe(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch (Exception) { }
        }

        private static short[] MakeTone(int sampleCount, double freqHz, double amplitude)
        {
            short[] buf = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                double v = amplitude * Math.Sin(2.0 * Math.PI * freqHz * i / 16000.0);
                int s = (int)Math.Round(v * 32767.0);
                if (s > short.MaxValue) s = short.MaxValue;
                if (s < short.MinValue) s = short.MinValue;
                buf[i] = (short)s;
            }
            return buf;
        }

        private static void CheckTimelineAlignmentAndBluetooth()
        {
            TrackTimelineAligner aligner = new TrackTimelineAligner(16000, 80.0);
            // Normal 20 ms jitter does not trigger zero padding.
            Check(aligner.ComputePadBeforePacket(20.0) == 0, "small jitter does not pad");
            aligner.RecordWritten(320); // 20 ms written
            Check(aligner.ComputePadBeforePacket(50.0) == 0, "within 80ms jitter tolerance does not pad");

            // Loopback silence gap: packet starts at 5000 ms while only 20 ms written -> pad 4980 ms.
            long pad = aligner.ComputePadBeforePacket(5000.0);
            Check(pad == 4980L * 16L, "silence gap pads exact missing samples (" + pad + ")");
            aligner.RecordWritten(pad);
            aligner.RecordWritten(320); // 5020 ms written

            // Idle pad keeps a cushion (120 ms) and steps once >= 250 ms behind.
            Check(aligner.ComputeIdlePad(5200.0) == 0, "idle pad waits for min step");
            long idlePad = aligner.ComputeIdlePad(6000.0); // target 5880 ms -> 860 ms pad
            Check(idlePad == 860L * 16L, "idle pad advances smoothly during silence");
            aligner.RecordWritten(idlePad);

            // Final pad aligns to end time.
            long finalPad = aligner.ComputeFinalPad(6500.0);
            Check(finalPad == 620L * 16L, "final pad reaches exact meeting stop time");

            // QPC resolution: valid QPC used, bad/timestamp-error falls back to wall clock.
            long anchorHns = 1000000000L; // 100 s
            double qpcStart = TrackTimelineAligner.ResolvePacketStartMs((ulong)(anchorHns + 25000000L), false, anchorHns, 2520.0, 20.0);
            Check(Math.Abs(qpcStart - 2500.0) < 0.01, "valid QPC timestamp resolves accurately");
            double fallbackErr = TrackTimelineAligner.ResolvePacketStartMs((ulong)(anchorHns + 25000000L), true, anchorHns, 2550.0, 20.0);
            Check(Math.Abs(fallbackErr - 2530.0) < 0.01, "timestamp error falls back to wall clock");
            double fallbackEpoch = TrackTimelineAligner.ResolvePacketStartMs(999999999999UL, false, anchorHns, 2550.0, 20.0);
            Check(Math.Abs(fallbackEpoch - 2530.0) < 0.01, "wildly divergent QPC epoch falls back to wall clock");

            // Bluetooth Hands-Free detection.
            Check(AudioEndpointInfo.DetectBluetoothHandsFree("Headset (AirPods Hands-Free AG Audio)"), "detects Hands-Free AG Audio");
            Check(AudioEndpointInfo.DetectBluetoothHandsFree("WH-1000XM5 HandsFree"), "detects HandsFree");
            Check(AudioEndpointInfo.DetectBluetoothHandsFree("Jabra (HFP)"), "detects HFP");
            Check(!AudioEndpointInfo.DetectBluetoothHandsFree("Headphones (CMF Headphone Pro)"), "normal headphones not flagged as HFP");
            Check(!AudioEndpointInfo.DetectBluetoothHandsFree("Microphone (USB Audio Device)"), "USB mic not flagged as HFP");
        }

        private sealed class FakeStreamBackend : IAudioStreamBackend
        {
            private readonly AudioFormat fmt = new AudioFormat(AudioSampleEncoding.Pcm, 16000, 1, 16, 16, 2, false);
            private readonly Queue<Func<WasapiPacketStatus>> actions = new Queue<Func<WasapiPacketStatus>>();
            private readonly string name;
            private readonly bool failOpen;
            public int OpenCalls;

            public FakeStreamBackend(string name, bool failOpen)
            {
                this.name = name;
                this.failOpen = failOpen;
            }

            public void QueuePacket(short value, int frames)
            {
                actions.Enqueue(delegate { return WasapiPacketStatus.Data; });
                packetPayloads.Enqueue(new KeyValuePair<short, int>(value, frames));
            }

            public void QueueInvalidate()
            {
                actions.Enqueue(delegate { return WasapiPacketStatus.DeviceInvalidated; });
            }

            private readonly Queue<KeyValuePair<short, int>> packetPayloads = new Queue<KeyValuePair<short, int>>();

            public int Open(bool loopback, AutoResetEvent callbackEvent, out AudioEndpointInfo info, out string error)
            {
                OpenCalls++;
                if (failOpen)
                {
                    info = null;
                    error = "Simulated open failure";
                    return WasapiNative.ErrorNotFound;
                }
                info = new AudioEndpointInfo();
                info.DeviceId = "fake-" + name;
                info.FriendlyName = name;
                info.Format = fmt;
                info.IsBluetoothHandsFree = AudioEndpointInfo.DetectBluetoothHandsFree(name);
                error = null;
                if (callbackEvent != null) callbackEvent.Set();
                return 0;
            }

            public int Start() { return 0; }

            public WasapiPacketStatus ReadNextPacket(
                ref byte[] buffer,
                out int byteCount,
                out int frameCount,
                out bool silent,
                out bool discontinuity,
                out ulong qpcPosition100Ns,
                out bool timestampError,
                out int hresult)
            {
                byteCount = 0; frameCount = 0; silent = false; discontinuity = false;
                qpcPosition100Ns = 0; timestampError = true; hresult = 0;
                if (actions.Count == 0) return WasapiPacketStatus.Empty;
                WasapiPacketStatus st = actions.Dequeue()();
                if (st == WasapiPacketStatus.DeviceInvalidated)
                {
                    hresult = WasapiNative.AudclntEDeviceInvalidated;
                    return st;
                }
                if (st == WasapiPacketStatus.Data && packetPayloads.Count > 0)
                {
                    KeyValuePair<short, int> payload = packetPayloads.Dequeue();
                    frameCount = payload.Value;
                    byteCount = frameCount * 2;
                    if (buffer == null || buffer.Length < byteCount) buffer = new byte[byteCount];
                    for (int i = 0, b = 0; i < frameCount; i++, b += 2)
                    {
                        buffer[b] = (byte)(payload.Key & 0xFF);
                        buffer[b + 1] = (byte)((payload.Key >> 8) & 0xFF);
                    }
                    return WasapiPacketStatus.Data;
                }
                return WasapiPacketStatus.Empty;
            }

            public void Stop() { }
            public void Close() { }
        }

        private static void CheckStreamInvalidationAndIndependentTracks()
        {
            double fakeMs = 0.0;
            int micAttempts = 0;
            int gaps = 0;
            long micWritten = 0;
            long sysWritten = 0;
            ManualResetEvent reconnected = new ManualResetEvent(false);

            Func<IAudioStreamBackend> micFactory = delegate
            {
                micAttempts++;
                FakeStreamBackend b = new FakeStreamBackend("Headset (Test Hands-Free)", false);
                if (micAttempts == 1)
                {
                    b.QueuePacket(5000, 320);
                    b.QueueInvalidate();
                }
                else
                {
                    b.QueuePacket(5000, 320);
                }
                return b;
            };

            // System track always fails open -> must zero-fill and never crash or stop mic track.
            Func<IAudioStreamBackend> failingSysFactory = delegate
            {
                return new FakeStreamBackend("Missing Output", true);
            };

            bool btSeen = false;
            using (MeetingAudioStream mic = new MeetingAudioStream(false, "You", micFactory, delegate { fakeMs += 40.0; return fakeMs; }, 0, delegate(short[] s, int o, int c) { Interlocked.Add(ref micWritten, c); }))
            using (MeetingAudioStream sys = new MeetingAudioStream(true, "Them", failingSysFactory, delegate { return 500.0; }, 0, delegate(short[] s, int o, int c) { Interlocked.Add(ref sysWritten, c); }))
            {
                mic.DeviceOpened += delegate(AudioEndpointInfo info)
                {
                    if (info.IsBluetoothHandsFree) btSeen = true;
                    if (micAttempts >= 2) reconnected.Set();
                };
                mic.GapRecorded += delegate(long s, long e, string r) { Interlocked.Increment(ref gaps); };
                mic.Start();
                sys.Start();
                Check(reconnected.WaitOne(4000), "mic stream reopens after AUDCLNT_E_DEVICE_INVALIDATED");
                Thread.Sleep(150);
                mic.Stop(3000);
                sys.Stop(3000);
            }
            reconnected.Close();
            Check(micAttempts >= 2, "mic attempted reconnect (" + micAttempts + ")");
            Check(gaps >= 1, "gap marker logged after device invalidation (" + gaps + ")");
            Check(btSeen, "Bluetooth Hands-Free endpoint detected on open");
            Check(micWritten > 0, "mic produced samples despite failing system track");
            Check(sysWritten > 0, "failing system track still zero-filled timeline");
        }

        private static void CheckWavHeaderRewriteAndRepair()
        {
            string dir = NewTempDir("wav");
            try
            {
                string wavPath = Path.Combine(dir, "mic.wav");
                short[] tone = MakeTone(16000, 440.0, 0.5);
                using (CrashSafeWavWriter writer = new CrashSafeWavWriter(wavPath, 50))
                {
                    writer.Write(tone, 0, 8000);
                    Thread.Sleep(70);
                    writer.Write(tone, 8000, 8000);
                    Check(writer.HeaderRewriteCount >= 1, "periodic header rewrite triggered");
                    writer.FlushData();

                    // Read back samples while writer is still open (no audio duplication).
                    float[] readBack = CrashSafeWavWriter.ReadSamplesAsFloat(wavPath, 4000, 1000);
                    Check(readBack.Length == 1000, "read back 1000 samples while writer open");
                    Check(Math.Abs(readBack[0] - tone[4000] / 32768f) < 1e-4f, "read-back sample matches written PCM");
                }

                // Verify header sizes after close.
                byte[] bytes = File.ReadAllBytes(wavPath);
                Check(bytes.Length == 44 + 16000 * 2, "WAV total length exact");
                uint riffSize = BitConverter.ToUInt32(bytes, 4);
                uint dataSize = BitConverter.ToUInt32(bytes, 40);
                Check(dataSize == 32000u && riffSize == 32036u, "WAV header sizes match written data");

                // Simulate crash: zero out header sizes AND append an odd trailing byte.
                using (FileStream fs = new FileStream(wavPath, FileMode.Open, FileAccess.ReadWrite))
                {
                    byte[] zeroHeader = CrashSafeWavWriter.BuildHeader(0);
                    fs.Position = 0;
                    fs.Write(zeroHeader, 0, 44);
                    fs.Position = fs.Length;
                    fs.WriteByte(0xAB); // truncated odd byte
                }
                long repairedSamples = CrashSafeWavWriter.RepairHeader(wavPath);
                Check(repairedSamples == 16000, "repaired sample count exact after odd-byte truncation (" + repairedSamples + ")");
                byte[] repaired = File.ReadAllBytes(wavPath);
                Check(repaired.Length == 44 + 32000, "odd trailing byte trimmed");
                Check(BitConverter.ToUInt32(repaired, 40) == 32000u && BitConverter.ToUInt32(repaired, 4) == 32036u, "repaired header sizes exact");
            }
            finally { DeleteDirSafe(dir); }
        }

        private static void CheckPromotedWavWriterAndBackup()
        {
            string dir = NewTempDir("promoted");
            try
            {
                string wavPath = Path.Combine(dir, "shim.wav");
                short[] tone = MakeTone(16000, 440.0, 0.4);
                using (Murmur.App.Meetings.CrashSafeWavWriter shim = new Murmur.App.Meetings.CrashSafeWavWriter(wavPath))
                {
                    shim.Write(tone, 0, tone.Length);
                    Check(shim.SamplesWritten == tone.Length, "Meetings CrashSafeWavWriter shim forwards writes");
                    Check(Murmur.App.Meetings.CrashSafeWavWriter.SampleRate == Murmur.App.Audio.CrashSafeWavWriter.SampleRate, "shim constants match Audio");
                }
                float[] readBack = Murmur.App.Audio.CrashSafeWavWriter.ReadSamplesAsFloat(wavPath, 1000, 200);
                Check(readBack.Length == 200 && Math.Abs(readBack[0] - tone[1000] / 32768f) < 1e-4f, "Audio writer reads shim output");

                string exclusive = Path.Combine(dir, "exclusive.wav");
                long sealedSamples;
                string sealError;
                using (CrashSafeWavWriter aw = new CrashSafeWavWriter(exclusive, 5000, 15000, true))
                {
                    aw.Write(tone, 0, 500);
                    Check(aw.TrySeal(out sealedSamples, out sealError) && sealedSamples == 500 && sealError == null, "promoted writer TrySeal reports exact samples");
                }
                bool refused = false;
                try
                {
                    using (CrashSafeWavWriter again = new CrashSafeWavWriter(exclusive, 5000, 15000, true)) { }
                }
                catch (IOException) { refused = true; }
                Check(refused, "promoted writer refuses exclusive overwrite");

                string meetingRoot = Path.Combine(dir, "meetings");
                string folder = Path.Combine(meetingRoot, "2026-12-18 1200");
                Directory.CreateDirectory(folder);
                string micWav = Path.Combine(folder, MeetingPaths.MicWavName);
                using (CrashSafeWavWriter mw = new CrashSafeWavWriter(micWav))
                {
                    mw.Write(tone, 0, 8000);
                }
                using (FileStream fs = new FileStream(micWav, FileMode.Open, FileAccess.ReadWrite))
                {
                    byte[] stale = CrashSafeWavWriter.BuildHeader(0);
                    fs.Position = 0;
                    fs.Write(stale, 0, 44);
                    fs.Position = fs.Length;
                    fs.WriteByte(0xEE);
                }
                long repaired;
                string error;
                Check(Murmur.App.Audio.CrashSafeWavWriter.RepairHeaderValidated(micWav, meetingRoot, out repaired, out error), "validated repair accepts owned meeting WAV, error=" + error);
                Check(repaired == 8000, "validated repair counts meeting samples exact");
                string outsideWav = Path.Combine(dir, "outside.wav");
                File.Copy(micWav, outsideWav, true);
                Check(!Murmur.App.Audio.CrashSafeWavWriter.RepairHeaderValidated(outsideWav, meetingRoot, out repaired, out error), "validated repair rejects WAV outside root");

                string backupRoot = Path.Combine(dir, "backups");
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                recorder.BeginTake(7, backupRoot);
                recorder.EnqueueSamples(7, tone, 0, 400);
                TakeBackupRecord rec = recorder.EndTakeAndSeal(7, 5000);
                Check(rec != null && rec.Complete && rec.State == TakeBackupState.Sealed && rec.SampleCount == 400, "TakeBackupRecorder seals complete backup");
                Check(recorder.MarkOutcome(rec.Id, TakeBackupState.Completed, false), "TakeBackupRecorder MarkOutcome Completed");
                List<TakeBackupRecord> listed = recorder.ListBackups(backupRoot);
                Check(listed.Count == 1 && listed[0].State == TakeBackupState.Completed && listed[0].SampleCount == 400, "TakeBackupRecorder lists completed backup");
                Check(recorder.MarkOutcome(rec.Id, TakeBackupState.Completed, true), "TakeBackupRecorder permanent delete");
                Check(!File.Exists(rec.WavPath) && !File.Exists(rec.MetaPath), "backup permanently deleted");
            }
            finally { DeleteDirSafe(dir); }
        }

        private static void CheckManifestRoundTrip()
        {
            string dir = NewTempDir("manifest");
            try
            {
                string path = Path.Combine(dir, "manifest.json");
                MeetingManifest m = new MeetingManifest();
                m.Id = "abc123";
                m.Title = "Weekly Sync \"Q4\"";
                m.StartUtc = new DateTime(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);
                m.EndUtc = new DateTime(2026, 12, 10, 14, 30, 5, DateTimeKind.Utc);
                m.DurationMs = 1805000;
                m.Status = MeetingManifest.StatusFinished;
                m.MicDevice = "USB Mic";
                m.SystemDevice = "Headphones";
                m.Model = "cohere-transcribe-2.0-Q8_0";
                m.RetentionDays = 14;
                m.AudioDeleted = true;
                MeetingGap gap = new MeetingGap();
                gap.Track = "You"; gap.StartMs = 12000; gap.EndMs = 14500; gap.Reason = "Device changed";
                m.Gaps.Add(gap);
                m.Save(path);

                MeetingManifest loaded = MeetingManifest.Load(path);
                Check(loaded != null, "manifest loaded");
                Check(loaded.Version == 1 && loaded.Id == "abc123", "version and id round-trip");
                Check(loaded.Title == "Weekly Sync \"Q4\"", "escaped title round-trips");
                Check(loaded.StartUtc == m.StartUtc && loaded.EndUtc == m.EndUtc, "UTC timestamps round-trip");
                Check(loaded.DurationMs == 1805000 && loaded.Status == MeetingManifest.StatusFinished, "duration and status round-trip");
                Check(loaded.MicDevice == "USB Mic" && loaded.SystemDevice == "Headphones", "devices round-trip");
                Check(loaded.Model == "cohere-transcribe-2.0-Q8_0" && loaded.RetentionDays == 14 && loaded.AudioDeleted, "model/retention/audio_deleted round-trip");
                Check(loaded.Gaps.Count == 1 && loaded.Gaps[0].StartMs == 12000 && loaded.Gaps[0].EndMs == 14500 && loaded.Gaps[0].Reason == "Device changed", "gaps round-trip");

                // Folder allocation collision handling and catalog listing order.
                DateTime t = new DateTime(2026, 12, 10, 14, 5, 0, DateTimeKind.Local);
                string f1 = MeetingPaths.AllocateMeetingFolder(dir, t);
                string f2 = MeetingPaths.AllocateMeetingFolder(dir, t);
                Check(Path.GetFileName(f1) == "2026-12-10 1405", "first folder named yyyy-MM-dd HHmm");
                Check(Path.GetFileName(f2) == "2026-12-10 1405 (2)", "same-minute collision gets (2) suffix");
                m.StartUtc = new DateTime(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);
                m.Save(Path.Combine(f1, MeetingPaths.ManifestName));
                MeetingManifest m2 = new MeetingManifest { Id = "newer", StartUtc = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc), Status = MeetingManifest.StatusFinished };
                m2.Save(Path.Combine(f2, MeetingPaths.ManifestName));
                List<MeetingSummary> listed = MeetingCatalog.ListMeetings(dir);
                Check(listed.Count == 2 && listed[0].Manifest.Id == "newer" && listed[1].Manifest.Id == "abc123", "catalog lists meetings newest first");
            }
            finally { DeleteDirSafe(dir); }
        }

        private static void CheckChunkerBoundaries()
        {
            short[] silence1s = new short[16000];
            short[] speech1s = MakeTone(16000, 300.0, 0.2);

            // 1) Silence skipped, then 7 s of speech. A short pause stays inside the piece, a long one ends it.
            MeetingChunker chunker = new MeetingChunker("You");
            Check(chunker.Feed(silence1s, 0, silence1s.Length) == null, "leading silence emits nothing");
            Check(chunker.Feed(silence1s, 0, silence1s.Length) == null, "more silence emits nothing");
            List<MeetingChunkSpec> emitted = new List<MeetingChunkSpec>();
            for (int i = 0; i < 7; i++)
            {
                List<MeetingChunkSpec> res = chunker.Feed(speech1s, 0, speech1s.Length);
                if (res != null) emitted.AddRange(res);
            }
            Check(emitted.Count == 0, "continuous 7s speech hasn't cut yet");
            for (int i = 0; i < 5; i++)
                Check(chunker.Feed(silence1s, 0, silence1s.Length) == null, "a pause of " + (i + 1) + " s does not cut");
            List<MeetingChunkSpec> afterPause = chunker.Feed(silence1s, 0, silence1s.Length);
            Check(afterPause != null && afterPause.Count == 1, "a 6 s pause cuts");
            double chunkSec = (afterPause[0].CoreEndSample - afterPause[0].CoreStartSample) / 16000.0;
            Check(chunkSec >= 6.5 && chunkSec <= 8.5, "natural chunk duration in range (" + chunkSec + "s)");
            Check(afterPause[0].ReadStartSample <= afterPause[0].CoreStartSample, "read window includes lead padding");

            // 2) Continuous 31 s speech with a brief quiet dip at 27.5 s -> hard cap cuts near 27.5 s!
            MeetingChunker capChunker = new MeetingChunker("Them");
            List<MeetingChunkSpec> capChunks = new List<MeetingChunkSpec>();
            short[] lowDip = MakeTone(1600, 300.0, 0.01); // 100 ms quieter but still speech
            for (int sec = 0; sec < 31; sec++)
            {
                if (sec == 27)
                {
                    // Put a low-energy window at 27.5 s inside the last 5 s before the 30 s cap.
                    List<MeetingChunkSpec> r1 = capChunker.Feed(speech1s, 0, 8000);
                    if (r1 != null) capChunks.AddRange(r1);
                    List<MeetingChunkSpec> r2 = capChunker.Feed(lowDip, 0, 1600);
                    if (r2 != null) capChunks.AddRange(r2);
                    List<MeetingChunkSpec> r3 = capChunker.Feed(speech1s, 9600, 6400);
                    if (r3 != null) capChunks.AddRange(r3);
                }
                else
                {
                    List<MeetingChunkSpec> r = capChunker.Feed(speech1s, 0, speech1s.Length);
                    if (r != null) capChunks.AddRange(r);
                }
            }
            Check(capChunks.Count == 1, "30s hard cap emits chunk");
            double capEndSec = capChunks[0].CoreEndSample / 16000.0;
            Check(capEndSec >= 27.4 && capEndSec <= 27.8, "hard cap cut at lowest-energy point at 27.5s (got " + capEndSec + "s)");
            MeetingChunkSpec flushed = capChunker.Flush();
            Check(flushed != null && flushed.ContiguousWithPrevious, "flush emits remaining tail marked contiguous");

            // 3) At the cap the longest pause of the last 15 s wins over a shorter, later one.
            MeetingChunker pauses = new MeetingChunker("You");
            List<MeetingChunkSpec> cut = new List<MeetingChunkSpec>();
            for (int tenth = 0; tenth < 310; tenth++)
            {
                bool quiet = (tenth >= 200 && tenth < 210) || (tenth >= 280 && tenth < 284);
                List<MeetingChunkSpec> r = pauses.Feed(quiet ? silence1s : speech1s, 0, 1600);
                if (r != null) cut.AddRange(r);
            }
            Check(cut.Count == 1 && cut[0].CoreEndSample == 205 * 1600, "cut in the middle of the longest pause (" + (cut.Count == 0 ? -1 : cut[0].CoreEndSample / 1600) + ")");

            // 4) Quiet speech is heard over a quiet room, a steady fan just as loud is not.
            MeetingChunker far = new MeetingChunker("You"), fan = new MeetingChunker("You");
            List<MeetingChunkSpec> heard = new List<MeetingChunkSpec>();
            short[] room = MakeTone(16000, 300.0, 0.0003), quietTone = MakeTone(16000, 300.0, 0.0012);
            for (int i = 0; i < 20; i++)
            {
                heard.AddRange(far.Feed(i < 10 || i > 12 ? room : quietTone, 0, 16000) ?? new List<MeetingChunkSpec>());
                Check(fan.Feed(quietTone, 0, 16000) == null, "a steady fan is not speech");
            }
            Check(heard.Count == 1 && heard[0].CoreStartSample <= 160000 && heard[0].CoreEndSample >= 208000, "quiet speech is transcribed whole");
            Check(fan.Flush() == null, "a steady fan leaves nothing to transcribe");
        }

        private static void CheckTranscriptLines()
        {
            // "One two. Three four? five six" at one word a second, with a 2 s gap before "five".
            var piece = new TranscriptSegment("Them", 10000, 24000, "One, two. Three four? \u201cfive 6\u201d");
            long[] starts = { 300, 1300, 2300, 7000, 10000, 11000 };
            string[] heard = { "One", "two.", "Three", "four?", "five", "six" };
            TranscriptWord[] words = heard.Select((w, i) => new TranscriptWord { Text = w, StartMs = starts[i], EndMs = starts[i] + 600 }).ToArray();
            List<TranscriptSegment> lines = TranscriptLines.Split(piece, words, 10000, true);
            Check(String.Join("|", lines.Select(l => l.Text)) == "One, two. Three|four?|\u201cfive 6\u201d",
                "new lines at pauses and after sentences (" + String.Join("|", lines.Select(l => l.Text)) + ")");
            Check(lines[0].StartMs == 10000 && lines[0].EndMs == 12900 && lines[1].StartMs == 17000 && lines[2].StartMs == 20000 && lines[2].EndMs == 24000,
                "each line has its own times");
            Check(lines[1].Words.Length == 1 && lines[1].Words[0].TextOffset == 0 && lines[1].Words[0].StartMs == 17000, "word times move with their line");

            // A sentence end starts a new line only once the line is long enough.
            for (int i = 0; i < 6; i++) starts[i] = 300 + i * 1000;
            for (int i = 0; i < 6; i++) words[i] = new TranscriptWord { Text = heard[i], StartMs = starts[i], EndMs = starts[i] + 900 };
            Check(TranscriptLines.Split(piece, words, 10000, false).Count == 1, "short sentences stay together");
            for (int i = 0; i < 6; i++) words[i] = new TranscriptWord { Text = heard[i], StartMs = i * 1900, EndMs = i * 1900 + 1800 };
            lines = TranscriptLines.Split(piece, words, 10000, false);
            Check(lines.Count == 2 && lines[0].Text == "One, two. Three four?" && lines[0].Words == null, "a long line ends with its sentence");
            Check(TranscriptLines.Split(piece, null, 10000, true).Single().Text == piece.Text, "without word times the piece is one line");
        }

        // Feeds silence, 2 s of speech, then silence from a resume offset and returns the
        // single chunk that produces.
        private static MeetingChunkSpec ResumeChunk(long offset, int quietFrames)
        {
            MeetingChunker chunker = new MeetingChunker("You", MeetingChunker.DefaultSpeechRms, offset);
            int quietSamples = quietFrames * MeetingChunker.FrameSamples;
            chunker.Feed(new short[quietSamples], 0, quietSamples);
            chunker.Feed(MakeTone(32000, 300.0, 0.2), 0, 32000);
            List<MeetingChunkSpec> chunks = chunker.Feed(new short[96000], 0, 96000);
            Check(chunks != null && chunks.Count == 1, "resumed chunker emits one chunk");
            return chunks[0];
        }

        private static void CheckChunkerResumeSeam()
        {
            const int frame = MeetingChunker.FrameSamples;
            // Transcripts store milliseconds, so a resume offset need not sit on a frame boundary.
            long[] offsets = new long[] { 100L * frame, 100L * frame + 1, 100L * frame + 700, 100L * frame + frame - 1, 500L };
            for (int i = 0; i < offsets.Length; i++)
            {
                long offset = offsets[i];
                // Speech at or just after the seam: the lead-in stops at the seam, never before it.
                for (int quiet = 0; quiet <= MeetingChunker.PaddingFrames; quiet++)
                {
                    MeetingChunkSpec near = ResumeChunk(offset, quiet);
                    Check(near.CoreStartSample == offset, "lead-in clamps to the seam (offset " + offset + ", quiet " + quiet + ", got " + near.CoreStartSample + ")");
                    Check(near.ContiguousWithPrevious, "chunk at the seam is contiguous so overlapping words are trimmed");
                    Check(near.CoreEndSample >= offset + quiet * frame + 32000, "clamped chunk still covers all the speech");
                }
                // Speech well after the seam keeps its full lead-in and is a separate utterance.
                MeetingChunkSpec far = ResumeChunk(offset, 10);
                Check(far.CoreStartSample == offset + (10 - MeetingChunker.PaddingFrames) * frame, "speech after a gap keeps its lead-in (offset " + offset + ")");
                Check(!far.ContiguousWithPrevious, "speech after a gap is not contiguous");
                Check(far.ReadStartSample >= offset, "speech after a gap reads nothing from before the seam");
            }

            MeetingChunkSpec fresh = ResumeChunk(0, 0);
            Check(fresh.CoreStartSample == 0 && !fresh.ContiguousWithPrevious, "a fresh track has no previous chunk");

            // The tail flush agrees with the same seam.
            long seam = 100L * frame + 700;
            MeetingChunker tail = new MeetingChunker("You", MeetingChunker.DefaultSpeechRms, seam);
            tail.Feed(MakeTone(16900, 300.0, 0.2), 0, 16900);
            MeetingChunkSpec flushed = tail.Flush();
            Check(flushed != null && flushed.CoreStartSample == seam && flushed.CoreEndSample == seam + 16900 && flushed.ContiguousWithPrevious, "flushed resume chunk spans exactly the new audio");
        }

        // MeetingWiring (not compiled into this group) runs this helper with its own error list.
        private static void CheckTransientRetry()
        {
            Func<string, bool> transient = delegate(string r) { return r == "transient"; };
            int calls = 0;
            Check(MeetingRetry.Once<string>(delegate { calls++; return calls == 1 ? "transient" : "ok"; }, transient) == "ok" && calls == 2, "a transient failure is retried in place");
            calls = 0;
            Check(MeetingRetry.Once<string>(delegate { calls++; return "transient"; }, transient) == "transient" && calls == 2, "a lasting failure is retried only once");
            calls = 0;
            Check(MeetingRetry.Once<string>(delegate { calls++; return "fatal"; }, transient) == "fatal" && calls == 1, "a permanent failure is not retried");
            calls = 0;
            Check(MeetingRetry.Once<string>(delegate { calls++; return "ok"; }, transient) == "ok" && calls == 1, "a success is not repeated");
        }

        private static void CheckJsonlAndExportRendering()
        {
            string dir = NewTempDir("export");
            try
            {
                string jsonl = Path.Combine(dir, MeetingPaths.TranscriptJsonlName);
                MeetingTranscriptStore.AppendSegment(jsonl, new TranscriptSegment("You", 83000, 86500, "Check <tag> & *bold* --> ok\nline2"));
                MeetingTranscriptStore.AppendSegment(jsonl, new TranscriptSegment("Them", 1250, 4100, "Welcome everyone."));
                // Append a simulated truncated line from a crash.
                File.AppendAllText(jsonl, "{\"track\":\"You\",\"start_ms\":90000,\"text\":\"trun", new UTF8Encoding(false));

                List<TranscriptSegment> read = MeetingTranscriptStore.ReadSegments(jsonl);
                Check(read.Count == 2, "JSONL reader recovers valid lines and ignores truncated tail");

                MeetingManifest manifest = new MeetingManifest();
                manifest.Title = "Design Review";
                manifest.StartUtc = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
                manifest.DurationMs = 90000;
                manifest.Status = MeetingManifest.StatusFinished;
                manifest.Model = "cohere-transcribe-2.0-Q8_0";

                MeetingExporter.WriteAll(dir, manifest, read, false);
                string md = File.ReadAllText(Path.Combine(dir, MeetingPaths.MarkdownName), Encoding.UTF8);
                string srt = File.ReadAllText(Path.Combine(dir, MeetingPaths.SrtName), Encoding.UTF8);
                string vtt = File.ReadAllText(Path.Combine(dir, MeetingPaths.VttName), Encoding.UTF8);

                // Chronological sort: Them at 00:00:01 comes before You at 00:01:23.
                int themPos = md.IndexOf("**Them** \u00B7 00:00:01 \u2014 Welcome everyone.", StringComparison.Ordinal);
                int youPos = md.IndexOf("**You** \u00B7 00:01:23 \u2014 ", StringComparison.Ordinal);
                Check(themPos >= 0 && youPos > themPos, "Markdown sorted with exact speaker/time/dash format");
                Check(md.Contains("\\<tag\\>") && md.Contains("\\*bold\\*") && !md.Contains("ok\nline2"), "Markdown escapes special chars and collapses newlines");

                Check(srt.Contains("1\r\n00:00:01,250 --> 00:00:04,100\r\nThem: Welcome everyone.") || srt.Contains("1\n00:00:01,250 --> 00:00:04,100\nThem: Welcome everyone."), "SRT cue 1 format with comma millis");
                Check(srt.Contains("00:01:23,000 --> 00:01:26,500") && srt.Contains("You: Check &lt;tag&gt; & *bold* --&gt; ok line2"), "SRT escapes arrow and angle brackets");

                Check(vtt.StartsWith("WEBVTT", StringComparison.Ordinal), "VTT starts with WEBVTT header");
                Check(vtt.Contains("00:00:01.250 --> 00:00:04.100") && vtt.Contains("<v Them>Welcome everyone."), "VTT dot millis and voice tag");
                Check(vtt.Contains("00:01:23.000 --> 00:01:26.500") && vtt.Contains("<v You>Check &lt;tag&gt; &amp; *bold* --&gt; ok line2"), "VTT escapes &, <, >");

                // Overlap trimming helper.
                Check(MeetingExporter.TrimOverlapPrefix("we should ship tomorrow", "ship tomorrow morning") == "morning", "overlap prefix trims repeated words");
                Check(MeetingExporter.TrimOverlapPrefix("hello world", "different sentence") == "different sentence", "non-overlapping prefix preserved");
            }
            finally { DeleteDirSafe(dir); }
        }

        private static void CheckEchoDeduplication()
        {
            List<TranscriptSegment> segs = new List<TranscriptSegment>();
            // Them speaks at 10..15 s
            segs.Add(new TranscriptSegment("Them", 10000, 15000, "We should ship the new release tomorrow morning."));
            // Positive 1: Exact speaker bleed on You within +/-2 s (10.3..15.2 s) -> DROP
            segs.Add(new TranscriptSegment("You", 10300, 15200, "We should ship the new release tomorrow morning"));
            // Positive 2: >= 80% ordered containment (4/5 = 80%) within +/-2 s -> DROP
            segs.Add(new TranscriptSegment("You", 14500, 16800, "um ship the new release"));
            // Negative 1: 1-word backchannel during Them -> KEEP
            segs.Add(new TranscriptSegment("You", 12000, 12500, "Yeah."));
            // Negative 2: 2-word backchannel -> KEEP
            segs.Add(new TranscriptSegment("You", 13000, 13600, "Sounds good."));
            // Negative 3: Distinct speech at same time (< 80% overlap) -> KEEP
            segs.Add(new TranscriptSegment("You", 11000, 14000, "Actually let us wait until Friday afternoon."));
            // Negative 4: Same words, but outside +/-2 s window (25..30 s) -> KEEP
            segs.Add(new TranscriptSegment("You", 25000, 30000, "We should ship the new release tomorrow morning."));
            // Positive 3: Bleed spanning two consecutive Them chunks -> DROP
            segs.Add(new TranscriptSegment("Them", 40000, 43000, "First we test the database"));
            segs.Add(new TranscriptSegment("Them", 43000, 46000, "and then deploy to production"));
            segs.Add(new TranscriptSegment("You", 42000, 45500, "test the database and then deploy to production"));

            List<TranscriptSegment> filtered = EchoDeduplicator.Filter(segs, true);
            Check(filtered.Count == 7, "echo dedup dropped exactly the 3 speaker-bleed segments (kept " + filtered.Count + ")");
            bool keptBackchannel1 = false, keptBackchannel2 = false, keptDistinct = false, keptLater = false;
            for (int i = 0; i < filtered.Count; i++)
            {
                if (filtered[i].Text == "Yeah.") keptBackchannel1 = true;
                if (filtered[i].Text == "Sounds good.") keptBackchannel2 = true;
                if (filtered[i].Text.StartsWith("Actually", StringComparison.Ordinal)) keptDistinct = true;
                if (filtered[i].Track == "You" && filtered[i].StartMs == 25000) keptLater = true;
            }
            Check(keptBackchannel1 && keptBackchannel2, "1-word and 2-word backchannels kept");
            Check(keptDistinct, "distinct overlapping You speech kept");
            Check(keptLater, "identical phrase outside +/-2s window kept");

            List<TranscriptSegment> disabled = EchoDeduplicator.Filter(segs, false);
            Check(disabled.Count == segs.Count, "echo dedup disabled keeps all segments");
        }

        private sealed class FakeTranscriber : IMeetingTranscriber
        {
            public int DelayMs;
            public int CallCount;
            public int MaxConcurrent;
            private int inFlight;
            private int counter;

            public bool IsReady(out string reason) { reason = null; return true; }
            public void Prewarm() { }

            public MeetingTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary)
            {
                int cur = Interlocked.Increment(ref inFlight);
                if (cur > MaxConcurrent) MaxConcurrent = cur;
                try
                {
                    if (DelayMs > 0) Thread.Sleep(DelayMs);
                    int n = Interlocked.Increment(ref counter);
                    Interlocked.Increment(ref CallCount);
                    MeetingTranscribeOutcome o = new MeetingTranscribeOutcome();
                    o.Ok = true;
                    o.ModelId = "fake-local-model";
                    o.Text = "segment number " + n;
                    return o;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }
        }

        private static void CheckRecoveryFlowWithTruncatedWav()
        {
            string root = NewTempDir("recovery");
            try
            {
                string folder = Path.Combine(root, "2026-12-10 1000");
                Directory.CreateDirectory(folder);
                MeetingManifest m = new MeetingManifest();
                m.Id = "crash1";
                m.Title = "Interrupted Call";
                m.StartUtc = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
                m.Status = MeetingManifest.StatusRecording;
                m.Save(Path.Combine(folder, MeetingPaths.ManifestName));

                // Write a mic WAV with 6 s of tone, then corrupt its header to 0 bytes (simulating crash).
                string micPath = Path.Combine(folder, MeetingPaths.MicWavName);
                short[] tone = MakeTone(16000 * 6, 350.0, 0.25);
                using (CrashSafeWavWriter w = new CrashSafeWavWriter(micPath, 60000))
                {
                    w.Write(tone, 0, tone.Length);
                }
                using (FileStream fs = new FileStream(micPath, FileMode.Open, FileAccess.ReadWrite))
                {
                    byte[] stale = CrashSafeWavWriter.BuildHeader(0);
                    fs.Position = 0;
                    fs.Write(stale, 0, 44);
                }
                // First 2 s were already transcribed before crash.
                MeetingTranscriptStore.AppendSegment(
                    Path.Combine(folder, MeetingPaths.TranscriptJsonlName),
                    new TranscriptSegment("You", 0, 2000, "Earlier spoken words."));

                List<string> found = MeetingRecovery.ScanInterrupted(root);
                Check(found.Count == 1 && found[0] == folder, "scanner finds interrupted status=recording folder");

                FakeTranscriber fake = new FakeTranscriber();
                MeetingManifest recovered = MeetingRecovery.RecoverMeeting(folder, fake, null, null, true, null);
                Check(recovered != null && recovered.Status == MeetingManifest.StatusInterrupted, "manifest marked interrupted");
                Check(recovered.DurationMs == 6000, "duration recovered from WAV file length");
                Check(fake.CallCount >= 1, "untranscribed tail was transcribed (" + fake.CallCount + ")");
                byte[] repairedHeader = File.ReadAllBytes(micPath);
                Check(BitConverter.ToUInt32(repairedHeader, 40) == (uint)(tone.Length * 2), "truncated WAV header repaired");
                Check(File.Exists(Path.Combine(folder, MeetingPaths.MarkdownName)), "meeting.md rendered on recovery");
                Check(File.Exists(Path.Combine(folder, MeetingPaths.SrtName)), "transcript.srt rendered on recovery");
                Check(File.Exists(Path.Combine(folder, MeetingPaths.VttName)), "transcript.vtt rendered on recovery");
                string md = File.ReadAllText(Path.Combine(folder, MeetingPaths.MarkdownName), Encoding.UTF8);
                Check(md.Contains("Earlier spoken words.") && md.Contains("segment number 1"), "recovered markdown contains both pre-crash and recovered tail segments");
                Check(MeetingRecovery.ScanInterrupted(root).Count == 0, "recovered meeting no longer flagged as recording");
            }
            finally { DeleteDirSafe(root); }
        }

        private static void CheckRetentionSelectionAndApply()
        {
            string root = NewTempDir("retention");
            try
            {
                DateTime now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
                // 1) Old finished meeting (10 days old) -> WAVs deleted, transcripts kept.
                string oldDir = CreateFakeMeeting(root, "2026-12-10 0900", now.AddDays(-10), MeetingManifest.StatusFinished);
                // 2) Recent finished meeting (3 days old) -> untouched.
                string recentDir = CreateFakeMeeting(root, "2026-12-17 0900", now.AddDays(-3), MeetingManifest.StatusFinished);
                // 3) Old but still status=recording -> NEVER deleted.
                string activeDir = CreateFakeMeeting(root, "2026-12-01 0900", now.AddDays(-19), MeetingManifest.StatusRecording);

                // retentionDays = 0 -> keep forever.
                Check(MeetingRetention.FindExpiredAudio(root, 0, now).Count == 0, "retentionDays=0 keeps all audio forever");

                List<ExpiredMeetingAudio> expired = MeetingRetention.FindExpiredAudio(root, 7, now);
                Check(expired.Count == 1 && expired[0].FolderPath == oldDir && expired[0].AudioFiles.Count == 2, "only old finished WAVs selected");

                List<string> deleted = new List<string>();
                int count = MeetingRetention.Apply(root, 7, now, delegate(string file)
                {
                    deleted.Add(file);
                    File.Delete(file);
                    return true;
                }, null);
                Check(count == 2 && deleted.Count == 2, "deleted mic.wav and system.wav of expired meeting");
                Check(!File.Exists(Path.Combine(oldDir, MeetingPaths.MicWavName)) && !File.Exists(Path.Combine(oldDir, MeetingPaths.SystemWavName)), "expired WAVs removed");
                Check(File.Exists(Path.Combine(oldDir, MeetingPaths.MarkdownName)) && File.Exists(Path.Combine(oldDir, MeetingPaths.TranscriptJsonlName)), "transcripts kept forever");
                Check(MeetingManifest.Load(Path.Combine(oldDir, MeetingPaths.ManifestName)).AudioDeleted, "manifest marks audio_deleted=true");
                Check(File.Exists(Path.Combine(recentDir, MeetingPaths.MicWavName)), "recent WAV untouched");
                Check(File.Exists(Path.Combine(activeDir, MeetingPaths.MicWavName)), "recording meeting WAV untouched");
            }
            finally { DeleteDirSafe(root); }
        }

        private static string CreateFakeMeeting(string root, string name, DateTime endUtc, string status)
        {
            string dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            MeetingManifest m = new MeetingManifest();
            m.Id = name;
            m.StartUtc = endUtc.AddMinutes(-10);
            m.EndUtc = endUtc;
            m.Status = status;
            m.Save(Path.Combine(dir, MeetingPaths.ManifestName));
            File.WriteAllBytes(Path.Combine(dir, MeetingPaths.MicWavName), CrashSafeWavWriter.BuildHeader(0));
            File.WriteAllBytes(Path.Combine(dir, MeetingPaths.SystemWavName), CrashSafeWavWriter.BuildHeader(0));
            File.WriteAllText(Path.Combine(dir, MeetingPaths.TranscriptJsonlName), "{\"track\":\"You\",\"start_ms\":0,\"end_ms\":1000,\"text\":\"hello\"}\n");
            File.WriteAllText(Path.Combine(dir, MeetingPaths.MarkdownName), "# Test\n");
            return dir;
        }

        private static void CheckSettingsDefaultsAndMeetingTextRules()
        {
            string dir = NewTempDir("settings");
            try
            {
                AppSettings def = new AppSettings();
                Check(def.MeetingsDirectory == null, "MeetingsDirectory defaults to null (Documents\\Murmur Meetings)");
                Check(def.MeetingAudioRetentionDays == 7, "MeetingAudioRetentionDays defaults to 7");
                Check(def.MeetingEchoDedup, "MeetingEchoDedup defaults to true");
                Check(!def.MeetingConsentAcknowledged, "MeetingConsentAcknowledged defaults to false");
                Check(def.MeetingShortcut.ToString() == "Ctrl+Alt+M", "MeetingShortcut defaults to Ctrl+Alt+M");

                string ini = Path.Combine(dir, "settings.ini");
                def.MeetingsDirectory = @"D:\murmur-dev\meetings";
                def.MeetingAudioRetentionDays = 0;
                def.MeetingEchoDedup = false;
                def.MeetingConsentAcknowledged = true;
                def.Save(ini);

                AppSettings loaded = AppSettings.Load(ini);
                Check(loaded.MeetingsDirectory == @"D:\murmur-dev\meetings", "MeetingsDirectory round-trips");
                Check(loaded.MeetingAudioRetentionDays == 0, "retention 0 (keep forever) round-trips");
                Check(!loaded.MeetingEchoDedup, "MeetingEchoDedup=false round-trips");
                Check(loaded.MeetingConsentAcknowledged, "MeetingConsentAcknowledged=true round-trips");

                File.WriteAllText(ini, "MeetingsDirectory=relative\\path\r\nMeetingAudioRetentionDays=-5\r\n");
                AppSettings clamped = AppSettings.Load(ini);
                Check(clamped.MeetingsDirectory == null, "relative MeetingsDirectory rejected");
                Check(clamped.MeetingAudioRetentionDays == 0, "negative retention clamped to 0");

                // Faithful meeting text pipeline: replacements + vocabulary apply, snippets + self-corrections + fillers do NOT.
                TextRules userRules = new TextRules();
                userRules.RemoveFillers = true;
                userRules.FixSelfCorrections = true;
                userRules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur", Enabled = true });
                userRules.Vocabulary.Add(new VocabularyRule { Term = "WASAPI", SoundsLike = new string[] { "wasapi" }, Enabled = true });
                userRules.Snippets.Add(new SnippetRule { Trigger = "my signature", Text = "EXPANDED", Enabled = true });

                TextRules safe = new TextRules();
                safe.Verbatim = userRules.Verbatim;
                safe.RemoveFillers = false;
                safe.FixSelfCorrections = false;
                safe.FuzzyVocabulary = userRules.FuzzyVocabulary;
                safe.FormatTechnicalText = userRules.FormatTechnicalText;
                safe.Replacements = new List<ReplacementRule>(userRules.Replacements);
                safe.Vocabulary = new List<VocabularyRule>(userRules.Vocabulary);
                safe.Snippets = new List<SnippetRule>();
                TextPipeline meetingPipe = new TextPipeline(safe);

                Check(meetingPipe.Apply("my signature") == "my signature", "snippets disabled for meetings");
                string processed = meetingPipe.Apply("um we use murmur app with wasapi on Monday, sorry, Tuesday");
                Check(processed.Contains("Murmur") && processed.Contains("WASAPI"), "replacements and vocabulary applied in meetings");
                Check(processed.Contains("um") && processed.Contains("Monday"), "fillers and self-corrections kept faithful in meetings");
            }
            finally { DeleteDirSafe(dir); }
        }

        private static void CheckClaudeSkill()
        {
            // Content: frontmatter first, read-only tools, marker, and the full layout.
            string content = ClaudeSkill.BuildContent(@"D:\meetings").Replace("\r\n", "\n");
            string[] lines = content.Split('\n');
            Check(lines.Length > 0 && lines[0] == "---", "skill frontmatter opens on line 1");
            Check(content.Contains("\nname: murmur-meetings\n"), "skill name in frontmatter");
            Check(content.Contains("\ndescription: "), "skill description in frontmatter");
            Check(ClaudeSkill.Description.Length > 80 && ClaudeSkill.Description.Length <= 1536, "skill description is present and within the listing cap");
            Check(content.Contains("\nallowed-tools: \"Read(//d/meetings/**)\"\n"), "skill pre-approves Read only under the meetings root");
            Check(!content.Contains("Grep Glob") && !content.Contains("allowed-tools: Read\n"), "no unscoped tool grants");
            Check(ClaudeSkill.ScopedReadRule(@"C:\Users\Alex\Documents\Murmur-Meetings_2.0") == "Read(//c/Users/Alex/Documents/Murmur-Meetings_2.0/**)",
                "drive letter lowercased, separators converted, case of folders kept");
            foreach (string unsafeRoot in new[] { @"D:\My Meetings", @"D:\", @"\\server\share\meetings", @"D:\a*b", @"D:\Finance (2024)",
                @"D:\x\..\y", "D:\\caf\u00e9", @"D:\a#b", @"D:\a!b", @"D:\a[1]" })
            {
                Check(ClaudeSkill.ScopedReadRule(unsafeRoot) == null, "no rule for an unreliable path shape: " + unsafeRoot);
                Check(!ClaudeSkill.BuildContent(unsafeRoot).Contains("allowed-tools"), "no allowed-tools for " + unsafeRoot);
            }
            Check(content.Contains(ClaudeSkill.MarkerLine), "skill carries Murmur's marker line");
            Check(content.IndexOf("---\n" + ClaudeSkill.MarkerLine, StringComparison.Ordinal) > 0, "marker follows the closing frontmatter marker");
            Check(content.Contains("- Meetings root: D:\\meetings"), "meetings root written plainly");
            Check(content.Contains("yyyy-MM-dd HHmm"), "skill explains date-time folder names");
            Check(content.Contains("meeting.md") && content.Contains("transcript.jsonl") && content.Contains("manifest.json")
                && content.Contains("transcript.srt") && content.Contains("transcript.vtt"), "skill names every text file");
            Check(content.Contains("\"track\":\"You|Them\"") && content.Contains("\"start_ms\"") && content.Contains("\"end_ms\""), "skill explains transcript.jsonl fields");
            Check(content.Contains("*/transcript.jsonl") && content.Contains("*/meeting.md"), "skill explains searching all meetings");
            Check(content.Contains("mm:ss"), "skill asks for mm:ss timestamps");
            Check(content.Contains("You or Them"), "skill quotes speakers as You/Them");
            Check(content.Contains("Never modify, move, rename, or delete"), "skill is read-only about meeting files");
            Check(content.Contains("Never open `mic.wav`"), "skill never opens audio");
            Check(content.Contains("dictation history"), "skill excludes dictation history");
            Check(content.Contains("`recording`") && content.Contains("`interrupted`") && content.Contains("`finished`"), "skill explains manifest status");
            Check(lines.Length < 100, "skill is well under 100 lines (" + lines.Length + ")");

            // Path escaping: spaces and backslashes survive exactly; a trailing
            // separator is dropped; CR/LF injection is rejected.
            string spaced = ClaudeSkill.BuildContent(@"D:\My Meetings\sub folder\");
            Check(spaced.Contains("- Meetings root: D:\\My Meetings\\sub folder\r\n") || spaced.Contains("- Meetings root: D:\\My Meetings\\sub folder\n"), "spaces and backslashes preserved, trailing separator dropped");
            Check(ClaudeSkill.BuildContent(@"D:\").Contains("- Meetings root: D:\\\r\n") || ClaudeSkill.BuildContent(@"D:\").Contains("- Meetings root: D:\\\n"), "drive root kept intact");
            bool threw = false;
            try { ClaudeSkill.BuildContent("D:\\meetings\r\ninjected"); }
            catch (ArgumentException) { threw = true; }
            Check(threw, "multi-line meetings root rejected");
            threw = false;
            try { ClaudeSkill.BuildContent("  "); }
            catch (ArgumentException) { threw = true; }
            Check(threw, "empty meetings root rejected");

            // Injected target paths only: a fake user profile under temp.
            string dir = NewTempDir("claudeskill");
            try
            {
                string profile = Path.Combine(dir, "home");
                string skillPath = ClaudeSkill.SkillPathForUserProfile(profile);
                Check(skillPath == Path.Combine(profile, ".claude", "skills", "murmur-meetings", "SKILL.md"), "skill path is the central personal skills folder");
                Check(ClaudeSkill.SkillPathForUserProfile(" ") == null, "blank profile has no skill path");
                Check(!ClaudeSkill.IsInstalled(skillPath), "no access before the file exists");
                Check(!ClaudeSkill.SyncIfInstalled(skillPath, @"D:\meetings"), "sync before install does nothing");
                Check(!File.Exists(skillPath), "sync before install creates nothing");
                Check(!ClaudeSkill.Remove(skillPath), "remove before install does nothing");

                ClaudeSkill.Write(skillPath, @"D:\meetings");
                Check(File.Exists(skillPath) && ClaudeSkill.IsInstalled(skillPath), "write installs the skill");
                string written = File.ReadAllText(skillPath, Encoding.UTF8);
                Check(written.Contains("- Meetings root: D:\\meetings"), "written skill has the meetings root");
                Check(written.Contains(ClaudeSkill.MarkerLine), "written skill has the marker");
                Check(Directory.GetFiles(Path.GetDirectoryName(skillPath)).Length == 1, "atomic write leaves no temp file");

                Check(ClaudeSkill.SyncIfInstalled(skillPath, @"E:\Other Meetings"), "sync rewrites an installed skill");
                written = File.ReadAllText(skillPath, Encoding.UTF8);
                Check(written.Contains("- Meetings root: E:\\Other Meetings"), "sync updates the meetings root");
                Check(!written.Contains("D:\\meetings"), "sync drops the old meetings root");

                // Removing a Murmur file deletes it and its (now empty) folder.
                Check(ClaudeSkill.Remove(skillPath), "remove deletes a Murmur skill");
                Check(!File.Exists(skillPath), "removed skill file is gone");
                Check(!Directory.Exists(Path.GetDirectoryName(skillPath)), "removed skill folder is gone");

                // A non-empty skill folder keeps its other files.
                ClaudeSkill.Write(skillPath, @"D:\meetings");
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(skillPath), "keep.txt"), "keep");
                Check(ClaudeSkill.Remove(skillPath), "remove works with extra files in the folder");
                Check(!File.Exists(skillPath) && File.Exists(Path.Combine(Path.GetDirectoryName(skillPath), "keep.txt")), "extra file in the skill folder is kept");

                // A foreign file is never deleted, synced over, or overwritten.
                string foreignPath = ClaudeSkill.SkillPathForUserProfile(Path.Combine(dir, "other-home"));
                Directory.CreateDirectory(Path.GetDirectoryName(foreignPath));
                File.WriteAllText(foreignPath, "my own skill\n");
                Check(!ClaudeSkill.IsInstalled(foreignPath), "foreign file is not Murmur access");
                Check(!ClaudeSkill.Remove(foreignPath), "foreign file is not removed");
                Check(!ClaudeSkill.SyncIfInstalled(foreignPath, @"D:\meetings"), "foreign file is not synced");
                threw = false;
                try { ClaudeSkill.Write(foreignPath, @"D:\meetings"); }
                catch (InvalidOperationException) { threw = true; }
                Check(threw, "write refuses to clobber a foreign skill");
                Check(File.ReadAllText(foreignPath) == "my own skill\n", "foreign file left untouched");

                // The meetings folder itself still round-trips through settings, and the
                // loaded value is what the skill is built from.
                AppSettings settings = new AppSettings();
                settings.MeetingsDirectory = @"D:\meetings";
                string ini = Path.Combine(dir, "settings.ini");
                settings.Save(ini);
                AppSettings loaded = AppSettings.Load(ini);
                Check(loaded.MeetingsDirectory == @"D:\meetings", "meetings folder round-trips for the skill");
                Check(ClaudeSkill.BuildContent(MeetingPaths.ResolveDirectory(loaded.MeetingsDirectory)).Contains("- Meetings root: D:\\meetings"), "skill built from the loaded settings folder");
            }
            finally { DeleteDirSafe(dir); }
        }

        private static void CheckBacklogQueueAndSlowTranscriberSession()
        {
            string dir = NewTempDir("backlog");
            try
            {
                // 1) Direct test of DiskBackedChunkQueue spilling and FIFO ordering.
                string spill = Path.Combine(dir, MeetingPaths.PendingQueueName);
                using (DiskBackedChunkQueue q = new DiskBackedChunkQueue(spill, 2))
                {
                    for (int i = 0; i < 6; i++)
                    {
                        MeetingChunkJob job = new MeetingChunkJob();
                        job.Track = (i % 2 == 0) ? "You" : "Them";
                        job.WavPath = Path.Combine(dir, "mic.wav");
                        job.CoreStartSample = i * 16000L;
                        job.CoreEndSample = (i + 1) * 16000L;
                        job.ReadStartSample = job.CoreStartSample;
                        job.ReadSampleCount = 16000;
                        q.Enqueue(job);
                    }
                    Check(q.PeakInMemory == 2, "in-memory queue strictly bounded at maxInMemory=2");
                    Check(q.TotalSpilled == 4, "overflow 4 jobs spilled to disk");
                    Check(File.Exists(spill), "spill file created on disk");
                    q.Complete();

                    long expectedStart = 0;
                    int dequeued = 0;
                    MeetingChunkJob next;
                    while (q.TryDequeue(out next, 1000))
                    {
                        Check(next.CoreStartSample == expectedStart, "strict FIFO order across memory + disk spill (" + dequeued + ")");
                        expectedStart += 16000L;
                        dequeued++;
                    }
                    Check(dequeued == 6, "all 6 jobs drained");
                    Check(!File.Exists(spill), "spill file cleaned up after drain");
                }

                // 1b) Multi-batch spill/refill FIFO integrity (200 jobs with maxInMemory=16 and escaped paths).
                string spill2 = Path.Combine(dir, "pending-many.jsonl");
                using (DiskBackedChunkQueue q2 = new DiskBackedChunkQueue(spill2, 16))
                {
                    for (int i = 0; i < 200; i++)
                    {
                        MeetingChunkJob job = new MeetingChunkJob();
                        job.Track = (i & 1) == 0 ? "You" : "Them";
                        job.WavPath = @"C:\Meetings\2026\folder ""quoted""\mic_" + i + ".wav";
                        job.CoreStartSample = i * 16000L;
                        job.CoreEndSample = (i + 1) * 16000L;
                        job.ReadStartSample = i * 16000L;
                        job.ReadSampleCount = 16000;
                        job.Contiguous = (i & 1) == 1;
                        Check(q2.Enqueue(job), "enqueue many job " + i);
                    }
                    Check(q2.TotalSpilled == 184, "184 of 200 jobs spilled");
                    q2.Complete();
                    MeetingChunkJob next2;
                    int seen2 = 0;
                    while (q2.TryDequeue(out next2, 0))
                    {
                        Check(next2.CoreStartSample == seen2 * 16000L && next2.WavPath.EndsWith("mic_" + seen2 + ".wav"), "multi-batch FIFO order " + seen2);
                        seen2++;
                    }
                    Check(seen2 == 200 && !File.Exists(spill2), "all 200 jobs drained in FIFO order and spill cleaned");
                }

                // 2) Full MeetingSession with fake slow transcriber + synthetic audio streams.
                string meetingsRoot = Path.Combine(dir, "meetings");
                FakeTranscriber slow = new FakeTranscriber();
                slow.DelayMs = 80;

                // Build a fake mic backend that feeds 2 s of loud tone then 2 s of silence (forces a chunk).
                int micPacketsLeft = 200; // 200 * 160 = 32000 samples (2 s tone) + 200 * 160 silent (2 s pause)
                Func<IAudioStreamBackend> micFactory = delegate
                {
                    FakeStreamBackend b = new FakeStreamBackend("Fake Mic", false);
                    for (int i = 0; i < 100; i++) b.QueuePacket((short)((i % 2 == 0) ? 12000 : -12000), 320); // 2 s speech
                    for (int i = 0; i < 350; i++) b.QueuePacket(0, 320); // 2 s silence
                    Interlocked.Decrement(ref micPacketsLeft);
                    return b;
                };
                Func<IAudioStreamBackend> sysFactory = delegate
                {
                    FakeStreamBackend b = new FakeStreamBackend("Fake Speakers", false);
                    for (int i = 0; i < 100; i++) b.QueuePacket((short)((i % 2 == 0) ? 10000 : -10000), 320); // 2 s speech
                    for (int i = 0; i < 350; i++) b.QueuePacket(0, 320); // 2 s silence
                    return b;
                };

                MeetingOptions opts = new MeetingOptions();
                opts.MeetingsDirectory = meetingsRoot;
                opts.MaxInMemoryQueue = 1; // force spill if >1 chunk queued
                opts.MicBackendFactory = micFactory;
                opts.LoopbackBackendFactory = sysFactory;

                ManualResetEvent finishedEvent = new ManualResetEvent(false);
                string savedFolder = null;
                MeetingManifest savedManifest = null;
                using (MeetingSession session = new MeetingSession(opts, slow))
                {
                    session.Finished += delegate(MeetingManifest mf, string fp)
                    {
                        savedManifest = mf;
                        savedFolder = fp;
                        finishedEvent.Set();
                    };
                    session.Start();
                    WaitForAudio(session, "micChunker", 64000);
                    WaitForAudio(session, "systemChunker", 64000);
                    Check(session.StopAndWait(10000), "StopAndWait finishes slow transcriber backlog");
                }
                Check(finishedEvent.WaitOne(2000), "Finished event fired");
                finishedEvent.Close();
                Check(slow.MaxConcurrent == 1, "transcription calls strictly serialized (maxConcurrent=" + slow.MaxConcurrent + ")");
                Check(slow.CallCount >= 2, "both You and Them chunks transcribed (" + slow.CallCount + ")");
                Check(savedManifest != null && savedManifest.Status == MeetingManifest.StatusFinished, "session manifest finished");
                Check(savedFolder != null && File.Exists(Path.Combine(savedFolder, MeetingPaths.MarkdownName)), "meeting.md created");
                Check(File.Exists(Path.Combine(savedFolder, MeetingPaths.SrtName)), "transcript.srt created");
                Check(File.Exists(Path.Combine(savedFolder, MeetingPaths.VttName)), "transcript.vtt created");
                Check(File.Exists(Path.Combine(savedFolder, MeetingPaths.TranscriptJsonlName)), "transcript.jsonl created");

                // 3) Regression: a quiet start (no chunk within the first seconds) must keep recording.
                MeetingOptions quietOpts = new MeetingOptions();
                quietOpts.MeetingsDirectory = Path.Combine(dir, "quiet");
                quietOpts.MicBackendFactory = delegate
                {
                    FakeStreamBackend b = new FakeStreamBackend("Fake Mic", false);
                    for (int i = 0; i < 20; i++) b.QueuePacket(0, 320);
                    return b;
                };
                quietOpts.LoopbackBackendFactory = delegate { return new FakeStreamBackend("Fake Speakers", false); };
                using (MeetingSession quiet = new MeetingSession(quietOpts, new FakeTranscriber()))
                {
                    quiet.Start();
                    Thread.Sleep(1500);
                    Check(quiet.State == MeetingSessionState.Recording, "quiet meeting still recording after 1.5 s (" + quiet.State + ")");
                    Check(quiet.StopAndWait(10000), "quiet meeting stops cleanly");
                    Check(quiet.State == MeetingSessionState.Finished, "quiet meeting finished after stop");
                }

                // Recordings that cannot be completed on disk (full disk, drive removed) still let the meeting finish.
                using (MeetingSession broken = new MeetingSession(quietOpts, new FakeTranscriber()))
                {
                    const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                    int notCompleted = 0;
                    broken.Diagnostic += delegate(string line) { if (line.Contains("could not be completed on disk")) notCompleted++; };
                    broken.Start();
                    foreach (string track in new[] { "micWav", "systemWav" })
                    {
                        object wav = typeof(MeetingSession).GetField(track, hidden).GetValue(broken);
                        object inner = wav.GetType().GetField("inner", hidden).GetValue(wav);
                        ((FileStream)inner.GetType().GetField("stream", hidden).GetValue(inner)).Dispose();
                    }
                    Check(broken.StopAndWait(10000) && broken.State == MeetingSessionState.Finished, "a meeting on a broken disk still finishes");
                    Check(notCompleted == 2, "each unfinished recording is logged (" + notCompleted + ")");
                }

                // A failed audio write (disk full) warns once and never reaches the chunker.
                using (MeetingSession full = new MeetingSession(quietOpts, new FakeTranscriber()))
                using (var wav = new Murmur.App.Meetings.CrashSafeWavWriter(Path.Combine(dir, "full.wav")))
                {
                    const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                    object inner = wav.GetType().GetField("inner", hidden).GetValue(wav);
                    ((FileStream)inner.GetType().GetField("stream", hidden).GetValue(inner)).Dispose();
                    typeof(MeetingSession).GetField("micWav", hidden).SetValue(full, wav);
                    List<string> warnings = new List<string>();
                    full.Warning += warnings.Add;
                    MethodInfo onMic = typeof(MeetingSession).GetMethod("OnMicSamples", hidden);
                    for (int i = 0; i < 2; i++) onMic.Invoke(full, new object[] { new short[160], 0, 160 });
                    Check(warnings.Count == 1 && warnings[0] == MeetingSession.AudioNotSavedWarning, "a failed audio write warns once (" + warnings.Count + ")");
                }

                // A minute of speech without a sound from the other side is reported once.
                using (MeetingSession lonely = new MeetingSession(quietOpts, new FakeTranscriber()))
                {
                    const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                    Type type = typeof(MeetingSession);
                    System.Diagnostics.Stopwatch minute = new System.Diagnostics.Stopwatch();
                    MeetingChunker mic = new MeetingChunker("You");
                    MeetingChunker other = new MeetingChunker("Them");
                    typeof(MeetingChunker).GetField("speechFramesTotal", hidden).SetValue(mic, 30L);
                    type.GetField("micChunker", hidden).SetValue(lonely, mic);
                    type.GetField("systemChunker", hidden).SetValue(lonely, other);
                    type.GetField("loopbackOpened", hidden).SetValue(lonely, true);
                    type.GetField("elapsedClock", hidden).SetValue(lonely, minute);
                    int silent = 0;
                    lonely.OtherSideSilent += delegate { silent++; };
                    MethodInfo check = type.GetMethod("CheckSilentLoopbackHint", hidden);
                    check.Invoke(lonely, null);
                    Check(silent == 0, "not before a minute has passed");
                    typeof(System.Diagnostics.Stopwatch).GetField("elapsed", hidden).SetValue(minute, 61 * System.Diagnostics.Stopwatch.Frequency);
                    check.Invoke(lonely, null);
                    check.Invoke(lonely, null);
                    Check(silent == 1, "the silent other side is reported once (" + silent + ")");
                }

                // 4) Regression: a spill file that can't be deleted (scanner holding it) must not replay or lose jobs.
                string spill3 = Path.Combine(dir, "pending-held.jsonl");
                using (DiskBackedChunkQueue q3 = new DiskBackedChunkQueue(spill3, 2))
                {
                    List<long> order = new List<long>();
                    MeetingChunkJob got;
                    for (int i = 0; i < 5; i++) q3.Enqueue(Job(dir, i));
                    using (new FileStream(spill3, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        for (int k = 0; k < 5; k++) { Check(q3.TryDequeue(out got, 0), "held spill dequeue " + k); order.Add(got.CoreStartSample / 16000L); }
                    }
                    for (int i = 5; i < 9; i++) q3.Enqueue(Job(dir, i));
                    q3.Complete();
                    while (q3.TryDequeue(out got, 0)) order.Add(got.CoreStartSample / 16000L);
                    Check(String.Join(",", order) == "0,1,2,3,4,5,6,7,8", "held spill keeps FIFO with no replay or loss (" + String.Join(",", order) + ")");
                }

                // 5) Regression: appending after a crash-truncated line starts a fresh line.
                string torn = Path.Combine(dir, "torn.jsonl");
                File.WriteAllText(torn, "{\"track\":\"You\",\"sta");
                MeetingTranscriptStore.AppendSegment(torn, new TranscriptSegment("You", 1000, 2000, "first recovered"));
                MeetingTranscriptStore.AppendSegment(torn, new TranscriptSegment("Them", 2000, 3000, "second recovered"));
                List<TranscriptSegment> tornSegs = MeetingTranscriptStore.ReadSegments(torn);
                Check(tornSegs.Count == 2 && tornSegs[0].Text == "first recovered" && tornSegs[1].Text == "second recovered",
                    "segments after a torn line are kept (" + tornSegs.Count + ")");

                // 6) Regression: strict reads (speaker labelling) tolerate exactly one torn LAST line, and log it.
                string tornTail = Path.Combine(dir, "torn-tail.jsonl");
                MeetingTranscriptStore.AppendSegment(tornTail, new TranscriptSegment("Them", 0, 1000, "kept one"));
                MeetingTranscriptStore.AppendSegment(tornTail, new TranscriptSegment("Them", 1000, 2000, "kept two"));
                using (FileStream append = new FileStream(tornTail, FileMode.Append))
                {
                    byte[] cut = new byte[] { (byte)'{', (byte)'"', (byte)'t', (byte)'e', (byte)'x', (byte)'t', (byte)'"', (byte)':', (byte)'"', 0xE2, 0x82 };
                    append.Write(cut, 0, cut.Length); // torn mid-row AND mid UTF-8 sequence
                }
                var tornLog = new List<string>();
                List<TranscriptSegment> strictSegs = MeetingTranscriptStore.ReadSegments(tornTail, true, tornLog.Add);
                Check(strictSegs.Count == 2 && strictSegs[1].Text == "kept two" && tornLog.Count == 1 && tornLog[0].Contains("row 3"),
                    "strict read skips and logs one torn last line (" + strictSegs.Count + ", " + tornLog.Count + ")");
                string tornMiddle = Path.Combine(dir, "torn-middle.jsonl");
                File.WriteAllText(tornMiddle, "{\"track\":\"Th\n" + MeetingTranscriptStore.FormatLine(new TranscriptSegment("Them", 0, 1000, "after")) + "\n");
                bool middleRejected = false;
                try { MeetingTranscriptStore.ReadSegments(tornMiddle, true, null); }
                catch (InvalidDataException) { middleRejected = true; }
                Check(middleRejected, "strict read still rejects an invalid row that is not the last line");
                string twoBad = Path.Combine(dir, "torn-two.jsonl");
                File.WriteAllText(twoBad, MeetingTranscriptStore.FormatLine(new TranscriptSegment("Them", 0, 1000, "ok")) + "\nnot json\n{\"tra");
                bool twoRejected = false;
                try { MeetingTranscriptStore.ReadSegments(twoBad, true, null); }
                catch (InvalidDataException) { twoRejected = true; }
                Check(twoRejected, "strict read rejects two invalid trailing lines");
            }
            finally { DeleteDirSafe(dir); }
        }

        private sealed class ScriptedTranscriber : IMeetingTranscriber
        {
            public Func<int, string> Reply;        // call number from 1; null = fails
            public bool MayWorkLater = true;
            public bool Ready = true;
            public int Calls;
            public bool IsReady(out string reason) { reason = Ready ? null : "none"; return Ready; }
            public void Prewarm() { }
            public MeetingTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary)
            {
                string text = Reply(Interlocked.Increment(ref Calls));
                return new MeetingTranscribeOutcome { Ok = text != null, Text = text ?? "", MayWorkLater = MayWorkLater, ErrorMessage = "scripted" };
            }
        }

        // Three spoken parts on the microphone, nothing on the other side.
        private static string RunScripted(string root, IMeetingTranscriber engine, Action<MeetingSession> prepare, out MeetingSession session)
        {
            MeetingOptions options = new MeetingOptions();
            options.MeetingsDirectory = root;
            options.MicBackendFactory = delegate
            {
                FakeStreamBackend b = new FakeStreamBackend("Fake Mic", false);
                for (int part = 0; part < 3; part++)
                {
                    for (int i = 0; i < 100; i++) b.QueuePacket((short)((i % 2 == 0) ? 12000 : -12000), 320);
                    for (int i = 0; i < 350; i++) b.QueuePacket(0, 320);
                }
                return b;
            };
            options.LoopbackBackendFactory = delegate { return new FakeStreamBackend("Fake Speakers", false); };
            session = new MeetingSession(options, engine);
            session.FinalRetryDelaysMs = new[] { 0, 1, 1, 1 };
            if (prepare != null) prepare(session);
            session.Start();
            WaitForAudio(session, "micChunker", 3 * 144000);
            Check(session.StopAndWait(20000), "scripted meeting finishes");
            return session.FolderPath;
        }

        // Until the fake device's packets are through, however busy this PC is.
        private static void WaitForAudio(MeetingSession session, string chunker, long samples)
        {
            FieldInfo field = typeof(MeetingSession).GetField(chunker, BindingFlags.Instance | BindingFlags.NonPublic);
            for (int i = 0; i < 1000 && ((MeetingChunker)field.GetValue(session)).TotalSamplesSeen < samples; i++) Thread.Sleep(10);
        }

        private static int CountOf(string text, string part)
        {
            return text.Split(new[] { part }, StringSplitOptions.None).Length - 1;
        }

        private static void CheckFailedPieces()
        {
            string root = NewTempDir("failed");
            try
            {
                MeetingSession session;
                // The first piece fails; it is tried again once the engine works and stands in its place.
                var flaky = new ScriptedTranscriber { Reply = delegate(int n) { return n == 1 ? null : n == 2 ? "beta" : n == 3 ? "gamma" : "alpha"; } };
                string folder = RunScripted(root, flaky, null, out session);
                string md = File.ReadAllText(Path.Combine(folder, MeetingPaths.MarkdownName));
                int spoken = CountOf(md, "**You**");
                Check(spoken == 3 && flaky.Calls == 4 && session.NotTranscribedMs == 0 && md.IndexOf(MeetingExporter.EscapeMarkdown(MeetingExporter.NotTranscribedText)) < 0,
                    "a failed piece is tried again (" + spoken + " pieces, " + flaky.Calls + " calls)");
                List<TranscriptSegment> ordered = MeetingExporter.PrepareSegments(MeetingTranscriptStore.ReadSegments(Path.Combine(folder, MeetingPaths.TranscriptJsonlName)), true);
                Check(ordered[0].StartMs < 1000 && ordered[0].Text != "beta" && md.IndexOf(ordered[0].Text) < md.IndexOf("beta"), "the late piece stands first, where it was spoken");
                Check(MeetingManifest.Load(Path.Combine(folder, MeetingPaths.ManifestName)).Gaps.TrueForAll(delegate(MeetingGap g) { return !g.IsNotTranscribed; }), "no missing part is left in the manifest");

                // An engine that never works: bounded tries, one visible line, and the time that is missing.
                var dead = new ScriptedTranscriber { Reply = delegate { return null; } };
                folder = RunScripted(root, dead, null, out session);
                md = File.ReadAllText(Path.Combine(folder, MeetingPaths.MarkdownName));
                string srt = File.ReadAllText(Path.Combine(folder, MeetingPaths.SrtName));
                Check(dead.Calls > 3 && dead.Calls <= 3 * MeetingSession.MaxTriesPerPiece, "tries are bounded (" + dead.Calls + ")");
                Check(CountOf(srt, MeetingExporter.NotTranscribedText) == 1 && CountOf(md, "could not be transcribed") == 1 && session.NotTranscribedMs > 5000,
                    "the missing parts are shown once (" + session.NotTranscribedMs + " ms)");
                Check(session.Manifest.Status == MeetingManifest.StatusFinished && !session.ExportFailed, "the meeting itself is finished");

                // A piece the engine cannot take is tried once more only.
                var poison = new ScriptedTranscriber { MayWorkLater = false, Reply = delegate { return null; } };
                RunScripted(root, poison, null, out session);
                Check(poison.Calls == 6, "a piece the engine cannot take gets one more try (" + poison.Calls + ")");

                // The transcript file cannot be written for a while: nothing is lost.
                FileStream held = null;
                var fine = new ScriptedTranscriber();
                fine.Reply = delegate(int n)
                {
                    if (n == 1) held = new FileStream(Path.Combine(fineFolder(root), MeetingPaths.TranscriptJsonlName), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
                    if (n == 3) held.Dispose();
                    return "piece " + n;
                };
                folder = RunScripted(root, fine, null, out session);
                List<TranscriptSegment> saved = MeetingTranscriptStore.ReadSegments(Path.Combine(folder, MeetingPaths.TranscriptJsonlName));
                Check(saved.Count == 3 && saved[0].Text == "piece 1", "pieces wait in memory until the file can be written (" + saved.Count + ")");

                // The transcript can never be read back: reported, and left for the next start.
                FileStream locked = null;
                var ok = new ScriptedTranscriber();
                ok.Reply = delegate(int n)
                {
                    if (n == 3) locked = new FileStream(Path.Combine(fineFolder(root), MeetingPaths.TranscriptJsonlName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    return "part " + n;
                };
                folder = RunScripted(root, ok, null, out session);
                locked.Dispose();
                Check(session.ExportFailed && !File.Exists(Path.Combine(folder, MeetingPaths.MarkdownName)), "failed exports are reported");
                Check(MeetingRecovery.ScanInterrupted(root).Contains(folder), "a meeting without exports is finished at the next start");
                var later = new ScriptedTranscriber { Reply = delegate { return "part 3"; } };
                Check(MeetingRecovery.RecoverMeeting(folder, later, null, null, true, null) != null, "it is recovered");
                md = File.ReadAllText(Path.Combine(folder, MeetingPaths.MarkdownName));
                Check(md.Contains("part 1") && md.Contains("part 2") && md.Contains("part 3") && later.Calls == 1, "with every piece (" + later.Calls + ")");

                // Recovery: a part marked as missing in the middle is transcribed, and an engine that is not there costs nothing.
                string manifestPath = Path.Combine(folder, MeetingPaths.ManifestName);
                MeetingManifest crashed = MeetingManifest.Load(manifestPath);
                crashed.Status = MeetingManifest.StatusRecording;
                crashed.Gaps.Add(new MeetingGap { Track = "You", StartMs = 500, EndMs = 1500, Reason = MeetingGap.NotTranscribed });
                crashed.Save(manifestPath);
                Check(MeetingRecovery.RecoverMeeting(folder, new ScriptedTranscriber { Ready = false }, null, null, true, null) == null
                    && MeetingRecovery.ScanInterrupted(root).Contains(folder), "without an engine the meeting waits for the next start");
                Check(File.ReadAllText(Path.Combine(folder, MeetingPaths.MarkdownName)).Contains("could not be transcribed"), "and shows what is missing");
                var again = new ScriptedTranscriber { Reply = delegate(int n) { return n == 1 ? null : "found again"; } };
                MeetingRecovery.RetryDelaysMs = new[] { 1, 1, 1 };
                MeetingManifest done = MeetingRecovery.RecoverMeeting(folder, again, null, null, true, null);
                Check(done != null && again.Calls == 2 && File.ReadAllText(Path.Combine(folder, MeetingPaths.MarkdownName)).Contains("found again")
                    && !done.Gaps.Exists(delegate(MeetingGap g) { return g.IsNotTranscribed; }), "the missing part is recovered (" + again.Calls + ")");
            }
            finally { DeleteDirSafe(root); }
        }

        // Says which part it hears by how loud it is.
        private sealed class LevelTranscriber : IMeetingTranscriber
        {
            public Func<int, bool> Fails = delegate { return false; };
            public Action Heard = delegate { };
            public int Calls;
            public bool IsReady(out string reason) { reason = null; return true; }
            public void Prewarm() { }
            public MeetingTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary)
            {
                Calls++;
                Heard();
                if (Fails(Calls)) return new MeetingTranscribeOutcome { MayWorkLater = true, ErrorMessage = "scripted" };
                int loudest = pcm16k.Max(delegate(short s) { return Math.Abs((int)s); });
                return new MeetingTranscribeOutcome { Ok = true, Text = loudest == 3000 ? "alpha" : loudest == 6000 ? "beta" : loudest == 9000 ? "gamma" : "delta" };
            }
        }

        // An interrupted meeting with one part of 2 s at 0 s, 9 s and 18 s on the track.
        private static string InterruptedMeeting(string root, string name, string wavName, int secondLevel, TranscriptSegment saved, params MeetingGap[] gaps)
        {
            string folder = Path.Combine(root, name);
            Directory.CreateDirectory(folder);
            using (CrashSafeWavWriter w = new CrashSafeWavWriter(Path.Combine(folder, wavName), 60000))
                foreach (int level in new[] { 3000, 0, secondLevel, 0, 9000, 0 })
                {
                    short[] part = new short[16000 * (level == 0 ? 7 : 2)];
                    for (int i = 0; i < part.Length; i++) part[i] = (short)(i % 2 == 0 ? level : -level);
                    w.Write(part, 0, part.Length);
                }
            MeetingManifest manifest = new MeetingManifest { Id = name, Title = name, StartUtc = DateTime.UtcNow, Status = MeetingManifest.StatusRecording };
            foreach (MeetingGap gap in gaps) gap.Reason = MeetingGap.NotTranscribed;
            manifest.Gaps.AddRange(gaps);
            manifest.Save(Path.Combine(folder, MeetingPaths.ManifestName));
            if (saved != null) MeetingTranscriptStore.AppendSegment(Path.Combine(folder, MeetingPaths.TranscriptJsonlName), saved);
            return folder;
        }

        private static string SavedTexts(string folder)
        {
            List<TranscriptSegment> lines = MeetingTranscriptStore.ReadSegments(Path.Combine(folder, MeetingPaths.TranscriptJsonlName));
            return string.Join(" ", MeetingExporter.PrepareSegments(lines, false).Select(delegate(TranscriptSegment s) { return s.Text; }).ToArray());
        }

        private static void CheckRecoveryKeepsEachPartOnce()
        {
            string root = NewTempDir("once");
            try
            {
                MeetingRecovery.RetryDelaysMs = new[] { 1, 1, 1 };
                TranscriptSegment alpha = new TranscriptSegment("You", 0, 2500, "alpha");
                string[] folders =
                {
                    InterruptedMeeting(root, "listed", MeetingPaths.MicWavName, 6000, alpha, new MeetingGap { Track = "You", StartMs = 8700, EndMs = 11500 }),
                    InterruptedMeeting(root, "all listed", MeetingPaths.MicWavName, 6000, alpha,
                        new MeetingGap { Track = "You", StartMs = 17700, EndMs = 20500 }, new MeetingGap { Track = "You", StartMs = 8700, EndMs = 11500 }),
                    InterruptedMeeting(root, "no line", MeetingPaths.SystemWavName, 6000, null, new MeetingGap { Track = "them", StartMs = 0, EndMs = 2500 }),
                    InterruptedMeeting(root, "begins before the last line", MeetingPaths.MicWavName, 6000, new TranscriptSegment("You", 0, 8900, "alpha"),
                        new MeetingGap { Track = "You", StartMs = 8700, EndMs = 11500 }),
                    // The second part has no line and is not listed: its line could not be written.
                    InterruptedMeeting(root, "unlisted before a gap", MeetingPaths.MicWavName, 6000, alpha, new MeetingGap { Track = "You", StartMs = 17700, EndMs = 20500 }),
                };
                foreach (string folder in folders)
                {
                    MeetingManifest done = MeetingRecovery.RecoverMeeting(folder, new LevelTranscriber(), null, null, true, null);
                    Check(done != null && done.Gaps.Count == 0 && SavedTexts(folder) == "alpha beta gamma", Path.GetFileName(folder) + ": every part once (" + SavedTexts(folder) + ")");
                }
                string quiet = InterruptedMeeting(root, "quiet", MeetingPaths.SystemWavName, 6, new TranscriptSegment("Them", 0, 2500, "alpha"),
                    new MeetingGap { Track = "them", StartMs = 8700, EndMs = 11500 });
                MeetingRecovery.RecoverMeeting(quiet, new LevelTranscriber(), null, null, true, null);
                Check(SavedTexts(quiet) == "alpha delta gamma", "a listed part too quiet for the chunker is still transcribed (" + SavedTexts(quiet) + ")");

                // What the next start would find if Murmur ended during each call.
                string ends = InterruptedMeeting(root, "ends", MeetingPaths.MicWavName, 6000, null);
                List<string> onDisk = new List<string>();
                LevelTranscriber engine = new LevelTranscriber { Fails = delegate(int n) { return n <= 2; } };
                engine.Heard = delegate { onDisk.Add(MeetingManifest.Load(Path.Combine(ends, MeetingPaths.ManifestName)).Gaps.Count + ":" + SavedTexts(ends)); };
                MeetingRecovery.RecoverMeeting(ends, engine, null, null, true, null);
                Check(string.Join(",", onDisk.ToArray()) == "0:,1:,2:,2:gamma,1:alpha gamma", "failed and repaired parts are saved at once (" + string.Join(",", onDisk.ToArray()) + ")");
            }
            finally { DeleteDirSafe(root); }
        }

        private sealed class NoPrewarm : IMeetingTranscriber
        {
            public bool IsReady(out string reason) { reason = null; return true; }
            public void Prewarm() { throw new InvalidOperationException(); }
            public MeetingTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary) { return null; }
        }

        private static void CheckClosingEarly()
        {
            string root = NewTempDir("closing");
            UnhandledExceptionEventHandler died = delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Console.Error.WriteLine("FAIL: closing a meeting ended the app: " + e.ExceptionObject.GetType().Name);
                Environment.Exit(1);
            };
            AppDomain.CurrentDomain.UnhandledException += died;
            try
            {
                // The capture stops only after Dispose has given up and cleaned up.
                MeetingSession session = new MeetingSession(new MeetingOptions { MeetingsDirectory = root }, new NoPrewarm());
                bool refused = false;
                try { session.Start(); }
                catch (InvalidOperationException) { refused = true; }
                using (ManualResetEvent closed = new ManualResetEvent(false))
                using (ManualResetEvent stopped = new ManualResetEvent(false))
                {
                    session.Finishing += delegate { closed.WaitOne(10000); stopped.Set(); };
                    session.Dispose();
                    closed.Set();
                    Check(refused && stopped.WaitOne(10000), "the late stop goes on");
                    Thread.Sleep(500);
                }

                // Dispose gives up while the first of three parts is still being transcribed.
                using (ManualResetEvent busy = new ManualResetEvent(false))
                using (ManualResetEvent release = new ManualResetEvent(false))
                {
                    ScriptedTranscriber slow = new ScriptedTranscriber { Reply = delegate { busy.Set(); release.WaitOne(20000); return "first"; } };
                    MeetingOptions options = new MeetingOptions { MeetingsDirectory = root };
                    options.MicBackendFactory = delegate
                    {
                        FakeStreamBackend b = new FakeStreamBackend("Fake Mic", false);
                        for (int part = 0; part < 3; part++)
                        {
                            for (int i = 0; i < 100; i++) b.QueuePacket((short)((i % 2 == 0) ? 12000 : -12000), 320);
                            for (int i = 0; i < 350; i++) b.QueuePacket(0, 320);
                        }
                        return b;
                    };
                    options.LoopbackBackendFactory = delegate { return new FakeStreamBackend("Fake Speakers", false); };
                    session = new MeetingSession(options, slow);
                    string log = "";
                    session.Diagnostic += delegate(string line) { lock (slow) log += line + "\n"; };
                    session.Start();
                    WaitForAudio(session, "micChunker", 3 * 144000);
                    Check(busy.WaitOne(10000) && session.PendingChunks == 2, "two parts wait (" + session.PendingChunks + ")");
                    const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                    typeof(MeetingSession).GetField("disposed", fields).SetValue(session, true);   // as Dispose after its 15 s
                    ((ManualResetEvent)typeof(MeetingSession).GetField("closing", fields).GetValue(session)).Set();
                    typeof(MeetingSession).GetMethod("CleanupResources", fields).Invoke(session, null);
                    release.Set();
                    for (int i = 0; i < 1000 && session.State != MeetingSessionState.Finished; i++) Thread.Sleep(10);
                    lock (slow) Check(session.State == MeetingSessionState.Finished && !log.Contains("worker failed") && log.Contains("the next start finishes it"), "the transcriber ends on purpose");
                    Check(session.ExportFailed && slow.Calls == 1 && MeetingRecovery.ScanInterrupted(root).Contains(session.FolderPath), "the meeting stays marked for recovery");
                }
                LevelTranscriber later = new LevelTranscriber();
                MeetingRecovery.RecoverMeeting(session.FolderPath, later, null, null, true, null);
                Check(later.Calls == 2, "the next start transcribes the other two (" + later.Calls + ")");
            }
            finally
            {
                AppDomain.CurrentDomain.UnhandledException -= died;
                DeleteDirSafe(root);
            }
        }

        private static string fineFolder(string root)
        {
            string newest = null;
            foreach (string dir in Directory.GetDirectories(root))
                if (newest == null || Directory.GetCreationTimeUtc(dir) > Directory.GetCreationTimeUtc(newest)) newest = dir;
            return newest;
        }

        private static MeetingChunkJob Job(string dir, int i)
        {
            MeetingChunkJob job = new MeetingChunkJob();
            job.Track = "You";
            job.WavPath = Path.Combine(dir, "mic.wav");
            job.CoreStartSample = i * 16000L;
            job.CoreEndSample = (i + 1) * 16000L;
            job.ReadStartSample = job.CoreStartSample;
            job.ReadSampleCount = 16000;
            return job;
        }
    }
}
