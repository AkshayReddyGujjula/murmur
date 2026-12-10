using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace Murmur.App.Hardware
{
    public sealed class HardwareProfile
    {
        public HardwareProfile()
        {
            Cpu = new CpuProfile();
            Ram = new RamProfile();
            Gpus = new List<GpuProfile>();
            Npu = new NpuProfile();
            Power = new PowerProfile();
            Backends = new BackendProfile();
            ProbeErrors = new List<string>();
        }

        public CpuProfile Cpu { get; internal set; }
        public RamProfile Ram { get; internal set; }
        public List<GpuProfile> Gpus { get; private set; }
        public NpuProfile Npu { get; internal set; }
        public PowerProfile Power { get; internal set; }
        public BackendProfile Backends { get; private set; }
        public List<string> ProbeErrors { get; private set; }

        public string ToJson()
        {
            return new JavaScriptSerializer().Serialize(this);
        }
    }

    public sealed class CpuProfile
    {
        public string Name { get; set; }
        public int PhysicalCores { get; set; }
        public int LogicalProcessors { get; set; }
        public int MaxClockMhz { get; set; }
        public bool Avx2 { get; set; }
        public bool Avx512F { get; set; }
    }

    public sealed class RamProfile
    {
        public long TotalMiB { get; set; }
        public long AvailableMiB { get; set; }
    }

    public sealed class GpuProfile
    {
        public string Name { get; set; }
        public uint VendorId { get; set; }
        public uint DeviceId { get; set; }
        public bool Integrated { get; set; }
        public long DedicatedVideoMiB { get; set; }
        public long SharedSystemMiB { get; set; }
        public long? FreeVideoMiB { get; set; }
        public string MemorySource { get; set; }
        public bool VulkanUsable { get; set; }
        public string VulkanApiVersion { get; set; }
        public string VulkanDeviceType { get; set; }
        public long VulkanDeviceLocalMiB { get; set; }
        public bool CudaUsable { get; set; }
        public int? ComputeMajor { get; set; }
        public int? ComputeMinor { get; set; }
        public bool? TensorCores { get; set; }

        internal long? Luid { get; set; }
        internal string PciBus { get; set; }

        internal GpuProfile Copy()
        {
            return (GpuProfile)MemberwiseClone();
        }
    }

    public sealed class NpuProfile
    {
        public bool Present { get; set; }
        public string Name { get; set; }
        public string DriverVersion { get; set; }
    }

    public sealed class PowerProfile
    {
        public bool? OnAc { get; set; }
        public int? BatteryPercent { get; set; }
    }

    public sealed class BackendProfile
    {
        public bool VulkanUsable { get; set; }
        public bool CudaDriverPresent { get; set; }
        public int CudaDeviceCount { get; set; }
    }
}
