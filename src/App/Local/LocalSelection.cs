using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Local
{
    public enum LocalModelTier { Cohere2B = 0, CohereNano = 1, Parakeet = 2, Other = 3 }

    // How the engine picks a model when no specific model is pinned. Selection never
    // depends on battery / AC state.
    public enum LocalModelPreset { Auto = 0, Fastest = 1, BestQuality = 2, Specific = 3 }

    // One .gguf model found under the models root (store-installed or imported by hand).
    public sealed class LocalModelInfo
    {
        public string Id;          // file name without extension, e.g. cohere-transcribe-2.0-nano-Q8_0 (the bench.json key)
        public string FilePath;
        public long SizeBytes;
        public LocalModelTier Tier;
    }

    // Finds models without needing the model store's .complete marker: every non-link folder
    // directly under the root that holds exactly one .gguf file is a model. Dot-named folders are
    // the store's own work folders (.import-*, .deleting-*), never models.
    public static class LocalModels
    {
        public const string VadModelFolderName = "silero-vad-v6.2-F32";
        public const string VadModelFileName = "silero-vad-v6.2-F32.gguf";

        // The optional Silero VAD model shipped beside the ASR models, or null when absent.
        // It is a VAD model, never a dictation model, so Scan always skips it.
        public static string FindVadModelPath(string modelsRoot)
        {
            if (String.IsNullOrEmpty(modelsRoot)) return null;
            string path = Path.Combine(Path.Combine(modelsRoot, VadModelFolderName), VadModelFileName);
            return File.Exists(path) ? path : null;
        }

        private static bool IsVadModelFile(string fileName)
        {
            return String.Equals(fileName, VadModelFileName, StringComparison.OrdinalIgnoreCase);
        }

        public static IList<LocalModelInfo> Scan(string modelsRoot)
        {
            List<LocalModelInfo> found = new List<LocalModelInfo>();
            try
            {
                if (String.IsNullOrEmpty(modelsRoot) || !Directory.Exists(modelsRoot)) return found;
                foreach (string directory in Directory.GetDirectories(modelsRoot))
                {
                    if (IsLink(directory) || Path.GetFileName(directory).StartsWith(".", StringComparison.Ordinal)) continue;
                    string[] files = Directory.GetFiles(directory, "*.gguf", SearchOption.TopDirectoryOnly);
                    if (files.Length == 1 && (DiarizationModelPin.IsFileName(Path.GetFileName(files[0])) || IsVadModelFile(Path.GetFileName(files[0])))) continue;
                    if (files.Length != 1 || IsLink(files[0])) continue;
                    LocalModelInfo model = new LocalModelInfo();
                    model.FilePath = files[0];
                    model.Id = Path.GetFileNameWithoutExtension(files[0]);
                    model.SizeBytes = new FileInfo(files[0]).Length;
                    model.Tier = TierOf(model.Id);
                    found.Add(model);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            found.Sort(delegate(LocalModelInfo a, LocalModelInfo b) { return String.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase); });
            return found;
        }

        public static LocalModelTier TierOf(string id)
        {
            string lower = (id ?? "").ToLowerInvariant();
            if (lower.Contains("cohere-transcribe")) return lower.Contains("nano") ? LocalModelTier.CohereNano : LocalModelTier.Cohere2B;
            if (lower.Contains("parakeet") || lower.Contains("nemotron")) return LocalModelTier.Parakeet;
            return LocalModelTier.Other;
        }

        public static string Describe(LocalModelInfo model)
        {
            string size = model.SizeBytes >= 1L << 30
                ? (model.SizeBytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                : (model.SizeBytes >> 20).ToString(CultureInfo.InvariantCulture) + " MB";
            return model.Id + " (" + size + ")";
        }

        private static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
    }

    // The transcribe.cpp runtime folder: the configured one, else <models root>\runtime\transcribe-cpp-0.6.0,
    // else %LOCALAPPDATA%\Murmur\runtime\transcribe-cpp-0.6.0. A candidate counts when it, or exactly one
    // of its non-reparse-point subfolders (the release zip's platform folder), holds transcribe.dll.
    // Relative, UNC/network, device, and reparse-point paths are always rejected.
    public static class LocalRuntime
    {
        public const string FolderName = "transcribe-cpp-0.6.0";
        public const string LibraryName = "transcribe.dll";

        public static string DefaultFolder(string modelsRoot)
        {
            return String.IsNullOrEmpty(modelsRoot) ? null : Path.Combine(Path.Combine(modelsRoot, "runtime"), FolderName);
        }

        public static string AppDataFolder(string localAppData)
        {
            return String.IsNullOrEmpty(localAppData) ? null
                : Path.Combine(Path.Combine(Path.Combine(localAppData, "Murmur"), "runtime"), FolderName);
        }

        // modelsDirectory is the explicit settings value, not the resolved model store.
        public static string InstallFolder(string modelsDirectory, string localAppData)
        {
            return DefaultFolder(modelsDirectory) ?? AppDataFolder(localAppData);
        }

        public static string Resolve(string configured, string modelsRoot)
        {
            string localAppData = null;
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }
            catch (ArgumentException) { }
            catch (PlatformNotSupportedException) { }
            return Resolve(configured, modelsRoot, localAppData);
        }

        public static string Resolve(string configured, string modelsRoot, string localAppData)
        {
            if (!String.IsNullOrWhiteSpace(configured)) return Find(configured.Trim());
            string found = Find(DefaultFolder(modelsRoot));
            if (found != null) return found;
            return Find(AppDataFolder(localAppData));
        }

        private static string Find(string folder)
        {
            try
            {
                string directory, reason;
                if (!RuntimeSecurity.TryValidateLocalDirectory(folder, out directory, out reason)) return null;
                string directDll = Path.Combine(directory, LibraryName);
                if (File.Exists(directDll))
                    return RuntimeSecurity.IsReparsePoint(directDll) ? null : directory;

                string match = null;
                foreach (string child in Directory.GetDirectories(directory))
                {
                    if (RuntimeSecurity.IsReparsePoint(child)) continue;
                    string childDll = Path.Combine(child, LibraryName);
                    if (!File.Exists(childDll) || RuntimeSecurity.IsReparsePoint(childDll)) continue;
                    if (match != null) return null;   // ambiguous
                    match = child;
                }
                if (match == null) return null;
                string resolved, childReason;
                return RuntimeSecurity.TryValidateLocalDirectory(match, out resolved, out childReason) ? resolved : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
        }
    }

    // What the tray knows about the GPU, from a short-lived `Murmur.exe --hardware-facts` child
    // (so WMI and GPU driver libraries never load in the tray).
    public sealed class LocalHardwareFacts
    {
        public bool Known;
        public bool VulkanUsable = true;  // unknown: try Vulkan, the worker falls back to CPU
        public bool IntegratedGpu;        // unified-memory iGPU: Vulkan weights count against system RAM
        public long FreeVramMiB = -1;     // -1 = unknown
        public string Key = "unknown";    // bench.json hardware key

        public static LocalHardwareFacts Unknown() { return new LocalHardwareFacts(); }

        public string Format()
        {
            StringBuilder text = new StringBuilder();
            text.Append("vulkan=").Append(VulkanUsable ? "1" : "0").Append('\n');
            text.Append("integrated=").Append(IntegratedGpu ? "1" : "0").Append('\n');
            text.Append("freeVramMiB=").Append(FreeVramMiB.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("key=").Append(Clean(Key)).Append('\n');
            return text.ToString();
        }

        public static LocalHardwareFacts Parse(string text)
        {
            LocalHardwareFacts facts = new LocalHardwareFacts();
            if (String.IsNullOrEmpty(text)) return facts;
            bool vulkan = false, vram = false, key = false;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int equals = line.IndexOf('=');
                if (equals <= 0) continue;
                string name = line.Substring(0, equals), value = line.Substring(equals + 1);
                long number;
                if (name == "vulkan" && (value == "0" || value == "1")) { facts.VulkanUsable = value == "1"; vulkan = true; }
                else if (name == "integrated" && (value == "0" || value == "1")) { facts.IntegratedGpu = value == "1"; }
                else if (name == "freeVramMiB" && Int64.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)) { facts.FreeVramMiB = Math.Max(-1, number); vram = true; }
                else if (name == "key" && value.Length > 0) { facts.Key = Clean(value); key = true; }
            }
            facts.Known = vulkan && vram && key;
            if (!facts.Known) return new LocalHardwareFacts();
            return facts;
        }

        private static string Clean(string value)
        {
            string cleaned = (value ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (cleaned.Length > 160) cleaned = cleaned.Substring(0, 160);
            return cleaned.Length == 0 ? "unknown" : cleaned;
        }
    }

    public sealed class LocalPlan
    {
        public LocalModelInfo Model;
        public AsrBackend Backend;
        public string Reason;
    }

    // Picks the model and backend for a preset. Only the Specific preset pins modelId; for
    // every other preset a stale modelId never overrides the preset's own choice. (The legacy
    // 5-arg overload has no preset argument: a non-empty modelId there means Specific, an
    // empty one means Auto, preserving legacy caller behavior.)
    // - Auto: compact Cohere 2B (Q4_K_M, <= 1.6 GiB) on Vulkan when usable and projected RAM
    //   stays within 85%; else CohereNano -> Parakeet -> Other -> compact Cohere2B. A model
    //   over 1.6 GiB is never picked unless it is the only installed model.
    // - Fastest: streaming-native models first (Parakeet Unified, Nemotron streaming), then
    //   CohereNano -> Parakeet -> Other -> compact Cohere2B (same >1.6 GiB rule as Auto).
    // - BestQuality: a >1.6 GiB Cohere 2B only on a discrete GPU with >= 4 GiB VRAM free and
    //   projected RAM within 85%; else compact Cohere 2B, then Nano -> Parakeet -> Other.
    // Selection never depends on battery / AC state. A candidate already resident in the
    // worker (currentlyLoadedModelId) adds no projected RAM, so it is never double-counted.
    public static class LocalModelResolver
    {
        public const long Min2BVramMiB = 4096;
        public const long MinSmallVramMiB = 1536;
        public const long Compact2BMaxBytes = 1717986918L;   // 1.6 GiB: fits alongside the OS in < 2 GB RAM

        public static LocalPlan Resolve(IList<LocalModelInfo> installed, string modelId, AsrBackend? forced,
            LocalHardwareFacts facts, Func<string, bool> vulkanBad)
        {
            // Legacy overload (no preset supplied): a non-empty modelId pins that model
            // (Specific); otherwise Auto with unknown RAM stats.
            LocalModelPreset preset = String.IsNullOrWhiteSpace(modelId) ? LocalModelPreset.Auto : LocalModelPreset.Specific;
            return Resolve(installed, modelId, forced, facts, vulkanBad, preset, 0, 0, null, 0);
        }

        public static LocalPlan Resolve(IList<LocalModelInfo> installed, string modelId, AsrBackend? forced,
            LocalHardwareFacts facts, Func<string, bool> vulkanBad, LocalModelPreset preset,
            ulong availableRamBytes = 0, ulong totalRamBytes = 0,
            string currentlyLoadedModelId = null, long currentlyLoadedBytes = 0)
        {
            if (installed == null || installed.Count == 0) return null;
            if (facts == null) facts = LocalHardwareFacts.Unknown();
            Func<LocalModelInfo, bool> vulkanOk = delegate(LocalModelInfo m) { return facts.VulkanUsable && (vulkanBad == null || !vulkanBad(m.Id)); };
            string prefix = "";
            // Only Specific pins modelId. Every other preset ignores a stale modelId entirely.
            if (preset == LocalModelPreset.Specific)
            {
                if (!String.IsNullOrWhiteSpace(modelId))
                {
                    foreach (LocalModelInfo model in installed)
                        if (String.Equals(model.Id, modelId.Trim(), StringComparison.OrdinalIgnoreCase))
                            return Plan(model, PickBackend(model, forced, facts, vulkanOk), "chosen in Settings");
                }
                prefix = "chosen model not found; ";
            }

            if (preset == LocalModelPreset.Fastest) return ResolveFastest(installed, forced, facts, vulkanOk, prefix);
            if (preset == LocalModelPreset.BestQuality) return ResolveBestQuality(installed, forced, facts, vulkanOk, prefix, availableRamBytes, totalRamBytes, currentlyLoadedModelId);
            return ResolveAuto(installed, forced, facts, vulkanOk, prefix, availableRamBytes, totalRamBytes, currentlyLoadedModelId);
        }

        private static LocalPlan ResolveAuto(IList<LocalModelInfo> installed, AsrBackend? forced,
            LocalHardwareFacts facts, Func<LocalModelInfo, bool> vulkanOk, string prefix,
            ulong availableRamBytes, ulong totalRamBytes, string currentlyLoadedModelId)
        {
            LocalModelInfo compact = BestCompact2B(installed);
            if (compact != null && forced != AsrBackend.Cpu
                && (forced == AsrBackend.Vulkan || vulkanOk(compact))
                && RamSafe(compact, AsrBackend.Vulkan, facts.IntegratedGpu, availableRamBytes, totalRamBytes, 85, currentlyLoadedModelId))
            {
                return Plan(compact, AsrBackend.Vulkan, prefix + "Auto: compact Cohere 2B on Vulkan (RAM safe within 85%)");
            }
            LocalModelTier[] order = { LocalModelTier.CohereNano, LocalModelTier.Parakeet, LocalModelTier.Other, LocalModelTier.Cohere2B };
            foreach (LocalModelTier tier in order)
            {
                LocalModelInfo model = tier == LocalModelTier.Cohere2B ? Best2BAllowed(installed) : Best(installed, tier);
                if (model == null) continue;
                return Plan(model, PickBackend(model, forced, facts, vulkanOk), prefix + "recommended for this PC");
            }
            return null;
        }

        private static LocalPlan ResolveFastest(IList<LocalModelInfo> installed, AsrBackend? forced,
            LocalHardwareFacts facts, Func<LocalModelInfo, bool> vulkanOk, string prefix)
        {
            LocalModelInfo streamParakeet = BestMatching(installed, delegate(LocalModelInfo m) { return IdContains(m, "parakeet-unified-en-0.6b"); });
            if (streamParakeet != null) return Plan(streamParakeet, PickBackend(streamParakeet, forced, facts, vulkanOk), prefix + "Fastest: streaming Parakeet Unified");
            LocalModelInfo streamNemotron = BestMatching(installed, delegate(LocalModelInfo m) { return IdContains(m, "nemotron-speech-streaming-en-0.6b"); });
            if (streamNemotron != null) return Plan(streamNemotron, PickBackend(streamNemotron, forced, facts, vulkanOk), prefix + "Fastest: streaming Nemotron");
            LocalModelTier[] order = { LocalModelTier.CohereNano, LocalModelTier.Parakeet, LocalModelTier.Other, LocalModelTier.Cohere2B };
            foreach (LocalModelTier tier in order)
            {
                LocalModelInfo model = tier == LocalModelTier.Cohere2B ? Best2BAllowed(installed) : Best(installed, tier);
                if (model == null) continue;
                return Plan(model, PickBackend(model, forced, facts, vulkanOk), prefix + "Fastest: recommended for this PC");
            }
            return null;
        }

        private static LocalPlan ResolveBestQuality(IList<LocalModelInfo> installed, AsrBackend? forced,
            LocalHardwareFacts facts, Func<LocalModelInfo, bool> vulkanOk, string prefix,
            ulong availableRamBytes, ulong totalRamBytes, string currentlyLoadedModelId)
        {
            bool discreteGpu = facts.FreeVramMiB >= Min2BVramMiB && !facts.IntegratedGpu;
            LocalModelInfo big = Best(installed, LocalModelTier.Cohere2B);
            // A >1.6 GiB model (e.g. Cohere 2B Q8_0) is eligible ONLY on a discrete GPU with
            // >= 4 GiB VRAM free and projected system RAM within 85% (resident candidate = 0).
            if (big != null && big.SizeBytes > Compact2BMaxBytes && discreteGpu && forced != AsrBackend.Cpu
                && (forced == AsrBackend.Vulkan || vulkanOk(big))
                && RamSafe(big, AsrBackend.Vulkan, facts.IntegratedGpu, availableRamBytes, totalRamBytes, 85, currentlyLoadedModelId))
            {
                return Plan(big, AsrBackend.Vulkan, prefix + "Best quality: largest Cohere 2B on GPU with " + facts.FreeVramMiB + " MB free");
            }
            LocalModelInfo compact = BestCompact2B(installed);
            if (compact != null)
                return Plan(compact, PickBackend(compact, forced, facts, vulkanOk), prefix + "Best quality: compact Cohere 2B");
            LocalModelTier[] order = { LocalModelTier.CohereNano, LocalModelTier.Parakeet, LocalModelTier.Other };
            foreach (LocalModelTier tier in order)
            {
                LocalModelInfo model = Best(installed, tier);
                if (model == null) continue;
                return Plan(model, PickBackend(model, forced, facts, vulkanOk), prefix + "Best quality: recommended for this PC");
            }
            // Sole installed model: use it rather than offering no engine at all.
            if (big != null && installed.Count == 1)
                return Plan(big, PickBackend(big, forced, facts, vulkanOk), prefix + "Best quality: only installed Cohere 2B");
            return null;
        }

        // Auto/Fastest Cohere2B tier: the compact (<= 1.6 GiB) 2B, or the largest 2B only when
        // it is the ONLY installed model. A >1.6 GiB 2B is never picked alongside alternatives.
        private static LocalModelInfo Best2BAllowed(IList<LocalModelInfo> installed)
        {
            LocalModelInfo compact = BestCompact2B(installed);
            if (compact != null) return compact;
            if (installed.Count == 1) return Best(installed, LocalModelTier.Cohere2B);
            return null;
        }

        // Vulkan when usable (and VRAM is unknown or enough for non-2B models), unless forced.
        // A forced Vulkan ignores the bench "bad" mark, matching the legacy resolver.
        private static AsrBackend PickBackend(LocalModelInfo model, AsrBackend? forced,
            LocalHardwareFacts facts, Func<LocalModelInfo, bool> vulkanOk)
        {
            if (forced.HasValue) return forced.Value;
            bool gpu = vulkanOk(model)
                && (model.Tier == LocalModelTier.Cohere2B || facts.FreeVramMiB < 0 || facts.FreeVramMiB >= MinSmallVramMiB);
            return gpu ? AsrBackend.Vulkan : AsrBackend.Cpu;
        }

        // Projected RAM within maxPercent of total. Unknown stats (zeroes) count as healthy:
        // the worker's own memory gate still refuses an unsafe load.
        private static bool RamSafe(LocalModelInfo model, AsrBackend backend, bool integratedGpu,
            ulong availableRamBytes, ulong totalRamBytes, int maxPercent, string currentlyLoadedModelId)
        {
            if (totalRamBytes == 0 || availableRamBytes == 0) return true;
            // Already resident in the worker: projected additional RAM is 0, not double-counted.
            bool resident = !String.IsNullOrEmpty(currentlyLoadedModelId)
                && String.Equals(model.Id, currentlyLoadedModelId, StringComparison.OrdinalIgnoreCase);
            long required = resident ? 0 : MemoryGate.EstimateLoadBytes(model.SizeBytes, backend, integratedGpu);
            return MemoryGate.Check(totalRamBytes, availableRamBytes, required, maxPercent).Allowed;
        }

        private static bool IdContains(LocalModelInfo model, string needle)
        {
            return model != null && model.Id != null && model.Id.ToLowerInvariant().Contains(needle);
        }

        private static bool IsCompact2B(LocalModelInfo model)
        {
            return model != null && model.Tier == LocalModelTier.Cohere2B && model.SizeBytes <= Compact2BMaxBytes;
        }

        // Compact Cohere 2B: the Q4_K_M file first (any <= 1.6 GiB 2B when no Q4_K_M exists),
        // largest within that group.
        private static LocalModelInfo BestCompact2B(IList<LocalModelInfo> installed)
        {
            LocalModelInfo q4 = BestMatching(installed, delegate(LocalModelInfo m) { return IsCompact2B(m) && IdContains(m, "q4_k_m"); });
            if (q4 != null) return q4;
            return BestMatching(installed, delegate(LocalModelInfo m) { return IsCompact2B(m); });
        }

        private delegate bool ModelFilter(LocalModelInfo model);

        private static LocalModelInfo BestMatching(IList<LocalModelInfo> installed, ModelFilter filter)
        {
            LocalModelInfo best = null;
            foreach (LocalModelInfo model in installed)
                if (filter(model) && (best == null || model.SizeBytes > best.SizeBytes)) best = model;
            return best;
        }

        // The largest file of a tier (Q8_0 before Q4_K_M).
        private static LocalModelInfo Best(IList<LocalModelInfo> installed, LocalModelTier tier)
        {
            return BestMatching(installed, delegate(LocalModelInfo m) { return m.Tier == tier; });
        }

        private static LocalPlan Plan(LocalModelInfo model, AsrBackend backend, string reason)
        {
            LocalPlan plan = new LocalPlan();
            plan.Model = model;
            plan.Backend = backend;
            plan.Reason = reason;
            return plan;
        }
    }

    public enum TakeRoute { None, Claude, Local }

    // Which engine runs a take, and whether a failed Claude take is re-run locally. The tray maps
    // its Transcriber setting to (claudeAllowed, localAllowed): Auto = both, Claude only = Claude,
    // Local only = local.
    public static class TranscriberPolicy
    {
        public const double MinRescueSeconds = 0.3;
        public const double SoundThresholdRms = 0.0056;   // about -45 dBFS over a 100 ms window
        public const double SpeechLevelThresholdRms = 0.0158;   // about -36 dBFS over a 100 ms window
        public const int SpeechLevelMinMs = 200;
        public const int SpeechLevelWindowMs = 100;

        public static TakeRoute RouteAtStart(bool claudeAllowed, bool localAllowed, bool claudeUsable, bool localReady)
        {
            if (claudeAllowed && claudeUsable) return TakeRoute.Claude;
            if (localAllowed && localReady) return TakeRoute.Local;
            // Nothing better: Claude reports its own problem (not installed, sign-in needed).
            return claudeAllowed ? TakeRoute.Claude : TakeRoute.None;
        }

        // A Claude take that failed, timed out, never started or came back empty.
        public static bool ShouldRescue(bool localAllowed, bool localReady, bool cancelledByUser, double audioSeconds, bool hasSound)
        {
            return localAllowed && localReady && !cancelledByUser && audioSeconds >= MinRescueSeconds && hasSound;
        }

        // True when any 100 ms window is louder than about -45 dBFS, so silence never reaches the model.
        public static bool HasSound(float[] pcm16k)
        {
            if (pcm16k == null) return false;
            const int window = 1600;
            for (int start = 0; start < pcm16k.Length; start += window)
            {
                int end = Math.Min(pcm16k.Length, start + window);
                double sum = 0;
                for (int i = start; i < end; i++) sum += pcm16k[i] * (double)pcm16k[i];
                if (end > start && Math.Sqrt(sum / (end - start)) >= SoundThresholdRms) return true;
            }
            return false;
        }

        // Total time in 100 ms windows at speech level (about -36 dBFS or louder). Room noise and
        // clicks that pass HasSound (-45 dBFS) stay well below this, so they never trigger a swap.
        public static long SpeechLevelSoundMs(float[] pcm16k)
        {
            if (pcm16k == null) return 0;
            const int window = 1600;   // 100 ms at 16 kHz
            long loudMs = 0;
            for (int start = 0; start < pcm16k.Length; start += window)
            {
                int end = Math.Min(pcm16k.Length, start + window);
                if (end - start < window) break;   // only full windows count toward the duration
                double sum = 0;
                for (int i = start; i < end; i++) sum += pcm16k[i] * (double)pcm16k[i];
                if (Math.Sqrt(sum / (end - start)) >= SpeechLevelThresholdRms) loudMs += SpeechLevelWindowMs;
            }
            return loudMs;
        }

        // True when at least 200 ms of audio is at speech level (not subtle room noise or a click).
        public static bool HasSpeechLevelSound(float[] pcm16k)
        {
            return SpeechLevelSoundMs(pcm16k) >= SpeechLevelMinMs;
        }
    }

    // Whether Claude can be tried at take start. Sign-in or setup problems block it until the
    // account window closes or a Claude take succeeds; a take whose engine never started
    // listening blocks it for a short cooldown (offline, crashed child).
    public sealed class ClaudeHealth
    {
        public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(3);
        private string reason;
        private DateTime? until;   // null with a reason = until Clear

        public void Block(string why) { reason = why ?? "unavailable"; until = null; }
        public void Suspect(string why, DateTime nowUtc)
        {
            if (reason != null && until == null) return;   // a block outranks a cooldown
            reason = why ?? "unavailable";
            until = nowUtc + Cooldown;
        }
        public void Clear() { reason = null; until = null; }

        public bool IsUsable(DateTime nowUtc, out string why)
        {
            if (reason != null && until.HasValue && nowUtc >= until.Value) { reason = null; until = null; }
            why = reason;
            return reason == null;
        }
    }
}
