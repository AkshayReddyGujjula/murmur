using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // The Settings window: the page list on the left, one page on the right, and above both a layer
    // for the views and questions that take the whole window (Teach a word, "Delete all?").
    internal sealed class SettingsWindow : Window
    {
        private static readonly string[] Glyphs = { "\uE80F", "\uE720", "\uE82D", "\uE716", "\uE8A5", "\uE81C", "\uE713" };
        internal readonly SettingsStore Store;
        internal readonly WordRules Rules;
        internal readonly ModelWork Work = new ModelWork();
        internal bool IsOpen { get; private set; }
        internal readonly InfoBubble Bubble;
        internal readonly SpeechSource Speech;
        private readonly ListBox nav = new ListBox();
        private readonly Grid body = new Grid(), overlays = new Grid();
        private readonly TextBlock title, saved;
        private readonly DispatcherTimer savedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        private readonly ScrollViewer[] views = new ScrollViewer[SettingsPages.Titles.Length];
        private readonly Grid shell = new Grid(), holder = new Grid();
        private readonly List<Overlay> open = new List<Overlay>();
        private readonly uint showPlace = SettingsIpc.Id(SettingsIpc.ShowPlace);
        private IntPtr handle;
        private FrameworkElement aim;   // the group that was asked for, until the user scrolls
        private double aimedAt;

        private sealed class Overlay
        {
            internal FrameworkElement Root;
            internal IInputElement Before;
            internal Action Closed;
        }

        internal SettingsWindow(SettingsStore store, SpeechSource speech)
        {
            Store = store;
            Rules = new WordRules(store);
            IsOpen = true;
            Speech = speech;
            Resources = Look.Load();
            SetResourceReference(StyleProperty, typeof(Window));
            Title = SettingsProgram.WindowTitle;
            Icon = Look.Logo(32);
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 14;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            FitTo(SystemParameters.WorkArea.Width, SystemParameters.WorkArea.Height);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            RestoreSize();

            title = Make.Text("", "Ink", 26, true);
            title.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
            saved = Make.Live("Ok");
            saved.VerticalAlignment = VerticalAlignment.Center;
            saved.Opacity = 0;
            savedTimer.Tick += delegate { savedTimer.Stop(); Look.Fade(saved, 0, 250); };

            holder.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(196) });
            holder.ColumnDefinitions.Add(new ColumnDefinition());
            holder.Children.Add(BuildNav());
            DockPanel right = new DockPanel();
            Grid.SetColumn(right, 1);
            Grid header = new Grid { Margin = new Thickness(28, 20, 28, 16), MaxWidth = 760 };
            header.Children.Add(title);
            saved.HorizontalAlignment = HorizontalAlignment.Right;
            header.Children.Add(saved);
            DockPanel.SetDock(header, Dock.Top);
            right.Children.Add(header);
            right.Children.Add(body);
            holder.Children.Add(right);

            Canvas layer = new Canvas();
            shell.Children.Add(holder);
            shell.Children.Add(overlays);
            shell.Children.Add(layer);
            overlays.Visibility = Visibility.Collapsed;
            KeyboardNavigation.SetTabNavigation(overlays, KeyboardNavigationMode.Cycle);
            KeyboardNavigation.SetControlTabNavigation(overlays, KeyboardNavigationMode.None);
            Bubble = new InfoBubble(layer);
            Content = shell;

            AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(delegate(object sender, ScrollChangedEventArgs e) { if (e.VerticalChange != 0) Bubble.Close(); KeepAim(e); }));
            SizeChanged += delegate { Bubble.Close(); };
            Deactivated += delegate { Bubble.Close(); };
            Activated += delegate { OnReturned(); };
            PreviewKeyDown += OnKeys;
            SystemParameters.StaticPropertyChanged += OnSystemChanged;
            DpiChanged += delegate(object sender, DpiChangedEventArgs e)
            {
                SetTextMode(e.NewDpi.PixelsPerDip);
                System.Drawing.Rectangle area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
                FitTo(area.Width / e.NewDpi.DpiScaleX, area.Height / e.NewDpi.DpiScaleY);
            };
        }

        // The smallest size. A screen can be smaller still: 1366 x 768 at 200 %.
        internal void FitTo(double width, double height)
        {
            MinWidth = Math.Min(700, width);
            MinHeight = Math.Min(460, height);
        }

        private Border BuildNav()
        {
            StackPanel brand = Make.Line(new Image { Source = Look.Logo(48), Width = 26, Height = 26 }, Make.Text("Murmur", "Ink", 16, true).At(11, 0, 0, 1));
            brand.Margin = new Thickness(12, 0, 0, 18);
            DockPanel.SetDock(brand, Dock.Top);
            nav.Named("Settings pages");
            for (int i = 0; i < SettingsPages.Titles.Length; i++)
            {
                TextBlock glyph = new TextBlock { Text = Glyphs[i], FontFamily = Look.Icons, FontSize = 15, Width = 28, VerticalAlignment = VerticalAlignment.Center };
                ListBoxItem item = new ListBoxItem { Content = Make.Line(glyph, new TextBlock { Text = SettingsPages.Titles[i] }.At(0.1, 0, 0, 0)), MinHeight = 38 };
                item.SetResourceReference(StyleProperty, "NavItem");
                nav.Items.Add(item.Named(SettingsPages.Titles[i]));
            }
            nav.SelectionChanged += delegate { if (nav.SelectedIndex >= 0) ShowPage(nav.SelectedIndex); };
            DockPanel side = new DockPanel { Margin = new Thickness(10, 20, 10, 12) };
            side.Children.Add(brand);
            side.Children.Add(nav);
            return new Border { Child = side, BorderThickness = new Thickness(0, 0, 1, 0) }.Colour(Border.BackgroundProperty, "Side").Colour(Border.BorderBrushProperty, "Line");
        }

        // Pages.

        internal Page CurrentPage { get { return nav.SelectedIndex < 0 || views[nav.SelectedIndex] == null ? null : (Page)views[nav.SelectedIndex].Content; } }

        internal void Go(SettingsPages.Place place)
        {
            if (place == null) return;
            nav.SelectedIndex = place.Page;
            if (place.Group == SettingsPages.TeachWord) { if (open.Count == 0) TeachView.Open(this, null); }
            else if (place.Group == SettingsPages.FixWord) { if (open.Count == 0) FixWordView.Open(this, null); }
            else if (place.Group != null)
            {
                FrameworkElement group = CurrentPage.FindGroup(place.Group);
                if (group == null) return;
                UpdateLayout();
                aim = group;
                ScrollToAim();
            }
        }

        private void ScrollToAim()
        {
            ScrollViewer view = views[nav.SelectedIndex];
            aimedAt = Math.Max(0, Math.Min(view.ScrollableHeight, view.VerticalOffset + aim.TransformToAncestor(view).Transform(new Point()).Y - 4));
            view.ScrollToVerticalOffset(aimedAt);
        }

        // A list above the group may still be loading and change its height.
        private void KeepAim(ScrollChangedEventArgs e)
        {
            if (aim == null || e.OriginalSource != views[nav.SelectedIndex]) return;
            if (e.ExtentHeightChange != 0) ScrollToAim();
            else if (Math.Abs(e.VerticalOffset - aimedAt) > 1) aim = null;
        }

        internal void Go(int page, string group = null) { Go(new SettingsPages.Place { Page = page, Group = group }); }

        private void ShowPage(int index)
        {
            Bubble.Close();
            aim = null;
            if (views[index] == null)
            {
                Page page = Create(index);
                page.Margin = new Thickness(28, 2, 28, 20);
                page.Reload();
                views[index] = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
                body.Children.Add(views[index]);
            }
            else ((Page)views[index].Content).Returned();   // another page may have changed the same setting
            for (int i = 0; i < views.Length; i++) if (views[i] != null) Make.Visible(views[i], i == index);
            title.Text = SettingsPages.Titles[index];
            Look.Enter(views[index], 10);
        }

        private Page Create(int index)
        {
            switch (index)
            {
                case SettingsPages.Home: return new HomePage(this);
                case SettingsPages.Dictation: return new DictationPage(this);
                case SettingsPages.Words: return new WordsPage(this);
                case SettingsPages.Meetings: return new MeetingsPage(this);
                case SettingsPages.Files: return new FilesPage(this);
                case SettingsPages.History: return new HistoryPage(this);
                default: return new AdvancedPage(this);
            }
        }

        private void OnReturned()
        {
            Store.ReloadIfChanged();
            Rules.ReadIfChanged();
            foreach (ScrollViewer view in views) if (view != null) ((Page)view.Content).Returned();
        }

        // Teach a word or Fix a word wrote the rules file.
        internal void WordsChanged()
        {
            Rules.ReadIfChanged();
            foreach (ScrollViewer view in views) if (view != null) ((Page)view.Content).Returned();
        }

        // Saving.

        // One change, saved at once. False (and a message) when the file could not be written.
        internal bool Save(Action<AppSettings> change)
        {
            string error = Store.Update(change);
            if (error != null) { Alert("That was not saved", error); if (CurrentPage != null) CurrentPage.Reload(); return false; }
            Saved();
            return true;
        }

        // One change to the word rules, saved at once.
        internal bool SaveRules(Func<TextRules, string> edit)
        {
            string error = Rules.Change(edit);
            if (error == null) Saved(); else Alert("That was not saved", error);
            if (CurrentPage != null) CurrentPage.Returned();
            return error == null;
        }

        internal static Func<string, bool, string> Clipboard = delegate(string text, bool secret) { string error; return ClipboardWriter.TrySetText(text, secret, out error) ? null : error ?? ""; };   // tests: never the real one

        internal void Copy(string text)
        {
            string error = Clipboard(text, Store.Current.PrivateClipboard);
            if (error == null) Saved(UiText.Say("copied")); else Alert(UiText.Say("notCopied"), error);
        }

        internal void Saved(string what = "Saved")
        {
            Make.Say(saved, "", "Ok");
            Make.Say(saved, "\u2713  " + what, "Ok");
            Look.Fade(saved, 1, 120);
            savedTimer.Stop();
            savedTimer.Start();
        }

        // Views and questions over the page.

        // foot stays in sight below the view when the view has to scroll.
        internal void Show(FrameworkElement view, FrameworkElement focus, Action closed = null, FrameworkElement foot = null, double width = 540)
        {
            Bubble.Close();
            Overlay overlay = new Overlay { Before = Keyboard.FocusedElement, Closed = closed };
            Grid root = new Grid();
            root.Colour(Panel.BackgroundProperty, "Scrim");
            DockPanel parts = new DockPanel();
            if (foot != null) { DockPanel.SetDock(foot, Dock.Bottom); parts.Children.Add(foot.At(26, 0, 26, 22)); }
            parts.Children.Add(new ScrollViewer { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(26, 22, 26, 22) });
            Border card = Make.Card(parts, 0);
            card.Colour(Border.BackgroundProperty, "Win").Colour(Border.BorderBrushProperty, "Line2");
            card.MaxWidth = width;
            card.Margin = new Thickness(20);
            card.VerticalAlignment = VerticalAlignment.Center;
            KeyboardNavigation.SetTabNavigation(root, KeyboardNavigationMode.Cycle);
            KeyboardNavigation.SetDirectionalNavigation(root, KeyboardNavigationMode.Cycle);   // the arrow keys stay in here too
            root.Children.Add(card);
            overlay.Root = root;
            foreach (Overlay under in open) under.Root.IsEnabled = false;
            open.Add(overlay);
            overlays.Children.Add(root);
            overlays.Visibility = Visibility.Visible;
            holder.IsHitTestVisible = false;
            KeyboardNavigation.SetTabNavigation(holder, KeyboardNavigationMode.None);
            if (handle != IntPtr.Zero) SetProp(handle, SettingsIpc.BusyProperty, new IntPtr(1));
            Look.Fade(root, 1, 0);
            Look.Enter(card, 14);
            FocusSoon(focus);
        }

        internal void FocusSoon(FrameworkElement element)
        {
            if (element != null) Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { element.Focus(); }));
        }

        internal bool HasOverlay { get { return open.Count > 0; } }

        // The top one, or the one that holds this view.
        internal void CloseOverlay()
        {
            if (open.Count == 0) return;
            Overlay overlay = open[open.Count - 1];
            open.RemoveAt(open.Count - 1);
            Bubble.Close();
            overlays.Children.Remove(overlay.Root);
            if (open.Count > 0) open[open.Count - 1].Root.IsEnabled = true;
            else
            {
                overlays.Visibility = Visibility.Collapsed;
                holder.IsHitTestVisible = true;
                KeyboardNavigation.SetTabNavigation(holder, KeyboardNavigationMode.Continue);
                if (handle != IntPtr.Zero) RemoveProp(handle, SettingsIpc.BusyProperty);
            }
            if (overlay.Closed != null) overlay.Closed();
            FocusSoon(overlay.Before as FrameworkElement ?? nav.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, nav.SelectedIndex)) as FrameworkElement);
        }

        internal void Alert(string heading, string message)
        {
            savedTimer.Stop();
            Look.Fade(saved, 0, 0);   // an earlier "Saved" beside a failure would be misleading
            Ask(heading, message, null, "OK", null);
        }

        internal void Confirm(string heading, string message, string yes, string no, Action accepted, Action declined = null) { Ask(heading, message, accepted, yes, no, declined); }

        private void Ask(string heading, string message, Action accepted, string yes, string no, Action declined = null)
        {
            StackPanel view = new StackPanel();
            view.Children.Add(Make.Text(heading, "Ink", 19, true));
            view.Children.Add(Make.Text(message, "Mut").At(0, 8, 0, 20));
            bool agreed = false;
            Button first = Make.Button(yes, delegate { agreed = true; CloseOverlay(); if (accepted != null) accepted(); }, "Primary");
            StackPanel buttons = Make.Line(first);
            Button focus = first;
            if (no != null) { focus = Make.Button(no, CloseOverlay); buttons.Children.Insert(0, focus); first.Margin = new Thickness(10, 0, 0, 0); }
            buttons.HorizontalAlignment = HorizontalAlignment.Right;
            view.Children.Add(buttons);
            view.Named(heading);
            focus.Named((string)focus.Content, heading + ". " + message);
            Show(view, focus, delegate { if (!agreed && declined != null) declined(); }, null, 460);   // Esc is a no too
        }

        // Keys, colours, scaling.

        private void OnKeys(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (Bubble.Close()) { e.Handled = true; return; }
                if (open.Count == 0) return;
                e.Handled = true;
                CloseOverlay();
            }
            else if (e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                e.Handled = true;
                if (open.Count > 0) return;
                int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? views.Length - 1 : 1;
                nav.SelectedIndex = (nav.SelectedIndex + step) % views.Length;
                FocusNav();
            }
        }

        private void FocusNav()
        {
            ListBoxItem item = nav.Items[Math.Max(0, nav.SelectedIndex)] as ListBoxItem;
            if (item != null) item.Focus();
        }

        private void OnSystemChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != "HighContrast") return;
            Look.Paint(Resources, SystemParameters.HighContrast);
            if (handle == IntPtr.Zero) return;
            Look.DarkTitle(handle, !SystemParameters.HighContrast);
            HwndSource.FromHwnd(handle).CompositionTarget.BackgroundColor = Back;
        }

        // Whole-pixel letters are crisper at 100 %, real widths look better on dense screens.
        private void SetTextMode(double scale)
        {
            TextOptions.SetTextFormattingMode(this, scale < 1.25 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            HwndSource source = (HwndSource)PresentationSource.FromVisual(this);
            handle = source.Handle;
            Look.DarkTitle(handle, !SystemParameters.HighContrast);
            SetTextMode(VisualTreeHelper.GetDpi(this).PixelsPerDip);
            source.CompositionTarget.BackgroundColor = Back;
            source.AddHook(OnMessage);
        }

        private Color Back { get { return ((SolidColorBrush)FindResource("Win")).Color; } }

        private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // Before the first picture and while the window grows Windows shows this; without it, white.
            if (message == 0x0014 /* WM_ERASEBKGND */ && wParam != IntPtr.Zero)
            {
                using (System.Drawing.Graphics surface = System.Drawing.Graphics.FromHdc(wParam)) surface.Clear(System.Drawing.Color.FromArgb(Back.R, Back.G, Back.B));
                handled = true;
                return new IntPtr(1);
            }
            if (showPlace != 0 && (uint)message == showPlace)
            {
                handled = true;
                int place = wParam.ToInt32();
                Dispatcher.BeginInvoke(new Action(delegate { Go(SettingsPages.Get(place)); }));
            }
            return IntPtr.Zero;
        }

        protected override void OnContentRendered(EventArgs e)
        {
            base.OnContentRendered(e);
            if (open.Count == 0) FocusNav();
        }

        // The size of the last time.

        private string SizePath { get { return System.IO.Path.Combine(Store.DataDirectory, "settings-window.txt"); } }

        private void RestoreSize()
        {
            Rect area = SystemParameters.WorkArea;
            Width = 980; Height = 690;
            try
            {
                string[] parts = File.Exists(SizePath) ? File.ReadAllText(SizePath).Split(' ') : new string[0];
                int width, height;
                if (parts.Length == 3 && Int32.TryParse(parts[0], out width) && Int32.TryParse(parts[1], out height))
                {
                    Width = Math.Max(MinWidth, width); Height = Math.Max(MinHeight, height);
                    if (parts[2] == "max") WindowState = WindowState.Maximized;
                }
            }
            catch (Exception) { }   // the usual size then
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            Rect size = RestoreBounds;
            try { if (!size.IsEmpty) File.WriteAllText(SizePath, (int)size.Width + " " + (int)size.Height + " " + (WindowState == WindowState.Maximized ? "max" : "normal")); }
            catch (Exception) { }   // only a convenience
        }

        protected override void OnClosed(EventArgs e)
        {
            IsOpen = false;
            Work.Cancel();
            SystemParameters.StaticPropertyChanged -= OnSystemChanged;
            while (open.Count > 0) CloseOverlay();
            foreach (ScrollViewer view in views) if (view != null) ((Page)view.Content).Closed();
            Speech.Dispose();
            SettingsIpc.Post(SettingsIpc.ResumeShortcuts, IntPtr.Zero);
            base.OnClosed(e);
        }

        // Files and other programs. The dialogs of Windows. Null when cancelled.

        internal string PickFile(string title, string filter)
        {
            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }

        internal string[] PickFiles(string title, string filter)
        {
            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, Multiselect = true };
            return dialog.ShowDialog(this) == true ? dialog.FileNames : null;
        }

        internal string PickNewFile(string title, string filter, string name)
        {
            Microsoft.Win32.SaveFileDialog dialog = new Microsoft.Win32.SaveFileDialog { Title = title, Filter = filter, FileName = name };
            return dialog.ShowDialog(this) == true ? dialog.FileName : null;
        }

        internal string PickFolder(string description, string start, bool mayCreate)
        {
            using (System.Windows.Forms.FolderBrowserDialog dialog = new System.Windows.Forms.FolderBrowserDialog { Description = description, ShowNewFolderButton = mayCreate })
            {
                if (!String.IsNullOrEmpty(start) && Directory.Exists(start)) dialog.SelectedPath = start;
                System.Windows.Forms.NativeWindow owner = new System.Windows.Forms.NativeWindow();
                owner.AssignHandle(handle);
                try { return dialog.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK && !String.IsNullOrWhiteSpace(dialog.SelectedPath) ? dialog.SelectedPath.Trim() : null; }
                finally { owner.ReleaseHandle(); }
            }
        }

        // With the program Windows opens such a file with.
        internal void OpenFile(string file)
        {
            try { using (Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })) { } }
            catch (Exception error) { Alert(UiText.Say("meetings.notOpened"), error.Message); }
        }

        internal void OpenFolder(string folder)
        {
            try { Directory.CreateDirectory(folder); using (Process.Start("explorer.exe", "\"" + folder + "\"")) { } }
            catch (Exception error) { Alert("The folder did not open", error.Message); }
        }

        internal void OpenUrl(string url)
        {
            try { using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { } }
            catch (Exception error) { Alert("The link did not open", error.Message); }
        }

        internal bool StartMurmur(string arguments)
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(Store.ExecutablePath, arguments) { UseShellExecute = false, WorkingDirectory = Store.DataDirectory })) { }
                return true;
            }
            catch (Exception error) { Alert("Murmur did not start", error.Message); return false; }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(IntPtr window, string name, IntPtr value);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr RemoveProp(IntPtr window, string name);
    }

    // Starts WPF. Only this class touches it, so SettingsProgram (which the tray uses) loads none of it.
    internal static class SettingsUiProgram
    {
        internal static void Run(string dataDirectory, int place, Action<Exception> crashed)
        {
            // Without a target framework in its manifest an exe gets the old behaviour: blurry on a second screen.
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
            SettingsStore store = new SettingsStore(dataDirectory);
            SettingsWindow window = new SettingsWindow(store, new SpeechSource(store));
            Dispatcher.CurrentDispatcher.UnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e)
            {
                e.Handled = true;
                crashed(e.Exception);
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            };
            window.Closed += delegate { Dispatcher.CurrentDispatcher.InvokeShutdown(); };
            Open(window, place);
            Dispatcher.Run();
        }

        // Shown first: a group can only be scrolled to, and an update only be told to wait, once there is a window.
        internal static void Open(SettingsWindow window, int place)
        {
            window.Show();
            window.Go(SettingsPages.Get(place) ?? SettingsPages.Get(0));
        }
    }
}
