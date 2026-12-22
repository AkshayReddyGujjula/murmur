using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Murmur.App.Meetings
{
    public sealed class TranscriptWord
    {
        public long StartMs, EndMs;
        public string Text;
        internal int TextOffset;
    }

    internal sealed class SpeakerTurn
    {
        internal int Id = 0;   // set by the diarizer; explicit so groups compiled without it stay warning-free
        internal long StartMs, EndMs;
    }

    internal sealed class DiarizationAssignment
    {
        internal const long MinimumSpeakerMs = 10000;
        private static readonly Regex Word = new Regex(@"[\p{L}\p{M}\p{N}]+(?:['\u2019][\p{L}\p{M}\p{N}]+)*", RegexOptions.CultureInvariant);
        private readonly List<Speaker> speakers;

        private sealed class Speaker
        {
            internal List<SpeakerTurn> Turns;
            internal long TotalMs;
            internal string Label;
        }

        internal DiarizationAssignment(IEnumerable<SpeakerTurn> turns)
        {
            speakers = turns.Where(turn => turn.Id >= 1 && turn.Id <= 8 && turn.StartMs >= 0 && turn.EndMs > turn.StartMs)
                .GroupBy(turn => turn.Id).OrderBy(group => group.Key).Select(group => Merge(group))
                .Where(speaker => speaker.TotalMs >= MinimumSpeakerMs).OrderByDescending(speaker => speaker.TotalMs).ToList();
            for (int i = 0; i < speakers.Count; i++) speakers[i].Label = "Them " + (char)('1' + i);
        }

        private static Speaker Merge(IEnumerable<SpeakerTurn> turns)
        {
            var speaker = new Speaker { Turns = new List<SpeakerTurn>() };
            SpeakerTurn last = null;
            foreach (SpeakerTurn turn in turns.OrderBy(turn => turn.StartMs))
            {
                if (last != null && turn.StartMs <= last.EndMs)
                {
                    last.EndMs = Math.Max(last.EndMs, turn.EndMs);
                    continue;
                }
                last = new SpeakerTurn { StartMs = turn.StartMs, EndMs = turn.EndMs };
                speaker.Turns.Add(last);
            }
            speaker.TotalMs = speaker.Turns.Sum(turn => turn.EndMs - turn.StartMs);
            return speaker;
        }

        internal string BestLabel(long start, long end)
        {
            string label = null;
            long best = 0;
            foreach (Speaker speaker in speakers)
            {
                List<SpeakerTurn> turns = speaker.Turns;
                int first = 0, last = turns.Count;
                while (first < last)
                {
                    int middle = first + (last - first) / 2;
                    if (turns[middle].EndMs <= start) first = middle + 1;
                    else last = middle;
                }
                for (int i = first; i < turns.Count && turns[i].StartMs < end; i++)
                {
                    long overlap = Math.Min(end, turns[i].EndMs) - Math.Max(start, turns[i].StartMs);
                    if (overlap <= best) continue;
                    label = speaker.Label;
                    best = overlap;
                }
            }
            return label;
        }

        internal List<TranscriptSegment> Apply(IEnumerable<TranscriptSegment> source)
        {
            var result = new List<TranscriptSegment>();
            foreach (TranscriptSegment segment in source)
            {
                if (!IsThem(segment) || speakers.Count == 0) result.Add(segment);
                else ApplySegment(result, segment);
            }
            return result;
        }

        private void ApplySegment(List<TranscriptSegment> result, TranscriptSegment segment)
        {
            TranscriptWord[] words = segment.Words;
            if (words == null || words.Length == 0)
            {
                result.Add(new TranscriptSegment(segment.Track, segment.StartMs, segment.EndMs, segment.Text)
                    { Speaker = BestLabel(segment.StartMs, segment.EndMs) });
                return;
            }

            int first = 0;
            string label = BestLabel(words[0].StartMs, words[0].EndMs);
            for (int i = 1; i < words.Length; i++)
            {
                string next = BestLabel(words[i].StartMs, words[i].EndMs);
                if (next == label || words[i].StartMs <= words[first].StartMs) continue;
                AddSpan(result, segment, first, i, label);
                first = i;
                label = next;
            }
            AddSpan(result, segment, first, words.Length, label);
        }

        private static void AddSpan(List<TranscriptSegment> result, TranscriptSegment segment, int first, int end, string label)
        {
            TranscriptWord[] words = segment.Words;
            int offset = first == 0 ? 0 : words[first].TextOffset;
            int limit = end == words.Length ? segment.Text.Length : words[end].TextOffset;
            long startMs = first == 0 ? segment.StartMs : words[first].StartMs;
            long endMs = end == words.Length ? segment.EndMs : words[end].StartMs;
            result.Add(new TranscriptSegment(segment.Track, startMs, endMs, segment.Text.Substring(offset, limit - offset).Trim())
                { Speaker = label });
        }

        internal static bool IsThem(TranscriptSegment segment)
        {
            return String.Equals(segment.Track, "Them", StringComparison.OrdinalIgnoreCase);
        }

        internal static string SpeakerLabel(TranscriptSegment segment)
        {
            string label = segment.Speaker;
            return IsThem(segment) && label != null && label.Length == 6 && label.StartsWith("Them ", StringComparison.Ordinal)
                && label[5] >= '1' && label[5] <= '8' ? label : null;
        }

        // The times of the shown words, from the words the engine heard. A word that the text rules changed gets none.
        internal static TranscriptWord[] AlignWords(TranscriptSegment segment, TranscriptWord[] spoken, long offsetMs)
        {
            if (spoken == null || spoken.Length == 0) return null;
            var tokens = new List<TranscriptWord>();
            foreach (TranscriptWord word in spoken)
            {
                long from = Math.Max(segment.StartMs, offsetMs + word.StartMs), to = Math.Min(segment.EndMs, offsetMs + word.EndMs);
                if (word.StartMs < 0 || to <= from) continue;
                foreach (Match match in Word.Matches(word.Text ?? ""))
                    tokens.Add(new TranscriptWord { Text = match.Value.Replace('\u2019', '\''), StartMs = from, EndMs = to });
            }
            Match[] shown = Word.Matches(segment.Text).Cast<Match>().ToArray();
            // Longest run of equal words in the same order.
            var common = new int[shown.Length + 1, tokens.Count + 1];
            for (int i = shown.Length - 1; i >= 0; i--)
                for (int j = tokens.Count - 1; j >= 0; j--)
                    common[i, j] = Same(shown[i], tokens[j]) ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            var aligned = new List<TranscriptWord>();
            for (int i = 0, j = 0; i < shown.Length && j < tokens.Count; )
            {
                if (Same(shown[i], tokens[j]))
                {
                    if (aligned.Count == 0 || tokens[j].StartMs >= aligned[aligned.Count - 1].StartMs)
                        aligned.Add(new TranscriptWord { Text = shown[i].Value, StartMs = tokens[j].StartMs, EndMs = tokens[j].EndMs, TextOffset = shown[i].Index });
                    i++;
                    j++;
                }
                else if (common[i + 1, j] >= common[i, j + 1]) i++;
                else j++;
            }
            return aligned.Count == 0 || aligned.Count * 2 < shown.Length ? null : aligned.ToArray();
        }

        private static bool Same(Match shown, TranscriptWord token)
        {
            return String.Equals(shown.Value.Replace('\u2019', '\''), token.Text, StringComparison.OrdinalIgnoreCase);
        }

        internal static TranscriptWord[] ParseWordSpans(TranscriptSegment segment, object value)
        {
            var rows = value as List<object>;
            if (!IsThem(segment) || rows == null || rows.Count == 0 || rows.Count > segment.Text.Length) return null;
            var words = new TranscriptWord[rows.Count];
            long previousOffset = -1, previousStart = segment.StartMs;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i] as List<object>;
                if (row == null || row.Count != 3 || !(row[0] is long) || !(row[1] is long) || !(row[2] is long)) return null;
                long start = (long)row[0], end = (long)row[1], offset = (long)row[2];
                if (start < previousStart || start >= end || end > segment.EndMs || offset <= previousOffset || offset >= segment.Text.Length)
                    return null;
                words[i] = new TranscriptWord { StartMs = start, EndMs = end, TextOffset = (int)offset };
                previousStart = start;
                previousOffset = offset;
            }
            return words;
        }
    }
}
