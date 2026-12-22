using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Murmur.App.Local
{
    public sealed class MemoryGateResult
    {
        public bool Allowed;
        public double ProjectedPercent;
        public string Message;
    }

    public static class MemoryGate
    {
        public const int DefaultMaxSystemPercent = 95;
        public const int SpeakerLabelMaxSystemPercent = 90;   // labels can wait, dictation and meetings cannot
        public const long LargeModelBytes = 1024L * 1024 * 1024;
        public const uint LargeModelLimitMB = 3584;   // Cohere 2B class
        public const uint DefaultLimitMB = 1536;
        // Kept for API compatibility; the worker no longer adds preview headroom because
        // previews share the main session (RunPreview resets any active stream first).
        public const uint PreviewSessionHeadroomMB = 256;
        public const long CompactModelMaxBytes = 1717986918L;   // 1.6 GiB (matches LocalModelResolver.Compact2BMaxBytes)
        public const uint SmallModelPrivateCapMB = 2304;       // strict CPU worker budget for models <= 1.6 GiB
        public const uint SmallModelVulkanPrivateCapMB = 3328; // Vulkan WDDM private-commit cap (measured Q4_K_M peak 2780 MiB priv / 2092 MiB WS)
        public const int CriticalSystemMemoryPercent = 93;
        public const int ExhaustedSystemMemoryPercent = 97;

        private const long LoadOverheadBytes = 384L * 1024 * 1024;

        // Physical RAM the worker is expected to add when it loads this model.
        public static long EstimateLoadBytes(long modelFileBytes, AsrBackend backend)
        {
            // CPU keeps the mmapped weights resident; Vulkan keeps them in VRAM with a small host footprint.
            return backend == AsrBackend.Cpu ? modelFileBytes + LoadOverheadBytes : LoadOverheadBytes + modelFileBytes / 8;
        }

        // Unified-memory GPUs (e.g. Intel Arc 140V) share system RAM with VRAM, so Vulkan weights
        // count fully against RAM headroom; this keeps projected RAM safely under the limit.
        public static long EstimateLoadBytes(long modelFileBytes, AsrBackend backend, bool integratedGpu)
        {
            if (integratedGpu && backend == AsrBackend.Vulkan) return modelFileBytes + LoadOverheadBytes;
            return EstimateLoadBytes(modelFileBytes, backend);
        }

        public static uint DefaultPrivateLimitMB(long modelFileBytes)
        {
            return modelFileBytes > LargeModelBytes ? LargeModelLimitMB : DefaultLimitMB;
        }

        // On Vulkan, WDDM mirrors GPU allocations into the process's private commit (Cohere 2B peaked at
        // 3583 MiB private with only ~230 MiB resident), so the limit grows by the weights plus 1 GiB of scratch.
        public static uint DefaultPrivateLimitMB(long modelFileBytes, string backendUsed)
        {
            uint limit = DefaultPrivateLimitMB(modelFileBytes);
            if (backendUsed == "vulkan") limit += (uint)(modelFileBytes / (1024 * 1024)) + 1024;
            // Strict budget for compact models (e.g. Cohere 2B Q4_K_M at ~1.31 GiB): on CPU,
            // cap at 2304 MiB; on Vulkan, WDDM mirrors GPU allocations into private commit
            // (~700-900 MiB above the ~2092 MiB working set, measured 2780 MiB peak on Arc 140V),
            // so cap Vulkan private commit at 3328 MiB instead of the uncapped ~5.9 GiB formula.
            uint compactCap = backendUsed == "vulkan" ? SmallModelVulkanPrivateCapMB : SmallModelPrivateCapMB;
            if (modelFileBytes > 0 && modelFileBytes <= CompactModelMaxBytes && limit > compactCap)
                limit = compactCap;
            return limit;
        }

        // Worker private-commit ceiling in bytes. For models up to 1.6 GiB this is the existing
        // default limit capped at 2304 MiB; larger models keep the existing (mirror-aware) limit.
        // integratedGpu does not reduce the ceiling: shared weights still count against private
        // commit on unified-memory GPUs, so the same cap applies.
        public static long MaxPrivateBytes(long modelFileBytes, AsrBackend backend, bool integratedGpu)
        {
            uint mb = DefaultPrivateLimitMB(modelFileBytes, backend == AsrBackend.Vulkan ? "vulkan" : "cpu");
            return (long)mb * 1024 * 1024;
        }

        public static bool IsCriticalSystemLoad(int systemMemoryLoadPercent)
        {
            return systemMemoryLoadPercent >= CriticalSystemMemoryPercent;
        }

        // Forwarded to LocalMemory (GlobalMemoryStatusEx); 0..100, 0 = unreadable.
        public static int SystemMemoryLoadPercent()
        {
            return LocalMemory.SystemMemoryLoadPercent();
        }

        // A model on shared graphics takes about 370 MB more in its first run than the estimate says. Above
        // 90% that has to fit below the point where the memory guard unloads a model at once, or a small
        // PC would load and unload it in turns. 16 GB: 94.7%, 8 GB: 92.3%.
        private static double LoadLimit(ulong totalPhysical, int maxPercent)
        {
            double room = ExhaustedSystemMemoryPercent - 100.0 * LoadOverheadBytes / totalPhysical;
            return maxPercent <= 90 ? maxPercent : Math.Max(90, Math.Min(maxPercent, room));
        }

        public static MemoryGateResult Check(ulong totalPhysical, ulong availablePhysical, long requiredBytes, int maxPercent)
        {
            MemoryGateResult result = new MemoryGateResult();
            if (maxPercent <= 0) maxPercent = DefaultMaxSystemPercent;
            if (totalPhysical == 0)
            {
                result.Message = "System memory could not be read.";
                return result;
            }
            double used = (double)(totalPhysical - Math.Min(availablePhysical, totalPhysical)) + Math.Max(0, requiredBytes);
            result.ProjectedPercent = 100.0 * used / totalPhysical;
            double limit = LoadLimit(totalPhysical, maxPercent);
            result.Allowed = result.ProjectedPercent <= limit;
            result.Message = String.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Projected system RAM {0:F1}% (limit {1:0.#}%).", result.ProjectedPercent, limit);
            return result;
        }
    }

    public static class LocalMemory
    {
        public static bool TryGetSystem(out ulong total, out ulong available)
        {
            MemoryStatusEx status = new MemoryStatusEx();
            status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
            if (!GlobalMemoryStatusEx(ref status)) { total = 0; available = 0; return false; }
            total = status.TotalPhys;
            available = status.AvailPhys;
            return true;
        }

        // 0..100, or 0 when the status cannot be read (callers treat 0 as not critical).
        public static int SystemMemoryLoadPercent()
        {
            MemoryStatusEx status = new MemoryStatusEx();
            status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
            if (!GlobalMemoryStatusEx(ref status)) return 0;
            return (int)status.MemoryLoad;
        }

        public static MemoryGateResult CheckSystem(long requiredBytes, int maxPercent)
        {
            ulong total, available;
            TryGetSystem(out total, out available);
            return MemoryGate.Check(total, available, requiredBytes, maxPercent);
        }

        public static void Current(out ulong privateBytes, out ulong workingSet, out ulong peakWorkingSet)
        {
            ProcessMemoryCounters counters;
            counters.Size = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters));
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out counters, counters.Size))
            {
                privateBytes = workingSet = peakWorkingSet = 0;
                return;
            }
            privateBytes = counters.PrivateUsage.ToUInt64();
            workingSet = counters.WorkingSetSize.ToUInt64();
            peakWorkingSet = counters.PeakWorkingSetSize.ToUInt64();
        }

        public static ulong PrivateBytes()
        {
            ulong p, w, pw;
            Current(out p, out w, out pw);
            return p;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            internal uint Length, MemoryLoad;
            internal ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            internal uint Size, PageFaultCount;
            internal UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);
    }
}
