using System;
using System.Collections.Generic;
using System.Drawing;

namespace Murmur.App.Ui
{
    public enum OverlayLivePreviewKind
    {
        None = 0,
        Caption = 1,
        TypingLive = 2,
        TypingLiveTentative = 3
    }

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

    // Tracks word-level fade-in timestamps for the live caption pill so existing words stay steady
    // while newly arrived words smoothly fade in and gently glide into place.
    public sealed class LiveCaptionAnimator
    {
        public const double WordFadeSeconds = 0.20;
        public const float CommittedAlpha = 1.0f;
        public const float TentativeAlpha = 0.55f;
        public const int MaxRetainedWords = 48;

        private readonly List<LiveWordToken> tokens = new List<LiveWordToken>();
        private string lastCommitted = "";
        private string lastTentative = "";

        public IList<LiveWordToken> Tokens { get { return tokens; } }
        public bool HasText { get { return tokens.Count > 0; } }

        public void Reset()
        {
            tokens.Clear();
            lastCommitted = "";
            lastTentative = "";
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

            List<string> committedWords = SplitWords(c);
            List<string> tentativeWords = SplitWords(t);
            int total = committedWords.Count + tentativeWords.Count;
            int skip = total > MaxRetainedWords ? total - MaxRetainedWords : 0;

            List<LiveWordToken> next = new List<LiveWordToken>(total - skip);
            for (int i = skip; i < total; i++)
            {
                bool isTentative = i >= committedWords.Count;
                string word = isTentative ? tentativeWords[i - committedWords.Count] : committedWords[i];
                next.Add(new LiveWordToken(word, isTentative, Double.NaN));
            }

            // Preserve original AppearedAt for matching prefix words so neither existing committed
            // words nor tentative words promoting to committed ever flicker or re-fade.
            int offset = FindAlignmentOffset(tokens, next);
            int newWords = next.Count;
            for (int i = 0; i < next.Count; i++)
            {
                int oldIdx = i + offset;
                if (oldIdx >= 0 && oldIdx < tokens.Count
                    && String.Equals(tokens[oldIdx].Text, next[i].Text, StringComparison.OrdinalIgnoreCase))
                {
                    next[i] = new LiveWordToken(next[i].Text, next[i].Tentative, tokens[oldIdx].AppearedAt);
                    newWords--;
                }
            }

            // Show the first new word immediately. Finish revealing this update well before
            // the next decode, even when many words arrived together.
            double budget = Math.Min(0.360, previewStrideMs / 2000.0);
            double spacing = Math.Min(0.110, budget / Math.Max(1, newWords - 1));
            double nextAt = nowSeconds;
            for (int i = 0; i < next.Count; i++)
            {
                LiveWordToken token = next[i];
                if (Double.IsNaN(token.AppearedAt))
                {
                    token = new LiveWordToken(token.Text, token.Tentative, Math.Min(nextAt, nowSeconds + budget));
                    next[i] = token;
                }
                if (token.AppearedAt >= nowSeconds)
                    nextAt = Math.Max(nextAt, token.AppearedAt + spacing);
            }

            tokens.Clear();
            tokens.AddRange(next);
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

        public static float WordOpacity(double appearedAt, double nowSeconds, bool tentative, bool animate)
        {
            float target = tentative ? TentativeAlpha : CommittedAlpha;
            if (nowSeconds < appearedAt) return 0f;
            if (!animate) return target;
            double age = nowSeconds - appearedAt;
            if (age <= 0.0) return 0f;
            if (age >= WordFadeSeconds) return target;
            return target * OverlayMotion.Ease(age / WordFadeSeconds);
        }

        public static float WordSlideOffset(double appearedAt, double nowSeconds, float scale, bool animate)
        {
            if (!animate) return 0f;
            double age = nowSeconds - appearedAt;
            if (age >= WordFadeSeconds) return 0f;
            float t = age <= 0.0 ? 0f : OverlayMotion.Ease(age / WordFadeSeconds);
            return (1f - t) * 3.0f * scale;
        }

        private static int FindAlignmentOffset(List<LiveWordToken> previous, List<LiveWordToken> next)
        {
            if (previous.Count == 0 || next.Count == 0) return 0;
            // Fast path: index 0 matches (normal append before MaxRetainedWords cap).
            if (String.Equals(previous[0].Text, next[0].Text, StringComparison.OrdinalIgnoreCase)) return 0;
            // When the head was trimmed past MaxRetainedWords, find where next[0] sat in previous.
            for (int shift = 1; shift < previous.Count; shift++)
            {
                if (String.Equals(previous[shift].Text, next[0].Text, StringComparison.OrdinalIgnoreCase))
                    return shift;
            }
            return 0;
        }

        private static List<string> SplitWords(string text)
        {
            List<string> list = new List<string>();
            if (String.IsNullOrWhiteSpace(text)) return list;
            string[] parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) list.Add(parts[i]);
            return list;
        }
    }

    // Smooth exponential size easing for the live caption pill (no bounce/flash when text grows).
    public sealed class LivePillSizeSpring
    {
        private const double Rate = 15.0; // ~95% settled in 200 ms

        public float CurrentWidth { get; private set; }
        public float CurrentHeight { get; private set; }
        public float TargetWidth { get; private set; }
        public float TargetHeight { get; private set; }

        public void Snap(float width, float height)
        {
            CurrentWidth = TargetWidth = Math.Max(1f, width);
            CurrentHeight = TargetHeight = Math.Max(1f, height);
        }

        public void SetTarget(float width, float height)
        {
            TargetWidth = Math.Max(1f, width);
            TargetHeight = Math.Max(1f, height);
            if (CurrentWidth <= 0f || CurrentHeight <= 0f)
            {
                CurrentWidth = TargetWidth;
                CurrentHeight = TargetHeight;
            }
        }

        public void Step(double dtSeconds, bool animate)
        {
            if (!animate)
            {
                CurrentWidth = TargetWidth;
                CurrentHeight = TargetHeight;
                return;
            }
            double dt = Math.Max(0.0, Math.Min(0.1, dtSeconds));
            if (dt <= 0.0) return;
            float factor = (float)(1.0 - Math.Exp(-Rate * dt));
            CurrentWidth += (TargetWidth - CurrentWidth) * factor;
            CurrentHeight += (TargetHeight - CurrentHeight) * factor;
            if (Math.Abs(TargetWidth - CurrentWidth) < 0.25f) CurrentWidth = TargetWidth;
            if (Math.Abs(TargetHeight - CurrentHeight) < 0.25f) CurrentHeight = TargetHeight;
        }
    }

    // Pure layout maths for the 1- or 2-line caption pill and typing-live pill.
    public static class LiveCaptionLayout
    {
        public const int MiniWaveBars = 7;
        public const float MinCaptionPillWidth = 210f;
        public const float MaxCaptionPillWidth = 500f;
        public const float TypingLivePillWidth = 178f;
        public const float SingleLineHeight = OverlayMotion.Height;
        public const float TwoLineHeight = OverlayMotion.Height + 20f;
        public const float MiniWaveLeftPad = 14f;
        public const float MiniWaveSpan = 34f;
        public const float TextLeftFromEdge = 68f; // dot + gap + 7 mini bars + gap
        public const float RightPad = 16f;
        public const float LineHeightLogical = 19f;

        public static LiveCaptionBlock Wrap(
            IList<LiveWordToken> tokens,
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
            for (int i = 0; i < tokens.Count; i++)
            {
                LiveWordToken tok = tokens[i];
                float w = Math.Max(1f, measureWord(tok.Text));
                float gap = current.Words.Count == 0 ? 0f : spaceWidth;
                if (current.Words.Count > 0 && current.Width + gap + w > maxTextWidth)
                {
                    all.Add(current);
                    current = new LiveCaptionLine();
                    gap = 0f;
                }
                float x = current.Width + gap;
                current.Words.Add(new LiveWordPlacement(tok.Text, tok.Tentative, tok.AppearedAt, x, w));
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

        public static SizeF ComputePillSize(
            OverlayLivePreviewKind kind,
            LiveCaptionBlock block,
            float badgeWidth,
            float scale,
            float maxAvailableWidth)
        {
            float capWidth = Math.Min(MaxCaptionPillWidth * scale, Math.Max(OverlayMotion.RecordingWidth * scale, maxAvailableWidth));
            if (kind == OverlayLivePreviewKind.None)
                return new SizeF(OverlayMotion.RecordingWidth * scale, SingleLineHeight * scale);

            bool hasWords = block != null && block.Lines.Count > 0;
            if (kind == OverlayLivePreviewKind.TypingLive || (kind == OverlayLivePreviewKind.TypingLiveTentative && !hasWords))
            {
                float w = Math.Min(capWidth, Math.Max(TypingLivePillWidth * scale, (TextLeftFromEdge + RightPad) * scale + badgeWidth));
                return new SizeF(w, SingleLineHeight * scale);
            }

            if (!hasWords)
                return new SizeF(OverlayMotion.RecordingWidth * scale, SingleLineHeight * scale);

            float prefixWidth = kind == OverlayLivePreviewKind.TypingLiveTentative ? badgeWidth + 6f * scale : 0f;
            float neededWidth = (TextLeftFromEdge + RightPad) * scale + prefixWidth + block.ContentWidth;
            float pillWidth = Math.Max(MinCaptionPillWidth * scale, Math.Min(capWidth, neededWidth));
            float pillHeight = (block.Lines.Count >= 2 ? TwoLineHeight : SingleLineHeight) * scale;
            return new SizeF(pillWidth, pillHeight);
        }

        public static float CornerRadius(float pillHeight, float scale)
        {
            float half = pillHeight / 2f;
            float maxRadius = 17f * scale;
            return pillHeight > SingleLineHeight * scale + 2f * scale ? Math.Min(half, maxRadius) : half;
        }

        public static RectangleF AnchorBounds(int canvasWidth, int canvasHeight, float pillWidth, float pillHeight, bool placeAtTop, float scale)
        {
            float w = Math.Max(1f, Math.Min(canvasWidth, pillWidth));
            float h = Math.Max(1f, Math.Min(canvasHeight, pillHeight));
            float x = (canvasWidth - w) / 2f;
            float pad = 2f * scale;
            float y = placeAtTop ? pad : Math.Max(0f, canvasHeight - pad - h);
            return new RectangleF(x, y, w, h);
        }
    }
}
