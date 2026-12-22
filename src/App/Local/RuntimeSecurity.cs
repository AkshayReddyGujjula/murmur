using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Murmur.App.Local
{
    internal sealed class PinnedRuntimeFile
    {
        internal readonly string Name;
        internal readonly long SizeBytes;
        internal readonly string Sha256;
        internal readonly bool IsCoreDll;
        internal readonly bool IsBackendDll;

        internal PinnedRuntimeFile(string name, long sizeBytes, string sha256, bool isCoreDll, bool isBackendDll)
        {
            Name = name;
            SizeBytes = sizeBytes;
            Sha256 = sha256;
            IsCoreDll = isCoreDll;
            IsBackendDll = isBackendDll;
        }
    }

    // Holds FileShare.Read handles on verified runtime files across LoadLibraryEx / backend init
    // so no other process can modify, delete, or rename the verified DLLs in between (TOCTOU).
    internal sealed class VerifiedRuntimeLock : IDisposable
    {
        internal readonly string Directory;
        internal readonly string ContractJson;
        private readonly List<FileStream> coreStreams;
        private readonly List<FileStream> backendStreams;
        private bool disposed;

        internal VerifiedRuntimeLock(string directory, string contractJson, List<FileStream> coreStreams, List<FileStream> backendStreams)
        {
            Directory = directory;
            ContractJson = contractJson;
            this.coreStreams = coreStreams;
            this.backendStreams = backendStreams;
        }

        internal void ReleaseCoreHandles()
        {
            DisposeList(coreStreams);
        }

        internal void ReleaseBackendHandles()
        {
            DisposeList(backendStreams);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            DisposeList(coreStreams);
            DisposeList(backendStreams);
        }

        private static void DisposeList(List<FileStream> streams)
        {
            if (streams == null) return;
            for (int i = 0; i < streams.Count; i++)
            {
                try { if (streams[i] != null) streams[i].Dispose(); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
            streams.Clear();
        }
    }

    // Security boundary for the transcribe.cpp v0.6.0 Windows x86_64 cpu+vulkan runtime:
    // - Rejects relative, UNC, device, network-drive, and reparse-point paths.
    // - Pins SHA-256 of every native file in the release package (cross-checked against
    //   transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz SHA-256
    //   d30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f).
    // - Rejects unexpected *.dll files in the runtime folder (prevents DLL planting / ggml pickup).
    // - Refuses a runtime folder (or pinned file) that another non-admin principal can write: the
    //   DLLs import MSVCP140/VCRUNTIME140 (and vulkan-1) from the search path, which puts the runtime
    //   folder before System32, and ggml enumerates ggml-cpu-*.dll there, so a planted DLL dropped
    //   after the snapshot checks would load.
    internal static partial class RuntimeSecurity
    {
        internal const string VerificationFailedMessage = "Local engine runtime failed verification";
        internal const string PinnedReleaseTarballSha256 = "d30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f";

        // Core DLLs are listed in dependency order: ggml-base -> ggml -> transcribe.
        internal static readonly PinnedRuntimeFile[] PinnedFiles = new[]
        {
            new PinnedRuntimeFile("contract.json", 125L, "659cb55b27f41e0a29821c6bc389139da5c2a9c7fa15a8211b59383cfb93b985", false, false),
            new PinnedRuntimeFile("ggml-base.dll", 712192L, "1b654f23ed4e0a931966564eae842cbc592baa99ff186abf3c1f79faa472ba9c", true, false),
            new PinnedRuntimeFile("ggml.dll", 61440L, "c2e0953c4ec01f71a0dfb991382d8c2d240a63ade24ec390d36dfb3319fe495a", true, false),
            new PinnedRuntimeFile("transcribe.dll", 2636288L, "5b6e946a852b995b1e2454c105bc418a5af30628e203d83e57ab4e6a55b852e7", true, false),
            new PinnedRuntimeFile("ggml-vulkan.dll", 43355648L, "fa8b8b13655cca70476c1792ad749aee3e2a60d2b376dea1c9979b2beeeefca2", false, true),
            new PinnedRuntimeFile("ggml-cpu-alderlake.dll", 1114624L, "7f403f19221aec401ac729d56b92a2e81ed349dc5cd85e155dd07b1fe5f7f269", false, true),
            new PinnedRuntimeFile("ggml-cpu-cannonlake.dll", 1232896L, "9213efa90456d00d7b638a19809ced43f1a0b3e2de76170a7483336e925e18d5", false, true),
            new PinnedRuntimeFile("ggml-cpu-cascadelake.dll", 1235456L, "fe92aafc4d3070afcb7e3880fafa746e8e2bbd309daddf27ae35e379b3feefc1", false, true),
            new PinnedRuntimeFile("ggml-cpu-haswell.dll", 1116160L, "45b56ae5547a86bb27ac4298fae6cb1a9444be6975fe99198192636b0ecd201e", false, true),
            new PinnedRuntimeFile("ggml-cpu-icelake.dll", 1235456L, "1c085e030e136b525521b595f98219a2704f9e93526b67de673016e2d40ae3ba", false, true),
            new PinnedRuntimeFile("ggml-cpu-sandybridge.dll", 1094144L, "5e9f9f9245db70a63aaf5fdfa7459ea66d46f7bb23083b871484e2fcdbe15858", false, true),
            new PinnedRuntimeFile("ggml-cpu-skylakex.dll", 1232896L, "f3742dd33d3546df7d54bf19202190dbf38d8269646bc0e840d7b655f5781cf8", false, true),
            new PinnedRuntimeFile("ggml-cpu-sse42.dll", 861184L, "db4ff45b3fd9fa8b8f371760cdb98aed53a3141c77e7b53b1938239979061a81", false, true),
            new PinnedRuntimeFile("ggml-cpu-x64.dll", 862208L, "c636957d6b10291e8af897e33328534d5ae39fef4abbf5629da22143aa8de3eb", false, true),
        };

        private static readonly HashSet<string> AllowedDllNames = BuildAllowedDllSet();

        private const uint GenericAll = 0x10000000u;
        private const uint GenericWrite = 0x40000000u;
        private const FileSystemRights WritableRights =
            FileSystemRights.WriteData
            | FileSystemRights.AppendData
            | FileSystemRights.WriteExtendedAttributes
            | FileSystemRights.WriteAttributes
            | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.Delete
            | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership;

        private static HashSet<string> BuildAllowedDllSet()
        {
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < PinnedFiles.Length; i++)
                if (PinnedFiles[i].Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) set.Add(PinnedFiles[i].Name);
            return set;
        }

        private static bool IsAsciiLetter(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }

        // Validates that path is an existing local, non-UNC, non-device, non-network-drive path
        // with no filesystem reparse points on any component.
        internal static bool TryValidateLocalDirectory(string path, out string fullPath, out string reason)
        {
            fullPath = null;
            reason = null;
            if (!TryNormalizeLocalPath(path, out fullPath, out reason)) return false;
            if (!Directory.Exists(fullPath))
            {
                reason = "Runtime directory does not exist.";
                return false;
            }
            if (HasReparsePoint(fullPath))
            {
                reason = "Runtime path uses a filesystem reparse point.";
                return false;
            }
            return true;
        }

        internal static bool TryNormalizeLocalPath(string path, out string fullPath, out string reason)
        {
            fullPath = null;
            reason = null;
            if (String.IsNullOrWhiteSpace(path))
            {
                reason = "Runtime directory path is empty.";
                return false;
            }
            string trimmed = path.Trim();
            if (trimmed.IndexOf('\0') >= 0 || trimmed.IndexOf('\r') >= 0 || trimmed.IndexOf('\n') >= 0)
            {
                reason = "Runtime directory path contains invalid characters.";
                return false;
            }
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                reason = "UNC and device paths are not allowed for the runtime directory.";
                return false;
            }
            if (trimmed.Length < 3 || !IsAsciiLetter(trimmed[0]) || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/'))
            {
                reason = "The runtime directory must be an absolute local drive path.";
                return false;
            }
            string full;
            try { full = Path.GetFullPath(trimmed); }
            catch (ArgumentException) { reason = "Invalid runtime directory path."; return false; }
            catch (NotSupportedException) { reason = "Invalid runtime directory path."; return false; }
            catch (PathTooLongException) { reason = "Runtime directory path is too long."; return false; }

            if (full.Length < 3 || !IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' || full.StartsWith(@"\\", StringComparison.Ordinal))
            {
                reason = "The runtime directory must be an absolute local drive path.";
                return false;
            }
            string root = Path.GetPathRoot(full);
            string normalized = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalized.Length < root.Length) normalized = root;

            try
            {
                DriveType driveType = new DriveInfo(root).DriveType;
                if (driveType == DriveType.Network || driveType == DriveType.Unknown || driveType == DriveType.NoRootDirectory)
                {
                    reason = "Network and unrecognised drives are not allowed for the runtime directory.";
                    return false;
                }
            }
            catch (IOException) { reason = "Could not inspect the runtime drive."; return false; }
            catch (ArgumentException) { reason = "Could not inspect the runtime drive."; return false; }
            catch (UnauthorizedAccessException) { reason = "Could not inspect the runtime drive."; return false; }

            fullPath = normalized;
            return true;
        }

        // Walks every ancestor from the drive root down to path and returns true if any component
        // is a reparse point or cannot be inspected.
        internal static bool HasReparsePoint(string path)
        {
            if (String.IsNullOrEmpty(path)) return true;
            string parent = Path.GetDirectoryName(path);
            if (parent != null && HasReparsePoint(parent)) return true;
            return IsReparsePoint(path);
        }

        internal static bool IsReparsePoint(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
            catch (ArgumentException) { return true; }
        }

        // Checks that no unexpected *.dll exists in the verified runtime directory.
        internal static string CheckNoUnexpectedDlls(string directory)
        {
            try
            {
                string[] files = Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileName(files[i]);
                    if (!AllowedDllNames.Contains(name))
                        return VerificationFailedMessage + ": unexpected library " + name + ".";
                }
                return null;
            }
            catch (IOException) { return VerificationFailedMessage + ": could not enumerate runtime directory."; }
            catch (UnauthorizedAccessException) { return VerificationFailedMessage + ": could not enumerate runtime directory."; }
            catch (ArgumentException) { return VerificationFailedMessage + ": invalid runtime directory."; }
        }

        // Fast metadata check for UI-thread readiness (no hashing): path valid, no reparse points,
        // all pinned files exist with expected byte sizes, and no unexpected *.dlls.
        internal static string QuickCheckLayout(string runtimeDirectory)
        {
            string directory, reason;
            if (!TryValidateLocalDirectory(runtimeDirectory, out directory, out reason))
                return VerificationFailedMessage + ": " + reason;
            string extra = CheckNoUnexpectedDlls(directory);
            if (extra != null) return extra;
            for (int i = 0; i < PinnedFiles.Length; i++)
            {
                PinnedRuntimeFile pin = PinnedFiles[i];
                string filePath = Path.Combine(directory, pin.Name);
                if (!File.Exists(filePath)) return VerificationFailedMessage + ": missing " + pin.Name + ".";
                if (IsReparsePoint(filePath)) return VerificationFailedMessage + ": " + pin.Name + " is a reparse point.";
                try
                {
                    if (new FileInfo(filePath).Length != pin.SizeBytes)
                        return VerificationFailedMessage + ": unexpected size for " + pin.Name + ".";
                }
                catch (IOException) { return VerificationFailedMessage + ": could not read " + pin.Name + "."; }
                catch (UnauthorizedAccessException) { return VerificationFailedMessage + ": could not read " + pin.Name + "."; }
            }
            return null;
        }

        // Returns a lightweight change stamp for cache invalidation when files in the folder change.
        internal static string DirectoryStamp(string runtimeDirectory)
        {
            try
            {
                if (String.IsNullOrEmpty(runtimeDirectory) || !Directory.Exists(runtimeDirectory)) return "";
                StringBuilder sb = new StringBuilder();
                sb.Append(Directory.GetLastWriteTimeUtc(runtimeDirectory).Ticks);
                string[] files = Directory.GetFiles(runtimeDirectory, "*", SearchOption.TopDirectoryOnly);
                Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < files.Length; i++)
                {
                    FileInfo info = new FileInfo(files[i]);
                    sb.Append('|').Append(info.Name).Append(':').Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks);
                }
                return sb.ToString();
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            catch (ArgumentException) { return ""; }
        }

        // Opens every pinned file with FileShare.Read (no write/delete sharing), checks handle
        // attributes and reparse points, computes SHA-256 on the open stream, and returns open
        // locks on all DLLs so they cannot be modified or swapped before LoadLibraryEx / backend init.
        internal static string VerifyAndLock(string runtimeDirectory, out VerifiedRuntimeLock verified)
        {
            verified = null;
            string directory, reason;
            if (!TryValidateLocalDirectory(runtimeDirectory, out directory, out reason))
                return VerificationFailedMessage + ": " + reason;

            string extra = CheckNoUnexpectedDlls(directory);
            if (extra != null) return extra;

            List<FileStream> coreStreams = new List<FileStream>();
            List<FileStream> backendStreams = new List<FileStream>();
            string contractJson = null;

            try
            {
                using (SHA256 sha = SHA256.Create())
                {
                    for (int i = 0; i < PinnedFiles.Length; i++)
                    {
                        PinnedRuntimeFile pin = PinnedFiles[i];
                        string filePath = Path.Combine(directory, pin.Name);
                        if (!File.Exists(filePath))
                            return VerificationFailedMessage + ": missing " + pin.Name + ".";
                        if (IsReparsePoint(filePath))
                            return VerificationFailedMessage + ": " + pin.Name + " is a reparse point.";

                        FileStream stream = null;
                        bool keepOpen = false;
                        try
                        {
                            // Open with FileShare.Read only: prevents write, truncate, rename, or delete
                            // while held open across hash verification and LoadLibraryEx.
                            stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);

                            BY_HANDLE_FILE_INFORMATION info;
                            if (!GetFileInformationByHandle(stream.SafeFileHandle, out info))
                                return VerificationFailedMessage + ": could not inspect " + pin.Name + ".";
                            FileAttributes handleAttrs = (FileAttributes)info.FileAttributes;
                            if ((handleAttrs & FileAttributes.ReparsePoint) != 0 || (handleAttrs & FileAttributes.Directory) != 0)
                                return VerificationFailedMessage + ": " + pin.Name + " is not a regular file.";
                            // Re-check ancestor path while the handle pins the directory entries in kernel.
                            if (HasReparsePoint(filePath))
                                return VerificationFailedMessage + ": " + pin.Name + " path uses a reparse point.";

                            long handleSize = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
                            if (handleSize != pin.SizeBytes)
                                return VerificationFailedMessage + ": size mismatch for " + pin.Name + ".";

                            byte[] hashBytes;
                            if (!pin.IsCoreDll && !pin.IsBackendDll)
                            {
                                // contract.json (small UTF-8 file): read once, hash the exact bytes, decode text.
                                byte[] bytes = ReadExact(stream, (int)pin.SizeBytes);
                                if (bytes == null) return VerificationFailedMessage + ": truncated read for " + pin.Name + ".";
                                hashBytes = sha.ComputeHash(bytes);
                                contractJson = Encoding.UTF8.GetString(bytes);
                            }
                            else
                            {
                                hashBytes = sha.ComputeHash(stream);
                            }

                            string actual = ToLowerHex(hashBytes);
                            if (!FixedTimeEqualsAscii(actual, pin.Sha256))
                                return VerificationFailedMessage + ": hash mismatch for " + pin.Name + ".";

                            if (pin.IsCoreDll) { coreStreams.Add(stream); keepOpen = true; }
                            else if (pin.IsBackendDll) { backendStreams.Add(stream); keepOpen = true; }
                        }
                        finally
                        {
                            if (!keepOpen && stream != null) stream.Dispose();
                        }
                    }
                }

                // Re-verify no unexpected DLL was dropped in while we hashed the manifest.
                extra = CheckNoUnexpectedDlls(directory);
                if (extra != null) return extra;

                verified = new VerifiedRuntimeLock(directory, contractJson ?? "", coreStreams, backendStreams);
                coreStreams = null;
                backendStreams = null;
                return null;
            }
            catch (IOException)
            {
                return VerificationFailedMessage + ": I/O error while reading runtime files.";
            }
            catch (UnauthorizedAccessException)
            {
                return VerificationFailedMessage + ": access denied while reading runtime files.";
            }
            finally
            {
                DisposeStreams(coreStreams);
                DisposeStreams(backendStreams);
            }
        }

        internal const string PrivateRuntimeAdvice =
            " In Settings > Advanced, use \"Download the best for this PC\" to install a private copy of the runtime,"
            + " or remove write access for other users from this folder.";

        // NT SERVICE\TrustedInstaller (owns Windows system files).
        private static readonly SecurityIdentifier TrustedInstallerSid =
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

        // Fail-closed DACL check, run after the hashes verify and before any DLL loads: returns a
        // refusal message when the runtime folder or any pinned file is owned by, or grants
        // write/append/delete/change-permissions/take-ownership rights to, any principal other than
        // the current user, SYSTEM, Administrators or TrustedInstaller, or when the ACL cannot be
        // read. Returns null when only trusted principals can change the folder. Never throws.
        internal static string CheckDirectoryAcl(string runtimeDirectory)
        {
            string notChecked = VerificationFailedMessage + ": the runtime folder (" + runtimeDirectory
                + ") could not be checked for write access by other users." + PrivateRuntimeAdvice;
            try
            {
                if (String.IsNullOrEmpty(runtimeDirectory) || !Directory.Exists(runtimeDirectory)) return notChecked;
                SecurityIdentifier currentUser = null;
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    if (identity != null) currentUser = identity.User;
                }
                if (currentUser == null) return notChecked;

                HashSet<string> principals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<string> ordered = new List<string>();
                const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner;
                bool folderWritable = CollectUntrustedWritablePrincipals(Directory.GetAccessControl(runtimeDirectory, sections), currentUser, principals, ordered);
                bool fileWritable = false;
                for (int i = 0; i < PinnedFiles.Length; i++)
                {
                    string filePath = Path.Combine(runtimeDirectory, PinnedFiles[i].Name);
                    if (!File.Exists(filePath)) continue;
                    if (CollectUntrustedWritablePrincipals(File.GetAccessControl(filePath, sections), currentUser, principals, ordered))
                        fileWritable = true;
                }
                if (!folderWritable && !fileWritable) return null;
                string scope = folderWritable && fileWritable ? "runtime folder and its DLLs"
                    : folderWritable ? "runtime folder" : "runtime DLLs";
                return VerificationFailedMessage + ": the " + scope + " (" + runtimeDirectory + ") can be changed by other users ("
                    + String.Join(", ", ordered.ToArray()) + "), so Murmur will not load it." + PrivateRuntimeAdvice;
            }
            catch (SystemException) { }   // access denied, I/O, unsupported file system...
            return notChecked;
        }

        private static bool IsTrustedPrincipal(SecurityIdentifier sid, SecurityIdentifier currentUser)
        {
            return sid != null && (sid.Equals(currentUser) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Equals(TrustedInstallerSid));
        }

        private static bool CollectUntrustedWritablePrincipals(
            FileSystemSecurity security,
            SecurityIdentifier currentUser,
            HashSet<string> seen,
            List<string> ordered)
        {
            if (security == null) return false;
            bool found = false;
            // The owner can always rewrite the DACL.
            SecurityIdentifier owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (!IsTrustedPrincipal(owner, currentUser))
            {
                found = true;
                string label = DescribePrincipal(owner, null) + " (owner)";
                if (seen.Add(label)) ordered.Add(label);
            }
            AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            for (int i = 0; i < rules.Count; i++)
            {
                FileSystemAccessRule rule = rules[i] as FileSystemAccessRule;
                if (rule == null || rule.AccessControlType != AccessControlType.Allow) continue;
                uint raw = (uint)rule.FileSystemRights;
                bool grantsWrite = (raw & (GenericAll | GenericWrite)) != 0 || (rule.FileSystemRights & WritableRights) != 0;
                if (!grantsWrite) continue;

                SecurityIdentifier sid = rule.IdentityReference as SecurityIdentifier;
                if (IsTrustedPrincipal(sid, currentUser)) continue;
                // Inherit-only CREATOR OWNER applies to children created later, whose owner is the creator.
                if (sid != null && sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid)
                    && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
                found = true;
                string label = DescribePrincipal(sid, rule.IdentityReference);
                if (seen.Add(label)) ordered.Add(label);
            }
            return found;
        }

        private static string DescribePrincipal(SecurityIdentifier sid, IdentityReference fallback)
        {
            if (sid != null)
            {
                try { return sid.Translate(typeof(NTAccount)).Value; }
                catch (IdentityNotMappedException) { return sid.Value; }
                catch (SystemException) { return sid.Value; }
            }
            return fallback == null ? "unknown" : fallback.Value;
        }

        private static byte[] ReadExact(Stream stream, int length)
        {
            byte[] buffer = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int n = stream.Read(buffer, offset, length - offset);
                if (n <= 0) return null;
                offset += n;
            }
            if (stream.ReadByte() != -1) return null;
            return buffer;
        }

        private static string ToLowerHex(byte[] bytes)
        {
            const string hex = "0123456789abcdef";
            char[] chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                chars[i * 2] = hex[b >> 4];
                chars[i * 2 + 1] = hex[b & 0xF];
            }
            return new string(chars);
        }

        private static bool FixedTimeEqualsAscii(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static void DisposeStreams(List<FileStream> streams)
        {
            if (streams == null) return;
            for (int i = 0; i < streams.Count; i++)
            {
                try { if (streams[i] != null) streams[i].Dispose(); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            internal uint FileAttributes;
            internal uint CreationTimeLow;
            internal uint CreationTimeHigh;
            internal uint LastAccessTimeLow;
            internal uint LastAccessTimeHigh;
            internal uint LastWriteTimeLow;
            internal uint LastWriteTimeHigh;
            internal uint VolumeSerialNumber;
            internal uint FileSizeHigh;
            internal uint FileSizeLow;
            internal uint NumberOfLinks;
            internal uint FileIndexHigh;
            internal uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);
    }
}
