using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Meetings
{
    public sealed class MeetingChunkSpec
    {
        public string Track = "You";
        public long CoreStartSample;
        public long CoreEndSample;
        public long ReadStartSample;
        public int ReadSampleCount;
        public bool ContiguousWithPrevious;

        public long StartMs { get { return CoreStartSample * 1000L / CrashSafeWavWriter.SampleRate; } }
        public long EndMs { get { return CoreEndSample * 1000L / CrashSafeWavWriter.SampleRate; } }
    }

    // Streaming energy/VAD chunker for a single 16 kHz mono s16 track.
    // Buffers zero PCM samples in RAM — only 100 ms frame RMS energies (<= 300 floats).
    // Target chunk size ~6-12 s, hard cap 30 s, cutting at low-energy points with 0.25 s read padding.
    public sealed class MeetingChunker
    {
        public const int SampleRate = CrashSafeWavWriter.SampleRate;
        public const int FrameSamples = 1600;       // 100 ms
        public const float DefaultSpeechRms = 0.008f; // ~-42 dBFS
        public const int PaddingFrames = 3;         // 0.3 s lead-in / padding
        public const int MinUtteranceFrames = 4;    // 0.4 s minimum speech segment
        public const int ShortPauseFrames = 8;      // 0.8 s silence cuts once >= TargetMinFrames
        public const int LongPauseFrames = 15;      // 1.5 s silence cuts shorter utterances (>= 1.0 s)
        public const int SoftDipFrames = 3;         // 0.3 s low energy cuts once >= TargetMaxFrames
        public const int TargetMinFrames = 60;      // 6.0 s
        public const int TargetMaxFrames = 120;     // 12.0 s
        public const int HardMaxFrames = 300;       // 30.0 s
        public const int SearchBackFrames = 50;     // 5.0 s low-energy search window at hard cap

        private readonly string track;
        private readonly float speechThreshold;
        private readonly List<float> chunkEnergies = new List<float>(HardMaxFrames + 8);
        private long totalSamplesSeen;
        private double currentFrameSumSq;
        private int currentFrameCount;

        private bool inSpeech;
        private long chunkStartFrame;
        private int trailingSilentFrames;
        private long lastEmittedEndFrame = -1;
        private long speechFramesTotal;

        public MeetingChunker(string track)
            : this(track, DefaultSpeechRms, 0)
        {
        }

        public MeetingChunker(string track, float speechThreshold, long initialSampleOffset)
        {
            this.track = string.IsNullOrEmpty(track) ? "You" : track;
            this.speechThreshold = speechThreshold > 0f ? speechThreshold : DefaultSpeechRms;
            this.totalSamplesSeen = initialSampleOffset > 0 ? initialSampleOffset : 0;
        }

        public long SpeechFramesTotal { get { return speechFramesTotal; } }
        public long TotalSamplesSeen { get { return totalSamplesSeen; } }

        public List<MeetingChunkSpec> Feed(short[] samples, int offset, int count)
        {
            List<MeetingChunkSpec> emitted = null;
            if (samples == null || count <= 0) return emitted;
            int end = offset + count;
            for (int i = offset; i < end; i++)
            {
                double v = samples[i] / 32768.0;
                currentFrameSumSq += v * v;
                currentFrameCount++;
                totalSamplesSeen++;

                if (currentFrameCount >= FrameSamples)
                {
                    float rms = (float)Math.Sqrt(currentFrameSumSq / (double)currentFrameCount);
                    currentFrameSumSq = 0.0;
                    currentFrameCount = 0;
                    long frameIndex = (totalSamplesSeen / FrameSamples) - 1;
                    MeetingChunkSpec chunk = ProcessFrame(frameIndex, rms);
                    if (chunk != null)
                    {
                        if (emitted == null) emitted = new List<MeetingChunkSpec>(2);
                        emitted.Add(chunk);
                    }
                }
            }
            return emitted;
        }

        public MeetingChunkSpec Flush()
        {
            if (currentFrameCount > 0)
            {
                float rms = (float)Math.Sqrt(currentFrameSumSq / (double)currentFrameCount);
                currentFrameSumSq = 0.0;
                currentFrameCount = 0;
                long frameIndex = totalSamplesSeen / FrameSamples;
                if (inSpeech)
                {
                    chunkEnergies.Add(rms);
                }
                else if (rms >= speechThreshold)
                {
                    inSpeech = true;
                    chunkStartFrame = Math.Max(0, frameIndex - PaddingFrames);
                    chunkEnergies.Clear();
                    chunkEnergies.Add(rms);
                    speechFramesTotal++;
                }
            }

            if (!inSpeech || chunkEnergies.Count < MinUtteranceFrames)
            {
                inSpeech = false;
                chunkEnergies.Clear();
                trailingSilentFrames = 0;
                return null;
            }

            long endFrame = chunkStartFrame + chunkEnergies.Count;
            MeetingChunkSpec spec = BuildChunk(chunkStartFrame, endFrame, totalSamplesSeen);
            inSpeech = false;
            chunkEnergies.Clear();
            trailingSilentFrames = 0;
            return spec;
        }

        private MeetingChunkSpec ProcessFrame(long frameIndex, float rms)
        {
            bool isSpeech = rms >= speechThreshold;
            if (isSpeech) speechFramesTotal++;

            if (!inSpeech)
            {
                if (!isSpeech) return null;
                inSpeech = true;
                long leadStart = Math.Max(0, frameIndex - PaddingFrames);
                if (lastEmittedEndFrame > leadStart) leadStart = lastEmittedEndFrame;
                chunkStartFrame = leadStart;
                chunkEnergies.Clear();
                long padCount = frameIndex - leadStart;
                for (long p = 0; p < padCount; p++) chunkEnergies.Add(0f);
                chunkEnergies.Add(rms);
                trailingSilentFrames = 0;
                return null;
            }

            chunkEnergies.Add(rms);
            if (isSpeech)
            {
                trailingSilentFrames = 0;
            }
            else
            {
                trailingSilentFrames++;
            }

            int durationFrames = chunkEnergies.Count;

            // Natural pause cut: shorter pause after target min, longer pause for brief utterances.
            if (durationFrames >= TargetMinFrames && trailingSilentFrames >= ShortPauseFrames)
            {
                return EmitAndReset(durationFrames - trailingSilentFrames / 2);
            }
            if (durationFrames >= 10 && trailingSilentFrames >= LongPauseFrames)
            {
                return EmitAndReset(durationFrames - trailingSilentFrames / 2);
            }

            // Soft cut after target max (12 s) at any brief low-energy dip.
            if (durationFrames >= TargetMaxFrames && trailingSilentFrames >= SoftDipFrames)
            {
                return EmitAndReset(durationFrames - trailingSilentFrames / 2);
            }

            // Hard cap (30 s): find lowest-energy 100 ms frame in the last 5 s and split there.
            if (durationFrames >= HardMaxFrames)
            {
                int searchStart = Math.Max(TargetMinFrames, durationFrames - SearchBackFrames);
                int bestIdx = durationFrames - 1;
                float bestRms = float.MaxValue;
                for (int i = searchStart; i < durationFrames; i++)
                {
                    if (chunkEnergies[i] < bestRms)
                    {
                        bestRms = chunkEnergies[i];
                        bestIdx = i;
                    }
                }
                int cutCount = bestIdx + 1;
                long cutEndFrame = chunkStartFrame + cutCount;
                MeetingChunkSpec spec = BuildChunk(chunkStartFrame, cutEndFrame, totalSamplesSeen);

                // Carry any frames after the cut into the next chunk.
                int remaining = durationFrames - cutCount;
                bool anySpeechRemaining = false;
                if (remaining > 0)
                {
                    List<float> tail = new List<float>(remaining);
                    int tailSilent = 0;
                    for (int i = cutCount; i < durationFrames; i++)
                    {
                        float e = chunkEnergies[i];
                        tail.Add(e);
                        if (e >= speechThreshold)
                        {
                            anySpeechRemaining = true;
                            tailSilent = 0;
                        }
                        else
                        {
                            tailSilent++;
                        }
                    }
                    chunkEnergies.Clear();
                    if (anySpeechRemaining)
                    {
                        chunkStartFrame = cutEndFrame;
                        chunkEnergies.AddRange(tail);
                        trailingSilentFrames = tailSilent;
                    }
                    else
                    {
                        inSpeech = false;
                        trailingSilentFrames = 0;
                    }
                }
                else
                {
                    inSpeech = false;
                    chunkEnergies.Clear();
                    trailingSilentFrames = 0;
                }
                return spec;
            }

            return null;
        }

        private MeetingChunkSpec EmitAndReset(int frameCount)
        {
            if (frameCount < MinUtteranceFrames) frameCount = chunkEnergies.Count;
            long endFrame = chunkStartFrame + frameCount;
            MeetingChunkSpec spec = BuildChunk(chunkStartFrame, endFrame, totalSamplesSeen);
            inSpeech = false;
            chunkEnergies.Clear();
            trailingSilentFrames = 0;
            return spec;
        }

        private MeetingChunkSpec BuildChunk(long startFrame, long endFrame, long availableSamples)
        {
            long coreStart = startFrame * FrameSamples;
            long coreEnd = Math.Min(availableSamples, endFrame * FrameSamples);
            if (coreEnd <= coreStart) coreEnd = Math.Min(availableSamples, coreStart + FrameSamples);
            long padSamples = 4000; // 0.25 s read padding
            long readStart = Math.Max(0, coreStart - padSamples);
            long readEnd = Math.Min(availableSamples, coreEnd + padSamples);
            int readCount = (int)Math.Min(int.MaxValue, Math.Max(0, readEnd - readStart));

            bool contiguous = lastEmittedEndFrame >= 0 && Math.Abs(startFrame - lastEmittedEndFrame) <= PaddingFrames;
            lastEmittedEndFrame = endFrame;

            MeetingChunkSpec spec = new MeetingChunkSpec();
            spec.Track = track;
            spec.CoreStartSample = coreStart;
            spec.CoreEndSample = coreEnd;
            spec.ReadStartSample = readStart;
            spec.ReadSampleCount = readCount;
            spec.ContiguousWithPrevious = contiguous;
            return spec;
        }
    }

    // Text-level echo/bleed deduplication for speaker users:
    // Drops a "You" segment (>= 3 normalized words) whose normalized words are >= 80% contained
    // in order within overlapping "Them" segment(s) in a +/- 2 s window. Keeps 1-2 word backchannels.
    public static class EchoDeduplicator
    {
        public const long OverlapWindowMs = 2000;
        public const int MinWordsForDrop = 3;
        public const double ContainmentThreshold = 0.80;

        public static List<TranscriptSegment> Filter(IList<TranscriptSegment> segments, bool enabled)
        {
            List<TranscriptSegment> output = new List<TranscriptSegment>();
            if (segments == null || segments.Count == 0) return output;
            if (!enabled)
            {
                output.AddRange(segments);
                return output;
            }

            // Pre-tokenize Them segments once.
            List<TranscriptSegment> themSegments = new List<TranscriptSegment>();
            List<string[]> themTokens = new List<string[]>();
            for (int i = 0; i < segments.Count; i++)
            {
                TranscriptSegment seg = segments[i];
                if (seg != null && string.Equals(seg.Track, "Them", StringComparison.OrdinalIgnoreCase))
                {
                    themSegments.Add(seg);
                    themTokens.Add(NormalizeWords(seg.Text));
                }
            }

            for (int i = 0; i < segments.Count; i++)
            {
                TranscriptSegment seg = segments[i];
                if (seg == null) continue;
                if (!string.Equals(seg.Track, "You", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(seg);
                    continue;
                }

                string[] youWords = NormalizeWords(seg.Text);
                if (youWords.Length < MinWordsForDrop)
                {
                    output.Add(seg);
                    continue;
                }

                if (!IsEchoOfThem(seg, youWords, themSegments, themTokens))
                {
                    output.Add(seg);
                }
            }

            return output;
        }

        private static bool IsEchoOfThem(
            TranscriptSegment youSeg,
            string[] youWords,
            List<TranscriptSegment> themSegments,
            List<string[]> themTokens)
        {
            long winStart = youSeg.StartMs - OverlapWindowMs;
            long winEnd = youSeg.EndMs + OverlapWindowMs;
            List<string> combinedThem = null;
            int overlappingCount = 0;

            for (int j = 0; j < themSegments.Count; j++)
            {
                TranscriptSegment them = themSegments[j];
                if (them.EndMs < winStart || them.StartMs > winEnd) continue;
                string[] tWords = themTokens[j];
                if (tWords.Length == 0) continue;

                overlappingCount++;
                if (ContainmentRatio(youWords, tWords) >= ContainmentThreshold)
                {
                    return true;
                }
                if (overlappingCount == 1)
                {
                    combinedThem = new List<string>(tWords);
                }
                else
                {
                    combinedThem.AddRange(tWords);
                }
            }

            if (overlappingCount > 1 && combinedThem != null)
            {
                return ContainmentRatio(youWords, combinedThem.ToArray()) >= ContainmentThreshold;
            }
            return false;
        }

        // Exact ordered containment ratio: LCS(needle, haystack) / needle.Length.
        public static double ContainmentRatio(string[] needle, string[] haystack)
        {
            if (needle == null || needle.Length == 0) return 0.0;
            if (haystack == null || haystack.Length == 0) return 0.0;
            int m = needle.Length;
            int n = haystack.Length;
            int[] prev = new int[n + 1];
            int[] curr = new int[n + 1];
            for (int i = 1; i <= m; i++)
            {
                string a = needle[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    if (a == haystack[j - 1])
                    {
                        curr[j] = prev[j - 1] + 1;
                    }
                    else
                    {
                        curr[j] = prev[j] >= curr[j - 1] ? prev[j] : curr[j - 1];
                    }
                }
                int[] swap = prev;
                prev = curr;
                curr = swap;
                Array.Clear(curr, 0, curr.Length);
            }
            return (double)prev[n] / (double)m;
        }

        public static string[] NormalizeWords(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new string[0];
            StringBuilder sb = new StringBuilder(text.Length);
            string lower = text.ToLowerInvariant();
            for (int i = 0; i < lower.Length; i++)
            {
                char c = lower[i];
                if (char.IsLetterOrDigit(c) || c == '\'') sb.Append(c);
                else sb.Append(' ');
            }
            return sb.ToString().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }
    }

    public static class MeetingExporter
    {
        public static List<TranscriptSegment> PrepareSegments(IList<TranscriptSegment> rawSegments, bool echoDedup)
        {
            List<TranscriptSegment> sorted = new List<TranscriptSegment>();
            if (rawSegments != null)
            {
                for (int i = 0; i < rawSegments.Count; i++)
                {
                    TranscriptSegment s = rawSegments[i];
                    if (s != null && !string.IsNullOrWhiteSpace(s.Text)) sorted.Add(s);
                }
            }
            sorted.Sort(delegate(TranscriptSegment a, TranscriptSegment b)
            {
                int cmp = a.StartMs.CompareTo(b.StartMs);
                if (cmp != 0) return cmp;
                cmp = a.EndMs.CompareTo(b.EndMs);
                if (cmp != 0) return cmp;
                return string.Compare(a.Track, b.Track, StringComparison.OrdinalIgnoreCase);
            });
            return EchoDeduplicator.Filter(sorted, echoDedup);
        }

        public static void WriteAll(string folder, MeetingManifest manifest, IList<TranscriptSegment> rawSegments, bool echoDedup)
        {
            List<TranscriptSegment> finalSegments = PrepareSegments(rawSegments, echoDedup);
            JsonUtil.WriteAtomicUtf8(Path.Combine(folder, MeetingPaths.MarkdownName), RenderMarkdown(manifest, finalSegments));
            JsonUtil.WriteAtomicUtf8(Path.Combine(folder, MeetingPaths.SrtName), RenderSrt(finalSegments));
            JsonUtil.WriteAtomicUtf8(Path.Combine(folder, MeetingPaths.VttName), RenderVtt(finalSegments));
        }

        public static string RenderMarkdown(MeetingManifest manifest, IList<TranscriptSegment> segments)
        {
            StringBuilder sb = new StringBuilder(1024);
            string title = manifest != null && !string.IsNullOrWhiteSpace(manifest.Title)
                ? manifest.Title.Trim()
                : "Meeting";
            sb.Append("# ").AppendLine(EscapeMarkdown(title));
            sb.AppendLine();
            if (manifest != null)
            {
                if (manifest.StartUtc != DateTime.MinValue)
                {
                    sb.Append("- **Date:** ")
                      .AppendLine(manifest.StartUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                }
                sb.Append("- **Duration:** ").AppendLine(FormatHms(manifest.DurationMs));
                if (!string.IsNullOrEmpty(manifest.Status))
                {
                    string statusLabel = manifest.Status == MeetingManifest.StatusInterrupted
                        ? "Interrupted (recovered)"
                        : (manifest.Status == MeetingManifest.StatusFinished ? "Finished" : manifest.Status);
                    sb.Append("- **Status:** ").AppendLine(statusLabel);
                }
                if (!string.IsNullOrEmpty(manifest.Model))
                {
                    sb.Append("- **Model:** ").AppendLine(EscapeMarkdown(manifest.Model));
                }
                sb.AppendLine();
            }

            sb.AppendLine("## Transcript");
            sb.AppendLine();
            if (segments == null || segments.Count == 0)
            {
                sb.AppendLine("_No speech was transcribed._");
            }
            else
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || string.IsNullOrWhiteSpace(seg.Text)) continue;
                    string speaker = NormalizeSpeaker(seg.Track);
                    sb.Append("**").Append(speaker).Append("** \u00B7 ")
                      .Append(FormatHms(seg.StartMs))
                      .Append(" \u2014 ")
                      .AppendLine(EscapeMarkdown(CollapseWhitespace(seg.Text)));
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        public static string RenderSrt(IList<TranscriptSegment> segments)
        {
            StringBuilder sb = new StringBuilder(1024);
            int index = 1;
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || string.IsNullOrWhiteSpace(seg.Text)) continue;
                    long startMs = seg.StartMs < 0 ? 0 : seg.StartMs;
                    long endMs = seg.EndMs > startMs ? seg.EndMs : startMs + 500;
                    string speaker = NormalizeSpeaker(seg.Track);
                    string text = EscapeSrt(CollapseWhitespace(seg.Text));
                    sb.Append(index.ToString(CultureInfo.InvariantCulture)).AppendLine();
                    sb.Append(FormatSrtTime(startMs)).Append(" --> ").AppendLine(FormatSrtTime(endMs));
                    sb.Append(speaker).Append(": ").AppendLine(text);
                    sb.AppendLine();
                    index++;
                }
            }
            return sb.ToString();
        }

        public static string RenderVtt(IList<TranscriptSegment> segments)
        {
            StringBuilder sb = new StringBuilder(1024);
            sb.AppendLine("WEBVTT");
            sb.AppendLine();
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || string.IsNullOrWhiteSpace(seg.Text)) continue;
                    long startMs = seg.StartMs < 0 ? 0 : seg.StartMs;
                    long endMs = seg.EndMs > startMs ? seg.EndMs : startMs + 500;
                    string speaker = NormalizeSpeaker(seg.Track);
                    string text = EscapeVtt(CollapseWhitespace(seg.Text));
                    sb.Append(FormatVttTime(startMs)).Append(" --> ").AppendLine(FormatVttTime(endMs));
                    sb.Append("<v ").Append(speaker).Append('>').AppendLine(text);
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        // Drops up to 3 leading words from nextText that duplicate the tail of previousText
        // (caused by 0.25 s chunk read padding across contiguous chunks on the same track).
        public static string TrimOverlapPrefix(string previousText, string nextText)
        {
            string prev = (previousText ?? "").Trim();
            string next = (nextText ?? "").Trim();
            if (prev.Length == 0 || next.Length == 0) return next;
            string[] left = prev.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string[] right = next.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int drop = 0;
            int maxK = Math.Min(3, Math.Min(left.Length, right.Length));
            for (int k = maxK; k >= 1; k--)
            {
                bool match = true;
                for (int i = 0; i < k; i++)
                {
                    string a = NormalizeSingleWord(left[left.Length - k + i]);
                    string b = NormalizeSingleWord(right[i]);
                    if (a.Length == 0 || a != b) { match = false; break; }
                }
                if (match) { drop = k; break; }
            }
            if (drop == 0) return next;
            if (drop >= right.Length) return "";
            return string.Join(" ", right, drop, right.Length - drop);
        }

        public static string FormatHms(long ms)
        {
            if (ms < 0) ms = 0;
            long totalSeconds = ms / 1000L;
            long hours = totalSeconds / 3600L;
            long minutes = (totalSeconds % 3600L) / 60L;
            long seconds = totalSeconds % 60L;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}", hours, minutes, seconds);
        }

        public static string FormatSrtTime(long ms)
        {
            if (ms < 0) ms = 0;
            long hours = ms / 3600000L;
            long minutes = (ms % 3600000L) / 60000L;
            long seconds = (ms % 60000L) / 1000L;
            long millis = ms % 1000L;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00},{3:000}", hours, minutes, seconds, millis);
        }

        public static string FormatVttTime(long ms)
        {
            if (ms < 0) ms = 0;
            long hours = ms / 3600000L;
            long minutes = (ms % 3600000L) / 60000L;
            long seconds = (ms % 60000L) / 1000L;
            long millis = ms % 1000L;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:000}", hours, minutes, seconds, millis);
        }

        public static string EscapeMarkdown(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' || c == '*' || c == '_' || c == '`' || c == '[' || c == ']' || c == '<' || c == '>')
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        public static string EscapeSrt(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            // Escaping '<' and '>' also neutralizes any literal "-->" cue delimiter inside text.
            return text.Replace("<", "&lt;").Replace(">", "&gt;");
        }

        public static string EscapeVtt(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        private static string CollapseWhitespace(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            bool inWs = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ')
                {
                    if (!inWs && sb.Length > 0)
                    {
                        sb.Append(' ');
                        inWs = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    inWs = false;
                }
            }
            return sb.ToString().Trim();
        }

        private static string NormalizeSpeaker(string track)
        {
            if (string.Equals(track, "Them", StringComparison.OrdinalIgnoreCase)) return "Them";
            return "You";
        }

        private static string NormalizeSingleWord(string word)
        {
            StringBuilder sb = new StringBuilder(word.Length);
            string lower = word.ToLowerInvariant();
            for (int i = 0; i < lower.Length; i++)
            {
                char c = lower[i];
                if (char.IsLetterOrDigit(c) || c == '\'') sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
