using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Local
{
    public enum LocalModelTier { Cohere2B = 0, CohereNano = 1, Parakeet = 2, Other = 3 }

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
                    if (files.Length == 1 && DiarizationModelPin.IsFileName(Path.GetFileName(files[0]))) continue;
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
            if (lower.Contains("parakeet")) return LocalModelTier.Parakeet;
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
        public long FreeVramMiB = -1;     // -1 = unknown
        public string Key = "unknown";    // bench.json hardware key

        public static LocalHardwareFacts Unknown() { return new LocalHardwareFacts(); }

        public string Format()
        {
            StringBuilder text = new StringBuilder();
            text.Append("vulkan=").Append(VulkanUsable ? "1" : "0").Append('\n');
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

    // Picks the model and backend. With no model chosen: the 2B model on Vulkan when Vulkan is
    // usable, not marked bad and at least 4 GB of VRAM is free; else Nano (Vulkan when usable and
    // VRAM is unknown or >= 1.5 GB, else CPU); else Parakeet; else whatever is installed.
    public static class LocalModelResolver
    {
        public const long Min2BVramMiB = 4096;
        public const long MinSmallVramMiB = 1536;

        public static LocalPlan Resolve(IList<LocalModelInfo> installed, string modelId, AsrBackend? forced,
            LocalHardwareFacts facts, Func<string, bool> vulkanBad)
        {
            if (installed == null || installed.Count == 0) return null;
            if (facts == null) facts = LocalHardwareFacts.Unknown();
            Func<LocalModelInfo, bool> vulkanOk = delegate(LocalModelInfo m) { return facts.VulkanUsable && (vulkanBad == null || !vulkanBad(m.Id)); };
            if (!String.IsNullOrWhiteSpace(modelId))
            {
                foreach (LocalModelInfo model in installed)
                    if (String.Equals(model.Id, modelId.Trim(), StringComparison.OrdinalIgnoreCase))
                        return Plan(model, forced ?? (vulkanOk(model) ? AsrBackend.Vulkan : AsrBackend.Cpu), "chosen in Settings");
            }
            string prefix = String.IsNullOrWhiteSpace(modelId) ? "" : "chosen model not found; ";

            LocalModelInfo big = Best(installed, LocalModelTier.Cohere2B);
            if (big != null && forced != AsrBackend.Cpu && facts.FreeVramMiB >= Min2BVramMiB && (forced == AsrBackend.Vulkan || vulkanOk(big)))
                return Plan(big, AsrBackend.Vulkan, prefix + "GPU with " + facts.FreeVramMiB + " MB free");

            LocalModelTier[] order = { LocalModelTier.CohereNano, LocalModelTier.Parakeet, LocalModelTier.Other, LocalModelTier.Cohere2B };
            foreach (LocalModelTier tier in order)
            {
                LocalModelInfo model = Best(installed, tier);
                if (model == null) continue;
                bool gpu = vulkanOk(model) && (tier == LocalModelTier.Cohere2B || facts.FreeVramMiB < 0 || facts.FreeVramMiB >= MinSmallVramMiB);
                return Plan(model, forced ?? (gpu ? AsrBackend.Vulkan : AsrBackend.Cpu), prefix + "recommended for this PC");
            }
            return null;
        }

        // The largest file of a tier (Q8_0 before Q4_K_M).
        private static LocalModelInfo Best(IList<LocalModelInfo> installed, LocalModelTier tier)
        {
            LocalModelInfo best = null;
            foreach (LocalModelInfo model in installed)
                if (model.Tier == tier && (best == null || model.SizeBytes > best.SizeBytes)) best = model;
            return best;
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
