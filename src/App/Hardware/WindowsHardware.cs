using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Murmur.App.Hardware
{
    internal static class WindowsHardware
    {
        private static readonly string[] IntelNpuDeviceIds = { "7D1D", "AD1D", "643E", "B03E", "FD3E", "D71D" };
        private static readonly DevPropKey DevPkeyDeviceDriverVersion = new DevPropKey
        {
            FmtId = new Guid("A8B865DD-2E3D-4094-AD97-E593A70C75D6"),
            Pid = 3
        };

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
            int physicalCores, logicalProcessors;
            if (TryReadProcessorTopology(out physicalCores, out logicalProcessors))
            {
                cpu.PhysicalCores = physicalCores;
                cpu.LogicalProcessors = logicalProcessors;
            }
            else
            {
                cpu.LogicalProcessors = Environment.ProcessorCount;
            }

            var names = new List<string>(2);
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor"))
            {
                if (root != null)
                {
                    string[] subKeys = root.GetSubKeyNames();
                    for (int i = 0; i < subKeys.Length; i++)
                    {
                        using (RegistryKey key = root.OpenSubKey(subKeys[i]))
                        {
                            if (key == null) continue;
                            string name = key.GetValue("ProcessorNameString") as string;
                            if (name != null)
                            {
                                name = name.Trim();
                                if (name.Length != 0 && !names.Contains(name)) names.Add(name);
                            }
                            object mhzObj = key.GetValue("~MHz");
                            if (mhzObj != null)
                            {
                                int mhz = Convert.ToInt32(mhzObj);
                                if (mhz > cpu.MaxClockMhz) cpu.MaxClockMhz = mhz;
                            }
                        }
                    }
                }
            }
            cpu.Name = String.Join(" / ", names);
            return cpu;
        }

        private static bool TryReadProcessorTopology(out int physicalCores, out int logicalProcessors)
        {
            physicalCores = 0;
            logicalProcessors = 0;
            uint length = 0;
            GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref length);
            if (length == 0 || Marshal.GetLastWin32Error() != 122) return false; // ERROR_INSUFFICIENT_BUFFER
            IntPtr buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (!GetLogicalProcessorInformationEx(0, buffer, ref length)) return false;
                int offset = 0;
                int total = (int)length;
                while (offset + 8 <= total)
                {
                    int relationship = Marshal.ReadInt32(buffer, offset);
                    int size = Marshal.ReadInt32(buffer, offset + 4);
                    if (size <= 0 || offset + size > total) break;
                    if (relationship == 0 && size >= 48) // RelationProcessorCore
                    {
                        physicalCores++;
                        ushort groupCount = unchecked((ushort)Marshal.ReadInt16(buffer, offset + 30));
                        int groupOffset = offset + 32;
                        for (int g = 0; g < groupCount && groupOffset + 16 <= offset + size; g++, groupOffset += 16)
                        {
                            ulong mask = unchecked((ulong)Marshal.ReadInt64(buffer, groupOffset));
                            while (mask != 0)
                            {
                                mask &= mask - 1;
                                logicalProcessors++;
                            }
                        }
                    }
                    offset += size;
                }
                return physicalCores > 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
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
            const uint DigcfPresent = 0x00000002;
            const uint DigcfAllClasses = 0x00000004;
            const uint SpdrpDeviceDesc = 0x00000000;
            const uint SpdrpFriendlyName = 0x0000000C;

            var npu = new NpuProfile();
            IntPtr devInfoSet = SetupDiGetClassDevs(IntPtr.Zero, "PCI", IntPtr.Zero, DigcfAllClasses | DigcfPresent);
            if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1)) return npu;
            try
            {
                var devInfo = new SpDevInfoData { CbSize = (uint)Marshal.SizeOf(typeof(SpDevInfoData)) };
                var idBuf = new StringBuilder(512);
                var propBuf = new byte[512];
                for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfo); index++)
                {
                    bool matchedById = false;
                    idBuf.Length = 0;
                    uint req;
                    if (SetupDiGetDeviceInstanceId(devInfoSet, ref devInfo, idBuf, (uint)idBuf.Capacity, out req))
                    {
                        matchedById = MatchesIntelNpuInstanceId(idBuf);
                    }

                    bool matchedByName = false;
                    string friendlyName = null;
                    int propLen;
                    if (TryReadRegistryStringBytes(devInfoSet, ref devInfo, SpdrpFriendlyName, propBuf, out propLen))
                    {
                        if (ContainsAsciiIgnoreCaseUtf16(propBuf, propLen, "ai boost")) matchedByName = true;
                        if (matchedById || matchedByName) friendlyName = DecodeUtf16Z(propBuf, propLen);
                    }

                    string descName = null;
                    if ((!matchedById && !matchedByName) || String.IsNullOrEmpty(friendlyName))
                    {
                        if (TryReadRegistryStringBytes(devInfoSet, ref devInfo, SpdrpDeviceDesc, propBuf, out propLen))
                        {
                            if (!matchedByName && ContainsAsciiIgnoreCaseUtf16(propBuf, propLen, "ai boost")) matchedByName = true;
                            if (matchedById || matchedByName) descName = DecodeUtf16Z(propBuf, propLen);
                        }
                    }

                    if (!matchedById && !matchedByName) continue;

                    uint devStatus, problem;
                    if (CM_Get_DevNode_Status(out devStatus, out problem, devInfo.DevInst, 0) != 0 || problem != 0)
                        continue;

                    npu.Present = true;
                    npu.Name = !String.IsNullOrEmpty(friendlyName) ? friendlyName : descName;
                    npu.DriverVersion = ReadDeviceStringProperty(devInfoSet, ref devInfo, DevPkeyDeviceDriverVersion, propBuf);
                    break;
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }
            return npu;
        }

        private static bool MatchesIntelNpuInstanceId(StringBuilder id)
        {
            const string prefix = @"PCI\VEN_8086&DEV_";
            if (id.Length < prefix.Length + 4) return false;
            for (int i = 0; i < prefix.Length; i++)
            {
                char c = id[i];
                if (c >= 'a' && c <= 'z') c = (char)(c - 32);
                if (c != prefix[i]) return false;
            }
            for (int k = 0; k < IntelNpuDeviceIds.Length; k++)
            {
                string devId = IntelNpuDeviceIds[k];
                bool eq = true;
                for (int i = 0; i < 4; i++)
                {
                    char c = id[prefix.Length + i];
                    if (c >= 'a' && c <= 'z') c = (char)(c - 32);
                    if (c != devId[i]) { eq = false; break; }
                }
                if (eq) return true;
            }
            return false;
        }

        private static bool TryReadRegistryStringBytes(IntPtr devInfoSet, ref SpDevInfoData devInfo, uint property, byte[] buffer, out int byteLen)
        {
            uint regType;
            uint required;
            if (SetupDiGetDeviceRegistryProperty(devInfoSet, ref devInfo, property, out regType, buffer, (uint)buffer.Length, out required)
                && required >= 2)
            {
                byteLen = (int)Math.Min(required, (uint)buffer.Length);
                return true;
            }
            byteLen = 0;
            return false;
        }

        private static bool ContainsAsciiIgnoreCaseUtf16(byte[] utf16Bytes, int byteLen, string lowerNeedle)
        {
            int charCount = byteLen / 2;
            int needleLen = lowerNeedle.Length;
            int limit = charCount - needleLen;
            for (int i = 0; i <= limit; i++)
            {
                bool match = true;
                for (int j = 0; j < needleLen; j++)
                {
                    int off = (i + j) * 2;
                    if (utf16Bytes[off + 1] != 0) { match = false; break; }
                    byte b = utf16Bytes[off];
                    if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
                    if (b != (byte)lowerNeedle[j]) { match = false; break; }
                }
                if (match) return true;
            }
            return false;
        }

        private static string DecodeUtf16Z(byte[] utf16Bytes, int byteLen)
        {
            int len = byteLen & ~1;
            while (len >= 2 && utf16Bytes[len - 2] == 0 && utf16Bytes[len - 1] == 0) len -= 2;
            return len <= 0 ? null : Encoding.Unicode.GetString(utf16Bytes, 0, len);
        }

        private static string ReadDeviceStringProperty(IntPtr devInfoSet, ref SpDevInfoData devInfo, DevPropKey key, byte[] buffer)
        {
            uint propType;
            uint required;
            if (SetupDiGetDeviceProperty(devInfoSet, ref devInfo, ref key, out propType, buffer, (uint)buffer.Length, out required, 0)
                && required >= 2)
            {
                return DecodeUtf16Z(buffer, (int)Math.Min(required, (uint)buffer.Length));
            }
            return null;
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

        [StructLayout(LayoutKind.Sequential)]
        private struct SpDevInfoData
        {
            public uint CbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DevPropKey
        {
            public Guid FmtId;
            public uint Pid;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessorFeaturePresent(uint feature);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLogicalProcessorInformationEx(uint relationshipType, IntPtr buffer, ref uint returnedLength);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string enumerator, IntPtr hwndParent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
            StringBuilder deviceInstanceId, uint deviceInstanceIdSize, out uint requiredSize);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
            uint property, out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiGetDeviceProperty(IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData,
            ref DevPropKey propertyKey, out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
        [DllImport("cfgmgr32.dll")]
        private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);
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
