using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Murmur.App.Core;
using Murmur.App.Hardware;
using Murmur.App.Local;
using Murmur.App.Models;

namespace Murmur.App.Settings
{
    // Which model fits this PC, getting it and saying so. Used by Settings and by the setup wizard.
    internal static class ModelInstall
    {
        internal sealed class ModelActivation
        {
            internal string Id, Root, ConfiguredRuntime, RuntimeOverride;
        }

        internal static string StoreRoot(AppSettings settings)
        {
            return String.IsNullOrEmpty(settings.ModelsDirectory) ? ModelPaths.DefaultRoot(AppDataLocation.Root) : settings.ModelsDirectory;
        }

        // The recommended download (requested == null) or a chosen one, on the caller's background
        // thread: hardware check, then a private verified runtime when none exists, then the model.
        // Every file is verified before it is published. The setup wizard uses this too.
        internal static ModelActivation InstallModel(ModelCatalog catalog, ModelEntry requested, string root,
            string modelsDirectory, string configuredRuntime, string executable, string workingDirectory,
            Action<string> status, Action<string> recommended, Action<ModelDownloadProgress> progress, CancellationToken token)
        {
            ModelEntry entry = requested;
            string reason = null;
            if (entry == null)
            {
                LocalHardwareFacts facts = HardwareFactsMapping.ProbeChild(executable, workingDirectory);
                token.ThrowIfCancellationRequested();
                entry = Recommend(catalog, facts, WindowsHardware.Memory(), out reason);
                if (entry == null)
                    throw new InvalidOperationException(reason + " You can choose a model from Download…");
            }

            ModelEntry chosen = entry;
            if (requested == null && recommended != null)
                recommended(DownloadLabel(chosen).Replace(Environment.NewLine, " · ") + Environment.NewLine + reason);
            var downloader = new ModelDownloader(new ModelStore(root));
            token.ThrowIfCancellationRequested();
            string resolved = LocalRuntime.Resolve(configuredRuntime, root);
            string runtimeOverride = null;
            if (!HasVerifiedRuntime(resolved))
            {
                string destination = LocalRuntime.InstallFolder(modelsDirectory,
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                string fullPath, error;
                if (!RuntimeSecurity.TryNormalizeLocalPath(destination, out fullPath, out error))
                    throw new IOException("Can't install the speech runtime. " + error);

                ModelCatalog embedded = EmbeddedModelCatalog.Create();
                ModelEntry runtime = embedded.Entries.First(item => item.Id == EmbeddedModelCatalog.RuntimeId);
                bool sharesDrive = SamePath(Path.GetPathRoot(root), Path.GetPathRoot(fullPath));
                downloader.CheckSpace(chosen, sharesDrive ? runtime.SizeBytes + RuntimeArchive.MaxExtractedBytes : 0);
                status("Preparing the speech runtime (" + FormatSize(runtime.SizeBytes) + ")…");
                string installed = RuntimeInstaller.Install(fullPath, runtime, embedded.Version,
                    RuntimeSecurity.PinnedReleaseTarballSha256, VerifyRuntime, progress, token);
                if (!SamePath(LocalRuntime.Resolve(configuredRuntime, root), installed)) runtimeOverride = fullPath;
            }
            else downloader.CheckSpace(chosen, 0);

            status("Downloading or verifying " + chosen.DisplayName + "…");
            downloader.Progress += progress;
            InstalledModel model = downloader.Download(chosen, catalog.Version, token);
            return new ModelActivation { Id = model.Id, Root = root, ConfiguredRuntime = configuredRuntime, RuntimeOverride = runtimeOverride };
        }

        // A runtime other users can write is refused by the worker, so it does not count: the
        // recommended download then installs a private copy and selects it.
        internal static bool HasVerifiedRuntime(string directory)
        {
            return directory != null && RuntimeFailure(directory) == null;
        }

        private static void VerifyRuntime(string directory)
        {
            string failure = RuntimeFailure(directory);
            if (failure != null) throw new InvalidDataException(failure);
        }

        internal static string RuntimeFailure(string directory)
        {
            VerifiedRuntimeLock verified;
            string failure = RuntimeSecurity.VerifyAndLock(directory, out verified);
            if (verified == null) return failure;
            using (verified) return RuntimeSecurity.CheckDirectoryAcl(verified.Directory);
        }

        internal static string DescribeProgress(ModelDownloadProgress progress)
        {
            return progress.Bytes >= progress.TotalBytes
                ? (progress.ModelId == EmbeddedModelCatalog.RuntimeId ? "Verifying or installing the speech runtime…" : "Verifying the model…")
                : (progress.ModelId == EmbeddedModelCatalog.RuntimeId ? "Speech runtime" : "Model")
                    + " · " + DescribeAmount(progress);
        }

        internal static string DescribeAmount(ModelDownloadProgress progress)
        {
            return FormatSize(progress.Bytes) + " of " + FormatSize(progress.TotalBytes) + (progress.BytesPerSecond > 0 ? " · " + FormatSize((long)progress.BytesPerSecond).Replace(' ', '\u00A0') + "/s" : "");
        }

        internal static int Permille(long done, long total)
        {
            return total <= 0 ? 0 : (int)Math.Min(1000, done * 1000 / total);
        }

        internal static bool SamePath(string a, string b)
        {
            return String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        internal static string DownloadLabel(ModelEntry model)
        {
            return model.DisplayName + Environment.NewLine + FormatSize(model.SizeBytes) + " · " + model.License;
        }

        internal static bool IsDownloadable(ModelEntry entry)
        {
            return entry.Kind != "runtime" && !entry.Placeholder && entry.Files.Length == 1
                && String.Equals(entry.Files[0].FileName, entry.Id + ".gguf", StringComparison.OrdinalIgnoreCase);
        }

        internal static ModelEntry Recommend(ModelCatalog catalog, LocalHardwareFacts facts, RamProfile ram, out string reason)
        {
            var profile = new HardwareProfile { Ram = ram };
            long vram = facts.Known && facts.VulkanUsable ? Math.Max(0, facts.FreeVramMiB) : 0;
            if (vram >= LocalModelResolver.MinSmallVramMiB)
            {
                profile.Backends.VulkanUsable = true;
                profile.Gpus.Add(new GpuProfile
                {
                    Name = "Vulkan GPU", VulkanUsable = true, FreeVideoMiB = vram,
                    // The hardware facts already apply the dedicated VRAM reserve.
                    DedicatedVideoMiB = vram + (vram + 8) / 9
                });
            }
            bool lowMemory = ram.TotalMiB > 0 && ram.TotalMiB < 8192;
            ModelRecommendationMetadata nano = EmbeddedModelCatalog.Create().Entries
                .Select(entry => entry.Recommendation).First(meta => meta != null && meta.Tier == "balanced");
            var candidates = new List<ModelCandidate>();
            var entries = new Dictionary<string, ModelEntry>(StringComparer.Ordinal);
            foreach (ModelEntry entry in catalog.Entries)
            {
                ModelRecommendationMetadata meta = entry.Recommendation;
                if (!IsDownloadable(entry) || entry.Kind == DiarizationModelPin.Kind || entry.Kind == VadModelPin.Kind || meta == null) continue;
                entries.Add(entry.Id, entry);
                if (meta.Tier == "quality" && vram >= LocalModelResolver.Min2BVramMiB)
                    candidates.Add(Candidate(entry, SpeechBackend.Vulkan));
                if (meta.Tier == "balanced" && !lowMemory)
                {
                    candidates.Add(Candidate(entry, SpeechBackend.Cpu));
                    if (profile.Backends.VulkanUsable) candidates.Add(Candidate(entry, SpeechBackend.Vulkan));
                }
                if (meta.Tier == "low-memory") candidates.Add(Candidate(entry, SpeechBackend.Cpu, nano));
            }
            RecommendationResult ranked = ModelRecommender.Rank(profile, candidates);
            foreach (string tier in new[] { "quality", "balanced", "low-memory" })
            {
                ModelRecommendation best = ranked.Ranked.FirstOrDefault(item => entries[item.ModelId].Recommendation.Tier == tier);
                if (best == null) continue;
                if (tier == "quality") reason = "Vulkan has at least 4 GB of VRAM budget for the highest-accuracy model.";
                else if (tier == "low-memory") reason = "Smaller Nano model to fit the available system memory.";
                else if (best.Backend == SpeechBackend.Vulkan) reason = "Fast Nano model for the available Vulkan memory.";
                else reason = "Fast Nano model for CPU transcription.";
                return entries[best.ModelId];
            }
            reason = "No catalogue recommendation fits the hardware and currently available RAM.";
            return null;
        }

        private static ModelCandidate Candidate(ModelEntry entry, SpeechBackend backend, ModelRecommendationMetadata estimate = null)
        {
            ModelRecommendationMetadata meta = entry.Recommendation;
            bool vulkan = backend == SpeechBackend.Vulkan;
            ModelRecommendationMetadata anchors = estimate ?? meta;
            var candidate = new ModelCandidate
            {
                ModelId = entry.Id, Backend = backend, AccuracyScore = 1 - (meta.CleanWordErrorRate ?? anchors.CleanWordErrorRate ?? 1),
                RamMb = vulkan ? meta.VulkanRamMiB : meta.CpuRamMiB,
                VramMb = vulkan ? meta.VulkanVramMiB : 0,
                SizeMb = (entry.SizeBytes + (1L << 20) - 1) >> 20
            };
            // Use the Nano Q8 measurements as ranking estimates for the unmeasured Nano Q4.
            int? timing = vulkan ? meta.WarmVulkan10SecondsMs : meta.WarmCpu10SecondsMs ?? anchors.WarmCpu10SecondsMs;
            if (timing.HasValue) candidate.RtfAnchors[vulkan ? RtfClass.VulkanDiscrete : RtfClass.Cpu] = timing.Value / 10000.0;
            return candidate;
        }

        // The probe loads WMI and GPU driver libraries (about 50 MB that never unload), so it runs
        // in a short-lived child: Murmur.exe --hardware-summary.
        internal static string ProbeInChild(string executable)
        {
            ProcessStartInfo info = new ProcessStartInfo(executable, StartupArguments.HardwareSummarySwitch);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.StandardOutputEncoding = new UTF8Encoding(false);
            using (Process child = Process.Start(info))
            {
                System.Threading.Tasks.Task<string> output = child.StandardOutput.ReadToEndAsync();
                if (!child.WaitForExit(30000))
                {
                    try { child.Kill(); } catch (Exception) { }
                    throw new TimeoutException("the check took too long.");
                }
                if (child.ExitCode != 0 || !output.Wait(2000) || output.Result.Trim().Length == 0)
                    throw new InvalidOperationException("the check didn't finish.");
                return output.Result.Trim();
            }
        }

        internal static string Describe(HardwareProfile profile)
        {
            StringBuilder text = new StringBuilder();
            CpuProfile cpu = profile.Cpu;
            if (cpu != null)
            {
                text.Append("Processor: ").Append(String.IsNullOrEmpty(cpu.Name) ? "Unknown" : cpu.Name.Trim());
                if (cpu.PhysicalCores > 0) text.Append(" (").Append(cpu.PhysicalCores).Append(" cores, ").Append(cpu.LogicalProcessors).Append(" threads)");
                if (cpu.Avx2) text.Append(", AVX2");
                text.AppendLine();
            }
            if (profile.Ram != null && profile.Ram.TotalMiB > 0)
                text.Append("Memory: ").Append(Gb(profile.Ram.TotalMiB)).Append(" (").Append(Gb(profile.Ram.AvailableMiB)).AppendLine(" free)");
            if (profile.Gpus.Count == 0) text.AppendLine("Graphics: none found");
            foreach (GpuProfile gpu in profile.Gpus)
            {
                text.Append("Graphics: ").Append(gpu.Name);
                if (gpu.DedicatedVideoMiB > 0) text.Append(", ").Append(Gb(gpu.DedicatedVideoMiB)).Append(" video memory");
                List<string> apis = new List<string>();
                if (gpu.VulkanUsable) apis.Add("Vulkan");
                if (gpu.CudaUsable) apis.Add("CUDA");
                if (apis.Count > 0) text.Append(" (").Append(String.Join(", ", apis.ToArray())).Append(')');
                text.AppendLine();
            }
            text.Append("NPU: ").Append(profile.Npu != null && profile.Npu.Present ? (profile.Npu.Name ?? "present") : "none");
            return text.ToString();
        }

        private static string Gb(long mib)
        {
            return (mib / 1024.0).ToString(mib >= 10240 ? "0" : "0.0", CultureInfo.CurrentCulture) + " GB";
        }

        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.00", CultureInfo.CurrentCulture) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0", CultureInfo.CurrentCulture) + " MB";
            return Math.Max(0, bytes / 1024).ToString(CultureInfo.CurrentCulture) + " KB";
        }
    }
}
