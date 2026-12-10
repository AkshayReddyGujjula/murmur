using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Ui
{
    public sealed class OverlayWindow : Form
    {
        private const int BarCount = OverlayMotion.Bars;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExTopMost = 0x00000008;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExLayered = 0x00080000;
        private const int SwShowNoActivate = 4;
        private const int SwHide = 0;
        private const int SwpNoSize = 0x0001;
        private const int SwpNoMove = 0x0002;
        private const int SwpNoActivate = 0x0010;
        private const int SwpShowWindow = 0x0040;
        private const int MonitorDefaultToNearest = 2;

        private readonly Timer timer;
        private readonly object sync = new object();
        private readonly WaveHistory wave;
        private readonly OverlayState state;
        private readonly OverlayFramePresenter presenter;
        private OverlayDrawCache drawCache;
        private readonly Stopwatch animation = Stopwatch.StartNew();
        private readonly WaveMotion animatedWave = new WaveMotion();
        private readonly float[] samples = new float[BarCount];
        private SizeF fromSize, targetSize;
        private OverlayMode previousMode;
        private string previousCaption = String.Empty;
        private bool compactResult, previousCompact, animate = true;
        private double lastTick, nextWaveSample;
        private long levelAt;

        private string caption;
        private float pendingLevel;
        private bool hasLevel;
        private float pendingYouLevel, pendingThemLevel;
        private float smoothYouLevel, smoothThemLevel;
        private long meetingLevelAt;
        private bool faulted;
        private bool disposed;
        private readonly LiveCaptionAnimator liveCaption = new LiveCaptionAnimator();
        private readonly LivePillSizeSpring liveSize = new LivePillSizeSpring();
        private OverlayLivePreviewKind liveKind;
        private LiveCaptionBlock liveBlock;
        private bool liveSettledFinal;
        private float liveScale = 1f;

        public OverlayWindow() : this(null)
        {
        }

        internal OverlayWindow(OverlayFramePresenter framePresenter)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Theme.Window;
            Text = "Murmur";
            Size = new Size(1, 1);

            state = new OverlayState();
            caption = String.Empty;
            wave = new WaveHistory(BarCount);
            presenter = framePresenter ?? new OverlayFramePresenter();
            timer = new Timer();
            timer.Interval = 15;
            timer.Tick += OnTick;
        }

        // Raised once per window when native presentation fails. The overlay has already
        // stopped its animation and hidden itself when this fires; the host should log it.
        public event Action<string> Fault;

        public bool PlaceAtTop { get; set; }

        public OverlayMode Mode
        {
            get { return state.Mode; }
        }

        public bool IsShowing
        {
            get { return state.IsShowing; }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= WsExLayered | WsExNoActivate | WsExToolWindow | WsExTopMost | WsExTransparent;
                return parameters;
            }
        }

        public void PushLevel(float level)
        {
            if (disposed) return;
            if (Single.IsNaN(level) || level < 0f) level = 0f;
            if (level > 1f) level = 1f;
            lock (sync)
            {
                pendingLevel = level;
                hasLevel = true;
                levelAt = Stopwatch.GetTimestamp();
            }
        }

        public void PushMeetingLevels(float youLevel, float themLevel)
        {
            if (disposed) return;
            if (Single.IsNaN(youLevel) || youLevel < 0f) youLevel = 0f;
            if (youLevel > 1f) youLevel = 1f;
            if (Single.IsNaN(themLevel) || themLevel < 0f) themLevel = 0f;
            if (themLevel > 1f) themLevel = 1f;
            lock (sync)
            {
                pendingYouLevel = youLevel;
                pendingThemLevel = themLevel;
                meetingLevelAt = Stopwatch.GetTimestamp();
            }
        }

        // Updates the meeting pill text (e.g. elapsed timer) without restarting the entrance spring.
        public void UpdateMeetingCaption(string text)
        {
            if (disposed || state.Mode != OverlayMode.Meeting) return;
            string next = text ?? String.Empty;
            if (next == caption) return;
            caption = next;
            AccessibleName = "Meeting recording " + caption;
            float scale = GetScale();
            Size measured = Measure(OverlayMode.Meeting, caption, scale, EnsureDrawCache());
            if (Math.Abs(measured.Width - targetSize.Width) > 8f)
            {
                fromSize = targetSize;
                targetSize = measured;
                ApplyBounds();
            }
            Render(animation.Elapsed.TotalSeconds);
        }

        public void ShowMode(OverlayMode overlayMode, string text)
        {
            ShowModeCore(overlayMode, text, false);
        }

        public void ShowResult(bool copied, string description)
        {
            ShowModeCore(copied ? OverlayMode.Done : OverlayMode.Error, description, true);
        }

        // Updates the live preview content inside the active Recording pill without restarting the
        // entrance animation. Width and height ease smoothly via LivePillSizeSpring and new words fade in.
        public void SetLivePreview(OverlayLivePreviewKind kind, string committed, string tentative, int previewStrideMs = 0)
        {
            if (disposed || state.Mode != OverlayMode.Recording) return;
            if (kind == OverlayLivePreviewKind.None)
            {
                ClearLivePreviewState();
                return;
            }
            double now = animation.Elapsed.TotalSeconds;
            bool entering = liveKind == OverlayLivePreviewKind.None;
            liveKind = kind;
            liveSettledFinal = false;
            liveScale = GetScale();
            OverlayDrawCache cache = EnsureDrawCache();
            if (kind == OverlayLivePreviewKind.TypingLive)
                liveCaption.Reset();
            else
                liveCaption.Update(kind == OverlayLivePreviewKind.TypingLiveTentative ? "" : committed, tentative, now, previewStrideMs);

            RebuildLiveLayout(cache);
            if (entering)
            {
                SizeF startSize = targetSize.Width > 0
                    ? OverlayMotion.Bounds(Width, Height, fromSize, targetSize, now, animate).Size
                    : new SizeF(OverlayMotion.RecordingWidth * liveScale, OverlayMotion.Height * liveScale);
                liveSize.Snap(startSize.Width, startSize.Height);
                EnsureLiveCanvasBounds();
            }
            Render(now);
        }

        // Drops tentative words at key-up and keeps committed text steady in Working mode while
        // the final decode runs, so the pill does not shrink and re-expand before the final swap.
        public void FreezeLivePreviewForFinal(string committed)
        {
            if (disposed) return;
            if (liveKind == OverlayLivePreviewKind.None || String.IsNullOrWhiteSpace(committed))
            {
                ShowMode(OverlayMode.Working, "");
                return;
            }
            liveScale = GetScale();
            OverlayDrawCache cache = EnsureDrawCache();
            previousMode = state.Mode;
            state.Enter(OverlayMode.Working, DateTime.UtcNow);
            caption = committed;
            AccessibleName = committed;
            compactResult = false;
            liveKind = OverlayLivePreviewKind.Caption;
            liveSettledFinal = false;
            liveCaption.SetFinal(committed, animation.Elapsed.TotalSeconds);
            RebuildLiveLayout(cache);
            Render(animation.Elapsed.TotalSeconds);
            if (state.Mode == OverlayMode.Hidden) return;
            ShowNoActivate();
            if (!timer.Enabled) timer.Start();
        }

        // Swaps the caption pill once to the final transcript text in full colour, then auto-hides.
        public void ShowLivePreviewFinal(string finalText)
        {
            if (disposed) return;
            string text = (finalText ?? String.Empty).Trim();
            if (text.Length == 0)
            {
                ShowResult(true, "Copied");
                return;
            }
            liveScale = GetScale();
            OverlayDrawCache cache = EnsureDrawCache();
            float prevW = liveSize.CurrentWidth > 0 ? liveSize.CurrentWidth : targetSize.Width;
            float prevH = liveSize.CurrentHeight > 0 ? liveSize.CurrentHeight : targetSize.Height;
            previousMode = state.Mode;
            state.Enter(OverlayMode.Done, DateTime.UtcNow);
            caption = text;
            AccessibleName = text;
            compactResult = false;
            liveKind = OverlayLivePreviewKind.Caption;
            liveSettledFinal = true;
            liveCaption.SetFinal(text, 0.0);
            RebuildLiveLayout(cache);
            if (prevW > 0 && prevH > 0) liveSize.Snap(prevW, prevH);
            EnsureLiveCanvasBounds();
            animation.Restart();
            lastTick = 0;
            if (timer.Interval != 15) timer.Interval = 15;
            Render(0.0);
            if (state.Mode == OverlayMode.Hidden) return;
            ShowNoActivate();
            if (!timer.Enabled) timer.Start();
        }

        public void ClearLivePreview()
        {
            ClearLivePreviewState();
        }

        private void ClearLivePreviewState()
        {
            liveKind = OverlayLivePreviewKind.None;
            liveBlock = null;
            liveSettledFinal = false;
            liveCaption.Reset();
        }

        private void RebuildLiveLayout(OverlayDrawCache cache)
        {
            Screen screen = Screen.FromPoint(Cursor.Position);
            Rectangle area = screen.WorkingArea;
            int margin = (int)Math.Round(22f * liveScale);
            float maxAvail = Math.Max(OverlayMotion.RecordingWidth * liveScale, area.Width - margin * 2 - 4f * liveScale);
            float capW = Math.Min(LiveCaptionLayout.MaxCaptionPillWidth * liveScale, maxAvail);
            bool showTag = !liveSettledFinal && (liveKind == OverlayLivePreviewKind.TypingLive || liveKind == OverlayLivePreviewKind.TypingLiveTentative);
            string tagText = liveCaption.HasText ? "TYPING LIVE ·" : "TYPING LIVE";
            float tagW = showTag ? cache.MeasureLiveTagWidth(tagText, liveScale) : 0f;
            float leftPad = (liveSettledFinal ? 36f : LiveCaptionLayout.TextLeftFromEdge) * liveScale;
            float prefixW = liveKind == OverlayLivePreviewKind.TypingLiveTentative && liveCaption.HasText ? tagW + 6f * liveScale : 0f;
            float maxTextW = Math.Max(40f * liveScale, capW - leftPad - LiveCaptionLayout.RightPad * liveScale - prefixW);
            float spaceW = Math.Max(3f * liveScale, cache.MeasureLiveWordWidth(" ", liveScale));
            float lineH = LiveCaptionLayout.LineHeightLogical * liveScale;
            liveBlock = LiveCaptionLayout.Wrap(
                liveCaption.Tokens,
                delegate(string word) { return cache.MeasureLiveWordWidth(word, liveScale); },
                spaceW,
                maxTextW,
                lineH,
                2);
            SizeF pill = LiveCaptionLayout.ComputePillSize(liveKind, liveBlock, tagW, liveScale, maxAvail);
            if (liveSettledFinal && liveBlock.Lines.Count > 0)
            {
                float settledW = Math.Max(LiveCaptionLayout.MinCaptionPillWidth * liveScale,
                    Math.Min(capW, leftPad + LiveCaptionLayout.RightPad * liveScale + liveBlock.ContentWidth));
                float settledH = (liveBlock.Lines.Count >= 2 ? LiveCaptionLayout.TwoLineHeight : LiveCaptionLayout.SingleLineHeight) * liveScale;
                pill = new SizeF(settledW, settledH);
            }
            liveSize.SetTarget(pill.Width, pill.Height);
            targetSize = pill;
        }

        private void EnsureLiveCanvasBounds()
        {
            Screen screen = Screen.FromPoint(Cursor.Position);
            Rectangle area = screen.WorkingArea;
            int margin = (int)Math.Round(22f * liveScale);
            int maxW = Math.Max(64, area.Width - margin * 2);
            int neededW = Math.Min(maxW, (int)Math.Ceiling(LiveCaptionLayout.MaxCaptionPillWidth * liveScale + 8f * liveScale));
            int neededH = (int)Math.Ceiling(LiveCaptionLayout.TwoLineHeight * liveScale + 6f * liveScale);
            if (Width >= neededW && Height >= neededH) return;
            Size size = new Size(Math.Max(Width, neededW), Math.Max(Height, neededH));
            Rectangle bounds = OverlayLayout.Place(area, size, PlaceAtTop, margin);
            SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        private void ShowModeCore(OverlayMode overlayMode, string text, bool compact)
        {
            if (disposed) return;
            bool wasShowing = state.IsShowing;
            SizeF current = targetSize.Width > 0
                ? OverlayMotion.Bounds(Width, Height, fromSize, targetSize, animation.Elapsed.TotalSeconds, animate).Size : SizeF.Empty;
            previousMode = state.Mode;
            previousCaption = caption;
            previousCompact = compactResult;
            ClearLivePreviewState();
            state.Enter(overlayMode, DateTime.UtcNow);
            caption = text == null ? String.Empty : text;
            AccessibleName = caption;
            compactResult = compact;

            if (overlayMode == OverlayMode.Hidden)
            {
                timer.Stop();
                if (IsHandleCreated) ShowWindow(Handle, SwHide);
                return;
            }

            bool enabled;
            animate = !SystemParametersInfo(0x1042, 0, out enabled, 0) || enabled; // SPI_GETCLIENTAREAANIMATION
            float scale = GetScale();
            int resultSize = (int)Math.Round(OverlayMotion.Height * scale);
            targetSize = compact ? new Size(resultSize, resultSize) : Measure(overlayMode, caption, scale, EnsureDrawCache());
            fromSize = wasShowing && current.Width > 0 ? current : new SizeF(targetSize.Width * 0.82f, targetSize.Height * 0.92f);
            animation.Restart(); lastTick = 0; nextWaveSample = 0;
            if (timer.Interval != 15) timer.Interval = 15;

            if (overlayMode == OverlayMode.Recording)
            {
                lock (sync)
                {
                    ResetWave();
                    pendingLevel = 0f;
                    hasLevel = false;
                    animatedWave.Clear();
                }
            }
            else if (overlayMode == OverlayMode.Meeting)
            {
                lock (sync)
                {
                    pendingYouLevel = 0f;
                    pendingThemLevel = 0f;
                    smoothYouLevel = 0f;
                    smoothThemLevel = 0f;
                    meetingLevelAt = 0;
                }
            }

            ApplyBounds();
            Render(0.0);
            if (state.Mode == OverlayMode.Hidden) return; // Render failed and already concealed the window
            ShowNoActivate();
            if (!timer.Enabled) timer.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                timer.Stop();
                timer.Tick -= OnTick;
                timer.Dispose();
                presenter.Dispose();
                if (drawCache != null) { drawCache.Dispose(); drawCache = null; }
            }
            base.Dispose(disposing);
        }

        private OverlayDrawCache EnsureDrawCache()
        {
            if (drawCache == null) drawCache = new OverlayDrawCache();
            return drawCache;
        }

        private void ResetWave()
        {
            for (int index = 0; index < BarCount; index++) wave.Push(0f);
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (state.Mode == OverlayMode.Hidden)
            {
                timer.Stop();
                return;
            }

            DateTime now = DateTime.UtcNow;
            double seconds = animation.Elapsed.TotalSeconds;
            if (state.ShouldHide(now))
            {
                ShowMode(OverlayMode.Hidden, null);
                return;
            }

            if (state.Mode == OverlayMode.Recording)
            {
                if (seconds >= nextWaveSample)
                {
                    float level;
                    lock (sync)
                    {
                        double age = (Stopwatch.GetTimestamp() - levelAt) / (double)Stopwatch.Frequency;
                        level = hasLevel && age < 0.18 ? pendingLevel : 0f;
                    }
                    wave.Push(level);
                    wave.CopyTo(samples);
                    nextWaveSample = seconds + 1.0 / 45.0;
                }
                animatedWave.Step(samples, seconds - lastTick);
                if (liveKind != OverlayLivePreviewKind.None)
                    liveSize.Step(seconds - lastTick, animate);
            }
            else if ((state.Mode == OverlayMode.Done && liveSettledFinal)
                || (state.Mode == OverlayMode.Working && liveKind != OverlayLivePreviewKind.None))
            {
                liveSize.Step(seconds - lastTick, animate);
            }
            else if (state.Mode == OverlayMode.Meeting)
            {
                float targetYou, targetThem;
                lock (sync)
                {
                    double age = meetingLevelAt > 0 ? (Stopwatch.GetTimestamp() - meetingLevelAt) / (double)Stopwatch.Frequency : 99.0;
                    targetYou = age < 0.25 ? pendingYouLevel : 0f;
                    targetThem = age < 0.25 ? pendingThemLevel : 0f;
                }
                smoothYouLevel = SmoothDot(smoothYouLevel, targetYou);
                smoothThemLevel = SmoothDot(smoothThemLevel, targetThem);
                // Once the entrance spring settles, 30 fps keeps the long-running meeting pill light.
                if (seconds >= 0.6 && timer.Interval != 33) timer.Interval = 33;
            }
            lastTick = seconds;
            Render(seconds);
        }

        private void ApplyBounds()
        {
            Screen screen = Screen.FromPoint(Cursor.Position);
            float scale = GetScale();
            Rectangle area = screen.WorkingArea;
            int margin = (int)Math.Round(22f * scale); // 2px transparent animation inset retains the visible 24px margin
            // Keep one reusable surface through the normal recording/loading/result
            // sequence. Only the drawn silhouette morphs, not the native DIB size.
            Size size = new Size((int)Math.Ceiling(Math.Max(OverlayMotion.RecordingWidth * scale, Math.Max(fromSize.Width, targetSize.Width)) + 4f * scale),
                (int)Math.Ceiling(Math.Max(fromSize.Height, targetSize.Height) + 4f * scale));
            int maximumWidth = area.Width - margin * 2;
            if (maximumWidth > 64 && size.Width > maximumWidth) size.Width = maximumWidth;
            Rectangle bounds = OverlayLayout.Place(area, size, PlaceAtTop, margin);
            SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        private void Render(double seconds)
        {
            if (disposed || state.Mode == OverlayMode.Hidden) return;
            RenderFrame(seconds, Handle, Width, Height);
        }

        // Test seam: draws and presents at explicit dimensions without creating or showing a
        // window handle. The injected presenter decides what the native layer does.
        internal void RenderForTests(int width, int height)
        {
            RenderFrame(0.0, IntPtr.Zero, width, height);
        }

        // Test seam: exercises the normal Render guard without changing the overlay mode.
        internal void RenderIfShowingForTests()
        {
            Render(0.0);
        }

        internal bool TimerEnabledForTests
        {
            get { return timer.Enabled; }
        }

        internal void StartTimerForTests()
        {
            if (!disposed && !timer.Enabled) timer.Start();
        }

        private void RenderFrame(double seconds, IntPtr target, int width, int height)
        {
            if (width <= 0 || height <= 0) return;

            try
            {
                presenter.EnsureFrame(width, height);
                Graphics graphics = presenter.FrameGraphics;
                graphics.Clear(Color.Transparent);
                DrawVisual(graphics, width, height, seconds);
                presenter.Present(target, Left, Top);
            }
            catch (Exception error)
            {
                Fail("Overlay presentation failed: " + error.Message);
            }
        }

        private void Fail(string message)
        {
            bool notify;
            lock (sync)
            {
                notify = !faulted;
                faulted = true;
            }

            timer.Stop();
            state.Enter(OverlayMode.Hidden, DateTime.UtcNow);
            if (IsHandleCreated) ShowWindow(Handle, SwHide);

            if (!notify) return;
            Action<string> handler = Fault;
            if (handler == null) return;
            try
            {
                handler(String.IsNullOrEmpty(message) ? "Overlay presentation failed." : message);
            }
            catch (Exception)
            {
                // A logging or tray handler must never take the UI thread down with it.
            }
        }

        private void DrawVisual(Graphics graphics, int width, int height, double seconds)
        {
            OverlayDrawCache cache = EnsureDrawCache();
            if (targetSize.Width <= 0)
            {
                OverlayVisual.Pill(graphics, new RectangleF(0, 0, width, height), 1f, false, cache);
                return;
            }
            if (liveKind != OverlayLivePreviewKind.None
                && ((state.Mode == OverlayMode.Recording && (liveCaption.HasText || liveKind == OverlayLivePreviewKind.TypingLive || liveKind == OverlayLivePreviewKind.TypingLiveTentative))
                    || (state.Mode == OverlayMode.Working && liveCaption.HasText)
                    || (state.Mode == OverlayMode.Done && liveSettledFinal)))
            {
                double liveDuration = state.Mode == OverlayMode.Done ? OverlayState.DoneHideSeconds : Double.MaxValue;
                float liveOpacity = OverlayMotion.EntranceOpacity(previousMode == OverlayMode.Hidden, seconds, animate)
                    * (animate ? OverlayMotion.Ease((liveDuration - seconds) / 0.18) : 1f);
                RectangleF livePill = LiveCaptionLayout.AnchorBounds(width, height, liveSize.CurrentWidth, liveSize.CurrentHeight, PlaceAtTop, liveScale);
                float radius = LiveCaptionLayout.CornerRadius(livePill.Height, liveScale);
                OverlayVisual.Pill(graphics, livePill, liveOpacity, false, cache, radius);
                OverlayVisual.LivePreviewContent(graphics, livePill, radius, liveKind, liveBlock,
                    animatedWave.Values, seconds, liveOpacity, animate, liveSettledFinal, liveScale, cache);
                return;
            }
            RectangleF pill = OverlayMotion.Bounds(width, height, fromSize, targetSize, seconds, animate);
            double duration = state.Mode == OverlayMode.Done ? OverlayState.DoneHideSeconds
                : state.Mode == OverlayMode.Error ? OverlayState.ErrorHideSeconds : Double.MaxValue;
            float opacity = OverlayMotion.EntranceOpacity(previousMode == OverlayMode.Hidden, seconds, animate)
                * (animate ? OverlayMotion.Ease((duration - seconds) / 0.18) : 1f);
            float exit = animate ? OverlayMotion.Ease((duration - seconds) / 0.18) : 1f;
            float shrink = 0.94f + 0.06f * exit;
            pill.Inflate(-pill.Width * (1f - shrink) / 2f, -pill.Height * (1f - shrink) / 2f);
            OverlayVisual.Pill(graphics, pill, opacity, state.Mode == OverlayMode.Meeting, cache);
            float blend = animate ? OverlayMotion.Ease(seconds / 0.16) : 1f;
            if (previousMode != OverlayMode.Hidden && blend < 1f)
                OverlayVisual.Content(graphics, pill, previousMode, previousCompact, previousCaption,
                    animatedWave.Values, smoothYouLevel, smoothThemLevel, 0.6, opacity * (1f - blend), animate, cache);
            OverlayVisual.Content(graphics, pill, state.Mode, compactResult, caption,
                animatedWave.Values, smoothYouLevel, smoothThemLevel, seconds, opacity * blend, animate, cache);
        }

        private static Size Measure(OverlayMode overlayMode, string text, float scale, OverlayDrawCache cache)
        {
            int height = (int)Math.Round(OverlayMotion.Height * scale);
            switch (overlayMode)
            {
                case OverlayMode.Recording:
                    return new Size((int)Math.Round(OverlayMotion.RecordingWidth * scale), height);
                case OverlayMode.Meeting:
                {
                    float width = cache.MeasureTextWidth(string.IsNullOrEmpty(text) ? "00:00" : text, scale) + 64f * scale;
                    int minimum = (int)Math.Round(132f * scale);
                    int maximum = (int)Math.Round(380f * scale);
                    int w = (int)Math.Ceiling(width);
                    if (w < minimum) w = minimum;
                    if (w > maximum) w = maximum;
                    return new Size(w, height);
                }
                case OverlayMode.Starting:
                case OverlayMode.Working:
                    return new Size((int)Math.Round(110f * scale), height);
                case OverlayMode.Done:
                {
                    float width = 28f * scale + cache.MeasureTextWidth(text, scale);
                    int minimum = (int)Math.Round(96f * scale);
                    return new Size(Math.Max((int)Math.Ceiling(width), minimum), height);
                }
                case OverlayMode.Error:
                {
                    int width = (int)Math.Ceiling(cache.MeasureTextWidth(text, scale) + 28f * scale);
                    int minimum = (int)Math.Round(80f * scale);
                    int maximum = (int)Math.Round(420f * scale);
                    if (width < minimum) width = minimum;
                    if (width > maximum) width = maximum;
                    return new Size(width, height);
                }
                default:
                    return new Size((int)Math.Round(96f * scale), height);
            }
        }

        private static float GetScale()
        {
            try
            {
                POINT cursor;
                if (GetCursorPos(out cursor))
                {
                    IntPtr monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
                    if (monitor != IntPtr.Zero)
                    {
                        uint dpiX;
                        uint dpiY;
                        if (GetDpiForMonitor(monitor, 0, out dpiX, out dpiY) == 0 && dpiX > 0)
                            return ClampScale(dpiX / 96f);
                    }
                }
            }
            catch (DllNotFoundException)
            {
            }
            catch (EntryPointNotFoundException)
            {
            }

            try
            {
                using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero))
                {
                    return ClampScale(graphics.DpiX / 96f);
                }
            }
            catch (Exception)
            {
            }
            return 1f;
        }

        private static float SmoothDot(float current, float target)
        {
            return target > current ? current + (target - current) * 0.45f : current + (target - current) * 0.16f;
        }

        private static float ClampScale(float value)
        {
            if (Single.IsNaN(value) || value <= 0f) return 1f;
            if (value < 1f) return 1f;
            if (value > 4f) return 4f;
            return value;
        }

        private void ShowNoActivate()
        {
            IntPtr handle = Handle;
            ShowWindow(handle, SwShowNoActivate);
            SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpNoActivate | SwpShowWindow);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr handle, int command);

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        private static extern bool SystemParametersInfo(uint action, uint parameter, out bool value, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(
            IntPtr handle,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            int flags);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    }
}
