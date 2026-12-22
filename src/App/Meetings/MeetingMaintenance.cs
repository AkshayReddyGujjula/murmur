using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using CrashSafeWavWriter = Murmur.App.Audio.CrashSafeWavWriter;

namespace Murmur.App.Meetings
{
    // Sends files or folders to the Windows Recycle Bin via SHFileOperationW (FOF_ALLOWUNDO).
    // Zero extra assembly references required (no Microsoft.VisualBasic dependency).
    public static class RecycleBin
    {
        private const uint FoDelete = 0x0003;
        private const ushort FofSilent = 0x0004;
        private const ushort FofNoConfirmation = 0x0010;
        private const ushort FofAllowUndo = 0x0040;
        private const ushort FofNoErrorUi = 0x0400;

        // x64 natural alignment (Murmur builds /platform:x64).
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

        public static bool SendToRecycleBin(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch (Exception) { return false; }
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return true;

            SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
            op.hwnd = IntPtr.Zero;
            op.wFunc = FoDelete;
            op.pFrom = fullPath + "\0\0";
            op.pTo = null;
            op.fFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent;
            op.fAnyOperationsAborted = false;
            op.hNameMappings = IntPtr.Zero;
            op.lpszProgressTitle = null;

            try
            {
                int rc = SHFileOperationW(ref op);
                return rc == 0 && !op.fAnyOperationsAborted;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public sealed class ExpiredMeetingAudio
    {
        public string FolderPath;
        public string ManifestPath;
        public MeetingManifest Manifest;
        public List<string> AudioFiles = new List<string>();
    }

    // Retention deletes ONLY mic.wav and system.wav older than retentionDays (0 = keep forever).
    // Transcripts (transcript.jsonl, meeting.md, transcript.srt, transcript.vtt) and manifest.json
    // are always preserved.
    public static class MeetingRetention
    {
        public static List<ExpiredMeetingAudio> FindExpiredAudio(string meetingsDir, int retentionDays, DateTime nowUtc)
        {
            List<ExpiredMeetingAudio> result = new List<ExpiredMeetingAudio>();
            if (retentionDays <= 0 || string.IsNullOrWhiteSpace(meetingsDir) || !Directory.Exists(meetingsDir))
            {
                return result;
            }

            string[] dirs;
            try { dirs = Directory.GetDirectories(meetingsDir); }
            catch (Exception) { return result; }

            TimeSpan maxAge = TimeSpan.FromDays(retentionDays);
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                if (MeetingPaths.IsReparsePoint(dir)) continue;
                string manifestPath = Path.Combine(dir, MeetingPaths.ManifestName);
                MeetingManifest manifest = MeetingManifest.Load(manifestPath);
                if (manifest == null) continue;
                // Never delete audio from an in-progress recording.
                if (string.Equals(manifest.Status, MeetingManifest.StatusRecording, StringComparison.OrdinalIgnoreCase)) continue;

                DateTime refTime = manifest.EndUtc.HasValue ? manifest.EndUtc.Value : manifest.StartUtc;
                if (refTime == DateTime.MinValue)
                {
                    try { refTime = Directory.GetLastWriteTimeUtc(dir); }
                    catch (Exception) { continue; }
                }

                if (nowUtc - refTime < maxAge) continue;

                List<string> wavs = new List<string>(2);
                string mic = Path.Combine(dir, MeetingPaths.MicWavName);
                string sys = Path.Combine(dir, MeetingPaths.SystemWavName);
                if (File.Exists(mic)) wavs.Add(mic);
                if (File.Exists(sys)) wavs.Add(sys);
                if (wavs.Count == 0) continue;

                ExpiredMeetingAudio item = new ExpiredMeetingAudio();
                item.FolderPath = dir;
                item.ManifestPath = manifestPath;
                item.Manifest = manifest;
                item.AudioFiles = wavs;
                result.Add(item);
            }
            return result;
        }

        public static int Apply(string meetingsDir, int retentionDays, DateTime nowUtc, Func<string, bool> deleteFile, Action<string> log)
        {
            Func<string, bool> deleter = deleteFile ?? RecycleBin.SendToRecycleBin;
            List<ExpiredMeetingAudio> expired = FindExpiredAudio(meetingsDir, retentionDays, nowUtc);
            int deletedCount = 0;
            for (int i = 0; i < expired.Count; i++)
            {
                ExpiredMeetingAudio item = expired[i];
                bool allDeleted = true;
                for (int j = 0; j < item.AudioFiles.Count; j++)
                {
                    string file = item.AudioFiles[j];
                    bool ok = false;
                    try { ok = deleter(file); }
                    catch (Exception) { ok = false; }
                    if (ok)
                    {
                        deletedCount++;
                    }
                    else
                    {
                        allDeleted = false;
                    }
                }
                if (allDeleted && item.Manifest != null)
                {
                    item.Manifest.AudioDeleted = true;
                    try { item.Manifest.Save(item.ManifestPath); }
                    catch (Exception) { }
                }
            }
            if (deletedCount > 0 && log != null)
            {
                log("Meeting retention moved " + deletedCount + " expired audio file(s) to the Recycle Bin.");
            }
            return deletedCount;
        }
    }

    // Startup crash recovery: finds meetings left with status="recording", repairs WAV headers
    // from file length, transcribes any untranscribed tail in small streaming reads, renders
    // meeting.md / transcript.srt / transcript.vtt, and marks status="interrupted".
    public static class MeetingRecovery
    {
        public static List<string> ScanInterrupted(string meetingsDir)
        {
            List<string> folders = new List<string>();
            if (string.IsNullOrWhiteSpace(meetingsDir) || !Directory.Exists(meetingsDir)) return folders;
            string[] dirs;
            try { dirs = Directory.GetDirectories(meetingsDir); }
            catch (Exception) { return folders; }

            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i];
                if (MeetingPaths.IsReparsePoint(dir)) continue;
                MeetingManifest manifest = MeetingManifest.Load(Path.Combine(dir, MeetingPaths.ManifestName));
                if (manifest != null && string.Equals(manifest.Status, MeetingManifest.StatusRecording, StringComparison.OrdinalIgnoreCase))
                {
                    folders.Add(dir);
                }
            }
            return folders;
        }

        internal static int[] RetryDelaysMs = { 5000, 15000, 40000 };

        // Returns null when nothing more could be done now: the meeting stays marked as recording, and the
        // next start of Murmur tries again.
        public static MeetingManifest RecoverMeeting(
            string folder,
            IMeetingTranscriber transcriber,
            Func<string, string> postProcessText,
            Func<string[]> vocabularyProvider,
            bool echoDedup,
            Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
            string manifestPath = Path.Combine(folder, MeetingPaths.ManifestName);
            MeetingManifest manifest = MeetingManifest.Load(manifestPath);
            if (manifest == null) return null;

            string micPath = Path.Combine(folder, MeetingPaths.MicWavName);
            string sysPath = Path.Combine(folder, MeetingPaths.SystemWavName);
            string jsonlPath = Path.Combine(folder, MeetingPaths.TranscriptJsonlName);

            long micSamples = CrashSafeWavWriter.RepairHeader(micPath);
            long sysSamples = CrashSafeWavWriter.RepairHeader(sysPath);
            long maxSamples = Math.Max(micSamples, sysSamples);
            long durationMs = maxSamples * 1000L / CrashSafeWavWriter.SampleRate;

            if (log != null)
            {
                log("Recovering interrupted meeting in " + Path.GetFileName(folder)
                    + " (mic=" + (micSamples / CrashSafeWavWriter.SampleRate) + "s, system=" + (sysSamples / CrashSafeWavWriter.SampleRate) + "s).");
            }

            List<TranscriptSegment> existing = MeetingTranscriptStore.ReadSegments(jsonlPath);
            long maxYouEndMs = 0;
            long maxThemEndMs = 0;
            string lastYouText = "";
            string lastThemText = "";
            for (int i = 0; i < existing.Count; i++)
            {
                TranscriptSegment s = existing[i];
                if (string.Equals(s.Track, "Them", StringComparison.OrdinalIgnoreCase))
                {
                    if (s.EndMs > maxThemEndMs) { maxThemEndMs = s.EndMs; lastThemText = s.Text; }
                }
                else
                {
                    if (s.EndMs > maxYouEndMs) { maxYouEndMs = s.EndMs; lastYouText = s.Text; }
                }
            }

            string whyNotReady;
            bool ready = transcriber != null && transcriber.IsReady(out whyNotReady);
            if (ready)
            {
                string[] vocab = null;
                if (vocabularyProvider != null)
                {
                    try { vocab = vocabularyProvider(); }
                    catch (Exception) { vocab = null; }
                }
                Action<string, string, long, long, string> transcribeRest = delegate(string track, string wavPath, long samples, long fromMs, string lastText)
                {
                    // Without the parts already listed as not transcribed: each has its own turn below.
                    List<MeetingGap> listed = manifest.Gaps.FindAll(delegate(MeetingGap g) { return g.IsNotTranscribed && IsThem(g) == (track == "Them") && g.EndMs > fromMs; });
                    listed.Sort(delegate(MeetingGap a, MeetingGap b) { return a.StartMs.CompareTo(b.StartMs); });
                    foreach (MeetingGap gap in listed)
                    {
                        TranscribeTrackTail(track, wavPath, Math.Min(samples, gap.StartMs * CrashSafeWavWriter.SampleRate / 1000L), fromMs, lastText, jsonlPath, manifest, transcriber, postProcessText, vocab, log);
                        fromMs = Math.Max(fromMs, gap.EndMs);
                        lastText = "";
                    }
                    TranscribeTrackTail(track, wavPath, samples, fromMs, lastText, jsonlPath, manifest, transcriber, postProcessText, vocab, log);
                };
                transcribeRest("You", micPath, micSamples, maxYouEndMs, lastYouText);
                transcribeRest("Them", sysPath, sysSamples, maxThemEndMs, lastThemText);

                // Parts that failed during the meeting or just now. Right after Windows starts memory is often short.
                for (int round = 0; ; round++)
                {
                    foreach (MeetingGap gap in manifest.Gaps.FindAll(delegate(MeetingGap g) { return g.IsNotTranscribed; }))
                    {
                        MeetingChunkSpec spec = new MeetingChunkSpec();
                        spec.Track = gap.Track;
                        spec.CoreStartSample = gap.StartMs * CrashSafeWavWriter.SampleRate / 1000L;
                        spec.CoreEndSample = gap.EndMs * CrashSafeWavWriter.SampleRate / 1000L;
                        spec.ReadStartSample = Math.Max(0, spec.CoreStartSample - MeetingChunker.ReadPaddingSamples);
                        spec.ReadSampleCount = (int)(spec.CoreEndSample + MeetingChunker.ReadPaddingSamples - spec.ReadStartSample);
                        string noText = "";
                        manifest.Gaps.Remove(gap);     // added again if it fails again
                        if (!TranscribeRecoveredChunk(spec, IsThem(gap) ? sysPath : micPath, jsonlPath, manifest, transcriber, postProcessText, vocab, ref noText, log)) break;
                        manifest.Save(manifestPath);   // after the text: ending in between doubles a line, but loses none
                    }
                    if (round >= RetryDelaysMs.Length || !manifest.Gaps.Exists(delegate(MeetingGap g) { return g.IsNotTranscribed; })) break;
                    Thread.Sleep(RetryDelaysMs[round]);
                }
            }
            else if (log != null)
            {
                log("Interrupted meeting WAV headers repaired, but local engine is not ready to transcribe remaining audio.");
            }

            if (ready) manifest.Status = MeetingManifest.StatusInterrupted;
            manifest.DurationMs = durationMs;
            if (!manifest.EndUtc.HasValue)
            {
                manifest.EndUtc = manifest.StartUtc != DateTime.MinValue
                    ? manifest.StartUtc.AddMilliseconds(durationMs)
                    : DateTime.UtcNow;
            }

            List<TranscriptSegment> allSegments = MeetingTranscriptStore.ReadSegments(jsonlPath);
            MeetingExporter.WriteAll(folder, manifest, allSegments, echoDedup);
            manifest.Save(manifestPath);
            if (!ready) return null;

            // Clean up any leftover spill queue file from the crashed session.
            string spill = Path.Combine(folder, MeetingPaths.PendingQueueName);
            try { if (File.Exists(spill)) File.Delete(spill); }
            catch (Exception) { }

            if (log != null)
            {
                log("Recovered interrupted meeting " + Path.GetFileName(folder) + " (" + allSegments.Count + " segment(s)).");
            }
            return manifest;
        }

        public static void RecoverAllAsync(
            string meetingsDir,
            IMeetingTranscriber transcriber,
            Func<string, string> postProcessText,
            Func<string[]> vocabularyProvider,
            bool echoDedup,
            Action<string> log,
            Action<int> onRecoveredCount)
        {
            List<string> pending = ScanInterrupted(meetingsDir);
            if (pending.Count == 0) return;

            Thread worker = new Thread(delegate()
            {
                int recovered = 0;
                for (int i = 0; i < pending.Count; i++)
                {
                    try
                    {
                        if (RecoverMeeting(pending[i], transcriber, postProcessText, vocabularyProvider, echoDedup, log) != null)
                        {
                            recovered++;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (log != null) log("Meeting recovery failed for " + Path.GetFileName(pending[i]) + ": " + ex.GetType().Name);
                    }
                }
                if (recovered > 0 && onRecoveredCount != null)
                {
                    try { onRecoveredCount(recovered); }
                    catch (Exception) { }
                }
            });
            worker.IsBackground = true;
            worker.Name = "MeetingRecovery";
            worker.Start();
        }

        private static bool IsThem(MeetingGap gap)
        {
            return string.Equals(gap.Track, "Them", StringComparison.OrdinalIgnoreCase);
        }

        private static void TranscribeTrackTail(
            string track,
            string wavPath,
            long totalSamples,
            long alreadyEndMs,
            string lastText,
            string jsonlPath,
            MeetingManifest manifest,
            IMeetingTranscriber transcriber,
            Func<string, string> postProcessText,
            string[] vocab,
            Action<string> log)
        {
            if (totalSamples <= 0 || !File.Exists(wavPath)) return;
            long startSample = alreadyEndMs > 0 ? alreadyEndMs * CrashSafeWavWriter.SampleRate / 1000L : 0;
            if (startSample >= totalSamples) return;

            // Stream through the WAV in 1-second blocks so we never load the whole track into RAM.
            MeetingChunker chunker = new MeetingChunker(track, MeetingChunker.DefaultSpeechRms, startSample);
            const int blockSamples = CrashSafeWavWriter.SampleRate; // 1 s
            long pos = startSample;
            while (pos < totalSamples)
            {
                int toRead = (int)Math.Min(blockSamples, totalSamples - pos);
                short[] block = CrashSafeWavWriter.ReadSamplesAsInt16(wavPath, pos, toRead);
                if (block.Length == 0) break;
                pos += block.Length;
                List<MeetingChunkSpec> chunks = chunker.Feed(block, 0, block.Length);
                if (chunks != null)
                {
                    for (int i = 0; i < chunks.Count; i++)
                    {
                        TranscribeRecoveredChunk(chunks[i], wavPath, jsonlPath, manifest, transcriber, postProcessText, vocab, ref lastText, log);
                    }
                }
            }
            MeetingChunkSpec tail = chunker.Flush();
            if (tail != null)
            {
                TranscribeRecoveredChunk(tail, wavPath, jsonlPath, manifest, transcriber, postProcessText, vocab, ref lastText, log);
            }
        }

        // False when the piece failed; it is then listed in the manifest as not transcribed.
        private static bool TranscribeRecoveredChunk(
            MeetingChunkSpec spec,
            string wavPath,
            string jsonlPath,
            MeetingManifest manifest,
            IMeetingTranscriber transcriber,
            Func<string, string> postProcessText,
            string[] vocab,
            ref string lastText,
            Action<string> log)
        {
            if (spec == null || spec.ReadSampleCount <= 0) return true;
            short[] pcm = CrashSafeWavWriter.ReadSamplesAsInt16(wavPath, spec.ReadStartSample, spec.ReadSampleCount);
            if (pcm.Length == 0) return true;

            MeetingTranscribeOutcome outcome = transcriber.Transcribe(pcm, vocab);
            if (outcome == null || !outcome.Ok)
            {
                if (log != null && outcome != null && !string.IsNullOrEmpty(outcome.ErrorMessage))
                {
                    log("Recovery chunk failed (" + spec.Track + "): " + outcome.ErrorMessage);
                }
                manifest.Gaps.Add(new MeetingGap { Track = spec.Track, StartMs = spec.StartMs, EndMs = spec.EndMs, Reason = MeetingGap.NotTranscribed });
                manifest.Save(Path.Combine(Path.GetDirectoryName(jsonlPath), MeetingPaths.ManifestName));   // the next start must find it
                lastText = "";
                return false;
            }
            if (!string.IsNullOrEmpty(outcome.ModelId) && string.IsNullOrEmpty(manifest.Model))
            {
                manifest.Model = outcome.ModelId;
            }
            string text = (outcome.Text ?? "").Trim();
            if (text.Length == 0) return true;
            if (postProcessText != null)
            {
                try { text = (postProcessText(text) ?? "").Trim(); }
                catch (Exception) { }
            }
            if (spec.ContiguousWithPrevious && !string.IsNullOrEmpty(lastText))
            {
                text = MeetingExporter.TrimOverlapPrefix(lastText, text);
            }
            if (text.Length == 0) return true;
            lastText = text;
            foreach (TranscriptSegment line in TranscriptLines.Split(new TranscriptSegment(spec.Track, spec.StartMs, spec.EndMs, text), outcome.Words,
                spec.ReadStartSample * 1000L / CrashSafeWavWriter.SampleRate, false))
                MeetingTranscriptStore.AppendSegment(jsonlPath, line);
            return true;
        }
    }
}
