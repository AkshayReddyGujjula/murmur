using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Hardware
{
    internal static class VulkanHardware
    {
        private const uint ApiVersion11 = (1u << 22) | (1u << 12);
        // Vulkan 1.x x64 VkPhysicalDeviceProperties includes a large limits
        // struct. Read only the stable prefix and leave ample aligned storage
        // for the complete struct (also when embedded in Properties2).
        private const int PropertiesBufferSize = 4096;
        private const int PhysicalDeviceIdPropertiesSize = 64;
        private const int DeviceLuidOffset = 48;
        private const int DeviceNodeMaskOffset = 56;
        private const int DeviceLuidValidOffset = 60;

        internal static List<GpuProfile> Probe()
        {
            var result = new List<GpuProfile>();
            using (var library = new DriverLibrary(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")))
            {
                if (!library.Present) return result;
                var create = library.Require<CreateInstance>("vkCreateInstance");
                var destroy = library.Require<DestroyInstance>("vkDestroyInstance");
                var enumerate = library.Require<EnumerateDevices>("vkEnumeratePhysicalDevices");
                var getProperties = library.Require<GetProperties>("vkGetPhysicalDeviceProperties");
                var getMemory = library.Require<GetProperties>("vkGetPhysicalDeviceMemoryProperties");
                var getQueues = library.Require<GetQueues>("vkGetPhysicalDeviceQueueFamilyProperties");
                var enumerateVersion = library.Find<EnumerateVersion>("vkEnumerateInstanceVersion");
                uint loaderVersion;
                bool useVersion11 = enumerateVersion != null && enumerateVersion(out loaderVersion) == 0
                    && loaderVersion >= ApiVersion11;

                var app = new ApplicationInfo { Type = 0, ApiVersion = useVersion11 ? ApiVersion11 : 1u << 22 };
                IntPtr appBuffer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ApplicationInfo)));
                IntPtr instance;
                try
                {
                    Marshal.StructureToPtr(app, appBuffer, false);
                    var info = new InstanceCreateInfo { Type = 1, ApplicationInfo = appBuffer };
                    CheckResult(create(ref info, IntPtr.Zero, out instance));
                }
                finally { Marshal.FreeHGlobal(appBuffer); }

                try
                {
                    GetProperties getProperties2 = useVersion11 ? ResolveProperties2(library, instance) : null;
                    uint count = 0;
                    CheckResult(enumerate(instance, ref count, IntPtr.Zero));
                    if (count == 0) return result;
                    count = Math.Min(count, HardwareProbe.MaximumDevices);
                    IntPtr devices = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
                    IntPtr scratch = Marshal.AllocHGlobal(PropertiesBufferSize);
                    byte[] nameBytes = new byte[256];
                    try
                    {
                        CheckResult(enumerate(instance, ref count, devices), allowIncomplete: true);
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr device = Marshal.ReadIntPtr(devices, i * IntPtr.Size);
                            GpuProfile gpu = ReadDevice(device, getProperties, getProperties2, getMemory, getQueues, scratch, nameBytes);
                            if (gpu != null) result.Add(gpu);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(scratch);
                        Marshal.FreeHGlobal(devices);
                    }
                }
                finally { destroy(instance, IntPtr.Zero); }
            }
            return result;
        }

        private static GetProperties ResolveProperties2(DriverLibrary library, IntPtr instance)
        {
            var resolve = library.Find<GetInstanceProcAddr>("vkGetInstanceProcAddr");
            IntPtr address = resolve == null ? IntPtr.Zero : resolve(instance, "vkGetPhysicalDeviceProperties2");
            return address == IntPtr.Zero ? null : (GetProperties)Marshal.GetDelegateForFunctionPointer(address, typeof(GetProperties));
        }

        private static GpuProfile ReadDevice(IntPtr device, GetProperties properties, GetProperties properties2,
            GetProperties memory, GetQueues queues, IntPtr buffer, byte[] nameBytes)
        {
            properties(device, buffer);
            uint apiVersion = (uint)Marshal.ReadInt32(buffer);
            uint vendorId = (uint)Marshal.ReadInt32(buffer, 8);
            uint deviceId = (uint)Marshal.ReadInt32(buffer, 12);
            int type = Marshal.ReadInt32(buffer, 16);
            if (type == 4) return null; // VK_PHYSICAL_DEVICE_TYPE_CPU, e.g. software rendering.

            // deviceName follows five 32-bit fields and is a fixed UTF-8 char[256].
            Marshal.Copy(IntPtr.Add(buffer, 20), nameBytes, 0, nameBytes.Length);
            int length = Array.IndexOf(nameBytes, (byte)0);
            string name = Encoding.UTF8.GetString(nameBytes, 0, length < 0 ? nameBytes.Length : length);
            long? luid = properties2 != null && apiVersion >= ApiVersion11 ? ReadLuid(device, properties2, buffer) : null;

            memory(device, buffer);
            long local = LocalMemoryMiB(buffer);
            bool integrated = type == 1;
            return new GpuProfile
            {
                Name = name,
                VendorId = vendorId,
                DeviceId = deviceId,
                Luid = luid,
                Integrated = integrated,
                VulkanApiVersion = String.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}.{1}.{2}",
                    (apiVersion >> 22) & 0x7f, (apiVersion >> 12) & 0x3ff, apiVersion & 0xfff),
                VulkanDeviceType = type == 1 ? "Integrated" : type == 2 ? "Discrete" : type == 3 ? "Virtual" : "Other",
                VulkanDeviceLocalMiB = local,
                VulkanUsable = local > 0 && HasComputeQueue(device, queues, buffer),
                DedicatedVideoMiB = integrated ? 0 : local,
                SharedSystemMiB = integrated ? local : 0,
                MemorySource = "Vulkan"
            };
        }

        private static long? ReadLuid(IntPtr device, GetProperties properties2, IntPtr buffer)
        {
            // Both chained structures start with sType at 0 and pNext at 8
            // on x64. Place VkPhysicalDeviceIDProperties outside the payload.
            IntPtr ids = IntPtr.Add(buffer, PropertiesBufferSize - PhysicalDeviceIdPropertiesSize);
            PrepareIdProperties(ids);
            Marshal.WriteInt32(buffer, 0, 1000059001); // VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2
            Marshal.WriteIntPtr(buffer, 8, ids);
            properties2(device, buffer);
            return ReadLuidFromIdProperties(ids);
        }

        // VkPhysicalDeviceIDProperties (x64): sType @ 0, pNext @ 8,
        // deviceUUID @ 16, driverUUID @ 32, deviceLUID @ 48,
        // deviceNodeMask @ 56, deviceLUIDValid @ 60.
        internal static void PrepareIdProperties(IntPtr ids)
        {
            Marshal.WriteInt32(ids, 0, 1000071004); // VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES
            Marshal.WriteIntPtr(ids, 8, IntPtr.Zero);
            Marshal.WriteInt64(ids, DeviceLuidOffset, 0L);
            Marshal.WriteInt32(ids, DeviceNodeMaskOffset, 0);
            Marshal.WriteInt32(ids, DeviceLuidValidOffset, 0);
        }

        internal static long? ReadLuidFromIdProperties(IntPtr ids)
        {
            if (Marshal.ReadInt32(ids, DeviceLuidValidOffset) == 0)
            {
                return null;
            }
            return Marshal.ReadInt64(ids, DeviceLuidOffset);
        }

        internal static long LocalMemoryMiB(IntPtr buffer)
        {
            // VkPhysicalDeviceMemoryProperties on x64 has 32 VkMemoryType
            // entries of 8 bytes, then memoryHeapCount at 260. The existing
            // 8-byte alignment places the 16-byte VkMemoryHeap entries at 264.
            uint count = (uint)Marshal.ReadInt32(buffer, 260);
            if (count > 16) throw new InvalidOperationException();
            ulong largest = 0;
            for (int i = 0; i < count; i++)
            {
                int offset = 264 + i * 16;
                if ((Marshal.ReadInt32(buffer, offset + 8) & 1) != 0) // VK_MEMORY_HEAP_DEVICE_LOCAL_BIT
                    largest = Math.Max(largest, unchecked((ulong)Marshal.ReadInt64(buffer, offset)));
            }
            return HardwareProbe.ToMiB(largest);
        }

        private static bool HasComputeQueue(IntPtr device, GetQueues queues, IntPtr buffer)
        {
            uint count = 0;
            queues(device, ref count, IntPtr.Zero);
            if (count == 0) return false;
            // VkQueueFamilyProperties is six 32-bit fields (the final three
            // are VkExtent3D). Only queueFlags and queueCount are read.
            count = Math.Min(count, PropertiesBufferSize / 24);
            queues(device, ref count, buffer);
            for (int i = 0; i < count; i++)
            {
                int offset = i * 24;
                if ((Marshal.ReadInt32(buffer, offset) & 2) != 0 && Marshal.ReadInt32(buffer, offset + 4) > 0)
                    return true;
            }
            return false;
        }

        private static void CheckResult(int result, bool allowIncomplete = false)
        {
            if (result != 0 && !(allowIncomplete && result == 5)) // VK_INCOMPLETE
                throw new InvalidOperationException();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ApplicationInfo
        {
            public uint Type;
            public IntPtr Next, ApplicationName;
            public uint ApplicationVersion;
            public IntPtr EngineName;
            public uint EngineVersion, ApiVersion;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InstanceCreateInfo
        {
            public uint Type;
            public IntPtr Next;
            public uint Flags;
            public IntPtr ApplicationInfo;
            public uint EnabledLayerCount;
            public IntPtr EnabledLayerNames;
            public uint EnabledExtensionCount;
            public IntPtr EnabledExtensionNames;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int EnumerateVersion(out uint version);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int CreateInstance(ref InstanceCreateInfo info, IntPtr allocator, out IntPtr instance);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void DestroyInstance(IntPtr instance, IntPtr allocator);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int EnumerateDevices(IntPtr instance, ref uint count, IntPtr devices);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void GetProperties(IntPtr device, IntPtr properties);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void GetQueues(IntPtr device, ref uint count, IntPtr properties);
        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Ansi)]
        private delegate IntPtr GetInstanceProcAddr(IntPtr instance, string name);
    }
}
