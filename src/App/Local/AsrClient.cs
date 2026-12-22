using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Murmur.App.Local
{
    public sealed class AsrClientOptions
    {
        public string WorkerPath;                                   // Murmur.exe (or a test host)
        public string[] WorkerArguments = new[] { "--asr-worker" };  // the pipe name is appended
        public string RuntimeDirectory;                             // absolute transcribe.cpp runtime directory
        public int ConnectTimeoutMs = 15000;
        public int LoadTimeoutMs = 180000;
        public int MinTranscribeTimeoutMs = 10000;
        public double TranscribeTimeoutPerAudioSecond = 3.0;        // hang = no reply within max(10 s, 3 x audio)
        public int ControlTimeoutMs = 5000;
        public TimeSpan IdleUnload = TimeSpan.FromMinutes(5);
        public int IdleCheckMs = 30000;
    }

    public sealed class AsrIdlePolicy
    {
        private DateTime last;
        public AsrIdlePolicy(TimeSpan limit, DateTime now) { Limit = limit; last = now; }
        public TimeSpan Limit { get; private set; }
        public void Touch(DateTime now) { if (now > last) last = now; }
        public bool Expired(DateTime now) { return Limit > TimeSpan.Zero && now - last >= Limit; }
    }

    // Owns the --asr-worker process. Every public call returns a structured result and never throws.
    public sealed partial class AsrClient : IDisposable
    {
        private readonly AsrClientOptions options;
        private readonly object requestLock = new object();
        private readonly object writeLock = new object();
        private readonly AsrIdlePolicy idle;
        private readonly Timer idleTimer;
        private Worker worker;
        private AsrLoadRequest lastLoad;
        private bool modelLoaded;
        private bool workerRejected;   // the last request failed with a well-formed ErrorReply (worker still serving)
        private long nextId;
        private int workerGeneration;
        private long activeId;
        private long activePreviewId;
        private bool disposed;
        private string lastClientStreamCommitted = "";   // last committed text reconstructed from the wire
        private bool streamInvalidated;   // a delta-base mismatch poisoned the reconstructed base; feeds are rejected until StreamBegin/StreamReset

        private sealed class Worker
        {
            internal Process Process;
            internal NamedPipeServerStream Pipe;
            internal BlockingCollection<Frame> Replies = new BlockingCollection<Frame>();
        }

        private static readonly Frame Ended = new Frame(0, null);

        public AsrClient(AsrClientOptions options)
        {
            this.options = options;
            idle = new AsrIdlePolicy(options.IdleUnload, DateTime.UtcNow);
            // Armed only while a worker process is running so idle clients cause zero timer wakeups.
            idleTimer = new Timer(OnIdleTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        public int WorkerProcessId
        {
            get { Worker w = worker; try { return w == null ? 0 : w.Process.Id; } catch (InvalidOperationException) { return 0; } }
        }

        // Incremented on every worker spawn; callers cache per-process state (e.g. Vulkan
        // shader warm-up) against it so a restarted worker is never mistaken for the old one.
        public int WorkerGeneration { get { return workerGeneration; } }

        private ulong NextRequestId() { return (ulong)Interlocked.Increment(ref nextId); }

        public bool IsRunning { get { Worker w = worker; return w != null && !HasExited(w.Process); } }
        // False once the worker has said that its model is gone.
        internal bool ModelLoaded { get { return Volatile.Read(ref modelLoaded); } }
        public AsrLoadRequest LastLoad { get { return lastLoad; } }

        public AsrLoadResult Load(AsrLoadRequest request)
        {
            lock (requestLock)
            {
                Touch();
                AsrLoadResult result = LoadCore(request);
                if (result.Error == AsrError.BackendLocked)
                {
                    // The backend set is fixed per process (e.g. CPU-only then Vulkan): start a fresh worker.
                    Kill();
                    result = LoadCore(request);
                }
                Touch();
                return result;
            }
        }

        // Starts the worker and loads the model in the background (e.g. when a take starts).
        public void Prewarm(AsrLoadRequest request)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                lock (requestLock)
                {
                    if (modelLoaded && IsRunning && request.SameAs(lastLoad)) { Touch(); return; }
                }
                Load(request);
            });
        }

        public AsrTranscription Transcribe(float[] pcm16k, string[] vocabulary)
        {
            return Transcribe(pcm16k, vocabulary, AsrStyle.Clean, AsrTimestamps.None, false);
        }

        // Per-run style/timestamps: applied to this transcription only, never reloads the model.
        public AsrTranscription Transcribe(float[] pcm16k, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps)
        {
            return Transcribe(pcm16k, vocabulary, style, timestamps, true);
        }

        private AsrTranscription Transcribe(float[] pcm16k, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps, bool hasOverrides)
        {
            float[] pcm = pcm16k;
            int count = pcm == null ? 0 : pcm.Length;
            return TranscribeCoreRequest(delegate(ulong rid)
            {
                TranscribeRequest request = new TranscribeRequest();
                request.Id = rid;
                request.Pcm = pcm == null ? new float[0] : FiniteSamples(pcm);
                // Int16 wire format by default: halves pipe bytes/LOH and the worker skips its NaN scan.
                request.WireFormat = AsrPcmFormat.Int16;
                request.Vocabulary = vocabulary ?? new string[0];
                request.HasOverrides = hasOverrides;
                request.Style = style;
                request.Timestamps = timestamps;
                return request;
            }, count);
        }

        // Direct Int16 transcription: samples travel as Int16 with no float[] materialized.
        public AsrTranscription Transcribe(short[] pcm16, int offset, int count, string[] vocabulary)
        {
            return Transcribe(pcm16, offset, count, vocabulary, AsrStyle.Clean, AsrTimestamps.None, false);
        }

        public AsrTranscription Transcribe(short[] pcm16, int offset, int count, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps)
        {
            return Transcribe(pcm16, offset, count, vocabulary, style, timestamps, true);
        }

        private AsrTranscription Transcribe(short[] pcm16, int offset, int count, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps, bool hasOverrides)
        {
            return TranscribeCoreRequest(delegate(ulong rid)
            {
                TranscribeRequest request = new TranscribeRequest();
                request.Id = rid;
                request.Pcm16 = pcm16;
                request.Pcm16Offset = offset;
                request.Pcm16Count = count;
                request.WireFormat = AsrPcmFormat.Int16;
                request.Vocabulary = vocabulary ?? new string[0];
                request.HasOverrides = hasOverrides;
                request.Style = style;
                request.Timestamps = timestamps;
                return request;
            }, count);
        }

        // Zero-copy segment transcription: the writer's short[] slices stream straight to the pipe.
        public AsrTranscription Transcribe(Int16SegmentWriter segments, int sampleCount, string[] vocabulary)
        {
            return Transcribe(segments, sampleCount, vocabulary, AsrStyle.Clean, AsrTimestamps.None, false);
        }

        public AsrTranscription Transcribe(Int16SegmentWriter segments, int sampleCount, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps)
        {
            return Transcribe(segments, sampleCount, vocabulary, style, timestamps, true);
        }

        private AsrTranscription Transcribe(Int16SegmentWriter segments, int sampleCount, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps, bool hasOverrides)
        {
            return TranscribeCoreRequest(delegate(ulong rid)
            {
                TranscribeRequest request = new TranscribeRequest();
                request.Id = rid;
                request.Pcm16Segments = segments;
                request.Pcm16SegmentSampleCount = sampleCount;
                request.WireFormat = AsrPcmFormat.Int16;
                request.Vocabulary = vocabulary ?? new string[0];
                request.HasOverrides = hasOverrides;
                request.Style = style;
                request.Timestamps = timestamps;
                return request;
            }, sampleCount);
        }

        public AsrTranscription TranscribeInt16(short[] pcm16, int offset, int count, string[] vocabulary)
        {
            return Transcribe(pcm16, offset, count, vocabulary);
        }

        public AsrTranscription TranscribeInt16(short[] pcm16, int offset, int count, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps)
        {
            return Transcribe(pcm16, offset, count, vocabulary, style, timestamps);
        }

        public AsrTranscription TranscribeInt16(Int16SegmentWriter segments, int sampleCount, string[] vocabulary)
        {
            return Transcribe(segments, sampleCount, vocabulary);
        }

        public AsrTranscription TranscribeInt16(Int16SegmentWriter segments, int sampleCount, string[] vocabulary, AsrStyle style, AsrTimestamps timestamps)
        {
            return Transcribe(segments, sampleCount, vocabulary, style, timestamps);
        }

        // Sends a caller-built request (float, Int16 array, or segment source) under a fresh id.
        public AsrTranscription Transcribe(TranscribeRequest request)
        {
            if (request == null) return AsrTranscription.Failure(0, AsrError.BadAudio, "Audio is empty or longer than 10 minutes.");
            int count;
            try { count = request.WireSampleCount(); }
            catch (ProtocolException error) { return AsrTranscription.Failure(0, AsrError.Protocol, error.Message); }
            TranscribeRequest template = request;
            return TranscribeCoreRequest(delegate(ulong rid)
            {
                TranscribeRequest copy = new TranscribeRequest();
                copy.Id = rid;
                copy.Pcm = template.Pcm == null ? null : FiniteSamples(template.Pcm);
                copy.Pcm16 = template.Pcm16;
                copy.Pcm16Offset = template.Pcm16Offset;
                copy.Pcm16Count = template.Pcm16Count;
                copy.Pcm16Segments = template.Pcm16Segments;
                copy.Pcm16SegmentSampleCount = template.Pcm16SegmentSampleCount;
                copy.WireFormat = template.WireFormat;
                copy.Vocabulary = template.Vocabulary ?? new string[0];
                copy.HasOverrides = template.HasOverrides;
                copy.Style = template.Style;
                copy.Timestamps = template.Timestamps;
                return copy;
            }, count);
        }

        private AsrTranscription TranscribeCoreRequest(Func<ulong, TranscribeRequest> makeRequest, int sampleCount)
        {
            // Abort any in-flight preview immediately before waiting for requestLock so key-up is never delayed.
            CancelPreview();
            Stopwatch clock = Stopwatch.StartNew();
            lock (requestLock)
            {
                Touch();
                AsrTranscription result;
                if (sampleCount <= 0 || sampleCount > TranscribeRequest.MaxSamples)
                    result = AsrTranscription.Failure(0, AsrError.BadAudio, "Audio is empty or longer than 10 minutes.");
                else if (lastLoad == null)
                    result = AsrTranscription.Failure(0, AsrError.NotLoaded, "Call Load first.");
                else
                {
                    result = TranscribeOnceRequest(makeRequest, sampleCount);
                    // The worker dropped its model while idle (low system RAM): the next request reloads it.
                    if (result.Error == AsrError.NotLoaded) result = TranscribeOnceRequest(makeRequest, sampleCount);
                    // A payload the worker rejected with an ErrorReply would be rejected again: no restart.
                    if (result.Error == AsrError.Timeout || result.Error == AsrError.WorkerCrashed
                        || (result.Error == AsrError.Protocol && !workerRejected))
                    {
                        Kill();
                        AsrTranscription retry = TranscribeOnceRequest(makeRequest, sampleCount);
                        retry.Restarted = true;
                        if (!retry.Ok) retry.Message = "After one restart: " + retry.Message;
                        result = retry;
                    }
                }
                Touch();
                result.TotalMs = clock.Elapsed.TotalMilliseconds;
                return result;
            }
        }

        // The worker rejects NaN/infinity as a protocol error; a glitching capture device should
        // cost a click, not the take. Copies only when a sample needs replacing.
        internal static float[] FiniteSamples(float[] pcm)
        {
            float[] clean = null;
            for (int i = 0; i < pcm.Length; i++)
            {
                if (!Single.IsNaN(pcm[i]) && !Single.IsInfinity(pcm[i])) continue;
                if (clean == null) clean = (float[])pcm.Clone();
                clean[i] = 0f;
            }
            return clean ?? pcm;
        }

        // Runs a rolling-window preview on the worker's dedicated preview session. Never restarts
        // the worker and never blocks behind Prewarm or final Transcribe (returns Cancelled if busy).
        public AsrPreviewResult Preview(float[] pcm16k, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            int count = pcm16k == null ? 0 : pcm16k.Length;
            if (count == 0 || count > PreviewRequest.MaxSamples)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.BadAudio, "Preview audio is empty or longer than 30 s.");
            if (styleOverride > 2)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.Protocol, "Invalid preview style override.");
            PreviewRequest request = new PreviewRequest();
            request.Revision = revision;
            request.WindowStartMs = windowStartMs;
            request.Pcm = FiniteSamples(pcm16k);
            request.WireFormat = AsrPcmFormat.Int16;
            request.Vocabulary = vocabulary ?? new string[0];
            request.BypassVad = bypassVad;
            request.StyleOverride = styleOverride;
            return PreviewCore(request, timeoutMs, cancellation);
        }

        // Direct Int16 preview: samples travel as Int16 with no float[] materialized.
        public AsrPreviewResult Preview(short[] pcm16, int offset, int count, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            if (pcm16 == null || offset < 0 || count <= 0 || offset > pcm16.Length || count > pcm16.Length - offset
                || count > PreviewRequest.MaxSamples)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.BadAudio, "Preview audio is empty or longer than 30 s.");
            if (styleOverride > 2)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.Protocol, "Invalid preview style override.");
            PreviewRequest request = new PreviewRequest();
            request.Revision = revision;
            request.WindowStartMs = windowStartMs;
            request.Pcm16 = pcm16;
            request.Pcm16Offset = offset;
            request.Pcm16Count = count;
            request.WireFormat = AsrPcmFormat.Int16;
            request.Vocabulary = vocabulary ?? new string[0];
            request.BypassVad = bypassVad;
            request.StyleOverride = styleOverride;
            return PreviewCore(request, timeoutMs, cancellation);
        }

        // Zero-copy segment preview: the writer's short[] slices stream straight to the pipe.
        public AsrPreviewResult Preview(Int16SegmentWriter segments, int sampleCount, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            if (segments == null || sampleCount <= 0 || sampleCount > PreviewRequest.MaxSamples)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.BadAudio, "Preview audio is empty or longer than 30 s.");
            if (styleOverride > 2)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.Protocol, "Invalid preview style override.");
            PreviewRequest request = new PreviewRequest();
            request.Revision = revision;
            request.WindowStartMs = windowStartMs;
            request.Pcm16Segments = segments;
            request.Pcm16SegmentSampleCount = sampleCount;
            request.WireFormat = AsrPcmFormat.Int16;
            request.Vocabulary = vocabulary ?? new string[0];
            request.BypassVad = bypassVad;
            request.StyleOverride = styleOverride;
            return PreviewCore(request, timeoutMs, cancellation);
        }

        public AsrPreviewResult PreviewInt16(short[] pcm16, int offset, int count, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            return Preview(pcm16, offset, count, windowStartMs, revision, vocabulary, timeoutMs, cancellation, bypassVad, styleOverride);
        }

        public AsrPreviewResult PreviewInt16(Int16SegmentWriter segments, int sampleCount, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            return Preview(segments, sampleCount, windowStartMs, revision, vocabulary, timeoutMs, cancellation, bypassVad, styleOverride);
        }

        // Sends a caller-built request (float, Int16 array, or segment source) under a fresh id.
        public AsrPreviewResult Preview(PreviewRequest request, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken))
        {
            if (request == null)
                return AsrPreviewResult.Failure(0, 0, 0, AsrError.BadAudio, "Preview audio is empty or longer than 30 s.");
            int count;
            try { count = request.WireSampleCount(); }
            catch (ProtocolException error) { return AsrPreviewResult.Failure(0, request.Revision, request.WindowStartMs, AsrError.Protocol, error.Message); }
            if (count <= 0 || count > PreviewRequest.MaxSamples)
                return AsrPreviewResult.Failure(0, request.Revision, request.WindowStartMs, AsrError.BadAudio, "Preview audio is empty or longer than 30 s.");
            if (request.StyleOverride > 2)
                return AsrPreviewResult.Failure(0, request.Revision, request.WindowStartMs, AsrError.Protocol, "Invalid preview style override.");
            PreviewRequest copy = new PreviewRequest();
            copy.Revision = request.Revision;
            copy.WindowStartMs = request.WindowStartMs;
            copy.Pcm = request.Pcm == null ? null : FiniteSamples(request.Pcm);
            copy.Pcm16 = request.Pcm16;
            copy.Pcm16Offset = request.Pcm16Offset;
            copy.Pcm16Count = request.Pcm16Count;
            copy.Pcm16Segments = request.Pcm16Segments;
            copy.Pcm16SegmentSampleCount = request.Pcm16SegmentSampleCount;
            copy.WireFormat = request.WireFormat;
            copy.Vocabulary = request.Vocabulary ?? new string[0];
            copy.BypassVad = request.BypassVad;
            copy.StyleOverride = request.StyleOverride;
            return PreviewCore(copy, timeoutMs, cancellation);
        }

        private AsrPreviewResult PreviewCore(PreviewRequest request, int timeoutMs, CancellationToken cancellation)
        {
            ulong revision = request.Revision;
            long windowStartMs = request.WindowStartMs;
            if (!Monitor.TryEnter(requestLock, 0))
            {
                AsrPreviewResult busy = AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.Cancelled, "Engine busy.");
                busy.Aborted = true;
                return busy;
            }
            try
            {
                if (disposed || !modelLoaded || !IsRunning)
                    return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.NotLoaded, "Model is not loaded.");
                Touch();
                ulong id = (ulong)Interlocked.Increment(ref nextId);
                request.Id = id;
                int effectiveTimeout = timeoutMs > 0 ? timeoutMs : 8000;
                Frame reply;
                string message;
                AsrError error;
                try
                {
                    error = RequestStreamed(delegate(Stream pipe)
                    {
                        // Publish before checking cancellation so key-up either sees this ID
                        // or this write sees the cancelled take, even if the thread queued late.
                        Interlocked.Exchange(ref activePreviewId, (long)id);
                        if (cancellation.IsCancellationRequested)
                        {
                            Interlocked.Exchange(ref activePreviewId, 0);
                            cancellation.ThrowIfCancellationRequested();
                        }
                        request.WriteTo(pipe);
                    }, MessageType.PreviewReply, effectiveTimeout, true, out reply, out message);
                }
                catch (OperationCanceledException)
                {
                    AsrPreviewResult cancelled = AsrPreviewResult.Failure(id, revision, windowStartMs, AsrError.Cancelled, "Take ended.");
                    cancelled.Aborted = true;
                    return cancelled;
                }
                catch (ProtocolException e)
                {
                    // A broken segment writer desyncs the pipe: kill the worker, never throw.
                    Kill();
                    return AsrPreviewResult.Failure(id, revision, windowStartMs, AsrError.Protocol, e.Message);
                }
                finally { Interlocked.Exchange(ref activePreviewId, 0); }
                Touch();
                if (request.Superseded && error == AsrError.Ok) { error = AsrError.Cancelled; message = "Take superseded."; }
                if (error != AsrError.Ok) return AsrPreviewResult.Failure(id, revision, windowStartMs, error, message);
                AsrPreviewResult result;
                try { result = AsrPreviewResult.Decode(reply); }
                catch (ProtocolException e) { return AsrPreviewResult.Failure(id, revision, windowStartMs, AsrError.Protocol, e.Message); }
                if (result.Id != id) return AsrPreviewResult.Failure(id, revision, windowStartMs, AsrError.Protocol, "Preview reply id mismatch.");
                if (result.Error == AsrError.MemoryLimit || result.Error == AsrError.NotLoaded) modelLoaded = false;
                return result;
            }
            finally { Monitor.Exit(requestLock); }
        }

        // Cancels only the in-flight preview (never a final Transcribe). Safe from any thread.
        public void CancelPreview()
        {
            if (Interlocked.Read(ref activePreviewId) == 0) return;
            try
            {
                lock (writeLock)
                {
                    Worker w = worker;
                    ulong id = (ulong)Interlocked.Read(ref activePreviewId);
                    if (w != null && id != 0) FrameIo.Write(w.Pipe, SimpleRequest.Cancel(id));
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        // ---- Native streaming client -----------------------------------------------------------

        public StreamUpdateResult StreamBegin(StreamBeginRequest request)
        {
            lock (requestLock)
            {
                Touch();
                lastClientStreamCommitted = "";
                streamInvalidated = false;
                if (request == null) request = new StreamBeginRequest();
                if (!modelLoaded || !IsRunning)
                    return StreamUpdateResult.Failure(request.Id, AsrError.NotLoaded, "Model is not loaded.");
                // Always mint a fresh id: a caller-supplied revision counter collides with
                // activeId/nextId ids allocated for transcribe/preview requests.
                ulong id = (ulong)Interlocked.Increment(ref nextId);
                request.Id = id;
                StreamUpdateResult result = StreamRoundTrip(request.Encode(), MessageType.StreamBeginReply,
                    Math.Max(options.ConnectTimeoutMs, 30000), id);
                Touch();
                return result;
            }
        }

        public StreamUpdateResult StreamFeed(float[] pcm16k)
        {
            if (pcm16k == null || pcm16k.Length == 0)
                return StreamUpdateResult.Failure(0, AsrError.BadAudio, "No audio.");
            StreamFeedRequest request = new StreamFeedRequest();
            request.Pcm = FiniteSamples(pcm16k);
            request.WireFormat = AsrPcmFormat.Int16;
            return StreamFeedCore(request, pcm16k.Length);
        }

        // Direct Int16 stream feed: samples travel as Int16 with no float[] materialized.
        public StreamUpdateResult StreamFeed(short[] pcm16, int offset, int count)
        {
            if (pcm16 == null || offset < 0 || count <= 0 || offset > pcm16.Length || count > pcm16.Length - offset)
                return StreamUpdateResult.Failure(0, AsrError.BadAudio, "No audio.");
            StreamFeedRequest request = new StreamFeedRequest();
            request.Pcm16 = pcm16;
            request.Pcm16Offset = offset;
            request.Pcm16Count = count;
            request.WireFormat = AsrPcmFormat.Int16;
            return StreamFeedCore(request, count);
        }

        // Zero-copy segment stream feed: the writer's short[] slices stream straight to the pipe.
        public StreamUpdateResult StreamFeed(Int16SegmentWriter segments, int sampleCount)
        {
            if (segments == null || sampleCount <= 0)
                return StreamUpdateResult.Failure(0, AsrError.BadAudio, "No audio.");
            StreamFeedRequest request = new StreamFeedRequest();
            request.Pcm16Segments = segments;
            request.Pcm16SegmentSampleCount = sampleCount;
            request.WireFormat = AsrPcmFormat.Int16;
            return StreamFeedCore(request, sampleCount);
        }

        public StreamUpdateResult StreamFeedInt16(short[] pcm16, int offset, int count)
        {
            return StreamFeed(pcm16, offset, count);
        }

        public StreamUpdateResult StreamFeedInt16(Int16SegmentWriter segments, int sampleCount)
        {
            return StreamFeed(segments, sampleCount);
        }

        // Sends a caller-built request (float, Int16 array, or segment source) under a fresh id.
        public StreamUpdateResult StreamFeed(StreamFeedRequest request)
        {
            if (request == null) return StreamUpdateResult.Failure(0, AsrError.BadAudio, "No audio.");
            int count;
            try { count = request.WireSampleCount(); }
            catch (ProtocolException error) { return StreamUpdateResult.Failure(0, AsrError.Protocol, error.Message); }
            if (count <= 0) return StreamUpdateResult.Failure(0, AsrError.BadAudio, "No audio.");
            StreamFeedRequest copy = new StreamFeedRequest();
            copy.Pcm = request.Pcm == null ? null : FiniteSamples(request.Pcm);
            copy.Pcm16 = request.Pcm16;
            copy.Pcm16Offset = request.Pcm16Offset;
            copy.Pcm16Count = request.Pcm16Count;
            copy.Pcm16Segments = request.Pcm16Segments;
            copy.Pcm16SegmentSampleCount = request.Pcm16SegmentSampleCount;
            copy.WireFormat = request.WireFormat;
            return StreamFeedCore(copy, count);
        }

        private StreamUpdateResult StreamFeedCore(StreamFeedRequest request, int sampleCount)
        {
            lock (requestLock)
            {
                Touch();
                // A delta-base mismatch means our reconstructed committed text no longer
                // matches the worker's: never stitch another delta onto the wrong base.
                if (streamInvalidated)
                    return StreamUpdateResult.Failure(0, AsrError.Protocol, "Stream invalidated by a delta base mismatch; call StreamBegin or StreamReset.");
                if (!modelLoaded || !IsRunning)
                    return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Model is not loaded.");
                ulong id = (ulong)Interlocked.Increment(ref nextId);
                request.Id = id;
                double seconds = sampleCount / (double)TranscribeRequest.SampleRate;
                int timeout = (int)Math.Min(int.MaxValue, Math.Max(10000, options.TranscribeTimeoutPerAudioSecond * seconds * 1000));
                StreamFeedRequest template = request;
                StreamUpdateResult result = StreamRoundTripCore(delegate(Stream pipe) { template.WriteTo(pipe); },
                    MessageType.StreamFeedReply, timeout, id);
                if (template.Superseded && result.Ok) result = StreamUpdateResult.Failure(id, AsrError.Cancelled, "Take superseded.");
                Touch();
                return result;
            }
        }

        public StreamUpdateResult StreamFinalize()
        {
            lock (requestLock)
            {
                Touch();
                if (!modelLoaded || !IsRunning)
                    return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Model is not loaded.");
                // Mint a real request id so Cancel() can abort an in-flight finalize, with a
                // bounded 15 s timeout instead of the old unbounded-feeling 60 s.
                ulong id = NextRequestId();
                StreamUpdateResult result = StreamRoundTrip(SimpleRequest.IdFrame(MessageType.StreamFinalize, id),
                    MessageType.StreamFinalizeReply, 15000, id);
                Touch();
                return result;
            }
        }

        public StreamUpdateResult StreamReset()
        {
            lock (requestLock)
            {
                Touch();
                lastClientStreamCommitted = "";
                streamInvalidated = false;
                if (!modelLoaded || !IsRunning)
                    return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Model is not loaded.");
                StreamUpdateResult result = StreamRoundTrip(SimpleRequest.Empty(MessageType.StreamReset),
                    MessageType.StreamResetReply, options.ControlTimeoutMs, 0);
                Touch();
                return result;
            }
        }

        private StreamUpdateResult StreamRoundTrip(Frame frame, byte replyType, int timeoutMs, ulong expectedId)
        {
            ulong id = frame != null && frame.Payload != null && frame.Payload.Length >= 8
                ? BitConverter.ToUInt64(frame.Payload, 0) : expectedId;
            // StreamFinalize/Reset frames are empty: fall back to the caller's expected id (0).
            if (frame == null || frame.Payload == null || frame.Payload.Length < 8) id = expectedId;
            return StreamRoundTripCore(delegate(Stream pipe) { FrameIo.Write(pipe, frame); }, replyType, timeoutMs, id);
        }

        private StreamUpdateResult StreamRoundTripCore(Action<Stream> writeRequest, byte replyType, int timeoutMs, ulong id)
        {
            Frame reply;
            string message;
            Interlocked.Exchange(ref activeId, (long)id);
            AsrError error;
            try
            {
                error = RequestStreamed(writeRequest, replyType, timeoutMs, out reply, out message);
            }
            catch (ProtocolException e)
            {
                // A broken segment writer desyncs the pipe: kill the worker, never throw.
                Kill();
                return StreamUpdateResult.Failure(id, AsrError.Protocol, e.Message);
            }
            finally { Interlocked.Exchange(ref activeId, 0); }
            if (error != AsrError.Ok) return StreamUpdateResult.Failure(id, error, message);
            StreamUpdateResult result;
            try { result = StreamUpdateResult.Decode(reply); }
            catch (ProtocolException e) { return StreamUpdateResult.Failure(id, AsrError.Protocol, e.Message); }
            if (id != 0 && result.Id != 0 && result.Id != id)
                return StreamUpdateResult.Failure(id, AsrError.Protocol, "Stream reply id mismatch.");
            if (result.Id == 0) result.Id = id;
            if (result.IsDelta)
            {
                if (streamInvalidated || result.CommittedBaseLength != lastClientStreamCommitted.Length)
                {
                    // Impossible in lockstep; fail safe rather than splice wrong text, and
                    // invalidate the stream so no later delta stitches onto a wrong base.
                    streamInvalidated = true;
                    lastClientStreamCommitted = "";
                    return StreamUpdateResult.Failure(result.Id, AsrError.Protocol, "Stream delta base mismatch.");
                }
                result.CommittedText = lastClientStreamCommitted + (result.CommittedDelta ?? "");
                result.FullText = CombineStreamText(result.CommittedText, result.TentativeText);
                lastClientStreamCommitted = result.CommittedText;
            }
            else if (result.Ok)
            {
                lastClientStreamCommitted = result.CommittedText ?? "";
            }
            return result;
        }

        private static string CombineStreamText(string committed, string tentative)
        {
            string left = committed ?? "";
            string right = tentative ?? "";
            if (left.Length == 0) return right;
            if (right.Length == 0) return left;
            if (Char.IsWhiteSpace(left[left.Length - 1]) || Char.IsWhiteSpace(right[0])) return left + right;
            return left + " " + right;
        }

        // Cancels the transcription or preview in flight, if any. Safe from any thread.
        public void Cancel()
        {
            CancelPreview();
            Worker w = worker;
            ulong id = (ulong)Interlocked.Read(ref activeId);
            if (w == null || id == 0) return;
            try { lock (writeLock) FrameIo.Write(w.Pipe, SimpleRequest.Cancel(id)); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        public AsrStatus Status()
        {
            lock (requestLock)
            {
                AsrStatus status = new AsrStatus();
                status.Message = status.ModelPath = status.BackendUsed = "";
                if (!IsRunning) { status.Error = AsrError.NotInitialized; status.Message = "No worker is running."; return status; }
                string message;
                Frame reply;
                status.Error = Request(SimpleRequest.Empty(MessageType.Status), MessageType.StatusReply, options.ControlTimeoutMs, out reply, out message);
                if (status.Error != AsrError.Ok) { status.Message = message; return status; }
                try { return AsrStatus.Decode(reply); }
                catch (ProtocolException error) { status.Error = AsrError.Protocol; status.Message = error.Message; return status; }
            }
        }

        // Frees the model but keeps the worker process.
        public AsrError Unload()
        {
            lock (requestLock)
            {
                lastClientStreamCommitted = "";
                streamInvalidated = false;
                modelLoaded = false;
                if (!IsRunning) return AsrError.Ok;
                string message;
                Frame reply;
                return Request(SimpleRequest.Empty(MessageType.Unload), MessageType.UnloadReply, options.ControlTimeoutMs, out reply, out message);
            }
        }

        // Asks the worker to exit, then kills it if it does not. All its memory returns to the OS.
        public void Stop()
        {
            lock (requestLock) StopCore();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            idleTimer.Dispose();
            Stop();
        }

        private void StopCore()
        {
            Worker w = worker;
            if (w == null) return;
            if (!HasExited(w.Process))
            {
                string message;
                Frame reply;
                Request(SimpleRequest.Empty(MessageType.Shutdown), MessageType.ShutdownReply, options.ControlTimeoutMs, out reply, out message);
                try { w.Process.WaitForExit(options.ControlTimeoutMs); }
                catch (InvalidOperationException) { }
            }
            Kill();
        }

        private void OnIdleTimer(object state)
        {
            if (!Monitor.TryEnter(requestLock)) return;
            try
            {
                if (worker != null && idle.Expired(DateTime.UtcNow)) StopCore();
            }
            finally { Monitor.Exit(requestLock); }
        }

        private void Touch() { idle.Touch(DateTime.UtcNow); }

        private AsrLoadResult LoadCore(AsrLoadRequest request)
        {
            modelLoaded = false;
            string message;
            AsrError error = EnsureStarted(out message);
            if (error != AsrError.Ok) return AsrLoadResult.Failure(error, message);
            Frame reply;
            error = Request(request.Encode(), MessageType.LoadReply, options.LoadTimeoutMs, out reply, out message);
            if (error != AsrError.Ok) return AsrLoadResult.Failure(error, message);
            AsrLoadResult result;
            try { result = AsrLoadResult.Decode(reply); }
            catch (ProtocolException e) { return AsrLoadResult.Failure(AsrError.Protocol, e.Message); }
            lastLoad = request.Clone();
            modelLoaded = result.Ok;
            return result;
        }

        private AsrTranscription TranscribeOnceRequest(Func<ulong, TranscribeRequest> makeRequest, int sampleCount)
        {
            ulong id = (ulong)Interlocked.Increment(ref nextId);
            if (!modelLoaded || !IsRunning)
            {
                AsrLoadResult load = LoadCore(lastLoad);
                if (load.Error == AsrError.BackendLocked) { Kill(); load = LoadCore(lastLoad); }
                if (!load.Ok) return AsrTranscription.Failure(id, load.Error, "Reload failed: " + load.Message);
            }
            TranscribeRequest request = makeRequest(id);
            request.Id = id;
            double seconds = sampleCount / (double)TranscribeRequest.SampleRate;
            int timeout = (int)Math.Min(int.MaxValue, Math.Max(options.MinTranscribeTimeoutMs, options.TranscribeTimeoutPerAudioSecond * seconds * 1000));
            Frame reply;
            string message;
            Interlocked.Exchange(ref activeId, (long)id);
            AsrError error;
            try { error = RequestStreamed(delegate(Stream pipe) { request.WriteTo(pipe); }, MessageType.TranscribeReply, timeout, out reply, out message); }
            catch (ProtocolException e)
            {
                // A segment writer that breaks its contract desyncs the pipe: kill the worker
                // and report a structured failure instead of throwing at the caller.
                workerRejected = true;
                Kill();
                return AsrTranscription.Failure(id, AsrError.Protocol, e.Message);
            }
            finally { Interlocked.Exchange(ref activeId, 0); }
            if (request.Superseded && error == AsrError.Ok) { error = AsrError.Cancelled; message = "Take superseded."; }
            if (error != AsrError.Ok) return AsrTranscription.Failure(id, error, message);
            AsrTranscription result;
            try { result = AsrTranscription.Decode(reply); }
            catch (ProtocolException e) { return AsrTranscription.Failure(id, AsrError.Protocol, e.Message); }
            if (result.Id != id) return AsrTranscription.Failure(id, AsrError.Protocol, "Reply id does not match the request.");
            if (result.Error == AsrError.MemoryLimit || result.Error == AsrError.NotLoaded) modelLoaded = false;
            return result;
        }

        private AsrError EnsureStarted(out string message)
        {
            message = "";
            if (IsRunning) return AsrError.Ok;
            Kill();
            if (String.IsNullOrEmpty(options.WorkerPath) || !File.Exists(options.WorkerPath))
            {
                message = "The worker executable was not found.";
                return AsrError.WorkerStartFailed;
            }
            string name = "murmur-asr-" + Guid.NewGuid().ToString("N");
            Worker w = new Worker();
            try
            {
                PipeSecurity security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
                w.Pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
                ProcessStartInfo start = new ProcessStartInfo(options.WorkerPath, Arguments(name));
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.RedirectStandardError = true;
                start.RedirectStandardOutput = true;
                start.WorkingDirectory = Path.GetDirectoryName(options.WorkerPath);
                w.Process = Process.Start(start);
                // Drain the worker's console streams so native logging can never block it.
                w.Process.ErrorDataReceived += delegate { };
                w.Process.OutputDataReceived += delegate { };
                w.Process.BeginErrorReadLine();
                w.Process.BeginOutputReadLine();

                IAsyncResult pending = w.Pipe.BeginWaitForConnection(null, null);
                Stopwatch clock = Stopwatch.StartNew();
                while (!pending.AsyncWaitHandle.WaitOne(100))
                {
                    if (HasExited(w.Process) || clock.ElapsedMilliseconds > options.ConnectTimeoutMs)
                        throw new TimeoutException("The worker did not connect.");
                }
                w.Pipe.EndWaitForConnection(pending);
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is TimeoutException || error is InvalidOperationException
                      || error is System.ComponentModel.Win32Exception || error is UnauthorizedAccessException)) throw;
                worker = w;
                Kill();
                message = "The worker could not start: " + error.Message;
                return AsrError.WorkerStartFailed;
            }
            worker = w;
            Interlocked.Increment(ref workerGeneration);
            Thread reader = new Thread(delegate () { ReadLoop(w); });
            reader.IsBackground = true;
            reader.Name = "asr-client-reader";
            reader.Start();

            HelloRequest hello = new HelloRequest();
            hello.ProtocolVersion = HelloRequest.CurrentVersion;
            hello.RuntimeDirectory = options.RuntimeDirectory ?? "";
            hello.IdleExitSeconds = (uint)Math.Max(60, options.IdleUnload.TotalSeconds + 60);
            Frame reply;
            AsrError result = Request(hello.Encode(), MessageType.HelloReply, options.ConnectTimeoutMs, out reply, out message);
            if (result == AsrError.Ok)
            {
                try
                {
                    HelloReply decoded = HelloReply.Decode(reply);
                    result = decoded.Error;
                    message = decoded.Message;
                }
                catch (ProtocolException error) { result = AsrError.Protocol; message = error.Message; }
            }
            if (result != AsrError.Ok) Kill();
            else ArmIdleTimer();
            return result;
        }

        private void ArmIdleTimer()
        {
            if (disposed || options.IdleUnload <= TimeSpan.Zero || options.IdleCheckMs <= 0) return;
            try { idleTimer.Change(options.IdleCheckMs, options.IdleCheckMs); }
            catch (ObjectDisposedException) { }
        }

        private void DisarmIdleTimer()
        {
            try { idleTimer.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        private string Arguments(string pipeName)
        {
            StringBuilder builder = new StringBuilder();
            foreach (string argument in options.WorkerArguments ?? new string[0])
                builder.Append('"').Append(argument.Replace("\"", "")).Append("\" ");
            return builder.Append(pipeName).ToString();
        }

        private static void ReadLoop(Worker w)
        {
            try
            {
                while (true)
                {
                    Frame frame = FrameIo.Read(w.Pipe);
                    if (frame == null) break;
                    w.Replies.Add(frame);
                }
            }
            catch (IOException) { }
            catch (ProtocolException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            try { w.Replies.Add(Ended); }
            catch (InvalidOperationException) { }
        }

        private AsrError Request(Frame frame, byte replyType, int timeoutMs, out Frame reply, out string message)
        {
            return RequestStreamed(delegate(Stream pipe) { FrameIo.Write(pipe, frame); }, replyType, timeoutMs, false, out reply, out message);
        }

        private AsrError RequestStreamed(Action<Stream> writeRequest, byte replyType, int timeoutMs, out Frame reply, out string message)
        {
            return RequestStreamed(writeRequest, replyType, timeoutMs, false, out reply, out message);
        }

        private AsrError RequestStreamed(Action<Stream> writeRequest, byte replyType, int timeoutMs, bool previewTimeout, out Frame reply, out string message)
        {
            reply = null;
            message = "";
            workerRejected = false;
            Worker w = worker;
            if (w == null) { message = "No worker is running."; return AsrError.WorkerCrashed; }
            Frame stale;
            while (w.Replies.TryTake(out stale)) { if (stale == Ended) { w.Replies.Add(Ended); break; } }
            // Start the deadline before acquiring writeLock so time blocked behind another
            // writer (or inside a slow pipe write) counts toward the request timeout.
            Stopwatch clock = Stopwatch.StartNew();
            try { lock (writeLock) writeRequest(w.Pipe); }
            catch (Exception error)
            {
                // Cancellation is raised before any frame bytes are written (preview key-up; a segment
                // writer that gives up later still completes its frame, see StreamSegments): the pipe
                // is clean, so let the caller map it without retiring the worker.
                if (error is OperationCanceledException) throw;
                if (error is IOException || error is ObjectDisposedException || error is InvalidOperationException)
                    return Crashed(w, out message);
                // Any other failure after (or during) the frame write - e.g. a segment writer
                // throwing mid-stream - leaves the worker expecting the rest of a frame that
                // will never arrive. Retire the connection so the pipe can never desync and
                // report a structured failure instead of throwing at the caller.
                message = error.Message;
                if (error is ProtocolException || error is InvalidDataException) workerRejected = true;
                Kill();
                return (error is ProtocolException || error is InvalidDataException) ? AsrError.Protocol : AsrError.WorkerCrashed;
            }
            while (true)
            {
                int left = (int)Math.Max(0, timeoutMs - clock.ElapsedMilliseconds);
                if (!w.Replies.TryTake(out reply, left))
                {
                    if (previewTimeout && IsRunning)
                    {
                        // A slow preview must not kill the worker: cancel it and wait a short
                        // grace for the worker's aborted reply. Only a hang past the grace kills.
                        CancelPreview();
                        Frame late;
                        if (w.Replies.TryTake(out late, 2000))
                        {
                            if (late == Ended) return Crashed(w, out message);
                            reply = null;
                            message = "Preview timed out after " + timeoutMs + " ms; cancelled.";
                            return AsrError.Timeout;
                        }
                    }
                    Kill();
                    message = "The worker did not answer within " + timeoutMs + " ms and was killed.";
                    return AsrError.Timeout;
                }
                if (reply == Ended) { reply = null; return Crashed(w, out message); }
                if (reply.Type == replyType) return AsrError.Ok;
                if (reply.Type == MessageType.ErrorReply)
                {
                    AsrError rejected;
                    try { rejected = ResultReply.Decode(reply, out message); }
                    catch (ProtocolException error) { message = error.Message; return AsrError.Protocol; }
                    workerRejected = true;
                    return rejected;
                }
                if (replyType == MessageType.ShutdownReply || reply.Type == MessageType.StatusReply
                    || ((replyType == MessageType.TranscribeReply || replyType == MessageType.DiarizeReply) && reply.Type == MessageType.PreviewReply)
                    || (replyType == MessageType.PreviewReply && reply.Type == MessageType.TranscribeReply)) continue;
                message = "Unexpected reply type.";
                return AsrError.Protocol;
            }
        }

        private AsrError Crashed(Worker w, out string message)
        {
            int code = -1;
            try { if (w.Process.WaitForExit(2000)) code = w.Process.ExitCode; }
            catch (InvalidOperationException) { }
            Kill();
            modelLoaded = false;
            if (code == AsrWorkerMain.ExitMemoryLimit)
            {
                message = "The worker exceeded its memory limit and stopped.";
                return AsrError.MemoryLimit;
            }
            message = "The worker exited unexpectedly (code " + code + ").";
            return AsrError.WorkerCrashed;
        }

        private void Kill()
        {
            DisarmIdleTimer();
            lastClientStreamCommitted = "";
            streamInvalidated = false;
            Worker w = worker;
            worker = null;
            modelLoaded = false;
            if (w == null) return;
            try
            {
                if (w.Process != null && !HasExited(w.Process)) { w.Process.Kill(); w.Process.WaitForExit(5000); }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            try { if (w.Pipe != null) w.Pipe.Dispose(); }
            catch (IOException) { }
            if (w.Process != null) w.Process.Dispose();
        }

        private static bool HasExited(Process process)
        {
            try { return process == null || process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }
}
