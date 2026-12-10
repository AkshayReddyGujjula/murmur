using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Hardware
{
    internal sealed class CudaDevices
    {
        internal bool DriverPresent;
        internal int Count;
        internal readonly List<GpuProfile> Gpus = new List<GpuProfile>();
    }

    internal static class NvidiaHardware
    {
        internal static CudaDevices Cuda()
        {
            var result = new CudaDevices();
            using (var library = new DriverLibrary(Path.Combine(Environment.SystemDirectory, "nvcuda.dll")))
            {
                if (!library.Present) return result;
                result.DriverPresent = true;
                int status = library.Require<CudaInit>("cuInit")(0);
                if (status == 100) return result; // CUDA_ERROR_NO_DEVICE
                Check(status);
                Check(library.Require<CudaCount>("cuDeviceGetCount")(out result.Count));
                if (result.Count == 0) return result;

                var get = library.Require<CudaGet>("cuDeviceGet");
                var name = library.Require<CudaText>("cuDeviceGetName");
                var attribute = library.Require<CudaAttribute>("cuDeviceGetAttribute");
                var busId = library.Find<CudaText>("cuDeviceGetPCIBusId");
                var luid = library.Find<CudaLuid>("cuDeviceGetLuid");
                var total = library.Find<CudaMemory>("cuDeviceTotalMem_v2");
                var text = new StringBuilder(256);
                for (int i = 0; i < Math.Min(result.Count, HardwareProbe.MaximumDevices); i++)
                {
                    int device, major, minor;
                    if (get(out device, i) != 0 || attribute(out major, 75, device) != 0
                        || attribute(out minor, 76, device) != 0) continue;

                    text.Clear();
                    var gpu = new GpuProfile
                    {
                        VendorId = HardwareProbe.Nvidia,
                        Name = name(text, text.Capacity, device) == 0 ? text.ToString() : null,
                        CudaUsable = true,
                        ComputeMajor = major,
                        ComputeMinor = minor
                    };
                    UIntPtr bytes;
                    if (total != null && total(out bytes, device) == 0)
                    {
                        gpu.DedicatedVideoMiB = HardwareProbe.ToMiB(bytes.ToUInt64());
                        gpu.MemorySource = "CUDA";
                    }
                    text.Clear();
                    if (busId != null && busId(text, text.Capacity, device) == 0)
                        gpu.PciBus = NormalizePciBus(text.ToString());
                    long adapterId;
                    uint nodeMask;
                    if (luid != null && luid(out adapterId, out nodeMask, device) == 0) gpu.Luid = adapterId;
                    result.Gpus.Add(gpu);
                }
            }
            return result;
        }

        internal static List<GpuProfile> Nvml()
        {
            using (var library = new DriverLibrary(Path.Combine(Environment.SystemDirectory, "nvml.dll")))
            {
                if (library.Present) return ReadNvml(library);
            }
            using (var library = new DriverLibrary(NvsmiPath("nvml.dll")))
            {
                return library.Present ? ReadNvml(library) : null;
            }
        }

        private static List<GpuProfile> ReadNvml(DriverLibrary library)
        {
            var shutdown = library.Require<NvmlCall>("nvmlShutdown");
            Check(library.Require<NvmlCall>("nvmlInit_v2")());
            try
            {
                var result = new List<GpuProfile>();
                uint count;
                Check(library.Require<NvmlCount>("nvmlDeviceGetCount_v2")(out count));
                var get = library.Require<NvmlGet>("nvmlDeviceGetHandleByIndex_v2");
                var name = library.Require<NvmlText>("nvmlDeviceGetName");
                var memory = library.Require<NvmlMemory>("nvmlDeviceGetMemoryInfo");
                var capability = library.Find<NvmlCapability>("nvmlDeviceGetCudaComputeCapability");
                var pci = library.Find<NvmlPci>("nvmlDeviceGetPciInfo_v3");
                var text = new StringBuilder(256);
                for (uint i = 0; i < Math.Min(count, HardwareProbe.MaximumDevices); i++)
                {
                    var gpu = new GpuProfile { VendorId = HardwareProbe.Nvidia };
                    result.Add(gpu); // Leave missing fields visible to the fallback decision.
                    IntPtr device;
                    if (get(i, out device) != 0) continue;

                    text.Clear();
                    if (name(device, text, (uint)text.Capacity) == 0) gpu.Name = text.ToString();
                    NvmlMemoryInfo info;
                    if (memory(device, out info) == 0)
                    {
                        gpu.FreeVideoMiB = HardwareProbe.ToMiB(info.Free);
                        gpu.DedicatedVideoMiB = HardwareProbe.ToMiB(info.Total);
                        gpu.MemorySource = "NVML";
                    }
                    int major, minor;
                    if (capability != null && capability(device, out major, out minor) == 0)
                    {
                        gpu.ComputeMajor = major;
                        gpu.ComputeMinor = minor;
                    }
                    NvmlPciInfo ids;
                    if (pci != null && pci(device, out ids) == 0)
                    {
                        gpu.DeviceId = ids.DeviceId >> 16; // Device ID above the 16-bit vendor ID.
                        gpu.PciBus = NormalizePciBus(ids.BusId);
                    }
                }
                return result;
            }
            finally { shutdown(); }
        }

        internal static List<GpuProfile> Smi()
        {
            string executable = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (!File.Exists(executable)) executable = NvsmiPath("nvidia-smi.exe");
            if (!File.Exists(executable)) throw new FileNotFoundException();

            const int timeoutMs = 2000;
            var stopwatch = Stopwatch.StartNew();
            using (var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable,
                    "--query-gpu=name,pci.bus_id,pci.device_id,memory.total,memory.free,compute_cap --format=csv,noheader,nounits")
                {
                    WorkingDirectory = Path.GetDirectoryName(executable),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            })
            {
                if (!process.Start()) throw new InvalidOperationException();
                try
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(Math.Max(0, timeoutMs - (int)stopwatch.ElapsedMilliseconds))
                        || !output.Wait(Math.Max(0, timeoutMs - (int)stopwatch.ElapsedMilliseconds)))
                        throw new TimeoutException();
                    Check(process.ExitCode);
                    return ParseSmi(output.Result);
                }
                finally
                {
                    try { if (!process.HasExited) process.Kill(); }
                    catch (InvalidOperationException) { } // The child exited before Kill.
                }
            }
        }

        internal static List<GpuProfile> ParseSmi(string output)
        {
            var result = new List<GpuProfile>();
            using (var reader = new StringReader(output))
            {
                string line;
                while (result.Count < HardwareProbe.MaximumDevices && (line = reader.ReadLine()) != null)
                {
                    // Only the name can contain a comma. Parse the five fixed columns from the right.
                    string[] fields = line.Split(',');
                    int start = fields.Length - 5;
                    if (start < 1) continue;
                    string name = String.Join(",", fields, 0, start).Trim().Trim('"');
                    string bus = NormalizePciBus(fields[start]);
                    if (name.Length == 0 || bus == null) continue;

                    uint combinedId;
                    string pciId = fields[start + 1].Trim();
                    if (pciId.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) pciId = pciId.Substring(2);
                    UInt32.TryParse(pciId, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out combinedId);
                    var gpu = new GpuProfile
                    {
                        VendorId = HardwareProbe.Nvidia,
                        DeviceId = combinedId >> 16,
                        Name = name,
                        PciBus = bus,
                        DedicatedVideoMiB = ParseMiB(fields[start + 2]) ?? 0,
                        FreeVideoMiB = ParseMiB(fields[start + 3]),
                        MemorySource = "nvidia-smi"
                    };
                    int major, minor;
                    string[] version = fields[start + 4].Trim().Split('.');
                    if (version.Length == 2 && Int32.TryParse(version[0], NumberStyles.None, CultureInfo.InvariantCulture, out major)
                        && Int32.TryParse(version[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor))
                    {
                        gpu.ComputeMajor = major;
                        gpu.ComputeMinor = minor;
                    }
                    result.Add(gpu);
                }
            }
            return result;
        }

        private static long? ParseMiB(string field)
        {
            string value = field.Trim();
            if (value.EndsWith(" MiB", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(0, value.Length - 4);
            long parsed;
            return Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed) ? (long?)parsed : null;
        }

        private static string NormalizePciBus(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            var fields = value.Trim().Split(':', '.');
            if (fields.Length != 4) return null;
            var parts = new uint[4];
            for (int i = 0; i < fields.Length; i++)
                if (!UInt32.TryParse(fields[i], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out parts[i]))
                    return null;
            if (parts[1] > 255 || parts[2] > 31 || parts[3] > 7) return null;
            return String.Format(CultureInfo.InvariantCulture, "{0:X8}:{1:X2}:{2:X2}.{3:X}", parts[0], parts[1], parts[2], parts[3]);
        }

        internal static bool? HasTensorCores(uint deviceId, string name, int? major, int? minor)
        {
            // GTX 16-series can report the same CUDA 7.5 capability as RTX.
            // Include TU116/TU117 and rebinned Turing GTX 1650 variants.
            switch (deviceId)
            {
                case 0x2182: case 0x2184: case 0x2187: case 0x2188: case 0x2191: case 0x2192:
                case 0x1f82: case 0x1f91: case 0x1f92: case 0x1f95: case 0x1f96: case 0x1f97: case 0x1f99:
                    return false;
            }
            name = name ?? String.Empty;
            if (name.IndexOf("GTX 16", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("TU116", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("TU117", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (!major.HasValue) return null;
            if (major < 7) return false;
            if (major == 7 && minor == 5)
                return name.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("Tesla T4", StringComparison.OrdinalIgnoreCase) >= 0 ? (bool?)true : null;
            return true;
        }

        private static string NvsmiPath(string file)
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return String.IsNullOrEmpty(programFiles) ? null : Path.Combine(programFiles, "NVIDIA Corporation", "NVSMI", file);
        }

        private static void Check(int status)
        {
            if (status != 0) throw new InvalidOperationException();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlMemoryInfo { public ulong Total, Free, Used; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct NvmlPciInfo
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string LegacyBusId;
            public uint Domain, Bus, Device, DeviceId, SubSystemId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string BusId;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CudaInit(uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CudaCount(out int count);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CudaGet(out int device, int ordinal);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CudaAttribute(out int value, int attribute, int device);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
        private delegate int CudaText(StringBuilder text, int length, int device);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CudaLuid(out long luid, out uint nodeMask, int device);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int CudaMemory(out UIntPtr total, int device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlCall();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlCount(out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlGet(uint index, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private delegate int NvmlText(IntPtr device, StringBuilder text, uint length);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlMemory(IntPtr device, out NvmlMemoryInfo memory);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlCapability(IntPtr device, out int major, out int minor);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvmlPci(IntPtr device, out NvmlPciInfo pci);
    }
}
