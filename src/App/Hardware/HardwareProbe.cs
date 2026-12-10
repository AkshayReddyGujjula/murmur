using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Murmur.App.Hardware
{
    public static class HardwareProbe
    {
        internal const uint Nvidia = 0x10de;
        internal const uint Intel = 0x8086;
        internal const int MaximumDevices = 32;
        private const int NvmlDeadlineMs = 650;
        private const int DeadlineMs = 2750;
        private static readonly ProbeSources Sources = new ProbeSources();

        public static HardwareProfile Run()
        {
            return Run(Sources);
        }

        internal static HardwareProfile Run(ProbeSources sources)
        {
            var clock = Stopwatch.StartNew();
            var features = sources.CpuFeatures.Start();
            var processor = sources.Processor.Start();
            var memory = sources.Memory.Start();
            var power = sources.Power.Start();
            var npu = sources.Npu.Start();
            var dxgi = sources.Dxgi.Start();
            var vulkan = sources.Vulkan.Start();
            var cuda = sources.Cuda.Start();
            var nvml = sources.Nvml.Start();

            nvml.Wait(Remaining(clock, NvmlDeadlineMs));
            List<GpuProfile> initialNvml = Available(nvml);
            if (!CompleteNvml(initialNvml))
                Task.WaitAll(new Task[] { dxgi, cuda, vulkan }, Remaining(clock, NvmlDeadlineMs));
            List<GpuProfile> initialDxgi = Available(dxgi);
            CudaDevices initialCuda = Available(cuda);
            List<GpuProfile> initialVulkan = Available(vulkan);
            bool nvidiaPossible = initialDxgi == null || HasVendor(initialDxgi, Nvidia)
                || initialCuda != null && initialCuda.Count > 0 || initialNvml != null && initialNvml.Count > 0
                || initialVulkan != null && HasVendor(initialVulkan, Nvidia);
            Task<ProbeResult<List<GpuProfile>>> smi = nvidiaPossible && !CompleteNvml(initialNvml)
                ? sources.Smi.Start() : null;

            Task[] pending = smi != null
                ? new Task[] { features, processor, memory, power, npu, dxgi, vulkan, cuda, nvml, smi }
                : new Task[] { features, processor, memory, power, npu, dxgi, vulkan, cuda, nvml };
            Task.WaitAll(pending, Remaining(clock, DeadlineMs));

            var profile = new HardwareProfile();
            CpuProfile cpuFeatures = Read(features, "CPU features", profile) ?? new CpuProfile();
            CpuProfile cpu = Read(processor, "CPU details", profile) ?? new CpuProfile();
            profile.Cpu = new CpuProfile
            {
                Name = cpu.Name,
                PhysicalCores = cpu.PhysicalCores,
                LogicalProcessors = cpu.LogicalProcessors > 0 ? cpu.LogicalProcessors : cpuFeatures.LogicalProcessors,
                MaxClockMhz = cpu.MaxClockMhz,
                Avx2 = cpuFeatures.Avx2,
                Avx512F = cpuFeatures.Avx512F
            };
            profile.Ram = Read(memory, "RAM", profile) ?? profile.Ram;
            profile.Power = Read(power, "Power", profile) ?? profile.Power;
            profile.Npu = Read(npu, "Intel NPU", profile) ?? profile.Npu;
            if (profile.Npu.Present && String.IsNullOrEmpty(profile.Npu.DriverVersion))
                profile.ProbeErrors.Add("Intel NPU driver version: unavailable.");

            List<GpuProfile> dxgiGpus = Read(dxgi, "DXGI", profile);
            if (dxgiGpus != null)
            {
                for (int i = 0; i < dxgiGpus.Count; i++) profile.Gpus.Add(dxgiGpus[i].Copy());
            }
            Merge(profile, Read(vulkan, "Vulkan", profile));
            CudaDevices cudaDevices = Read(cuda, "CUDA", profile);
            if (cudaDevices != null)
            {
                profile.Backends.CudaDriverPresent = cudaDevices.DriverPresent;
                profile.Backends.CudaDeviceCount = cudaDevices.Count;
                Merge(profile, cudaDevices.Gpus);
                if (cudaDevices.Count > cudaDevices.Gpus.Count)
                    profile.ProbeErrors.Add("CUDA: some devices could not be inspected.");
            }

            if (HasVendor(profile.Gpus, Nvidia) || nvidiaPossible && smi != null)
            {
                List<GpuProfile> telemetry = Read(nvml, "NVML", profile);
                if (nvml.IsCompleted && !CompleteNvml(telemetry) && nvml.Result.Error == null)
                    profile.ProbeErrors.Add("NVML: unavailable or incomplete.");
                Merge(profile, telemetry);
                if (smi != null)
                {
                    List<GpuProfile> fallback = Read(smi, "nvidia-smi", profile);
                    if (fallback != null && !CompleteNvml(fallback))
                        profile.ProbeErrors.Add("nvidia-smi: device telemetry is incomplete.");
                    Merge(profile, fallback);
                }
            }
            bool vulkanUsable = false;
            for (int i = 0; i < profile.Gpus.Count; i++)
            {
                GpuProfile gpu = profile.Gpus[i];
                if (gpu.VulkanUsable) vulkanUsable = true;
                if (gpu.VendorId == Nvidia)
                    gpu.TensorCores = NvidiaHardware.HasTensorCores(gpu.DeviceId, gpu.Name, gpu.ComputeMajor, gpu.ComputeMinor);
            }
            profile.Backends.VulkanUsable = vulkanUsable;
            return profile;
        }

        private static bool HasVendor(List<GpuProfile> gpus, uint vendorId)
        {
            if (gpus == null) return false;
            for (int i = 0; i < gpus.Count; i++)
                if (gpus[i].VendorId == vendorId) return true;
            return false;
        }

        private static void Merge(HardwareProfile profile, List<GpuProfile> devices)
        {
            if (devices == null) return;
            foreach (GpuProfile source in devices)
            {
                if (source.Luid == null && source.PciBus == null && String.IsNullOrWhiteSpace(source.Name)) continue;
                GpuProfile target;
                if (!TryMatch(profile.Gpus, source, out target))
                {
                    profile.ProbeErrors.Add("GPU: ambiguous adapter identity.");
                    continue;
                }
                if (target == null)
                {
                    profile.Gpus.Add(source.Copy());
                    continue;
                }

                target.Luid = target.Luid ?? source.Luid;
                target.PciBus = target.PciBus ?? source.PciBus;
                if (target.DeviceId == 0) target.DeviceId = source.DeviceId;
                if (String.IsNullOrWhiteSpace(target.Name)) target.Name = source.Name;
                if (target.MemorySource != "DXGI" && target.DedicatedVideoMiB == 0 && source.DedicatedVideoMiB > 0)
                {
                    target.DedicatedVideoMiB = source.DedicatedVideoMiB;
                    target.MemorySource = source.MemorySource;
                }
                target.FreeVideoMiB = target.FreeVideoMiB ?? source.FreeVideoMiB;
                if (!target.ComputeMajor.HasValue && source.ComputeMajor.HasValue)
                {
                    target.ComputeMajor = source.ComputeMajor;
                    target.ComputeMinor = source.ComputeMinor;
                }
                target.CudaUsable |= source.CudaUsable;
                if (source.VulkanApiVersion != null)
                {
                    target.Integrated = source.Integrated;
                    target.VulkanUsable = source.VulkanUsable;
                    target.VulkanApiVersion = source.VulkanApiVersion;
                    target.VulkanDeviceType = source.VulkanDeviceType;
                    target.VulkanDeviceLocalMiB = source.VulkanDeviceLocalMiB;
                }
            }
        }

        private static bool TryMatch(List<GpuProfile> devices, GpuProfile source, out GpuProfile match)
        {
            List<GpuProfile> compatible = null;
            for (int i = 0; i < devices.Count; i++)
            {
                GpuProfile device = devices[i];
                if (device.VendorId != source.VendorId) continue;
                if (device.Luid.HasValue && source.Luid.HasValue && device.Luid != source.Luid) continue;
                if (device.PciBus != null && source.PciBus != null && device.PciBus != source.PciBus) continue;
                if ((source.Luid.HasValue && device.Luid == source.Luid)
                    || (source.PciBus != null && device.PciBus == source.PciBus))
                {
                    match = device;
                    return true;
                }
                if (compatible == null) compatible = new List<GpuProfile>(2);
                compatible.Add(device);
            }
            if (compatible == null)
            {
                match = null;
                return true;
            }

            List<GpuProfile> candidates = null;
            for (int i = 0; i < compatible.Count; i++)
            {
                GpuProfile device = compatible[i];
                bool ok = device.DeviceId != 0 && source.DeviceId != 0
                    ? device.DeviceId == source.DeviceId
                    : String.Equals(device.Name, source.Name, StringComparison.OrdinalIgnoreCase);
                if (!ok) continue;
                if (candidates == null) candidates = new List<GpuProfile>(2);
                candidates.Add(device);
            }
            if (candidates == null)
            {
                match = null;
                return true;
            }
            if (candidates.Count > 1 && source.Name != null)
            {
                List<GpuProfile> names = null;
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (String.Equals(candidates[i].Name, source.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (names == null) names = new List<GpuProfile>(2);
                        names.Add(candidates[i]);
                    }
                }
                if (names != null && names.Count > 0) candidates = names;
            }
            match = candidates.Count == 1 ? candidates[0] : null;
            return candidates.Count <= 1;
        }

        private static bool CompleteNvml(List<GpuProfile> devices)
        {
            if (devices == null || devices.Count == 0) return false;
            for (int i = 0; i < devices.Count; i++)
            {
                GpuProfile gpu = devices[i];
                if (!(gpu.FreeVideoMiB.HasValue && gpu.ComputeMajor.HasValue
                    && (gpu.PciBus != null || !String.IsNullOrWhiteSpace(gpu.Name))))
                    return false;
            }
            return true;
        }

        private static int Remaining(Stopwatch clock, int budgetMs)
        {
            return (int)Math.Max(0, budgetMs - clock.ElapsedMilliseconds);
        }

        private static T Available<T>(Task<ProbeResult<T>> task) where T : class
        {
            return task.IsCompleted ? task.Result.Value : null;
        }

        private static T Read<T>(Task<ProbeResult<T>> task, string name, HardwareProfile profile) where T : class
        {
            if (!task.IsCompleted)
            {
                profile.ProbeErrors.Add(name + ": timed out.");
                return null;
            }
            ProbeResult<T> result = task.Result;
            if (result.Error != null) profile.ProbeErrors.Add(name + ": " + result.Error + ".");
            return result.Value;
        }

        internal static long ToMiB(ulong bytes)
        {
            return (long)(bytes / (1024 * 1024));
        }
    }

    internal sealed class ProbeSources
    {
        internal ProbeWorker<CpuProfile> CpuFeatures = new ProbeWorker<CpuProfile>(WindowsHardware.CpuFeatures);
        internal ProbeWorker<CpuProfile> Processor = new ProbeWorker<CpuProfile>(WindowsHardware.Processor);
        internal ProbeWorker<RamProfile> Memory = new ProbeWorker<RamProfile>(WindowsHardware.Memory);
        internal ProbeWorker<PowerProfile> Power = new ProbeWorker<PowerProfile>(WindowsHardware.Power);
        internal ProbeWorker<NpuProfile> Npu = new ProbeWorker<NpuProfile>(WindowsHardware.Npu);
        internal ProbeWorker<List<GpuProfile>> Dxgi = new ProbeWorker<List<GpuProfile>>(WindowsHardware.Dxgi);
        internal ProbeWorker<List<GpuProfile>> Vulkan = new ProbeWorker<List<GpuProfile>>(VulkanHardware.Probe);
        internal ProbeWorker<CudaDevices> Cuda = new ProbeWorker<CudaDevices>(NvidiaHardware.Cuda);
        internal ProbeWorker<List<GpuProfile>> Nvml = new ProbeWorker<List<GpuProfile>>(NvidiaHardware.Nvml);
        internal ProbeWorker<List<GpuProfile>> Smi = new ProbeWorker<List<GpuProfile>>(NvidiaHardware.Smi);
    }

    internal sealed class ProbeResult<T> where T : class
    {
        internal T Value;
        internal string Error;
    }

    internal sealed class ProbeWorker<T> where T : class
    {
        private readonly Func<T> probe;
        private readonly object gate = new object();
        private Task<ProbeResult<T>> running;

        internal ProbeWorker(Func<T> probe)
        {
            this.probe = probe;
        }

        internal Task<ProbeResult<T>> Start()
        {
            lock (gate)
            {
                // Native calls cannot safely be aborted. A later run shares an
                // unfinished worker instead of starting more blocked threads.
                if (running != null && !running.IsCompleted) return running;
                try
                {
                    running = Task.Factory.StartNew<ProbeResult<T>>(Execute, CancellationToken.None,
                        TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    return running;
                }
                catch (Exception)
                {
                    return Task.FromResult(new ProbeResult<T> { Error = "worker could not start" });
                }
            }
        }

        private ProbeResult<T> Execute()
        {
            try { return new ProbeResult<T> { Value = probe() }; }
            catch (TimeoutException) { return new ProbeResult<T> { Error = "timed out" }; }
            catch (Exception error) { return new ProbeResult<T> { Error = error.GetType().Name }; }
        }
    }
}
