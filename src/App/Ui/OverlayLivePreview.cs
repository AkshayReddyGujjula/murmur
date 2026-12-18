using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace Murmur.App.Ui
{
    public struct LiveWordToken
    {
        public readonly string Text;
        public readonly bool Tentative;
        public readonly double AppearedAt;

        public LiveWordToken(string text, bool tentative, double appearedAt)
        {
            Text = text;
            Tentative = tentative;
            AppearedAt = appearedAt;
        }
    }

    public struct LiveWordPlacement
    {
        public readonly string Text;
        public readonly bool Tentative;
        public readonly double AppearedAt;
        public readonly float X;
        public readonly float Width;

        public LiveWordPlacement(string text, bool tentative, double appearedAt, float x, float width)
        {
            Text = text;
            Tentative = tentative;
            AppearedAt = appearedAt;
            X = x;
            Width = width;
        }
    }

    public sealed class LiveCaptionLine
    {
        public readonly List<LiveWordPlacement> Words = new List<LiveWordPlacement>();
        public float Width;
    }

    public sealed class LiveCaptionBlock
    {
        public readonly List<LiveCaptionLine> Lines = new List<LiveCaptionLine>();
        public float ContentWidth;
        public float ContentHeight;
        public bool TrimmedOlder;
    }

    // Tracks word-level fade-in timestamps for the live caption so existing words stay steady
    // while newly arrived words smoothly fade in and gently glide into place. Committed words
    // draw in Theme.Text and the tentative tail in Theme.Muted (OverlayVisual.LiveCaptionCard).
    public sealed class LiveCaptionAnimator
    {
        public const double WordFadeSeconds = 0.20;
        public const int MaxRetainedWords = 48;

        private readonly List<LiveWordToken> tokens = new List<LiveWordToken>();
        private readonly List<LiveWordToken> nextTokens = new List<LiveWordToken>(MaxRetainedWords);
        private string lastCommitted = "";
        private string lastTentative = "";
        private int firstRetainedWord;

        public IList<LiveWordToken> Tokens { get { return tokens; } }
        public bool HasText { get { return tokens.Count > 0; } }

        public void Reset()
        {
            tokens.Clear();
            lastCommitted = "";
            lastTentative = "";
            firstRetainedWord = 0;
        }

        public int VisibleWordCount(double nowSeconds)
        {
            int count = 0;
            while (count < tokens.Count && tokens[count].AppearedAt <= nowSeconds) count++;
            return count;
        }

        public void Update(string committed, string tentative, double nowSeconds, int previewStrideMs = 0)
        {
            string c = committed ?? "";
            string t = tentative ?? "";
            if (String.Equals(c, lastCommitted, StringComparison.Ordinal)
                && String.Equals(t, lastTentative, StringComparison.Ordinal))
                return;
            lastCommitted = c;
            lastTentative = t;

            nextTokens.Clear();
            int tentativeWords = CollectTailWords(t, true, MaxRetainedWords, nextTokens);
            int committedWords = CollectTailWords(c, false,
                MaxRetainedWords - Math.Min(tentativeWords, MaxRetainedWords), nextTokens);
            int total = committedWords + tentativeWords;
            int skip = total > MaxRetainedWords ? total - MaxRetainedWords : 0;
            nextTokens.Reverse();

            // Preserve original AppearedAt for matching prefix words so neither existing committed
            // words nor tentative words promoting to committed ever flicker or re-fade.
            int offset = skip - firstRetainedWord;
            int newWords = nextTokens.Count;
            for (int i = 0; i < nextTokens.Count; i++)
            {
                int oldIdx = i + offset;
                if (oldIdx >= 0 && oldIdx < tokens.Count
                    && String.Equals(tokens[oldIdx].Text, nextTokens[i].Text, StringComparison.OrdinalIgnoreCase))
                {
                    nextTokens[i] = new LiveWordToken(nextTokens[i].Text, nextTokens[i].Tentative, tokens[oldIdx].AppearedAt);
                    newWords--;
                }
            }

            // Show the first new word immediately. Finish revealing this update quickly so live
            // captions keep pace with fast streaming decodes.
            double budget = Math.Min(0.180, previewStrideMs / 3000.0);
            double spacing = Math.Min(0.055, budget / Math.Max(1, newWords - 1));
            double nextAt = nowSeconds;
            for (int i = 0; i < nextTokens.Count; i++)
            {
                LiveWordToken token = nextTokens[i];
                if (Double.IsNaN(token.AppearedAt))
                {
                    token = new LiveWordToken(token.Text, token.Tentative, Math.Min(nextAt, nowSeconds + budget));
                    nextTokens[i] = token;
                }
                if (token.AppearedAt >= nowSeconds)
                    nextAt = Math.Max(nextAt, token.AppearedAt + spacing);
            }

            tokens.Clear();
            tokens.AddRange(nextTokens);
            firstRetainedWord = skip;
        }

        // Swaps once to the final transcript at the end of a take (all full opacity, no tentative span).
        public void SetFinal(string finalText, double nowSeconds)
        {
            Update(finalText ?? "", "", nowSeconds);
            for (int i = 0; i < tokens.Count; i++)
            {
                // Settle quickly without re-animating words that were already visible.
                tokens[i] = new LiveWordToken(tokens[i].Text, false, Math.Min(tokens[i].AppearedAt, nowSeconds - WordFadeSeconds));
            }
        }

        // Freezes committed + tentative words for the brief finalization pass so tentative text
        // does not vanish when the user releases the shortcut.
        public void SetFrozen(string committed, string tentative, double nowSeconds)
        {
            Update(committed ?? "", tentative ?? "", nowSeconds);
            for (int i = 0; i < tokens.Count; i++)
            {
                tokens[i] = new LiveWordToken(tokens[i].Text, tokens[i].Tentative, Math.Min(tokens[i].AppearedAt, nowSeconds - WordFadeSeconds));
            }
        }

        public static float WordOpacity(double appearedAt, double nowSeconds, bool animate)
        {
            if (nowSeconds < appearedAt) return 0f;
            if (!animate) return 1f;
            double age = nowSeconds - appearedAt;
            if (age <= 0.0) return 0f;
            if (age >= WordFadeSeconds) return 1f;
            return OverlayMotion.Ease(age / WordFadeSeconds);
        }

        public static float WordSlideOffset(double appearedAt, double nowSeconds, float scale, bool animate)
        {
            if (!animate) return 0f;
            double age = nowSeconds - appearedAt;
            if (age >= WordFadeSeconds) return 0f;
            float t = age <= 0.0 ? 0f : OverlayMotion.Ease(age / WordFadeSeconds);
            return (1f - t) * 3.0f * scale;
        }

        // Walks from the end of text, counting every word while extracting only the last
        // maxWords as tokens in reverse order. Matches Split(null, RemoveEmptyEntries) on
        // Char.IsWhiteSpace without allocating a full word array for long transcripts.
        private static int CollectTailWords(string text, bool tentative, int maxWords, List<LiveWordToken> destination)
        {
            int wordCount = 0;
            int i = text.Length - 1;
            while (i >= 0)
            {
                while (i >= 0 && Char.IsWhiteSpace(text[i])) i--;
                if (i < 0) break;
                int end = i + 1;
                while (i >= 0 && !Char.IsWhiteSpace(text[i])) i--;
                int start = i + 1;
                wordCount++;
                if (wordCount <= maxWords)
                    destination.Add(new LiveWordToken(text.Substring(start, end - start), tentative, Double.NaN));
            }
            return wordCount;
        }
    }

    public static class LiveCaptionLayout
    {
        public const float MaxCardWidth = 360f;
        public const float MinCardWidth = 144f;
        public const float HorizontalPadding = 13f;
        public const float VerticalPadding = 9f;
        public const float LineHeight = 21f;
        public const float Gap = 8f;
        public const float CornerRadius = 12f;
        public const int MaxLines = 2;

        public static LiveCaptionBlock Wrap(
            IList<LiveWordToken> tokens,
            int visibleCount,
            Func<string, float> measureWord,
            float spaceWidth,
            float maxTextWidth,
            float lineHeight,
            int maxLines)
        {
            LiveCaptionBlock block = new LiveCaptionBlock();
            if (tokens == null || tokens.Count == 0 || maxTextWidth <= 1f || maxLines <= 0)
                return block;

            List<LiveCaptionLine> all = new List<LiveCaptionLine>();
            LiveCaptionLine current = new LiveCaptionLine();
            for (int i = 0; i < visibleCount && i < tokens.Count; i++)
            {
                LiveWordToken tok = tokens[i];
                string text = tok.Text;
                float w = Math.Max(1f, measureWord(text));
                if (w > maxTextWidth)
                {
                    text = FitWordTail(text, measureWord, maxTextWidth);
                    w = Math.Min(maxTextWidth, Math.Max(1f, measureWord(text)));
                }
                float gap = current.Words.Count == 0 ? 0f : spaceWidth;
                if (current.Words.Count > 0 && current.Width + gap + w > maxTextWidth)
                {
                    all.Add(current);
                    current = new LiveCaptionLine();
                    gap = 0f;
                }
                float x = current.Width + gap;
                current.Words.Add(new LiveWordPlacement(text, tok.Tentative, tok.AppearedAt, x, w));
                current.Width = x + w;
            }
            if (current.Words.Count > 0) all.Add(current);

            int start = all.Count > maxLines ? all.Count - maxLines : 0;
            block.TrimmedOlder = start > 0;
            float widest = 0f;
            for (int i = start; i < all.Count; i++)
            {
                block.Lines.Add(all[i]);
                if (all[i].Width > widest) widest = all[i].Width;
            }
            block.ContentWidth = Math.Min(maxTextWidth, widest);
            block.ContentHeight = block.Lines.Count * lineHeight;
            return block;
        }

        // Keep the end of a single oversized token and cut only between text elements.
        private static string FitWordTail(string text, Func<string, float> measureWord, float width)
        {
            int[] starts = StringInfo.ParseCombiningCharacters(text);
            int first = 0;
            int end = starts.Length;
            while (first < end)
            {
                int mid = first + (end - first) / 2;
                if (measureWord("\u2026" + text.Substring(starts[mid])) <= width) end = mid;
                else first = mid + 1;
            }
            return first < starts.Length ? "\u2026" + text.Substring(starts[first]) : "\u2026";
        }

        public static Size StackSize(Size voice, Size available, float scale)
        {
            int width = Math.Max(voice.Width, Math.Min(available.Width, (int)Math.Ceiling((MaxCardWidth + 4f) * scale)));
            // Keep the stock pill's horizontal pixel alignment on the larger surface.
            width -= (width - voice.Width) % 2;
            int extraHeight = (int)Math.Ceiling((Gap + 2f * VerticalPadding + MaxLines * LineHeight) * scale);
            return new Size(width, Math.Min(available.Height, voice.Height + extraHeight));
        }

        // Widest card that fits the caption surface: grows with the text up to MaxCardWidth, then wraps.
        public static float MaxCardWidthFor(int canvasWidth, float scale)
        {
            return Math.Min(MaxCardWidth * scale, canvasWidth - 4f * scale);
        }

        public static SizeF CardSize(LiveCaptionBlock block, int canvasWidth, float scale)
        {
            float width = Math.Min(MaxCardWidthFor(canvasWidth, scale),
                Math.Max(MinCardWidth * scale, block.ContentWidth + 2f * HorizontalPadding * scale));
            return new SizeF(width, block.ContentHeight + 2f * VerticalPadding * scale);
        }

        // The card sits centred under the voice pill, separated by the gap.
        public static RectangleF CardBounds(RectangleF pill, SizeF card, int canvasWidth, float scale)
        {
            return new RectangleF((canvasWidth - card.Width) / 2f, pill.Bottom + Gap * scale, card.Width, card.Height);
        }

        // Exponential approach used to ease the card's width and height as words arrive.
        public static SizeF Approach(SizeF current, SizeF target, double elapsedSeconds)
        {
            float k = 1f - (float)Math.Exp(-Math.Max(0.0, elapsedSeconds) / 0.06);
            SizeF next = new SizeF(current.Width + (target.Width - current.Width) * k,
                current.Height + (target.Height - current.Height) * k);
            if (Math.Abs(next.Width - target.Width) < 0.25f && Math.Abs(next.Height - target.Height) < 0.25f) return target;
            return next;
        }
    }
}
