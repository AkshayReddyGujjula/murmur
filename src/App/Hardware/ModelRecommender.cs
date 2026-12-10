using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Murmur.App.Hardware
{
    public enum SpeechBackend { Cpu, Vulkan, Cuda }

    // Anchors describe the same audio workload and decoding settings. Default
    // applies when a more specific hardware-class anchor is unavailable.
    public enum RtfClass
    {
        Default, Cpu, CpuAvx2, CpuAvx512, VulkanIntegrated, VulkanDiscrete,
        Cuda, CudaWithoutTensorCores, CudaWithTensorCores
    }

    public sealed class ModelCandidate
    {
        public ModelCandidate()
        {
            RtfAnchors = new Dictionary<RtfClass, double>();
        }

        public string ModelId { get; set; }
        public SpeechBackend Backend { get; set; }
        public double AccuracyScore { get; set; } // 0 to 1, higher is better (for example, 1 - WER).
        public IDictionary<RtfClass, double> RtfAnchors { get; private set; }
        public long RamMb { get; set; } // MiB of host allocations, excluding device allocations.
        public long VramMb { get; set; } // MiB of device allocations.
        public long SizeMb { get; set; } // MiB of model and backend download.
        public double? ColdStartSeconds { get; set; }
        public double StabilityPenalty { get; set; } // 0 to 1.
        public double? ActiveWatts { get; set; }
    }

    public sealed class ModelCalibration
    {
        public ModelCalibration(string modelId, SpeechBackend backend, double latencySeconds, double audioSeconds)
        {
            if (String.IsNullOrWhiteSpace(modelId))
                throw new ArgumentException("A model ID is required.", "modelId");
            if (!ModelRecommender.PositiveFinite(latencySeconds))
                throw new ArgumentOutOfRangeException("latencySeconds");
            double rtf = latencySeconds / audioSeconds;
            if (!ModelRecommender.PositiveFinite(audioSeconds) || !ModelRecommender.PositiveFinite(rtf))
                throw new ArgumentOutOfRangeException("audioSeconds");

            ModelId = modelId;
            Backend = backend;
            MeasuredRtf = rtf;
        }

        public string ModelId { get; private set; }
        public SpeechBackend Backend { get; private set; }
        public double MeasuredRtf { get; private set; }
    }

    public sealed class ModelRecommendation
    {
        internal ModelRecommendation(ModelCandidate model)
        {
            ModelId = model == null ? null : model.ModelId;
            Backend = model == null ? (SpeechBackend?)null : model.Backend;
            Reasons = new List<string>();
            Warnings = new List<string>();
        }

        public string ModelId { get; private set; }
        public SpeechBackend? Backend { get; private set; }
        public string GpuName { get; internal set; }
        public double? Score { get; internal set; }
        public double? PredictedRtf { get; internal set; }
        public List<string> Reasons { get; private set; }
        public List<string> Warnings { get; private set; }
    }

    public sealed class RecommendationResult
    {
        internal RecommendationResult()
        {
            Ranked = new List<ModelRecommendation>();
            Rejected = new List<ModelRecommendation>();
        }

        public List<ModelRecommendation> Ranked { get; private set; }
        public List<ModelRecommendation> Rejected { get; private set; }
    }

    public static class ModelRecommender
    {
        private const long SystemReserveMiB = 2048;

        public static RecommendationResult Rank(HardwareProfile profile, IEnumerable<ModelCandidate> candidates,
            IEnumerable<ModelCalibration> calibrations = null)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            if (candidates == null) throw new ArgumentNullException("candidates");

            // Apply observations oldest first. The caller owns their storage and lifetime.
            var observations = (calibrations ?? Enumerable.Empty<ModelCalibration>())
                .Where(item => item != null).ToLookup(item => Tuple.Create(item.ModelId, item.Backend));
            var result = new RecommendationResult();
            foreach (ModelCandidate candidate in candidates)
            {
                ModelRecommendation recommendation = new ModelRecommendation(candidate);
                if (!Valid(candidate))
                    recommendation.Reasons.Add("Invalid candidate metadata.");
                else
                    recommendation = Evaluate(profile, candidate, observations[Tuple.Create(candidate.ModelId, candidate.Backend)]);

                if (recommendation.Score.HasValue)
                    result.Ranked.Add(recommendation);
                else
                    result.Rejected.Add(recommendation);
            }

            var sorted = result.Ranked.OrderByDescending(item => item.Score)
                .ThenBy(item => item.ModelId, StringComparer.Ordinal).ThenBy(item => item.Backend).ToList();
            result.Ranked.Clear();
            result.Ranked.AddRange(sorted);
            return result;
        }

        public static long SystemMemoryBudgetMiB(RamProfile ram)
        {
            return Math.Max(0, Math.Max(0, ram.AvailableMiB) - SystemReserveMiB);
        }

        public static long GpuMemoryBudgetMiB(RamProfile ram, GpuProfile gpu)
        {
            if (gpu.Integrated)
                return Math.Min(Math.Max(0, gpu.SharedSystemMiB), SystemMemoryBudgetMiB(ram));

            long dedicated = Math.Max(0, gpu.DedicatedVideoMiB);
            long budget = (long)(dedicated * 0.9m);
            return gpu.FreeVideoMiB.HasValue ? Math.Min(budget, Math.Max(0, gpu.FreeVideoMiB.Value)) : budget;
        }

        private static ModelRecommendation Evaluate(HardwareProfile profile, ModelCandidate candidate,
            IEnumerable<ModelCalibration> observations)
        {
            var rejected = new ModelRecommendation(candidate);
            long hostBudget = SystemMemoryBudgetMiB(profile.Ram);
            if (candidate.Backend == SpeechBackend.Vulkan && !profile.Backends.VulkanUsable ||
                candidate.Backend == SpeechBackend.Cuda && !profile.Backends.CudaDriverPresent)
            {
                rejected.Reasons.Add("The " + candidate.Backend + " backend is unavailable.");
                return rejected;
            }
            if (candidate.RamMb > hostBudget || hostBudget == 0)
            {
                rejected.Reasons.Add(Format("Needs {0} MiB of system RAM, with {1} MiB available after the OS reserve.",
                    candidate.RamMb, hostBudget));
                return rejected;
            }
            if (candidate.Backend == SpeechBackend.Cpu)
                return Score(profile, candidate, null, hostBudget, 0, observations);

            ModelRecommendation best = null;
            foreach (GpuProfile gpu in profile.Gpus)
            {
                if (gpu == null || !(candidate.Backend == SpeechBackend.Vulkan ? gpu.VulkanUsable : gpu.CudaUsable))
                    continue;

                long gpuBudget = GpuMemoryBudgetMiB(profile.Ram, gpu);
                // An iGPU's device allocation also consumes the host's remaining RAM.
                if (gpu.Integrated)
                    gpuBudget = Math.Min(gpuBudget, hostBudget - candidate.RamMb);

                ModelRecommendation option;
                if (gpuBudget == 0 || candidate.VramMb > gpuBudget)
                {
                    option = new ModelRecommendation(candidate);
                    option.Reasons.Add(Format("{0} has a {1} MiB GPU budget after headroom. The model needs {2} MiB.",
                        gpu.Name, gpuBudget, candidate.VramMb));
                }
                else
                {
                    option = Score(profile, candidate, gpu, hostBudget, gpuBudget, observations);
                }

                if (option.Score.HasValue)
                {
                    if (best == null || option.Score.Value > best.Score.Value)
                        best = option;
                }
                else
                {
                    rejected.Reasons.AddRange(option.Reasons);
                }
            }
            if (best != null) return best;
            if (rejected.Reasons.Count == 0)
                rejected.Reasons.Add("No GPU is available for the " + candidate.Backend + " backend.");
            return rejected;
        }

        private static ModelRecommendation Score(HardwareProfile profile, ModelCandidate candidate, GpuProfile gpu,
            long hostBudget, long gpuBudget, IEnumerable<ModelCalibration> observations)
        {
            var item = new ModelRecommendation(candidate);
            var hardwareClass = ClassFor(profile, candidate.Backend, gpu);
            double rtf;
            if (!TryAnchor(candidate, hardwareClass, out rtf))
                rtf = 0;

            bool calibrated = false;
            foreach (ModelCalibration observation in observations)
            {
                rtf = rtf == 0 ? observation.MeasuredRtf : rtf * 0.5 + observation.MeasuredRtf * 0.5;
                calibrated = true;
            }
            if (!PositiveFinite(rtf))
            {
                item.Reasons.Add("No latency anchor or calibration is available for " + hardwareClass + ".");
                return item;
            }

            double speed = 1 / (1 + rtf / 0.15);
            double hostUse = (candidate.RamMb + (gpu != null && gpu.Integrated ? (double)candidate.VramMb : 0)) / hostBudget;
            double fit = 1 - (gpu == null ? hostUse : Math.Max(hostUse, (double)candidate.VramMb / gpuBudget));
            double cold = candidate.ColdStartSeconds.HasValue ? 1 / (1 + candidate.ColdStartSeconds.Value / 2) : 0.5;
            double size = 1 / (1 + candidate.SizeMb / 1024.0);
            double stability = 1 - candidate.StabilityPenalty;
            bool onBattery = profile.Power.OnAc == false;
            double watts = candidate.ActiveWatts ?? (gpu == null ? 35 : gpu.Integrated ? 22 : 85);
            // Energy estimate in joules per second of audio, independent of clip length.
            double power = 1 / (1 + watts * rtf / 4);

            item.Score = onBattery
                ? 0.30 * speed + 0.25 * candidate.AccuracyScore + 0.10 * fit + 0.05 * cold + 0.05 * stability + 0.05 * size + 0.20 * power
                : 0.40 * speed + 0.30 * candidate.AccuracyScore + 0.10 * fit + 0.10 * cold + 0.05 * stability + 0.05 * size;
            item.PredictedRtf = rtf;
            item.GpuName = gpu == null ? null : gpu.Name;
            item.Reasons.Add(Format("{0} RTF {1:0.000} on {2}.", calibrated ? "Calibrated" : "Predicted",
                rtf, gpu == null ? "CPU" : gpu.Name));
            item.Reasons.Add(Format("Accuracy {0:P0}. Fits within the {1} MiB host RAM budget.", candidate.AccuracyScore, hostBudget));
            if (gpu != null)
                item.Reasons.Add(Format("GPU needs {0} of {1} budgeted MiB.", candidate.VramMb, gpuBudget));
            if (onBattery)
                item.Reasons.Add("Battery scoring favours lower estimated energy per second of audio.");
            if (rtf >= 1)
                item.Warnings.Add("Decoding is predicted to take at least as long as the audio.");
            if (candidate.StabilityPenalty > 0)
                item.Warnings.Add(Format("A {0:P0} stability penalty applies.", candidate.StabilityPenalty));
            if (gpu != null && candidate.Backend == SpeechBackend.Cuda && gpu.TensorCores == false)
                item.Warnings.Add("This GPU has no tensor cores.");
            if (gpu != null && candidate.Backend == SpeechBackend.Vulkan && gpu.VendorId == HardwareProbe.Intel)
                item.Warnings.Add("Validate Intel Vulkan output with a short clip before selecting this backend.");
            if (gpu != null && !gpu.Integrated && !gpu.FreeVideoMiB.HasValue)
                item.Warnings.Add("Free VRAM could not be checked. The budget uses total VRAM.");
            return item;
        }

        private static RtfClass ClassFor(HardwareProfile profile, SpeechBackend backend, GpuProfile gpu)
        {
            if (backend == SpeechBackend.Vulkan)
                return gpu.Integrated ? RtfClass.VulkanIntegrated : RtfClass.VulkanDiscrete;
            if (backend == SpeechBackend.Cuda)
            {
                if (!gpu.TensorCores.HasValue) return RtfClass.Cuda;
                return gpu.TensorCores.Value ? RtfClass.CudaWithTensorCores : RtfClass.CudaWithoutTensorCores;
            }
            if (profile.Cpu.Avx512F) return RtfClass.CpuAvx512;
            return profile.Cpu.Avx2 ? RtfClass.CpuAvx2 : RtfClass.Cpu;
        }

        private static bool TryAnchor(ModelCandidate candidate, RtfClass hardwareClass, out double rtf)
        {
            if (candidate.RtfAnchors.TryGetValue(hardwareClass, out rtf) && PositiveFinite(rtf)) return true;
            if (hardwareClass == RtfClass.CpuAvx512 &&
                candidate.RtfAnchors.TryGetValue(RtfClass.CpuAvx2, out rtf) && PositiveFinite(rtf)) return true;
            if (candidate.Backend == SpeechBackend.Cpu &&
                candidate.RtfAnchors.TryGetValue(RtfClass.Cpu, out rtf) && PositiveFinite(rtf)) return true;
            if (candidate.Backend == SpeechBackend.Cuda &&
                candidate.RtfAnchors.TryGetValue(RtfClass.Cuda, out rtf) && PositiveFinite(rtf)) return true;
            return candidate.RtfAnchors.TryGetValue(RtfClass.Default, out rtf) && PositiveFinite(rtf);
        }

        private static bool Valid(ModelCandidate candidate)
        {
            return candidate != null && !String.IsNullOrWhiteSpace(candidate.ModelId)
                && Enum.IsDefined(typeof(SpeechBackend), candidate.Backend)
                && candidate.AccuracyScore >= 0 && candidate.AccuracyScore <= 1
                && candidate.StabilityPenalty >= 0 && candidate.StabilityPenalty <= 1
                && candidate.RamMb >= 0 && candidate.VramMb >= 0 && candidate.SizeMb >= 0
                && (candidate.Backend != SpeechBackend.Cpu || candidate.VramMb == 0)
                && (!candidate.ColdStartSeconds.HasValue ||
                    candidate.ColdStartSeconds.Value >= 0 && !Double.IsInfinity(candidate.ColdStartSeconds.Value))
                && (!candidate.ActiveWatts.HasValue || PositiveFinite(candidate.ActiveWatts.Value));
        }

        internal static bool PositiveFinite(double value)
        {
            return value > 0 && !Double.IsInfinity(value);
        }

        private static string Format(string format, params object[] arguments)
        {
            return String.Format(CultureInfo.InvariantCulture, format, arguments);
        }
    }
}
