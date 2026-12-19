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
        private readonly float[] barLimits = new float[OverlayMotion.Bars];
        private RectangleF limitsShape;
        private PointF limitsWave;
        private Font captionFont;
        private float captionFontScale = -1f;
        private Font liveFont;
        private float liveFontScale = -1f;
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
            // Pixels, not points: on a system-DPI-aware process a point size is scaled by Windows again,
            // so above 100% the text came out far too big and long messages were cut off.
            captionFont = new Font("Segoe UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            return captionFont;
        }

        internal Font GetLiveFont(float scale)
        {
            if (liveFont != null && Math.Abs(liveFontScale - scale) < 0.001f) return liveFont;
            if (liveFont != null) liveFont.Dispose();
            liveFontScale = scale;
            liveFont = new Font("Segoe UI", 14f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            return liveFont;
        }

        // Only worked out again when the pill or the waveform in it changes its size.
        internal float[] BarLimits(RectangleF shape, float left, float span, float bar, float scale)
        {
            PointF wave = new PointF(left, span);
            if (shape == limitsShape && wave == limitsWave) return barLimits;
            limitsShape = shape;
            limitsWave = wave;
            for (int i = 0; i < barLimits.Length; i++)
                barLimits[i] = OverlayMotion.BarLimit(shape.Width, shape.Height, scale, OverlayMotion.BarX(left, span, bar, i) + bar / 2f - shape.X, bar);
            return barLimits;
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

        // The exact advance width, without the side bearing MeasureTextWidth adds.
        internal float MeasureAlertWidth(string text, float scale)
        {
            return EnsureMeasureGraphics().MeasureString(text, GetCaptionFont(scale), 10000, LiveFormat).Width;
        }

        internal float MeasureLiveWordWidth(string text, float scale)
        {
            if (String.IsNullOrEmpty(text)) return 0f;
            return EnsureMeasureGraphics().MeasureString(text, GetLiveFont(scale), 10000, LiveFormat).Width;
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
            if (measureGraphics != null) { measureGraphics.Dispose(); measureGraphics = null; }
            if (measureBitmap != null) { measureBitmap.Dispose(); measureBitmap = null; }
        }
    }

    // Shared by the real layered window and the offline frame capture.
    internal static class OverlayVisual
    {
        internal const float PausedSignWidth = 18f;    // what the two amber bars add to the pill
        private const float DotsTuck = 50f;
        private const float DotCentre = 14.5f, DotRadius = 2.7f;
        private const float WarningRightPadding = 14f;
        private const float WarningMaxExtra = 228f; // keeps the widest warning pill inside the caption surface

        [ThreadStatic]
        private static OverlayDrawCache threadCache;

        private static OverlayDrawCache GetCache(OverlayDrawCache cache)
        {
            if (cache != null) return cache;
            if (threadCache == null) threadCache = new OverlayDrawCache();
            return threadCache;
        }

        // Extra pill width a recording warning needs to the right of the stock dot and waveform.
        // Even, so the widened pill keeps the stock pill's pixel alignment when it is centred.
        internal static int RecordingWarningWidth(string warning, float scale, OverlayDrawCache cache)
        {
            if (String.IsNullOrEmpty(warning)) return 0;
            float extra = Math.Min(WarningMaxExtra * scale,
                GetCache(cache).MeasureTextWidth(warning, scale) + (WarningRightPadding + 4f) * scale);
            int width = (int)Math.Ceiling(extra);
            return width + width % 2;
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
            Pill(g, bounds, opacity, redAccent, cache, cornerRadius, Color.Empty, 0f);
        }

        // tint colours the border while an alert shows.
        internal static void Pill(Graphics g, RectangleF bounds, float opacity, bool redAccent, OverlayDrawCache cache, float cornerRadius, Color tint, float tintAmount)
        {
            OverlayDrawCache c = GetCache(cache);
            float r = Math.Max(0f, Math.Min(bounds.Height / 2f, cornerRadius));
            Logo.FillRounded(c.PillPath, bounds, r);
            c.Brush.Color = Colour(Theme.Window, opacity);
            g.FillPath(c.Brush, c.PillPath);
            RectangleF border = bounds; border.Inflate(-0.5f, -0.5f);
            Color borderColor = redAccent ? Color.FromArgb(180, 56, 48) : Theme.Line;
            if (tintAmount > 0f) borderColor = Mix(borderColor, tint, tintAmount);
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
            Content(g, bounds, mode, compact, caption, bars, youLevel, themLevel, seconds, opacity, animate, cache,
                animate ? OverlayMotion.Breath(seconds) : 0f, bounds);
        }

        // breath: how far the recording dot has swelled, 0..1. shape: the whole pill, which is wider than
        // the content while it shows an alert.
        internal static void Content(Graphics g, RectangleF bounds, OverlayMode mode, bool compact,
            string caption, float[] bars, float youLevel, float themLevel, double seconds, float opacity, bool animate,
            OverlayDrawCache cache, float breath, RectangleF shape)
        {
            if (opacity <= 0f) return;
            OverlayDrawCache c = GetCache(cache);
            GraphicsState saved = g.Save();
            try
            {
                Logo.FillRounded(c.PillPath, shape, shape.Height / 2f);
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
                    float radius = DotRadius * scale * (1f + 0.20f * breath);
                    c.Brush.Color = Colour(Theme.Recording, opacity * (animate ? 0.86f + 0.14f * breath : 1f));
                    g.FillEllipse(c.Brush, DotCentre * scale - radius, cy - radius, radius * 2f, radius * 2f);
                    // A warning sits right of the dot and waveform, which keep their stock size.
                    float waveWidth = width;
                    if (!String.IsNullOrEmpty(caption))
                    {
                        waveWidth = Math.Min(width, OverlayMotion.RecordingWidth * scale);
                        float warningWidth = width - WarningRightPadding * scale - waveWidth;
                        if (warningWidth > 0f)
                        {
                            c.Brush.Color = Colour(Theme.Warning, opacity);
                            g.DrawString(caption, c.GetCaptionFont(scale), c.Brush,
                                new RectangleF(waveWidth, 0f, warningWidth, height), c.CaptionFormat);
                        }
                    }
                    float left = 26f * scale, span = waveWidth - left - 10f * scale;
                    if (span <= 0) return;
                    float bar = Math.Max(1f, OverlayMotion.BarWidth(span));
                    float[] limits = c.BarLimits(new RectangleF(shape.X - bounds.X, shape.Y - bounds.Y, shape.Width, shape.Height), left, span, bar, scale);
                    c.Brush.Color = Colour(Theme.Text, opacity);
                    GraphicsPath path = c.BarPath;
                    for (int i = 0; i < OverlayMotion.Bars; i++)
                    {
                        float energy = OverlayMotion.VisualEnergy(bars[i]);
                        // Fine contour keeps adjacent RMS samples individually legible;
                        // its movement is weighted by real microphone energy.
                        float contour = 0.60f + 0.40f * (float)(0.5 + 0.5 * Math.Sin(i * 2.399 + (animate ? seconds * 1.4 : 0)));
                        float barHeight = Math.Min(limits[i], OverlayMotion.BarHeight(height, energy, contour));
                        float x = OverlayMotion.BarX(left, span, bar, i);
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
                    c.Brush.Color = Colour(Theme.Recording, opacity);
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
                        c.Brush.Color = Colour(Theme.Text, opacity);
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
                        c.Brush.Color = Colour(Theme.Text, opacity * (0.35f + 0.65f * beat));
                        g.FillEllipse(c.Brush, width / 2f + (i - 1) * 9f * scale - radius, y - radius, radius * 2f, radius * 2f);
                    }
                    return;
                }
                // Explicit launch hints and actionable setup errors retain their copy.
                c.Brush.Color = Colour(mode == OverlayMode.Error ? Theme.Error : Theme.Text, opacity);
                g.DrawString(caption, c.GetCaptionFont(scale), c.Brush,
                    new RectangleF(12f * scale, 0, Math.Max(0, width - 24f * scale), height), c.CaptionFormat);
            }
            finally { g.Restore(saved); }
        }

        // Where an alert's text starts, right of what a pill of this width already shows. Logical pixels.
        internal static float AlertLead(OverlayMode mode, bool compact, float width)
        {
            if (compact) return 38f;                                                                  // the X or tick
            if (mode == OverlayMode.Starting || mode == OverlayMode.Working) return (width - DotsTuck) / 2f + 23f; // the three dots
            return width - 2f;                                                                        // waveform, or a meeting's level dots
        }

        // The three dots stand in the middle of their pill; beside an alert they move up to its left end.
        internal static RectangleF Tucked(RectangleF body, OverlayMode mode, bool compact, float alertWidth, float scale)
        {
            if (!compact && alertWidth > 0f && (mode == OverlayMode.Starting || mode == OverlayMode.Working))
                body.Width = Math.Max(40f * scale, body.Width - Math.Min(alertWidth, DotsTuck * scale));
            return body;
        }

        internal static void AlertText(Graphics g, RectangleF shape, float left, PillAlertText alert, bool crossed, float slide, float opacity, float scale, OverlayDrawCache cache)
        {
            if (alert == null || opacity <= 0f) return;
            GraphicsState saved = g.Save();
            try
            {
                Logo.FillRounded(cache.PillPath, shape, shape.Height / 2f);
                g.SetClip(cache.PillPath, CombineMode.Intersect);
                float edge = left - 6f * scale; // it comes out from behind the content, never over it
                g.SetClip(new RectangleF(edge, shape.Top, Math.Max(0f, shape.Right - edge), shape.Height), CombineMode.Intersect);
                Font font = cache.GetCaptionFont(scale);
                cache.Brush.Color = Colour(!alert.IsError ? Theme.Warning : crossed ? Theme.Text : Theme.Error, opacity);
                float x = left - 14f * scale * slide, y = shape.Top + (shape.Height - font.GetHeight(g)) / 2f - scale; // centres the capitals, not the line box
                g.DrawString(alert.Text, font, cache.Brush, slide == 0f ? (float)Math.Round(x) : x, (float)Math.Round(y), cache.LiveFormat);
            }
            finally { g.Restore(saved); }
        }

        // left: where the pill's own content ends.
        internal static void PausedSign(Graphics g, float left, RectangleF shape, float scale, float opacity, OverlayDrawCache cache)
        {
            float bar = 2.5f * scale, height = 10f * scale, y = shape.Top + (shape.Height - height) / 2f;
            GraphicsState saved = g.Save();
            try
            {
                // The sign fades while the pill still widens for it.
                Logo.FillRounded(cache.PillPath, shape, shape.Height / 2f);
                g.SetClip(cache.PillPath, CombineMode.Intersect);
                cache.Brush.Color = Colour(Theme.Warning, opacity);
                for (int i = 0; i < 2; i++)
                {
                    Logo.FillRounded(cache.BarPath, new RectangleF(left + (i * 5f - 3f) * scale, y, bar, height), bar / 2f);
                    g.FillPath(cache.Brush, cache.BarPath);
                }
            }
            finally { g.Restore(saved); }
        }

        private static Color Mix(Color a, Color b, float t)
        {
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        private static void Result(Graphics g, OverlayDrawCache c, float width, float height, bool success, float progress, float opacity)
        {
            float unit = height / OverlayMotion.Height;
            float cx = width / 2f, cy = height / 2f;
            Pen pen = c.ResultPen;
            pen.Color = Colour(success ? Theme.Saved : Theme.Error, opacity);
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
            Color color = filledCore ? Theme.Text : Theme.Muted;
            brush.Color = Colour(color, alpha);
            g.FillEllipse(brush, cx - radius, cy - radius, radius * 2f, radius * 2f);
        }

        private static void Stroke(Graphics g, Pen pen, PointF a, PointF b, float progress)
        {
            if (progress > 0f) g.DrawLine(pen, a, new PointF(a.X + (b.X - a.X) * progress, a.Y + (b.Y - a.Y) * progress));
        }

        internal static void LiveCaptionCard(Graphics g, RectangleF bounds, LiveCaptionBlock block,
            double seconds, float opacity, bool animate, float scale, OverlayDrawCache cache)
        {
            if (opacity <= 0f || bounds.Width <= 1f || bounds.Height <= 1f) return;
            OverlayDrawCache c = GetCache(cache);
            float radius = LiveCaptionLayout.CornerRadius * scale;
            Pill(g, bounds, opacity, false, c, radius);

            GraphicsState saved = g.Save();
            try
            {
                Logo.FillRounded(c.PillPath, bounds, radius);
                g.SetClip(c.PillPath, CombineMode.Intersect);
                Font font = c.GetLiveFont(scale);
                float lineHeight = LiveCaptionLayout.LineHeight * scale;
                // Lines hang from the top padding so a growing card reveals the second line.
                float firstLineY = bounds.Top + LiveCaptionLayout.VerticalPadding * scale + (lineHeight - font.GetHeight(g)) / 2f;
                for (int i = 0; i < block.Lines.Count; i++)
                {
                    LiveCaptionLine line = block.Lines[i];
                    float x = bounds.Left + (bounds.Width - line.Width) / 2f;
                    float y = firstLineY + i * lineHeight;
                    foreach (LiveWordPlacement word in line.Words)
                    {
                        float wordOpacity = opacity * LiveCaptionAnimator.WordOpacity(word.AppearedAt, seconds, animate);
                        if (wordOpacity <= 0.01f) continue;
                        float slide = LiveCaptionAnimator.WordSlideOffset(word.AppearedAt, seconds, scale, animate);
                        // Confirmed words are bright; the not-yet-confirmed tail is muted.
                        c.Brush.Color = Colour(word.Tentative ? Theme.Muted : Theme.Text, wordOpacity);
                        g.DrawString(word.Text, font, c.Brush, x + word.X, y + slide, c.LiveFormat);
                    }
                }
            }
            finally { g.Restore(saved); }
        }

        internal static Color Colour(Color colour, float opacity)
        { return Color.FromArgb((int)Math.Round(Math.Max(0f, Math.Min(1f, opacity)) * 255), colour); }
    }
}
