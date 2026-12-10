using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Murmur.App.Audio;

namespace Murmur.App.Meetings
{
    public sealed class MeetingTranscribeOutcome
    {
        public bool Ok;
        public string Text = "";
        public string ModelId = "";
        public string ErrorMessage = "";
    }

    public interface IMeetingTranscriber
    {
        bool IsReady(out string reason);
        void Prewarm();
        MeetingTranscribeOutcome Transcribe(float[] pcm16k, string[] vocabulary);
    }

    public sealed class MeetingOptions
    {
        public string MeetingsDirectory;
        public int RetentionDays = 7;
        public bool EchoDedup = true;
        public int HeaderRewriteIntervalMs = CrashSafeWavWriter.DefaultHeaderRewriteMs;
        public int MaxInMemoryQueue = 128;
        public Func<string, string> PostProcessText;
        public Func<string[]> VocabularyProvider;
        public Func<IAudioStreamBackend> MicBackendFactory;
        public Func<IAudioStreamBackend> LoopbackBackendFactory;
    }

    public sealed class MeetingChunkJob
    {
        public string Track = "You";
        public string WavPath = "";
        public long CoreStartSample;
        public long CoreEndSample;
        public long ReadStartSample;
        public int ReadSampleCount;
        public bool Contiguous;

        public long StartMs { get { return CoreStartSample * 1000L / CrashSafeWavWriter.SampleRate; } }
        public long EndMs { get { return CoreEndSample * 1000L / CrashSafeWavWriter.SampleRate; } }
    }

    // Bounded in-memory FIFO queue of chunk descriptors (sample offsets into WAV files, never PCM).
    // If ASR falls behind and the queue exceeds maxInMemory, new descriptors spill to a JSONL file
    // on disk in strict FIFO order so recording never blocks and memory stays bounded.
    public sealed class DiskBackedChunkQueue : IDisposable
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private readonly object gate = new object();
        private readonly Queue<MeetingChunkJob> memory = new Queue<MeetingChunkJob>();
        private readonly string spillPath;
        private readonly int maxInMemory;
        private long spillReadOffset;
        private int spillCount;
        private int peakInMemory;
        private int totalSpilled;
        private bool completed;
        private bool disposed;

        public DiskBackedChunkQueue(string spillPath, int maxInMemory)
        {
            if (string.IsNullOrWhiteSpace(spillPath)) throw new ArgumentException("Spill path is required.", "spillPath");
            this.spillPath = spillPath;
            this.maxInMemory = maxInMemory > 0 ? maxInMemory : 128;
        }

        public int Count
        {
            get { lock (gate) { return memory.Count + spillCount; } }
        }

        public int InMemoryCount
        {
            get { lock (gate) { return memory.Count; } }
        }

        public int SpilledCount
        {
            get { lock (gate) { return spillCount; } }
        }

        public int PeakInMemory
        {
            get { lock (gate) { return peakInMemory; } }
        }

        public int TotalSpilled
        {
            get { lock (gate) { return totalSpilled; } }
        }

        public bool Enqueue(MeetingChunkJob job)
        {
            if (job == null) return false;
            lock (gate)
            {
                if (completed || disposed) return false;
                if (spillCount == 0 && memory.Count < maxInMemory)
                {
                    memory.Enqueue(job);
                    if (memory.Count > peakInMemory) peakInMemory = memory.Count;
                }
                else
                {
                    AppendSpillLocked(job);
                    spillCount++;
                    totalSpilled++;
                }
                Monitor.Pulse(gate);
                return true;
            }
        }

        public void Complete()
        {
            lock (gate)
            {
                completed = true;
                Monitor.PulseAll(gate);
            }
        }

        public bool TryDequeue(out MeetingChunkJob job, int waitTimeoutMs)
        {
            job = null;
            lock (gate)
            {
                while (!disposed)
                {
                    if (memory.Count == 0 && spillCount > 0)
                    {
                        RefillFromSpillLocked();
                    }
                    if (memory.Count > 0)
                    {
                        job = memory.Dequeue();
                        return true;
                    }
                    if (completed)
                    {
                        return false;
                    }
                    if (waitTimeoutMs == 0)
                    {
                        return false;
                    }
                    if (waitTimeoutMs < 0)
                    {
                        Monitor.Wait(gate);
                    }
                    else
                    {
                        if (!Monitor.Wait(gate, waitTimeoutMs))
                        {
                            return false;
                        }
                    }
                }
                return false;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                completed = true;
                memory.Clear();
                spillCount = 0;
                Monitor.PulseAll(gate);
            }
            TryDeleteSpill();
        }

        private void AppendSpillLocked(MeetingChunkJob job)
        {
            StringBuilder sb = new StringBuilder(160);
            sb.Append("{\"track\":").Append(JsonUtil.Quote(job.Track ?? "You"))
              .Append(",\"wav\":").Append(JsonUtil.Quote(job.WavPath ?? ""))
              .Append(",\"cs\":").Append(job.CoreStartSample.ToString(CultureInfo.InvariantCulture))
              .Append(",\"ce\":").Append(job.CoreEndSample.ToString(CultureInfo.InvariantCulture))
              .Append(",\"rs\":").Append(job.ReadStartSample.ToString(CultureInfo.InvariantCulture))
              .Append(",\"rc\":").Append(job.ReadSampleCount.ToString(CultureInfo.InvariantCulture))
              .Append(",\"c\":").Append(job.Contiguous ? "1" : "0")
              .Append("}\n");
            byte[] bytes = Utf8NoBom.GetBytes(sb.ToString());
            using (FileStream fs = new FileStream(spillPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(false);
            }
        }

        private void RefillFromSpillLocked()
        {
            if (!File.Exists(spillPath))
            {
                spillCount = 0;
                spillReadOffset = 0;
                return;
            }
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            bool eof = false;
            using (FileStream fs = new FileStream(spillPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (spillReadOffset >= fs.Length)
                {
                    eof = true;
                }
                else
                {
                    fs.Position = spillReadOffset;
                    while (memory.Count < maxInMemory)
                    {
                        string line = ReadUtf8Line(fs);
                        if (line == null)
                        {
                            eof = true;
                            break;
                        }
                        string trimmed = line.Trim();
                        if (trimmed.Length == 0) continue;
                        MeetingChunkJob parsed = ParseJob(serializer, trimmed);
                        if (parsed != null)
                        {
                            memory.Enqueue(parsed);
                            if (memory.Count > peakInMemory) peakInMemory = memory.Count;
                            if (spillCount > 0) spillCount--;
                        }
                    }
                    spillReadOffset = fs.Position;
                    if (spillReadOffset >= fs.Length) eof = true;
                }
            }
            if (eof)
            {
                spillCount = 0;
                spillReadOffset = 0;
                TryDeleteSpill();
            }
        }

        private static string ReadUtf8Line(FileStream fs)
        {
            List<byte> bytes = new List<byte>(160);
            int b;
            while ((b = fs.ReadByte()) != -1)
            {
                if (b == '\n') break;
                if (b != '\r') bytes.Add((byte)b);
            }
            if (b == -1 && bytes.Count == 0) return null;
            return Utf8NoBom.GetString(bytes.ToArray());
        }

        private static MeetingChunkJob ParseJob(JavaScriptSerializer serializer, string line)
        {
            try
            {
                Dictionary<string, object> obj = serializer.Deserialize<Dictionary<string, object>>(line);
                if (obj == null) return null;
                MeetingChunkJob job = new MeetingChunkJob();
                job.Track = JsonUtil.GetString(obj, "track", "You");
                job.WavPath = JsonUtil.GetString(obj, "wav", "");
                job.CoreStartSample = JsonUtil.GetLong(obj, "cs", 0);
                job.CoreEndSample = JsonUtil.GetLong(obj, "ce", 0);
                job.ReadStartSample = JsonUtil.GetLong(obj, "rs", 0);
                job.ReadSampleCount = JsonUtil.GetInt(obj, "rc", 0);
                job.Contiguous = JsonUtil.GetInt(obj, "c", 0) != 0;
                return job;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void TryDeleteSpill()
        {
            try { if (File.Exists(spillPath)) File.Delete(spillPath); }
            catch (Exception) { }
        }
    }

    public enum MeetingSessionState
    {
        Idle,
        Recording,
        Finishing,
        Finished
    }

    // Coordinates dual-track local meeting recording (mic = You, WASAPI loopback = Them),
    // crash-safe WAV writing, per-track VAD chunking, disk-backed serialized local ASR queue,
    // and final Markdown/SRT/VTT rendering.
    public sealed class MeetingSession : IDisposable
    {
        public const string BluetoothHandsFreeWarning = "Bluetooth headset in call mode: audio quality limited";

        private readonly object stateLock = new object();
        private readonly object manifestLock = new object();
        private readonly MeetingOptions options;
        private readonly IMeetingTranscriber transcriber;

        private MeetingSessionState state = MeetingSessionState.Idle;
        private string folderPath;
        private string manifestPath;
        private string jsonlPath;
        private MeetingManifest manifest;
        private Stopwatch elapsedClock;

        private CrashSafeWavWriter micWav;
        private CrashSafeWavWriter systemWav;
        private MeetingChunker micChunker;
        private MeetingChunker systemChunker;
        private MeetingAudioStream micStream;
        private MeetingAudioStream systemStream;
        private DiskBackedChunkQueue queue;
        private Thread transcribeThread;

        private float lastYouLevel;
        private float lastThemLevel;
        private bool bluetoothWarned;
        private bool loopbackOpened;
        private bool silentLoopbackHintLogged;
        private string lastYouText = "";
        private string lastThemText = "";
        private bool disposed;

        public event Action<float, float> LevelsUpdated;
        public event Action<string> Warning;
        public event Action<string> Diagnostic;
        public event Action<int> Finishing;
        public event Action<MeetingManifest, string> Finished;

        public MeetingSession(MeetingOptions options, IMeetingTranscriber transcriber)
        {
            if (options == null) throw new ArgumentNullException("options");
            if (transcriber == null) throw new ArgumentNullException("transcriber");
            this.options = options;
            this.transcriber = transcriber;
        }

        public MeetingSessionState State
        {
            get { lock (stateLock) { return state; } }
        }

        public string FolderPath { get { return folderPath; } }
        public MeetingManifest Manifest { get { return manifest; } }

        public TimeSpan Elapsed
        {
            get
            {
                Stopwatch c = elapsedClock;
                return c == null ? TimeSpan.Zero : c.Elapsed;
            }
        }

        public int PendingChunks
        {
            get
            {
                DiskBackedChunkQueue q = queue;
                return q == null ? 0 : q.Count;
            }
        }

        public void Start()
        {
            lock (stateLock)
            {
                if (disposed) throw new ObjectDisposedException("MeetingSession");
                if (state != MeetingSessionState.Idle) throw new InvalidOperationException("Meeting session already started.");
                state = MeetingSessionState.Recording;
            }

            DateTime startUtc = DateTime.UtcNow;
            DateTime startLocal = startUtc.ToLocalTime();
            string rootDir = MeetingPaths.ResolveDirectory(options.MeetingsDirectory);
            folderPath = MeetingPaths.AllocateMeetingFolder(rootDir, startLocal);
            manifestPath = Path.Combine(folderPath, MeetingPaths.ManifestName);
            jsonlPath = Path.Combine(folderPath, MeetingPaths.TranscriptJsonlName);

            manifest = new MeetingManifest();
            manifest.Version = MeetingManifest.CurrentVersion;
            manifest.Id = Guid.NewGuid().ToString("N");
            manifest.Title = "Meeting " + startLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            manifest.StartUtc = startUtc;
            manifest.EndUtc = null;
            manifest.DurationMs = 0;
            manifest.Status = MeetingManifest.StatusRecording;
            manifest.RetentionDays = options.RetentionDays;
            SaveManifestSafe();

            string micPath = Path.Combine(folderPath, MeetingPaths.MicWavName);
            string sysPath = Path.Combine(folderPath, MeetingPaths.SystemWavName);
            micWav = new CrashSafeWavWriter(micPath, options.HeaderRewriteIntervalMs);
            systemWav = new CrashSafeWavWriter(sysPath, options.HeaderRewriteIntervalMs);
            micChunker = new MeetingChunker("You");
            systemChunker = new MeetingChunker("Them");
            queue = new DiskBackedChunkQueue(Path.Combine(folderPath, MeetingPaths.PendingQueueName), options.MaxInMemoryQueue);

            transcriber.Prewarm();

            transcribeThread = new Thread(TranscribeLoop);
            transcribeThread.IsBackground = true;
            transcribeThread.Name = "MeetingTranscriber";
            transcribeThread.Start();

            long anchorTicks = Stopwatch.GetTimestamp();
            elapsedClock = Stopwatch.StartNew();

            micStream = CreateStream(false, "You", anchorTicks, OnMicSamples);
            micStream.Level += delegate(float lvl) { UpdateLevels(lvl, true); };
            micStream.DeviceOpened += delegate(AudioEndpointInfo info) { OnDeviceOpened(false, info); };
            micStream.GapRecorded += delegate(long s, long e, string r) { OnGap("You", s, e, r); };
            micStream.Diagnostic += Log;

            systemStream = CreateStream(true, "Them", anchorTicks, OnSystemSamples);
            systemStream.Level += delegate(float lvl) { UpdateLevels(lvl, false); };
            systemStream.DeviceOpened += delegate(AudioEndpointInfo info) { OnDeviceOpened(true, info); };
            systemStream.GapRecorded += delegate(long s, long e, string r) { OnGap("Them", s, e, r); };
            systemStream.Diagnostic += Log;

            micStream.Start();
            systemStream.Start();
            Log("Meeting recording started in " + folderPath + ".");
        }

        // Stops capture and flushes final chunks, then finishes transcription backlog asynchronously.
        public void StopAsync()
        {
            lock (stateLock)
            {
                if (state != MeetingSessionState.Recording) return;
                state = MeetingSessionState.Finishing;
            }

            if (elapsedClock != null) elapsedClock.Stop();
            if (micStream != null) micStream.Stop(4000);
            if (systemStream != null) systemStream.Stop(4000);

            if (micWav != null) micWav.RewriteHeaderNow(true);
            if (systemWav != null) systemWav.RewriteHeaderNow(true);

            EnqueueSpec(micChunker != null ? micChunker.Flush() : null, micWav != null ? micWav.FilePath : "");
            EnqueueSpec(systemChunker != null ? systemChunker.Flush() : null, systemWav != null ? systemWav.FilePath : "");

            int remaining = queue != null ? queue.Count : 0;
            Log("Meeting recording stopped; finishing " + remaining + " pending chunk(s).");
            RaiseFinishing(remaining);

            if (queue != null) queue.Complete();
        }

        public bool StopAndWait(int timeoutMs)
        {
            StopAsync();
            Thread t = transcribeThread;
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                return t.Join(timeoutMs > 0 ? timeoutMs : 30000);
            }
            return true;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (State == MeetingSessionState.Recording)
            {
                StopAndWait(15000);
            }
            else if (State == MeetingSessionState.Finishing)
            {
                Thread t = transcribeThread;
                if (t != null && t.IsAlive && Thread.CurrentThread != t)
                {
                    try { t.Join(15000); }
                    catch (Exception) { }
                }
            }
            CleanupResources();
        }

        private MeetingAudioStream CreateStream(bool loopback, string label, long anchorTicks, Action<short[], int, int> onSamples)
        {
            Func<IAudioStreamBackend> factory = loopback ? options.LoopbackBackendFactory : options.MicBackendFactory;
            if (factory != null)
            {
                double freqMs = (double)Stopwatch.Frequency / 1000.0;
                return new MeetingAudioStream(
                    loopback,
                    label,
                    factory,
                    delegate
                    {
                        long d = Stopwatch.GetTimestamp() - anchorTicks;
                        return d > 0 ? (double)d / freqMs : 0.0;
                    },
                    MeetingAudioStream.StopwatchTicksToHns(anchorTicks),
                    onSamples);
            }
            return new MeetingAudioStream(loopback, label, anchorTicks, onSamples);
        }

        private void OnMicSamples(short[] samples, int offset, int count)
        {
            CrashSafeWavWriter wav = micWav;
            if (wav == null) return;
            wav.Write(samples, offset, count);
            List<MeetingChunkSpec> chunks = micChunker.Feed(samples, offset, count);
            if (chunks != null && chunks.Count > 0)
            {
                wav.FlushData();
                for (int i = 0; i < chunks.Count; i++) EnqueueSpec(chunks[i], wav.FilePath);
            }
            CheckSilentLoopbackHint();
        }

        private void OnSystemSamples(short[] samples, int offset, int count)
        {
            CrashSafeWavWriter wav = systemWav;
            if (wav == null) return;
            wav.Write(samples, offset, count);
            List<MeetingChunkSpec> chunks = systemChunker.Feed(samples, offset, count);
            if (chunks != null && chunks.Count > 0)
            {
                wav.FlushData();
                for (int i = 0; i < chunks.Count; i++) EnqueueSpec(chunks[i], wav.FilePath);
            }
        }

        private void EnqueueSpec(MeetingChunkSpec spec, string wavPath)
        {
            if (spec == null || spec.ReadSampleCount <= 0 || queue == null) return;
            MeetingChunkJob job = new MeetingChunkJob();
            job.Track = spec.Track;
            job.WavPath = wavPath;
            job.CoreStartSample = spec.CoreStartSample;
            job.CoreEndSample = spec.CoreEndSample;
            job.ReadStartSample = spec.ReadStartSample;
            job.ReadSampleCount = spec.ReadSampleCount;
            job.Contiguous = spec.ContiguousWithPrevious;
            queue.Enqueue(job);
        }

        private void TranscribeLoop()
        {
            try
            {
                MeetingChunkJob job;
                while (queue.TryDequeue(out job, 500))
                {
                    ProcessChunkJob(job);
                }
                FinalizeOutputs();
            }
            catch (Exception ex)
            {
                Log("Meeting transcription worker failed: " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                lock (stateLock)
                {
                    state = MeetingSessionState.Finished;
                }
                CleanupResources();
                RaiseFinished();
            }
        }

        private void ProcessChunkJob(MeetingChunkJob job)
        {
            if (job == null || job.ReadSampleCount <= 0) return;
            float[] pcm = CrashSafeWavWriter.ReadSamplesAsFloat(job.WavPath, job.ReadStartSample, job.ReadSampleCount);
            if (pcm.Length == 0 || !HasSound(pcm)) return;

            string[] vocab = null;
            if (options.VocabularyProvider != null)
            {
                try { vocab = options.VocabularyProvider(); }
                catch (Exception) { vocab = null; }
            }

            MeetingTranscribeOutcome outcome;
            try
            {
                outcome = transcriber.Transcribe(pcm, vocab);
            }
            catch (Exception ex)
            {
                Log("Meeting chunk transcription threw " + ex.GetType().Name + ".");
                return;
            }

            if (outcome == null || !outcome.Ok)
            {
                if (outcome != null && !string.IsNullOrEmpty(outcome.ErrorMessage))
                {
                    Log("Meeting chunk transcription failed (" + job.Track + " " + job.StartMs + " ms): " + outcome.ErrorMessage);
                }
                return;
            }

            if (!string.IsNullOrEmpty(outcome.ModelId))
            {
                lock (manifestLock)
                {
                    if (string.IsNullOrEmpty(manifest.Model)) manifest.Model = outcome.ModelId;
                }
            }

            string text = (outcome.Text ?? "").Trim();
            if (text.Length == 0) return;

            if (options.PostProcessText != null)
            {
                try { text = (options.PostProcessText(text) ?? "").Trim(); }
                catch (Exception) { }
            }
            if (text.Length == 0) return;

            bool isYou = string.Equals(job.Track, "You", StringComparison.OrdinalIgnoreCase);
            if (job.Contiguous)
            {
                string prev = isYou ? lastYouText : lastThemText;
                text = MeetingExporter.TrimOverlapPrefix(prev, text);
            }
            if (text.Length == 0) return;

            if (isYou) lastYouText = text;
            else lastThemText = text;

            TranscriptSegment seg = new TranscriptSegment(job.Track, job.StartMs, job.EndMs, text);
            try
            {
                MeetingTranscriptStore.AppendSegment(jsonlPath, seg);
            }
            catch (Exception ex)
            {
                Log("Could not append meeting transcript segment: " + ex.GetType().Name);
            }
        }

        private void FinalizeOutputs()
        {
            long micSamples = micWav != null ? micWav.SamplesWritten : 0;
            long sysSamples = systemWav != null ? systemWav.SamplesWritten : 0;
            long maxSamples = Math.Max(micSamples, sysSamples);
            long durationMs = maxSamples * 1000L / CrashSafeWavWriter.SampleRate;
            if (elapsedClock != null && durationMs == 0) durationMs = elapsedClock.ElapsedMilliseconds;

            lock (manifestLock)
            {
                manifest.EndUtc = DateTime.UtcNow;
                manifest.DurationMs = durationMs;
                manifest.Status = MeetingManifest.StatusFinished;
            }

            List<TranscriptSegment> segments = MeetingTranscriptStore.ReadSegments(jsonlPath);
            try
            {
                MeetingExporter.WriteAll(folderPath, manifest, segments, options.EchoDedup);
            }
            catch (Exception ex)
            {
                Log("Could not write meeting output files: " + ex.GetType().Name + ": " + ex.Message);
            }

            SaveManifestSafe();
            Log("Meeting finished (" + MeetingExporter.FormatHms(durationMs) + ", " + segments.Count + " raw segment(s)).");
        }

        private void OnDeviceOpened(bool loopback, AudioEndpointInfo info)
        {
            if (info == null) return;
            lock (manifestLock)
            {
                if (loopback)
                {
                    loopbackOpened = true;
                    if (!string.IsNullOrEmpty(info.FriendlyName)) manifest.SystemDevice = info.FriendlyName;
                }
                else
                {
                    if (!string.IsNullOrEmpty(info.FriendlyName)) manifest.MicDevice = info.FriendlyName;
                }
            }
            SaveManifestSafe();

            if (info.IsBluetoothHandsFree && !bluetoothWarned)
            {
                bluetoothWarned = true;
                Log("Warning: " + BluetoothHandsFreeWarning + " (" + info.FriendlyName + ").");
                RaiseWarning(BluetoothHandsFreeWarning);
            }
        }

        private void OnGap(string track, long startMs, long endMs, string reason)
        {
            lock (manifestLock)
            {
                MeetingGap gap = new MeetingGap();
                gap.Track = track;
                gap.StartMs = startMs;
                gap.EndMs = endMs;
                gap.Reason = reason ?? "interrupted";
                manifest.Gaps.Add(gap);
            }
            SaveManifestSafe();
        }

        private void CheckSilentLoopbackHint()
        {
            if (silentLoopbackHintLogged || !loopbackOpened) return;
            Stopwatch clock = elapsedClock;
            if (clock == null || clock.ElapsedMilliseconds < 60000) return;
            if (micChunker != null && micChunker.SpeechFramesTotal >= 30 && systemChunker != null && systemChunker.SpeechFramesTotal == 0)
            {
                silentLoopbackHintLogged = true;
                Log("Hint: System audio loopback has been silent for over 60 s while microphone heard speech (check exclusive mode or protected audio).");
            }
        }

        private void UpdateLevels(float value, bool isYou)
        {
            float you;
            float them;
            lock (stateLock)
            {
                if (isYou) lastYouLevel = value;
                else lastThemLevel = value;
                you = lastYouLevel;
                them = lastThemLevel;
            }
            Action<float, float> handler = LevelsUpdated;
            if (handler == null) return;
            try { handler(you, them); }
            catch (Exception) { }
        }

        private void SaveManifestSafe()
        {
            lock (manifestLock)
            {
                if (manifest == null || string.IsNullOrEmpty(manifestPath)) return;
                try { manifest.Save(manifestPath); }
                catch (Exception) { }
            }
        }

        private void CleanupResources()
        {
            if (micStream != null) { micStream.Dispose(); micStream = null; }
            if (systemStream != null) { systemStream.Dispose(); systemStream = null; }
            if (micWav != null) { micWav.Dispose(); micWav = null; }
            if (systemWav != null) { systemWav.Dispose(); systemWav = null; }
            if (queue != null) { queue.Dispose(); queue = null; }
        }

        internal static bool HasSound(float[] pcm)
        {
            if (pcm == null || pcm.Length == 0) return false;
            int step = 1600; // 100 ms window
            for (int start = 0; start < pcm.Length; start += step)
            {
                int count = Math.Min(step, pcm.Length - start);
                double sumSq = 0.0;
                for (int i = 0; i < count; i++)
                {
                    double v = pcm[start + i];
                    sumSq += v * v;
                }
                if (Math.Sqrt(sumSq / count) >= 0.0056) return true; // ~-45 dBFS
            }
            return false;
        }

        private void RaiseWarning(string message)
        {
            Action<string> handler = Warning;
            if (handler == null) return;
            try { handler(message); }
            catch (Exception) { }
        }

        private void RaiseFinishing(int remaining)
        {
            Action<int> handler = Finishing;
            if (handler == null) return;
            try { handler(remaining); }
            catch (Exception) { }
        }

        private void RaiseFinished()
        {
            Action<MeetingManifest, string> handler = Finished;
            if (handler == null) return;
            try { handler(manifest, folderPath); }
            catch (Exception) { }
        }

        private void Log(string message)
        {
            Action<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(message); }
            catch (Exception) { }
        }
    }
}
