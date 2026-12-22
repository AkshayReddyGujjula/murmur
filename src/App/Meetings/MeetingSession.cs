using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Murmur.App.Audio;

namespace Murmur.App.Meetings
{
    public sealed class MeetingTranscribeOutcome
    {
        public bool Ok;
        public string Text = "";
        public string ModelId = "";
        public string ErrorMessage = "";
        public bool MayWorkLater;      // failed for want of memory or because it was cancelled, not because of this audio
        public TranscriptWord[] Words;
    }

    public interface IMeetingTranscriber
    {
        bool IsReady(out string reason);
        void Prewarm();
        MeetingTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary);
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
        public string CaptureApp = "";     // exe when the Them track records one app only
        public string CaptureAppName = "";
        public Action<string, MeetingManifest> LabelSpeakers;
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
        internal int FailedTries;      // only of a job waiting to be tried again; never spilled
        internal string PreviousText;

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
        private readonly StringBuilder spillSb = new StringBuilder(200);
        private FileStream spillWriteStream;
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
                CloseSpillWriterLocked();
                Monitor.PulseAll(gate);
            }
            TryDeleteSpill();
        }

        private void CloseSpillWriterLocked()
        {
            if (spillWriteStream != null)
            {
                try { spillWriteStream.Dispose(); }
                catch (Exception) { }
                spillWriteStream = null;
            }
        }

        private void AppendSpillLocked(MeetingChunkJob job)
        {
            spillSb.Length = 0;
            spillSb.Append("{\"track\":");
            JsonUtil.AppendQuoted(spillSb, job.Track ?? "You");
            spillSb.Append(",\"wav\":");
            JsonUtil.AppendQuoted(spillSb, job.WavPath ?? "");
            spillSb.Append(",\"cs\":").Append(job.CoreStartSample.ToString(CultureInfo.InvariantCulture))
                   .Append(",\"ce\":").Append(job.CoreEndSample.ToString(CultureInfo.InvariantCulture))
                   .Append(",\"rs\":").Append(job.ReadStartSample.ToString(CultureInfo.InvariantCulture))
                   .Append(",\"rc\":").Append(job.ReadSampleCount.ToString(CultureInfo.InvariantCulture))
                   .Append(",\"c\":").Append(job.Contiguous ? "1" : "0")
                   .Append("}\n");
            byte[] bytes = Utf8NoBom.GetBytes(spillSb.ToString());
            if (spillWriteStream == null)
            {
                spillWriteStream = new FileStream(spillPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096);
            }
            spillWriteStream.Write(bytes, 0, bytes.Length);
        }

        private void RefillFromSpillLocked()
        {
            if (spillWriteStream != null)
            {
                spillWriteStream.Flush(false);
            }
            if (!File.Exists(spillPath))
            {
                spillCount = 0;
                spillReadOffset = 0;
                CloseSpillWriterLocked();
                return;
            }
            bool eof = false;
            using (FileStream fs = new FileStream(spillPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096))
            {
                if (spillReadOffset >= fs.Length)
                {
                    eof = true;
                }
                else
                {
                    fs.Position = spillReadOffset;
                    byte[] ioBuf = new byte[4096];
                    int bufPos = 0;
                    int bufLen = 0;
                    long filePosOfBufStart = spillReadOffset;
                    byte[] lineBuf = new byte[256];
                    while (memory.Count < maxInMemory)
                    {
                        string line = ReadUtf8LineBuffered(fs, ioBuf, ref bufPos, ref bufLen, ref filePosOfBufStart, ref lineBuf);
                        if (line == null)
                        {
                            eof = true;
                            break;
                        }
                        MeetingChunkJob parsed = JsonUtil.TryParseChunkJob(line);
                        if (parsed != null)
                        {
                            memory.Enqueue(parsed);
                            if (memory.Count > peakInMemory) peakInMemory = memory.Count;
                            if (spillCount > 0) spillCount--;
                        }
                    }
                    spillReadOffset = filePosOfBufStart + bufPos;
                    if (spillReadOffset >= fs.Length) eof = true;
                }
            }
            if (eof)
            {
                spillCount = 0;
                CloseSpillWriterLocked();
                TryDeleteSpill();
                // If the delete failed (a scanner or indexer holding the file), new spills append
                // after the consumed lines, so the next refill must start at the current end.
                spillReadOffset = SpillLengthOrZero();
            }
        }

        private static string ReadUtf8LineBuffered(
            FileStream fs,
            byte[] ioBuf,
            ref int bufPos,
            ref int bufLen,
            ref long filePosOfBufStart,
            ref byte[] lineBuf)
        {
            int lineLen = 0;
            while (true)
            {
                if (bufPos >= bufLen)
                {
                    filePosOfBufStart = fs.Position;
                    bufPos = 0;
                    bufLen = fs.Read(ioBuf, 0, ioBuf.Length);
                    if (bufLen <= 0)
                    {
                        return lineLen == 0 ? null : Utf8NoBom.GetString(lineBuf, 0, lineLen);
                    }
                }
                int scan = bufPos;
                while (scan < bufLen && ioBuf[scan] != (byte)'\n') scan++;
                int chunk = scan - bufPos;
                if (chunk > 0)
                {
                    int needed = lineLen + chunk;
                    if (needed > lineBuf.Length)
                    {
                        int nextCap = lineBuf.Length * 2;
                        while (nextCap < needed) nextCap *= 2;
                        byte[] grown = new byte[nextCap];
                        Buffer.BlockCopy(lineBuf, 0, grown, 0, lineLen);
                        lineBuf = grown;
                    }
                    Buffer.BlockCopy(ioBuf, bufPos, lineBuf, lineLen, chunk);
                    lineLen += chunk;
                }
                if (scan < bufLen)
                {
                    bufPos = scan + 1;
                    if (lineLen > 0 && lineBuf[lineLen - 1] == (byte)'\r') lineLen--;
                    return Utf8NoBom.GetString(lineBuf, 0, lineLen);
                }
                bufPos = bufLen;
            }
        }

        private void TryDeleteSpill()
        {
            try { if (File.Exists(spillPath)) File.Delete(spillPath); }
            catch (Exception) { }
        }

        private long SpillLengthOrZero()
        {
            try
            {
                FileInfo info = new FileInfo(spillPath);
                return info.Exists ? info.Length : 0;
            }
            catch (Exception) { return 0; }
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
        public const string AudioNotSavedWarning = "Meeting audio could not be saved. Check free disk space.";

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
        private bool audioSaveWarned;
        private bool loopbackOpened;
        private bool silentLoopbackHintLogged;
        private int loopbackHintCounter;
        private string lastYouText = "";
        private string lastThemText = "";
        private bool disposed;

        // Pieces whose transcription failed. Their audio is safe in the WAV, so they are tried again when
        // the engine works again, and at the end of the meeting. Until then each has a gap in the manifest,
        // which is also how the recovery after a crash finds them. Transcriber thread only.
        internal const int MaxTriesPerPiece = 6;
        internal const int FailuresPerRound = 3;    // a round gives up after this many failures in a row
        internal int[] FinalRetryDelaysMs = { 0, 5000, 15000, 40000 };
        private readonly List<MeetingChunkJob> failedJobs = new List<MeetingChunkJob>();
        private readonly List<TranscriptSegment> unsaved = new List<TranscriptSegment>(); // could not be written to the JSONL yet
        private readonly ManualResetEvent closing = new ManualResetEvent(false);

        public event Action<float, float> LevelsUpdated;
        public event Action<string> Warning;
        public event Action OtherSideSilent; // once per meeting: the microphone heard speech, the call was silent for a minute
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
        public long NotTranscribedMs { get; private set; }  // set when Finished is raised
        public bool ExportFailed { get; private set; }      // the exports are missing; the next start of Murmur writes them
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
            if (!string.IsNullOrEmpty(options.CaptureApp))
            {
                manifest.CaptureMode = MeetingManifest.CaptureAppOnly;
                manifest.CaptureApp = options.CaptureApp;
                manifest.CaptureAppName = options.CaptureAppName ?? "";
            }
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

        // Returns at once: a stuck audio driver can hold the capture threads for seconds, and the caller is the UI thread.
        public void StopAsync()
        {
            lock (stateLock)
            {
                if (state != MeetingSessionState.Recording) return;
                state = MeetingSessionState.Finishing;
            }

            if (elapsedClock != null) elapsedClock.Stop();
            DiskBackedChunkQueue pieces = queue;   // Dispose clears the field; null when Start failed early
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { StopCapture(); }
                catch (Exception error) { Log("Stopping the meeting capture failed: " + error.GetType().Name + "."); }
                finally { if (pieces != null) pieces.Complete(); }
            });
        }

        // Stops capture and queues the last pieces.
        private void StopCapture()
        {
            if (micStream != null) micStream.Stop(4000);
            if (systemStream != null) systemStream.Stop(4000);

            foreach (CrashSafeWavWriter wav in new[] { micWav, systemWav })
            {
                if (wav == null) continue;
                // A full disk or a removed drive must not keep the meeting from finishing.
                try { wav.RewriteHeaderNow(true); }
                catch (Exception error) { Log("Warning: a meeting recording could not be completed on disk (" + error.GetType().Name + ")."); }
            }

            EnqueueSpec(micChunker != null ? micChunker.Flush() : null, micWav != null ? micWav.FilePath : "");
            EnqueueSpec(systemChunker != null ? systemChunker.Flush() : null, systemWav != null ? systemWav.FilePath : "");

            int remaining = queue != null ? queue.Count : 0;
            Log("Meeting recording stopped; finishing " + remaining + " pending chunk(s).");
            RaiseFinishing(remaining);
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
            closing.Set();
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
            if (wav == null || !SaveSamples(wav, samples, offset, count)) return;
            List<MeetingChunkSpec> chunks = micChunker.Feed(samples, offset, count);
            if (chunks != null && chunks.Count > 0)
            {
                wav.FlushData();
                for (int i = 0; i < chunks.Count; i++) EnqueueSpec(chunks[i], wav.FilePath);
            }
            if (!silentLoopbackHintLogged && ++loopbackHintCounter >= 100)
            {
                loopbackHintCounter = 0;
                CheckSilentLoopbackHint();
            }
        }

        private void OnSystemSamples(short[] samples, int offset, int count)
        {
            CrashSafeWavWriter wav = systemWav;
            if (wav == null || !SaveSamples(wav, samples, offset, count)) return;
            List<MeetingChunkSpec> chunks = systemChunker.Feed(samples, offset, count);
            if (chunks != null && chunks.Count > 0)
            {
                wav.FlushData();
                for (int i = 0; i < chunks.Count; i++) EnqueueSpec(chunks[i], wav.FilePath);
            }
        }

        // The capture stream swallows exceptions from its sample handler, so a failed write (disk
        // full) is reported here, once per meeting.
        private bool SaveSamples(CrashSafeWavWriter wav, short[] samples, int offset, int count)
        {
            try
            {
                wav.Write(samples, offset, count);
                return true;
            }
            catch (Exception error)
            {
                if (!audioSaveWarned)
                {
                    audioSaveWarned = true;
                    Log("Warning: " + AudioNotSavedWarning + " (" + error.GetType().Name + ").");
                    RaiseWarning(AudioNotSavedWarning);
                }
                return false;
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
            DiskBackedChunkQueue pieces = queue;
            try
            {
                MeetingChunkJob job;
                // Wait indefinitely: TryDequeue returns false only once Complete()/Dispose() has
                // drained the queue (a timed wait would end the meeting during any quiet stretch).
                while (pieces.TryDequeue(out job, Timeout.Infinite))
                {
                    if (ProcessChunkJob(job) && failedJobs.Count > 0 && pieces.Count == 0) RetryFailedJobs(MaxTriesPerPiece - 1);
                }
                if (disposed && queue == null)
                {
                    // Dispose gave up waiting and dropped the queue. The manifest on disk still says "recording",
                    // so the next start of Murmur transcribes the rest.
                    ExportFailed = true;
                    Log("Murmur closed before the meeting was transcribed; the next start finishes it.");
                    return;
                }
                for (int i = 0; i < FinalRetryDelaysMs.Length && failedJobs.Count > 0; i++)
                {
                    if (closing.WaitOne(FinalRetryDelaysMs[i])) break;
                    RetryFailedJobs(MaxTriesPerPiece);
                }
                FinalizeOutputs();
            }
            catch (Exception ex)
            {
                ExportFailed = true;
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

        // One round over the failed pieces, oldest first. While the engine is down it ends after a few failures.
        private void RetryFailedJobs(int maxTries)
        {
            int failuresInARow = 0;
            foreach (MeetingChunkJob job in failedJobs.ToArray())
            {
                if (failuresInARow >= FailuresPerRound || closing.WaitOne(0)) return;
                if (job.FailedTries >= maxTries) continue;
                failuresInARow = ProcessChunkJob(job) ? 0 : failuresInARow + 1;
            }
        }

        // False when the piece failed and waits in failedJobs.
        private bool ProcessChunkJob(MeetingChunkJob job)
        {
            if (job == null || job.ReadSampleCount <= 0) return true;
            bool mayWorkLater = true;
            try
            {
                if (TranscribeJob(job, out mayWorkLater))
                {
                    if (failedJobs.Remove(job)) SetNotTranscribed(job, false);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Log("Meeting chunk transcription threw " + ex.GetType().Name + ".");
            }
            // A piece the engine itself cannot take gets one more try at the end: more could mark a
            // working GPU as bad.
            job.FailedTries = mayWorkLater ? job.FailedTries + 1 : Math.Max(job.FailedTries + 1, MaxTriesPerPiece - 1);
            if (!failedJobs.Contains(job))
            {
                failedJobs.Add(job);
                SetNotTranscribed(job, true);
            }
            return false;
        }

        private void SetNotTranscribed(MeetingChunkJob job, bool missing)
        {
            lock (manifestLock)
            {
                manifest.Gaps.RemoveAll(delegate(MeetingGap g)
                {
                    return g.IsNotTranscribed && g.Track == job.Track && g.StartMs == job.StartMs;
                });
                if (missing)
                    manifest.Gaps.Add(new MeetingGap { Track = job.Track, StartMs = job.StartMs, EndMs = job.EndMs, Reason = MeetingGap.NotTranscribed });
            }
            SaveManifestSafe();
        }

        private bool TranscribeJob(MeetingChunkJob job, out bool mayWorkLater)
        {
            mayWorkLater = true;
            bool isYou = string.Equals(job.Track, "You", StringComparison.OrdinalIgnoreCase);
            // The words before this piece, kept for a later try. The next piece must not be compared with them.
            bool late = job.PreviousText != null;
            if (!late)
            {
                job.PreviousText = isYou ? lastYouText : lastThemText;
                if (isYou) lastYouText = "";
                else lastThemText = "";
            }

            short[] pcm = CrashSafeWavWriter.ReadSamplesAsInt16(job.WavPath, job.ReadStartSample, job.ReadSampleCount);
            if (pcm.Length == 0)
            {
                Log("Meeting chunk could not be read (" + job.Track + " " + job.StartMs + " ms).");
                return false;
            }

            string[] vocab = null;
            if (options.VocabularyProvider != null)
            {
                try { vocab = options.VocabularyProvider(); }
                catch (Exception) { vocab = null; }
            }

            MeetingTranscribeOutcome outcome = transcriber.Transcribe(pcm, vocab);
            if (outcome == null || !outcome.Ok)
            {
                mayWorkLater = outcome != null && outcome.MayWorkLater;
                if (outcome != null && !string.IsNullOrEmpty(outcome.ErrorMessage))
                {
                    Log("Meeting chunk transcription failed (" + job.Track + " " + job.StartMs + " ms): " + outcome.ErrorMessage);
                }
                return false;
            }

            if (!string.IsNullOrEmpty(outcome.ModelId))
            {
                lock (manifestLock)
                {
                    if (string.IsNullOrEmpty(manifest.Model)) manifest.Model = outcome.ModelId;
                }
            }

            string text = (outcome.Text ?? "").Trim();
            if (text.Length == 0) return true;

            if (options.PostProcessText != null)
            {
                try { text = (options.PostProcessText(text) ?? "").Trim(); }
                catch (Exception) { }
            }
            if (job.Contiguous) text = MeetingExporter.TrimOverlapPrefix(job.PreviousText, text);
            if (text.Length == 0) return true;

            if (!late)
            {
                if (isYou) lastYouText = text;
                else lastThemText = text;
            }

            unsaved.AddRange(TranscriptLines.Split(new TranscriptSegment(job.Track, job.StartMs, job.EndMs, text), outcome.Words,
                job.ReadStartSample * 1000L / CrashSafeWavWriter.SampleRate, !isYou && options.LabelSpeakers != null));
            SaveSegments();
            return true;
        }

        // What cannot be written now (disk full, file held by a scanner) is written with the next piece.
        private void SaveSegments()
        {
            try
            {
                while (unsaved.Count > 0)
                {
                    MeetingTranscriptStore.AppendSegment(jsonlPath, unsaved[0]);
                    unsaved.RemoveAt(0);
                }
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

            foreach (MeetingGap gap in manifest.Gaps)
                if (gap.IsNotTranscribed) NotTranscribedMs += gap.EndMs - gap.StartMs;
            SaveSegments();
            List<TranscriptSegment> segments = null;
            for (int attempt = 1; segments == null; attempt++)
            {
                try
                {
                    List<TranscriptSegment> read = MeetingTranscriptStore.ReadSegments(jsonlPath);
                    read.AddRange(unsaved);
                    MeetingExporter.WriteAll(folderPath, manifest, read, options.EchoDedup);
                    segments = read;
                }
                catch (Exception ex)
                {
                    Log("Could not write meeting output files: " + ex.GetType().Name + ": " + ex.Message);
                    if (attempt < 3 && !closing.WaitOne(1000)) continue;
                    // The manifest on disk still says "recording", so the next start of Murmur finishes this meeting.
                    ExportFailed = true;
                    return;
                }
            }
            // Murmur is closing with pieces left to try: the next start tries them once more.
            if (NotTranscribedMs > 0 && disposed) return;

            if (options.LabelSpeakers != null && systemWav != null) systemWav.Dispose();
            SaveManifestSafe();
            if (options.LabelSpeakers != null)
            {
                try
                {
                    options.LabelSpeakers(folderPath, manifest);
                }
                catch (Exception ex) { Log("Could not label meeting speakers: " + ex.GetType().Name + ": " + ex.Message); }
            }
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
                    string appExe;
                    if (manifest.CaptureMode == MeetingManifest.CaptureAppOnly && manifest.CaptureSwitchedMs < 0
                        && !ProcessLoopbackNative.TryParseDeviceId(info.DeviceId, out appExe))
                    {
                        manifest.CaptureSwitchedMs = (long)Elapsed.TotalMilliseconds;
                    }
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
                Action handler = OtherSideSilent;
                if (handler == null) return;
                try { handler(); }
                catch (Exception) { }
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
            DiskBackedChunkQueue pieces = queue;
            queue = null;   // first, so the transcriber thread can tell a dropped queue from an empty one
            if (pieces != null) pieces.Dispose();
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
