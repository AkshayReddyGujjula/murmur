using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;

namespace Murmur.App.Hardware
{
    internal static class WindowsHardware
    {
        internal static CpuProfile CpuFeatures()
        {
            return new CpuProfile
            {
                LogicalProcessors = Environment.ProcessorCount,
                Avx2 = IsProcessorFeaturePresent(40),
                Avx512F = IsProcessorFeaturePresent(41)
            };
        }

        internal static CpuProfile Processor()
        {
            var cpu = new CpuProfile();
            var names = new List<string>();
            using (var rows = Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor"))
            {
                foreach (ManagementObject row in rows)
                {
                    using (row)
                    {
                        string name = Convert.ToString(row["Name"]).Trim();
                        if (name.Length != 0 && !names.Contains(name)) names.Add(name);
                        cpu.PhysicalCores += Convert.ToInt32(row["NumberOfCores"]);
                        cpu.LogicalProcessors += Convert.ToInt32(row["NumberOfLogicalProcessors"]);
                        cpu.MaxClockMhz = Math.Max(cpu.MaxClockMhz, Convert.ToInt32(row["MaxClockSpeed"]));
                    }
                }
            }
            cpu.Name = String.Join(" / ", names);
            return cpu;
        }

        internal static RamProfile Memory()
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            if (!GlobalMemoryStatusEx(ref status)) throw new InvalidOperationException();
            return new RamProfile
            {
                TotalMiB = HardwareProbe.ToMiB(status.TotalPhysical),
                AvailableMiB = HardwareProbe.ToMiB(status.AvailablePhysical)
            };
        }

        internal static PowerProfile Power()
        {
            SystemPowerStatus status;
            if (!GetSystemPowerStatus(out status)) throw new InvalidOperationException();
            return new PowerProfile
            {
                OnAc = status.AcLineStatus <= 1 ? (bool?)(status.AcLineStatus == 1) : null,
                BatteryPercent = (status.BatteryFlags & 128) == 0 && status.BatteryPercent <= 100 ? (int?)status.BatteryPercent : null
            };
        }

        internal static NpuProfile Npu()
        {
            string[] deviceIds = { "7D1D", "AD1D", "643E", "B03E", "FD3E", "D71D" };
            string pciFilter = String.Join(" OR ", deviceIds.Select(id =>
                @"PNPDeviceID LIKE 'PCI\\VEN[_]8086&DEV[_]" + id + "%'"));
            string instanceId = null;
            var npu = new NpuProfile();
            using (var rows = Query("SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE ConfigManagerErrorCode = 0 AND "
                + "(Name LIKE '%AI Boost%' OR " + pciFilter + ")"))
            {
                foreach (ManagementObject row in rows)
                {
                    using (row)
                    {
                        npu.Present = true;
                        npu.Name = Convert.ToString(row["Name"]);
                        instanceId = Convert.ToString(row["PNPDeviceID"]);
                    }
                    break;
                }
            }
            if (!String.IsNullOrEmpty(instanceId))
            {
                // The instance ID is used only to locate the corresponding signed driver.
                string quotedId = instanceId.Replace("\\", "\\\\").Replace("'", "\\'");
                try
                {
                    using (var rows = Query("SELECT DriverVersion FROM Win32_PnPSignedDriver WHERE DeviceID = '" + quotedId + "'"))
                    {
                        foreach (ManagementObject row in rows)
                        {
                            using (row) npu.DriverVersion = Convert.ToString(row["DriverVersion"]);
                            break;
                        }
                    }
                }
                catch (ManagementException) { } // Preserve detection when driver metadata is unavailable.
            }
            return npu;
        }

        private static ManagementObjectCollection Query(string wql)
        {
            var options = new EnumerationOptions { ReturnImmediately = true, Timeout = TimeSpan.FromMilliseconds(900) };
            using (var searcher = new ManagementObjectSearcher(@"root\cimv2", wql, options))
                return searcher.Get();
        }

        internal static List<GpuProfile> Dxgi()
        {
            var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            IntPtr factory;
            Marshal.ThrowExceptionForHR(CreateDXGIFactory1(ref iid, out factory));
            try
            {
                // COM slots include IUnknown and all inherited interface methods.
                var enumerate = (EnumAdapters1)VtableMethod(factory, 12, typeof(EnumAdapters1));
                var result = new List<GpuProfile>();
                for (uint i = 0; i < HardwareProbe.MaximumDevices; i++)
                {
                    IntPtr adapter;
                    int hr = enumerate(factory, i, out adapter);
                    if (hr == unchecked((int)0x887A0002)) break; // DXGI_ERROR_NOT_FOUND
                    Marshal.ThrowExceptionForHR(hr);
                    try
                    {
                        var getDescription = (GetDesc1)VtableMethod(adapter, 10, typeof(GetDesc1));
                        AdapterDesc description;
                        Marshal.ThrowExceptionForHR(getDescription(adapter, out description));
                        if ((description.Flags & 2) != 0) continue; // DXGI_ADAPTER_FLAG_SOFTWARE
                        result.Add(new GpuProfile
                        {
                            Name = description.Description,
                            VendorId = description.VendorId,
                            DeviceId = description.DeviceId,
                            DedicatedVideoMiB = HardwareProbe.ToMiB(description.DedicatedVideoMemory.ToUInt64()),
                            SharedSystemMiB = HardwareProbe.ToMiB(description.SharedSystemMemory.ToUInt64()),
                            MemorySource = "DXGI",
                            Luid = ((long)description.LuidHigh << 32) | description.LuidLow
                        });
                    }
                    finally { Marshal.Release(adapter); }
                }
                return result;
            }
            finally { Marshal.Release(factory); }
        }

        private static Delegate VtableMethod(IntPtr instance, int slot, Type signature)
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), signature);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapters1(IntPtr factory, uint index, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDesc1(IntPtr adapter, out AdapterDesc description);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
            public ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte AcLineStatus, BatteryFlags, BatteryPercent, SystemStatus;
            public uint BatteryLifeTime, BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessorFeaturePresent(uint feature);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
    }

    internal sealed class DriverLibrary : IDisposable
    {
        private IntPtr handle;

        internal DriverLibrary(string path)
        {
            if (path != null)
                handle = LoadLibraryEx(path, IntPtr.Zero, 0x00000900); // DLL_LOAD_DIR | SYSTEM32
        }

        internal bool Present { get { return handle != IntPtr.Zero; } }

        internal T Find<T>(string name) where T : class
        {
            IntPtr address = handle == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(handle, name);
            return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(address, typeof(T)) as T;
        }

        internal T Require<T>(string name) where T : class
        {
            T entry = Find<T>(name);
            if (entry == null) throw new EntryPointNotFoundException();
            return entry;
        }

        public void Dispose()
        {
            if (handle != IntPtr.Zero)
            {
                FreeLibrary(handle);
                handle = IntPtr.Zero;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr library, string name);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr library);
    }
}
