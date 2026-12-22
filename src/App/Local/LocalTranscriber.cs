using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
        public LocalModelPreset Preset = LocalModelPreset.Auto;
        public AsrStyle Style = AsrStyle.Clean;
        public int IdleMinutes = 5;
        public byte MaxSystemRamPercent = MemoryGate.DefaultMaxSystemPercent;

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
        public bool Truncated;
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
        private readonly HashSet<string> vulkanVerifiedWorking = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
        private string loadedModelId;      // resident model id (for Plan's no-double-count discount)
        private long loadedModelBytes;
        private string warmedKey;          // loadedKey + worker generation whose Vulkan shaders were warmed up
        private AsrLoadResult lastLoad;
        private volatile FailedRuntime failedRuntime;
        private string aclWarnedPath;
        private long cancelEpoch;          // Cancel() bumps it; a call is cancelled when it changes after the call began
        private volatile bool keepSmaller;   // Auto took a smaller model for lack of RAM: stay with it until StartNewJob
        private volatile bool diarizing;   // a meeting speaker-labelling pass owns the worker; take Cancel() leaves it alone
        private bool disposed;
        private int recycleInFlight;         // Interlocked single-flight guard for RecycleAfterResume
        private bool skipNextVulkanStrike;   // under gate: the first Vulkan take after a resume recycle is not struck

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
                if (client != null && key != clientKey) { stale = client; client = null; loadedKey = null; loadedModelId = null; loadedModelBytes = 0; warmedKey = null; }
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
            if (runtime == null) { reason = "Local engine runtime not found - see Settings > Advanced"; return false; }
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
            if (LocalModels.Scan(c.ModelsRoot).Count == 0) { reason = "No local model installed - see Settings > Advanced"; return false; }
            reason = null;
            return true;
        }

        public bool IsWorkerRunning { get { AsrClient c = client; return c != null && c.IsRunning; } }

        // Returns the currently planned model tier, backend and hardware facts for live-preview scheduling.
        public bool TryGetPlanInfo(out LocalModelTier tier, out AsrBackend backend, out long freeVramMiB)
        {
            string modelId;
            return TryGetPlanInfo(out tier, out backend, out freeVramMiB, out modelId);
        }

        // Also returns the resolved model id, so the Settings UI / logs can show which model
        // the configured preset picked.
        public bool TryGetPlanInfo(out LocalModelTier tier, out AsrBackend backend, out long freeVramMiB, out string modelId)
        {
            tier = LocalModelTier.Other;
            backend = AsrBackend.Cpu;
            freeVramMiB = -1;
            modelId = "";
            LocalEngineConfig c = config;
            LocalPlan plan;
            string message;
            if (!Plan(c, out plan, out message)) return false;
            tier = plan.Model.Tier;
            backend = plan.Backend;
            freeVramMiB = Facts().FreeVramMiB;
            modelId = plan.Model.Id ?? "";
            return true;
        }

        // Runs one rolling-window preview on the already-loaded worker without blocking final Transcribe.
        public AsrPreviewResult Preview(float[] pcm16k, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.NotLoaded, "Worker not ready.");
            // No explicit override: use the current config style so toggling Clean/Verbatim
            // updates live previews immediately instead of sticking to the load-time style.
            if (styleOverride == 0)
            {
                LocalEngineConfig cfg = config;
                if (cfg != null) styleOverride = cfg.Style == AsrStyle.Verbatim ? (byte)2 : (byte)1;
            }
            return c.Preview(pcm16k, windowStartMs, revision, vocabulary, timeoutMs, cancellation, bypassVad, styleOverride);
        }

        // Direct Int16 preview over the already-loaded worker (no float[] materialized).
        public AsrPreviewResult PreviewInt16(Int16SegmentWriter segments, int sampleCount, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.NotLoaded, "Worker not ready.");
            if (styleOverride == 0)
            {
                LocalEngineConfig cfg = config;
                if (cfg != null) styleOverride = cfg.Style == AsrStyle.Verbatim ? (byte)2 : (byte)1;
            }
            return c.PreviewInt16(segments, sampleCount, windowStartMs, revision, vocabulary, timeoutMs, cancellation, bypassVad, styleOverride);
        }

        public AsrPreviewResult PreviewInt16(short[] pcm16, int offset, int count, long windowStartMs, ulong revision, string[] vocabulary, int timeoutMs,
            CancellationToken cancellation = default(CancellationToken), bool bypassVad = false, byte styleOverride = 0)
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return AsrPreviewResult.Failure(0, revision, windowStartMs, AsrError.NotLoaded, "Worker not ready.");
            if (styleOverride == 0)
            {
                LocalEngineConfig cfg = config;
                if (cfg != null) styleOverride = cfg.Style == AsrStyle.Verbatim ? (byte)2 : (byte)1;
            }
            return c.PreviewInt16(pcm16, offset, count, windowStartMs, revision, vocabulary, timeoutMs, cancellation, bypassVad, styleOverride);
        }

        // Convenience shape for fire-and-forget previews: window at the take origin, 8 s timeout.
        public AsrPreviewResult PreviewInt16(Int16SegmentWriter segments, int sampleCount, ulong revision, string[] vocabulary, AsrStyle? styleOverride = null)
        {
            byte overrideByte = 0;
            if (styleOverride.HasValue) overrideByte = styleOverride.Value == AsrStyle.Verbatim ? (byte)2 : (byte)1;
            return PreviewInt16(segments, sampleCount, 0, revision, vocabulary, 8000, default(CancellationToken), false, overrideByte);
        }

        // Aborts any in-flight preview immediately (called at key-up before final Transcribe).
        public void CancelPreview()
        {
            AsrClient c = client;
            if (c != null) c.CancelPreview();
        }

        // A take or meeting begins while no other runs: Auto may go back to the better model. Within one it
        // never does, so a PC near the RAM limit does not load the two in turns.
        internal void StartNewJob()
        {
            keepSmaller = false;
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
                        AsrLoadResult load = EnsureLoaded(c, plan, plan.Backend, timestamps);
                        WarmVulkanShaders(c, plan, load);
                    }
                }
                catch (Exception error) { Log("Local prewarm failed: " + error.GetType().Name); }
            });
        }

        // After sleep or a display-driver reset the worker's Vulkan device may be dead. Replaces a
        // running worker with a fresh one and forgives the first Vulkan failure that follows, since
        // the GPU may still be settling. Does nothing to a stopped or idle-unloaded engine. Returns
        // at once: gate can be held for a whole run, so all waiting happens on the thread pool.
        public void RecycleAfterResume()
        {
            if (Interlocked.CompareExchange(ref recycleInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    AsrClient stale;
                    lock (gate)
                    {
                        stale = client;
                        if (disposed || stale == null || !stale.IsRunning) return;
                        skipNextVulkanStrike = true;
                        client = null;
                        loadedKey = null;
                        loadedModelId = null;
                        loadedModelBytes = 0;
                        warmedKey = null;
                        lastLoad = null;
                    }
                    // Can wait several seconds for a hung worker, so never under gate.
                    try { stale.Dispose(); }
                    catch (Exception) { }
                    Log("Local worker recycled after resume.");
                    if (!disposed) Prewarm();
                }
                catch (Exception error) { Log("Local recycle failed: " + error.GetType().Name); }
                finally { Interlocked.Exchange(ref recycleInFlight, 0); }
            });
        }

        // The worker reported that its model is gone (memory pressure unload, worker restart):
        // forget the cached load and reload once in the background. Never blocks; when gate is
        // busy a load or run is already in progress and reloads by itself.
        public void NoteWorkerModelUnloaded()
        {
            if (!Monitor.TryEnter(gate)) return;
            bool reload;
            try
            {
                reload = !disposed && client != null;   // a stopped engine stays stopped
                loadedKey = null;
                loadedModelId = null;
                loadedModelBytes = 0;
                warmedKey = null;
            }
            finally { Monitor.Exit(gate); }
            if (reload) Prewarm();
        }

        // One tiny silent preview on a freshly loaded Vulkan model compiles the compute pipelines
        // now, in the background, instead of on the user's first word. Runs at most once per
        // model+backend key, never on a fake worker, and never fails prewarm (a Cancel() aborts
        // the preview through the client's preview cancellation and the result is ignored).
        internal static string WarmedKeyFor(string loadedKeyValue, int workerGeneration)
        {
            return loadedKeyValue + "|" + workerGeneration.ToString(CultureInfo.InvariantCulture);
        }

        internal static bool IsWarmed(string warmedKeyValue, string loadedKeyValue, int workerGeneration)
        {
            return loadedKeyValue != null && String.Equals(warmedKeyValue, WarmedKeyFor(loadedKeyValue, workerGeneration), StringComparison.Ordinal);
        }

        private void WarmVulkanShaders(LocalEngineConfig c, LocalPlan plan, AsrLoadResult load)
        {
            if (load == null || !load.Ok || plan == null || plan.Backend != AsrBackend.Vulkan) return;
            if (!String.Equals(load.BackendUsed, "vulkan", StringComparison.OrdinalIgnoreCase)) return;
            if (loadedKey == null) return;
            AsrClient currentClient = client;
            int generation = currentClient == null ? 0 : currentClient.WorkerGeneration;
            if (IsWarmed(warmedKey, loadedKey, generation)) return;
            if (IsFakeWorker(c)) return;
            try
            {
                // BypassVad: the silent warm-up window must ACTUALLY decode (compile Vulkan
                // shaders), not short-circuit on Silero silence. Only a reply where native
                // inference ran (!VadUsed) counts as warmed; a restarted worker (new
                // generation) always warms again.
                AsrPreviewResult warmed = Preview(new float[8000], 0, 0, null, 8000, default(CancellationToken), true);
                if (warmed != null && warmed.Ok && !warmed.VadUsed)
                {
                    AsrClient after = client;
                    int afterGeneration = after == null ? 0 : after.WorkerGeneration;
                    if (afterGeneration == generation) warmedKey = WarmedKeyFor(loadedKey, generation);
                }
            }
            catch (Exception) { }
        }

        // A Cancel() issued after this call began cancels it (whether it is running or still
        // waiting for gate); a later call never clears that cancel.
        public LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary)
        {
            return Transcribe(pcm16k, vocabulary, AsrTimestamps.None);
        }

        internal long CurrentCancelEpoch { get { return Interlocked.Read(ref cancelEpoch); } }

        internal LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary, long expectedCancelEpoch)
        {
            return Transcribe(pcm16k, vocabulary, AsrTimestamps.None,
                config == null ? AsrStyle.Clean : config.Style, expectedCancelEpoch);
        }

        internal LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary, AsrTimestamps timestamps)
        {
            return Transcribe(pcm16k, vocabulary, timestamps, config == null ? AsrStyle.Clean : config.Style);
        }

        internal LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary, AsrTimestamps timestamps, AsrStyle style)
        {
            return Transcribe(pcm16k, vocabulary, timestamps, style, CurrentCancelEpoch);
        }

        private LocalOutcome Transcribe(float[] pcm16k, string[] vocabulary, AsrTimestamps timestamps, AsrStyle style, long epoch)
        {
            LocalOutcome outcome = new LocalOutcome();
            outcome.AudioSeconds = pcm16k == null ? 0 : pcm16k.Length / (double)TranscribeRequest.SampleRate;
            if (Cancelled(epoch)) return Fail(outcome, AsrError.Cancelled, "Cancelled.");
            CancelPreview();
            lock (gate)
            {
                if (Cancelled(epoch)) return Fail(outcome, AsrError.Cancelled, "Cancelled.");
                if (disposed) return Fail(outcome, AsrError.NotInitialized, "The local engine was closed.");
                LocalEngineConfig c = config;
                LocalPlan plan;
                string message;
                if (!Plan(c, out plan, out message)) return Fail(outcome, AsrError.ModelNotFound, message);
                outcome.ModelId = plan.Model.Id;
                AsrBackend backend = plan.Backend;
                RunOnce(c, plan, backend, pcm16k, vocabulary, outcome, epoch, timestamps, style);
                if (TakeSmallerModel(c, outcome, ref plan))
                {
                    backend = plan.Backend;
                    outcome = new LocalOutcome { AudioSeconds = outcome.AudioSeconds, ModelId = plan.Model.Id };
                    RunOnce(c, plan, backend, pcm16k, vocabulary, outcome, epoch, timestamps, style);
                }
                return FinishWithVulkanPolicy(c, plan, backend, outcome, epoch,
                    delegate { return TranscriberPolicy.HasSound(pcm16k); },
                    delegate { return TranscriberPolicy.SpeechLevelSoundMs(pcm16k); },
                    delegate(AsrBackend retryBackend, LocalOutcome retryOutcome)
                    {
                        RunOnce(c, plan, retryBackend, pcm16k, vocabulary, retryOutcome, epoch, timestamps, style);
                    });
            }
        }

        // The load gate refused the model Auto wanted, for example because the memory guard had unloaded it
        // and RAM filled up since: the audio goes to the smaller model, if there is one. Callers hold gate.
        private bool TakeSmallerModel(LocalEngineConfig c, LocalOutcome outcome, ref LocalPlan plan)
        {
            if (outcome.Ok || outcome.Error != AsrError.InsufficientMemory || c.Preset != LocalModelPreset.Auto) return false;
            AsrClient current = client;
            if (current != null && current.ModelLoaded) return false;   // the run, not the load, was short of memory
            loadedKey = null;
            loadedModelId = null;
            loadedModelBytes = 0;
            bool before = keepSmaller;
            keepSmaller = true;
            LocalPlan smaller;
            string message;
            if (!Plan(c, out smaller, out message) || smaller.Model.Id == plan.Model.Id) { keepSmaller = before; return false; }
            plan = smaller;
            return true;
        }

        // Vulkan verdict for one finished first attempt: verify, strike after two confirmed
        // faults, and cross-check empty-on-sound results on CPU. Sound statistics are sampled
        // lazily through the providers (segment sources enumerate at most once, only here).
        private LocalOutcome FinishWithVulkanPolicy(LocalEngineConfig c, LocalPlan plan, AsrBackend backend, LocalOutcome outcome, long epoch,
            Func<bool> hasSoundProvider, Func<long> speechLevelMsProvider, Action<AsrBackend, LocalOutcome> runOnce)
        {
            if (backend != AsrBackend.Vulkan || Cancelled(epoch) || outcome.Error == AsrError.Cancelled) return outcome;
            // Single-shot: the first Vulkan verdict after a resume recycle uses up the exemption,
            // whatever it is. Callers hold gate.
            bool exemptStrike = skipNextVulkanStrike;
            skipNextVulkanStrike = false;
            bool fellBackToCpu = String.Equals(outcome.Backend, "cpu", StringComparison.OrdinalIgnoreCase);
            string verifyKey = Facts().Key + "|" + plan.Model.Id;
            if (outcome.Ok && !fellBackToCpu && !String.IsNullOrWhiteSpace(outcome.Text))
                vulkanVerifiedWorking.Add(verifyKey);
            bool verifiedWorking = vulkanVerifiedWorking.Contains(verifyKey);
            // InsufficientMemory (system RAM pressure) and MemoryLimit (the worker's own cap) are not
            // GPU instability: retry on CPU below but never strike Vulkan (no bench "bad" mark) for them.
            bool memoryFailed = !outcome.Ok && (outcome.Error == AsrError.InsufficientMemory || outcome.Error == AsrError.MemoryLimit);
            bool hardFailed = (!outcome.Ok && (outcome.Error == AsrError.RunFailed || outcome.Error == AsrError.BackendUnavailable
                                                  || outcome.Error == AsrError.LoadFailed || outcome.Error == AsrError.WorkerCrashed
                                                  || outcome.Error == AsrError.Timeout))
                                 || (outcome.Ok && fellBackToCpu);
            // Only speech-level audio (>= 200 ms above -36 dBFS) can prove Vulkan missed text;
            // quieter noise is trusted as non-speech, especially once Vulkan has already
            // produced text for this model in this session (substantial clips still cross-check).
            bool emptyOnSound = false;
            if (outcome.Ok && !fellBackToCpu && String.IsNullOrWhiteSpace(outcome.Text))
            {
                long speechLevelMs = speechLevelMsProvider();
                emptyOnSound = hasSoundProvider() && speechLevelMs >= TranscriberPolicy.SpeechLevelMinMs
                    && (!verifiedWorking || speechLevelMs >= 1500);
            }
            if (hardFailed || memoryFailed)
            {
                if (hardFailed && !exemptStrike) Strike(c, plan.Model.Id, outcome.Ok ? "Vulkan produced no text or fell back to CPU" : outcome.Error + ": " + outcome.Message);
                else if (hardFailed)
                {
                    Log("Vulkan problem with " + plan.Model.Id + " right after resume; not counted.");
                    // The cached CPU-fallback load would otherwise be struck on every later take
                    // without Vulkan ever being tried again, so make the next take load afresh.
                    if (outcome.Ok) loadedKey = null;
                }
                if (!String.Equals(outcome.Backend, "cpu", StringComparison.OrdinalIgnoreCase) || !outcome.Ok)
                {
                    LocalOutcome retry = new LocalOutcome();
                    retry.AudioSeconds = outcome.AudioSeconds;
                    retry.ModelId = plan.Model.Id;
                    runOnce(AsrBackend.Cpu, retry);
                    retry.RetriedOnCpu = true;
                    outcome = retry;
                }
            }
            else if (emptyOnSound)
            {
                // Empty text on speech-level audio is not yet a Vulkan fault: retry on CPU
                // first and strike only if CPU finds text Vulkan missed. If CPU is also
                // empty it was non-speech; return that without striking. Quiet noise and
                // short clips never reach here (see emptyOnSound), so no swap ping-pong.
                LocalOutcome retry = new LocalOutcome();
                retry.AudioSeconds = outcome.AudioSeconds;
                retry.ModelId = plan.Model.Id;
                runOnce(AsrBackend.Cpu, retry);
                retry.RetriedOnCpu = true;
                if (retry.Ok && !String.IsNullOrWhiteSpace(retry.Text))
                {
                    if (!exemptStrike) Strike(c, plan.Model.Id, "Vulkan produced no text where CPU found text");
                    else Log("Vulkan problem with " + plan.Model.Id + " right after resume; not counted.");
                }
                outcome = retry;
            }
            else if (outcome.Ok) Succeeded(c, plan.Model.Id);
            return outcome;
        }

        // Direct Int16 transcription: a single slice up to 10 minutes streams through the
        // segment writer without a PCM copy. Longer takes use a float snapshot of each
        // boundary search and range writers over the original segments for transcription.
        public LocalOutcome TranscribeInt16(Int16SegmentWriter segments, int sampleCount, string[] vocabulary,
            AsrStyle? styleOverride = null, AsrTimestamps? timestampsOverride = null)
        {
            return TranscribeInt16(segments, sampleCount, vocabulary, CurrentCancelEpoch, styleOverride, timestampsOverride);
        }

        internal LocalOutcome TranscribeInt16(Int16SegmentWriter segments, int sampleCount, string[] vocabulary,
            long expectedCancelEpoch, AsrStyle? styleOverride = null, AsrTimestamps? timestampsOverride = null)
        {
            AsrStyle style = styleOverride.HasValue ? styleOverride.Value : (config == null ? AsrStyle.Clean : config.Style);
            AsrTimestamps timestamps = timestampsOverride.HasValue ? timestampsOverride.Value : AsrTimestamps.None;
            if (segments == null)
            {
                segments = delegate(Action<short[], int, int> emit) { };
                sampleCount = 0;
            }
            return TranscribeInt16Core(segments, sampleCount, vocabulary, style, timestamps, expectedCancelEpoch);
        }

        public LocalOutcome TranscribeInt16(short[] pcm16, int offset, int count, string[] vocabulary,
            AsrStyle? styleOverride = null, AsrTimestamps? timestampsOverride = null)
        {
            long epoch = CurrentCancelEpoch;
            AsrStyle style = styleOverride.HasValue ? styleOverride.Value : (config == null ? AsrStyle.Clean : config.Style);
            AsrTimestamps timestamps = timestampsOverride.HasValue ? timestampsOverride.Value : AsrTimestamps.None;
            Int16SegmentWriter writer;
            int sampleCount;
            if (pcm16 != null && offset >= 0 && count >= 0 && offset <= pcm16.Length && count <= pcm16.Length - offset)
            {
                short[] source = pcm16;
                int sliceOffset = offset;
                int sliceCount = count;
                writer = delegate(Action<short[], int, int> emit) { emit(source, sliceOffset, sliceCount); };
                sampleCount = count;
            }
            else
            {
                writer = delegate(Action<short[], int, int> emit) { };
                sampleCount = 0;
            }
            return TranscribeInt16Core(writer, sampleCount, vocabulary, style, timestamps, epoch);
        }

        private LocalOutcome TranscribeInt16Core(Int16SegmentWriter source, int sampleCount, string[] vocabulary,
            AsrStyle style, AsrTimestamps timestamps, long epoch)
        {
            LocalOutcome outcome = new LocalOutcome();
            outcome.AudioSeconds = sampleCount < 0 ? 0 : sampleCount / (double)TranscribeRequest.SampleRate;
            if (Cancelled(epoch)) return Fail(outcome, AsrError.Cancelled, "Cancelled.");
            CancelPreview();
            lock (gate)
            {
                if (Cancelled(epoch)) return Fail(outcome, AsrError.Cancelled, "Cancelled.");
                if (disposed) return Fail(outcome, AsrError.NotInitialized, "The local engine was closed.");
                LocalEngineConfig c = config;
                LocalPlan plan;
                string message;
                if (!Plan(c, out plan, out message)) return Fail(outcome, AsrError.ModelNotFound, message);
                outcome.ModelId = plan.Model.Id;
                SegmentStats stats = new SegmentStats();
                AsrBackend backend = plan.Backend;
                RunOnceInt16(c, plan, backend, source, sampleCount, vocabulary, outcome, epoch, timestamps, style);
                if (TakeSmallerModel(c, outcome, ref plan))
                {
                    backend = plan.Backend;
                    outcome = new LocalOutcome { AudioSeconds = outcome.AudioSeconds, ModelId = plan.Model.Id };
                    RunOnceInt16(c, plan, backend, source, sampleCount, vocabulary, outcome, epoch, timestamps, style);
                }
                return FinishWithVulkanPolicy(c, plan, backend, outcome, epoch,
                    delegate { stats.EnsureComputed(source); return stats.HasSound; },
                    delegate { stats.EnsureComputed(source); return stats.SpeechLevelMs; },
                    delegate(AsrBackend retryBackend, LocalOutcome retryOutcome)
                    {
                        RunOnceInt16(c, plan, retryBackend, source, sampleCount, vocabulary, retryOutcome, epoch, timestamps, style);
                    });
            }
        }

        // Restricts a segment source to one [start, start + count) range: the source is replayed
        // per chunk (writers emit borrowed slices, so replay is allocation-free) and only the
        // overlapping part of each segment is forwarded.
        private static Int16SegmentWriter SegmentRangeWriter(Int16SegmentWriter source, long rangeStart, int rangeCount)
        {
            long rangeEnd = rangeStart + rangeCount;
            return delegate(Action<short[], int, int> emit)
            {
                long position = 0;
                source(delegate(short[] segment, int segOffset, int segCount)
                {
                    long segStart = position;
                    position += segCount;
                    long overlapStart = Math.Max(segStart, rangeStart);
                    long overlapEnd = Math.Min(segStart + segCount, rangeEnd);
                    if (overlapEnd > overlapStart)
                        emit(segment, segOffset + (int)(overlapStart - segStart), (int)(overlapEnd - overlapStart));
                });
            };
        }

        // Sound statistics over streamed Int16 segments, mirroring TranscriberPolicy's fixed
        // 100 ms windows (final partial window counts for HasSound only). Computed at most once.
        private sealed class SegmentStats
        {
            private const int WindowSamples = 1600;   // 100 ms at 16 kHz
            private double windowSum;
            private int windowCount;
            private bool computed;
            public bool HasSound { get; private set; }
            public long SpeechLevelMs { get; private set; }

            public void EnsureComputed(Int16SegmentWriter source)
            {
                if (computed) return;
                computed = true;
                if (source == null) return;
                source(delegate(short[] segment, int offset, int count) { Add(segment, offset, count); });
                if (windowCount > 0 && Math.Sqrt(windowSum / windowCount) >= TranscriberPolicy.SoundThresholdRms)
                    HasSound = true;
            }

            private void Add(short[] segment, int offset, int count)
            {
                if (segment == null || count <= 0) return;
                int start = offset < 0 ? 0 : offset;
                long stopLong = (long)start + count;
                int stop = stopLong > segment.Length ? segment.Length : (int)stopLong;
                for (int i = start; i < stop; i++)
                {
                    double v = segment[i] / 32768.0;
                    windowSum += v * v;
                    windowCount++;
                    if (windowCount >= WindowSamples)
                    {
                        double rms = Math.Sqrt(windowSum / WindowSamples);
                        if (rms >= TranscriberPolicy.SoundThresholdRms) HasSound = true;
                        if (rms >= TranscriberPolicy.SpeechLevelThresholdRms) SpeechLevelMs += TranscriberPolicy.SpeechLevelWindowMs;
                        windowSum = 0;
                        windowCount = 0;
                    }
                }
            }
        }

        private void RunOnceInt16(LocalEngineConfig cfg, LocalPlan plan, AsrBackend backend, Int16SegmentWriter source, int sampleCount,
            string[] vocabulary, LocalOutcome outcome, long epoch, AsrTimestamps timestamps, AsrStyle style)
        {
            outcome.Backend = BenchStore.Name(backend);
            AsrLoadResult load = EnsureLoaded(cfg, plan, backend, timestamps);
            outcome.LoadMs = load.LoadMs;
            if (!load.Ok) { Fail(outcome, load.Error, load.Message); return; }
            outcome.Backend = load.BackendUsed ?? outcome.Backend;
            if (source == null || sampleCount <= 0) { Fail(outcome, AsrError.BadAudio, "No audio was recorded."); return; }
            string text = "";
            int prevSeamSilenceMs = -1;
            List<AsrWord> words = timestamps == AsrTimestamps.Word ? new List<AsrWord>() : null;
            for (int coreStart = 0; coreStart < sampleCount;)
            {
                if (Cancelled(epoch)) { Fail(outcome, AsrError.Cancelled, "Cancelled."); return; }
                AudioChunk piece = PlanRequestChunk(null, source, sampleCount, coreStart);
                Int16SegmentWriter chunkWriter = piece.Start == 0 && piece.Length == sampleCount
                    ? source
                    : SegmentRangeWriter(source, piece.Start, piece.Length);
                AsrTranscription result = client.Transcribe(chunkWriter, piece.Length, vocabulary, style, timestamps);
                if (!result.Ok) { Fail(outcome, result.Error, result.Message); return; }
                outcome.RunMs += result.RunMs;
                outcome.Suspect |= result.Suspect;
                outcome.Truncated |= result.Truncated;
                if (!String.IsNullOrEmpty(result.BackendUsed)) outcome.Backend = result.BackendUsed;
                text = TextJoin.Join(text, result.Text, prevSeamSilenceMs);
                prevSeamSilenceMs = String.IsNullOrWhiteSpace(result.Text) ? -1 : piece.SeamSilenceMs;
                if (words != null) AppendRequestWords(words, result.Words, piece, sampleCount);
                coreStart = piece.CoreEnd;
            }
            outcome.Ok = true;
            outcome.Error = AsrError.Ok;
            outcome.Text = text;
            if (words != null) outcome.Words = words.ToArray();
        }

        // ---- Native streaming passthrough (worker must already be loaded via Transcribe/Prewarm) --

        public bool SupportsStreaming
        {
            get { AsrLoadResult load = lastLoad; return load != null && load.Ok && load.SupportsStreaming; }
        }

        public long MaxAudioMs
        {
            get { AsrLoadResult load = lastLoad; return load != null && load.Ok ? load.MaxAudioMs : 0; }
        }

        public StreamUpdateResult StreamBegin(StreamBeginRequest request)
        {
            if (disposed) return StreamUpdateResult.Failure(request == null ? 0 : request.Id, AsrError.NotLoaded, "The local engine was closed.");
            if (request == null) request = new StreamBeginRequest();
            lock (gate)
            {
                LocalEngineConfig c = config;
                LocalPlan plan;
                string message;
                if (!Plan(c, out plan, out message)) return StreamUpdateResult.Failure(request.Id, AsrError.ModelNotFound, message);
                AsrLoadResult load = EnsureLoaded(c, plan, plan.Backend, request.Timestamps);
                if (!load.Ok) return StreamUpdateResult.Failure(request.Id, load.Error, load.Message);
                AsrClient clientStream = client;
                if (clientStream == null) return StreamUpdateResult.Failure(request.Id, AsrError.NotLoaded, "Worker not ready.");
                return clientStream.StreamBegin(request);
            }
        }

        public StreamUpdateResult StreamFeed(float[] pcm16k)
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Worker not ready.");
            return c.StreamFeed(pcm16k);
        }

        // Direct Int16 stream feeds (no float[] materialized on either hop).
        public StreamUpdateResult StreamFeedInt16(Int16SegmentWriter segments, int sampleCount)
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Worker not ready.");
            return c.StreamFeedInt16(segments, sampleCount);
        }

        public StreamUpdateResult StreamFeedInt16(short[] pcm16, int offset, int count)
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Worker not ready.");
            return c.StreamFeedInt16(pcm16, offset, count);
        }

        public StreamUpdateResult StreamFinalize()
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Worker not ready.");
            return c.StreamFinalize();
        }

        public StreamUpdateResult StreamReset()
        {
            AsrClient c = client;
            if (disposed || c == null || !c.IsRunning)
                return StreamUpdateResult.Failure(0, AsrError.NotLoaded, "Worker not ready.");
            return c.StreamReset();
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
                loadedModelId = null;
                loadedModelBytes = 0;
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
            lock (gate) { stale = client; client = null; loadedKey = null; loadedModelId = null; loadedModelBytes = 0; warmedKey = null; }
            keepSmaller = false;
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
                    local.RunOnce(c, plan, plan.Backend, tone, null, outcome, Interlocked.Read(ref local.cancelEpoch), AsrTimestamps.None, c == null ? AsrStyle.Clean : c.Style);
                }
                return outcome;
            }
        }

        private bool Cancelled(long epoch)
        {
            return CurrentCancelEpoch != epoch;
        }

        internal delegate bool MemoryReading(out ulong total, out ulong available);
        internal MemoryReading SystemMemory = LocalMemory.TryGetSystem;   // tests fake the reading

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
            DateTime nowUtc = DateTime.UtcNow;
            ulong totalRamBytes, availableRamBytes;
            if (!SystemMemory(out totalRamBytes, out availableRamBytes)) { totalRamBytes = 0; availableRamBytes = 0; }
            // No double-counting: a candidate already resident in the running worker adds no
            // new RAM, so its projected load is discounted to zero by the resolver.
            AsrClient currentClient = client;
            string residentModelId = null;
            long residentModelBytes = 0;
            if (loadedKey != null && currentClient != null && currentClient.IsRunning
                && (c.Preset != LocalModelPreset.Auto || currentClient.ModelLoaded))
            {
                residentModelId = loadedModelId;
                residentModelBytes = loadedModelBytes;
            }
            plan = LocalModelResolver.Resolve(installed, c.ModelId, c.Backend, facts, delegate(string id)
            {
                BenchRecord record = bench == null ? null : bench.Get(key, id, AsrBackend.Vulkan);
                return BenchStore.IsBadUnexpired(record, nowUtc);
            }, c.Preset, availableRamBytes, totalRamBytes, residentModelId, residentModelBytes, keepSmaller);
            if (plan != null && plan.ShortOfMemory) keepSmaller = true;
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
            loadedModelId = null;
            loadedModelBytes = 0;
            warmedKey = null;   // a fresh worker process has cold Vulkan shaders again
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
            request.IntegratedGpu = Facts().IntegratedGpu;
            request.VadModelPath = LocalModels.FindVadModelPath(cfg.ModelsRoot);
            // Style/Timestamps are per-run (sent on each TranscribeRequest), so they never reload.
            string key = request.ModelPath + "|" + backend + "|" + (request.VadModelPath ?? "");
            if (loadedKey == key && c.IsRunning && lastLoad != null && lastLoad.Ok) return lastLoad;
            AsrLoadResult result = c.Load(request);
            lastLoad = result;
            // Keyed by the requested backend even on a CPU fallback: the cached load (BackendUsed
            // "cpu") is reused and Transcribe's strike logic runs per take until bench marks it bad.
            loadedKey = result.Ok ? key : null;
            loadedModelId = result.Ok ? plan.Model.Id : null;
            loadedModelBytes = result.Ok ? plan.Model.SizeBytes : 0;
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
            LocalOutcome outcome, long epoch, AsrTimestamps timestamps, AsrStyle style)
        {
            outcome.Backend = BenchStore.Name(backend);
            AsrLoadResult load = EnsureLoaded(cfg, plan, backend, timestamps);
            outcome.LoadMs = load.LoadMs;
            if (!load.Ok) { Fail(outcome, load.Error, load.Message); return; }
            outcome.Backend = load.BackendUsed ?? outcome.Backend;   // "cpu" after a Vulkan fallback counts as a strike in Transcribe
            if (pcm == null || pcm.Length == 0) { Fail(outcome, AsrError.BadAudio, "No audio was recorded."); return; }
            string text = "";
            int prevSeamSilenceMs = -1;
            List<AsrWord> words = timestamps == AsrTimestamps.Word ? new List<AsrWord>() : null;
            for (int coreStart = 0; coreStart < pcm.Length;)
            {
                if (Cancelled(epoch)) { Fail(outcome, AsrError.Cancelled, "Cancelled."); return; }
                AudioChunk chunk = PlanRequestChunk(pcm, null, pcm.Length, coreStart);
                float[] piece = pcm;
                if (chunk.Start != 0 || chunk.Length != pcm.Length)
                {
                    piece = new float[chunk.Length];
                    Array.Copy(pcm, chunk.Start, piece, 0, chunk.Length);
                }
                AsrTranscription result = client.Transcribe(piece, vocabulary, style, timestamps);
                if (!result.Ok) { Fail(outcome, result.Error, result.Message); return; }
                outcome.RunMs += result.RunMs;
                outcome.Suspect |= result.Suspect;
                outcome.Truncated |= result.Truncated;
                if (!String.IsNullOrEmpty(result.BackendUsed)) outcome.Backend = result.BackendUsed;
                text = TextJoin.Join(text, result.Text, prevSeamSilenceMs);
                prevSeamSilenceMs = String.IsNullOrWhiteSpace(result.Text) ? -1 : chunk.SeamSilenceMs;
                if (words != null) AppendRequestWords(words, result.Words, chunk, pcm.Length);
                coreStart = chunk.CoreEnd;
            }
            outcome.Ok = true;
            outcome.Error = AsrError.Ok;
            outcome.Text = text;
            if (words != null) outcome.Words = words.ToArray();
        }

        internal static AudioChunk PlanRequestChunk(float[] pcm, Int16SegmentWriter source, int total, int coreStart)
        {
            int sampleRate = TranscribeRequest.SampleRate;
            int pad = sampleRate / 8; // 125 ms on either side gives 250 ms of shared audio
            AudioChunk chunk = new AudioChunk { CoreStart = coreStart, Start = Math.Max(0, coreStart - pad) };
            int maxSamples = TranscribeRequest.MaxSamples;
            if (total - chunk.Start <= maxSamples)
            {
                chunk.CoreEnd = total;
                chunk.Length = total - chunk.Start;
                return chunk;
            }

            int searchLimit = chunk.Start + maxSamples - pad;
            int searchStart = searchLimit - 5 * sampleRate;
            int searchEnd = searchLimit - sampleRate / 10;
            if (pcm != null)
            {
                chunk.CoreEnd = AudioChunker.FindQuietSplitWithSilence(pcm, searchStart, searchEnd, sampleRate,
                    out chunk.SeamSilenceMs);
            }
            else
            {
                float[] search = new float[searchLimit - searchStart];
                int written = 0;
                SegmentRangeWriter(source, searchStart, search.Length)(delegate(short[] segment, int offset, int count)
                {
                    for (int i = 0; i < count; i++) search[written++] = segment[offset + i] / 32768.0f;
                });
                // Let the request report an invalid or stale audio source if it cannot supply
                // the search range. Do not treat the unwritten buffer as measured silence.
                chunk.CoreEnd = written == search.Length
                    ? searchStart + AudioChunker.FindQuietSplitWithSilence(search, 0, searchEnd - searchStart,
                        sampleRate, out chunk.SeamSilenceMs)
                    : searchLimit;
            }
            chunk.Length = chunk.CoreEnd + pad - chunk.Start;
            return chunk;
        }

        private static void AppendRequestWords(List<AsrWord> words, AsrWord[] requestWords, AudioChunk chunk, int total)
        {
            int sampleRate = TranscribeRequest.SampleRate;
            long offsetMs = chunk.Start * 1000L / sampleRate;
            foreach (AsrWord word in requestWords)
            {
                long middle = chunk.Start + (word.StartMs + word.EndMs) * sampleRate / 2000L;
                if (middle >= chunk.CoreStart && (middle < chunk.CoreEnd || chunk.CoreEnd == total))
                    words.Add(new AsrWord { StartMs = word.StartMs + offsetMs, EndMs = word.EndMs + offsetMs, Text = word.Text });
            }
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
                BenchRecord existing = bench.Get(Facts().Key, modelId, AsrBackend.Vulkan);
                // Overwrite a stale "bad" (e.g. expired/recovered Vulkan) with "ok".
                if (existing == null || existing.Status == "bad") PutBench(c, modelId, "ok", "");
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
