using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Murmur.App.SettingsUi
{
    // Colours, styles and short animations of the WPF windows. The colours are those of Ui/Theme.cs.
    internal static class Look
    {
        internal static readonly Dictionary<string, Color> Dark = new Dictionary<string, Color>
        {
            { "Win", Color.FromRgb(11, 11, 13) }, { "Side", Color.FromRgb(17, 17, 20) }, { "Card", Color.FromRgb(22, 22, 26) },
            { "Raised", Color.FromRgb(31, 31, 38) }, { "Line", Color.FromRgb(38, 38, 43) }, { "Line2", Color.FromRgb(92, 92, 104) },
            { "Ink", Color.FromRgb(244, 244, 245) }, { "Mut", Color.FromRgb(147, 147, 158) }, { "Sel", Color.FromRgb(44, 44, 53) },
            { "On", Color.FromRgb(11, 11, 13) }, { "Ok", Color.FromRgb(74, 222, 128) }, { "Warn", Color.FromRgb(255, 178, 36) },
            { "Err", Color.FromRgb(255, 106, 94) }, { "Rec", Color.FromRgb(255, 69, 58) }, { "Link", Color.FromRgb(132, 184, 255) },
            { "HoverSoft", Color.FromArgb(20, 255, 255, 255) }, { "HoverInk", Color.FromArgb(36, 0, 0, 0) },
            { "Scrim", Color.FromArgb(160, 0, 0, 0) }, { "LineBar", Colors.Transparent }
        };

        private static bool? animate;

        // Windows Settings > Accessibility > Visual effects > Animation effects. A test can set it.
        internal static bool Animate
        {
            get { return animate ?? SystemParameters.ClientAreaAnimation; }
            set { animate = value; }
        }

        internal static ResourceDictionary Load()
        {
            string xaml = UiText.Read("Murmur.Styles")
                .Replace("$fast$", Animate ? "0:0:0.15" : "0:0:0").Replace("$soft$", Animate ? "0:0:0.22" : "0:0:0")
                .Replace("$popup$", Animate ? "Fade" : "None");
            ResourceDictionary resources = (ResourceDictionary)XamlReader.Parse(xaml);
            Paint(resources, SystemParameters.HighContrast);
            return resources;
        }

        internal static void Paint(ResourceDictionary resources, bool highContrast)
        {
            foreach (KeyValuePair<string, Color> pair in Dark)
            {
                SolidColorBrush brush = new SolidColorBrush(highContrast ? HighContrast(pair.Key) : pair.Value);
                brush.Freeze();
                resources[pair.Key] = brush;
            }
        }

        private static Color HighContrast(string key)
        {
            switch (key)
            {
                case "Ink": case "Mut": case "Line": case "Line2": case "Ok": case "Warn": case "Err": case "LineBar": return SystemColors.WindowTextColor;
                case "Link": return SystemColors.HotTrackColor;
                case "Rec": return SystemColors.HighlightColor;
                case "Sel": case "Raised": return SystemColors.ControlColor;
                case "HoverSoft": case "HoverInk": return Color.FromArgb(60, SystemColors.HighlightColor.R, SystemColors.HighlightColor.G, SystemColors.HighlightColor.B);
                case "Scrim": return Color.FromArgb(200, SystemColors.WindowColor.R, SystemColors.WindowColor.G, SystemColors.WindowColor.B);
                default: return SystemColors.WindowColor;
            }
        }

        internal static T Colour<T>(this T element, DependencyProperty property, string key) where T : FrameworkElement
        {
            element.SetResourceReference(property, key);
            return element;
        }

        // Slides in softly: pages, dialogs, bubbles, new rows.
        internal static void Enter(UIElement element, double fromY, int milliseconds = 190)
        {
            if (!Animate) return;
            TranslateTransform move = new TranslateTransform();
            element.RenderTransform = move;
            CubicEase ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Duration time = new Duration(TimeSpan.FromMilliseconds(milliseconds));
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, time) { EasingFunction = ease });
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, time) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        }

        internal static void Fade(UIElement element, double to, int milliseconds, Action done = null)
        {
            if (!Animate) { element.Opacity = to; if (done != null) done(); return; }
            DoubleAnimation fade = new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(milliseconds)));
            if (done != null) fade.Completed += delegate { done(); };
            element.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        // A bar that glides to its new value instead of jumping there.
        internal static void Glide(ProgressBar bar, double value, bool atOnce = false)
        {
            if (!Animate || atOnce || value < bar.Value) { bar.BeginAnimation(ProgressBar.ValueProperty, null); bar.Value = value; return; }
            bar.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(value, new Duration(TimeSpan.FromMilliseconds(220))));
        }

        internal static readonly FontFamily Icons = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        internal static TextBlock Icon(string glyph, double size, string colour)
        {
            return new TextBlock { Text = glyph, FontFamily = Icons, FontSize = size, VerticalAlignment = VerticalAlignment.Center }.Colour(TextBlock.ForegroundProperty, colour);
        }

        // The icon csc put into this exe (32512 = IDI_APPLICATION), so System.Drawing is not needed for it.
        internal static BitmapSource Logo(int size)
        {
            IntPtr icon = LoadImage(GetModuleHandle(null), new IntPtr(32512), 1, size, size, 0);
            if (icon == IntPtr.Zero) return null;
            try { return Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); }
            finally { DestroyIcon(icon); }
        }

        // The same title bar as the other Murmur windows (Theme.ApplyDarkTitleBar). The text colour is set
        // on purpose: Windows' own grey for an inactive title can't be read on this background.
        internal static void DarkTitle(IntPtr window, bool dark)
        {
            try
            {
                Attribute(window, 20, dark ? 1 : 0);
                Attribute(window, 36, dark ? Bgr("Ink") : -1);     // DWMWA_TEXT_COLOR
                Attribute(window, 35, dark ? Bgr("Win") : -1);     // DWMWA_CAPTION_COLOR
                Attribute(window, 34, dark ? Bgr("Line") : -1);    // DWMWA_BORDER_COLOR
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private static int Bgr(string key) { Color c = Dark[key]; return c.R | c.G << 8 | c.B << 16; }
        private static void Attribute(IntPtr window, int attribute, int value) { DwmSetWindowAttribute(window, attribute, ref value, 4); }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr module, IntPtr name, uint type, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    }
}
