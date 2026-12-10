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

            int total = pcm.Length;
            int pad = (int)(paddingSeconds * sampleRate);
            int maxCore = (int)(maxChunkSeconds * sampleRate) - 2 * pad;
            int searchBack = Math.Min((int)(5.0 * sampleRate), maxCore / 2);
            int window = Math.Max(1, sampleRate / 10);     // 100 ms energy window
            int hop = Math.Max(1, sampleRate / 50);        // 20 ms hop
            List<AudioChunk> chunks = new List<AudioChunk>();
            int position = 0;
            while (position < total)
            {
                int end;
                if (total - position <= maxCore) end = total;
                else
                {
                    int searchStart = position + maxCore - searchBack;
                    int searchEnd = position + maxCore - window;
                    double best = Double.MaxValue;
                    end = position + maxCore;
                    for (int w = searchStart; w <= searchEnd; w += hop)
                    {
                        double energy = 0;
                        for (int k = 0; k < window; k++) energy += (double)pcm[w + k] * pcm[w + k];
                        if (energy < best) { best = energy; end = w + window / 2; }
                    }
                }
                AudioChunk chunk = new AudioChunk();
                chunk.CoreStart = position;
                chunk.CoreEnd = end;
                chunk.Start = Math.Max(0, position - pad);
                chunk.Length = Math.Min(total, end + pad) - chunk.Start;
                chunks.Add(chunk);
                position = end;
            }
            return chunks;
        }
    }

    public static class TextJoin
    {
        public const int MaxOverlapWords = 3;

        // Appends next to text, dropping up to MaxOverlapWords leading words of next that repeat
        // the trailing words of text (the overlap padding can make both chunks hear one word).
        public static string Join(string text, string next)
        {
            text = (text ?? "").Trim();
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
            StringBuilder builder = new StringBuilder(text);
            for (int i = drop; i < right.Length; i++) builder.Append(' ').Append(right[i]);
            return builder.ToString();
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
