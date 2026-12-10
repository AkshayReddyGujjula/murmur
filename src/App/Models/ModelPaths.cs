using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Murmur.App.Models
{
    internal static class ModelPaths
    {
        internal const int BufferSize = 81920;

        // The default model store, used while the ModelsDirectory setting is empty.
        internal static string DefaultRoot(string dataRoot)
        {
            return Path.Combine(dataRoot, "models");
        }

        internal static string NormalizeRoot(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("A model store path is required.", "path");
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw new ArgumentException("Choose a normal filesystem path for the model store.", "path");
            string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length >= Path.GetPathRoot(full).Length ? trimmed : Path.GetPathRoot(full);
        }

        internal static void CheckPath(string path)
        {
            string parent = Path.GetDirectoryName(path);
            if (parent != null) CheckPath(parent);
            CheckLeaf(path);
        }

        internal static void CheckLeaf(string path)
        {
            FileAttributes? attributes = Attributes(path);
            if ((attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                throw new IOException("The model store cannot use filesystem reparse points.");
        }

        internal static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        internal static void RequireFreeSpace(string root, long bytes, long plannedBytes = 0)
        {
            ulong available, capacity, free;
            if (!GetDiskFreeSpaceEx(root, out available, out capacity, out free))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not check free space for the model store.");
            long required = bytes + (Math.Max(bytes, plannedBytes) + 9) / 10;
            if (available < (ulong)required)
                throw new IOException(String.Format("Not enough free space on {0}. This operation needs {1:N0} MiB including 10% headroom. {2:N0} MiB is available.",
                    Path.GetPathRoot(root), Math.Ceiling(required / 1048576.0), available / 1048576));
        }

        internal static bool TryHardLink(string destination, string source)
        {
            return CreateHardLink(destination, source, IntPtr.Zero);
        }

        internal static void RequireSingleLink(SafeFileHandle handle)
        {
            FileInformation info;
            if (!GetFileInformationByHandle(handle, out info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect the partial model file.");
            if (info.NumberOfLinks != 1 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The partial model file must be a regular file with a single link.");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal FileAttributes Attributes;
            private System.Runtime.InteropServices.ComTypes.FILETIME creation, access, write;
            private uint volume, sizeHigh, sizeLow;
            internal uint NumberOfLinks;
            private uint indexHigh, indexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong available, out ulong capacity, out ulong free);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    }
}
