using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Local
{
    public sealed class AudioChunk
    {
        public int Start;       // first sample fed to the model (core start minus padding)
        public int Length;      // samples fed to the model
        public int CoreStart;   // the part this chunk "owns"; cores tile the input without gaps
        public int CoreEnd;
        public int SeamSilenceMs = -1; // measured quiet span around CoreEnd, or -1 when unknown
    }

    // Splits long audio at low-energy points. Every chunk (with its overlap padding) is at most
    // maxChunkSeconds long, and that limit can never exceed HardLimitSeconds.
    public static class AudioChunker
    {
        public const double HardLimitSeconds = 35.0;
        public const double DefaultMaxSeconds = 30.0;
        public const double DefaultPaddingSeconds = 0.25;

        public static List<AudioChunk> Plan(float[] pcm, int sampleRate, double maxChunkSeconds, double paddingSeconds)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            if (maxChunkSeconds <= 1.0 || maxChunkSeconds > HardLimitSeconds) throw new ArgumentOutOfRangeException("maxChunkSeconds");
            if (paddingSeconds < 0 || paddingSeconds > 1.0) throw new ArgumentOutOfRangeException("paddingSeconds");

            List<AudioChunk> chunks = new List<AudioChunk>();
            int position = 0;
            while (position < pcm.Length)
            {
                AudioChunk chunk = PlanCompletedChunk(pcm, position, sampleRate, maxChunkSeconds, paddingSeconds);
                chunks.Add(chunk);
                position = chunk.CoreEnd;
            }
            return chunks;
        }

        public static int FindQuietSplit(float[] pcm, int searchStart, int searchEnd, int sampleRate)
        {
            int silenceDurationMs;
            return FindQuietSplitWithSilence(pcm, searchStart, searchEnd, sampleRate, out silenceDurationMs);
        }

        // Prefer the middle of a sustained quiet run within the search audio. Otherwise use
        // the lowest-energy 100 ms window starting in [searchStart, searchEnd].
        public static int FindQuietSplitWithSilence(float[] pcm, int searchStart, int searchEnd, int sampleRate, out int silenceDurationMs)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            int window = Math.Max(1, sampleRate / 10);     // 100 ms energy window
            int hop = Math.Max(1, sampleRate / 50);        // 20 ms hop
            int lo = Math.Max(0, Math.Min(searchStart, pcm.Length));
            silenceDurationMs = 0;
            if (lo > pcm.Length - window) return lo + Math.Min(pcm.Length - lo, window / 2);
            int hi = Math.Max(lo, Math.Min(searchEnd, pcm.Length - window));
            int scanEnd = hi + window;
            int frameCount = (scanEnd - lo - 1) / hop + 1;
            double[] rms = new double[frameCount];
            for (int i = 0; i < rms.Length; i++)
            {
                int start = lo + i * hop;
                int count = Math.Min(hop, scanEnd - start);
                rms[i] = Math.Sqrt(SumSquares(pcm, start, count) / count);
            }
            double[] sorted = (double[])rms.Clone();
            Array.Sort(sorted);
            double threshold = Math.Max(0.008, Math.Min(0.035, sorted[(sorted.Length - 1) * 3 / 4] * 0.22));
            int longestStart = lo;
            int longestLength = 0;
            for (int i = 0; i < rms.Length;)
            {
                if (!(rms[i] <= threshold)) { i++; continue; }
                int runStart = lo + i * hop;
                while (i < rms.Length && rms[i] <= threshold) i++;
                int length = (int)Math.Min((long)scanEnd, lo + (long)i * hop) - runStart;
                if (length > longestLength) { longestStart = runStart; longestLength = length; }
            }
            int longestMs = (int)(longestLength * 1000L / sampleRate);
            if (longestMs >= 200)
            {
                silenceDurationMs = longestMs;
                return longestStart + longestLength / 2;
            }

            double best = Double.MaxValue;
            int bestStart = lo;
            for (int w = lo; w <= hi; w += hop)
            {
                double energy = SumSquares(pcm, w, window);
                if (energy < best) { best = energy; bestStart = w; }
            }
            int split = bestStart + window / 2;
            int frame = (split - lo) / hop;
            int first = frame;
            int after = frame;
            while (after < rms.Length && rms[after] <= threshold) after++;
            if (after > frame)
            {
                while (first > 0 && rms[first - 1] <= threshold) first--;
                int quietEnd = (int)Math.Min((long)scanEnd, lo + (long)after * hop);
                silenceDurationMs = (int)((quietEnd - (lo + first * hop)) * 1000L / sampleRate);
            }
            return split;
        }

        private static double SumSquares(float[] pcm, int start, int count)
        {
            double energy = 0;
            for (int i = start; i < start + count; i++) energy += (double)pcm[i] * pcm[i];
            return energy;
        }

        // Plans the single chunk whose core starts at startSample: the remainder fits in one
        // chunk (<= maxChunkSeconds including padding), or the core ends at a quiet
        // split in the search window before the maximum core length. Plan() chains these, so
        // background long-take caching gets byte-identical boundaries to a final transcription.
        public static AudioChunk PlanCompletedChunk(float[] pcm, int startSample, int sampleRate, double maxChunkSeconds, double paddingSeconds)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            if (maxChunkSeconds <= 1.0 || maxChunkSeconds > HardLimitSeconds) throw new ArgumentOutOfRangeException("maxChunkSeconds");
            if (paddingSeconds < 0 || paddingSeconds > 1.0) throw new ArgumentOutOfRangeException("paddingSeconds");
            if (startSample < 0 || startSample > pcm.Length) throw new ArgumentOutOfRangeException("startSample");

            int total = pcm.Length;
            int pad = (int)(paddingSeconds * sampleRate);
            int maxCore = Math.Max(1, (int)(maxChunkSeconds * sampleRate) - 2 * pad);
            int end;
            int silenceMs = -1;
            if (total - startSample <= maxCore) end = total;
            else
            {
                int searchBack = Math.Min((int)(5.0 * sampleRate), maxCore / 2);
                int window = Math.Max(1, sampleRate / 10);
                int searchStart = startSample + maxCore - searchBack;
                int searchEnd = startSample + maxCore - window;
                end = searchEnd >= searchStart
                    ? FindQuietSplitWithSilence(pcm, searchStart, searchEnd, sampleRate, out silenceMs)
                    : Math.Min(total, startSample + maxCore);
                if (end <= startSample) end = Math.Min(total, startSample + maxCore);
            }
            AudioChunk chunk = new AudioChunk();
            chunk.CoreStart = startSample;
            chunk.CoreEnd = end;
            chunk.SeamSilenceMs = silenceMs;
            chunk.Start = Math.Max(0, startSample - pad);
            chunk.Length = Math.Min(total, end + pad) - chunk.Start;
            return chunk;
        }
    }

    public static class TextJoin
    {
        public const int MaxOverlapWords = 3;

        private static readonly HashSet<string> Abbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Dr.", "Mr.", "Mrs.", "Ms.", "Mx.", "Prof.", "Sr.", "Jr.", "St.", "Mt.", "etc.", "vs.", "e.g.", "i.e."
        };

        private static readonly HashSet<string> IncompleteClauseWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "of", "to", "in", "on", "for", "with", "from", "at", "by", "the", "a", "an", "and", "but", "or",
            "so", "because", "that", "which", "when", "while", "if", "as", "than"
        };

        private static readonly HashSet<string> CalendarWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
            "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"
        };

        // Appends next to text, dropping up to MaxOverlapWords leading words of next that repeat
        // the trailing words of text (the overlap padding can make both chunks hear one word).
        public static string Join(string text, string next)
        {
            return Join(text, next, -1);
        }

        public static string Join(string previous, string next, int seamSilenceMs)
        {
            string text = (previous ?? "").Trim();
            next = (next ?? "").Trim();
            if (text.Length == 0) return next;
            if (next.Length == 0) return text;
            string[] left = Words(text);
            string[] right = Words(next);
            int drop = 0;
            for (int k = Math.Min(MaxOverlapWords, Math.Min(left.Length, right.Length)); k >= 1; k--)
            {
                bool same = true;
                for (int i = 0; i < k && same; i++)
                {
                    string a = Normalize(left[left.Length - k + i]);
                    same = a.Length > 0 && a == Normalize(right[i]);
                }
                if (same) { drop = k; break; }
            }
            if (drop == right.Length) return text;
            if (seamSilenceMs >= 0 && seamSilenceMs < 350)
            {
                string last = left[left.Length - 1];
                if (last.Length > 1 && last[last.Length - 1] == '.' && !IsAbbreviation(last))
                {
                    string stem = last.Substring(0, last.Length - 1);
                    // An internal dot can be part of a domain, version, abbreviation or ellipsis.
                    if (stem.IndexOf('.') < 0 && !Array.Exists(stem.ToCharArray(), Char.IsDigit))
                    {
                        string first = right[drop];
                        if (IsAsciiLower(first[0])) text = text.Substring(0, text.Length - 1);
                        else if (IncompleteClauseWords.Contains(stem) && IsOrdinaryCapitalizedWord(first))
                        {
                            text = text.Substring(0, text.Length - 1);
                            right[drop] = Char.ToLowerInvariant(first[0]) + first.Substring(1);
                        }
                    }
                }
            }
            StringBuilder builder = new StringBuilder(text);
            for (int i = drop; i < right.Length; i++) builder.Append(' ').Append(right[i]);
            return builder.ToString();
        }

        internal static bool IsAbbreviation(string word)
        {
            if (Abbreviations.Contains(word)) return true;
            if (word.Length < 4 || word.Length % 2 != 0) return false;
            for (int i = 0; i < word.Length; i += 2)
                if (!Char.IsLetter(word[i]) || word[i + 1] != '.') return false;
            return true;
        }

        private static bool IsOrdinaryCapitalizedWord(string word)
        {
            string letters = word.TrimEnd(',', '!', '?', ';', ':', '.');
            if (letters.Length < 2 || letters[0] < 'A' || letters[0] > 'Z' || CalendarWords.Contains(letters))
                return false;
            // A dot followed by other text (or more dots) may be code or an ellipsis.
            if (word.IndexOf('.') >= 0 && word.IndexOf('.') != word.Length - 1) return false;
            for (int i = 1; i < letters.Length; i++)
                if (!IsAsciiLower(letters[i])) return false;
            return true;
        }

        private static bool IsAsciiLower(char value)
        {
            return value >= 'a' && value <= 'z';
        }

        internal static string[] Words(string text)
        {
            return (text ?? "").Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        // Lowercase, punctuation stripped except apostrophes; separators become spaces elsewhere.
        internal static string Normalize(string word)
        {
            StringBuilder builder = new StringBuilder(word.Length);
            foreach (char c in word.ToLowerInvariant())
                if (Char.IsLetterOrDigit(c) || c == '\'') builder.Append(c);
            return builder.ToString();
        }
    }

    public sealed class RepetitionResult
    {
        public bool Suspect;
        public string Text;
        public string Detail;
    }

    // A 3+-word n-gram repeated 4+ times back to back marks a decoder loop. The text is cut after
    // the first copy of the loop.
    public static class RepetitionGuard
    {
        public const int MinGram = 3;
        public const int MinRepeats = 4;

        public static RepetitionResult Check(string text)
        {
            RepetitionResult result = new RepetitionResult();
            result.Text = text ?? "";
            string[] raw = TextJoin.Words(result.Text);
            string[] tokens = new string[raw.Length];
            for (int i = 0; i < raw.Length; i++) tokens[i] = TextJoin.Normalize(raw[i]);
            int total = tokens.Length;
            int maxN = Math.Min(20, total / MinRepeats);
            for (int i = 0; i < total; i++)
            {
                for (int n = MinGram; n <= maxN && i + MinRepeats * n <= total; n++)
                {
                    bool blank = false;
                    for (int k = 0; k < n; k++) if (tokens[i + k].Length == 0) blank = true;
                    if (blank) continue;
                    int reps = 1;
                    while (i + (reps + 1) * n <= total && Same(tokens, i, i + reps * n, n)) reps++;
                    if (reps < MinRepeats) continue;
                    result.Suspect = true;
                    result.Detail = String.Format(CultureInfo.InvariantCulture, "{0}-gram repeated {1}x at word {2}", n, reps, i);
                    result.Text = String.Join(" ", raw, 0, i + n);
                    return result;
                }
            }
            return result;
        }

        private static bool Same(string[] tokens, int a, int b, int n)
        {
            for (int k = 0; k < n; k++) if (tokens[a + k] != tokens[b + k]) return false;
            return true;
        }
    }

    public static class WordErrorRate
    {
        // Normalised WER: lowercase, punctuation stripped, separators (- / . : @ _) split words.
        public static double Compute(string reference, string hypothesis)
        {
            string[] r = Tokens(reference);
            string[] h = Tokens(hypothesis);
            if (r.Length == 0) return h.Length == 0 ? 0.0 : 1.0;
            int[] previous = new int[h.Length + 1];
            int[] current = new int[h.Length + 1];
            for (int j = 0; j <= h.Length; j++) previous[j] = j;
            for (int i = 1; i <= r.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= h.Length; j++)
                {
                    int cost = r[i - 1] == h[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
                }
                int[] swap = previous; previous = current; current = swap;
            }
            return (double)previous[h.Length] / r.Length;
        }

        internal static string[] Tokens(string text)
        {
            StringBuilder builder = new StringBuilder();
            string lower = (text ?? "").ToLowerInvariant();
            for (int i = 0; i < lower.Length; i++)
            {
                char c = lower[i];
                bool thousands = c == ',' && i > 0 && i + 1 < lower.Length && Char.IsDigit(lower[i - 1]) && Char.IsDigit(lower[i + 1]);
                if (Char.IsLetterOrDigit(c) || c == '\'') builder.Append(c);
                else if (!thousands) builder.Append(' ');
            }
            return builder.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }
    }

    public static class WavReader
    {
        // Reads a 16 kHz mono 16-bit PCM WAV. maxSeconds <= 0 reads everything.
        public static float[] Read16kMono(string path, double maxSeconds)
        {
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (BinaryReader reader = new BinaryReader(stream))
            {
                if (new string(reader.ReadChars(4)) != "RIFF") throw new InvalidDataException("Not a RIFF file.");
                reader.ReadUInt32();
                if (new string(reader.ReadChars(4)) != "WAVE") throw new InvalidDataException("Not a WAVE file.");
                bool format = false;
                while (stream.Position + 8 <= stream.Length)
                {
                    string id = new string(reader.ReadChars(4));
                    uint size = reader.ReadUInt32();
                    if (id == "fmt ")
                    {
                        int tag = reader.ReadUInt16();
                        int channels = reader.ReadUInt16();
                        int rate = reader.ReadInt32();
                        reader.ReadInt32();
                        reader.ReadUInt16();
                        int bits = reader.ReadUInt16();
                        if ((tag != 1 && tag != 0xFFFE) || channels != 1 || rate != 16000 || bits != 16)
                            throw new InvalidDataException("Only 16 kHz mono 16-bit PCM WAV is supported.");
                        stream.Position += size - 16 + (size & 1);
                        format = true;
                    }
                    else if (id == "data")
                    {
                        if (!format) throw new InvalidDataException("WAV data before format.");
                        long count = Math.Min(size, stream.Length - stream.Position) / 2;
                        if (maxSeconds > 0) count = Math.Min(count, (long)(maxSeconds * 16000));
                        byte[] bytes = reader.ReadBytes((int)(count * 2));
                        float[] samples = new float[bytes.Length / 2];
                        for (int i = 0; i < samples.Length; i++) samples[i] = (short)(bytes[i * 2] | (bytes[i * 2 + 1] << 8)) / 32768f;
                        return samples;
                    }
                    else stream.Position += size + (size & 1);
                }
                throw new InvalidDataException("WAV has no data chunk.");
            }
        }
    }
}
