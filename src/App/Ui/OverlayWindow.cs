using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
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
        private const double CaptionFadeSeconds = 0.12;
        private const double PillGlideSeconds = 0.22;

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
        private LiveCaptionBlock liveBlock;
        private int liveVisibleWords;
        private double liveCaptionAt;
        private SizeF cardSize, cardTarget;     // eased caption card size; Empty while no card is drawn
        private LiveCaptionBlock fadingBlock;   // last caption block, fading out after the caption was dropped
        private long fadingSince;
        private bool stackReserved;             // keeps the caption surface (and pill position) for the rest of the take
        private float liftFrom;                 // pill glide: starts this many pixels lower and eases to the top slot
        private long liftSince;
        private IntPtr monitor;
        private Rectangle workArea;
        private float displayScale = 1f;
        private int voiceCanvasHeight;
        private bool placeAtTop, layoutDirty;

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

        public bool PlaceAtTop
        {
            get { return placeAtTop; }
            set
            {
                if (placeAtTop == value) return;
                placeAtTop = value;
                layoutDirty = true;
            }
        }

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
            Size measured = Measure(OverlayMode.Meeting, caption, displayScale, EnsureDrawCache());
            if (Math.Abs(measured.Width - targetSize.Width) > 8f)
            {
                fromSize = targetSize;
                targetSize = measured;
                ApplyBounds(false);
            }
            Render(animation.Elapsed.TotalSeconds);
        }

        // Shows a short warning (e.g. "1 min left") on the recording pill, or removes it when empty.
        // UI thread only. The take's waveform, animation clock and live caption card carry on
        // untouched; the next ShowMode / ShowResult clears the warning.
        public void SetRecordingWarning(string warning)
        {
            if (disposed || state.Mode != OverlayMode.Recording) return;
            string next = warning ?? String.Empty;
            if (next == caption) return;
            caption = next;
            AccessibleName = caption.Length == 0 ? "Murmur recording" : "Murmur: " + caption;
            Size measured = Measure(OverlayMode.Recording, caption, displayScale, EnsureDrawCache());
            if (measured.Width != targetSize.Width)
            {
                fromSize = targetSize;
                targetSize = measured;
                ApplyBounds(true); // keeps a pill glide that is still running
            }
            Render(animation.Elapsed.TotalSeconds);
        }

        public void ShowMode(OverlayMode overlayMode, string text)
        {
            ShowModeCore(overlayMode, text, false);
        }

        public void ShowResult(bool copied, string description, string finalCaption = null)
        {
            ShowModeCore(copied ? OverlayMode.Done : OverlayMode.Error, description, true, copied ? finalCaption : null);
        }

        public void SetLiveCaption(string committed, string tentative, int previewStrideMs)
        {
            if (disposed || state.Mode != OverlayMode.Recording) return;
            double now = animation.Elapsed.TotalSeconds;
            liveCaption.Update(committed, tentative, now, previewStrideMs);
            UpdateRecordingCaption(now);
        }

        public void FreezeLiveCaptionForFinal(string committed)
        {
            FreezeLiveCaptionForFinal(committed, null);
        }

        public void FreezeLiveCaptionForFinal(string committed, string tentative)
        {
            ShowModeCore(OverlayMode.Working, "", false, committed, tentative);
        }

        private void UpdateRecordingCaption(double seconds)
        {
            LiveCaptionBlock previous = liveBlock;
            RebuildLiveLayout(seconds);
            if ((liveBlock != null) == (previous != null)) return;
            if (liveBlock == null) BeginCardFadeOut(previous);
            else
            {
                fadingBlock = null;
                liveCaptionAt = seconds;
            }
            ApplyBounds(true);
        }

        private void BeginCardFadeOut(LiveCaptionBlock block)
        {
            fadingBlock = animate ? block : null;
            fadingSince = Stopwatch.GetTimestamp();
            if (fadingBlock == null) cardSize = SizeF.Empty;
        }

        private static double SecondsSince(long timestamp)
        {
            return (Stopwatch.GetTimestamp() - timestamp) / (double)Stopwatch.Frequency;
        }

        // Extra downward offset of the voice pill while it glides up into its slot above a new caption card.
        private float CurrentLift()
        {
            if (liftFrom <= 0f) return 0f;
            double t = SecondsSince(liftSince) / PillGlideSeconds;
            if (t >= 1.0)
            {
                liftFrom = 0f;
                return 0f;
            }
            return liftFrom * (1f - OverlayMotion.Ease(t));
        }

        private void RebuildLiveLayout(double seconds)
        {
            liveVisibleWords = liveCaption.VisibleWordCount(seconds);
            liveBlock = null;
            if (liveVisibleWords == 0) return;

            float scale = displayScale;
            Size voice = MeasureVoiceCanvas();
            Size stack = LiveCaptionLayout.StackSize(voice, AvailableSize(), scale);
            float lineHeight = LiveCaptionLayout.LineHeight * scale;
            float cardRoom = stack.Height - voice.Height - (LiveCaptionLayout.Gap + 2f * LiveCaptionLayout.VerticalPadding) * scale;
            int maxLines = Math.Min(LiveCaptionLayout.MaxLines, (int)Math.Floor(cardRoom / lineHeight));
            float maxCardWidth = LiveCaptionLayout.MaxCardWidthFor(stack.Width, scale);
            float maxTextWidth = maxCardWidth - 2f * LiveCaptionLayout.HorizontalPadding * scale;
            OverlayDrawCache cache = EnsureDrawCache();
            LiveCaptionBlock block = LiveCaptionLayout.Wrap(liveCaption.Tokens, liveVisibleWords,
                delegate(string word) { return cache.MeasureLiveWordWidth(word, scale); },
                Math.Max(3f * scale, cache.MeasureLiveWordWidth(" ", scale)), maxTextWidth, lineHeight, maxLines);
            if (block.Lines.Count == 0) return;
            liveBlock = block;
            cardTarget = LiveCaptionLayout.CardSize(block, stack.Width, scale);
            if (cardSize.IsEmpty || !animate) cardSize = cardTarget;
        }

        private void ShowModeCore(OverlayMode overlayMode, string text, bool compact, string captionText = null, string captionTentative = null)
        {
            if (disposed) return;
            bool wasShowing = state.IsShowing;
            SizeF current = targetSize.Width > 0
                ? OverlayMotion.Bounds(Width, voiceCanvasHeight, fromSize, targetSize, animation.Elapsed.TotalSeconds, animate).Size : SizeF.Empty;
            previousMode = state.Mode;
            previousCaption = caption;
            previousCompact = compactResult;
            LiveCaptionBlock previousBlock = liveBlock;
            liveCaptionAt = liveBlock != null ? -CaptionFadeSeconds : 0.0;
            bool hasCaption = !String.IsNullOrWhiteSpace(captionText) || !String.IsNullOrWhiteSpace(captionTentative);
            if (!hasCaption) liveCaption.Reset();
            else if (!String.IsNullOrWhiteSpace(captionTentative)) liveCaption.SetFrozen(captionText, captionTentative, 0.0);
            else liveCaption.SetFinal(captionText, 0.0);
            liveBlock = null;
            liveVisibleWords = 0;
            state.Enter(overlayMode, DateTime.UtcNow);
            caption = text ?? String.Empty;
            string combinedCaption = !hasCaption ? null
                : String.IsNullOrWhiteSpace(captionTentative) ? captionText
                : String.IsNullOrWhiteSpace(captionText) ? captionTentative : captionText + " " + captionTentative;
            AccessibleName = String.IsNullOrWhiteSpace(combinedCaption) ? caption
                : (caption.Length == 0 ? combinedCaption : caption + ". " + combinedCaption);
            compactResult = compact;

            if (overlayMode == OverlayMode.Hidden || !wasShowing || overlayMode == OverlayMode.Meeting)
            {
                // A new appearance starts from the stock pill layout.
                stackReserved = false;
                fadingBlock = null;
                cardSize = SizeF.Empty;
                liftFrom = 0f;
            }
            if (overlayMode == OverlayMode.Hidden)
            {
                timer.Stop();
                if (IsHandleCreated) ShowWindow(Handle, SwHide);
                return;
            }

            bool enabled;
            animate = !SystemParametersInfo(0x1042, 0, out enabled, 0) || enabled; // SPI_GETCLIENTAREAANIMATION
            float previousScale = displayScale;
            bool selectMonitor = !wasShowing || overlayMode == OverlayMode.Starting
                || (overlayMode == OverlayMode.Recording && previousMode != OverlayMode.Starting && previousMode != OverlayMode.Recording)
                || overlayMode == OverlayMode.Meeting;
            RefreshDisplay(selectMonitor);
            targetSize = MeasureVoice(overlayMode);
            float ratio = displayScale / previousScale;
            fromSize = wasShowing && current.Width > 0 ? new SizeF(current.Width * ratio, current.Height * ratio)
                : new SizeF(targetSize.Width * 0.82f, targetSize.Height * 0.92f);
            RebuildLiveLayout(0.0);
            if (liveBlock != null) fadingBlock = null;
            else if (previousBlock != null) BeginCardFadeOut(previousBlock);
            else if (fadingBlock == null) cardSize = SizeF.Empty;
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

            ApplyBounds(wasShowing && !selectMonitor);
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
                if (liveCaption.VisibleWordCount(seconds) != liveVisibleWords)
                    UpdateRecordingCaption(seconds);
            }
            if (liveBlock != null) cardSize = LiveCaptionLayout.Approach(cardSize, cardTarget, seconds - lastTick);
            else if (fadingBlock != null && SecondsSince(fadingSince) >= CaptionFadeSeconds)
            {
                fadingBlock = null;
                cardSize = SizeF.Empty;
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
            if (layoutDirty)
            {
                float previousScale = displayScale;
                RefreshDisplay(false);
                if (displayScale != previousScale)
                {
                    float ratio = displayScale / previousScale;
                    fromSize = new SizeF(fromSize.Width * ratio, fromSize.Height * ratio);
                    targetSize = MeasureVoice(state.Mode);
                }
                RebuildLiveLayout(seconds);
                ApplyBounds(false);
            }

            lastTick = seconds;
            Render(seconds);
        }

        private Size MeasureVoice(OverlayMode mode)
        {
            int resultSize = (int)Math.Round(OverlayMotion.Height * displayScale);
            return compactResult ? new Size(resultSize, resultSize)
                : Measure(mode, caption, displayScale, EnsureDrawCache());
        }

        private Size AvailableSize()
        {
            int margin = (int)Math.Round(22f * displayScale);
            int width = workArea.Width - margin * 2;
            return new Size(Math.Max(1, width > 64 ? width : workArea.Width), Math.Max(1, workArea.Height - margin));
        }

        private Size MeasureVoiceCanvas()
        {
            float inset = 4f * displayScale;
            int width = (int)Math.Ceiling(Math.Max(OverlayMotion.RecordingWidth * displayScale, Math.Max(fromSize.Width, targetSize.Width)) + inset);
            int height = (int)Math.Ceiling(Math.Max(fromSize.Height, targetSize.Height) + inset);
            Size available = AvailableSize();
            return new Size(Math.Min(width, available.Width), Math.Min(height, available.Height));
        }

        // The voice pill keeps the stock Claude-mode canvas at the top of the surface. With a caption,
        // the surface grows to reserve the card slot below it: at the top of the screen it grows down;
        // at the bottom it grows up so the card stays on-screen, and the pill glides up (glide = true)
        // instead of jumping. The reservation lasts until the overlay hides, so the pill never drops back mid-take.
        private void ApplyBounds(bool glide)
        {
            Size voice = MeasureVoiceCanvas();
            voiceCanvasHeight = voice.Height;
            if (liveBlock != null) stackReserved = true;
            Size size = stackReserved ? LiveCaptionLayout.StackSize(voice, AvailableSize(), displayScale) : voice;
            int margin = (int)Math.Round(22f * displayScale);
            Rectangle bounds = OverlayLayout.Place(workArea, size, PlaceAtTop, margin);
            Rectangle old = Bounds;
            float lift = glide && animate && old.Height > 1 ? old.Top + CurrentLift() - bounds.Top : 0f;
            liftFrom = lift > 0.5f ? Math.Min(lift, bounds.Height - voice.Height) : 0f;
            liftSince = Stopwatch.GetTimestamp();
            using (OverlayDpiContext.Enter())
            {
                if (old != bounds) SetBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
            }
            layoutDirty = false;
        }

        private void Render(double seconds)
        {
            if (disposed || state.Mode == OverlayMode.Hidden) return;
            using (OverlayDpiContext.Enter())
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
            RectangleF pill = PillRect(width, seconds);
            RectangleF anchor = pill;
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

            LiveCaptionBlock block = liveBlock ?? fadingBlock;
            if (block != null && !cardSize.IsEmpty)
            {
                RectangleF card = CardRect(anchor, width);
                float fade = liveBlock != null
                    ? (animate ? OverlayMotion.Ease((seconds - liveCaptionAt) / CaptionFadeSeconds) : 1f)
                    : 1f - OverlayMotion.Ease(SecondsSince(fadingSince) / CaptionFadeSeconds);
                // A fading card may come from before a mode change restarted the clock: show its words settled.
                double wordClock = liveBlock != null ? seconds : Double.MaxValue;
                OverlayVisual.LiveCaptionCard(graphics, card, block, wordClock, opacity * fade, animate, displayScale, cache);
            }
        }

        // Surface-relative voice pill: the stock Claude-mode geometry, plus any glide offset.
        internal RectangleF PillRect(int width, double seconds)
        {
            RectangleF pill = OverlayMotion.Bounds(width, voiceCanvasHeight, fromSize, targetSize, seconds, animate);
            pill.Offset(0f, CurrentLift());
            return pill;
        }

        internal RectangleF CardRect(RectangleF pill, int width)
        {
            return LiveCaptionLayout.CardBounds(pill, cardSize, width, displayScale);
        }

        private static Size Measure(OverlayMode overlayMode, string text, float scale, OverlayDrawCache cache)
        {
            int height = (int)Math.Round(OverlayMotion.Height * scale);
            switch (overlayMode)
            {
                case OverlayMode.Recording:
                    // The visual scales its text by the rounded pill height, so measure at that scale.
                    return new Size((int)Math.Round(OverlayMotion.RecordingWidth * scale)
                        + OverlayVisual.RecordingWarningWidth(text, height / OverlayMotion.Height, cache), height);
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

        private void RefreshDisplay(bool selectMonitor)
        {
            using (OverlayDpiContext.Enter())
            {
                IntPtr previous = monitor;
                MonitorInfo info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
                if (selectMonitor || monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
                {
                    POINT cursor;
                    GetCursorPos(out cursor);
                    monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
                    workArea = GetMonitorInfo(monitor, ref info) ? info.WorkArea.Rectangle : Screen.FromPoint(Cursor.Position).WorkingArea;
                }
                else workArea = info.WorkArea.Rectangle;

                if (!IsHandleCreated || previous != monitor)
                {
                    // Position the hidden or moving HWND before asking for its monitor DPI.
                    Rectangle bounds = OverlayLayout.Place(workArea, Size, PlaceAtTop, 0);
                    SetBounds(bounds.X, bounds.Y, Width, Height, BoundsSpecified.Location);
                }
                displayScale = WindowScale(Handle);
            }
        }

        private static float WindowScale(IntPtr handle)
        {
            try
            {
                uint dpi = GetDpiForWindow(handle);
                if (dpi > 0) return ClampScale(dpi / 96f);
            }
            catch (EntryPointNotFoundException)
            {
            }
            using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero))
                return ClampScale(graphics.DpiX / 96f);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x02E0 || message.Msg == 0x007E || message.Msg == 0x001A)
                layoutDirty = true; // WM_DPICHANGED, WM_DISPLAYCHANGE, WM_SETTINGCHANGE
            base.WndProc(ref message);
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
            using (OverlayDpiContext.Enter())
            {
                IntPtr handle = Handle;
                ShowWindow(handle, SwShowNoActivate);
                SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0,
                    SwpNoSize | SwpNoMove | SwpNoActivate | SwpShowWindow);
            }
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

        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left, Top, Right, Bottom;
            public Rectangle Rectangle { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public NativeRect Monitor;
            public NativeRect WorkArea;
            public int Flags;
        }

        // The overlay has its own per-monitor DPI HWND. Restore the tray thread's
        // context before returning to settings or delivery code.
        private struct OverlayDpiContext : IDisposable
        {
            private static bool supported = true;
            private readonly IntPtr previous;

            private OverlayDpiContext(IntPtr previous) { this.previous = previous; }

            internal static OverlayDpiContext Enter()
            {
                if (!supported) return default(OverlayDpiContext);
                try { return new OverlayDpiContext(SetThreadDpiAwarenessContext(new IntPtr(-4))); }
                catch (EntryPointNotFoundException)
                {
                    supported = false;
                    return default(OverlayDpiContext);
                }
            }

            public void Dispose()
            {
                if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
            }

            [DllImport("user32.dll")]
            private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        }
    }
}
