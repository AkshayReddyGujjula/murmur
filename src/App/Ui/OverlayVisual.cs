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
        private Font captionFont;
        private float captionFontScale = -1f;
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
        }

        internal Font GetCaptionFont(float scale)
        {
            if (captionFont != null && Math.Abs(captionFontScale - scale) < 0.001f) return captionFont;
            if (captionFont != null) captionFont.Dispose();
            captionFontScale = scale;
            captionFont = new Font("Segoe UI", 9f * scale, FontStyle.Regular, GraphicsUnit.Point);
            return captionFont;
        }

        internal float MeasureTextWidth(string text, float scale)
        {
            if (String.IsNullOrEmpty(text)) return 0f;
            if (measureBitmap == null)
            {
                measureBitmap = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
                measureGraphics = Graphics.FromImage(measureBitmap);
            }
            return measureGraphics.MeasureString(text, GetCaptionFont(scale)).Width;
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
            if (captionFont != null) { captionFont.Dispose(); captionFont = null; }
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
            OverlayDrawCache c = GetCache(cache);
            Logo.FillRounded(c.PillPath, bounds, bounds.Height / 2f);
            c.Brush.Color = Colour(Color.Black, opacity);
            g.FillPath(c.Brush, c.PillPath);
            RectangleF border = bounds; border.Inflate(-0.5f, -0.5f);
            Color borderColor = redAccent ? Color.FromArgb(180, 56, 48) : Color.FromArgb(42, 42, 42);
            Logo.FillRounded(c.BorderPath, border, border.Height / 2f);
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

        internal static Color Colour(Color colour, float opacity)
        { return Color.FromArgb((int)Math.Round(Math.Max(0f, Math.Min(1f, opacity)) * 255), colour); }
    }
}
