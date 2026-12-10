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
        public const int DefaultMaxSystemPercent = 90;
        public const long LargeModelBytes = 1024L * 1024 * 1024;
        public const uint LargeModelLimitMB = 3584;   // Cohere 2B class
        public const uint DefaultLimitMB = 1536;
        // Extra KV + scheduler scratch budget for the second (preview) session sharing model weights.
        public const uint PreviewSessionHeadroomMB = 256;

        // Physical RAM the worker is expected to add when it loads this model.
        public static long EstimateLoadBytes(long modelFileBytes, AsrBackend backend)
        {
            const long Overhead = 384L * 1024 * 1024;
            // CPU keeps the mmapped weights resident; Vulkan keeps them in VRAM with a small host footprint.
            return backend == AsrBackend.Cpu ? modelFileBytes + Overhead : Overhead + modelFileBytes / 8;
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
            return limit;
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
            result.Allowed = result.ProjectedPercent <= maxPercent;
            result.Message = String.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Projected system RAM {0:F1}% (limit {1}%).", result.ProjectedPercent, maxPercent);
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
