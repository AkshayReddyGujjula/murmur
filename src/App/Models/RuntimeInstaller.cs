using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace Murmur.App.Models
{
    internal static class RuntimeInstaller
    {
        internal static string Install(string destination, ModelEntry entry, int catalogVersion,
            string pinnedArchiveHash, Action<string> verify, Action<ModelDownloadProgress> progress,
            CancellationToken cancellation)
        {
            if (entry.Id != EmbeddedModelCatalog.RuntimeId || entry.Kind != "runtime" || entry.Files.Length != 1
                || !String.Equals(entry.Files[0].Sha256, pinnedArchiveHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The catalogue does not contain the pinned speech runtime.");

            string root = Path.GetDirectoryName(destination);
            string platform = Path.Combine(destination, EmbeddedModelCatalog.RuntimePlatform);
            ModelPaths.CheckPath(root);
            Directory.CreateDirectory(Path.GetDirectoryName(root));
            CreatePrivateDirectory(root);
            ModelPaths.CheckPath(destination);
            if (Directory.Exists(destination))
            {
                try
                {
                    VerifyExisting(destination, platform, verify);
                    return platform;
                }
                catch (Exception) { } // damaged (a library removed by antivirus, say): install again below
            }

            var cache = new ModelStore(root);
            var downloader = new ModelDownloader(cache);
            downloader.Progress += progress;
            downloader.CheckSpace(entry, RuntimeArchive.MaxExtractedBytes);
            InstalledModel archive = downloader.Download(entry, catalogVersion, cancellation);

            using (cache.LockForWrite())
            {
                if (Directory.Exists(destination))
                {
                    try
                    {
                        VerifyExisting(destination, platform, verify);
                        return platform;
                    }
                    catch (Exception)
                    {
                        // Keep the damaged folder under another name. When it can't be moved (files in
                        // use), the verification error is the one worth showing.
                        bool moved = false;
                        try
                        {
                            Directory.Move(destination, destination + ".broken-" + Guid.NewGuid().ToString("N"));
                            moved = true;
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        if (!moved) throw;
                    }
                }
                ModelPaths.RequireFreeSpace(root, RuntimeArchive.MaxExtractedBytes);
                string stage = Path.Combine(root, ".stage-" + Guid.NewGuid().ToString("N"));
                string stagingPlatform = Path.Combine(stage, EmbeddedModelCatalog.RuntimePlatform);
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    CreatePrivateDirectory(stage);
                    CreatePrivateDirectory(stagingPlatform);
                    string path = Path.Combine(archive.DirectoryPath, entry.Files[0].FileName);
                    ModelPaths.CheckPath(path);
                    using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        ModelPaths.RequireSingleLink(input.SafeFileHandle);
                        if (input.Length != entry.Files[0].SizeBytes
                            || !String.Equals(ModelStore.ComputeHash(input, cancellation), pinnedArchiveHash, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The speech runtime archive failed SHA-256 verification.");
                        input.Position = 0;
                        RuntimeArchive.Extract(input, stage, cancellation);
                    }
                    foreach (string dll in Directory.EnumerateFiles(stage, "*.dll", SearchOption.AllDirectories))
                        if (!String.Equals(Path.GetDirectoryName(dll), stagingPlatform, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The speech runtime archive contains a library outside the platform folder.");
                    verify(stagingPlatform);
                    cancellation.ThrowIfCancellationRequested();
                    Directory.Move(stage, destination);
                    RemoveCache(archive.DirectoryPath, path);
                    return platform;
                }
                finally
                {
                    if (Directory.Exists(stage))
                    {
                        ModelPaths.CheckLeaf(stage);
                        Directory.Delete(stage, true);
                    }
                }
            }
        }

        private static void VerifyExisting(string destination, string platform, Action<string> verify)
        {
            ModelPaths.CheckPath(platform);
            if (!Directory.Exists(platform))
                throw new IOException("The runtime install path is already occupied: " + destination);
            verify(platform);
        }

        private static void RemoveCache(string directory, string path)
        {
            try
            {
                ModelPaths.CheckPath(path);
                ModelStore.RemoveMarker(directory);
                File.Delete(path);
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void CreatePrivateDirectory(string path, string description = "runtime folder")
        {
            ModelPaths.CheckPath(path);
            SecurityIdentifier user;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) user = identity.User;
            var principals = new HashSet<SecurityIdentifier>
            {
                user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            };
            if (user == null) throw new IOException("Could not determine the " + description + " owner.");
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            foreach (SecurityIdentifier principal in principals)
                security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    inherit, PropagationFlags.None, AccessControlType.Allow));

            Directory.CreateDirectory(path, security);
            ModelPaths.CheckPath(path);
            DirectorySecurity actual = Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner);
            if (!actual.AreAccessRulesProtected || !principals.Contains((SecurityIdentifier)actual.GetOwner(typeof(SecurityIdentifier))))
                throw new IOException("The " + description + " must have a private Windows ACL: " + path);
            foreach (FileSystemAccessRule rule in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl
                    || rule.InheritanceFlags != inherit || rule.PropagationFlags != PropagationFlags.None
                    || !principals.Remove((SecurityIdentifier)rule.IdentityReference))
                    throw new IOException("The " + description + " has unexpected access rules: " + path);
            }
            if (principals.Count != 0) throw new IOException("The " + description + " is missing required access rules: " + path);
        }
    }
}
