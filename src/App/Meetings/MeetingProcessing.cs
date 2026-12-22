using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CrashSafeWavWriter = Murmur.App.Audio.CrashSafeWavWriter;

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

    // Runs a transcription attempt and repeats it once, in place, when the failure is transient,
    // so a passing engine fault does not leave a hole in the meeting transcript.
    public static class MeetingRetry
    {
        public static T Once<T>(Func<T> attempt, Func<T, bool> isTransientFailure)
        {
            T result = attempt();
            return isTransientFailure(result) ? attempt() : result;
        }
    }

    // Streaming energy/VAD chunker for a single 16 kHz mono s16 track.
    // Buffers zero PCM samples in RAM — only 100 ms frame RMS energies (<= 300 floats).
    // Pieces are as long as the engine takes in one go (30 s), because it punctuates better with more context. They end
    // at long silences, or in the middle of the longest quiet stretch near the cap, with 0.25 s read padding.
    public sealed class MeetingChunker
    {
        public const int SampleRate = CrashSafeWavWriter.SampleRate;
        public const int FrameSamples = 1600;       // 100 ms
        public const float DefaultSpeechRms = 0.008f; // ~-42 dBFS; this loud is speech over any background
        public const int PaddingFrames = 3;         // 0.3 s lead-in / padding
        public const int MinUtteranceFrames = 4;    // 0.4 s minimum speech segment
        public const int LongPauseFrames = 60;      // 6 s of silence ends a piece
        public const int HardMaxFrames = 300;       // 30 s
        public const int SearchBackFrames = 150;    // 15 s before the cap in which the cut is looked for
        public const float MinSpeechRms = 0.0012f;  // ~-58 dBFS
        public const float FloorFactor = 3f;        // speech is this much louder than the background
        internal const int ReadPaddingSamples = 4000; // 0.25 s read padding

        private readonly string track;
        private readonly float speechThreshold;
        private readonly List<float> chunkEnergies = new List<float>(HardMaxFrames + 8);
        private readonly int originSamples; // sub-frame part of a resume offset; 0 for live capture
        private long totalSamplesSeen;
        private long currentFrameSumSq;
        private int currentFrameCount;

        private float noiseFloor = DefaultSpeechRms;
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
            if (initialSampleOffset > 0)
            {
                // Resuming a partly transcribed track: the audio before the offset is already in
                // the transcript, so treat it as an emitted chunk ending exactly at the offset.
                this.originSamples = (int)(initialSampleOffset % FrameSamples);
                this.lastEmittedEndFrame = initialSampleOffset / FrameSamples;
            }
        }

        public long SpeechFramesTotal { get { return speechFramesTotal; } }
        public long TotalSamplesSeen { get { return totalSamplesSeen; } }

        public List<MeetingChunkSpec> Feed(short[] samples, int offset, int count)
        {
            List<MeetingChunkSpec> emitted = null;
            if (samples == null || count <= 0) return emitted;
            const double Inv32768Sq = 1.0 / (32768.0 * 32768.0);
            int i = offset;
            int end = offset + count;
            while (i < end)
            {
                int take = FrameSamples - currentFrameCount;
                int avail = end - i;
                if (take > avail) take = avail;
                int chunkEnd = i + take;
                long sum = currentFrameSumSq;
                for (int j = i; j < chunkEnd; j++)
                {
                    long s = samples[j];
                    sum += s * s;
                }
                currentFrameSumSq = sum;
                currentFrameCount += take;
                totalSamplesSeen += take;
                i = chunkEnd;

                if (currentFrameCount >= FrameSamples)
                {
                    float rms = (float)Math.Sqrt((double)currentFrameSumSq * Inv32768Sq / (double)currentFrameCount);
                    currentFrameSumSq = 0;
                    currentFrameCount = 0;
                    long frameIndex = ((totalSamplesSeen - originSamples) / FrameSamples) - 1;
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
                const double Inv32768Sq = 1.0 / (32768.0 * 32768.0);
                float rms = (float)Math.Sqrt((double)currentFrameSumSq * Inv32768Sq / (double)currentFrameCount);
                currentFrameSumSq = 0;
                currentFrameCount = 0;
                long frameIndex = (totalSamplesSeen - originSamples) / FrameSamples;
                if (inSpeech)
                {
                    chunkEnergies.Add(rms);
                }
                else if (rms >= Threshold())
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

        private float Threshold()
        {
            return Math.Max(MinSpeechRms, Math.Min(speechThreshold, noiseFloor * FloorFactor));
        }

        private MeetingChunkSpec ProcessFrame(long frameIndex, float rms)
        {
            noiseFloor = Math.Max(MinSpeechRms / FloorFactor, Math.Min(rms, noiseFloor * 1.01f));
            bool isSpeech = rms >= Threshold();
            if (rms >= speechThreshold) speechFramesTotal++;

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

            if (trailingSilentFrames >= LongPauseFrames)
            {
                return EmitAndReset(durationFrames - trailingSilentFrames + 5);
            }

            // Hard cap (30 s): split in the last 15 s.
            if (durationFrames >= HardMaxFrames)
            {
                int cutCount = FindCut(durationFrames - SearchBackFrames);
                long cutEndFrame = chunkStartFrame + cutCount;
                MeetingChunkSpec spec = BuildChunk(chunkStartFrame, cutEndFrame, totalSamplesSeen);

                // Carry any frames after the cut into the next chunk (in-place, zero alloc).
                int remaining = durationFrames - cutCount;
                bool anySpeechRemaining = false;
                if (remaining > 0)
                {
                    int tailSilent = 0;
                    for (int i = cutCount; i < durationFrames; i++)
                    {
                        float e = chunkEnergies[i];
                        if (e >= Threshold())
                        {
                            anySpeechRemaining = true;
                            tailSilent = 0;
                        }
                        else
                        {
                            tailSilent++;
                        }
                    }
                    if (anySpeechRemaining)
                    {
                        for (int i = 0; i < remaining; i++)
                        {
                            chunkEnergies[i] = chunkEnergies[cutCount + i];
                        }
                        chunkEnergies.RemoveRange(remaining, cutCount);
                        chunkStartFrame = cutEndFrame;
                        trailingSilentFrames = tailSilent;
                    }
                    else
                    {
                        chunkEnergies.Clear();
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

        // Frames before the middle of the longest quiet stretch from the given frame on, or before the end of the
        // quietest frame when there is none of 0.2 s.
        private int FindCut(int from)
        {
            List<float> sorted = chunkEnergies.GetRange(from, chunkEnergies.Count - from);
            sorted.Sort();
            float quiet = Math.Max(Threshold(), sorted[sorted.Count * 3 / 4] * 0.22f);
            int best = -1, bestLength = 2, start = -1, lowest = from;
            for (int i = from; i <= chunkEnergies.Count; i++)
            {
                if (i < chunkEnergies.Count && chunkEnergies[i] < chunkEnergies[lowest]) lowest = i;
                if (i < chunkEnergies.Count && chunkEnergies[i] < quiet) { if (start < 0) start = i; continue; }
                if (start >= 0 && i - start >= bestLength) { bestLength = i - start; best = start + bestLength / 2; }
                start = -1;
            }
            return best > 0 ? best : lowest + 1;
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
            long coreStart = startFrame * FrameSamples + originSamples;
            long coreEnd = Math.Min(availableSamples, endFrame * FrameSamples + originSamples);
            if (coreEnd <= coreStart) coreEnd = Math.Min(availableSamples, coreStart + FrameSamples);
            long readStart = Math.Max(0, coreStart - ReadPaddingSamples);
            long readEnd = Math.Min(availableSamples, coreEnd + ReadPaddingSamples);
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

    // Pieces are long, because the engine punctuates better with more context. The transcript shows them as shorter
    // lines: a new one after a pause, and after a sentence once the line is long enough.
    internal static class TranscriptLines
    {
        internal const int PauseMs = 1500;
        internal const int LongLineMs = 6000;

        internal static List<TranscriptSegment> Split(TranscriptSegment piece, TranscriptWord[] spoken, long offsetMs, bool keepWords)
        {
            var lines = new List<TranscriptSegment>();
            TranscriptWord[] words = DiarizationAssignment.AlignWords(piece, spoken, offsetMs);
            int first = 0, textStart = 0;
            long startMs = piece.StartMs;
            for (int i = 1; words != null && i < words.Length; i++)
            {
                TranscriptWord before = words[i - 1], next = words[i];
                int wordEnd = before.TextOffset + before.Text.Length;
                string between = piece.Text.Substring(wordEnd, next.TextOffset - wordEnd);
                int space = between.LastIndexOf(' ');
                if (space < 0 || next.StartMs <= startMs || between.Any(char.IsLetterOrDigit)) continue;
                bool sentenceEnd = between.IndexOfAny(SentenceEnds) >= 0;
                if (next.StartMs - before.EndMs < PauseMs && !(sentenceEnd && before.EndMs - startMs >= LongLineMs)) continue;
                int cut = wordEnd + space + 1;
                Add(lines, piece, words, first, i, textStart, cut, startMs, Math.Min(before.EndMs, next.StartMs), keepWords);
                first = i;
                textStart = cut;
                startMs = next.StartMs;
            }
            Add(lines, piece, words, first, words == null ? 0 : words.Length, textStart, piece.Text.Length, startMs, piece.EndMs, keepWords);
            return lines;
        }

        private static readonly char[] SentenceEnds = { '.', '?', '!' };

        private static void Add(List<TranscriptSegment> lines, TranscriptSegment piece, TranscriptWord[] words, int first, int end,
            int textStart, int textEnd, long startMs, long endMs, bool keepWords)
        {
            var line = new TranscriptSegment(piece.Track, startMs, endMs, piece.Text.Substring(textStart, textEnd - textStart).TrimEnd());
            if (keepWords && words != null)
            {
                line.Words = new TranscriptWord[end - first];
                for (int i = first; i < end; i++)
                    line.Words[i - first] = new TranscriptWord { StartMs = words[i].StartMs, EndMs = Math.Min(words[i].EndMs, endMs), TextOffset = words[i].TextOffset - textStart };
            }
            lines.Add(line);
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

        private struct ThemEntry
        {
            public TranscriptSegment Segment;
            public string[] Tokens;
        }

        public static List<TranscriptSegment> Filter(IList<TranscriptSegment> segments, bool enabled)
        {
            List<TranscriptSegment> output = new List<TranscriptSegment>(segments == null ? 0 : segments.Count);
            if (segments == null || segments.Count == 0) return output;
            if (!enabled)
            {
                output.AddRange(segments);
                return output;
            }

            // Pre-tokenize Them segments once and index by StartMs with prefix max EndMs for O(log M) overlap lookup.
            List<ThemEntry> themList = new List<ThemEntry>();
            List<string> tokenScratch = new List<string>(32);
            StringBuilder wordBuf = new StringBuilder(32);
            bool alreadySorted = true;
            long prevStart = long.MinValue;
            for (int i = 0; i < segments.Count; i++)
            {
                TranscriptSegment seg = segments[i];
                if (seg != null && string.Equals(seg.Track, "Them", StringComparison.OrdinalIgnoreCase))
                {
                    ThemEntry entry;
                    entry.Segment = seg;
                    entry.Tokens = NormalizeWordsCore(seg.Text, tokenScratch, wordBuf);
                    if (seg.StartMs < prevStart) alreadySorted = false;
                    prevStart = seg.StartMs;
                    themList.Add(entry);
                }
            }
            if (!alreadySorted && themList.Count > 1)
            {
                themList.Sort(delegate(ThemEntry a, ThemEntry b) { return a.Segment.StartMs.CompareTo(b.Segment.StartMs); });
            }
            long[] prefixMaxEnd = new long[themList.Count];
            long runningMax = long.MinValue;
            for (int i = 0; i < themList.Count; i++)
            {
                long e = themList[i].Segment.EndMs;
                if (e > runningMax) runningMax = e;
                prefixMaxEnd[i] = runningMax;
            }

            int[] lcsPrev = new int[64];
            int[] lcsCurr = new int[64];
            List<string> combinedThem = new List<string>(64);

            for (int i = 0; i < segments.Count; i++)
            {
                TranscriptSegment seg = segments[i];
                if (seg == null) continue;
                if (!string.Equals(seg.Track, "You", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(seg);
                    continue;
                }

                string[] youWords = NormalizeWordsCore(seg.Text, tokenScratch, wordBuf);
                if (youWords.Length < MinWordsForDrop)
                {
                    output.Add(seg);
                    continue;
                }

                if (!IsEchoOfThem(seg, youWords, themList, prefixMaxEnd, combinedThem, ref lcsPrev, ref lcsCurr))
                {
                    output.Add(seg);
                }
            }

            return output;
        }

        private static bool IsEchoOfThem(
            TranscriptSegment youSeg,
            string[] youWords,
            List<ThemEntry> themList,
            long[] prefixMaxEnd,
            List<string> combinedThem,
            ref int[] lcsPrev,
            ref int[] lcsCurr)
        {
            int count = themList.Count;
            if (count == 0) return false;
            long winStart = youSeg.StartMs - OverlapWindowMs;
            long winEnd = youSeg.EndMs + OverlapWindowMs;

            // Binary search for the rightmost Them segment with StartMs <= winEnd.
            int lo = 0;
            int hi = count - 1;
            int right = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (themList[mid].Segment.StartMs <= winEnd)
                {
                    right = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            if (right < 0 || prefixMaxEnd[right] < winStart) return false;

            // Find the leftmost index where prefixMaxEnd[idx] >= winStart so overlapping segments stay in chronological order.
            int left = right;
            while (left > 0 && prefixMaxEnd[left - 1] >= winStart) left--;

            combinedThem.Clear();
            int overlappingCount = 0;

            for (int j = left; j <= right; j++)
            {
                TranscriptSegment them = themList[j].Segment;
                if (them.EndMs < winStart) continue;
                string[] tWords = themList[j].Tokens;
                if (tWords.Length == 0) continue;

                overlappingCount++;
                if (ContainmentRatioCore(youWords, tWords, tWords.Length, ref lcsPrev, ref lcsCurr) >= ContainmentThreshold)
                {
                    return true;
                }
                combinedThem.AddRange(tWords);
            }

            if (overlappingCount > 1 && combinedThem.Count > 0)
            {
                return ContainmentRatioList(youWords, combinedThem, ref lcsPrev, ref lcsCurr) >= ContainmentThreshold;
            }
            return false;
        }

        // Exact ordered containment ratio: LCS(needle, haystack) / needle.Length.
        public static double ContainmentRatio(string[] needle, string[] haystack)
        {
            if (needle == null || needle.Length == 0) return 0.0;
            if (haystack == null || haystack.Length == 0) return 0.0;
            int[] prev = new int[haystack.Length + 1];
            int[] curr = new int[haystack.Length + 1];
            return ContainmentRatioCore(needle, haystack, haystack.Length, ref prev, ref curr);
        }

        private static double ContainmentRatioCore(string[] needle, string[] haystack, int n, ref int[] prev, ref int[] curr)
        {
            int m = needle.Length;
            if (m == 0 || n == 0) return 0.0;
            int needed = n + 1;
            if (prev.Length < needed)
            {
                prev = new int[needed];
                curr = new int[needed];
            }
            else
            {
                Array.Clear(prev, 0, needed);
                Array.Clear(curr, 0, needed);
            }
            for (int i = 1; i <= m; i++)
            {
                string a = needle[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    if (string.Equals(a, haystack[j - 1], StringComparison.Ordinal))
                    {
                        curr[j] = prev[j - 1] + 1;
                    }
                    else
                    {
                        int up = prev[j];
                        int leftVal = curr[j - 1];
                        curr[j] = up >= leftVal ? up : leftVal;
                    }
                }
                int[] swap = prev;
                prev = curr;
                curr = swap;
                curr[0] = 0;
            }
            return (double)prev[n] / (double)m;
        }

        private static double ContainmentRatioList(string[] needle, List<string> haystack, ref int[] prev, ref int[] curr)
        {
            int m = needle.Length;
            int n = haystack.Count;
            if (m == 0 || n == 0) return 0.0;
            int needed = n + 1;
            if (prev.Length < needed)
            {
                prev = new int[needed];
                curr = new int[needed];
            }
            else
            {
                Array.Clear(prev, 0, needed);
                Array.Clear(curr, 0, needed);
            }
            for (int i = 1; i <= m; i++)
            {
                string a = needle[i - 1];
                for (int j = 1; j <= n; j++)
                {
                    if (string.Equals(a, haystack[j - 1], StringComparison.Ordinal))
                    {
                        curr[j] = prev[j - 1] + 1;
                    }
                    else
                    {
                        int up = prev[j];
                        int leftVal = curr[j - 1];
                        curr[j] = up >= leftVal ? up : leftVal;
                    }
                }
                int[] swap = prev;
                prev = curr;
                curr = swap;
                curr[0] = 0;
            }
            return (double)prev[n] / (double)m;
        }

        private static readonly string[] EmptyWords = new string[0];

        public static string[] NormalizeWords(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return EmptyWords;
            return NormalizeWordsCore(text, new List<string>(16), new StringBuilder(32));
        }

        private static string[] NormalizeWordsCore(string text, List<string> words, StringBuilder word)
        {
            if (string.IsNullOrWhiteSpace(text)) return EmptyWords;
            words.Clear();
            word.Length = 0;
            int len = text.Length;
            for (int i = 0; i < len; i++)
            {
                char c = text[i];
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '\'')
                {
                    word.Append(c);
                }
                else if (c >= 'A' && c <= 'Z')
                {
                    word.Append((char)(c + 32));
                }
                else if (c >= 0x80 && char.IsLetterOrDigit(c))
                {
                    word.Append(char.ToLowerInvariant(c));
                }
                else if (word.Length > 0)
                {
                    words.Add(word.ToString());
                    word.Length = 0;
                }
            }
            if (word.Length > 0) words.Add(word.ToString());
            return words.Count == 0 ? EmptyWords : words.ToArray();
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

        internal const string NotTranscribedText = "[Part of the recording could not be transcribed]";

        // Shows each part that could not be transcribed at its place in the exports. Parts of one track
        // with nothing transcribed between them share one line.
        internal static List<TranscriptSegment> WithNotTranscribed(MeetingManifest manifest, List<TranscriptSegment> segments)
        {
            if (manifest == null || manifest.Gaps == null) return segments;
            List<TranscriptSegment> all = new List<TranscriptSegment>(segments);
            foreach (MeetingGap gap in manifest.Gaps)
                if (gap.IsNotTranscribed) all.Add(new TranscriptSegment(gap.Track, gap.StartMs, gap.EndMs, NotTranscribedText));
            if (all.Count == segments.Count) return segments;
            all = PrepareSegments(all, false);
            Dictionary<string, TranscriptSegment> last = new Dictionary<string, TranscriptSegment>(StringComparer.OrdinalIgnoreCase);
            List<TranscriptSegment> output = new List<TranscriptSegment>(all.Count);
            foreach (TranscriptSegment segment in all)
            {
                TranscriptSegment before;
                string track = segment.Track ?? "";
                if (segment.Text == NotTranscribedText && last.TryGetValue(track, out before) && before.Text == NotTranscribedText)
                {
                    before.EndMs = Math.Max(before.EndMs, segment.EndMs);
                    continue;
                }
                last[track] = segment;
                output.Add(segment);
            }
            return output;
        }

        public static void WriteAll(string folder, MeetingManifest manifest, IList<TranscriptSegment> rawSegments, bool echoDedup)
        {
            List<TranscriptSegment> finalSegments = WithNotTranscribed(manifest, PrepareSegments(rawSegments, echoDedup));
            JsonUtil.WriteAtomicUtf8(Path.Combine(folder, MeetingPaths.MarkdownName), RenderMarkdown(manifest, finalSegments));
            JsonUtil.WriteAtomicUtf8(Path.Combine(folder, MeetingPaths.SrtName), RenderSrt(finalSegments));
            JsonUtil.WriteAtomicUtf8(Path.Combine(folder, MeetingPaths.VttName), RenderVtt(finalSegments));
        }

        public static string RenderMarkdown(MeetingManifest manifest, IList<TranscriptSegment> segments)
        {
            int cap = segments == null ? 1024 : Math.Max(1024, segments.Count * 160 + 256);
            StringBuilder sb = new StringBuilder(cap);
            string title = manifest != null && !string.IsNullOrWhiteSpace(manifest.Title)
                ? manifest.Title.Trim()
                : "Meeting";
            sb.Append("# ");
            AppendEscapedMarkdown(sb, title);
            sb.AppendLine();
            sb.AppendLine();
            if (manifest != null)
            {
                if (manifest.StartUtc != DateTime.MinValue)
                {
                    sb.Append("- **Date:** ")
                      .AppendLine(manifest.StartUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                }
                sb.Append("- **Duration:** ");
                AppendHms(sb, manifest.DurationMs);
                sb.AppendLine();
                if (!string.IsNullOrEmpty(manifest.Status))
                {
                    string statusLabel = manifest.Status == MeetingManifest.StatusInterrupted
                        ? "Interrupted (recovered)"
                        : (manifest.Status == MeetingManifest.StatusFinished ? "Finished" : manifest.Status);
                    sb.Append("- **Status:** ").AppendLine(statusLabel);
                }
                if (!string.IsNullOrEmpty(manifest.Model))
                {
                    sb.Append("- **Model:** ");
                    AppendEscapedMarkdown(sb, manifest.Model);
                    sb.AppendLine();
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
                    string label = DiarizationAssignment.SpeakerLabel(seg);
                    sb.Append("**").Append(label ?? NormalizeSpeaker(seg.Track));
                    if (label != null) sb.Append(':');
                    sb.Append("** \u00B7 ");
                    AppendHms(sb, seg.StartMs);
                    sb.Append(" \u2014 ");
                    AppendCollapsedEscapedMarkdown(sb, seg.Text);
                    sb.AppendLine();
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }

        public static string RenderSrt(IList<TranscriptSegment> segments)
        {
            int cap = segments == null ? 1024 : Math.Max(1024, segments.Count * 180);
            StringBuilder sb = new StringBuilder(cap);
            int index = 1;
            if (segments != null)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    TranscriptSegment seg = segments[i];
                    if (seg == null || string.IsNullOrWhiteSpace(seg.Text)) continue;
                    long startMs = seg.StartMs < 0 ? 0 : seg.StartMs;
                    long endMs = seg.EndMs > startMs ? seg.EndMs : startMs + 500;
                    string speaker = DiarizationAssignment.SpeakerLabel(seg) ?? NormalizeSpeaker(seg.Track);
                    sb.Append(index).AppendLine();
                    AppendSrtTime(sb, startMs);
                    sb.Append(" --> ");
                    AppendSrtTime(sb, endMs);
                    sb.AppendLine();
                    sb.Append(speaker).Append(": ");
                    AppendCollapsedEscapedSrt(sb, seg.Text);
                    sb.AppendLine();
                    sb.AppendLine();
                    index++;
                }
            }
            return sb.ToString();
        }

        public static string RenderVtt(IList<TranscriptSegment> segments)
        {
            int cap = segments == null ? 1024 : Math.Max(1024, segments.Count * 180);
            StringBuilder sb = new StringBuilder(cap);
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
                    string label = DiarizationAssignment.SpeakerLabel(seg);
                    string speaker = label ?? NormalizeSpeaker(seg.Track);
                    AppendVttTime(sb, startMs);
                    sb.Append(" --> ");
                    AppendVttTime(sb, endMs);
                    sb.AppendLine();
                    sb.Append("<v ").Append(speaker).Append('>');
                    if (label != null) sb.Append(label).Append(": ");
                    AppendCollapsedEscapedVtt(sb, seg.Text);
                    sb.AppendLine();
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
            StringBuilder sb = new StringBuilder(10);
            AppendHms(sb, ms);
            return sb.ToString();
        }

        public static string FormatSrtTime(long ms)
        {
            StringBuilder sb = new StringBuilder(12);
            AppendSrtTime(sb, ms);
            return sb.ToString();
        }

        public static string FormatVttTime(long ms)
        {
            StringBuilder sb = new StringBuilder(12);
            AppendVttTime(sb, ms);
            return sb.ToString();
        }

        private static void AppendTwoDigits(StringBuilder sb, long v)
        {
            if (v >= 100)
            {
                sb.Append(v);
                return;
            }
            sb.Append((char)('0' + (v / 10)));
            sb.Append((char)('0' + (v % 10)));
        }

        private static void AppendThreeDigits(StringBuilder sb, long v)
        {
            sb.Append((char)('0' + (v / 100)));
            sb.Append((char)('0' + ((v / 10) % 10)));
            sb.Append((char)('0' + (v % 10)));
        }

        private static void AppendHms(StringBuilder sb, long ms)
        {
            if (ms < 0) ms = 0;
            long totalSeconds = ms / 1000L;
            AppendTwoDigits(sb, totalSeconds / 3600L);
            sb.Append(':');
            AppendTwoDigits(sb, (totalSeconds % 3600L) / 60L);
            sb.Append(':');
            AppendTwoDigits(sb, totalSeconds % 60L);
        }

        private static void AppendSrtTime(StringBuilder sb, long ms)
        {
            if (ms < 0) ms = 0;
            AppendTwoDigits(sb, ms / 3600000L);
            sb.Append(':');
            AppendTwoDigits(sb, (ms % 3600000L) / 60000L);
            sb.Append(':');
            AppendTwoDigits(sb, (ms % 60000L) / 1000L);
            sb.Append(',');
            AppendThreeDigits(sb, ms % 1000L);
        }

        private static void AppendVttTime(StringBuilder sb, long ms)
        {
            if (ms < 0) ms = 0;
            AppendTwoDigits(sb, ms / 3600000L);
            sb.Append(':');
            AppendTwoDigits(sb, (ms % 3600000L) / 60000L);
            sb.Append(':');
            AppendTwoDigits(sb, (ms % 60000L) / 1000L);
            sb.Append('.');
            AppendThreeDigits(sb, ms % 1000L);
        }

        public static string EscapeMarkdown(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder(text.Length);
            AppendEscapedMarkdown(sb, text);
            return sb.ToString();
        }

        private static void AppendEscapedMarkdown(StringBuilder sb, string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\\' || c == '*' || c == '_' || c == '`' || c == '[' || c == ']' || c == '<' || c == '>')
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }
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

        private static void TrimBounds(string text, out int start, out int end)
        {
            start = 0;
            end = text.Length;
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        }

        private static void AppendCollapsedEscapedMarkdown(StringBuilder sb, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int start, end;
            TrimBounds(text, out start, out end);
            bool inWs = false;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ')
                {
                    if (!inWs) { sb.Append(' '); inWs = true; }
                }
                else
                {
                    if (c == '\\' || c == '*' || c == '_' || c == '`' || c == '[' || c == ']' || c == '<' || c == '>')
                    {
                        sb.Append('\\');
                    }
                    sb.Append(c);
                    inWs = false;
                }
            }
        }

        private static void AppendCollapsedEscapedSrt(StringBuilder sb, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int start, end;
            TrimBounds(text, out start, out end);
            bool inWs = false;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ')
                {
                    if (!inWs) { sb.Append(' '); inWs = true; }
                }
                else
                {
                    if (c == '<') sb.Append("&lt;");
                    else if (c == '>') sb.Append("&gt;");
                    else sb.Append(c);
                    inWs = false;
                }
            }
        }

        private static void AppendCollapsedEscapedVtt(StringBuilder sb, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int start, end;
            TrimBounds(text, out start, out end);
            bool inWs = false;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == ' ')
                {
                    if (!inWs) { sb.Append(' '); inWs = true; }
                }
                else
                {
                    if (c == '&') sb.Append("&amp;");
                    else if (c == '<') sb.Append("&lt;");
                    else if (c == '>') sb.Append("&gt;");
                    else sb.Append(c);
                    inWs = false;
                }
            }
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
