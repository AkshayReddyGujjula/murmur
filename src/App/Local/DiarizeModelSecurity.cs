using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Murmur.App.Local
{
    internal static partial class RuntimeSecurity
    {
        internal static void UsePinnedDiarizationModel(string path, Action<string> load)
        {
            string fullPath, reason;
            if (!TryNormalizeLocalPath(path, out fullPath, out reason) || !DiarizationModelPin.IsFileName(Path.GetFileName(fullPath)))
                throw new AsrException(AsrError.ModelNotFound, "The pinned speaker labeling model path is invalid.");
            string directory = Path.GetDirectoryName(fullPath);
            if (!File.Exists(fullPath))
                throw new AsrException(AsrError.ModelNotFound, "Download Nemotron-3 Diarization in Settings > Meetings.");

            FileStream file = null;
            SafeFileHandle folder = null;
            try
            {
                // Open the directory itself and deny deletion while the native loader reopens the model by name.
                folder = OpenDiarizationDirectory(directory, 0x00020080, FileShare.Read | FileShare.Write,
                    IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                BY_HANDLE_FILE_INFORMATION info;
                if (folder.IsInvalid || !GetFileInformationByHandle(folder, out info)
                    || (info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 || HasReparsePoint(fullPath))
                    throw new IOException("The speaker labeling model path could not be verified.");
                const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner;
                SecurityIdentifier user;
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) user = identity.User;
                var principals = new HashSet<string>();
                var names = new List<string>();
                if (CollectUntrustedWritablePrincipals(Directory.GetAccessControl(directory, sections), user, principals, names))
                    throw new IOException("Other users can write to the speaker labeling model folder.");

                file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
                if (!GetFileInformationByHandle(file.SafeFileHandle, out info)
                    || (info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0
                    || info.NumberOfLinks != 1 || HasReparsePoint(fullPath)
                    || CollectUntrustedWritablePrincipals(file.GetAccessControl(), user, principals, names))
                    throw new IOException("The speaker labeling model file could not be verified.");
                using (SHA256 sha = SHA256.Create())
                    if (file.Length != DiarizationModelPin.SizeBytes
                        || !FixedTimeEqualsAscii(ToLowerHex(sha.ComputeHash(file)), DiarizationModelPin.Sha256))
                        throw new IOException("The speaker labeling model size or SHA-256 differs from the built-in pin.");
                load(fullPath);
            }
            catch (SystemException error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException
                    || error is NotSupportedException || error is ArgumentException)) throw;
                throw new AsrException(AsrError.LoadFailed, error.Message);
            }
            finally
            {
                if (file != null) file.Dispose();
                if (folder != null) folder.Dispose();
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle OpenDiarizationDirectory(string fileName, uint access, FileShare share,
            IntPtr security, uint disposition, uint flags, IntPtr template);
    }
}
