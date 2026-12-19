using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Murmur.App.Audio
{
    public enum TakeBackupState
    {
        Recording,
        Sealed,
        Completed,
        Failed,
        Interrupted,
        Cancelled
    }

    public sealed class TakeBackupRecord
    {
        public string Id;
        public int TakeId;
        public string BackupRoot;
        public string WavPath;
        public string MetaPath;
        public DateTime StartedUtc;
        public DateTime? EndedUtc;
        public long SampleCount;
        public long DurationMs;
        public bool Complete;
        public TakeBackupState State;
        public string Error;
        public long SizeBytes;
    }

    public sealed class TakeBackupPruneResult
    {
        public int Deleted;
        public int Failed;
    }

    // Creates and verifies the local backup root with a protected DACL restricted to the
    // current user, SYSTEM and Administrators. Reparse points are never followed.
    internal static class BackupDirectoryAcl
    {
        private const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        internal static void EnsurePrivateDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new IOException("Backup folder path is required.");
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception) { throw new IOException("Backup folder path is invalid."); }
            if (File.Exists(full)) throw new IOException("Backup folder path is a file.");
            if (Directory.Exists(full) && IsReparsePoint(full))
                throw new IOException("Backup folder must not be a reparse point.");

            WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier user = identity == null ? null : identity.User;
            if (user == null) throw new IOException("Could not determine the backup folder owner.");

            HashSet<SecurityIdentifier> principals = new HashSet<SecurityIdentifier>();
            principals.Add(user);
            principals.Add(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
            principals.Add(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));

            DirectorySecurity security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (SecurityIdentifier principal in principals)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    principal,
                    FileSystemRights.FullControl,
                    Inherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            DirectorySecurity actual = null;
            bool ownedByUser = false;
            if (!Directory.Exists(full))
            {
                security.SetOwner(user);
                Directory.CreateDirectory(full, security);
            }
            else
            {
                if (IsReparsePoint(full))
                    throw new IOException("Backup folder must not be a reparse point.");
                try
                {
                    DirectorySecurity existing = Directory.GetAccessControl(full, AccessControlSections.Access | AccessControlSections.Owner);
                    if (MatchesExpectedAcl(existing, principals)) actual = existing;
                    ownedByUser = user.Equals(existing.GetOwner(typeof(SecurityIdentifier)));
                }
                catch (Exception)
                {
                    actual = null;
                }
                if (actual == null)
                {
                    // An owner may always change the rules, but setting the same owner again needs more than
                    // the inherited rights of a data folder that was copied to another drive.
                    if (!ownedByUser) security.SetOwner(user);
                    Directory.SetAccessControl(full, security);
                }
            }
            if (IsReparsePoint(full)) throw new IOException("Backup folder must not be a reparse point.");

            if (actual == null)
            {
                actual = Directory.GetAccessControl(full, AccessControlSections.Access | AccessControlSections.Owner);
            }
            if (!actual.AreAccessRulesProtected)
                throw new IOException("The backup folder must have a private Windows ACL.");
            SecurityIdentifier owner = actual.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null || !principals.Contains(owner))
                throw new IOException("The backup folder must have a private Windows ACL.");

            HashSet<SecurityIdentifier> remaining = new HashSet<SecurityIdentifier>(principals);
            foreach (FileSystemAccessRule rule in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.IsInherited
                    || rule.AccessControlType != AccessControlType.Allow
                    || rule.FileSystemRights != FileSystemRights.FullControl
                    || rule.InheritanceFlags != Inherit
                    || rule.PropagationFlags != PropagationFlags.None
                    || !remaining.Remove((SecurityIdentifier)rule.IdentityReference))
                {
                    throw new IOException("The backup folder has unexpected access rules.");
                }
            }
            if (remaining.Count != 0)
                throw new IOException("The backup folder is missing required access rules.");
        }

        private static bool MatchesExpectedAcl(DirectorySecurity actual, HashSet<SecurityIdentifier> principals)
        {
            if (actual == null || !actual.AreAccessRulesProtected) return false;
            SecurityIdentifier owner = actual.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null || !principals.Contains(owner)) return false;
            HashSet<SecurityIdentifier> remaining = new HashSet<SecurityIdentifier>(principals);
            foreach (FileSystemAccessRule rule in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.IsInherited
                    || rule.AccessControlType != AccessControlType.Allow
                    || rule.FileSystemRights != FileSystemRights.FullControl
                    || rule.InheritanceFlags != Inherit
                    || rule.PropagationFlags != PropagationFlags.None
                    || !remaining.Remove((SecurityIdentifier)rule.IdentityReference))
                {
                    return false;
                }
            }
            return remaining.Count == 0;
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    // Crash-safe, bounded asynchronous backup recorder for local dictation takes. EnqueueSamples
    // copies PCM synchronously into owned pooled blocks and never performs disk I/O on the caller
    // thread. Backups are created exclusively (FileMode.CreateNew), retain a metadata sidecar
    // with no transcript text, and are permanently deleted with File.Delete (never Recycle Bin).
    public sealed class TakeBackupRecorder
    {
        public const int DefaultMaxQueuedBlocks = 2560;
        public const int DefaultMaxQueuedSamples = 16000 * 25;
        public const int BackupHeaderRefreshMs = CrashSafeWavWriter.BackupHeaderRewriteMs;
        public const int BackupDurableFlushMs = CrashSafeWavWriter.BackupDurableFlushMs;

        private struct Block
        {
            public short[] Samples;
            public int Count;
        }

        private sealed class Session
        {
            public int TakeId;
            public string Id;
            public string BackupRoot;
            public string WavPath;
            public string MetaPath;
            public DateTime StartedUtc;
            public readonly object Sync = new object();
            public readonly Queue<Block> Queue = new Queue<Block>();
            public readonly List<short[]> Pool = new List<short[]>();
            public Thread WriterThread;
            public bool EndRequested;
            public bool CancelRequested;
            public bool DeleteRequested;
            public bool Ended;
            public long QueuedSamples;
            public bool Incomplete;
            public bool Failed;
            public bool WarningRaised;
            public bool SealComplete;
            public string Error;
            public long SampleCountWritten;
            public DateTime? EndedUtc;
            public TakeBackupState FinalState;
            public CrashSafeWavWriter Writer;
        }

        private sealed class MetaFields
        {
            public string Id;
            public TakeBackupState State;
            public DateTime StartedUtc;
            public DateTime? EndedUtc;
            public long SampleCount;
            public long DurationMs;
            public bool Complete;
            public string Error;
        }

        private readonly object sync = new object();
        private readonly Dictionary<int, Session> activeByTake = new Dictionary<int, Session>();
        private readonly Dictionary<string, string> knownRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly int maxQueuedBlocks;
        private readonly long maxQueuedSamples;

        // Test-only hook invoked on the writer thread before each block write (never set in production).
        internal Action BeforeWriteHook { get; set; }

        public event Action<string> BackupWarning;

        public TakeBackupRecorder()
            : this(DefaultMaxQueuedBlocks, DefaultMaxQueuedSamples)
        {
        }

        internal TakeBackupRecorder(int maxQueuedBlocks)
            : this(maxQueuedBlocks, DefaultMaxQueuedSamples)
        {
        }

        private TakeBackupRecorder(int maxQueuedBlocks, int maxQueuedSamples)
        {
            this.maxQueuedBlocks = maxQueuedBlocks > 0 ? maxQueuedBlocks : DefaultMaxQueuedBlocks;
            this.maxQueuedSamples = maxQueuedSamples > 0 ? maxQueuedSamples : DefaultMaxQueuedSamples;
        }

        public TakeBackupRecord BeginTake(int takeId, string backupRoot)
        {
            if (takeId <= 0) throw new ArgumentOutOfRangeException("takeId");
            if (string.IsNullOrWhiteSpace(backupRoot)) throw new ArgumentException("Backup root is required.", "backupRoot");
            string root = NormalizeBackupRoot(backupRoot);
            if (root == null) throw new ArgumentException("Backup root is invalid.", "backupRoot");

            Session existing;
            lock (sync)
            {
                activeByTake.TryGetValue(takeId, out existing);
            }
            if (existing != null) CancelAndDelete(takeId);

            DateTime now = DateTime.UtcNow;
            string id = "take-" + now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

            Session session = new Session();
            session.TakeId = takeId;
            session.Id = id;
            session.BackupRoot = root;
            session.WavPath = Path.Combine(root, id + ".wav");
            session.MetaPath = Path.Combine(root, id + ".meta");
            session.StartedUtc = now;
            session.FinalState = TakeBackupState.Recording;

            Thread thread = new Thread(delegate() { WriterLoop(session); });
            thread.IsBackground = true;
            thread.Name = "TakeBackupWriter";
            try { thread.SetApartmentState(ApartmentState.MTA); }
            catch (Exception) { }
            session.WriterThread = thread;

            lock (sync)
            {
                activeByTake[takeId] = session;
                knownRoots[id] = root;
            }
            thread.Start();

            TakeBackupRecord record = new TakeBackupRecord();
            record.Id = id;
            record.TakeId = takeId;
            record.BackupRoot = root;
            record.WavPath = session.WavPath;
            record.MetaPath = session.MetaPath;
            record.StartedUtc = now;
            record.EndedUtc = null;
            record.SampleCount = 0;
            record.DurationMs = 0;
            record.Complete = true;
            record.State = TakeBackupState.Recording;
            record.Error = null;
            record.SizeBytes = 0;
            return record;
        }

        // Called on the WASAPI capture thread. Never does disk I/O or waits on the writer.
        public void EnqueueSamples(int takeId, short[] pcm16, int offset, int sampleCount)
        {
            if (pcm16 == null || sampleCount <= 0) return;
            if (offset < 0 || offset >= pcm16.Length) return;
            if (sampleCount > pcm16.Length - offset) sampleCount = pcm16.Length - offset;
            if (sampleCount <= 0) return;

            Session session;
            lock (sync)
            {
                if (!activeByTake.TryGetValue(takeId, out session)) return;
            }

            short[] block = null;
            bool overflow = false;
            bool warn = false;
            lock (session.Sync)
            {
                if (session.CancelRequested || session.EndRequested || session.Failed)
                {
                    return;
                }
                if (session.Queue.Count >= maxQueuedBlocks
                    || session.QueuedSamples + sampleCount > maxQueuedSamples)
                {
                    session.Incomplete = true;
                    if (string.IsNullOrEmpty(session.Error)) session.Error = "Backup queue overflowed.";
                    if (!session.WarningRaised)
                    {
                        session.WarningRaised = true;
                        warn = true;
                    }
                    overflow = true;
                }
                else
                {
                    block = RentBlockLocked(session, sampleCount);
                }
            }
            if (overflow)
            {
                if (warn) QueueWarning("Local dictation backup could not keep up; this take's backup is incomplete.");
                return;
            }
            if (block == null || block.Length < sampleCount)
            {
                block = new short[sampleCount];
            }
            Array.Copy(pcm16, offset, block, 0, sampleCount);

            bool drop = false;
            lock (session.Sync)
            {
                if (session.CancelRequested || session.EndRequested || session.Failed)
                {
                    drop = true;
                }
                else if (session.Queue.Count >= maxQueuedBlocks
                    || session.QueuedSamples + sampleCount > maxQueuedSamples)
                {
                    session.Incomplete = true;
                    if (string.IsNullOrEmpty(session.Error)) session.Error = "Backup queue overflowed.";
                    if (!session.WarningRaised)
                    {
                        session.WarningRaised = true;
                        warn = true;
                    }
                    drop = true;
                }
                else
                {
                    Block item = new Block();
                    item.Samples = block;
                    item.Count = sampleCount;
                    session.Queue.Enqueue(item);
                    session.QueuedSamples += sampleCount;
                    Monitor.Pulse(session.Sync);
                }
            }
            if (drop)
            {
                RecycleBlock(session, block);
                if (warn) QueueWarning("Local dictation backup could not keep up; this take's backup is incomplete.");
            }
        }

        public TakeBackupRecord EndTakeAndSeal(int takeId, int timeoutMs)
        {
            Session session;
            lock (sync)
            {
                if (!activeByTake.TryGetValue(takeId, out session)) return null;
            }
            if (timeoutMs <= 0) timeoutMs = 5000;

            bool timedOut = false;
            lock (session.Sync)
            {
                session.EndRequested = true;
                Monitor.PulseAll(session.Sync);
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!session.Ended)
                {
                    int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0) { timedOut = true; break; }
                    Monitor.Wait(session.Sync, remaining);
                }
                if (timedOut)
                {
                    session.Incomplete = true;
                    if (string.IsNullOrEmpty(session.Error)) session.Error = "Timed out waiting for the backup writer.";
                }
            }
            if (!timedOut)
            {
                lock (sync)
                {
                    Session current;
                    if (activeByTake.TryGetValue(takeId, out current) && ReferenceEquals(current, session))
                    {
                        activeByTake.Remove(takeId);
                    }
                }
            }

            TakeBackupRecord record = new TakeBackupRecord();
            lock (session.Sync)
            {
                record.Id = session.Id;
                record.TakeId = session.TakeId;
                record.BackupRoot = session.BackupRoot;
                record.WavPath = session.WavPath;
                record.MetaPath = session.MetaPath;
                record.StartedUtc = session.StartedUtc;
                record.EndedUtc = session.EndedUtc;
                record.SampleCount = session.SampleCountWritten;
                record.DurationMs = session.SampleCountWritten * 1000L / CrashSafeWavWriter.SampleRate;
                record.Complete = timedOut ? false : session.SealComplete;
                record.State = timedOut ? TakeBackupState.Failed : session.FinalState;
                record.Error = session.Error;
            }
            try
            {
                if (File.Exists(record.WavPath)) record.SizeBytes = new FileInfo(record.WavPath).Length;
            }
            catch (Exception)
            {
                record.SizeBytes = 0;
            }
            return record;
        }

        public bool CancelAndDelete(int takeId)
        {
            Session session;
            lock (sync)
            {
                if (!activeByTake.TryGetValue(takeId, out session)) return false;
                activeByTake.Remove(takeId);
            }
            lock (session.Sync)
            {
                session.CancelRequested = true;
                session.DeleteRequested = true;
                Monitor.PulseAll(session.Sync);
            }
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(3000);
            lock (session.Sync)
            {
                while (!session.Ended)
                {
                    int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0) break;
                    Monitor.Wait(session.Sync, remaining);
                }
            }
            bool ok = DeleteOwnedPair(session.BackupRoot, session.Id);
            if (!ok) WriteCancelledMetaFallback(session);
            lock (sync)
            {
                knownRoots.Remove(session.Id);
            }
            return ok;
        }

        public bool MarkOutcome(string backupId, TakeBackupState finalState, bool deleteFileNow)
        {
            if (!IsSafeBackupId(backupId)) return false;
            string root;
            lock (sync)
            {
                if (!knownRoots.TryGetValue(backupId, out root)) return false;
            }
            return MarkOutcome(backupId, root, finalState, deleteFileNow);
        }

        public bool MarkOutcome(string backupId, string backupRoot, TakeBackupState finalState, bool deleteFileNow)
        {
            if (!IsSafeBackupId(backupId)) return false;
            if (finalState == TakeBackupState.Cancelled && deleteFileNow)
            {
                int activeTakeId = 0;
                lock (sync)
                {
                    foreach (Session session in activeByTake.Values)
                    {
                        if (string.Equals(session.Id, backupId, StringComparison.OrdinalIgnoreCase))
                        {
                            activeTakeId = session.TakeId;
                            break;
                        }
                    }
                }
                if (activeTakeId != 0 && CancelAndDelete(activeTakeId))
                {
                    return true;
                }
            }
            string rootFull;
            string wavPath;
            string metaPath;
            if (!TryBuildOwnedPaths(backupRoot, backupId, out rootFull, out wavPath, out metaPath)) return false;
            if (deleteFileNow)
            {
                bool ok = DeleteOwnedPairWithPaths(wavPath, metaPath);
                if (ok)
                {
                    lock (sync) { knownRoots.Remove(backupId); }
                }
                return ok;
            }

            MetaFields meta = ReadMeta(metaPath);
            if (meta == null)
            {
                if (!File.Exists(wavPath)) return false;
                meta = new MetaFields();
                meta.Id = backupId;
                long samples = CrashSafeWavWriter.GetSampleCountFromFile(wavPath);
                meta.StartedUtc = File.GetCreationTimeUtc(wavPath);
                meta.EndedUtc = null;
                meta.SampleCount = samples;
                meta.DurationMs = samples * 1000L / CrashSafeWavWriter.SampleRate;
                meta.Complete = samples > 0;
                meta.Error = null;
            }
            meta.State = finalState;
            if (finalState == TakeBackupState.Cancelled) meta.Complete = false;
            try
            {
                WriteMetaFields(metaPath, meta);
                lock (sync) { knownRoots[backupId] = rootFull; }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public List<TakeBackupRecord> RecoverInterrupted(string backupRoot)
        {
            List<TakeBackupRecord> recovered = new List<TakeBackupRecord>();
            string root = NormalizeBackupRoot(backupRoot);
            if (root == null || !Directory.Exists(root) || IsReparsePoint(root)) return recovered;

            HashSet<string> activeIds = SnapshotActiveIds();
            string[] metaFiles;
            try { metaFiles = Directory.GetFiles(root, "*.meta"); }
            catch (Exception) { return recovered; }

            for (int i = 0; i < metaFiles.Length; i++)
            {
                string metaPath = metaFiles[i];
                if (IsReparsePoint(metaPath)) continue;
                MetaFields meta = ReadMeta(metaPath);
                if (meta == null) continue;

                string id = Path.GetFileNameWithoutExtension(metaPath);
                if (!IsSafeBackupId(id)) continue;
                if (!string.Equals(meta.Id, id, StringComparison.OrdinalIgnoreCase)) continue;

                string rootFull;
                string wavPath;
                string ownedMetaPath;
                if (meta.State == TakeBackupState.Cancelled)
                {
                    if (!TryBuildOwnedPaths(root, id, out rootFull, out wavPath, out ownedMetaPath)) continue;
                    DeleteOwnedPairWithPaths(wavPath, ownedMetaPath);
                    continue;
                }
                if (meta.State != TakeBackupState.Recording && meta.State != TakeBackupState.Sealed) continue;
                if (activeIds.Contains(id)) continue;
                if (!TryBuildOwnedPaths(root, id, out rootFull, out wavPath, out ownedMetaPath)) continue;

                if (!File.Exists(wavPath))
                {
                    try { File.Delete(ownedMetaPath); } catch (Exception) { }
                    continue;
                }
                long wavLength = 0;
                try { wavLength = new FileInfo(wavPath).Length; }
                catch (Exception) { continue; }
                if (wavLength <= CrashSafeWavWriter.HeaderBytes)
                {
                    try { File.Delete(wavPath); } catch (Exception) { }
                    try { File.Delete(ownedMetaPath); } catch (Exception) { }
                    continue;
                }

                long repairedSamples;
                string error;
                if (!CrashSafeWavWriter.RepairHeaderValidated(wavPath, root, out repairedSamples, out error))
                {
                    meta.State = TakeBackupState.Failed;
                    meta.Complete = false;
                    meta.Error = error ?? "Backup header validation failed.";
                    meta.EndedUtc = DateTime.UtcNow;
                    try { WriteMetaFields(ownedMetaPath, meta); } catch (Exception) { }
                    continue;
                }
                if (repairedSamples <= 0)
                {
                    try { File.Delete(wavPath); } catch (Exception) { }
                    try { File.Delete(ownedMetaPath); } catch (Exception) { }
                    continue;
                }

                DateTime ended = DateTime.UtcNow;
                meta.State = TakeBackupState.Interrupted;
                meta.EndedUtc = ended;
                meta.SampleCount = repairedSamples;
                meta.DurationMs = repairedSamples * 1000L / CrashSafeWavWriter.SampleRate;
                meta.Error = null;
                // Preserve the writer's completeness flag (false if audio was dropped before the crash).
                try { WriteMetaFields(ownedMetaPath, meta); } catch (Exception) { continue; }

                TakeBackupRecord record = BuildRecord(root, id, wavPath, ownedMetaPath, meta, 0);
                recovered.Add(record);
                lock (sync) { knownRoots[id] = root; }
            }

            recovered.Sort(delegate(TakeBackupRecord a, TakeBackupRecord b)
            {
                DateTime ta = a.EndedUtc.HasValue ? a.EndedUtc.Value : a.StartedUtc;
                DateTime tb = b.EndedUtc.HasValue ? b.EndedUtc.Value : b.StartedUtc;
                int cmp = tb.CompareTo(ta);
                if (cmp != 0) return cmp;
                return string.Compare(b.Id, a.Id, StringComparison.OrdinalIgnoreCase);
            });
            return recovered;
        }

        public TakeBackupPruneResult PruneExpired(string backupRoot, int retentionDays, DateTime utcNow, string activeBackupId)
        {
            TakeBackupPruneResult result = new TakeBackupPruneResult();
            bool unlimited = retentionDays <= 0;
            string root = NormalizeBackupRoot(backupRoot);
            if (root == null || !Directory.Exists(root) || IsReparsePoint(root)) return result;

            TimeSpan maxAge = unlimited ? TimeSpan.Zero : TimeSpan.FromDays(retentionDays);
            HashSet<string> activeIds = SnapshotActiveIds();
            string[] metaFiles;
            try { metaFiles = Directory.GetFiles(root, "*.meta"); }
            catch (Exception) { return result; }

            for (int i = 0; i < metaFiles.Length; i++)
            {
                string metaPath = metaFiles[i];
                if (IsReparsePoint(metaPath)) continue;
                MetaFields meta = ReadMeta(metaPath);
                if (meta == null) continue;
                string id = Path.GetFileNameWithoutExtension(metaPath);
                if (!IsSafeBackupId(id)) continue;

                string rootFull;
                string wavPath;
                string ownedMetaPath;
                if (meta.State == TakeBackupState.Cancelled)
                {
                    if (!TryBuildOwnedPaths(root, id, out rootFull, out wavPath, out ownedMetaPath)) continue;
                    if (DeleteOwnedPairWithPaths(wavPath, ownedMetaPath)) result.Deleted++;
                    else result.Failed++;
                    continue;
                }
                if (unlimited) continue;
                if (meta.State == TakeBackupState.Recording) continue;
                if (activeIds.Contains(id)) continue;
                if (!string.IsNullOrEmpty(activeBackupId)
                    && string.Equals(id, activeBackupId, StringComparison.OrdinalIgnoreCase)) continue;

                if (!TryBuildOwnedPaths(root, id, out rootFull, out wavPath, out ownedMetaPath)) continue;

                DateTime refTime = meta.EndedUtc.HasValue ? meta.EndedUtc.Value : meta.StartedUtc;
                if (refTime == DateTime.MinValue)
                {
                    try
                    {
                        string timeSource = File.Exists(wavPath) ? wavPath : ownedMetaPath;
                        refTime = File.GetLastWriteTimeUtc(timeSource);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                }
                if (utcNow - refTime < maxAge) continue;

                if (DeleteOwnedPairWithPaths(wavPath, ownedMetaPath)) result.Deleted++;
                else result.Failed++;
            }

            if (unlimited) return result;

            // Also clean up orphaned take-*.wav files that never got a metadata sidecar.
            string[] wavFiles;
            try { wavFiles = Directory.GetFiles(root, "take-*.wav"); }
            catch (Exception) { return result; }
            for (int i = 0; i < wavFiles.Length; i++)
            {
                string wavPath = wavFiles[i];
                if (IsReparsePoint(wavPath)) continue;
                string id = Path.GetFileNameWithoutExtension(wavPath);
                if (!IsSafeBackupId(id)) continue;
                if (activeIds.Contains(id)) continue;
                if (!string.IsNullOrEmpty(activeBackupId)
                    && string.Equals(id, activeBackupId, StringComparison.OrdinalIgnoreCase)) continue;
                string metaCandidate = Path.Combine(root, id + ".meta");
                if (File.Exists(metaCandidate)) continue;
                DateTime refTime;
                try { refTime = File.GetLastWriteTimeUtc(wavPath); }
                catch (Exception) { continue; }
                if (utcNow - refTime < maxAge) continue;
                string rootFull;
                string ownedWav;
                string ownedMeta;
                if (!TryBuildOwnedPaths(root, id, out rootFull, out ownedWav, out ownedMeta)) continue;
                if (DeleteOwnedPairWithPaths(ownedWav, ownedMeta)) result.Deleted++;
                else result.Failed++;
            }
            return result;
        }

        public List<TakeBackupRecord> ListBackups(string backupRoot)
        {
            List<TakeBackupRecord> results = new List<TakeBackupRecord>();
            string root = NormalizeBackupRoot(backupRoot);
            if (root == null || !Directory.Exists(root) || IsReparsePoint(root)) return results;
            string[] metaFiles;
            try { metaFiles = Directory.GetFiles(root, "*.meta"); }
            catch (Exception) { return results; }

            for (int i = 0; i < metaFiles.Length; i++)
            {
                string metaPath = metaFiles[i];
                if (IsReparsePoint(metaPath)) continue;
                MetaFields meta = ReadMeta(metaPath);
                if (meta == null) continue;
                if (meta.State != TakeBackupState.Sealed
                    && meta.State != TakeBackupState.Completed
                    && meta.State != TakeBackupState.Failed
                    && meta.State != TakeBackupState.Interrupted) continue;

                string id = Path.GetFileNameWithoutExtension(metaPath);
                if (!IsSafeBackupId(id)) continue;
                if (!string.Equals(meta.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                string rootFull;
                string wavPath;
                string ownedMetaPath;
                if (!TryBuildOwnedPaths(root, id, out rootFull, out wavPath, out ownedMetaPath)) continue;
                if (!File.Exists(wavPath)) continue;
                long size = 0;
                try { size = new FileInfo(wavPath).Length; }
                catch (Exception) { continue; }
                if (size <= CrashSafeWavWriter.HeaderBytes) continue;

                long samples = meta.SampleCount;
                if (samples <= 0) samples = (size - CrashSafeWavWriter.HeaderBytes) / CrashSafeWavWriter.BytesPerSample;
                if (samples <= 0) continue;
                TakeBackupRecord record = BuildRecord(root, id, wavPath, ownedMetaPath, meta, size);
                record.SampleCount = samples;
                record.DurationMs = meta.DurationMs > 0 ? meta.DurationMs : samples * 1000L / CrashSafeWavWriter.SampleRate;
                results.Add(record);
                lock (sync) { knownRoots[id] = root; }
            }

            results.Sort(delegate(TakeBackupRecord a, TakeBackupRecord b)
            {
                DateTime ta = a.EndedUtc.HasValue ? a.EndedUtc.Value : a.StartedUtc;
                DateTime tb = b.EndedUtc.HasValue ? b.EndedUtc.Value : b.StartedUtc;
                int cmp = tb.CompareTo(ta);
                if (cmp != 0) return cmp;
                return string.Compare(b.Id, a.Id, StringComparison.OrdinalIgnoreCase);
            });
            return results;
        }

        private void WriterLoop(Session session)
        {
            CrashSafeWavWriter writer = null;
            long writtenSamples = 0;
            bool initialized = false;
            bool canceled = false;
            try
            {
                while (true)
                {
                    Block item = default(Block);
                    bool hasItem = false;
                    bool shouldEnd = false;
                    bool shouldCancel = false;
                    bool doInit = false;
                    lock (session.Sync)
                    {
                        if (session.CancelRequested)
                        {
                            shouldCancel = true;
                        }
                        else if (!initialized)
                        {
                            initialized = true;
                            doInit = true;
                        }
                        else
                        {
                            while (!session.CancelRequested && !session.EndRequested && session.Queue.Count == 0)
                            {
                                Monitor.Wait(session.Sync);
                            }
                            if (session.CancelRequested) shouldCancel = true;
                            else if (session.Queue.Count > 0)
                            {
                                item = session.Queue.Dequeue();
                                session.QueuedSamples -= item.Count;
                                hasItem = true;
                            }
                            else if (session.EndRequested)
                            {
                                shouldEnd = true;
                            }
                        }
                    }

                    if (shouldCancel)
                    {
                        canceled = true;
                        break;
                    }
                    if (doInit)
                    {
                        bool cancelDuringInit;
                        lock (session.Sync) { cancelDuringInit = session.CancelRequested; }
                        if (cancelDuringInit)
                        {
                            canceled = true;
                            break;
                        }
                        CrashSafeWavWriter created;
                        if (TryInitializeWriter(session, out created))
                        {
                            writer = created;
                        }
                        continue;
                    }
                    if (hasItem)
                    {
                        bool failed;
                        lock (session.Sync) { failed = session.Failed; }
                        if (writer != null && !failed)
                        {
                            try
                            {
                                Action hook = BeforeWriteHook;
                                if (hook != null) hook();
                                writer.Write(item.Samples, 0, item.Count);
                                writtenSamples += item.Count;
                                lock (session.Sync) { session.SampleCountWritten = writtenSamples; }
                            }
                            catch (Exception)
                            {
                                MarkFailed(session, "Local dictation backup could not be written; this take's backup is incomplete.");
                            }
                        }
                        RecycleBlock(session, item.Samples);
                        continue;
                    }
                    if (shouldEnd) break;
                }

                if (!canceled)
                {
                    bool failed;
                    string existingError;
                    bool incomplete;
                    lock (session.Sync)
                    {
                        failed = session.Failed;
                        existingError = session.Error;
                        incomplete = session.Incomplete;
                    }

                    long finalSamples = writtenSamples;
                    string error = null;
                    bool sealOk = false;
                    if (writer != null)
                    {
                        if (!failed)
                        {
                            try
                            {
                                sealOk = writer.TrySeal(out finalSamples, out error);
                            }
                            catch (Exception ex)
                            {
                                sealOk = false;
                                error = ex.GetType().Name + ": " + ex.Message;
                            }
                        }
                        else
                        {
                            error = existingError ?? "Local dictation backup could not be written.";
                        }
                    }
                    else
                    {
                        error = existingError ?? "Local dictation backup could not be opened.";
                    }

                    bool complete = !incomplete && !failed && sealOk && string.IsNullOrEmpty(error);
                    TakeBackupState state = writer != null ? TakeBackupState.Sealed : TakeBackupState.Failed;
                    if (!complete && string.IsNullOrEmpty(error)) error = existingError ?? "Local dictation backup is incomplete.";
                    DateTime ended = DateTime.UtcNow;
                    try
                    {
                        MetaFields meta = new MetaFields();
                        meta.Id = session.Id;
                        meta.State = state;
                        meta.StartedUtc = session.StartedUtc;
                        meta.EndedUtc = ended;
                        meta.SampleCount = finalSamples;
                        meta.DurationMs = finalSamples * 1000L / CrashSafeWavWriter.SampleRate;
                        meta.Complete = complete;
                        meta.Error = complete ? null : error;
                        WriteMetaFields(session.MetaPath, meta);
                    }
                    catch (Exception)
                    {
                    }
                    lock (session.Sync)
                    {
                        session.SampleCountWritten = finalSamples;
                        session.EndedUtc = ended;
                        session.SealComplete = complete;
                        session.FinalState = state;
                        session.Error = complete ? null : error;
                    }
                }
            }
            catch (Exception)
            {
                MarkFailed(session, "Local dictation backup stopped unexpectedly.");
                lock (session.Sync)
                {
                    session.FinalState = TakeBackupState.Failed;
                    session.SealComplete = false;
                    session.EndedUtc = DateTime.UtcNow;
                }
            }
            finally
            {
                if (writer != null)
                {
                    try { writer.Dispose(); }
                    catch (Exception) { }
                }
                bool deleteRequested;
                lock (session.Sync) { deleteRequested = session.DeleteRequested; }
                if (deleteRequested)
                {
                    bool deleted = DeleteOwnedPair(session.BackupRoot, session.Id);
                    if (!deleted) WriteCancelledMetaFallback(session);
                }
                List<short[]> toClear = new List<short[]>();
                lock (session.Sync)
                {
                    session.Writer = null;
                    while (session.Queue.Count > 0)
                    {
                        Block pending = session.Queue.Dequeue();
                        if (pending.Samples != null) toClear.Add(pending.Samples);
                    }
                    session.QueuedSamples = 0;
                    if (session.Pool.Count > 0)
                    {
                        for (int i = 0; i < session.Pool.Count; i++) toClear.Add(session.Pool[i]);
                        session.Pool.Clear();
                    }
                    if (deleteRequested)
                    {
                        session.FinalState = TakeBackupState.Cancelled;
                        session.SealComplete = false;
                        if (!session.EndedUtc.HasValue) session.EndedUtc = DateTime.UtcNow;
                        if (string.IsNullOrEmpty(session.Error)) session.Error = "Cancelled.";
                    }
                    else if (canceled && !session.EndedUtc.HasValue)
                    {
                        session.FinalState = TakeBackupState.Cancelled;
                        session.SealComplete = false;
                        session.EndedUtc = DateTime.UtcNow;
                    }
                    session.Ended = true;
                    Monitor.PulseAll(session.Sync);
                }
                lock (sync)
                {
                    Session current;
                    if (activeByTake.TryGetValue(session.TakeId, out current) && ReferenceEquals(current, session))
                    {
                        activeByTake.Remove(session.TakeId);
                    }
                }
                for (int i = 0; i < toClear.Count; i++)
                {
                    short[] arr = toClear[i];
                    if (arr != null) Array.Clear(arr, 0, arr.Length);
                }
            }
        }

        private bool TryInitializeWriter(Session session, out CrashSafeWavWriter writer)
        {
            writer = null;
            CrashSafeWavWriter created = null;
            try
            {
                BackupDirectoryAcl.EnsurePrivateDirectory(session.BackupRoot);
                bool cancel;
                lock (session.Sync) { cancel = session.CancelRequested; }
                if (cancel) return false;
                created = new CrashSafeWavWriter(
                    session.WavPath,
                    BackupHeaderRefreshMs,
                    BackupDurableFlushMs,
                    true);
                MetaFields meta = new MetaFields();
                meta.Id = session.Id;
                meta.State = TakeBackupState.Recording;
                meta.StartedUtc = session.StartedUtc;
                meta.EndedUtc = null;
                meta.SampleCount = 0;
                meta.DurationMs = 0;
                meta.Complete = true;
                meta.Error = null;
                WriteMetaFields(session.MetaPath, meta);
                lock (session.Sync)
                {
                    cancel = session.CancelRequested;
                    if (cancel)
                    {
                        try { created.Dispose(); }
                        catch (Exception) { }
                        created = null;
                        return false;
                    }
                    session.Writer = created;
                }
                writer = created;
                created = null;
                return true;
            }
            catch (Exception)
            {
                if (created != null)
                {
                    try { created.Dispose(); }
                    catch (Exception) { }
                    created = null;
                }
                if (writer != null)
                {
                    try { writer.Dispose(); }
                    catch (Exception) { }
                    writer = null;
                }
                MarkFailed(session, "Local dictation backup could not be opened; this take's backup is incomplete.");
                return false;
            }
        }

        private void WriteCancelledMetaFallback(Session session)
        {
            string rootFull;
            string wavPath;
            string metaPath;
            if (!TryBuildOwnedPaths(session.BackupRoot, session.Id, out rootFull, out wavPath, out metaPath)) return;
            try
            {
                long samples;
                lock (session.Sync) { samples = session.SampleCountWritten; }
                MetaFields meta = new MetaFields();
                meta.Id = session.Id;
                meta.State = TakeBackupState.Cancelled;
                meta.StartedUtc = session.StartedUtc;
                meta.EndedUtc = DateTime.UtcNow;
                meta.SampleCount = samples;
                meta.DurationMs = samples * 1000L / CrashSafeWavWriter.SampleRate;
                meta.Complete = false;
                meta.Error = "Cancelled.";
                WriteMetaFields(metaPath, meta);
            }
            catch (Exception)
            {
            }
        }

        private void MarkFailed(Session session, string error)
        {
            bool warn = false;
            lock (session.Sync)
            {
                session.Incomplete = true;
                session.Failed = true;
                if (string.IsNullOrEmpty(session.Error)) session.Error = error;
                if (!session.WarningRaised)
                {
                    session.WarningRaised = true;
                    warn = true;
                }
            }
            if (warn) QueueWarning(error);
        }

        private short[] RentBlockLocked(Session session, int sampleCount)
        {
            for (int i = session.Pool.Count - 1; i >= 0; i--)
            {
                short[] candidate = session.Pool[i];
                if (candidate.Length >= sampleCount)
                {
                    session.Pool.RemoveAt(i);
                    return candidate;
                }
            }
            return null;
        }

        private void RecycleBlock(Session session, short[] block)
        {
            if (block == null) return;
            Array.Clear(block, 0, block.Length);
            lock (session.Sync)
            {
                if (session.Pool.Count < maxQueuedBlocks + 4)
                {
                    session.Pool.Add(block);
                }
            }
        }

        private void QueueWarning(string message)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                Action<string> handler = BackupWarning;
                if (handler == null) return;
                try { handler(message); }
                catch (Exception) { }
            });
        }

        private HashSet<string> SnapshotActiveIds()
        {
            HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (sync)
            {
                foreach (Session session in activeByTake.Values)
                {
                    ids.Add(session.Id);
                }
            }
            return ids;
        }

        private static TakeBackupRecord BuildRecord(string root, string id, string wavPath, string metaPath, MetaFields meta, long sizeBytes)
        {
            TakeBackupRecord record = new TakeBackupRecord();
            record.Id = id;
            record.TakeId = 0;
            record.BackupRoot = root;
            record.WavPath = wavPath;
            record.MetaPath = metaPath;
            record.StartedUtc = meta.StartedUtc;
            record.EndedUtc = meta.EndedUtc;
            record.SampleCount = meta.SampleCount;
            record.DurationMs = meta.DurationMs;
            record.Complete = meta.Complete;
            record.State = meta.State;
            record.Error = meta.Error;
            record.SizeBytes = sizeBytes;
            return record;
        }

        private bool DeleteOwnedPair(string backupRoot, string backupId)
        {
            string rootFull;
            string wavPath;
            string metaPath;
            if (!TryBuildOwnedPaths(backupRoot, backupId, out rootFull, out wavPath, out metaPath)) return false;
            return DeleteOwnedPairWithPaths(wavPath, metaPath);
        }

        private static bool DeleteOwnedPairWithPaths(string wavPath, string metaPath)
        {
            bool ok = true;
            TryDeleteFilePermanent(wavPath);
            if (File.Exists(wavPath))
            {
                // Keep the sidecar while the audio file still exists so recovery/pruning can retry.
                ok = false;
            }
            else
            {
                TryDeleteFilePermanent(metaPath);
                if (File.Exists(metaPath)) ok = false;
            }
            return ok;
        }

        private static void TryDeleteFilePermanent(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path))
                {
                    if (IsReparsePoint(path)) return;
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        private static string NormalizeBackupRoot(string backupRoot)
        {
            if (string.IsNullOrWhiteSpace(backupRoot)) return null;
            try
            {
                string full = Path.GetFullPath(backupRoot);
                if (File.Exists(full)) return null;
                if (Directory.Exists(full) && IsReparsePoint(full)) return null;
                return full;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsPathInsideRoot(string rootFull, string candidateFull)
        {
            string prefix = rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? rootFull
                : rootFull + Path.DirectorySeparatorChar;
            return candidateFull.Length > prefix.Length
                && candidateFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryBuildOwnedPaths(string backupRoot, string backupId, out string rootFull, out string wavPath, out string metaPath)
        {
            rootFull = null;
            wavPath = null;
            metaPath = null;
            if (!IsSafeBackupId(backupId)) return false;
            string root = NormalizeBackupRoot(backupRoot);
            if (root == null) return false;
            if (!Directory.Exists(root)) return false;
            if (IsReparsePoint(root)) return false;
            string wav;
            string meta;
            try
            {
                wav = Path.GetFullPath(Path.Combine(root, backupId + ".wav"));
                meta = Path.GetFullPath(Path.Combine(root, backupId + ".meta"));
            }
            catch (Exception)
            {
                return false;
            }
            if (!IsPathInsideRoot(root, wav) || !IsPathInsideRoot(root, meta)) return false;
            if (File.Exists(wav) && IsReparsePoint(wav)) return false;
            if (File.Exists(meta) && IsReparsePoint(meta)) return false;
            rootFull = root;
            wavPath = wav;
            metaPath = meta;
            return true;
        }

        private static bool IsSafeBackupId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 128) return false;
            if (id.IndexOf("..", StringComparison.Ordinal) >= 0) return false;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z')
                    || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9')
                    || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static void WriteMetaFields(string metaPath, MetaFields meta)
        {
            string dir = Path.GetDirectoryName(metaPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            StringBuilder sb = new StringBuilder(256);
            sb.AppendLine("{");
            sb.Append("  \"id\": ").Append(Quote(meta.Id)).AppendLine(",");
            sb.Append("  \"state\": ").Append(Quote(meta.State.ToString())).AppendLine(",");
            sb.Append("  \"startedUtc\": ").Append(Quote(meta.StartedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture))).AppendLine(",");
            sb.Append("  \"endedUtc\": ").Append(meta.EndedUtc.HasValue
                ? Quote(meta.EndedUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture))
                : "null").AppendLine(",");
            sb.Append("  \"sampleCount\": ").Append(meta.SampleCount.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append("  \"durationMs\": ").Append(meta.DurationMs.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
            sb.Append("  \"complete\": ").Append(meta.Complete ? "true" : "false").AppendLine(",");
            sb.Append("  \"error\": ").Append(meta.Error == null ? "null" : Quote(meta.Error)).AppendLine();
            sb.AppendLine("}");

            string temp = metaPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                using (StreamWriter writer = new StreamWriter(fs, Utf8NoBom, 4096))
                {
                    writer.Write(sb.ToString());
                    writer.Flush();
                    fs.Flush(true);
                }
                ReplaceWithRetry(temp, metaPath);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception) { }
            }
        }

        // Antivirus scans briefly lock files that were just written (ERROR_UNABLE_TO_REMOVE_REPLACED,
        // sharing violations, access denied), so the swap gets ten attempts over about 800 ms.
        private static void ReplaceWithRetry(string temp, string dest)
        {
            int[] delaysMs = { 20, 30, 50, 75, 100, 100, 125, 150, 150 };
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Checked every time: the destination can appear or vanish between attempts.
                    if (File.Exists(dest)) File.Replace(temp, dest, null);
                    else File.Move(temp, dest);
                    return;
                }
                catch (IOException) { if (attempt >= delaysMs.Length) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= delaysMs.Length) throw; }
                System.Threading.Thread.Sleep(delaysMs[attempt]);
            }
        }

        private static MetaFields ReadMeta(string metaPath)
        {
            if (string.IsNullOrEmpty(metaPath) || !File.Exists(metaPath)) return null;
            try
            {
                string raw;
                using (FileStream fs = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(fs, Encoding.UTF8))
                {
                    raw = reader.ReadToEnd();
                }
                if (string.IsNullOrWhiteSpace(raw)) return null;
                string token;
                string id = TryGetJsonField(raw, "id", out token) ? ParseJsonStringToken(token) : null;
                string stateToken;
                TakeBackupState state = TakeBackupState.Recording;
                if (TryGetJsonField(raw, "state", out stateToken))
                {
                    string stateText = ParseJsonStringToken(stateToken);
                    if (!TryParseState(stateText, out state)) return null;
                }
                DateTime started = DateTime.MinValue;
                if (TryGetJsonField(raw, "startedUtc", out token))
                {
                    string text = ParseJsonStringToken(token);
                    if (!string.IsNullOrEmpty(text))
                    {
                        DateTime parsed;
                        if (DateTime.TryParse(text, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsed))
                        {
                            started = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                        }
                    }
                }
                DateTime? ended = null;
                if (TryGetJsonField(raw, "endedUtc", out token))
                {
                    string text = ParseJsonStringToken(token);
                    if (!string.IsNullOrEmpty(text))
                    {
                        DateTime parsed;
                        if (DateTime.TryParse(text, CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsed))
                        {
                            ended = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                        }
                    }
                }
                long sampleCount = 0;
                if (TryGetJsonField(raw, "sampleCount", out token))
                {
                    long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out sampleCount);
                }
                long durationMs = 0;
                if (TryGetJsonField(raw, "durationMs", out token))
                {
                    long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out durationMs);
                }
                bool complete = false;
                if (TryGetJsonField(raw, "complete", out token))
                {
                    complete = string.Equals(token, "true", StringComparison.OrdinalIgnoreCase);
                }
                string error = null;
                if (TryGetJsonField(raw, "error", out token))
                {
                    error = ParseJsonStringToken(token);
                }
                MetaFields meta = new MetaFields();
                meta.Id = id;
                meta.State = state;
                meta.StartedUtc = started;
                meta.EndedUtc = ended;
                meta.SampleCount = sampleCount;
                meta.DurationMs = durationMs;
                meta.Complete = complete;
                meta.Error = error;
                return meta;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool TryParseState(string text, out TakeBackupState state)
        {
            state = TakeBackupState.Recording;
            if (string.IsNullOrEmpty(text)) return false;
            if (string.Equals(text, "Recording", StringComparison.OrdinalIgnoreCase)) { state = TakeBackupState.Recording; return true; }
            if (string.Equals(text, "Sealed", StringComparison.OrdinalIgnoreCase)) { state = TakeBackupState.Sealed; return true; }
            if (string.Equals(text, "Completed", StringComparison.OrdinalIgnoreCase)) { state = TakeBackupState.Completed; return true; }
            if (string.Equals(text, "Failed", StringComparison.OrdinalIgnoreCase)) { state = TakeBackupState.Failed; return true; }
            if (string.Equals(text, "Interrupted", StringComparison.OrdinalIgnoreCase)) { state = TakeBackupState.Interrupted; return true; }
            if (string.Equals(text, "Cancelled", StringComparison.OrdinalIgnoreCase)) { state = TakeBackupState.Cancelled; return true; }
            return false;
        }

        private static string Quote(string value)
        {
            if (value == null) return "null";
            StringBuilder sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static bool TryGetJsonField(string json, string key, out string token)
        {
            token = null;
            if (string.IsNullOrEmpty(json)) return false;
            int i = 0;
            while (i < json.Length)
            {
                int q = json.IndexOf('"', i);
                if (q < 0) return false;
                StringBuilder nameBuf = new StringBuilder();
                int pos = q + 1;
                bool closed = false;
                while (pos < json.Length)
                {
                    char ch = json[pos++];
                    if (ch == '\\')
                    {
                        if (pos >= json.Length) return false;
                        char esc = json[pos++];
                        switch (esc)
                        {
                            case '"': nameBuf.Append('"'); break;
                            case '\\': nameBuf.Append('\\'); break;
                            case '/': nameBuf.Append('/'); break;
                            case 'b': nameBuf.Append('\b'); break;
                            case 'f': nameBuf.Append('\f'); break;
                            case 'n': nameBuf.Append('\n'); break;
                            case 'r': nameBuf.Append('\r'); break;
                            case 't': nameBuf.Append('\t'); break;
                            case 'u':
                                if (pos + 4 > json.Length) return false;
                                int code = 0;
                                for (int h = 0; h < 4; h++)
                                {
                                    char hc = json[pos + h];
                                    int d;
                                    if (hc >= '0' && hc <= '9') d = hc - '0';
                                    else if (hc >= 'a' && hc <= 'f') d = 10 + hc - 'a';
                                    else if (hc >= 'A' && hc <= 'F') d = 10 + hc - 'A';
                                    else return false;
                                    code = (code << 4) | d;
                                }
                                pos += 4;
                                nameBuf.Append((char)code);
                                break;
                            default: return false;
                        }
                    }
                    else if (ch == '"')
                    {
                        closed = true;
                        break;
                    }
                    else
                    {
                        nameBuf.Append(ch);
                    }
                }
                if (!closed) return false;
                while (pos < json.Length && char.IsWhiteSpace(json[pos])) pos++;
                if (pos >= json.Length || json[pos] != ':')
                {
                    i = pos;
                    continue;
                }
                pos++;
                while (pos < json.Length && char.IsWhiteSpace(json[pos])) pos++;
                int valueStart = pos;
                if (pos < json.Length && json[pos] == '"')
                {
                    pos++;
                    while (pos < json.Length)
                    {
                        char ch = json[pos++];
                        if (ch == '\\')
                        {
                            if (pos >= json.Length) break;
                            pos++;
                        }
                        else if (ch == '"')
                        {
                            break;
                        }
                    }
                    token = json.Substring(valueStart, pos - valueStart);
                    if (string.Equals(nameBuf.ToString(), key, StringComparison.Ordinal)) return true;
                    i = pos;
                    continue;
                }
                while (pos < json.Length
                    && json[pos] != ','
                    && json[pos] != '}'
                    && json[pos] != '\r'
                    && json[pos] != '\n'
                    && !char.IsWhiteSpace(json[pos]))
                {
                    pos++;
                }
                token = json.Substring(valueStart, pos - valueStart).Trim();
                if (string.Equals(nameBuf.ToString(), key, StringComparison.Ordinal)) return true;
                i = pos;
            }
            return false;
        }

        private static string ParseJsonStringToken(string token)
        {
            if (token == null) return null;
            if (token.Length < 2 || token[0] != '"' || token[token.Length - 1] != '"')
            {
                if (string.Equals(token, "null", StringComparison.OrdinalIgnoreCase)) return null;
                return null;
            }
            StringBuilder sb = new StringBuilder(token.Length - 2);
            for (int i = 1; i < token.Length - 1; i++)
            {
                char c = token[i];
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                i++;
                if (i >= token.Length - 1) break;
                char esc = token[i];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 < token.Length - 1)
                        {
                            int code = 0;
                            bool ok = true;
                            for (int h = 0; h < 4; h++)
                            {
                                char hc = token[i + 1 + h];
                                int d;
                                if (hc >= '0' && hc <= '9') d = hc - '0';
                                else if (hc >= 'a' && hc <= 'f') d = 10 + hc - 'a';
                                else if (hc >= 'A' && hc <= 'F') d = 10 + hc - 'A';
                                else { ok = false; break; }
                                code = (code << 4) | d;
                            }
                            if (ok)
                            {
                                sb.Append((char)code);
                                i += 4;
                            }
                        }
                        break;
                    default: sb.Append(esc); break;
                }
            }
            return sb.ToString();
        }
    }
}
