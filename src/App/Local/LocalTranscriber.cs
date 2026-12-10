using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Murmur.App.Local
{
    public sealed class LocalEngineConfig
    {
        public string WorkerPath;                                  // Murmur.exe (or a test host)
        public string[] WorkerArguments = new[] { "--asr-worker" };
        public string ModelsRoot;
        public string RuntimeDirectory;   // setting value; empty = LocalRuntime default
        public string ModelId;            // empty = recommended
        public AsrBackend? Backend;       // null = auto
        public AsrStyle Style = AsrStyle.Clean;
        public int IdleMinutes = 5;
        public byte MaxSystemRamPercent = 90;

        // Settings whose change needs a fresh worker process.
        internal string ProcessKey()
        {
            return (WorkerPath ?? "") + "|" + String.Join(" ", WorkerArguments ?? new string[0]) + "|"
                + (LocalRuntime.Resolve(RuntimeDirectory, ModelsRoot) ?? "") + "|" + IdleMinutes.ToString(CultureInfo.InvariantCulture);
        }

        public LocalEngineConfig Clone() { return (LocalEngineConfig)MemberwiseClone(); }
    }

    public sealed class LocalOutcome
    {
        public bool Ok;
        public AsrError Error;
        public string Message = "";
        public string Text = "";
        public string ModelId = "";
        public string Backend = "";
        public double LoadMs;
        public double RunMs;
        public double AudioSeconds;
        public bool Suspect;
        public bool RetriedOnCpu;
        public AsrWord[] Words = new AsrWord[0];
    }

    // The tray's local engine: resolves the model, owns the AsrClient (and so the worker
    // process), loads on demand, transcribes, and demotes Vulkan to CPU for a model after two
    // backend failures (recorded in bench.json). Every public call is thread-safe; Transcribe and
    // Prewarm block, so the tray calls them on background threads.
    public sealed class LocalTranscriber : IDisposable
    {
        public const int VulkanStrikes = 2;
        private readonly object gate = new object();
        private readonly Func<LocalHardwareFacts> factsProvider;
        private readonly Dictionary<string, int> strikes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private volatile LocalEngineConfig config;   // published by Configure without taking gate
        private volatile AsrClient client;
        private sealed class FailedRuntime
        {
            internal readonly string Path;
            internal readonly string Stamp;
            internal readonly string Reason;
            internal FailedRuntime(string path, string stamp, string reason) { Path = path; Stamp = stamp; Reason = reason; }
        }

        private string clientKey;
        private string loadedKey;          // plan key of the last successful load
        private AsrLoadResult lastLoad;
        private volatile FailedRuntime failedRuntime;
        private string aclWarnedPath;
        private long cancelEpoch;          // Cancel() bumps it; a call is cancelled when it changes after the call began
        private volatile bool diarizing;   // a meeting speaker-labelling pass owns the worker; take Cancel() leaves it alone
        private bool disposed;

        public LocalTranscriber(Func<LocalHardwareFacts> factsProvider)
        {
            this.factsProvider = factsProvider;
        }

        public event Action<string> Diagnostic;

        // Called on the UI thread: publishes the config without waiting for gate (held for a whole
        // load or run). Transcribe/Prewarm snapshot it once; Client() swaps the worker when the
        // process key changed. An idle stale worker is dropped here only when gate is free.
        public void Configure(LocalEngineConfig value)
        {
            LocalEngineConfig next = value == null ? null : value.Clone();
            config = next;
            string resolved = next == null ? null : LocalRuntime.Resolve(next.RuntimeDirectory, next.ModelsRoot);
            FailedRuntime failed = failedRuntime;
            if (failed != null && !String.Equals(resolved, failed.Path, StringComparison.OrdinalIgnoreCase))
                failedRuntime = null;
            AsrClient stale = null;
            if (!Monitor.TryEnter(gate)) return;
            try
            {
                string key = next == null ? null : next.ProcessKey();
                if (client != null && key != clientKey) { stale = client; client = null; loadedKey = null; }
            }
            finally { Monitor.Exit(gate); }
            if (stale != null) ThreadPool.QueueUserWorkItem(delegate { stale.Dispose(); });
        }

        private static bool IsFakeWorker(LocalEngineConfig c)
        {
            if (c == null || c.WorkerArguments == null) return false;
            for (int i = 0; i < c.WorkerArguments.Length; i++)
                if (String.Equals(c.WorkerArguments[i], "--fake-worker", StringComparison.Ordinal)) return true;
            return false;
        }

        // Cheap file checks for take routing (UI thread): a verified-layout runtime and at least one model.
        public bool IsReady(out string reason)
        {
            LocalEngineConfig c = config;
            if (c == null) { reason = "The local engine is not configured."; return false; }
            string runtime = LocalRuntime.Resolve(c.RuntimeDirectory, c.ModelsRoot);
            if (runtime == null) { reason = "Local engine runtime not found - see Settings > Engine"; return false; }
            FailedRuntime failed = failedRuntime;
            if (failed != null && String.Equals(runtime, failed.Path, StringComparison.OrdinalIgnoreCase))
            {
                string currentStamp = RuntimeSecurity.DirectoryStamp(runtime);
                if (currentStamp == failed.Stamp)
                {
                    reason = failed.Reason ?? RuntimeSecurity.VerificationFailedMessage;
                    return false;
                }
                failedRuntime = null;
            }
            if (!IsFakeWorker(c))
            {
                string quickProblem = RuntimeSecurity.QuickCheckLayout(runtime);
                if (quickProblem != null) { reason = quickProblem; return false; }
            }
            if (LocalModels.Scan(c.ModelsRoot).Count == 0) { reason = "No local model installed - see Settings > Models"; return false; }
            reason = null;
            return true;
        }

        public bool IsWorkerRunning { get { AsrClient c = client; return c != null && c.IsRunning; } }

        // Returns the currently planned model tier, backend and hardware facts for live-preview scheduling.
        public bool TryGetPlanInfo(out LocalModelTier tier, out AsrBackend backend, out long freeVramMiB)
        {
            tier = LocalModelTier.Other;
            backend = AsrBackend.Cpu;
            freeVramMiB = -1;
            LocalEngineConfig c = config;
            LocalPlan plan;
            string message;
            if (!Plan(c, out plan, out message)) return false;
            tier = plan.Model.Tier;
            backend = plan.Backend;
            freeVramMiB = Facts().FreeVramMiB;
            return true;
        }

        // Runs one rolling-window preview on the already-loaded worker without blocking final Transcribe.
        public AsrPreviewResult Preview(float[] pcm16k, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken))
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.NotLoaded, "Worker not ready.");
            return c.Preview(pcm16k, windowStartMs, revision, vocabulary, timeoutMs, cancellation);
        }

        // Aborts any in-flight preview immediately (called at key-up before final Transcribe).
        public void CancelPreview()
        {
            AsrClient c = client;
            if (c != null) c.CancelPreview();
        }

        public void Prewarm()
        {
            Prewarm(AsrTimestamps.None);
        }

        internal void Prewarm(AsrTimestamps timestamps)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    lock (gate)
                    {
                        if (disposed) return;
                        LocalEngineConfig c = config;
                        LocalPlan plan;
                        string message;
                        if (!Plan(c, out plan, out message)) return;
                        EnsureLoaded(c, plan, plan.Backend, timestamps);
                    }
                }
                catch (Exception error) { Log("Local prewarm failed: " + error.GetType().Name); }
            });
        }

        // A Cancel() issued after this call began cancels it (whether it is running or still
        // waiting for gate); a later call never clears that cancel.
        public LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary)
        {
            return Transcribe(pcm16k, vocabulary, AsrTimestamps.None);
        }

        internal LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary, AsrTimestamps timestamps)
        {
            CancelPreview();
            long epoch = Interlocked.Read(ref cancelEpoch);
            lock (gate)
            {
                LocalOutcome outcome = new LocalOutcome();
                outcome.AudioSeconds = pcm16k == null ? 0 : pcm16k.Length / (double)TranscribeRequest.SampleRate;
                if (disposed) return Fail(outcome, AsrError.NotInitialized, "The local engine was closed.");
                if (Cancelled(epoch)) return Fail(outcome, AsrError.Cancelled, "Cancelled.");
                LocalEngineConfig c = config;
                LocalPlan plan;
                string message;
                if (!Plan(c, out plan, out message)) return Fail(outcome, AsrError.ModelNotFound, message);
                outcome.ModelId = plan.Model.Id;
                bool hasSound = TranscriberPolicy.HasSound(pcm16k);

                AsrBackend backend = plan.Backend;
                RunOnce(c, plan, backend, pcm16k, vocabulary, outcome, epoch, timestamps);
                if (backend == AsrBackend.Vulkan && !Cancelled(epoch))
                {
                    bool backendFailed = (!outcome.Ok && (outcome.Error == AsrError.RunFailed || outcome.Error == AsrError.BackendUnavailable
                                                          || outcome.Error == AsrError.LoadFailed || outcome.Error == AsrError.WorkerCrashed))
                                         || (outcome.Ok && hasSound && String.IsNullOrWhiteSpace(outcome.Text))
                                         || (outcome.Ok && String.Equals(outcome.Backend, "cpu", StringComparison.OrdinalIgnoreCase));
                    if (backendFailed)
                    {
                        Strike(c, plan.Model.Id, outcome.Ok ? "Vulkan produced no text or fell back to CPU" : outcome.Error + ": " + outcome.Message);
                        if (!String.Equals(outcome.Backend, "cpu", StringComparison.OrdinalIgnoreCase) || !outcome.Ok)
                        {
                            LocalOutcome retry = new LocalOutcome();
                            retry.AudioSeconds = outcome.AudioSeconds;
                            retry.ModelId = plan.Model.Id;
                            RunOnce(c, plan, AsrBackend.Cpu, pcm16k, vocabulary, retry, epoch, timestamps);
                            retry.RetriedOnCpu = true;
                            outcome = retry;
                        }
                    }
                    else if (outcome.Ok) Succeeded(c, plan.Model.Id);
                }
                return outcome;
            }
        }

        internal DiarizeResult Diarize(string modelPath, string wavPath)
        {
            CancelPreview();
            lock (gate)
            {
                if (disposed || config == null)
                    return DiarizeResult.Failure(0, AsrError.NotInitialized, "The local engine was closed.");
                LocalEngineConfig cfg = config;
                loadedKey = null;
                diarizing = true;
                try { return Client(cfg).Diarize(modelPath, wavPath, cfg.MaxSystemRamPercent); }
                finally { diarizing = false; }
            }
        }

        // Cancels the dictation take (running or waiting for gate). A running speaker-labelling pass is
        // not a take: Esc must not cancel it and silently drop the meeting's labels.
        public void Cancel()
        {
            Interlocked.Increment(ref cancelEpoch);
            AsrClient c = client;
            if (c != null && !diarizing) c.Cancel();
        }

        // Stops the worker now; the next take starts it again.
        public void Stop()
        {
            AsrClient stale;
            lock (gate) { stale = client; client = null; loadedKey = null; }
            if (stale != null) stale.Dispose();
        }

        public void Dispose()
        {
            lock (gate) disposed = true;
            Interlocked.Increment(ref cancelEpoch);
            AsrClient c = client;
            if (c != null) c.Cancel();   // shutdown also stops a labelling pass
            Stop();
        }

        // Load + transcribe a generated 1 s tone (no user audio); reports the load and run times.
        public static LocalOutcome SelfTest(LocalEngineConfig config, LocalHardwareFacts facts)
        {
            using (LocalTranscriber local = new LocalTranscriber(delegate { return facts ?? LocalHardwareFacts.Unknown(); }))
            {
                local.Configure(config);
                LocalOutcome outcome = new LocalOutcome();
                lock (local.gate)
                {
                    LocalPlan plan;
                    string message;
                    LocalEngineConfig c = local.config;
                    if (!local.Plan(c, out plan, out message)) return Fail(outcome, AsrError.ModelNotFound, message);
                    float[] tone = new float[TranscribeRequest.SampleRate];
                    for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.1 * Math.Sin(2 * Math.PI * 440 * i / TranscribeRequest.SampleRate));
                    outcome.ModelId = plan.Model.Id;
                    local.RunOnce(c, plan, plan.Backend, tone, null, outcome, Interlocked.Read(ref local.cancelEpoch), AsrTimestamps.None);
                }
                return outcome;
            }
        }

        private bool Cancelled(long epoch)
        {
            return Interlocked.Read(ref cancelEpoch) != epoch;
        }

        private bool Plan(LocalEngineConfig c, out LocalPlan plan, out string message)
        {
            plan = null;
            if (c == null) { message = "The local engine is not configured."; return false; }
            if (LocalRuntime.Resolve(c.RuntimeDirectory, c.ModelsRoot) == null) { message = "Local engine runtime not found."; return false; }
            IList<LocalModelInfo> installed = LocalModels.Scan(c.ModelsRoot);
            if (installed.Count == 0) { message = "No local model is installed."; return false; }
            LocalHardwareFacts facts = Facts();
            BenchStore bench = null;
            try { bench = new BenchStore(c.ModelsRoot); }
            catch (ArgumentException) { }
            catch (IOException) { }
            catch (NotSupportedException) { }
            string key = facts.Key;
            plan = LocalModelResolver.Resolve(installed, c.ModelId, c.Backend, facts, delegate(string id)
            {
                BenchRecord record = bench == null ? null : bench.Get(key, id, AsrBackend.Vulkan);
                return record != null && record.Status == "bad";
            });
            message = plan == null ? "No usable local model." : "";
            return plan != null;
        }

        private LocalHardwareFacts Facts()
        {
            try { return (factsProvider == null ? null : factsProvider()) ?? LocalHardwareFacts.Unknown(); }
            catch (Exception) { return LocalHardwareFacts.Unknown(); }
        }

        private AsrClient Client(LocalEngineConfig c)
        {
            string key = c.ProcessKey();
            if (client != null && clientKey == key) return client;
            if (client != null) client.Dispose();
            string resolved = LocalRuntime.Resolve(c.RuntimeDirectory, c.ModelsRoot);
            if (!IsFakeWorker(c) && !String.IsNullOrEmpty(resolved)
                && !String.Equals(resolved, aclWarnedPath, StringComparison.OrdinalIgnoreCase))
            {
                aclWarnedPath = resolved;
                string aclWarning = RuntimeSecurity.CheckDirectoryAcl(resolved);
                if (aclWarning != null) Log("WARNING: " + aclWarning);
            }
            AsrClientOptions options = new AsrClientOptions();
            options.WorkerPath = c.WorkerPath;
            options.WorkerArguments = c.WorkerArguments;
            options.RuntimeDirectory = resolved;
            options.IdleUnload = TimeSpan.FromMinutes(Math.Max(1, Math.Min(240, c.IdleMinutes)));
            client = new AsrClient(options);
            clientKey = key;
            loadedKey = null;
            return client;
        }

        private AsrLoadResult EnsureLoaded(LocalEngineConfig cfg, LocalPlan plan, AsrBackend backend, AsrTimestamps timestamps)
        {
            AsrClient c = Client(cfg);
            AsrLoadRequest request = new AsrLoadRequest();
            request.ModelPath = plan.Model.FilePath;
            request.Backend = backend;
            request.Style = cfg.Style;
            request.Timestamps = timestamps;
            request.MaxSystemRamPercent = cfg.MaxSystemRamPercent;
            request.AllowCpuFallback = true;
            string key = request.ModelPath + "|" + backend + "|" + request.Style + "|" + timestamps;
            if (loadedKey == key && c.IsRunning && lastLoad != null && lastLoad.Ok) return lastLoad;
            AsrLoadResult result = c.Load(request);
            lastLoad = result;
            loadedKey = result.Ok ? key : null;
            if (result.Error == AsrError.RuntimeVerificationFailed)
            {
                string runtime = LocalRuntime.Resolve(cfg.RuntimeDirectory, cfg.ModelsRoot);
                failedRuntime = new FailedRuntime(
                    runtime,
                    RuntimeSecurity.DirectoryStamp(runtime),
                    String.IsNullOrEmpty(result.Message) ? RuntimeSecurity.VerificationFailedMessage : result.Message);
            }
            else if (result.Ok)
            {
                failedRuntime = null;
            }
            Log("Local model " + plan.Model.Id + " load on " + BenchStore.Name(backend) + ": " + result.Error
                + (result.Ok ? " (" + result.BackendUsed + ", " + Math.Round(result.LoadMs) + " ms)" : " " + result.Message));
            return result;
        }

        private void RunOnce(LocalEngineConfig cfg, LocalPlan plan, AsrBackend backend, float[] pcm, string[] vocabulary,
            LocalOutcome outcome, long epoch, AsrTimestamps timestamps)
        {
            outcome.Backend = BenchStore.Name(backend);
            AsrLoadResult load = EnsureLoaded(cfg, plan, backend, timestamps);
            outcome.LoadMs = load.LoadMs;
            if (!load.Ok) { Fail(outcome, load.Error, load.Message); return; }
            outcome.Backend = load.BackendUsed ?? outcome.Backend;   // "cpu" after a Vulkan fallback counts as a strike in Transcribe
            if (pcm == null || pcm.Length == 0) { Fail(outcome, AsrError.BadAudio, "No audio was recorded."); return; }
            StringBuilder text = new StringBuilder();
            List<AsrWord> words = timestamps == AsrTimestamps.Word ? new List<AsrWord>() : null;
            for (int offset = 0; offset < pcm.Length; offset += TranscribeRequest.MaxSamples)
            {
                if (Cancelled(epoch)) { Fail(outcome, AsrError.Cancelled, "Cancelled."); return; }
                int count = Math.Min(TranscribeRequest.MaxSamples, pcm.Length - offset);
                float[] piece = pcm;
                if (offset != 0 || count != pcm.Length)
                {
                    piece = new float[count];
                    Array.Copy(pcm, offset, piece, 0, count);
                }
                AsrTranscription result = client.Transcribe(piece, vocabulary);
                if (!result.Ok) { Fail(outcome, result.Error, result.Message); return; }
                outcome.RunMs += result.RunMs;
                outcome.Suspect |= result.Suspect;
                if (!String.IsNullOrEmpty(result.BackendUsed)) outcome.Backend = result.BackendUsed;
                string part = (result.Text ?? "").Trim();
                if (part.Length > 0) { if (text.Length > 0) text.Append(' '); text.Append(part); }
                if (words != null)
                {
                    long offsetMs = (long)offset * 1000 / TranscribeRequest.SampleRate;
                    foreach (AsrWord word in result.Words)
                        words.Add(new AsrWord { StartMs = word.StartMs + offsetMs, EndMs = word.EndMs + offsetMs, Text = word.Text });
                }
            }
            outcome.Ok = true;
            outcome.Error = AsrError.Ok;
            outcome.Text = text.ToString();
            if (words != null) outcome.Words = words.ToArray();
        }

        private void Strike(LocalEngineConfig c, string modelId, string reason)
        {
            string key = Facts().Key + "|" + modelId;
            int count;
            strikes.TryGetValue(key, out count);
            strikes[key] = ++count;
            Log("Vulkan problem with " + modelId + " (" + count + "/" + VulkanStrikes + "): " + reason);
            if (count < VulkanStrikes) return;
            PutBench(c, modelId, "bad", reason);
            Log("Vulkan marked bad for " + modelId + "; using CPU from now on.");
        }

        private void Succeeded(LocalEngineConfig c, string modelId)
        {
            string key = Facts().Key + "|" + modelId;
            strikes.Remove(key);
            try
            {
                BenchStore bench = new BenchStore(c.ModelsRoot);
                if (bench.Get(Facts().Key, modelId, AsrBackend.Vulkan) == null) PutBench(c, modelId, "ok", "");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }

        private void PutBench(LocalEngineConfig c, string modelId, string status, string reason)
        {
            try
            {
                BenchRecord record = new BenchRecord();
                record.Status = status;
                record.Reason = reason;
                record.Wer = status == "ok" ? 0 : 1;
                record.CheckedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                new BenchStore(c.ModelsRoot).Put(Facts().Key, modelId, AsrBackend.Vulkan, record);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
        }

        private static LocalOutcome Fail(LocalOutcome outcome, AsrError error, string message)
        {
            outcome.Ok = false;
            outcome.Error = error;
            outcome.Message = message ?? "";
            outcome.Text = "";
            return outcome;
        }

        private void Log(string line)
        {
            Action<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(line); }
            catch (Exception) { }
        }
    }
}
