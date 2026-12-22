using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Murmur.App.Meetings
{
    internal static class DiarizationRewrite
    {
        private const string StageName = ".speaker-labels";
        private const string PendingName = "pending";
        private static readonly string[] Outputs =
        {
            MeetingPaths.MarkdownName, MeetingPaths.SrtName, MeetingPaths.VttName, MeetingPaths.TranscriptJsonlName
        };

        internal static string Apply(string folder, MeetingManifest manifest, bool echoDedup, bool preserveExistingEchoPolicy,
            Func<string, IEnumerable<SpeakerTurn>> diarize, Action<string> log = null)
        {
            if (MeetingPaths.IsReparsePoint(folder)) throw new IOException("The meeting folder is a link.");
            using (Acquire(folder))
            {
                string stage = Path.Combine(folder, StageName);
                Recover(folder, stage);
                List<TranscriptSegment> raw = MeetingTranscriptStore.ReadSegments(CheckedPath(folder, MeetingPaths.TranscriptJsonlName), true, log);
                if (raw.Any(segment => DiarizationAssignment.SpeakerLabel(segment) != null)) return "Speaker labels are already saved.";
                if (!raw.Any(DiarizationAssignment.IsThem)) return "This meeting has no transcribed system audio.";

                var assignment = new DiarizationAssignment(diarize(CheckedPath(folder, MeetingPaths.SystemWavName)));
                List<TranscriptSegment> labeled = assignment.Apply(raw);
                if (!labeled.Any(segment => DiarizationAssignment.SpeakerLabel(segment) != null))
                    return "No speakers with enough transcribed speech were found.";

                List<TranscriptSegment> exported = MeetingExporter.PrepareSegments(raw, false);
                if (echoDedup || preserveExistingEchoPolicy)
                {
                    string srt = CheckedPath(folder, MeetingPaths.SrtName);
                    if (preserveExistingEchoPolicy && File.Exists(srt))
                    {
                        string original = File.ReadAllText(srt);
                        if (original == MeetingExporter.RenderSrt(MeetingExporter.WithNotTranscribed(manifest, exported))) echoDedup = false;
                        else if (original == MeetingExporter.RenderSrt(MeetingExporter.WithNotTranscribed(manifest, EchoDeduplicator.Filter(exported, true)))) echoDedup = true;
                    }
                    if (echoDedup) exported = EchoDeduplicator.Filter(exported, true);
                }
                exported = MeetingExporter.WithNotTranscribed(manifest, MeetingExporter.PrepareSegments(assignment.Apply(exported), false));
                var jsonl = new StringBuilder();
                foreach (TranscriptSegment segment in labeled) jsonl.Append(MeetingTranscriptStore.FormatLine(segment)).Append('\n');
                Publish(folder, stage, new[]
                {
                    MeetingExporter.RenderMarkdown(manifest, exported), MeetingExporter.RenderSrt(exported),
                    MeetingExporter.RenderVtt(exported), jsonl.ToString()
                });
                return "Speaker labels saved.";
            }
        }

        internal static void RecoverPending(string meetingsDirectory, Action<string> log)
        {
            if (!Directory.Exists(meetingsDirectory)) return;
            foreach (string folder in Directory.GetDirectories(meetingsDirectory))
            {
                string stage = Path.Combine(folder, StageName);
                if (!Directory.Exists(stage) || MeetingPaths.IsReparsePoint(folder)) continue;
                try
                {
                    using (Acquire(folder)) Recover(folder, stage);
                }
                catch (Exception error) { if (log != null) log("Speaker labeling recovery deferred: " + error.GetType().Name); }
            }
        }

        private sealed class MeetingLabelLock : IDisposable
        {
            private readonly Mutex mutex;
            internal MeetingLabelLock(Mutex mutex) { this.mutex = mutex; }
            public void Dispose()
            {
                try { mutex.ReleaseMutex(); }
                finally { mutex.Dispose(); }
            }
        }

        internal static IDisposable Acquire(string folder)
        {
            string key;
            using (SHA256 sha = SHA256.Create())
                key = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(folder).ToUpperInvariant())));
            var mutex = new Mutex(false, "Local\\Murmur-SpeakerLabels-" + key.Replace('/', '_'));
            try
            {
                try { if (mutex.WaitOne(0)) return new MeetingLabelLock(mutex); }
                catch (AbandonedMutexException) { return new MeetingLabelLock(mutex); }
                throw new IOException("This meeting is already being labeled.");
            }
            catch { mutex.Dispose(); throw; }
        }

        private static string CheckedPath(string folder, string name)
        {
            string path = Path.Combine(folder, name);
            if (MeetingPaths.IsReparsePoint(path)) throw new IOException("A speaker labeling file is a link.");
            return path;
        }

        private static void Publish(string folder, string stage, string[] contents)
        {
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("The meeting folder no longer exists.");
            Directory.CreateDirectory(stage);
            try
            {
                for (int i = 0; i < Outputs.Length; i++)
                {
                    string destination = CheckedPath(folder, Outputs[i]);
                    if (File.Exists(destination)) CopyFlushed(destination, Path.Combine(stage, Outputs[i] + ".old"));
                    WriteFlushed(Path.Combine(stage, Outputs[i] + ".new"), contents[i]);
                }
                WriteFlushed(Path.Combine(stage, PendingName), "rollback");
                foreach (string output in Outputs) ReplaceOrMove(Path.Combine(stage, output + ".new"), CheckedPath(folder, output));
                File.Delete(Path.Combine(stage, PendingName));
            }
            catch
            {
                Recover(folder, stage);
                throw;
            }
            // The commit has happened. A leftover staging directory can be cleaned at startup.
            try { Cleanup(stage); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void Recover(string folder, string stage)
        {
            if (!Directory.Exists(stage)) return;
            if (MeetingPaths.IsReparsePoint(stage)) throw new IOException("The speaker labeling staging folder is a link.");
            string pending = CheckedPath(stage, PendingName);
            if (File.Exists(pending))
            {
                foreach (string output in Outputs)
                {
                    string original = CheckedPath(stage, output + ".old");
                    string destination = CheckedPath(folder, output);
                    if (!File.Exists(original)) File.Delete(destination);
                    else if (!FilesEqual(original, destination))
                    {
                        string restore = CheckedPath(stage, output + ".restore");
                        File.Delete(restore);
                        CopyFlushed(original, restore);
                        ReplaceOrMove(restore, destination);
                    }
                }
                File.Delete(pending);
            }
            Cleanup(stage);
        }

        private static void Cleanup(string stage)
        {
            foreach (string output in Outputs)
            {
                File.Delete(CheckedPath(stage, output + ".old"));
                File.Delete(CheckedPath(stage, output + ".new"));
                File.Delete(CheckedPath(stage, output + ".restore"));
            }
            Directory.Delete(stage, false);
        }

        private static void CopyFlushed(string source, string target)
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
        }

        private static void WriteFlushed(string target, string text)
        {
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
            {
                writer.Write(text);
                writer.Flush();
                output.Flush(true);
            }
        }

        private static bool FilesEqual(string original, string destination)
        {
            if (!File.Exists(destination)) return false;
            using (var left = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var right = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (SHA256 sha = SHA256.Create())
                return left.Length == right.Length && sha.ComputeHash(left).SequenceEqual(sha.ComputeHash(right));
        }

        private static void ReplaceOrMove(string source, string destination)
        {
            JsonUtil.ReplaceWithRetry(source, destination);
        }
    }
}
