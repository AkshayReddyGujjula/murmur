using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Murmur.App.Hardware;

namespace Murmur.Tests.App
{
    public static class HardwareTests
    {
        public static int Main(string[] args)
        {
            try
            {
                TestRankings();
                TestMemory();
                TestVulkanLuidLayout();
                TestCalibrationAndBatteryWeights();
                TestProbeFailures();
                TestNvidiaFallback();
                Console.WriteLine("PASS: hardware rankings, memory budgets, calibration and probe isolation.");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }

            if (!args.Contains("--offline"))
            {
                try
                {
                    var clock = Stopwatch.StartNew();
                    HardwareProfile profile = HardwareProbe.Run();
                    Console.WriteLine("Hardware probe ({0} ms):", clock.ElapsedMilliseconds);
                    Console.WriteLine(profile.ToJson());
                }
                catch (Exception error)
                {
                    Console.WriteLine("Hardware report unavailable: " + error.GetType().Name);
                }
            }
            return 0;
        }

        private static void TestRankings()
        {
            ModelCandidate cpu = Candidate("parakeet", SpeechBackend.Cpu, 0.94, 0.26, 1050, 0, 731);
            cpu.RtfAnchors[RtfClass.CpuAvx2] = 0.13;
            ModelCandidate vulkan = Candidate("parakeet", SpeechBackend.Vulkan, 0.94, 0.055, 500, 1250, 748);
            vulkan.RtfAnchors[RtfClass.VulkanDiscrete] = 0.033;
            ModelCandidate cuda = Candidate("parakeet", SpeechBackend.Cuda, 0.94, 0.024, 500, 1250, 2630);
            cuda.RtfAnchors[RtfClass.CudaWithoutTensorCores] = 0.068;
            ModelCandidate whisper = Candidate("whisper-small", SpeechBackend.Cpu, 0.86, 0.91, 1350, 0, 490);
            ModelCandidate big = Candidate("oversized", SpeechBackend.Vulkan, 0.99, 0.033, 600, 9200, 4100);
            ModelCandidate[] models = { cpu, vulkan, cuda, whisper, big };

            var desktop = Desktop();
            RecommendationResult a = ModelRecommender.Rank(desktop, models);
            Check(a.Ranked[0].ModelId == "parakeet" && a.Ranked[0].Backend == SpeechBackend.Vulkan, "desktop ranks Vulkan Parakeet first");
            ModelRecommendation cudaRank = a.Ranked.Single(item => item.Backend == SpeechBackend.Cuda);
            Check(cudaRank.PredictedRtf == 0.068 && cudaRank.Warnings.Any(warning => warning.Contains("no tensor")), "GTX uses a non-tensor CUDA anchor");
            Check(a.Rejected.Single().ModelId == "oversized", "desktop rejects models beyond VRAM budget");

            foreach (bool onAc in new[] { false, true })
            {
                var laptop = Laptop(onAc);
                RecommendationResult b = ModelRecommender.Rank(laptop, models);
                Check(b.Ranked[0].ModelId == "parakeet" && b.Ranked[0].Backend == SpeechBackend.Vulkan, "Lunar Lake ranks Vulkan Parakeet first on AC and battery");
                Check(b.Ranked[0].GpuName == "Intel Arc 140V" && b.Ranked[0].Warnings.Any(warning => warning.Contains("short clip")), "Intel Vulkan reports the validation warning");
                Check(b.Rejected.Any(item => item.Backend == SpeechBackend.Cuda), "Intel NPU does not imply CUDA");
                Check(b.Rejected.Any(item => item.ModelId == "oversized"), "Lunar Lake rejects models beyond shared memory");
            }

            var cpuOnly = new HardwareProfile();
            cpuOnly.Cpu.PhysicalCores = 4;
            cpuOnly.Cpu.LogicalProcessors = 4;
            cpuOnly.Ram.TotalMiB = 8192;
            cpuOnly.Ram.AvailableMiB = 5600;
            RecommendationResult c = ModelRecommender.Rank(cpuOnly, models);
            Check(c.Ranked.Count == 2 && c.Ranked[0].ModelId == "parakeet" && c.Ranked[0].Backend == SpeechBackend.Cpu,
                "CPU-only profile ranks CPU Parakeet first with no GPU choices");
            ModelCandidate missingAnchor = new ModelCandidate { ModelId = "unknown", Backend = SpeechBackend.Cpu, RamMb = 1 };
            Check(ModelRecommender.Rank(cpuOnly, new[] { missingAnchor }).Rejected[0].Reasons[0].Contains("anchor"),
                "missing latency estimate produces a rejection");
        }

        private static void TestMemory()
        {
            Check(HardwareProbe.ToMiB(6UL * 1024 * 1024 * 1024) == 6144, "64-bit video memory above 4 GiB");
            var fallback = NvidiaHardware.ParseSmi("NVIDIA GeForce GTX 1660 Ti, 00000000:01:00.0, 0x218210DE, 6144 MiB, 5000, 7.5\r\n"
                + "\"NVIDIA Sample, Model\", 0000:02:00.0, 0x218410DE, 6144, [N/A], [N/A]\r\n"
                + "invalid data\r\nGPU, broken-bus, INVALID, -1, 2, 7.5");
            Check(fallback.Count == 2 && fallback[0].DedicatedVideoMiB == 6144 && fallback[0].FreeVideoMiB == 5000
                && fallback[0].DeviceId == 0x2182 && fallback[0].ComputeMajor == 7 && fallback[0].ComputeMinor == 5,
                "parse 6 GiB with CUDA capability and PCI IDs");
            Check(fallback[1].Name == "NVIDIA Sample, Model" && fallback[1].PciBus == "00000000:02:00.0"
                && fallback[1].FreeVideoMiB == null && fallback[1].ComputeMajor == null, "preserve unknown telemetry and parse quoted name");
            Check(NvidiaHardware.HasTensorCores(0x2182, null, 7, 5) == false
                && NvidiaHardware.HasTensorCores(0, "NVIDIA GeForce GTX 1650", 7, 5) == false
                && NvidiaHardware.HasTensorCores(0, "NVIDIA GeForce RTX 2070", 7, 5) == true, "Turing GTX lookup by device ID and name");

            var desktop = Desktop();
            Check(ModelRecommender.GpuMemoryBudgetMiB(desktop.Ram, desktop.Gpus[0]) == 5529, "dedicated budget keeps ten percent in reserve");
            desktop.Gpus[0].FreeVideoMiB = 876;
            Check(ModelRecommender.GpuMemoryBudgetMiB(desktop.Ram, desktop.Gpus[0]) == 876, "dedicated budget caps at known free VRAM");
            Check(ModelRecommender.Rank(desktop, new[] { Candidate("vram-bound", SpeechBackend.Vulkan, 1, 0.1, 0, 877, 0) })
                .Rejected.Count == 1, "memory filter honours reported free VRAM");

            var laptop = Laptop(true);
            Check(ModelRecommender.GpuMemoryBudgetMiB(laptop.Ram, laptop.Gpus[0]) == 8192, "iGPU shared-memory cap");
            laptop.Ram.AvailableMiB = 5048;
            Check(ModelRecommender.GpuMemoryBudgetMiB(laptop.Ram, laptop.Gpus[0]) == 3000, "iGPU uses free RAM after the OS reserve");
            ModelCandidate fits = Candidate("fits", SpeechBackend.Vulkan, 1, 0.1, 1000, 2000, 500);
            ModelCandidate spills = Candidate("spills", SpeechBackend.Vulkan, 1, 0.1, 1000, 2001, 500);
            RecommendationResult shared = ModelRecommender.Rank(laptop, new[] { fits, spills });
            Check(shared.Ranked.Single().ModelId == "fits" && shared.Rejected.Single().ModelId == "spills", "iGPU cannot spend the same RAM twice");
            laptop.Ram.AvailableMiB = 1024;
            Check(ModelRecommender.SystemMemoryBudgetMiB(laptop.Ram) == 0, "OS reserve clamps at zero");

            IntPtr memory = Marshal.AllocHGlobal(520);
            try
            {
                Marshal.WriteInt32(memory, 260, 3);
                Marshal.WriteInt64(memory, 264, 6L * 1024 * 1024 * 1024);
                Marshal.WriteInt32(memory, 272, 1);
                Marshal.WriteInt64(memory, 280, 16L * 1024 * 1024 * 1024);
                Marshal.WriteInt32(memory, 288, 0);
                Marshal.WriteInt64(memory, 296, 3L * 1024 * 1024 * 1024);
                Marshal.WriteInt32(memory, 304, 1);
                Check(VulkanHardware.LocalMemoryMiB(memory) == 6144, "Vulkan parser preserves 64-bit device-local heap and skips host heap");
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        private static void TestVulkanLuidLayout()
        {
            IntPtr ids = Marshal.AllocHGlobal(64);
            try
            {
                for (int i = 0; i < 64; i++) Marshal.WriteByte(ids, i, 0xAA);
                VulkanHardware.PrepareIdProperties(ids);
                Check(Marshal.ReadInt32(ids, 0) == 1000071004, "Vulkan ID properties sType at offset 0");
                Check(Marshal.ReadIntPtr(ids, 8) == IntPtr.Zero, "Vulkan ID properties pNext cleared at offset 8");
                Check(Marshal.ReadInt32(ids, 56) == 0, "deviceNodeMask zeroed at offset 56");
                Check(Marshal.ReadInt32(ids, 60) == 0, "deviceLUIDValid zeroed at offset 60");

                long luid = 0x1122334455667788L;
                Marshal.WriteInt64(ids, 48, luid);
                Marshal.WriteInt32(ids, 56, 1);
                Marshal.WriteInt32(ids, 60, 0);
                Check(!VulkanHardware.ReadLuidFromIdProperties(ids).HasValue,
                    "non-zero nodeMask at offset 56 is not a valid LUID when deviceLUIDValid at 60 is 0");

                Marshal.WriteInt32(ids, 56, 0);
                Marshal.WriteInt32(ids, 60, 1);
                long? parsed = VulkanHardware.ReadLuidFromIdProperties(ids);
                Check(parsed.HasValue && parsed.Value == luid,
                    "deviceLUID parsed from offset 48 with deviceLUIDValid at offset 60");
            }
            finally
            {
                Marshal.FreeHGlobal(ids);
            }
        }

        private static void TestCalibrationAndBatteryWeights()
        {
            var model = Candidate("calibrate", SpeechBackend.Cpu, 0.95, 0.4, 650, 0, 500);
            var calibration = new[]
            {
                new ModelCalibration("calibrate", SpeechBackend.Cpu, 1, 5),
                new ModelCalibration("calibrate", SpeechBackend.Cpu, 0.5, 5),
                new ModelCalibration("calibrate", SpeechBackend.Vulkan, 9, 5),
                new ModelCalibration("another-model", SpeechBackend.Cpu, 9, 5)
            };
            RecommendationResult calibrated = ModelRecommender.Rank(Desktop(), new[] { model }, calibration);
            Check(Math.Abs(calibrated.Ranked.Single().PredictedRtf.Value - 0.2) < 0.000001, "EMA uses half of each compatible observation");
            Check(model.RtfAnchors[RtfClass.Default] == 0.4, "calibration leaves the candidate anchors unchanged");

            var fast = Candidate("high-power", SpeechBackend.Vulkan, 0.94, 0.045, 500, 1500, 731);
            var efficient = Candidate("low-power", SpeechBackend.Vulkan, 0.94, 0.055, 500, 1500, 731);
            fast.ActiveWatts = 70;
            efficient.ActiveWatts = 12;
            Check(ModelRecommender.Rank(Laptop(true), new[] { efficient, fast }).Ranked[0].ModelId == "high-power", "AC favours speed");
            Check(ModelRecommender.Rank(Laptop(false), new[] { fast, efficient }).Ranked[0].ModelId == "low-power", "battery favours lower energy");
        }

        private static void TestProbeFailures()
        {
            using (var release = new ManualResetEventSlim(false))
            {
                var sources = OfflineSources();
                sources.Processor = new ProbeWorker<CpuProfile>(() => { throw new InvalidOperationException("private detail"); });
                sources.Npu = new ProbeWorker<NpuProfile>(() => { release.Wait(); return new NpuProfile(); });
                sources.Vulkan = new ProbeWorker<List<GpuProfile>>(() => { throw new DllNotFoundException(); });
                var clock = Stopwatch.StartNew();
                try
                {
                    HardwareProfile profile = HardwareProbe.Run(sources);
                    Check(clock.ElapsedMilliseconds < 3000, "blocked probe does not exceed caller deadline");
                    Check(profile.Cpu.LogicalProcessors == 4 && profile.Ram.AvailableMiB == 5600
                        && !profile.Backends.VulkanUsable && profile.ProbeErrors.Count == 3, "failed probes preserve independent results");
                    Check(profile.ProbeErrors.Any(error => error.Contains("Intel NPU") && error.Contains("timed out"))
                        && !profile.ToJson().Contains("private detail"), "timeouts reported and raw exception messages stay private");
                    var cpu = Candidate("fallback", SpeechBackend.Cpu, 0.9, 0.3, 1000, 0, 600);
                    Check(ModelRecommender.Rank(profile, new[] { cpu }).Ranked.Count == 1, "partial profile supports CPU ranking");
                }
                finally
                {
                    var worker = sources.Npu.Start();
                    release.Set();
                    worker.Wait();
                }
            }
        }

        private static void TestNvidiaFallback()
        {
            var sources = OfflineSources();
            GpuProfile dxgi = Desktop().Gpus[0];
            dxgi.VulkanUsable = false;
            dxgi.CudaUsable = false;
            dxgi.Luid = 42;
            dxgi.FreeVideoMiB = null;
            dxgi.MemorySource = "DXGI";
            dxgi.ComputeMajor = dxgi.ComputeMinor = null;
            GpuProfile vulkan = dxgi.Copy();
            vulkan.VulkanUsable = true;
            vulkan.VulkanApiVersion = "1.2.0";
            vulkan.DedicatedVideoMiB = 4096;
            sources.Dxgi = new ProbeWorker<List<GpuProfile>>(() => new List<GpuProfile> { dxgi });
            sources.Vulkan = new ProbeWorker<List<GpuProfile>>(() => new List<GpuProfile> { vulkan });
            int smiRuns = 0;
            sources.Smi = new ProbeWorker<List<GpuProfile>>(() =>
            {
                Interlocked.Increment(ref smiRuns);
                return NvidiaHardware.ParseSmi("GTX 1660 Ti, 0000:02:00.0, 0x218210DE, 4096, 3333, 7.5");
            });
            HardwareProfile fallback = HardwareProbe.Run(sources);
            GpuProfile gpu = fallback.Gpus.Single();
            Check(smiRuns == 1 && gpu.DedicatedVideoMiB == 6144 && gpu.MemorySource == "DXGI"
                && gpu.FreeVideoMiB == 3333 && gpu.ComputeMajor == 7 && gpu.VulkanUsable, "fallback fills telemetry without changing DXGI capacity");
            Check(!fallback.ToJson().Contains("00000000:02:00.0"), "JSON excludes PCI bus and LUID");
            sources.Nvml = new ProbeWorker<List<GpuProfile>>(() => new List<GpuProfile> { gpu });
            HardwareProbe.Run(sources);
            Check(smiRuns == 1, "successful NVML skips the process fallback");
        }

        private static ProbeSources OfflineSources()
        {
            return new ProbeSources
            {
                CpuFeatures = new ProbeWorker<CpuProfile>(() => new CpuProfile { LogicalProcessors = 4, Avx2 = true }),
                Processor = new ProbeWorker<CpuProfile>(() => new CpuProfile()),
                Memory = new ProbeWorker<RamProfile>(() => new RamProfile { TotalMiB = 8192, AvailableMiB = 5600 }),
                Power = new ProbeWorker<PowerProfile>(() => new PowerProfile()),
                Npu = new ProbeWorker<NpuProfile>(() => new NpuProfile()),
                Dxgi = new ProbeWorker<List<GpuProfile>>(() => new List<GpuProfile>()),
                Vulkan = new ProbeWorker<List<GpuProfile>>(() => new List<GpuProfile>()),
                Cuda = new ProbeWorker<CudaDevices>(() => new CudaDevices()),
                Nvml = new ProbeWorker<List<GpuProfile>>(() => null),
                Smi = new ProbeWorker<List<GpuProfile>>(() => { throw new Exception("unexpected process fallback"); })
            };
        }

        private static HardwareProfile Desktop()
        {
            var profile = new HardwareProfile();
            profile.Cpu.Name = "Intel Core i5-10400F";
            profile.Cpu.PhysicalCores = 6;
            profile.Cpu.LogicalProcessors = 12;
            profile.Cpu.Avx2 = true;
            profile.Ram.TotalMiB = 16384;
            profile.Ram.AvailableMiB = 13312;
            profile.Power.OnAc = true;
            profile.Backends.VulkanUsable = profile.Backends.CudaDriverPresent = true;
            profile.Backends.CudaDeviceCount = 1;
            profile.Gpus.Add(new GpuProfile
            {
                Name = "NVIDIA GeForce GTX 1660 Ti", VendorId = HardwareProbe.Nvidia, DeviceId = 0x2182,
                DedicatedVideoMiB = 6144, FreeVideoMiB = 5750, VulkanUsable = true, CudaUsable = true, TensorCores = false
            });
            return profile;
        }

        private static HardwareProfile Laptop(bool onAc)
        {
            var profile = new HardwareProfile();
            profile.Cpu.Name = "Intel Core Ultra 7 258V";
            profile.Cpu.PhysicalCores = profile.Cpu.LogicalProcessors = 8;
            profile.Cpu.Avx2 = true;
            profile.Ram.TotalMiB = 32768;
            profile.Ram.AvailableMiB = 22000;
            profile.Npu.Present = true;
            profile.Npu.Name = "Intel AI Boost";
            profile.Power.OnAc = onAc;
            profile.Power.BatteryPercent = 65;
            profile.Backends.VulkanUsable = true;
            profile.Gpus.Add(new GpuProfile
            {
                Name = "Intel Arc 140V", VendorId = HardwareProbe.Intel, Integrated = true, VulkanUsable = true, SharedSystemMiB = 8192
            });
            return profile;
        }

        private static ModelCandidate Candidate(string id, SpeechBackend backend, double accuracy, double rtf,
            long ram, long vram, long size)
        {
            var model = new ModelCandidate
            {
                ModelId = id, Backend = backend, AccuracyScore = accuracy, RamMb = ram, VramMb = vram,
                SizeMb = size, ColdStartSeconds = 0.6
            };
            model.RtfAnchors[RtfClass.Default] = rtf;
            return model;
        }

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
        }
    }
}
