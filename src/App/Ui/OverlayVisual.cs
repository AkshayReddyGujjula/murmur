using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Murmur.App.Ui
{
    // Reusable GDI+ drawing objects owned by OverlayWindow so steady-state frames (60 fps
    // dictation waveform or 30 fps meeting pill) allocate zero GDI+ fonts/brushes/pens/paths.
    internal sealed class OverlayDrawCache : IDisposable
    {
        internal readonly GraphicsPath PillPath = new GraphicsPath();
        internal readonly GraphicsPath BorderPath = new GraphicsPath();
        internal readonly GraphicsPath BarPath = new GraphicsPath();
        internal readonly SolidBrush Brush = new SolidBrush(Color.Black);
        internal readonly Pen Pen = new Pen(Color.Black, 1f);
        internal readonly Pen ResultPen;
        internal readonly StringFormat CaptionFormat;
        internal readonly StringFormat LiveFormat;
        private Font captionFont;
        private float captionFontScale = -1f;
        private Font liveFont;
        private float liveFontScale = -1f;
        private Font liveTagFont;
        private float liveTagFontScale = -1f;
        private Bitmap measureBitmap;
        private Graphics measureGraphics;
        private bool disposed;

        internal OverlayDrawCache()
        {
            ResultPen = new Pen(Color.White, 2f);
            ResultPen.StartCap = LineCap.Round;
            ResultPen.EndCap = LineCap.Round;
            ResultPen.LineJoin = LineJoin.Round;
            CaptionFormat = new StringFormat();
            CaptionFormat.Alignment = StringAlignment.Center;
            CaptionFormat.LineAlignment = StringAlignment.Center;
            CaptionFormat.Trimming = StringTrimming.EllipsisCharacter;
            CaptionFormat.FormatFlags = StringFormatFlags.NoWrap;
            LiveFormat = (StringFormat)StringFormat.GenericTypographic.Clone();
            LiveFormat.Alignment = StringAlignment.Near;
            LiveFormat.LineAlignment = StringAlignment.Near;
            LiveFormat.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        }

        internal Font GetCaptionFont(float scale)
        {
            if (captionFont != null && Math.Abs(captionFontScale - scale) < 0.001f) return captionFont;
            if (captionFont != null) captionFont.Dispose();
            captionFontScale = scale;
            captionFont = new Font("Segoe UI", 9f * scale, FontStyle.Regular, GraphicsUnit.Point);
            return captionFont;
        }

        internal Font GetLiveFont(float scale)
        {
            if (liveFont != null && Math.Abs(liveFontScale - scale) < 0.001f) return liveFont;
            if (liveFont != null) liveFont.Dispose();
            liveFontScale = scale;
            liveFont = new Font("Segoe UI", 9.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            return liveFont;
        }

        internal Font GetLiveTagFont(float scale)
        {
            if (liveTagFont != null && Math.Abs(liveTagFontScale - scale) < 0.001f) return liveTagFont;
            if (liveTagFont != null) liveTagFont.Dispose();
            liveTagFontScale = scale;
            liveTagFont = new Font("Segoe UI", 7.5f * scale, FontStyle.Bold, GraphicsUnit.Point);
            return liveTagFont;
        }

        private Graphics EnsureMeasureGraphics()
        {
            if (measureBitmap == null)
            {
                measureBitmap = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
                measureGraphics = Graphics.FromImage(measureBitmap);
                measureGraphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            }
            return measureGraphics;
        }

        internal float MeasureTextWidth(string text, float scale)
        {
            if (String.IsNullOrEmpty(text)) return 0f;
            return EnsureMeasureGraphics().MeasureString(text, GetCaptionFont(scale)).Width;
        }

        internal float MeasureLiveWordWidth(string text, float scale)
        {
            if (String.IsNullOrEmpty(text)) return 0f;
            return EnsureMeasureGraphics().MeasureString(text, GetLiveFont(scale), 10000, LiveFormat).Width;
        }

        internal float MeasureLiveTagWidth(string text, float scale)
        {
            if (String.IsNullOrEmpty(text)) return 0f;
            return EnsureMeasureGraphics().MeasureString(text, GetLiveTagFont(scale), 10000, LiveFormat).Width;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            PillPath.Dispose();
            BorderPath.Dispose();
            BarPath.Dispose();
            Brush.Dispose();
            Pen.Dispose();
            ResultPen.Dispose();
            CaptionFormat.Dispose();
            LiveFormat.Dispose();
            if (captionFont != null) { captionFont.Dispose(); captionFont = null; }
            if (liveFont != null) { liveFont.Dispose(); liveFont = null; }
            if (liveTagFont != null) { liveTagFont.Dispose(); liveTagFont = null; }
            if (measureGraphics != null) { measureGraphics.Dispose(); measureGraphics = null; }
            if (measureBitmap != null) { measureBitmap.Dispose(); measureBitmap = null; }
        }
    }

    // Shared by the real layered window and the offline frame capture.
    internal static class OverlayVisual
    {
        [ThreadStatic]
        private static OverlayDrawCache threadCache;

        private static OverlayDrawCache GetCache(OverlayDrawCache cache)
        {
            if (cache != null) return cache;
            if (threadCache == null) threadCache = new OverlayDrawCache();
            return threadCache;
        }

        internal static void Pill(Graphics g, RectangleF bounds, float opacity)
        {
            Pill(g, bounds, opacity, false, null);
        }

        internal static void Pill(Graphics g, RectangleF bounds, float opacity, bool redAccent)
        {
            Pill(g, bounds, opacity, redAccent, null);
        }

        internal static void Pill(Graphics g, RectangleF bounds, float opacity, bool redAccent, OverlayDrawCache cache)
        {
            Pill(g, bounds, opacity, redAccent, cache, bounds.Height / 2f);
        }

        internal static void Pill(Graphics g, RectangleF bounds, float opacity, bool redAccent, OverlayDrawCache cache, float cornerRadius)
        {
            OverlayDrawCache c = GetCache(cache);
            float r = Math.Max(0f, Math.Min(bounds.Height / 2f, cornerRadius));
            Logo.FillRounded(c.PillPath, bounds, r);
            c.Brush.Color = Colour(Color.Black, opacity);
            g.FillPath(c.Brush, c.PillPath);
            RectangleF border = bounds; border.Inflate(-0.5f, -0.5f);
            Color borderColor = redAccent ? Color.FromArgb(180, 56, 48) : Color.FromArgb(42, 42, 42);
            Logo.FillRounded(c.BorderPath, border, Math.Max(0f, Math.Min(border.Height / 2f, r - 0.5f)));
            c.Pen.Color = Colour(borderColor, opacity);
            c.Pen.Width = redAccent ? 1.25f : 1f;
            g.DrawPath(c.Pen, c.BorderPath);
        }

        internal static void Content(Graphics g, RectangleF bounds, OverlayMode mode, bool compact,
            string caption, float[] bars, double seconds, float opacity, bool animate)
        {
            Content(g, bounds, mode, compact, caption, bars, 0f, 0f, seconds, opacity, animate, null);
        }

        internal static void Content(Graphics g, RectangleF bounds, OverlayMode mode, bool compact,
            string caption, float[] bars, float youLevel, float themLevel, double seconds, float opacity, bool animate)
        {
            Content(g, bounds, mode, compact, caption, bars, youLevel, themLevel, seconds, opacity, animate, null);
        }

        internal static void Content(Graphics g, RectangleF bounds, OverlayMode mode, bool compact,
            string caption, float[] bars, float youLevel, float themLevel, double seconds, float opacity, bool animate,
            OverlayDrawCache cache)
        {
            if (opacity <= 0f) return;
            OverlayDrawCache c = GetCache(cache);
            GraphicsState saved = g.Save();
            try
            {
                Logo.FillRounded(c.PillPath, bounds, bounds.Height / 2f);
                g.SetClip(c.PillPath, CombineMode.Intersect);
                g.TranslateTransform(bounds.X, bounds.Y);
                float width = bounds.Width, height = bounds.Height;
                float scale = height / OverlayMotion.Height;
                float cy = height / 2f;
                if (compact)
                {
                    Result(g, c, width, height, mode == OverlayMode.Done, animate ? OverlayMotion.Ease((seconds - 0.10) / 0.22) : 1f, opacity);
                    return;
                }
                if (mode == OverlayMode.Recording)
                {
                    float pulse = animate ? 1f + 0.08f * (float)Math.Sin(seconds * 4) : 1f;
                    float radius = 2.7f * scale * pulse;
                    c.Brush.Color = Colour(Color.FromArgb(255, 69, 58), opacity);
                    g.FillEllipse(c.Brush, 16f * scale - radius, cy - radius, radius * 2f, radius * 2f);
                    float left = 26f * scale, span = width - left - 10f * scale;
                    if (span <= 0) return;
                    float bar = Math.Max(1f, OverlayMotion.BarWidth(span));
                    float step = (span - bar) / (OverlayMotion.Bars - 1);
                    c.Brush.Color = Colour(Color.White, opacity);
                    GraphicsPath path = c.BarPath;
                    for (int i = 0; i < OverlayMotion.Bars; i++)
                    {
                        float energy = OverlayMotion.VisualEnergy(bars[i]);
                        // Fine contour keeps adjacent RMS samples individually legible;
                        // its movement is weighted by real microphone energy.
                        float contour = 0.60f + 0.40f * (float)(0.5 + 0.5 * Math.Sin(i * 2.399 + (animate ? seconds * 1.4 : 0)));
                        float barHeight = OverlayMotion.BarHeight(height, energy, contour);
                        // Snap thin strokes to physical pixels at 100%/125% DPI.
                        // Fractional stroke width preserves the requested 28% increase.
                        float x = (float)Math.Round(left + i * step);
                        path.Reset();
                        path.AddArc(x, cy - barHeight / 2f, bar, bar, 180f, 180f);
                        path.AddArc(x, cy + barHeight / 2f - bar, bar, bar, 0f, 180f);
                        path.CloseFigure();
                        g.FillPath(c.Brush, path);
                    }
                    return;
                }
                if (mode == OverlayMode.Meeting)
                {
                    // Pulsing red recording dot on the left.
                    float pulse = animate ? 1f + 0.12f * (float)Math.Sin(seconds * 3.5) : 1f;
                    float dotRadius = 3.2f * scale * pulse;
                    c.Brush.Color = Colour(Color.FromArgb(255, 69, 58), opacity);
                    g.FillEllipse(c.Brush, 16f * scale - dotRadius, cy - dotRadius, dotRadius * 2f, dotRadius * 2f);

                    // Two level dots on the right: You (mic) and Them (system).
                    float rightPad = 14f * scale;
                    float dotGap = 11f * scale;
                    float themX = width - rightPad;
                    float youX = themX - dotGap;
                    DrawLevelDot(g, c.Brush, youX, cy, scale, youLevel, opacity, true);
                    DrawLevelDot(g, c.Brush, themX, cy, scale, themLevel, opacity, false);

                    // Elapsed time (or brief warning text) in the center.
                    float textLeft = 26f * scale;
                    float textRight = youX - 9f * scale;
                    if (textRight > textLeft)
                    {
                        c.Brush.Color = Colour(Color.White, opacity);
                        g.DrawString(string.IsNullOrEmpty(caption) ? "00:00" : caption, c.GetCaptionFont(scale), c.Brush,
                            new RectangleF(textLeft, 0f, textRight - textLeft, height), c.CaptionFormat);
                    }
                    return;
                }
                if (mode == OverlayMode.Starting || mode == OverlayMode.Working)
                {
                    // Three tiny dots, a continuous staggered wave, no wraparound jump.
                    for (int i = 0; i < 3; i++)
                    {
                        float beat = animate ? (float)(0.5 + 0.5 * Math.Sin(seconds * Math.PI * 2 / 1.15 - i * 0.7)) : 0.7f;
                        beat = beat * beat;
                        float radius = (1.65f + 0.45f * beat) * scale;
                        float y = cy - (animate ? 2.2f * beat * scale : 0f);
                        c.Brush.Color = Colour(Color.White, opacity * (0.35f + 0.65f * beat));
                        g.FillEllipse(c.Brush, width / 2f + (i - 1) * 9f * scale - radius, y - radius, radius * 2f, radius * 2f);
                    }
                    return;
                }
                // Explicit launch hints and actionable setup errors retain their copy.
                c.Brush.Color = Colour(mode == OverlayMode.Error ? Color.FromArgb(255, 101, 90) : Color.White, opacity);
                g.DrawString(caption, c.GetCaptionFont(scale), c.Brush,
                    new RectangleF(12f * scale, 0, Math.Max(0, width - 24f * scale), height), c.CaptionFormat);
            }
            finally { g.Restore(saved); }
        }

        private static void Result(Graphics g, OverlayDrawCache c, float width, float height, bool success, float progress, float opacity)
        {
            float unit = height / OverlayMotion.Height;
            float cx = width / 2f, cy = height / 2f;
            Pen pen = c.ResultPen;
            pen.Color = Colour(success ? Color.FromArgb(68, 215, 138) : Color.FromArgb(255, 101, 90), opacity);
            pen.Width = 2f * unit;
            if (success)
            {
                PointF a = new PointF(cx - 6f * unit, cy), b = new PointF(cx - 1.5f * unit, cy + 4.5f * unit), end = new PointF(cx + 7f * unit, cy - 5f * unit);
                Stroke(g, pen, a, b, Math.Min(1f, progress / 0.35f));
                if (progress > 0.35f) Stroke(g, pen, b, end, (progress - 0.35f) / 0.65f);
            }
            else
            {
                Stroke(g, pen, new PointF(cx - 5f * unit, cy - 5f * unit), new PointF(cx + 5f * unit, cy + 5f * unit), progress);
                Stroke(g, pen, new PointF(cx + 5f * unit, cy - 5f * unit), new PointF(cx - 5f * unit, cy + 5f * unit), progress);
            }
        }

        private static void DrawLevelDot(Graphics g, SolidBrush brush, float cx, float cy, float scale, float level, float opacity, bool filledCore)
        {
            float clamped = Single.IsNaN(level) ? 0f : Math.Max(0f, Math.Min(1f, level));
            float radius = (2.1f + 1.4f * clamped) * scale;
            float alpha = opacity * (0.28f + 0.72f * clamped);
            Color color = filledCore ? Color.White : Color.FromArgb(200, 200, 200);
            brush.Color = Colour(color, alpha);
            g.FillEllipse(brush, cx - radius, cy - radius, radius * 2f, radius * 2f);
        }

        private static void Stroke(Graphics g, Pen pen, PointF a, PointF b, float progress)
        {
            if (progress > 0f) g.DrawLine(pen, a, new PointF(a.X + (b.X - a.X) * progress, a.Y + (b.Y - a.Y) * progress));
        }

        // Renders live preview inside the dark pill: reactive mini-waveform + optional TYPING LIVE tag
        // + 1- or 2-line caption with committed words at full colour and tentative words at ~55% opacity,
        // each new word fading smoothly in. Reuses OverlayDrawCache for zero per-frame GDI+ allocations.
        internal static void LivePreviewContent(
            Graphics g,
            RectangleF bounds,
            float cornerRadius,
            OverlayLivePreviewKind kind,
            LiveCaptionBlock block,
            float[] bars,
            double seconds,
            float opacity,
            bool animate,
            bool settledFinal,
            float scale,
            OverlayDrawCache cache)
        {
            if (opacity <= 0f) return;
            OverlayDrawCache c = GetCache(cache);
            GraphicsState saved = g.Save();
            try
            {
                float r = Math.Max(0f, Math.Min(bounds.Height / 2f, cornerRadius));
                Logo.FillRounded(c.PillPath, bounds, r);
                g.SetClip(c.PillPath, CombineMode.Intersect);
                g.TranslateTransform(bounds.X, bounds.Y);
                float width = bounds.Width;
                float height = bounds.Height;
                float cy = height / 2f;

                if (settledFinal)
                {
                    // Compact green check badge on the left when swapped to the final text.
                    float cx = 20f * scale;
                    Pen pen = c.ResultPen;
                    pen.Color = Colour(Color.FromArgb(68, 215, 138), opacity);
                    pen.Width = 2f * scale;
                    PointF a = new PointF(cx - 5f * scale, cy);
                    PointF b = new PointF(cx - 1.2f * scale, cy + 3.8f * scale);
                    PointF end = new PointF(cx + 5.8f * scale, cy - 4.2f * scale);
                    g.DrawLine(pen, a, b);
                    g.DrawLine(pen, b, end);
                }
                else
                {
                    // Pulsing recording dot + compact 7-bar reactive voice waveform.
                    float pulse = animate ? 1f + 0.08f * (float)Math.Sin(seconds * 4.0) : 1f;
                    float radius = 2.7f * scale * pulse;
                    c.Brush.Color = Colour(Color.FromArgb(255, 69, 58), opacity);
                    g.FillEllipse(c.Brush, LiveCaptionLayout.MiniWaveLeftPad * scale - radius, cy - radius, radius * 2f, radius * 2f);

                    float waveLeft = (LiveCaptionLayout.MiniWaveLeftPad + 8f) * scale;
                    float waveSpan = LiveCaptionLayout.MiniWaveSpan * scale;
                    int miniCount = LiveCaptionLayout.MiniWaveBars;
                    float barW = Math.Max(1.5f * scale, waveSpan / (miniCount * 2f - 1f));
                    float step = (waveSpan - barW) / Math.Max(1, miniCount - 1);
                    float waveH = 18f * scale;
                    c.Brush.Color = Colour(Color.FromArgb(244, 244, 245), opacity);
                    GraphicsPath path = c.BarPath;
                    int sourceStart = bars != null && bars.Length >= miniCount ? bars.Length - miniCount : 0;
                    for (int i = 0; i < miniCount; i++)
                    {
                        float level = bars != null && sourceStart + i < bars.Length ? bars[sourceStart + i] : 0f;
                        float energy = OverlayMotion.VisualEnergy(level);
                        float contour = 0.58f + 0.42f * (float)(0.5 + 0.5 * Math.Sin(i * 1.9 + (animate ? seconds * 2.2 : 0)));
                        float bh = Math.Max(barW + 1f, 3f * scale + (waveH - 3f * scale) * Math.Max(0f, Math.Min(1f, energy * contour)));
                        float x = (float)Math.Round(waveLeft + i * step);
                        path.Reset();
                        path.AddArc(x, cy - bh / 2f, barW, barW, 180f, 180f);
                        path.AddArc(x, cy + bh / 2f - barW, barW, barW, 0f, 180f);
                        path.CloseFigure();
                        g.FillPath(c.Brush, path);
                    }
                }

                float textLeft = (settledFinal ? 36f : LiveCaptionLayout.TextLeftFromEdge) * scale;
                bool hasWords = block != null && block.Lines.Count > 0;
                bool showTag = !settledFinal && (kind == OverlayLivePreviewKind.TypingLive || kind == OverlayLivePreviewKind.TypingLiveTentative);
                if (showTag)
                {
                    string tagText = hasWords ? "TYPING LIVE ·" : "TYPING LIVE";
                    Font tagFont = c.GetLiveTagFont(scale);
                    float tagH = tagFont.GetHeight(g);
                    c.Brush.Color = Colour(Color.FromArgb(148, 148, 158), opacity);
                    float tagY = hasWords && block.Lines.Count >= 2
                        ? (height - block.ContentHeight) / 2f + (LiveCaptionLayout.LineHeightLogical * scale - tagH) / 2f
                        : (height - tagH) / 2f;
                    g.DrawString(tagText, tagFont, c.Brush, textLeft, tagY, c.LiveFormat);
                    textLeft += c.MeasureLiveTagWidth(tagText, scale) + 6f * scale;
                }

                if (hasWords)
                {
                    Font liveFont = c.GetLiveFont(scale);
                    float lineH = LiveCaptionLayout.LineHeightLogical * scale;
                    float fontH = liveFont.GetHeight(g);
                    float totalTextH = block.Lines.Count * lineH;
                    float startY = (height - totalTextH) / 2f + (lineH - fontH) / 2f;
                    Color textColor = Color.FromArgb(244, 244, 245);
                    for (int li = 0; li < block.Lines.Count; li++)
                    {
                        LiveCaptionLine line = block.Lines[li];
                        float lineY = startY + li * lineH;
                        for (int wi = 0; wi < line.Words.Count; wi++)
                        {
                            LiveWordPlacement wp = line.Words[wi];
                            float wordAlpha = opacity * LiveCaptionAnimator.WordOpacity(wp.AppearedAt, seconds, wp.Tentative, animate);
                            if (wordAlpha <= 0.01f) continue;
                            float dy = LiveCaptionAnimator.WordSlideOffset(wp.AppearedAt, seconds, scale, animate);
                            c.Brush.Color = Colour(textColor, wordAlpha);
                            g.DrawString(wp.Text, liveFont, c.Brush, textLeft + wp.X, lineY + dy, c.LiveFormat);
                        }
                    }
                }
            }
            finally { g.Restore(saved); }
        }

        internal static Color Colour(Color colour, float opacity)
        { return Color.FromArgb((int)Math.Round(Math.Max(0f, Math.Min(1f, opacity)) * 255), colour); }
    }
}
