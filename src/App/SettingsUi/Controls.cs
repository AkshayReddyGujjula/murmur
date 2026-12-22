using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // Short ways to make the few elements every page is built from.
    internal static class Make
    {
        internal static TextBlock Text(string text, string colour = "Ink", double size = 14, bool bold = false)
        {
            TextBlock block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size };
            if (bold) block.FontWeight = FontWeights.SemiBold;
            return block.Colour(TextBlock.ForegroundProperty, colour);
        }

        // A text a screen reader is told about when it changes.
        internal static TextBlock Live(string colour = "Mut")
        {
            TextBlock block = Text("", colour);
            AutomationProperties.SetLiveSetting(block, AutomationLiveSetting.Polite);
            return block;
        }

        // aloud: a screen reader says it. Not for something that changes many times a minute.
        internal static void Say(TextBlock live, string text, string colour = "Mut", bool aloud = true)
        {
            live.Colour(TextBlock.ForegroundProperty, colour);
            if (live.Text == text) return;
            live.Text = text;
            if (!aloud) return;
            AutomationPeer peer = UIElementAutomationPeer.FromElement(live);
            if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        internal static Button Button(string text, Action click, string style = null)
        {
            Button button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
            if (style != null) button.SetResourceReference(FrameworkElement.StyleProperty, style);
            button.Click += delegate { click(); };
            return button;
        }

        // Also when a screen reader switches it, which is no click.
        internal static void OnSwitched(CheckBox box, Action act)
        {
            box.Checked += delegate { act(); };
            box.Unchecked += delegate { act(); };
        }

        internal static T At<T>(this T element, double left, double top, double right, double bottom) where T : FrameworkElement
        {
            element.Margin = new Thickness(left, top, right, bottom);
            return element;
        }

        internal static T Named<T>(this T element, string name, string help = null) where T : DependencyObject
        {
            AutomationProperties.SetName(element, name);
            if (!String.IsNullOrEmpty(help)) AutomationProperties.SetHelpText(element, help);
            return element;
        }

        internal static void Visible(UIElement element, bool visible)
        {
            element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        internal static StackPanel Line(params UIElement[] parts)
        {
            StackPanel line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            for (int i = 0; i < parts.Length; i++)
            {
                FrameworkElement part = parts[i] as FrameworkElement;
                if (part != null && i > 0 && part.Margin == new Thickness()) part.Margin = new Thickness(8, 0, 0, 0);
                line.Children.Add(parts[i]);
            }
            return line;
        }

        internal static Border Card(UIElement child, double padding = 16)
        {
            return new Border { Child = child, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(padding) }
                .Colour(Border.BackgroundProperty, "Card").Colour(Border.BorderBrushProperty, "Line");
        }
    }

    // The small "i" beside a setting. Hovering, tabbing to it or clicking it shows the bubble.
    internal sealed class InfoIcon : Button
    {
        internal readonly SettingText About;

        internal InfoIcon(string id)
        {
            About = UiText.Of(id);
            SetResourceReference(StyleProperty, "Info");
            Margin = new Thickness(8, 0, 0, 0);
            this.Named("About: " + About.Label, InfoBubble.Plain(About));
        }

        private InfoBubble Bubble
        {
            get { SettingsWindow window = Window.GetWindow(this) as SettingsWindow; return window == null ? null : window.Bubble; }
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); if (Bubble != null) Bubble.OpenSoon(this); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); if (Bubble != null) Bubble.CloseSoon(this); }

        protected override void OnClick()
        {
            base.OnClick();
            if (Bubble != null) Bubble.Pin(this);
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            if (Bubble != null && InputManager.Current.MostRecentInputDevice is KeyboardDevice) Bubble.Open(this);
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); if (Bubble != null) Bubble.Close(); }
    }

    // One bubble for the whole window, drawn inside the window above everything else and moved so
    // that no edge cuts it off.
    internal sealed class InfoBubble : Border
    {
        private readonly Canvas layer;
        private readonly DispatcherTimer timer = new DispatcherTimer();
        private InfoIcon wanted, shown;
        private bool pinned;

        internal InfoBubble(Canvas layer)
        {
            this.layer = layer;
            Width = 340;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(10);
            Padding = new Thickness(16, 13, 16, 14);
            Visibility = Visibility.Collapsed;
            this.Colour(BackgroundProperty, "Raised").Colour(BorderBrushProperty, "Line2");
            layer.Children.Add(this);
            timer.Tick += delegate { timer.Stop(); if (wanted != null) Open(wanted); else Close(); };
        }

        internal InfoIcon Shown { get { return shown; } }

        internal static string Plain(SettingText about)
        {
            string text = about.What;
            if (about.Good != null) text += " Good: " + about.Good;
            if (about.Bad != null) text += " Watch out: " + about.Bad;
            if (about.Tip != null) text += " Tip: " + about.Tip;
            return text;
        }

        internal void OpenSoon(InfoIcon icon)
        {
            if (pinned && shown == icon) return;
            wanted = icon;
            timer.Interval = TimeSpan.FromMilliseconds(shown == null ? 120 : 1);
            timer.Start();
        }

        internal void CloseSoon(InfoIcon icon)
        {
            wanted = null;
            if (pinned) { timer.Stop(); return; }
            timer.Interval = TimeSpan.FromMilliseconds(160);   // enough to move the mouse onto the bubble
            timer.Start();
        }

        internal void Pin(InfoIcon icon)
        {
            if (pinned && shown == icon) { Close(); return; }
            Open(icon);
            pinned = true;
        }

        internal void Open(InfoIcon icon)
        {
            timer.Stop();
            if (shown == icon) return;
            shown = icon;
            pinned = false;
            StackPanel lines = new StackPanel();
            lines.Children.Add(Make.Text(icon.About.What));
            Add(lines, "\uE73E", "Ok", "Good", icon.About.Good);
            Add(lines, "\uE7BA", "Warn", "Watch out", icon.About.Bad);
            Add(lines, "\uEA80", "Mut", "Tip", icon.About.Tip);
            Child = lines;
            Visibility = Visibility.Visible;
            Place(icon);
            Look.Enter(this, 6, 150);
        }

        private static void Add(StackPanel lines, string glyph, string colour, string title, string text)
        {
            if (text == null) return;
            DockPanel line = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
            TextBlock icon = Look.Icon(glyph, 13, colour).At(0, 3, 9, 0);
            icon.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(icon, Dock.Left);
            line.Children.Add(icon);
            TextBlock block = Make.Text("", "Mut", 13);
            Run name = new Run(title + "  ") { FontWeight = FontWeights.SemiBold };
            name.SetResourceReference(TextElement.ForegroundProperty, "Ink");
            block.Inlines.Add(name);
            block.Inlines.Add(new Run(text));
            line.Children.Add(block);
            lines.Children.Add(line);
        }

        private void Place(InfoIcon icon)
        {
            const double gap = 8, edge = 10;
            Width = Math.Min(340, Math.Max(200, layer.ActualWidth - 2 * edge));
            Measure(new Size(Width, Double.PositiveInfinity));
            Rect anchor = icon.TransformToVisual(layer).TransformBounds(new Rect(icon.RenderSize));
            double height = DesiredSize.Height, left = anchor.Left - 24, top = anchor.Bottom + gap;
            if (top + height > layer.ActualHeight - edge && anchor.Top - gap - height >= edge) top = anchor.Top - gap - height;
            Canvas.SetLeft(this, Math.Max(edge, Math.Min(left, layer.ActualWidth - Width - edge)));
            Canvas.SetTop(this, Math.Max(edge, Math.Min(top, layer.ActualHeight - height - edge)));
        }

        internal bool Close()
        {
            timer.Stop();
            wanted = null;
            pinned = false;
            if (shown == null) return false;
            shown = null;
            Visibility = Visibility.Collapsed;
            return true;
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); timer.Stop(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); CloseSoon(shown); }
    }

    // A turning ring for waits without a known length.
    internal sealed class Spinner : FrameworkElement
    {
        private readonly RotateTransform turn = new RotateTransform();

        internal Spinner(double size = 18)
        {
            Width = Height = size;
            VerticalAlignment = VerticalAlignment.Center;
            RenderTransformOrigin = new Point(0.5, 0.5);
            RenderTransform = turn;
            this.Named("Working");
            IsVisibleChanged += delegate
            {
                turn.BeginAnimation(RotateTransform.AngleProperty, IsVisible && Look.Animate
                    ? new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.9))) { RepeatBehavior = RepeatBehavior.Forever } : null);
            };
        }

        protected override void OnRender(DrawingContext drawing)
        {
            double line = Math.Max(2, Width / 9), r = (Width - line) / 2, c = Width / 2;
            drawing.DrawEllipse(null, new Pen((Brush)TryFindResource("Line2"), line), new Point(c, c), r, r);
            StreamGeometry arc = new StreamGeometry();
            using (StreamGeometryContext path = arc.Open())
            {
                path.BeginFigure(new Point(c, c - r), false, false);
                path.ArcTo(new Point(c + r, c), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            }
            drawing.DrawGeometry(null, new Pen((Brush)TryFindResource("Ink"), line) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, arc);
        }
    }

    // Five bars that follow the microphone level inside the round record button.
    internal sealed class Wave : StackPanel
    {
        private static readonly double[] Rest = { 0.3, 0.65, 1, 0.55, 0.28 };
        private readonly Rectangle[] bars = new Rectangle[5];

        internal Wave()
        {
            Orientation = Orientation.Horizontal;
            Height = 36;
            for (int i = 0; i < bars.Length; i++)
            {
                bars[i] = new Rectangle { Width = 4, RadiusX = 2, RadiusY = 2, Height = 36 * Rest[i], Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                bars[i].Colour(Shape.FillProperty, "On");
                Children.Add(bars[i]);
            }
        }

        // -1 shows the resting shape.
        internal void Show(float level, bool live)
        {
            for (int i = 0; i < bars.Length; i++)
            {
                if (live) bars[i].Fill = Brushes.White; else bars[i].Colour(Shape.FillProperty, "On");
                double to = 36 * (level < 0 ? Rest[i] : Math.Max(0.16, Math.Min(1, level * (0.75 + 0.5 * Rest[(i * 2 + (Environment.TickCount & Int32.MaxValue) / 90) % 5]))));
                if (Look.Animate) bars[i].BeginAnimation(HeightProperty, new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(70))));
                else bars[i].Height = to;
            }
        }
    }

    // A number with - and + beside it. Up, Down and typing work too.
    internal sealed class NumberBox : Border
    {
        private readonly TextBox box = new TextBox { Width = 58, TextAlignment = TextAlignment.Center, BorderThickness = new Thickness(0), MaxLength = 6 };
        private readonly int least, most, step;
        private int value;
        internal event Action<int> Changed;

        internal NumberBox(int least, int most, int step, string name)
        {
            this.least = least; this.most = most; this.step = step;
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(8);
            VerticalAlignment = VerticalAlignment.Center;
            this.Colour(BackgroundProperty, "Card").Colour(BorderBrushProperty, "Line2");
            box.Named(name, "From " + least + " to " + most + ".");
            box.BorderBrush = Brushes.Transparent;
            box.Background = Brushes.Transparent;
            box.Padding = new Thickness(4, 7, 4, 7);
            box.LostKeyboardFocus += delegate { Commit(); };
            box.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) Commit();
                else if (e.Key == Key.Up) { Commit(); Set(value + step); }
                else if (e.Key == Key.Down) { Commit(); Set(value - step); }
                else return;
                e.Handled = true;
            };
            Child = Make.Line(Step("\uE738", -1), box.At(0, 0, 0, 0), Step("\uE710", 1));
            ((FrameworkElement)((StackPanel)Child).Children[1]).Margin = ((FrameworkElement)((StackPanel)Child).Children[2]).Margin = new Thickness();
        }

        private RepeatButton Step(string glyph, int way)
        {
            RepeatButton button = new RepeatButton { Content = Look.Icon(glyph, 11, "Mut") };
            button.SetResourceReference(StyleProperty, "Step");
            button.Named(way < 0 ? "Less" : "More");
            button.Click += delegate { Commit(); Set(value + way * step); };
            return button;
        }

        internal int Value { get { return value; } set { this.value = value; box.Text = value.ToString(CultureInfo.CurrentCulture); } }

        private void Commit()
        {
            int typed;
            if (Int32.TryParse(box.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out typed)) Set(typed);
            else box.Text = value.ToString(CultureInfo.CurrentCulture);
        }

        private void Set(int wanted)
        {
            int next = Math.Max(least, Math.Min(most, wanted));
            bool changed = next != value;
            Value = next;
            if (changed && Changed != null) Changed(next);
        }
    }

    // Shows a shortcut as keys. Click it, then press the new one; Esc keeps the old one.
    internal sealed class ShortcutBox : Button
    {
        private readonly ShortcutRecorder recorder = new ShortcutRecorder();
        private readonly DispatcherTimer timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private readonly string name;
        private readonly bool allowNone;
        private ShortcutBinding binding = ShortcutBinding.None;
        private bool recording;
        internal event Action<ShortcutBinding> Recorded;

        internal ShortcutBox(string name, bool allowNone)
        {
            this.name = name;
            this.allowNone = allowNone;
            Padding = new Thickness(8, 5, 12, 5);
            VerticalAlignment = VerticalAlignment.Center;
            SetResourceReference(StyleProperty, typeof(Button));
            timeout.Tick += delegate { Stop(); };
            Unloaded += delegate { Stop(); };
        }

        internal bool IsRecording { get { return recording; } }

        internal ShortcutBinding Binding
        {
            get { return binding; }
            set { binding = value ?? ShortcutBinding.None; Draw(); }
        }

        private void Draw()
        {
            StackPanel line = new StackPanel { Orientation = Orientation.Horizontal };
            if (recording)
            {
                line.Children.Add(new Ellipse { Width = 9, Height = 9, Margin = new Thickness(6, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center }.Colour(Shape.FillProperty, "Rec"));
                line.Children.Add(Make.Text("Press the keys. Esc cancels."));
            }
            else
            {
                if (binding.IsEmpty) line.Children.Add(Make.Text("None", "Mut").At(6, 3, 4, 3));
                else
                    foreach (string key in binding.Label.Split('+'))
                    {
                        if (line.Children.Count > 0) line.Children.Add(Make.Text("+", "Mut").At(5, 3, 5, 0));
                        TextBlock text = Make.Text(key, "Ink", 13, true);
                        line.Children.Add(new Border { Child = text, Padding = new Thickness(8, 2, 8, 3), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) }
                            .Colour(Border.BackgroundProperty, "Raised").Colour(Border.BorderBrushProperty, "Line2"));
                    }
                line.Children.Add(Make.Text("Change", "Mut").At(12, 3, 0, 0));
            }
            Content = line;
            this.Named(name + ": " + (recording ? "press the new keys" : binding.IsEmpty ? "None" : binding.Label),
                recording ? "Esc cancels." + (allowNone ? " Backspace turns it off." : "") : "Press Enter to choose new keys.");
        }

        protected override void OnClick()
        {
            base.OnClick();
            if (recording) return;
            recorder.Reset();
            recording = true;
            SettingsIpc.Post(SettingsIpc.SuspendShortcuts, new IntPtr(Process.GetCurrentProcess().Id));
            ComponentDispatcher.ThreadPreprocessMessage += OnMessage;
            timeout.Start();
            Draw();
        }

        internal void Stop()
        {
            if (!recording) return;
            recording = false;
            timeout.Stop();
            ComponentDispatcher.ThreadPreprocessMessage -= OnMessage;
            SettingsIpc.Post(SettingsIpc.ResumeShortcuts, IntPtr.Zero);
            Draw();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e) { base.OnLostKeyboardFocus(e); Stop(); }

        // Before WPF sees them: while recording, Tab, Enter, Alt and F10 are keys to record.
        private void OnMessage(ref MSG m, ref bool handled)
        {
            if (m.message < 0x0100 || m.message > 0x0105 || m.message == 0x0102 || m.message == 0x0103) return;
            handled = true;
            long l = m.lParam.ToInt64();
            Key((int)(m.wParam.ToInt64() & 0xFF), ((l >> 24) & 1) != 0, (int)((l >> 16) & 0xFF), m.message == 0x0100 || m.message == 0x0104);
        }

        internal void Key(int vk, bool extended, int scan, bool down)
        {
            RecorderOutcome outcome = down ? recorder.KeyDown(vk, extended, scan) : recorder.KeyUp(vk, extended, scan);
            if (outcome == RecorderOutcome.Pending) return;
            ShortcutBinding result = outcome == RecorderOutcome.Recorded ? recorder.Result : outcome == RecorderOutcome.Cleared && allowNone ? ShortcutBinding.None : null;
            Stop();
            if (result != null && Recorded != null) Recorded(result);
        }
    }
}
