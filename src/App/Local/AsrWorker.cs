using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace Murmur.App.Local
{
    // Entry point for `Murmur.exe --asr-worker <pipe-name>`.
    public static class AsrWorkerMain
    {
        public const int ExitOk = 0;
        public const int ExitBadArguments = 2;
        public const int ExitParentGone = 3;
        public const int ExitProtocol = 4;
        public const int ExitIdle = 5;
        public const int ExitMemoryLimit = 86;
        private static readonly Regex PipeName = new Regex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant);

        public static int Run(string[] args)
        {
            return Run(args, new TranscribeEngine());
        }

        internal static int Run(string[] args, IAsrEngine engine)
        {
            // The pipe name is always the last argument (the client appends it).
            string name = args == null || args.Length == 0 ? null : args[args.Length - 1];
            if (name == null || !PipeName.IsMatch(name)) return ExitBadArguments;
            NamedPipeClientStream pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous); // overlapped: reads and writes run concurrently
            try { pipe.Connect(10000); }
            catch (TimeoutException) { return ExitBadArguments; }
            catch (IOException) { return ExitBadArguments; }
            using (pipe) return new AsrWorker(pipe, engine).Serve();
        }
    }

    internal sealed partial class AsrWorker
    {
        private const double MaxChunkSeconds = AudioChunker.DefaultMaxSeconds;
        private const uint DefaultIdleExitSeconds = 1800;
        private const int GuardGraceMs = 5000;

        private readonly Stream pipe;
        private readonly IAsrEngine engine;
        private readonly object writeLock = new object();
        private readonly object workLock = new object();
        private readonly Queue<Frame> work = new Queue<Frame>();
        private Frame pendingPreview;
        private readonly HashSet<ulong> cancelled = new HashSet<ulong>();
        private readonly Stopwatch idle = Stopwatch.StartNew();
        private bool initialized;
        private uint idleExitSeconds = DefaultIdleExitSeconds;
        private AsrLoadRequest loaded;
        private long limitBytes;
        private bool previewHeadroomAdded;
        private volatile bool busy;
        private volatile bool memoryTripped;
        private volatile bool shuttingDown;   // a clean Shutdown closes the pipe; the reader must not report "parent gone"
        private long peakPrivate;
        private ulong currentId;
        private bool hasCurrent;
        private ulong currentPreviewId;
        private bool hasCurrentPreview;

        internal AsrWorker(Stream pipe, IAsrEngine engine)
        {
            this.pipe = pipe;
            this.engine = engine;
        }

        internal int Serve()
        {
            Thread reader = new Thread(ReadLoop);
            reader.IsBackground = true;
            reader.Name = "asr-reader";
            reader.Start();
            Thread guard = new Thread(GuardLoop);
            guard.IsBackground = true;
            guard.Name = "asr-memory-guard";
            guard.Start();

            while (true)
            {
                Frame frame;
                if (!TryDequeueWork((int)Math.Min(int.MaxValue, (long)idleExitSeconds * 1000), out frame))
                {
                    engine.Unload();
                    return AsrWorkerMain.ExitIdle;
                }
                idle.Restart();
                try
                {
                    if (frame.Type == MessageType.Shutdown)
                    {
                        shuttingDown = true;
                        engine.Unload();
                        Reply(ResultReply.Encode(MessageType.ShutdownReply, AsrError.Ok, ""));
                        return AsrWorkerMain.ExitOk;
                    }
                    Handle(frame);
                }
                catch (ProtocolException error)
                {
                    Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, error.Message));
                }
                catch (IOException)
                {
                    return AsrWorkerMain.ExitParentGone;
                }
                idle.Restart();
            }
        }

        private bool TryDequeueWork(int timeoutMs, out Frame frame)
        {
            Stopwatch wait = Stopwatch.StartNew();
            lock (workLock)
            {
                while (true)
                {
                    if (work.Count > 0)
                    {
                        frame = work.Dequeue();
                        return true;
                    }
                    if (pendingPreview != null)
                    {
                        frame = pendingPreview;
                        pendingPreview = null;
                        return true;
                    }
                    long left = (long)timeoutMs - wait.ElapsedMilliseconds;
                    if (left <= 0)
                    {
                        frame = null;
                        return false;
                    }
                    Monitor.Wait(workLock, (int)Math.Min(int.MaxValue, left));
                }
            }
        }

        private void Handle(Frame frame)
        {
            if (frame.Type == MessageType.Hello) { Reply(Hello(HelloRequest.Decode(frame)).Encode()); return; }
            if (!initialized)
            {
                Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.NotInitialized, "Send Hello first."));
                return;
            }
            switch (frame.Type)
            {
                case MessageType.Load:
                    Reply(Load(AsrLoadRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Transcribe:
                    Reply(Transcribe(TranscribeRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Diarize:
                    Reply(Diarize(DiarizeRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Preview:
                    Reply(Preview(PreviewRequest.Decode(frame)).Encode());
                    break;
                case MessageType.Unload:
                    SimpleRequest.DecodeEmpty(frame);
                    engine.Unload();
                    loaded = null;
                    limitBytes = 0;
                    previewHeadroomAdded = false;
                    memoryTripped = false;
                    Reply(ResultReply.Encode(MessageType.UnloadReply, AsrError.Ok, ""));
                    break;
                default:
                    Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, "Unknown request type."));
                    break;
            }
        }

        private HelloReply Hello(HelloRequest request)
        {
            HelloReply reply = new HelloReply();
            reply.ProtocolVersion = HelloRequest.CurrentVersion;
            reply.ProcessId = Process.GetCurrentProcess().Id;
            reply.RuntimeVersion = reply.RuntimeCommit = reply.Message = "";
            if (request.ProtocolVersion != HelloRequest.CurrentVersion)
            {
                reply.Error = AsrError.VersionMismatch;
                reply.Message = "Protocol version mismatch.";
                return reply;
            }
            if (request.IdleExitSeconds > 0) idleExitSeconds = request.IdleExitSeconds;
            try
            {
                string[] version = engine.Initialize(request.RuntimeDirectory);
                reply.RuntimeVersion = version[0];
                reply.RuntimeCommit = version[1];
                initialized = true;
            }
            catch (AsrException error)
            {
                reply.Error = error.Code;
                reply.Message = error.Message;
            }
            return reply;
        }

        private AsrLoadResult Load(AsrLoadRequest request)
        {
            engine.Unload();
            loaded = null;
            memoryTripped = false;
            if (String.IsNullOrEmpty(request.ModelPath) || !Path.IsPathRooted(request.ModelPath) || !File.Exists(request.ModelPath))
                return AsrLoadResult.Failure(AsrError.ModelNotFound, "The model file does not exist.");
            long size = new FileInfo(request.ModelPath).Length;
            SetLimit(request, size, request.Backend == AsrBackend.Vulkan ? "vulkan" : "cpu");

            AsrLoadResult result = TryLoad(request, size);
            if (!result.Ok && request.Backend == AsrBackend.Vulkan && request.AllowCpuFallback
                && (result.Error == AsrError.BackendUnavailable || result.Error == AsrError.LoadFailed))
            {
                AsrLoadResult cpu = TryLoad(CpuCopy(request), size);
                if (cpu.Ok) { cpu.FellBackToCpu = true; cpu.Message = "Vulkan failed (" + result.Message + "); using CPU."; }
                result = cpu;
            }
            if (result.Ok) { loaded = request; SetLimit(request, size, result.BackendUsed); }
            result.PrivateBytes = LocalMemory.PrivateBytes();
            return result;
        }

        private void SetLimit(AsrLoadRequest request, long modelBytes, string backend)
        {
            uint mb = request.MemoryLimitMB > 0 ? request.MemoryLimitMB : MemoryGate.DefaultPrivateLimitMB(modelBytes, backend);
            limitBytes = (long)mb * 1024 * 1024;
            previewHeadroomAdded = false;
        }

        private static AsrLoadRequest CpuCopy(AsrLoadRequest request)
        {
            AsrLoadRequest copy = request.Clone();
            copy.Backend = AsrBackend.Cpu;
            return copy;
        }

        private AsrLoadResult TryLoad(AsrLoadRequest request, long size)
        {
            MemoryGateResult gate = LocalMemory.CheckSystem(MemoryGate.EstimateLoadBytes(size, request.Backend), request.MaxSystemRamPercent);
            if (!gate.Allowed) return AsrLoadResult.Failure(AsrError.InsufficientMemory, gate.Message);
            busy = true;
            try { return engine.Load(request); }
            catch (AsrException error) { engine.Unload(); return AsrLoadResult.Failure(error.Code, error.Message); }
            finally { busy = false; }
        }

        private AsrTranscription Transcribe(TranscribeRequest request)
        {
            lock (cancelled) { currentId = request.Id; hasCurrent = true; }
            try { return TranscribeCore(request); }
            finally { lock (cancelled) { hasCurrent = false; cancelled.Remove(request.Id); } }
        }

        private AsrPreviewResult Preview(PreviewRequest request)
        {
            lock (cancelled)
            {
                currentId = request.Id;
                hasCurrent = true;
                currentPreviewId = request.Id;
                hasCurrentPreview = true;
            }
            try { return PreviewCore(request); }
            finally
            {
                lock (cancelled)
                {
                    hasCurrent = false;
                    hasCurrentPreview = false;
                    cancelled.Remove(request.Id);
                }
            }
        }

        private AsrPreviewResult PreviewCore(PreviewRequest request)
        {
            ulong id = request.Id;
            if (!engine.Loaded || loaded == null)
                return AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.NotLoaded, "No model is loaded.");
            if (request.Pcm.Length == 0)
                return AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.BadAudio, "No audio.");
            if (IsCancelled(id))
            {
                AsrPreviewResult skipped = AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.Cancelled, "Cancelled.");
                skipped.Aborted = true;
                return skipped;
            }
            // Account for the preview session's KV + scheduler scratch in the default memory limit.
            if (!previewHeadroomAdded && loaded.MemoryLimitMB == 0 && limitBytes > 0)
            {
                limitBytes += (long)MemoryGate.PreviewSessionHeadroomMB * 1024 * 1024;
                previewHeadroomAdded = true;
            }

            AsrPreviewResult result = AsrPreviewResult.Failure(id, request.Revision, request.WindowStartMs, AsrError.Ok, "");
            result.AudioMs = request.Pcm.Length * 1000.0 / TranscribeRequest.SampleRate;
            Func<bool> abort = delegate { return memoryTripped || IsCancelled(id); };
            Stopwatch clock = Stopwatch.StartNew();
            ChunkOutput output;
            busy = true;
            try { output = engine.RunPreview(request.Pcm, 0, request.Pcm.Length, request.Vocabulary, abort); }
            catch (AsrException error)
            {
                clock.Stop();
                busy = false;
                result.Error = error.Code;
                result.Message = error.Message;
                result.RunMs = clock.Elapsed.TotalMilliseconds;
                return result;
            }
            finally { clock.Stop(); busy = false; }

            result.RunMs = clock.Elapsed.TotalMilliseconds;
            result.EncodeMs = output.EncodeMs;
            if (memoryTripped)
            {
                engine.Unload();
                loaded = null;
                limitBytes = 0;
                previewHeadroomAdded = false;
                memoryTripped = false;
                result.Error = AsrError.MemoryLimit;
                result.Message = "The worker exceeded its memory limit; the model was unloaded.";
                result.Aborted = true;
                return result;
            }
            if (output.Aborted || IsCancelled(id))
            {
                result.Error = AsrError.Cancelled;
                result.Message = "Cancelled.";
                result.Aborted = true;
                return result;
            }
            RepetitionResult guard = RepetitionGuard.Check(output.Text);
            result.Text = guard.Text;
            AsrWord[] words = new AsrWord[output.Words.Count];
            for (int i = 0; i < output.Words.Count; i++)
            {
                AsrWord w = output.Words[i];
                AsrWord abs = new AsrWord();
                abs.StartMs = w.StartMs + request.WindowStartMs;
                abs.EndMs = w.EndMs + request.WindowStartMs;
                abs.Text = w.Text;
                words[i] = abs;
            }
            result.Words = words;
            return result;
        }

        private bool IsCancelled(ulong id)
        {
            lock (cancelled) return cancelled.Contains(id);
        }

        private AsrTranscription TranscribeCore(TranscribeRequest request)
        {
            if (!engine.Loaded || loaded == null) return AsrTranscription.Failure(request.Id, AsrError.NotLoaded, "No model is loaded.");
            if (request.Pcm.Length == 0) return AsrTranscription.Failure(request.Id, AsrError.BadAudio, "No audio.");
            List<AudioChunk> chunks = AudioChunker.Plan(request.Pcm, TranscribeRequest.SampleRate, MaxChunkSeconds, AudioChunker.DefaultPaddingSeconds);
            AsrTranscription result = AsrTranscription.Failure(request.Id, AsrError.Ok, "");
            result.AudioMs = request.Pcm.Length * 1000.0 / TranscribeRequest.SampleRate;
            List<AsrWord> words = new List<AsrWord>();
            string text = "";
            Stopwatch clock = new Stopwatch();
            ulong id = request.Id;
            Func<bool> abort = delegate { return memoryTripped || IsCancelled(id); };
            bool retried = false;
            for (int c = 0; c < chunks.Count; c++)
            {
                if (abort()) break;
                AudioChunk chunk = chunks[c];
                ChunkOutput output;
                busy = true;
                clock.Start();
                try { output = engine.Run(request.Pcm, chunk.Start, chunk.Length, request.Vocabulary, abort); }
                catch (AsrException error)
                {
                    clock.Stop();
                    busy = false;
                    if (error.Code == AsrError.BackendUnavailable && !retried && loaded.Backend == AsrBackend.Vulkan && loaded.AllowCpuFallback)
                    {
                        retried = true;
                        long size = new FileInfo(loaded.ModelPath).Length;
                        AsrLoadResult cpu = TryLoad(CpuCopy(loaded), size);
                        if (cpu.Ok) { SetLimit(loaded, size, "cpu"); c--; continue; }
                    }
                    return AsrTranscription.Failure(id, error.Code, error.Message);
                }
                finally { clock.Stop(); busy = false; }
                if (output.Aborted) break;
                RepetitionResult guard = RepetitionGuard.Check(output.Text);
                if (guard.Suspect) result.Suspect = true;
                result.Truncated |= output.Truncated;
                text = TextJoin.Join(text, guard.Text);
                double chunkMs = chunk.Start * 1000.0 / TranscribeRequest.SampleRate;
                foreach (AsrWord word in output.Words)
                {
                    AsrWord absolute = new AsrWord();
                    absolute.StartMs = word.StartMs + (long)chunkMs;
                    absolute.EndMs = word.EndMs + (long)chunkMs;
                    absolute.Text = word.Text;
                    long middle = (absolute.StartMs + absolute.EndMs) / 2 * TranscribeRequest.SampleRate / 1000;
                    if (middle >= chunk.CoreStart && (middle < chunk.CoreEnd || c == chunks.Count - 1)) words.Add(absolute);
                }
                result.Chunks++;
            }
            result.RunMs = clock.Elapsed.TotalMilliseconds;
            result.PeakPrivateBytes = (ulong)Interlocked.Read(ref peakPrivate);
            result.BackendUsed = engine.Backend ?? "";
            if (memoryTripped)
            {
                engine.Unload();
                loaded = null;
                limitBytes = 0;
                memoryTripped = false;
                return Failed(result, AsrError.MemoryLimit, "The worker exceeded its memory limit; the model was unloaded.");
            }
            if (IsCancelled(id)) return Failed(result, AsrError.Cancelled, "Cancelled.");
            result.Text = text;
            result.Words = words.ToArray();
            return result;
        }

        private static AsrTranscription Failed(AsrTranscription result, AsrError error, string message)
        {
            result.Error = error;
            result.Message = message;
            result.Text = "";
            result.Words = new AsrWord[0];
            return result;
        }

        private void ReadLoop()
        {
            try
            {
                while (true)
                {
                    Frame frame = FrameIo.Read(pipe);
                    if (frame == null) break;
                    if (frame.Type == MessageType.Cancel)
                    {
                        ulong id;
                        try { id = SimpleRequest.DecodeCancel(frame); }
                        catch (ProtocolException) { continue; }
                        lock (cancelled) cancelled.Add(hasCurrent && id == 0 ? currentId : id);
                        lock (workLock)
                        {
                            if (pendingPreview != null && (id == 0 || PreviewFrameId(pendingPreview) == id))
                                pendingPreview = null;
                        }
                    }
                    else if (frame.Type == MessageType.Status)
                        Reply(Status().Encode());
                    else if (frame.Type == MessageType.Preview)
                    {
                        lock (workLock)
                        {
                            // Coalesce: keep only the newest pending preview window.
                            pendingPreview = frame;
                            Monitor.Pulse(workLock);
                        }
                    }
                    else
                    {
                        if (frame.Type == MessageType.Transcribe || frame.Type == MessageType.Diarize
                            || frame.Type == MessageType.Unload || frame.Type == MessageType.Load
                            || frame.Type == MessageType.Shutdown)
                        {
                            // Final transcription or lifecycle change preempts any in-flight or queued preview.
                            lock (cancelled) { if (hasCurrentPreview) cancelled.Add(currentPreviewId); }
                            lock (workLock)
                            {
                                pendingPreview = null;
                                work.Enqueue(frame);
                                Monitor.Pulse(workLock);
                            }
                        }
                        else
                        {
                            lock (workLock)
                            {
                                work.Enqueue(frame);
                                Monitor.Pulse(workLock);
                            }
                        }
                    }
                }
            }
            catch (ProtocolException error)
            {
                // A corrupt length prefix cannot be resynchronised: report and exit.
                try { Reply(ResultReply.Encode(MessageType.ErrorReply, AsrError.Protocol, error.Message)); }
                catch (IOException) { }
                Terminate(AsrWorkerMain.ExitProtocol);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            // The parent closed its end or died. Native code may be mid-call, so do not wait for it.
            // After a clean Shutdown the main thread is already returning ExitOk.
            if (!shuttingDown) Terminate(AsrWorkerMain.ExitParentGone);
        }

        private AsrStatus Status()
        {
            AsrStatus status = new AsrStatus();
            ulong privateBytes, workingSet, peakWorkingSet;
            LocalMemory.Current(out privateBytes, out workingSet, out peakWorkingSet);
            AsrLoadRequest model = loaded;
            status.Message = "";
            status.State = busy ? AsrWorkerState.Busy : model != null ? AsrWorkerState.Loaded : AsrWorkerState.Empty;
            status.ModelPath = model == null ? "" : model.ModelPath;
            status.BackendUsed = model == null ? "" : (engine.Backend ?? "");
            status.PrivateBytes = privateBytes;
            status.WorkingSetBytes = workingSet;
            status.PeakPrivateBytes = Math.Max(privateBytes, (ulong)Interlocked.Read(ref peakPrivate));
            status.IdleMs = busy ? 0 : idle.ElapsedMilliseconds;
            status.ProcessId = Process.GetCurrentProcess().Id;
            return status;
        }

        private void GuardLoop()
        {
            Stopwatch over = new Stopwatch();
            while (true)
            {
                long current = (long)LocalMemory.PrivateBytes();
                long peak = Interlocked.Read(ref peakPrivate);
                if (current > peak) Interlocked.Exchange(ref peakPrivate, current);
                long limit = limitBytes;
                if (limit > 0 && current > limit)
                {
                    memoryTripped = true;   // the decoder polls this between steps and aborts
                    if (!over.IsRunning) over.Start();
                    else if (over.ElapsedMilliseconds > GuardGraceMs) Terminate(AsrWorkerMain.ExitMemoryLimit);
                }
                else over.Reset();
                Thread.Sleep(200);
            }
        }

        private static ulong PreviewFrameId(Frame frame)
        {
            return frame != null && frame.Payload != null && frame.Payload.Length >= 8
                ? BitConverter.ToUInt64(frame.Payload, 0) : 0UL;
        }

        private void Reply(Frame frame)
        {
            lock (writeLock) FrameIo.Write(pipe, frame);
        }

        internal static void Terminate(int code)
        {
            TerminateProcess(GetCurrentProcess(), (uint)code);
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    }
}
