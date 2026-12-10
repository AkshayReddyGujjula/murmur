using System;
using System.Collections.Generic;
using System.Globalization;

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

        private struct CalibrationKey : IEquatable<CalibrationKey>
        {
            public readonly string ModelId;
            public readonly SpeechBackend Backend;
            public CalibrationKey(string modelId, SpeechBackend backend)
            {
                ModelId = modelId;
                Backend = backend;
            }
            public bool Equals(CalibrationKey other)
            {
                return Backend == other.Backend && String.Equals(ModelId, other.ModelId, StringComparison.Ordinal);
            }
            public override bool Equals(object obj)
            {
                return obj is CalibrationKey && Equals((CalibrationKey)obj);
            }
            public override int GetHashCode()
            {
                unchecked { return ((ModelId != null ? ModelId.GetHashCode() : 0) * 397) ^ (int)Backend; }
            }
        }

        public static RecommendationResult Rank(HardwareProfile profile, IEnumerable<ModelCandidate> candidates,
            IEnumerable<ModelCalibration> calibrations = null)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            if (candidates == null) throw new ArgumentNullException("candidates");

            // Apply observations oldest first. The caller owns their storage and lifetime.
            Dictionary<CalibrationKey, List<ModelCalibration>> observations = null;
            if (calibrations != null)
            {
                foreach (ModelCalibration item in calibrations)
                {
                    if (item == null) continue;
                    if (observations == null) observations = new Dictionary<CalibrationKey, List<ModelCalibration>>();
                    var key = new CalibrationKey(item.ModelId, item.Backend);
                    List<ModelCalibration> list;
                    if (!observations.TryGetValue(key, out list))
                        observations.Add(key, list = new List<ModelCalibration>(2));
                    list.Add(item);
                }
            }

            long hostBudget = SystemMemoryBudgetMiB(profile.Ram);
            var result = new RecommendationResult();
            foreach (ModelCandidate candidate in candidates)
            {
                ModelRecommendation recommendation;
                if (!Valid(candidate))
                {
                    recommendation = new ModelRecommendation(candidate);
                    recommendation.Reasons.Add("Invalid candidate metadata.");
                }
                else
                {
                    List<ModelCalibration> candidateObs = null;
                    if (observations != null)
                        observations.TryGetValue(new CalibrationKey(candidate.ModelId, candidate.Backend), out candidateObs);
                    recommendation = Evaluate(profile, candidate, hostBudget, candidateObs);
                }

                if (recommendation.Score.HasValue)
                    result.Ranked.Add(recommendation);
                else
                    result.Rejected.Add(recommendation);
            }

            if (result.Ranked.Count > 1)
                result.Ranked.Sort(CompareRanked);
            return result;
        }

        private static int CompareRanked(ModelRecommendation a, ModelRecommendation b)
        {
            int cmp = Nullable.Compare(b.Score, a.Score);
            if (cmp != 0) return cmp;
            cmp = StringComparer.Ordinal.Compare(a.ModelId, b.ModelId);
            if (cmp != 0) return cmp;
            return Nullable.Compare(a.Backend, b.Backend);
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
            long budget = (dedicated * 9L) / 10L;
            return gpu.FreeVideoMiB.HasValue ? Math.Min(budget, Math.Max(0, gpu.FreeVideoMiB.Value)) : budget;
        }

        private static ModelRecommendation Evaluate(HardwareProfile profile, ModelCandidate candidate,
            long hostBudget, List<ModelCalibration> observations)
        {
            if (candidate.Backend == SpeechBackend.Vulkan && !profile.Backends.VulkanUsable ||
                candidate.Backend == SpeechBackend.Cuda && !profile.Backends.CudaDriverPresent)
            {
                var rejected = new ModelRecommendation(candidate);
                rejected.Reasons.Add("The " + BackendName(candidate.Backend) + " backend is unavailable.");
                return rejected;
            }
            if (candidate.RamMb > hostBudget || hostBudget == 0)
            {
                var rejected = new ModelRecommendation(candidate);
                rejected.Reasons.Add("Needs " + candidate.RamMb.ToString(CultureInfo.InvariantCulture)
                    + " MiB of system RAM, with " + hostBudget.ToString(CultureInfo.InvariantCulture) + " MiB available after the OS reserve.");
                return rejected;
            }
            if (candidate.Backend == SpeechBackend.Cpu)
                return Score(profile, candidate, null, hostBudget, 0, observations);

            ModelRecommendation best = null;
            List<string> rejectedReasons = null;
            List<GpuProfile> gpus = profile.Gpus;
            for (int i = 0; i < gpus.Count; i++)
            {
                GpuProfile gpu = gpus[i];
                if (gpu == null || !(candidate.Backend == SpeechBackend.Vulkan ? gpu.VulkanUsable : gpu.CudaUsable))
                    continue;

                long gpuBudget = GpuMemoryBudgetMiB(profile.Ram, gpu);
                // An iGPU's device allocation also consumes the host's remaining RAM.
                if (gpu.Integrated)
                    gpuBudget = Math.Min(gpuBudget, hostBudget - candidate.RamMb);

                if (gpuBudget == 0 || candidate.VramMb > gpuBudget)
                {
                    if (rejectedReasons == null) rejectedReasons = new List<string>(2);
                    rejectedReasons.Add((gpu.Name ?? "") + " has a " + gpuBudget.ToString(CultureInfo.InvariantCulture)
                        + " MiB GPU budget after headroom. The model needs " + candidate.VramMb.ToString(CultureInfo.InvariantCulture) + " MiB.");
                    continue;
                }

                ModelRecommendation option = Score(profile, candidate, gpu, hostBudget, gpuBudget, observations);
                if (option.Score.HasValue)
                {
                    if (best == null || option.Score.Value > best.Score.Value)
                        best = option;
                }
                else
                {
                    if (rejectedReasons == null) rejectedReasons = new List<string>(option.Reasons.Count);
                    rejectedReasons.AddRange(option.Reasons);
                }
            }
            if (best != null) return best;
            var fail = new ModelRecommendation(candidate);
            if (rejectedReasons != null && rejectedReasons.Count > 0)
                fail.Reasons.AddRange(rejectedReasons);
            else
                fail.Reasons.Add("No GPU is available for the " + BackendName(candidate.Backend) + " backend.");
            return fail;
        }

        private static string BackendName(SpeechBackend backend)
        {
            switch (backend)
            {
                case SpeechBackend.Cpu: return "Cpu";
                case SpeechBackend.Vulkan: return "Vulkan";
                case SpeechBackend.Cuda: return "Cuda";
                default: return backend.ToString();
            }
        }

        private static ModelRecommendation Score(HardwareProfile profile, ModelCandidate candidate, GpuProfile gpu,
            long hostBudget, long gpuBudget, List<ModelCalibration> observations)
        {
            var item = new ModelRecommendation(candidate);
            var hardwareClass = ClassFor(profile, candidate.Backend, gpu);
            double rtf;
            if (!TryAnchor(candidate, hardwareClass, out rtf))
                rtf = 0;

            bool calibrated = false;
            if (observations != null)
            {
                for (int i = 0; i < observations.Count; i++)
                {
                    double measured = observations[i].MeasuredRtf;
                    rtf = rtf == 0 ? measured : rtf * 0.5 + measured * 0.5;
                    calibrated = true;
                }
            }
            if (!PositiveFinite(rtf))
            {
                item.Reasons.Add("No latency anchor or calibration is available for " + hardwareClass.ToString() + ".");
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
            item.Reasons.Add((calibrated ? "Calibrated RTF " : "Predicted RTF ")
                + rtf.ToString("0.000", CultureInfo.InvariantCulture) + " on " + (gpu == null ? "CPU" : (gpu.Name ?? "")) + ".");
            item.Reasons.Add("Accuracy " + candidate.AccuracyScore.ToString("P0", CultureInfo.InvariantCulture)
                + ". Fits within the " + hostBudget.ToString(CultureInfo.InvariantCulture) + " MiB host RAM budget.");
            if (gpu != null)
                item.Reasons.Add("GPU needs " + candidate.VramMb.ToString(CultureInfo.InvariantCulture)
                    + " of " + gpuBudget.ToString(CultureInfo.InvariantCulture) + " budgeted MiB.");
            if (onBattery)
                item.Reasons.Add("Battery scoring favours lower estimated energy per second of audio.");
            if (rtf >= 1)
                item.Warnings.Add("Decoding is predicted to take at least as long as the audio.");
            if (candidate.StabilityPenalty > 0)
                item.Warnings.Add("A " + candidate.StabilityPenalty.ToString("P0", CultureInfo.InvariantCulture) + " stability penalty applies.");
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
                && (uint)candidate.Backend <= (uint)SpeechBackend.Cuda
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
    }
}
