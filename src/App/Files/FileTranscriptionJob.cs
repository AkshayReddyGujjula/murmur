using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Models;

namespace Murmur.App.Files
{
    [Flags]
    public enum FileOutputFormats
    {
        None = 0,
        Txt = 1,
        Markdown = 2,
        Srt = 4,
        Vtt = 8,
        Default = Txt | Markdown,
        All = Txt | Markdown | Srt | Vtt
    }

    public static class FileOutputFormatNames
    {
        public static string ExtensionFor(FileOutputFormats format)
        {
            if (format == FileOutputFormats.Txt) return ".txt";
            if (format == FileOutputFormats.Markdown) return ".md";
            if (format == FileOutputFormats.Srt) return ".srt";
            if (format == FileOutputFormats.Vtt) return ".vtt";
            return null;
        }

        public static bool TryParse(string text, out FileOutputFormats formats)
        {
            formats = FileOutputFormats.None;
            if (String.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Split(new char[] { ',', '|', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim().ToLowerInvariant();
                if (part == "all") formats = FileOutputFormats.All;
                else if (part == "txt" || part == "text") formats |= FileOutputFormats.Txt;
                else if (part == "md" || part == "markdown") formats |= FileOutputFormats.Markdown;
                else if (part == "srt") formats |= FileOutputFormats.Srt;
                else if (part == "vtt") formats |= FileOutputFormats.Vtt;
                else return false;
            }
            return formats != FileOutputFormats.None;
        }
    }

    // One chunk outcome from the offline engine, in the shape the file job consumes.
    public sealed class FileTranscribeOutcome
    {
        public bool Ok;
        public bool Cancelled;
        public bool MayWorkLater;      // failed for a reason that can pass, such as short memory
        public string Text = "";
        public string Message = "";
        public string ModelId = "";
        public double RunMs;
        public TranscriptWord[] Words;
    }

    // The offline transcription seam. Production uses LocalFileTranscriber (the configured local
    // model through LocalTranscriber/AsrClient); tests use a fake.
    public interface IFileTranscriber
    {
        bool IsReady(out string reason);
        FileTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary);
        void Cancel();
    }

    public sealed class LocalFileTranscriber : IFileTranscriber
    {
        private readonly LocalTranscriber local;

        public LocalFileTranscriber(LocalTranscriber local)
        {
            if (local == null) throw new ArgumentNullException("local");
            this.local = local;
        }

        public bool IsReady(out string reason) { return local.IsReady(out reason); }

        public FileTranscribeOutcome Transcribe(short[] pcm16k, string[] vocabulary)
        {
            LocalOutcome outcome = local.TranscribeInt16(pcm16k, 0, pcm16k.Length, vocabulary, null, AsrTimestamps.Word);
            FileTranscribeOutcome mapped = new FileTranscribeOutcome();
            if (outcome == null)
            {
                mapped.Message = "The local engine returned no result.";
                return mapped;
            }
            mapped.Ok = outcome.Ok;
            mapped.Cancelled = outcome.Error == AsrError.Cancelled;
            mapped.MayWorkLater = LocalMeetingTranscriber.MayWorkLater(outcome);
            mapped.Text = outcome.Text ?? "";
            mapped.Message = outcome.Message ?? "";
            mapped.ModelId = outcome.ModelId ?? "";
            mapped.RunMs = outcome.RunMs;
            mapped.Words = LocalMeetingTranscriber.Words(outcome);
            return mapped;
        }

        public void Cancel() { local.Cancel(); }
    }

    public sealed class FileTranscriptionOptions
    {
        public string SourcePath;
        public string OutputDirectory;                 // null = next to the source file
        public FileOutputFormats Formats = FileOutputFormats.Default;
        public string ScratchDirectory;                // null = FileTranscriptionEngine.ResolveScratchDirectory(output folder)
        public Func<string, string> PostProcessText;   // the faithful meeting pipeline, supplied by the caller
        public string[] Vocabulary;
    }

    public sealed class FileTranscriptionProgress
    {
        public string Stage = "";       // "Decoding" | "Transcribing" | "Writing"
        public double Fraction;         // 0..1 overall (decode is weighted 25%)
        public TimeSpan? Eta;
        public int ChunksDone;
        public int ChunksTotal;
    }

    public enum FileTranscriptionStatus
    {
        Ok,
        Cancelled,
        InputNotFound,
        DecodeFailed,
        EngineNotReady,
        EngineFailed,
        OutputFailed
    }

    public sealed class FileTranscriptionResult
    {
        public FileTranscriptionStatus Status;
        public string Error = "";
        public List<string> OutputPaths = new List<string>();
        public List<TranscriptSegment> Segments = new List<TranscriptSegment>();
        public string ModelId = "";
        public double AudioSeconds;
        public double ElapsedSeconds;
        public double RunSeconds;      // engine run time only, summed over chunks
        public int ChunkCount;

        public bool Ok { get { return Status == FileTranscriptionStatus.Ok; } }
        public double Rtf { get { return AudioSeconds > 0 ? RunSeconds / AudioSeconds : 0; } }
    }

    // Decodes one media file to a scratch 16 kHz WAV (streaming, never whole-file in RAM), cuts it
    // with the meeting chunker (quiet points, <=30 s), transcribes each chunk with the offline
    // engine, applies the faithful meeting text rules via the caller's post-processor, and writes
    // .txt/.md/.srt/.vtt next to the source (or into a chosen folder). Run blocks; Cancel() is
    // thread-safe and stops between chunks (and inside the engine run in flight).
    public sealed class FileTranscriptionJob
    {
        private volatile bool cancelled;
        private readonly ManualResetEvent cancelSignal = new ManualResetEvent(false);
        private IFileTranscriber transcriber;

        // Waits before a chunk that failed for a passing reason is tried again.
        internal int[] RetryDelaysMs = { 0, 5000, 15000, 40000 };

        public void Cancel()
        {
            cancelled = true;
            cancelSignal.Set();
            IFileTranscriber current = transcriber;
            if (current != null)
            {
                try { current.Cancel(); } catch (Exception) { }
            }
        }

        public FileTranscriptionResult Run(IFileTranscriber engine, FileTranscriptionOptions options, Action<FileTranscriptionProgress> progress)
        {
            transcriber = engine;
            FileTranscriptionResult result = new FileTranscriptionResult();
            Stopwatch clock = Stopwatch.StartNew();
            try
            {
                if (engine == null) return Fail(result, FileTranscriptionStatus.EngineNotReady, "The local transcription engine is not available.", clock);
                if (options == null || String.IsNullOrEmpty(options.SourcePath))
                    return Fail(result, FileTranscriptionStatus.InputNotFound, "No input file was given.", clock);
                if (options.Formats == FileOutputFormats.None)
                    return Fail(result, FileTranscriptionStatus.OutputFailed, "No output format was selected.", clock);

                string source = Path.GetFullPath(options.SourcePath);
                if (!File.Exists(source))
                    return Fail(result, FileTranscriptionStatus.InputNotFound, "File not found: " + source, clock);

                string readyWhy;
                if (!engine.IsReady(out readyWhy))
                    return Fail(result, FileTranscriptionStatus.EngineNotReady,
                        String.IsNullOrEmpty(readyWhy) ? "No local speech model is ready. Add one in Settings > Advanced." : readyWhy, clock);

                string outputDirectory = String.IsNullOrEmpty(options.OutputDirectory)
                    ? Path.GetDirectoryName(source)
                    : Path.GetFullPath(options.OutputDirectory);
                try { Directory.CreateDirectory(outputDirectory); }
                catch (Exception error)
                {
                    return Fail(result, FileTranscriptionStatus.OutputFailed, "Couldn't create the output folder '" + outputDirectory + "': " + error.Message, clock);
                }

                string scratchDirectory = String.IsNullOrEmpty(options.ScratchDirectory)
                    ? FileTranscriptionEngine.ResolveScratchDirectory(outputDirectory)
                    : options.ScratchDirectory;
                FileTranscriptionEngine.SweepStaleScratch(scratchDirectory);
                FileTranscriptionEngine.SweepStaleScratch(FileTranscriptionEngine.LegacyScratchDirectory());
                string scratchWav = null;
                SourceReader reader = null;
                try
                {
                    FileTranscriptionEngine.CreateScratchDirectory(scratchDirectory);
                    scratchWav = Path.Combine(scratchDirectory, "murmur-file-" + Guid.NewGuid().ToString("N") + ".wav");

                    DecodedAudioInfo probeInfo = MediaFoundationDecoder.Probe(source);
                    double durationSeconds = probeInfo.DurationSeconds;

                    reader = new SourceReader(source, scratchWav, durationSeconds, delegate { return cancelled; },
                        delegate(double read) { Report(progress, "Decoding", read * 0.25, null, 0, 0); });
                    string previousText = "";
                    double runMs = 0;
                    int done = 0;
                    foreach (MeetingChunkSpec spec in reader.Chunks.GetConsumingEnumerable())
                    {
                        if (reader.Error != null) break;
                        if (cancelled)
                        {
                            try { engine.Cancel(); } catch (Exception) { }
                            return Fail(result, FileTranscriptionStatus.Cancelled, "Cancelled.", clock);
                        }
                        // Keeps another job's SweepStaleScratch from taking this file for a leftover.
                        try { File.SetLastWriteTimeUtc(scratchWav, DateTime.UtcNow); } catch (Exception) { }
                        short[] pcm = CrashSafeWavWriter.ReadSamplesAsInt16(scratchWav, spec.ReadStartSample, spec.ReadSampleCount);
                        if (pcm.Length == 0) continue;
                        FileTranscribeOutcome outcome = engine.Transcribe(pcm, options.Vocabulary);
                        for (int retry = 0; retry < RetryDelaysMs.Length && outcome != null && !outcome.Ok
                            && outcome.MayWorkLater && !outcome.Cancelled; retry++)
                        {
                            if (cancelSignal.WaitOne(RetryDelaysMs[retry])) break;
                            outcome = engine.Transcribe(pcm, options.Vocabulary);
                        }
                        runMs += outcome == null ? 0 : outcome.RunMs;
                        if (outcome == null || !outcome.Ok)
                        {
                            if (cancelled || (outcome != null && outcome.Cancelled))
                            {
                                return Fail(result, FileTranscriptionStatus.Cancelled, "Cancelled.", clock);
                            }
                            string message = outcome == null ? "The local engine returned no result." : outcome.Message;
                            return Fail(result, FileTranscriptionStatus.EngineFailed,
                                "Local transcription failed on chunk " + (done + 1) + ": " + message, clock);
                        }
                        if (!String.IsNullOrEmpty(outcome.ModelId)) result.ModelId = outcome.ModelId;
                        string text = (outcome.Text ?? "").Trim();
                        if (text.Length > 0 && options.PostProcessText != null)
                        {
                            try { text = (options.PostProcessText(text) ?? "").Trim(); }
                            catch (Exception) { /* keep the raw chunk text */ }
                        }
                        if (text.Length > 0 && spec.ContiguousWithPrevious && previousText.Length > 0)
                            text = MeetingExporter.TrimOverlapPrefix(previousText, text);
                        if (text.Length > 0)
                        {
                            previousText = text;
                            result.Segments.AddRange(TranscriptLines.Split(new TranscriptSegment("You", spec.StartMs, spec.EndMs, text), outcome.Words,
                                spec.ReadStartSample * 1000L / CrashSafeWavWriter.SampleRate, false));
                        }
                        done++;
                        double transcribed = spec.CoreEndSample / Math.Max(reader.TotalSamples, durationSeconds * CrashSafeWavWriter.SampleRate);
                        Report(progress, "Transcribing", 0.25 * reader.Fraction + 0.75 * transcribed, Eta(clock, transcribed), done, done + reader.Chunks.Count);
                    }
                    if (reader.Error != null) ExceptionDispatchInfo.Capture(reader.Error).Throw();
                    if (cancelled) return Fail(result, FileTranscriptionStatus.Cancelled, "Cancelled.", clock);
                    if (reader.TotalSamples <= 0)
                        return Fail(result, FileTranscriptionStatus.DecodeFailed,
                            "Murmur found no audio in '" + Path.GetFileName(source) + "'.", clock);
                    result.AudioSeconds = reader.TotalSamples / (double)CrashSafeWavWriter.SampleRate;
                    result.RunSeconds = runMs / 1000.0;
                    result.ChunkCount = done;

                    Report(progress, "Writing", 1.0, null, done, done);
                    long durationMs = (long)Math.Round(result.AudioSeconds * 1000.0);
                    string baseName = Path.GetFileNameWithoutExtension(source);
                    try
                    {
                        result.OutputPaths = FileExporter.WriteAll(outputDirectory, baseName, result.Segments, durationMs, result.ModelId, options.Formats);
                    }
                    catch (Exception error)
                    {
                        return Fail(result, FileTranscriptionStatus.OutputFailed,
                            "Couldn't write the transcript in '" + outputDirectory + "': " + error.Message, clock);
                    }
                    result.Status = FileTranscriptionStatus.Ok;
                    result.ElapsedSeconds = clock.Elapsed.TotalSeconds;
                    return result;
                }
                catch (OperationCanceledException)
                {
                    return Fail(result, FileTranscriptionStatus.Cancelled, "Cancelled.", clock);
                }
                catch (MediaDecodeException error)
                {
                    return Fail(result, FileTranscriptionStatus.DecodeFailed, error.Message, clock);
                }
                catch (IOException error)
                {
                    return Fail(result, FileTranscriptionStatus.OutputFailed, error.Message, clock);
                }
                catch (UnauthorizedAccessException error)
                {
                    return Fail(result, FileTranscriptionStatus.OutputFailed, error.Message, clock);
                }
                finally
                {
                    if (reader != null) reader.Dispose();
                    if (!String.IsNullOrEmpty(scratchWav))
                    {
                        try { if (File.Exists(scratchWav)) File.Delete(scratchWav); } catch (Exception) { }
                    }
                    FileTranscriptionEngine.RemoveScratchDirectoryIfEmpty(scratchDirectory);
                }
            }
            finally
            {
                transcriber = null;
            }
        }

        // Writes the file to the scratch WAV on its own thread and lists its chunks, so the first ones are transcribed
        // while the rest is still being read.
        private sealed class SourceReader : IDisposable
        {
            public readonly BlockingCollection<MeetingChunkSpec> Chunks = new BlockingCollection<MeetingChunkSpec>();
            private readonly Thread thread;
            private volatile Exception error;
            private volatile bool stop;
            private long totalSamples;
            private double fraction;

            public Exception Error { get { return error; } }
            public long TotalSamples { get { return Volatile.Read(ref totalSamples); } }
            public double Fraction { get { return Volatile.Read(ref fraction); } }

            public SourceReader(string source, string scratchWav, double durationSeconds, Func<bool> cancelled, Action<double> report)
            {
                thread = new Thread(delegate()
                {
                    try { Read(source, scratchWav, durationSeconds, delegate { return stop || cancelled(); }, report); }
                    catch (Exception failure) { error = failure; }
                    finally { Chunks.CompleteAdding(); }
                });
                thread.Name = "Murmur file reader";
                thread.IsBackground = true;
                thread.Start();
            }

            private void Read(string source, string scratchWav, double durationSeconds, Func<bool> stopped, Action<double> report)
            {
                MeetingChunker chunker = new MeetingChunker("You");
                long lastReportTicks = 0;
                int chunks = 0;
                using (CrashSafeWavWriter writer = new CrashSafeWavWriter(scratchWav))
                {
                    DecodedAudioInfo info;
                    MediaFoundationDecoder.DecodeTo16kS16(source, delegate(short[] buf, int offset, int count)
                    {
                        if (stopped()) throw new OperationCanceledException();
                        writer.Write(buf, offset, count);
                        Volatile.Write(ref totalSamples, totalSamples + count);
                        List<MeetingChunkSpec> emitted = chunker.Feed(buf, offset, count);
                        if (emitted == null) return;
                        writer.FlushData();
                        foreach (MeetingChunkSpec spec in emitted) { Chunks.Add(spec); chunks++; }
                    }, stopped, delegate(double decodedSeconds)
                    {
                        if (durationSeconds > 0) Volatile.Write(ref fraction, Math.Min(1.0, decodedSeconds / durationSeconds));
                        long now = DateTime.UtcNow.Ticks;
                        if (chunks > 0 || now - lastReportTicks < TimeSpan.TicksPerMillisecond * 200) return;
                        lastReportTicks = now;
                        report(fraction);
                    }, out info);
                    MeetingChunkSpec tail = chunker.Flush();
                    writer.FlushData();
                    if (tail != null) { Chunks.Add(tail); chunks++; }
                }
                Volatile.Write(ref fraction, 1.0);
                if (chunks == 0) foreach (MeetingChunkSpec spec in TileSpecs(totalSamples)) Chunks.Add(spec);
            }

            public void Dispose()
            {
                stop = true;
                thread.Join();
                Chunks.Dispose();
            }
        }

        private static List<MeetingChunkSpec> TileSpecs(long totalSamples)
        {
            // The VAD chunker heard no speech (e.g. very quiet audio). Tile the file at <=25 s so
            // the user's explicit request still reaches the engine; empty audio returns no text.
            List<MeetingChunkSpec> specs = new List<MeetingChunkSpec>();
            const long chunk = 25L * CrashSafeWavWriter.SampleRate;
            const long pad = 4000;
            for (long start = 0; start < totalSamples; start += chunk)
            {
                long end = Math.Min(totalSamples, start + chunk);
                MeetingChunkSpec spec = new MeetingChunkSpec();
                spec.Track = "You";
                spec.CoreStartSample = start;
                spec.CoreEndSample = end;
                spec.ReadStartSample = Math.Max(0, start - pad);
                spec.ReadSampleCount = (int)(Math.Min(totalSamples, end + pad) - spec.ReadStartSample);
                spec.ContiguousWithPrevious = start > 0; // the reads overlap, so repeated words are trimmed
                specs.Add(spec);
            }
            return specs;
        }

        private static TimeSpan? Eta(Stopwatch clock, double fraction)
        {
            if (fraction <= 0 || fraction >= 1.0) return null;
            double elapsed = clock.Elapsed.TotalSeconds;
            double remaining = elapsed * (1.0 - fraction) / fraction;
            return TimeSpan.FromSeconds(remaining);
        }

        private static void Report(Action<FileTranscriptionProgress> progress, string stage, double fraction, TimeSpan? eta, int done, int total)
        {
            if (progress == null) return;
            FileTranscriptionProgress value = new FileTranscriptionProgress();
            value.Stage = stage;
            value.Fraction = Math.Max(0, Math.Min(1, fraction));
            value.Eta = eta;
            value.ChunksDone = done;
            value.ChunksTotal = total;
            try { progress(value); } catch (Exception) { }
        }

        private static FileTranscriptionResult Fail(FileTranscriptionResult result, FileTranscriptionStatus status, string message, Stopwatch clock)
        {
            result.Status = status;
            result.Error = message ?? "";
            result.ElapsedSeconds = clock.Elapsed.TotalSeconds;
            return result;
        }
    }

    // Renders the same shapes as the meeting exports (.txt/.md/.srt/.vtt with timestamps), minus
    // the You/Them speaker labels: a transcribed file has one unnamed speaker. Time formatting and
    // escaping reuse MeetingExporter.
    public static class FileExporter
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public static List<string> WriteAll(string folder, string baseName, IList<TranscriptSegment> segments, long durationMs, string modelId, FileOutputFormats formats)
        {
            string stem = UniqueStem(folder, baseName, formats);
            List<string> paths = new List<string>();
            FileOutputFormats[] order = { FileOutputFormats.Txt, FileOutputFormats.Markdown, FileOutputFormats.Srt, FileOutputFormats.Vtt };
            for (int i = 0; i < order.Length; i++)
            {
                if ((formats & order[i]) == 0) continue;
                string path = Path.Combine(folder, stem + FileOutputFormatNames.ExtensionFor(order[i]));
                string content;
                if (order[i] == FileOutputFormats.Txt) content = RenderTxt(segments);
                else if (order[i] == FileOutputFormats.Markdown) content = RenderMarkdown(baseName, stem, segments, durationMs, modelId);
                else if (order[i] == FileOutputFormats.Srt) content = RenderSrt(segments);
                else content = RenderVtt(segments);
                WriteAtomic(path, content);
                paths.Add(path);
            }
            return paths;
        }

        private static string UniqueStem(string folder, string baseName, FileOutputFormats formats)
        {
            string stem = String.IsNullOrEmpty(baseName) ? "transcript" : baseName;
            for (int n = 2; ; n++)
            {
                string candidate = n == 2 && !SelectedExists(folder, stem, formats) ? stem : stem + " (" + n.ToString(CultureInfo.InvariantCulture) + ")";
                if (!SelectedExists(folder, candidate, formats)) return candidate;
                if (n > 1000) return stem + " (" + Guid.NewGuid().ToString("N").Substring(0, 6) + ")";
            }
        }

        private static bool SelectedExists(string folder, string stem, FileOutputFormats formats)
        {
            FileOutputFormats[] all = { FileOutputFormats.Txt, FileOutputFormats.Markdown, FileOutputFormats.Srt, FileOutputFormats.Vtt };
            for (int i = 0; i < all.Length; i++)
            {
                if ((formats & all[i]) == 0) continue;
                if (File.Exists(Path.Combine(folder, stem + FileOutputFormatNames.ExtensionFor(all[i])))) return true;
            }
            return false;
        }

        public static string RenderTxt(IList<TranscriptSegment> segments)
        {
            StringBuilder sb = new StringBuilder();
            bool any = AppendTxtSegments(sb, segments);
            if (!any) sb.AppendLine("(No speech was transcribed.)");
            return sb.ToString();
        }

        private static bool AppendTxtSegments(StringBuilder sb, IList<TranscriptSegment> segments)
        {
            bool any = false;
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || String.IsNullOrWhiteSpace(seg.Text)) continue;
                    sb.Append('[').Append(MeetingExporter.FormatHms(seg.StartMs)).Append("] ");
                    sb.Append(Collapse(seg.Text));
                    sb.AppendLine();
                    any = true;
                }
            }
            return any;
        }

        public static string RenderMarkdown(string title, string stem, IList<TranscriptSegment> segments, long durationMs, string modelId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# ").AppendLine(EscapeMarkdown(String.IsNullOrEmpty(title) ? stem : title));
            sb.AppendLine();
            sb.Append("- **Duration:** ").AppendLine(MeetingExporter.FormatHms(durationMs));
            if (!String.IsNullOrEmpty(modelId)) sb.Append("- **Model:** ").AppendLine(EscapeMarkdown(modelId));
            sb.AppendLine();
            sb.AppendLine("## Transcript");
            sb.AppendLine();
            bool any = false;
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || String.IsNullOrWhiteSpace(seg.Text)) continue;
                    sb.Append("**").Append(MeetingExporter.FormatHms(seg.StartMs)).Append("** \u2014 ");
                    sb.Append(EscapeMarkdown(Collapse(seg.Text)));
                    sb.AppendLine();
                    sb.AppendLine();
                    any = true;
                }
            }
            if (!any) sb.AppendLine("_No speech was transcribed._");
            return sb.ToString();
        }

        public static string RenderSrt(IList<TranscriptSegment> segments)
        {
            StringBuilder sb = new StringBuilder();
            int index = 1;
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || String.IsNullOrWhiteSpace(seg.Text)) continue;
                    long startMs = Math.Max(0, seg.StartMs);
                    long endMs = seg.EndMs > startMs ? seg.EndMs : startMs + 500;
                    sb.Append(index).AppendLine();
                    sb.Append(MeetingExporter.FormatSrtTime(startMs)).Append(" --> ").AppendLine(MeetingExporter.FormatSrtTime(endMs));
                    sb.Append(MeetingExporter.EscapeSrt(Collapse(seg.Text))).AppendLine();
                    sb.AppendLine();
                    index++;
                }
            }
            return sb.ToString();
        }

        public static string RenderVtt(IList<TranscriptSegment> segments)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("WEBVTT");
            sb.AppendLine();
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || String.IsNullOrWhiteSpace(seg.Text)) continue;
                    long startMs = Math.Max(0, seg.StartMs);
                    long endMs = seg.EndMs > startMs ? seg.EndMs : startMs + 500;
                    sb.Append(MeetingExporter.FormatVttTime(startMs)).Append(" --> ").AppendLine(MeetingExporter.FormatVttTime(endMs));
                    sb.Append(MeetingExporter.EscapeVtt(Collapse(seg.Text))).AppendLine();
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        private static string Collapse(string text)
        {
            if (String.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            bool inWs = false;
            string trimmed = text.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ')
                {
                    if (!inWs) { sb.Append(' '); inWs = true; }
                }
                else { sb.Append(c); inWs = false; }
            }
            return sb.ToString();
        }

        private static string EscapeMarkdown(string text)
        {
            if (String.IsNullOrEmpty(text)) return "";
            return text.Replace("\\", "\\\\").Replace("*", "\\*").Replace("_", "\\_")
                .Replace("`", "\\`").Replace("[", "\\[").Replace("]", "\\]")
                .Replace("<", "\\<").Replace(">", "\\>");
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

        private static void WriteAtomic(string path, string content)
        {
            string directory = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 16384))
                using (StreamWriter writer = new StreamWriter(fs, Utf8NoBom, 16384))
                {
                    writer.Write(content ?? "");
                    writer.Flush();
                    fs.Flush(true);
                }
                ReplaceWithRetry(temp, path);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            }
        }
    }

    // Shared wiring for the CLI and the Settings pane: build the local-engine config from the
    // user's settings, pre-check RAM with the worker's own MemoryGate before loading a (possibly
    // 2B) model, and load the faithful meeting text rules.
    public static class FileTranscriptionEngine
    {
        // The worker's Load gate uses 95% by default; file transcription uses the same ceiling so
        // the pre-check and the worker agree, and a second model (tray + files) can't both load
        // when RAM is already tight.
        public const byte MaxSystemRamPercent = MemoryGate.DefaultMaxSystemPercent;

        public static LocalEngineConfig BuildConfig(AppSettings settings, TextRules rules, string workerPath)
        {
            if (settings == null) settings = new AppSettings();
            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = workerPath;
            config.ModelsRoot = String.IsNullOrEmpty(settings.ModelsDirectory)
                ? ModelPaths.DefaultRoot(AppDataLocation.Root)
                : settings.ModelsDirectory;
            config.RuntimeDirectory = settings.RuntimeDirectory;
            config.ModelId = settings.LocalModelId;
            config.Preset = settings.LocalModelMode == LocalModelMode.Fastest ? LocalModelPreset.Fastest
                : settings.LocalModelMode == LocalModelMode.BestQuality ? LocalModelPreset.BestQuality
                : settings.LocalModelMode == LocalModelMode.Specific ? LocalModelPreset.Specific : LocalModelPreset.Auto;
            config.Backend = settings.LocalBackend == LocalBackendMode.Vulkan ? AsrBackend.Vulkan
                : settings.LocalBackend == LocalBackendMode.Cpu ? AsrBackend.Cpu : (AsrBackend?)null;
            config.Style = settings.LocalStyle == LocalStyleMode.Verbatim || (rules != null && rules.Verbatim)
                ? AsrStyle.Verbatim : AsrStyle.Clean;
            config.IdleMinutes = settings.LocalIdleMinutes;
            config.MaxSystemRamPercent = MaxSystemRamPercent;
            return config;
        }

        public static bool CheckMemory(LocalEngineConfig config, LocalHardwareFacts facts, out string message, out string modelId)
        {
            message = null;
            modelId = null;
            if (config == null) { message = "The local engine is not configured."; return false; }
            if (LocalRuntime.Resolve(config.RuntimeDirectory, config.ModelsRoot) == null)
            {
                message = "Local engine runtime not found - see Settings > Advanced.";
                return false;
            }
            IList<LocalModelInfo> installed = LocalModels.Scan(config.ModelsRoot);
            if (installed.Count == 0)
            {
                message = "No local model installed. Add one in Settings > Advanced.";
                return false;
            }
            if (facts == null) facts = LocalHardwareFacts.Unknown();
            BenchStore bench = null;
            try { bench = new BenchStore(config.ModelsRoot); }
            catch (Exception) { bench = null; }
            string key = facts.Key;
            ulong totalRam, availRam;
            if (!LocalMemory.TryGetSystem(out totalRam, out availRam)) { totalRam = 0; availRam = 0; }
            LocalPlan plan = LocalModelResolver.Resolve(installed, config.ModelId, config.Backend, facts, delegate(string id)
            {
                BenchRecord record = bench == null ? null : bench.Get(key, id, AsrBackend.Vulkan);
                return BenchStore.IsBadUnexpired(record, DateTime.UtcNow);
            }, config.Preset, availRam, totalRam);
            if (plan == null) { message = "No usable local model is installed."; return false; }
            modelId = plan.Model.Id;
            long required = MemoryGate.EstimateLoadBytes(plan.Model.SizeBytes, plan.Backend, facts.IntegratedGpu);
            int percent = config.MaxSystemRamPercent <= 0 ? MemoryGate.DefaultMaxSystemPercent : config.MaxSystemRamPercent;
            MemoryGateResult gate = LocalMemory.CheckSystem(required, percent);
            if (!gate.Allowed)
            {
                message = "Not enough free RAM to load the local model '" + plan.Model.Id + "' safely ("
                    + gate.Message + "). Close other apps, free some memory, then try again.";
                return false;
            }
            return true;
        }

        public static TextPipeline CreateFaithfulPipeline(TextRules rules, PunctuationMode punctuation)
        {
            return MeetingTextRules.CreateSafePipeline(rules, punctuation);
        }

        public static string[] VocabularyTerms(TextRules rules)
        {
            List<string> terms = new List<string>();
            if (rules != null && rules.Vocabulary != null)
            {
                foreach (VocabularyRule rule in rules.Vocabulary)
                {
                    if (rule != null && rule.Enabled && !String.IsNullOrWhiteSpace(rule.Term) && terms.Count < 1024)
                        terms.Add(rule.Term.Trim());
                }
            }
            return terms.ToArray();
        }

        internal const string ScratchFolderName = ".murmur-tmp";
        internal const string ScratchFilePrefix = "murmur-file-";
        internal static readonly TimeSpan StaleScratchAge = TimeSpan.FromHours(1);

        // The decoded scratch WAV lives in a hidden ".murmur-tmp" folder next to the transcript (the
        // output drive, not %TEMP% on C:), removed when the run ends. MURMUR_FILES_SCRATCH overrides.
        public static string ResolveScratchDirectory(string outputDirectory)
        {
            string configured = Environment.GetEnvironmentVariable("MURMUR_FILES_SCRATCH");
            if (!String.IsNullOrWhiteSpace(configured)) return configured.Trim();
            return Path.Combine(outputDirectory, ScratchFolderName);
        }

        // Where older builds put scratch WAVs; still swept for leftovers after a crash or kill.
        public static string LegacyScratchDirectory()
        {
            return Path.Combine(Path.GetTempPath(), "murmur-files");
        }

        internal static void CreateScratchDirectory(string directory)
        {
            DirectoryInfo info = Directory.CreateDirectory(directory);
            if (String.Equals(info.Name, ScratchFolderName, StringComparison.OrdinalIgnoreCase)
                && (info.Attributes & FileAttributes.Hidden) == 0)
            {
                try { info.Attributes |= FileAttributes.Hidden; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // Deletes murmur-file-*.wav older than an hour (a crashed or killed run's leftovers; a live run
        // holds its file open while decoding, then refreshes its time before each chunk). Never follows a linked folder. Best effort; never throws.
        public static int SweepStaleScratch(string directory)
        {
            int deleted = 0;
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return 0;
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return 0;
                DateTime cutoff = DateTime.UtcNow - StaleScratchAge;
                foreach (string file in Directory.GetFiles(directory, ScratchFilePrefix + "*.wav"))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        if (File.GetLastWriteTimeUtc(file) >= cutoff) continue;
                        File.Delete(file);
                        deleted++;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                RemoveScratchDirectoryIfEmpty(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            return deleted;
        }

        // Removes Murmur's own scratch folder (".murmur-tmp" or the legacy "murmur-files") once empty.
        internal static void RemoveScratchDirectoryIfEmpty(string directory)
        {
            try
            {
                if (String.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
                string name = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!String.Equals(name, ScratchFolderName, StringComparison.OrdinalIgnoreCase)
                    && !String.Equals(name, "murmur-files", StringComparison.OrdinalIgnoreCase)) return;
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator())
                    if (entries.MoveNext()) return;
                Directory.Delete(directory, false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
        }
    }
}
