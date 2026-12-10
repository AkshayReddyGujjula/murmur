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
        private long activeId;
        private long activePreviewId;
        private bool disposed;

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

        public bool IsRunning { get { Worker w = worker; return w != null && !HasExited(w.Process); } }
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
            // Abort any in-flight preview immediately before waiting for requestLock so key-up is never delayed.
            CancelPreview();
            Stopwatch clock = Stopwatch.StartNew();
            lock (requestLock)
            {
                Touch();
                AsrTranscription result;
                if (pcm16k == null || pcm16k.Length == 0 || pcm16k.Length > TranscribeRequest.MaxSamples)
                    result = AsrTranscription.Failure(0, AsrError.BadAudio, "Audio is empty or longer than 10 minutes.");
                else if (lastLoad == null)
                    result = AsrTranscription.Failure(0, AsrError.NotLoaded, "Call Load first.");
                else
                {
                    pcm16k = FiniteSamples(pcm16k);
                    result = TranscribeOnce(pcm16k, vocabulary);
                    // A payload the worker rejected with an ErrorReply would be rejected again: no restart.
                    if (result.Error == AsrError.Timeout || result.Error == AsrError.WorkerCrashed
                        || (result.Error == AsrError.Protocol && !workerRejected))
                    {
                        Kill();
                        AsrTranscription retry = TranscribeOnce(pcm16k, vocabulary);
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
            CancellationToken cancellation = default(CancellationToken))
        {
            if (pcm16k == null || pcm16k.Length == 0 || pcm16k.Length > PreviewRequest.MaxSamples)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.BadAudio, "Preview audio is empty or longer than 30 s.");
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
                PreviewRequest request = new PreviewRequest();
                request.Id = id;
                request.Revision = revision;
                request.WindowStartMs = windowStartMs;
                request.Pcm = FiniteSamples(pcm16k);
                request.WireFormat = AsrPcmFormat.Int16;
                request.Vocabulary = vocabulary ?? new string[0];
                int effectiveTimeout = timeoutMs > 0 ? timeoutMs : 8000;
                Frame reply;
                string message;
                AsrError error;
                Frame frame = request.Encode();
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
                        FrameIo.Write(pipe, frame);
                    }, MessageType.PreviewReply, effectiveTimeout, out reply, out message);
                }
                catch (OperationCanceledException)
                {
                    AsrPreviewResult cancelled = AsrPreviewResult.Failure(id, revision, windowStartMs, AsrError.Cancelled, "Take ended.");
                    cancelled.Aborted = true;
                    return cancelled;
                }
                finally { Interlocked.Exchange(ref activePreviewId, 0); }
                Touch();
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

        private AsrTranscription TranscribeOnce(float[] pcm, string[] vocabulary)
        {
            ulong id = (ulong)Interlocked.Increment(ref nextId);
            if (!modelLoaded || !IsRunning)
            {
                AsrLoadResult load = LoadCore(lastLoad);
                if (load.Error == AsrError.BackendLocked) { Kill(); load = LoadCore(lastLoad); }
                if (!load.Ok) return AsrTranscription.Failure(id, load.Error, "Reload failed: " + load.Message);
            }
            TranscribeRequest request = new TranscribeRequest();
            request.Id = id;
            request.Pcm = pcm;
            request.WireFormat = AsrPcmFormat.Float32;
            request.Vocabulary = vocabulary ?? new string[0];
            double seconds = pcm.Length / (double)TranscribeRequest.SampleRate;
            int timeout = (int)Math.Min(int.MaxValue, Math.Max(options.MinTranscribeTimeoutMs, options.TranscribeTimeoutPerAudioSecond * seconds * 1000));
            Frame reply;
            string message;
            Interlocked.Exchange(ref activeId, (long)id);
            AsrError error;
            try { error = RequestStreamed(delegate(Stream pipe) { request.WriteTo(pipe); }, MessageType.TranscribeReply, timeout, out reply, out message); }
            finally { Interlocked.Exchange(ref activeId, 0); }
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
            return RequestStreamed(delegate(Stream pipe) { FrameIo.Write(pipe, frame); }, replyType, timeoutMs, out reply, out message);
        }

        private AsrError RequestStreamed(Action<Stream> writeRequest, byte replyType, int timeoutMs, out Frame reply, out string message)
        {
            reply = null;
            message = "";
            workerRejected = false;
            Worker w = worker;
            if (w == null) { message = "No worker is running."; return AsrError.WorkerCrashed; }
            Frame stale;
            while (w.Replies.TryTake(out stale)) { if (stale == Ended) { w.Replies.Add(Ended); break; } }
            try { lock (writeLock) writeRequest(w.Pipe); }
            catch (Exception error)
            {
                if (!(error is IOException || error is ObjectDisposedException || error is InvalidOperationException)) throw;
                return Crashed(w, out message);
            }
            Stopwatch clock = Stopwatch.StartNew();
            while (true)
            {
                int left = (int)Math.Max(0, timeoutMs - clock.ElapsedMilliseconds);
                if (!w.Replies.TryTake(out reply, left))
                {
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
