using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Ui
{
    // The one dark theme for every Murmur window. SettingsForm's Ink/Muted/... members and
    // the setup wizard's colours point here, so retokening this class restyles the app.
    // Palette (all text pairings meet WCAG AA on Window/Card):
    //   Window #0B0B0D, Sidebar #111114, Card #16161A inputs/cards, Raised #1F1F26 hover,
    //   Line #26262B, Text #F4F4F5, Muted #93939E, Link #84B8FF, Error #FF6A5E,
    //   Saved #4ADE80, Warning #FFB224. The accent is soft white: primary action fills are
    //   Text with OnText (near-black) lettering. Checkable controls are owner-drawn in the
    //   accent blue (CheckBlue #2B88D8, white tick) with a light unchecked outline
    //   (CheckBorder #A1A1AA); disabled controls are owner-drawn too because WinForms paints
    //   disabled text with a system grey that is near-black on this palette. Hierarchy is
    //   consistent on every channel: enabled borders use LineStrong (#5C5C68, ~3:1 on
    //   Window), disabled borders use the weaker DisabledBorder (#3F3F48); enabled text is
    //   Text, secondary/hint text is Muted, and DisabledText (#80808B, >= 4.5:1 on
    //   Window/Sidebar/Card) sits below Muted on every surface, so a disabled control is
    //   never more prominent than an enabled one. Disabled checked boxes use the dimmer
    //   CheckBlueDisabled (#246A9F) with a white tick (5.8:1 on the fill).
    internal static class Theme
    {
        internal static readonly Color Window = Color.FromArgb(11, 11, 13);     // window background
        internal static readonly Color Sidebar = Color.FromArgb(17, 17, 20);    // settings sidebar
        internal static readonly Color Card = Color.FromArgb(22, 22, 26);       // cards, inputs, secondary buttons
        internal static readonly Color Raised = Color.FromArgb(31, 31, 38);      // hover / raised surfaces
        internal static readonly Color Line = Color.FromArgb(38, 38, 43);        // borders, dividers
        internal static readonly Color LineStrong = Color.FromArgb(92, 92, 104);  // enabled borders, focus ring, logo ring
        internal static readonly Color Text = Color.FromArgb(244, 244, 245);     // primary text (soft white accent)
        internal static readonly Color Muted = Color.FromArgb(147, 147, 158);    // secondary text (hints; >= 4.5:1 even on Selection)
        internal static readonly Color OnText = Color.FromArgb(11, 11, 13);      // text on a Text fill
        internal static readonly Color Selection = Color.FromArgb(44, 44, 53);   // selected row / sidebar item
        internal static readonly Color Link = Color.FromArgb(132, 184, 255);
        internal static readonly Color LinkActive = Color.FromArgb(170, 205, 255);
        internal static readonly Color Error = Color.FromArgb(255, 106, 94);
        internal static readonly Color Saved = Color.FromArgb(74, 222, 128);
        internal static readonly Color Warning = Color.FromArgb(255, 178, 36);
        internal static readonly Color Recording = Color.FromArgb(255, 69, 58);  // recording dot (overlay/logo)
        internal static readonly Color CheckBlue = Color.FromArgb(43, 136, 216);       // checked box / selected radio fill (#2B88D8)
        internal static readonly Color CheckBlueDisabled = Color.FromArgb(36, 106, 159); // disabled checked fill (dimmed blue)
        internal static readonly Color CheckBorder = Color.FromArgb(161, 161, 170);     // unchecked box / radio outline (#A1A1AA)
        internal static readonly Color CheckBorderDisabled = Color.FromArgb(119, 119, 127); // disabled unchecked outline
        internal static readonly Color DisabledText = Color.FromArgb(128, 128, 139);    // disabled-control lettering (below Muted)
        internal static readonly Color DisabledBorder = Color.FromArgb(63, 63, 72);     // disabled-control border (weaker than LineStrong)
        internal static readonly Color DisabledSurface = Color.FromArgb(11, 11, 13);    // disabled button fill (Window)

        private static readonly HashSet<Control> Hooked = new HashSet<Control>();
        private static readonly HashSet<ComboBox> ComboWired = new HashSet<ComboBox>();
        private static readonly HashSet<ListBox> ListWired = new HashSet<ListBox>();
        private static readonly HashSet<ListView> ListViewWired = new HashSet<ListView>();
        private static readonly HashSet<DataGridView> GridWired = new HashSet<DataGridView>();
        private static readonly HashSet<TabControl> TabsWired = new HashSet<TabControl>();
        private static readonly List<TabStripPainter> TabPainters = new List<TabStripPainter>();
        private static readonly List<ListHeaderPainter> ListPainters = new List<ListHeaderPainter>();
        private static readonly List<ScrollbarPainter> ScrollbarPainters = new List<ScrollbarPainter>();
        private static readonly HashSet<Control> ScrollbarWatched = new HashSet<Control>();
        private static readonly List<ProgressPainter> ProgressPainters = new List<ProgressPainter>();
        private static readonly HashSet<Control> ProgressWatched = new HashSet<Control>();
        private static readonly List<TrackPainter> TrackPainters = new List<TrackPainter>();
        private static readonly HashSet<Control> TrackWatched = new HashSet<Control>();
        private static readonly List<DisabledTextPainter> TextPainters = new List<DisabledTextPainter>();
        private static readonly HashSet<Control> TextWatched = new HashSet<Control>();
        private static readonly List<ComboPainter> ComboPainters = new List<ComboPainter>();
        private static readonly HashSet<Control> ComboWatched = new HashSet<Control>();
        private static readonly List<BorderPainter> BorderPainters = new List<BorderPainter>();
        private static readonly HashSet<Control> BorderWatched = new HashSet<Control>();
        private static readonly List<UpDownButtonsPainter> UpDownButtonsPainters = new List<UpDownButtonsPainter>();
        private static readonly HashSet<Control> UpDownButtonsWatched = new HashSet<Control>();
        private static readonly HashSet<Control> PaintWired = new HashSet<Control>();
        private static readonly HashSet<Control> Hovered = new HashSet<Control>();
        private static readonly HashSet<Control> Pressed = new HashSet<Control>();
        private static bool processDark;

        // DWM window attributes (Windows 11 build 22000+ understands 34/35/36; older
        // builds ignore them and the immersive dark caption above still applies).
        internal const int DwmTextColorAttribute = 34;    // DWMWA_TEXT_COLOR
        internal const int DwmCaptionColorAttribute = 35; // DWMWA_CAPTION_COLOR
        internal const int DwmBorderColorAttribute = 36;  // DWMWA_BORDER_COLOR

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        // Undocumented uxtheme exports (Windows 10 1903+): preferred app mode 1 = dark.
        // Guarded: on older Windows / any failure they are simply skipped.
        [DllImport("uxtheme.dll", EntryPoint = "#135")]
        private static extern int SetPreferredAppMode(int mode);

        [DllImport("uxtheme.dll", EntryPoint = "#136")]
        private static extern void FlushMenuThemeCache();

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr window, string subAppName, string subIdList);

        // The system message font one point larger (9 pt -> 10 pt on a typical desktop),
        // scaled by the caller's DPI ratio and relative size (headings/sections scale along).
        internal static Font CreateFont(float dpiScale, float relative, FontStyle style)
        {
            using (Font system = SystemFonts.MessageBoxFont)
                return new Font(system.FontFamily.Name, (system.SizeInPoints + 1f) * relative * dpiScale, style);
        }

        // Dark immersive title bar (20, falling back to 19 on older Windows 10), plus the
        // Windows 11 caption/text/border colours where the OS understands them (34/35/36):
        // the caption takes the window colour and the caption text the theme Text colour,
        // so the title never renders dim grey on a near-black bar.
        internal static void ApplyDarkTitleBar(IntPtr window)
        {
            if (window == IntPtr.Zero) return;
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(window, 20, ref on, 4) != 0)
                    DwmSetWindowAttribute(window, 19, ref on, 4);
                int captionText = ColorRef(Text);
                DwmSetWindowAttribute(window, DwmTextColorAttribute, ref captionText, 4);
                int caption = ColorRef(Window);
                DwmSetWindowAttribute(window, DwmCaptionColorAttribute, ref caption, 4);
                int border = ColorRef(Line);
                DwmSetWindowAttribute(window, DwmBorderColorAttribute, ref border, 4);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private static int ColorRef(Color color)
        {
            return color.R | (color.G << 8) | (color.B << 16);
        }

        // WCAG 2.x contrast ratio between two colours (1..21). Used by the Ui tests to
        // pin the disabled/check palette; also handy when retokening.
        internal static double ContrastRatio(Color first, Color second)
        {
            double luminance1 = RelativeLuminance(first);
            double luminance2 = RelativeLuminance(second);
            double lighter = Math.Max(luminance1, luminance2);
            double darker = Math.Min(luminance1, luminance2);
            return (lighter + 0.05) / (darker + 0.05);
        }

        private static double RelativeLuminance(Color color)
        {
            return 0.2126 * LinearChannel(color.R) + 0.7152 * LinearChannel(color.G) + 0.0722 * LinearChannel(color.B);
        }

        private static double LinearChannel(int value)
        {
            double channel = value / 255.0;
            return channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        internal static bool IsPaintWired(Control control)
        {
            return control != null && PaintWired.Contains(control);
        }

        // Process-wide dark mode for common controls, menus and MessageBox (Win10 1809+/1903+).
        // Explicit control colours in StyleTree remain the fallback everywhere else.
        internal static void EnableProcessDarkMode()
        {
            if (processDark) return;
            processDark = true;
            try
            {
                SetPreferredAppMode(1);
                FlushMenuThemeCache();
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        // Explorer's dark scrollbar/list chrome (Windows 10 1809+). Needs a handle, so it is
        // applied from HandleCreated as well as immediately when one already exists.
        internal static void ApplyDarkChrome(Control control)
        {
            if (control == null || !control.IsHandleCreated) return;
            try { SetWindowTheme(control.Handle, "DarkMode_Explorer", null); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        // Hooks a form for its dark title bar and styles everything already in it. Controls
        // added later (pane catalogue rows and the like) are styled as they arrive.
        internal static void StyleForm(Form form)
        {
            if (form == null) return;
            Hook(form);
            StyleTree(form);
            if (form.IsHandleCreated) ApplyDarkTitleBar(form.Handle);
        }

        internal static void StyleTree(Control root)
        {
            if (root == null) return;
            Hook(root);
            StyleControl(root);
            foreach (Control child in root.Controls) StyleTree(child);
        }

        // Themed replacements for MessageBox (which renders light on current Windows
        // even with the process dark mode): a fixed dark dialog in the UpdatePrompt
        // pattern, with button widths and label height measured from the text so
        // long button labels and multi-paragraph messages are never clipped.
        internal static bool ShowConfirm(IWin32Window owner, string text, string yes, string no)
        {
            return ShowDialog(owner, text, new string[] { yes, no }) == 0;
        }

        internal static void ShowAlert(IWin32Window owner, string text)
        {
            ShowDialog(owner, text, new string[] { "OK" });
        }

        private static int ShowDialog(IWin32Window owner, string text, string[] buttons)
        {
            int fallback = buttons.Length > 1 ? 1 : 0;
            try
            {
                using (Form dialog = new Form())
                {
                    dialog.Text = "Murmur";
                    dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dialog.MaximizeBox = false; dialog.MinimizeBox = false;
                    dialog.ShowInTaskbar = owner == null;
                    dialog.StartPosition = owner != null ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
                    Font dialogFont = CreateFont(1f, 1f, FontStyle.Regular);
                    dialog.Font = dialogFont;
                    dialog.Disposed += delegate { dialogFont.Dispose(); };
                    dialog.BackColor = Window;
                    dialog.ForeColor = Text;
                    dialog.AutoScaleMode = AutoScaleMode.Font;

                    int[] widths = new int[buttons.Length];
                    int total = 0;
                    for (int i = 0; i < buttons.Length; i++)
                    {
                        widths[i] = Math.Max(96, TextRenderer.MeasureText(buttons[i], dialogFont).Width + 28);
                        total += widths[i] + (i > 0 ? 8 : 0);
                    }
                    int clientWidth = Math.Max(520, total + 32);
                    int labelWidth = clientWidth - 32;
                    int buttonHeight = Math.Max(30, dialogFont.Height + 12);
                    // The font grows with display scaling, so only the screen limits the text.
                    dialog.ClientSize = new Size(clientWidth, 100);
                    int titleBar = dialog.Height - dialog.ClientSize.Height;
                    Screen screen = owner != null ? Screen.FromHandle(owner.Handle) : Screen.FromPoint(Control.MousePosition);
                    int labelHeight = DialogTextHeight(text, dialogFont, labelWidth, screen.WorkingArea.Height - titleBar - (16 + 14 + buttonHeight + 16));
                    int buttonsY = 16 + labelHeight + 14;
                    dialog.ClientSize = new Size(clientWidth, buttonsY + buttonHeight + 16);

                    Label message = new Label { Text = text, AutoSize = false };
                    message.SetBounds(16, 16, labelWidth, labelHeight);
                    dialog.Controls.Add(message);

                    int result = fallback;
                    int right = clientWidth - 16;
                    for (int i = buttons.Length - 1; i >= 0; i--)
                    {
                        int index = i;
                        Button button = new Button { Text = buttons[i] };
                        button.SetBounds(right - widths[i], buttonsY, widths[i], buttonHeight);
                        right -= widths[i] + 8;
                        button.Click += delegate { result = index; dialog.Close(); };
                        dialog.Controls.Add(button);
                        if (i == 0) dialog.AcceptButton = button;
                        else if (i == buttons.Length - 1) dialog.CancelButton = button;
                    }
                    StyleForm(dialog);
                    if (owner != null) dialog.ShowDialog(owner);
                    else dialog.ShowDialog();
                    return result;
                }
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        internal static int DialogTextHeight(string text, Font font, int width, int room)
        {
            int needed = TextRenderer.MeasureText(text ?? "", font, new Size(width, 10000), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            return Math.Max(font.Height, Math.Min(needed, room));
        }

        private static void Hook(Control control)
        {
            if (!Hooked.Add(control)) return;
            control.ControlAdded += delegate(object sender, ControlEventArgs e) { StyleTree(e.Control); };
            control.HandleCreated += delegate
            {
                if (control is Form) ApplyDarkTitleBar(control.Handle);
                if (control is ScrollableControl || control is ProgressBar) ApplyDarkChrome(control);
            };
            control.Disposed += delegate
            {
                Hooked.Remove(control);
                ComboBox combo = control as ComboBox;
                if (combo != null) ComboWired.Remove(combo);
                ListBox list = control as ListBox;
                if (list != null) ListWired.Remove(list);
                ListView listView = control as ListView;
                if (listView != null) ListViewWired.Remove(listView);
                DataGridView grid = control as DataGridView;
                if (grid != null) GridWired.Remove(grid);
                TabControl tabs = control as TabControl;
                if (tabs != null) TabsWired.Remove(tabs);
                PaintWired.Remove(control);
                Hovered.Remove(control);
                Pressed.Remove(control);
            };
            if (control.IsHandleCreated)
            {
                if (control is Form) ApplyDarkTitleBar(control.Handle);
                if (control is ScrollableControl || control is ProgressBar) ApplyDarkChrome(control);
            }
        }

        // DarkMode_Explorer does not darken scrollbars on current Windows, so the
        // scrollbar area of text/list/grid/pane controls is repainted after paint.
        private static void WatchScrollbar(Control control)
        {
            WatchScrollbar(control, false);
        }

        private static void WatchScrollbar(Control control, bool themedBorder)
        {
            // A TextBoxBase HWND already has the DisabledTextPainter subclass; a second
            // NativeWindow on the same handle steals the window proc and the scrollbar
            // would never repaint (the invisible EDIT scrollbar). The text painter
            // repaints the scrollbar and border itself, so just ensure it exists.
            TextBoxBase textBase = control as TextBoxBase;
            if (textBase != null)
            {
                WatchTextPainter(textBase);
                return;
            }
            if (!ScrollbarWatched.Add(control)) return;
            ScrollbarPainter painter = new ScrollbarPainter(control, themedBorder);
            ScrollbarPainters.Add(painter);
            control.HandleCreated += delegate { painter.Attach(); };
            control.Disposed += delegate { painter.Detach(); ScrollbarPainters.Remove(painter); ScrollbarWatched.Remove(control); };
            if (control.IsHandleCreated) painter.Attach();
        }

        private static void WatchTrack(TrackBar track)
        {
            if (track == null || !TrackWatched.Add(track)) return;
            TrackPainter painter = new TrackPainter(track);
            TrackPainters.Add(painter);
            track.HandleCreated += delegate { painter.Attach(); };
            track.Disposed += delegate { painter.Detach(); TrackPainters.Remove(painter); TrackWatched.Remove(track); };
            if (track.IsHandleCreated) painter.Attach();
        }

        // TextBoxBase (TextBox, RichTextBox, the NumericUpDown edit child) does not raise
        // Paint for WM_PRINTCLIENT, so PrintWindow screenshots (and any print-client
        // rendering) would show the native disabled grey; a NativeWindow painter repaints
        // disabled text on both WM_PAINT and WM_PRINTCLIENT like ProgressPainter does.
        private static void WatchTextPainter(TextBoxBase control)
        {
            if (control == null || !TextWatched.Add(control)) return;
            DisabledTextPainter painter = new DisabledTextPainter(control);
            TextPainters.Add(painter);
            control.HandleCreated += delegate { painter.Attach(); };
            control.Disposed += delegate { painter.Detach(); TextPainters.Remove(painter); TextWatched.Remove(control); };
            if (control.IsHandleCreated) painter.Attach();
        }

        private static void WatchComboPainter(ComboBox combo)
        {
            if (combo == null || !ComboWatched.Add(combo)) return;
            ComboPainter painter = new ComboPainter(combo);
            ComboPainters.Add(painter);
            combo.HandleCreated += delegate { painter.Attach(); };
            combo.Disposed += delegate { painter.Detach(); ComboPainters.Remove(painter); ComboWatched.Remove(combo); };
            if (combo.IsHandleCreated) painter.Attach();
        }

        // Whole-window themed border for controls without a NativeWindow painter yet
        // (the NumericUpDown parent; its edit/spinner children paint separately).
        private static void WatchBorder(Control control)
        {
            if (control == null || !BorderWatched.Add(control)) return;
            BorderPainter painter = new BorderPainter(control);
            BorderPainters.Add(painter);
            control.HandleCreated += delegate { painter.Attach(); };
            control.Disposed += delegate { painter.Detach(); BorderPainters.Remove(painter); BorderWatched.Remove(control); };
            if (control.IsHandleCreated) painter.Attach();
        }

        private static void WatchUpDownButtons(Control control)
        {
            if (control == null || !UpDownButtonsWatched.Add(control)) return;
            UpDownButtonsPainter painter = new UpDownButtonsPainter(control);
            UpDownButtonsPainters.Add(painter);
            control.HandleCreated += delegate { painter.Attach(); };
            control.Disposed += delegate { painter.Detach(); UpDownButtonsPainters.Remove(painter); UpDownButtonsWatched.Remove(control); };
            if (control.IsHandleCreated) painter.Attach();
        }

        private static void WatchProgress(Control control)
        {
            if (!ProgressWatched.Add(control)) return;
            ProgressPainter painter = new ProgressPainter(control as ProgressBar);
            ProgressPainters.Add(painter);
            control.HandleCreated += delegate { painter.Attach(); };
            control.Disposed += delegate { painter.Detach(); ProgressPainters.Remove(painter); ProgressWatched.Remove(control); };
            if (control.IsHandleCreated) painter.Attach();
        }

        private static bool IsLight(Color color)
        {
            return color.R > 225 && color.G > 225 && color.B > 225;
        }

        private static void StyleControl(Control control)
        {
            Button button = control as Button;
            if (button != null)
            {
                // Flat buttons the caller already themed (the wizard's primary/secondary
                // pair) keep their colours; stock visual-style buttons become flat dark.
                if (button.FlatStyle != FlatStyle.Flat || button.UseVisualStyleBackColor)
                {
                    button.UseVisualStyleBackColor = false;
                    button.FlatStyle = FlatStyle.Flat;
                    button.BackColor = Card;
                    button.ForeColor = Text;
                    button.FlatAppearance.BorderColor = LineStrong;
                    button.FlatAppearance.MouseOverBackColor = Raised;
                    button.FlatAppearance.MouseDownBackColor = Selection;
                }
                // Owner-drawn: FlatStyle colours alone paint disabled buttons with the
                // system grey (near-black on Card), so the painter owns fill/border/text.
                WirePaint(button);
                return;
            }

            CheckBox check = control as CheckBox;
            if (check != null)
            {
                check.FlatStyle = FlatStyle.Flat;
                check.UseMnemonic = false; // an "&" in the text is an "&"; only buttons have access keys
                check.ForeColor = Text;
                if (check.Parent != null) check.BackColor = check.Parent.BackColor;
                WirePaint(check);
                return;
            }

            RadioButton radio = control as RadioButton;
            if (radio != null)
            {
                radio.FlatStyle = FlatStyle.Flat;
                radio.UseMnemonic = false;
                radio.ForeColor = Text;
                if (radio.Parent != null) radio.BackColor = radio.Parent.BackColor;
                WirePaint(radio);
                return;
            }

            TextBox textBox = control as TextBox;
            if (textBox != null)
            {
                textBox.BackColor = Card;
                textBox.ForeColor = Text;
                WatchScrollbar(textBox);
                WirePaint(textBox);
                return;
            }

            RichTextBox richText = control as RichTextBox;
            if (richText != null)
            {
                richText.BackColor = Card;
                richText.ForeColor = Text;
                WatchScrollbar(richText);
                WirePaint(richText);
                return;
            }

            // The NumericUpDown edit box is a TextBoxBase child (UpDownBase+UpDownEdit):
            // it repaints after its parent, so it needs its own disabled painter or the
            // system grey text covers the parent's.
            TextBoxBase textBase = control as TextBoxBase;
            if (textBase != null && !(control is NumericUpDown))
            {
                textBase.BackColor = Card;
                textBase.ForeColor = Text;
                WirePaint(textBase);
                return;
            }

            NumericUpDown number = control as NumericUpDown;
            if (number != null)
            {
                number.BackColor = Card;
                number.ForeColor = Text;
                WirePaint(number);
                WatchBorder(number);
                return;
            }

            // The spinner face is a separate child window (UpDownButtons) that also
            // repaints after the NumericUpDown, so it is painted in theme colours too.
            if (control.GetType().Name == "UpDownButtons")
            {
                WirePaint(control);
                WatchUpDownButtons(control);
                return;
            }

            ProgressBar progress = control as ProgressBar;
            if (progress != null)
            {
                // The stock bar paints a chunky accent fill on a light track even with
                // DarkMode_Explorer; repaint it smooth in theme colours (track Raised,
                // fill CheckBlue, border LineStrong).
                WatchProgress(progress);
                return;
            }

            ComboBox combo = control as ComboBox;
            if (combo != null)
            {
                combo.BackColor = Card;
                combo.ForeColor = Text;
                WatchComboPainter(combo);
                if (combo.DropDownStyle == ComboBoxStyle.DropDownList)
                {
                    combo.DrawMode = DrawMode.OwnerDrawFixed;
                    WireCombo(combo);
                }
                else
                {
                    // Editable combos cannot be owner-drawn item-wise; the painter only
                    // repaints the edit text while disabled (system grey is illegible here).
                    WirePaint(combo);
                }
                return;
            }

            ListBox listBox = control as ListBox;
            if (listBox != null)
            {
                if (listBox.DrawMode == DrawMode.Normal)
                {
                    listBox.BackColor = Card;
                    listBox.ForeColor = Text;
                    listBox.DrawMode = DrawMode.OwnerDrawFixed;
                    WireList(listBox);
                }
                WatchScrollbar(listBox, true);
                return;
            }

            ListView listView = control as ListView;
            if (listView != null)
            {
                listView.BackColor = Card;
                listView.ForeColor = Text;
                // The themed column header stays light on current Windows even with
                // DarkMode_Explorer, so details views are owner-drawn (header + rows).
                if (listView.View == View.Details)
                {
                    listView.OwnerDraw = true;
                    WireListView(listView);
                }
                WatchScrollbar(listView, true);
                return;
            }

            DataGridView grid = control as DataGridView;
            if (grid != null)
            {
                grid.BackgroundColor = Window;
                grid.GridColor = Line;
                grid.EnableHeadersVisualStyles = false;
                grid.ColumnHeadersDefaultCellStyle.BackColor = Raised;
                grid.ColumnHeadersDefaultCellStyle.ForeColor = Text;
                grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Raised;
                grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Text;
                grid.DefaultCellStyle.BackColor = Card;
                grid.DefaultCellStyle.ForeColor = Text;
                grid.DefaultCellStyle.SelectionBackColor = Selection;
                grid.DefaultCellStyle.SelectionForeColor = Text;
                grid.AlternatingRowsDefaultCellStyle.BackColor = Sidebar;
                grid.AlternatingRowsDefaultCellStyle.ForeColor = Text;
                grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = Selection;
                grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = Text;
                grid.RowHeadersDefaultCellStyle.BackColor = Window;
                grid.RowHeadersDefaultCellStyle.ForeColor = Muted;
                grid.RowHeadersDefaultCellStyle.SelectionBackColor = Selection;
                grid.RowHeadersDefaultCellStyle.SelectionForeColor = Text;
                WireGridChecks(grid);
                WatchScrollbar(grid, true);
                return;
            }

            TabControl tabs = control as TabControl;
            if (tabs != null)
            {
                tabs.BackColor = Window;
                tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
                WireTabs(tabs);
                return;
            }

            if (control is TabPage)
            {
                control.BackColor = Window;
                return;
            }

            LinkLabel link = control as LinkLabel;
            if (link != null)
            {
                link.UseMnemonic = false;
                link.LinkColor = Link;
                link.ActiveLinkColor = LinkActive;
                link.VisitedLinkColor = Link;
                link.DisabledLinkColor = DisabledText;
                WirePaint(link);
                return;
            }

            TrackBar track = control as TrackBar;
            if (track != null)
            {
                if (track.BackColor == Color.Transparent) track.BackColor = Window;
                track.ForeColor = Muted;
                WatchTrack(track);
                return;
            }

            TreeView tree = control as TreeView;
            if (tree != null)
            {
                tree.BackColor = Card;
                tree.ForeColor = Text;
                tree.LineColor = Muted;
                return;
            }

            if (control is GroupBox)
            {
                control.ForeColor = Text;
                if (IsLight(control.BackColor)) control.BackColor = Window;
                return;
            }

            // Containers and labels: only an explicitly light background is replaced, so
            // ambient (inherited) surfaces and deliberate fills are left alone.
            if (control is Panel || control is Label || control is UserControl)
            {
                if (IsLight(control.BackColor)) control.BackColor = Window;
                Panel panel = control as Panel;
                if (panel != null && panel.AutoScroll) WatchScrollbar(panel);
                Label label = control as Label;
                if (label != null) { label.UseMnemonic = false; WirePaint(label); }
            }
        }

        // Owner-draw installation for controls FlatStyle/system painting renders illegibly
        // on the dark palette: buttons/checks/radios always (blue checks, disabled legibility),
        // and text-like controls only while disabled (their enabled painting already honours
        // ForeColor). Painters repaint over the native paint in the same WM_PAINT, including
        // WM_PRINTCLIENT rendering used by PrintWindow screenshots.
        private static void WirePaint(Control control)
        {
            if (control == null || !PaintWired.Add(control)) return;
            control.Paint += ThemePaint;
            CheckBox scaled = control as CheckBox;
            if ((scaled != null && scaled.Appearance != Appearance.Button) || control is RadioButton || control is NumericUpDown) ReserveScaledRoom(control);
            control.EnabledChanged += delegate { if (!control.IsDisposed) control.Invalidate(); };
            TextBoxBase textBase = control as TextBoxBase;
            if (textBase != null) WatchTextPainter(textBase);
            ButtonBase buttonBase = control as ButtonBase;
            if (buttonBase != null)
            {
                buttonBase.MouseEnter += delegate { Hovered.Add(buttonBase); buttonBase.Invalidate(); };
                buttonBase.MouseLeave += delegate { Hovered.Remove(buttonBase); Pressed.Remove(buttonBase); if (!buttonBase.IsDisposed) buttonBase.Invalidate(); };
                buttonBase.MouseDown += delegate { Pressed.Add(buttonBase); };
                buttonBase.MouseUp += delegate { Pressed.Remove(buttonBase); if (!buttonBase.IsDisposed) buttonBase.Invalidate(); };
                buttonBase.GotFocus += delegate { if (!buttonBase.IsDisposed) buttonBase.Invalidate(); };
                buttonBase.LostFocus += delegate { if (!buttonBase.IsDisposed) buttonBase.Invalidate(); };
            }
            CheckBox check = control as CheckBox;
            if (check != null)
            {
                check.CheckedChanged += delegate { if (!check.IsDisposed) check.Invalidate(); };
                check.CheckStateChanged += delegate { if (!check.IsDisposed) check.Invalidate(); };
            }
            RadioButton radio = control as RadioButton;
            if (radio != null)
            {
                radio.CheckedChanged += delegate { if (!radio.IsDisposed) radio.Invalidate(); };
            }
        }

        private static void ThemePaint(object sender, PaintEventArgs e)
        {
            Control control = sender as Control;
            if (control == null || control.IsDisposed) return;
            try
            {
                Graphics graphics = e.Graphics;
                LinkLabel link = control as LinkLabel;
                if (link != null) { PaintLabel(graphics, link); return; }
                Button button = control as Button;
                if (button != null) { PaintButtonBase(graphics, button); return; }
                CheckBox check = control as CheckBox;
                if (check != null)
                {
                    if (check.Appearance == Appearance.Button) PaintButtonBase(graphics, check);
                    else PaintCheckable(graphics, check);
                    return;
                }
                RadioButton radio = control as RadioButton;
                if (radio != null)
                {
                    if (radio.Appearance == Appearance.Button) PaintButtonBase(graphics, radio);
                    else PaintCheckable(graphics, radio);
                    return;
                }
                NumericUpDown number = control as NumericUpDown;
                if (number != null) { PaintNumericUpDown(graphics, number); return; }
                TextBoxBase textBase = control as TextBoxBase;
                if (textBase != null) { PaintTextBoxBase(graphics, textBase); return; }
                ComboBox combo = control as ComboBox;
                if (combo != null) { PaintComboDisabled(graphics, combo); return; }
                if (control.GetType().Name == "UpDownButtons") { PaintUpDownButtons(graphics, control); return; }
                Label label = control as Label;
                if (label != null) PaintLabel(graphics, label);
            }
            catch (Exception) { }
        }

        // Control.DeviceDpi stays 96 without an app.config, whatever the display scaling.
        private static int WindowDpi(IntPtr window)
        {
            try { return Math.Max(96, (int)GetDpiForWindow(window)); }
            catch (EntryPointNotFoundException) { return 96; } // before Windows 10 1607
        }

        private static float DpiScale(Control control)
        {
            return control.IsHandleCreated ? WindowDpi(control.Handle) / 96f : 1f;
        }

        // WinForms measures check boxes, radio buttons and spinners for 100%. The painters scale their
        // marks, so on a scaled display the text needs that much more room and the spinner more width.
        private static void ReserveScaledRoom(Control control)
        {
            EventHandler reserve = delegate
            {
                float scale = DpiScale(control);
                NumericUpDown number = control as NumericUpDown;
                if (number != null) { WidenSpinner(number, scale); return; }
                int extra = (int)Math.Round(21f * (scale - 1f)); // PaintCheckable: inset 2 + mark 14 + gap 5
                if (control.Padding.Right != extra) control.Padding = new Padding(0, 0, extra, 0);
            };
            control.HandleCreated += reserve;
            NumericUpDown spinner = control as NumericUpDown;
            if (spinner != null)
            {
                spinner.Layout += delegate { reserve(spinner, EventArgs.Empty); }; // each layout puts the 100% width back
                spinner.Controls[1].HandleCreated += reserve;
            }
            if (control.IsHandleCreated) reserve(control, EventArgs.Empty);
        }

        private const uint EmSetMargins = 0x00D3;
        private const int EcRightMargin = 2;

        private static void WidenSpinner(NumericUpDown number, float scale)
        {
            if (scale <= 1f || number.Controls.Count < 2) return;
            Control buttons = number.Controls[0], edit = number.Controls[1];
            int width = Math.Min((int)Math.Round(16f * scale), number.Width / 2);
            number.SuspendLayout();
            if (buttons.Width < width) buttons.SetBounds(buttons.Right - width, buttons.Top, width, buttons.Height);
            number.ResumeLayout(false);
            // Resizing the edit box would make WinForms put both back, so its text keeps clear instead.
            if (edit.IsHandleCreated) SendMessage(edit.Handle, EmSetMargins, new IntPtr(EcRightMargin), new IntPtr(Math.Max(0, edit.Right - buttons.Left) << 16));
        }

        private static Color EffectiveBackColor(Control control)
        {
            for (Control current = control; current != null; current = current.Parent)
            {
                if (current.BackColor != Color.Transparent) return current.BackColor;
            }
            return Window;
        }

        private static bool IsEffectivelyEnabled(Control control)
        {
            for (Control current = control; current != null; current = current.Parent)
            {
                if (!current.Enabled) return false;
            }
            return true;
        }

        private static bool IsChecked(ButtonBase control)
        {
            CheckBox check = control as CheckBox;
            if (check != null) return check.Checked;
            RadioButton radio = control as RadioButton;
            if (radio != null) return radio.Checked;
            return false;
        }

        private static TextFormatFlags AlignmentFlags(ContentAlignment alignment, TextFormatFlags fallback)
        {
            TextFormatFlags flags = fallback;
            if (alignment == ContentAlignment.TopLeft || alignment == ContentAlignment.MiddleLeft || alignment == ContentAlignment.BottomLeft)
                flags |= TextFormatFlags.Left;
            else if (alignment == ContentAlignment.TopCenter || alignment == ContentAlignment.MiddleCenter || alignment == ContentAlignment.BottomCenter)
                flags |= TextFormatFlags.HorizontalCenter;
            else if (alignment == ContentAlignment.TopRight || alignment == ContentAlignment.MiddleRight || alignment == ContentAlignment.BottomRight)
                flags |= TextFormatFlags.Right;
            if (alignment == ContentAlignment.TopLeft || alignment == ContentAlignment.TopCenter || alignment == ContentAlignment.TopRight)
                flags |= TextFormatFlags.Top;
            else if (alignment == ContentAlignment.BottomLeft || alignment == ContentAlignment.BottomCenter || alignment == ContentAlignment.BottomRight)
                flags |= TextFormatFlags.Bottom;
            else
                flags |= TextFormatFlags.VerticalCenter;
            return flags;
        }

        private static void DrawTick(Graphics graphics, Rectangle box, Color color)
        {
            float side = box.Width;
            using (Pen pen = new Pen(color, Math.Max(1.4f, side / 6f)))
            {
                pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                pen.LineJoin = System.Drawing.Drawing2D.LineJoin.Round;
                graphics.DrawLines(pen, new PointF[]
                {
                    new PointF(box.Left + side * 0.20f, box.Top + side * 0.52f),
                    new PointF(box.Left + side * 0.42f, box.Top + side * 0.72f),
                    new PointF(box.Right - side * 0.18f, box.Top + side * 0.28f)
                });
            }
        }

        // One border system everywhere: enabled controls get LineStrong, disabled
        // controls the weaker DisabledBorder (never the reverse). Internal cell/row
        // dividers keep the subtler Line.
        private static Color ThemedBorderColor(Control control)
        {
            return IsEffectivelyEnabled(control) ? LineStrong : DisabledBorder;
        }

        // A control the caller made borderless (BorderStyle.None) owns its framing —
        // e.g. the setup Try-it box sits in a 1px frame Panel and the sidebar nav list
        // is deliberately frameless — so the themed border must not add its own.
        private static bool HasNativeBorder(Control control)
        {
            ListView listView = control as ListView;
            if (listView != null) return listView.BorderStyle != BorderStyle.None;
            ListBox listBox = control as ListBox;
            if (listBox != null) return listBox.BorderStyle != BorderStyle.None;
            DataGridView grid = control as DataGridView;
            if (grid != null) return grid.BorderStyle != BorderStyle.None;
            TextBoxBase textBase = control as TextBoxBase;
            if (textBase != null) return textBase.BorderStyle != BorderStyle.None;
            NumericUpDown number = control as NumericUpDown;
            if (number != null) return number.BorderStyle != BorderStyle.None;
            return true;
        }

        private static void DrawThemedBorder(Graphics graphics, Control control, Rectangle rect)
        {
            if (rect.Width <= 1 || rect.Height <= 1 || !HasNativeBorder(control)) return;
            // Two concentric strokes: the native FixedSingle/combo frame is 2px (an
            // outer grey row plus an inner near-white row), so a single 1px stroke on
            // the outer edge leaves the inner white row visible inside it.
            using (Pen pen = new Pen(ThemedBorderColor(control)))
            {
                graphics.DrawRectangle(pen, rect.X, rect.Y, Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1));
                if (rect.Width > 3 && rect.Height > 3)
                    graphics.DrawRectangle(pen, rect.X + 1, rect.Y + 1, Math.Max(0, rect.Width - 3), Math.Max(0, rect.Height - 3));
            }
        }

        // Solid focus ring (the dotted native rectangle vanishes on dark fills).
        // LineStrong reads on both dark fills and the white primary fill.
        private static void DrawSolidFocus(Graphics graphics, Rectangle rect)
        {
            if (rect.Width <= 1 || rect.Height <= 1) return;
            using (Pen pen = new Pen(LineStrong))
                graphics.DrawRectangle(pen, rect.X, rect.Y, Math.Max(0, rect.Width - 1), Math.Max(0, rect.Height - 1));
        }

        // Offset of the client origin inside the window (the native border thickness),
        // so a whole-window border can be painted in client coordinates on
        // WM_PRINTCLIENT and in window coordinates on WM_PAINT/WM_PRINT.
        private static Point ClientOffset(Control control)
        {
            try
            {
                RECT windowRect;
                if (control == null || !control.IsHandleCreated || !GetWindowRect(control.Handle, out windowRect))
                    return Point.Empty;
                Point client = control.PointToScreen(Point.Empty);
                return new Point(client.X - windowRect.Left, client.Y - windowRect.Top);
            }
            catch (Exception) { return Point.Empty; }
        }

        private static Rectangle BorderRect(Control control, bool clientCoords)
        {
            if (clientCoords)
            {
                Point offset = ClientOffset(control);
                return new Rectangle(-offset.X, -offset.Y, control.Width, control.Height);
            }
            return new Rectangle(0, 0, control.Width, control.Height);
        }

        private static void PaintButtonBase(Graphics graphics, ButtonBase control)
        {
            Rectangle bounds = control.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            bool enabled = IsEffectivelyEnabled(control);
            Button button = control as Button;
            Color fill;
            Color border;
            Color textColor;
            if (!enabled)
            {
                // Disabled is fainter than enabled on every channel: Window fill,
                // the weaker DisabledBorder, DisabledText lettering. A disabled
                // primary (light fill) dims the same way instead of stepping up to Card.
                fill = DisabledSurface;
                border = DisabledBorder;
                textColor = DisabledText;
            }
            else if (button != null)
            {
                fill = button.BackColor;
                if (Pressed.Contains(button) && !button.FlatAppearance.MouseDownBackColor.IsEmpty)
                    fill = button.FlatAppearance.MouseDownBackColor;
                else if (Hovered.Contains(button) && !button.FlatAppearance.MouseOverBackColor.IsEmpty)
                    fill = button.FlatAppearance.MouseOverBackColor;
                border = button.FlatAppearance.BorderColor.IsEmpty ? LineStrong : button.FlatAppearance.BorderColor;
                // Panes that set the old subtle Line border directly get the unified
                // enabled edge too; a deliberately different border colour is kept.
                if (border == Line) border = LineStrong;
                textColor = control.ForeColor;
            }
            else
            {
                bool on = IsChecked(control);
                fill = on ? CheckBlue : control.BackColor;
                border = on ? CheckBlue : Line;
                textColor = control.ForeColor;
            }
            using (SolidBrush brush = new SolidBrush(fill)) graphics.FillRectangle(brush, bounds);
            using (Pen pen = new Pen(border)) graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);

            Padding padding = control.Padding;
            Rectangle area = new Rectangle(
                bounds.X + padding.Left,
                bounds.Y + padding.Top,
                Math.Max(0, bounds.Width - padding.Horizontal),
                Math.Max(0, bounds.Height - padding.Vertical));
            string text = control.Text ?? String.Empty;
            Image image = control.Image;
            if (image != null && area.Width > 0 && area.Height > 0)
            {
                Size imageSize = image.Size;
                Size textSize = text.Length == 0 ? Size.Empty : TextRenderer.MeasureText(text, control.Font);
                if (control.TextImageRelation == TextImageRelation.Overlay)
                {
                    DrawAlignedImage(graphics, image, area, control.ImageAlign);
                    if (text.Length > 0)
                    {
                        TextFormatFlags flags = AlignmentFlags(control.TextAlign, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                        TextRenderer.DrawText(graphics, text, control.Font, area, textColor, flags);
                    }
                }
                else if (control.TextImageRelation == TextImageRelation.ImageAboveText || control.TextImageRelation == TextImageRelation.TextAboveImage)
                {
                    int gap = Math.Max(2, (int)Math.Round(4f * DpiScale(control)));
                    int groupHeight = imageSize.Height + gap + textSize.Height;
                    int startY = area.Y + Math.Max(0, (area.Height - groupHeight) / 2);
                    int imageY = control.TextImageRelation == TextImageRelation.ImageAboveText ? startY : startY + textSize.Height + gap;
                    int textY = control.TextImageRelation == TextImageRelation.ImageAboveText ? startY + imageSize.Height + gap : startY;
                    graphics.DrawImage(image, area.X + Math.Max(0, (area.Width - imageSize.Width) / 2), imageY);
                    if (text.Length > 0)
                        TextRenderer.DrawText(graphics, text, control.Font,
                            new Rectangle(area.X, textY, area.Width, textSize.Height), textColor,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                }
                else
                {
                    int gap = Math.Max(2, (int)Math.Round(4f * DpiScale(control)));
                    int groupWidth = imageSize.Width + (text.Length > 0 ? gap + textSize.Width : 0);
                    int startX = area.X + Math.Max(0, (area.Width - groupWidth) / 2);
                    if (control.TextAlign == ContentAlignment.MiddleLeft || control.TextAlign == ContentAlignment.TopLeft || control.TextAlign == ContentAlignment.BottomLeft)
                        startX = area.X;
                    else if (control.TextAlign == ContentAlignment.MiddleRight || control.TextAlign == ContentAlignment.TopRight || control.TextAlign == ContentAlignment.BottomRight)
                        startX = area.Right - groupWidth;
                    int midY = area.Y + area.Height / 2;
                    bool imageFirst = control.TextImageRelation != TextImageRelation.TextBeforeImage;
                    int imageX = imageFirst ? startX : startX + textSize.Width + gap;
                    int textX = imageFirst ? startX + imageSize.Width + gap : startX;
                    graphics.DrawImage(image, imageX, midY - imageSize.Height / 2);
                    if (text.Length > 0)
                        TextRenderer.DrawText(graphics, text, control.Font,
                            new Rectangle(textX, area.Y, Math.Max(0, area.Right - textX), area.Height), textColor,
                            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                }
            }
            else if (text.Length > 0 && area.Width > 0 && area.Height > 0)
            {
                TextFormatFlags flags = AlignmentFlags(control.TextAlign, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(graphics, text, control.Font, area, textColor, flags);
            }
            if (enabled && control.Focused)
            {
                Rectangle focus = new Rectangle(bounds.X + 2, bounds.Y + 2, Math.Max(0, bounds.Width - 5), Math.Max(0, bounds.Height - 5));
                DrawSolidFocus(graphics, focus);
            }
        }

        private static void DrawAlignedImage(Graphics graphics, Image image, Rectangle area, ContentAlignment alignment)
        {
            int x = area.X;
            if (alignment == ContentAlignment.TopCenter || alignment == ContentAlignment.MiddleCenter || alignment == ContentAlignment.BottomCenter)
                x = area.X + Math.Max(0, (area.Width - image.Width) / 2);
            else if (alignment == ContentAlignment.TopRight || alignment == ContentAlignment.MiddleRight || alignment == ContentAlignment.BottomRight)
                x = area.Right - image.Width;
            int y = area.Y + Math.Max(0, (area.Height - image.Height) / 2);
            if (alignment == ContentAlignment.TopLeft || alignment == ContentAlignment.TopCenter || alignment == ContentAlignment.TopRight)
                y = area.Y;
            else if (alignment == ContentAlignment.BottomLeft || alignment == ContentAlignment.BottomCenter || alignment == ContentAlignment.BottomRight)
                y = area.Bottom - image.Height;
            graphics.DrawImage(image, x, y);
        }

        private static void PaintCheckable(Graphics graphics, ButtonBase control)
        {
            Rectangle bounds = control.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            bool enabled = IsEffectivelyEnabled(control);
            Color back = control.BackColor == Color.Transparent ? EffectiveBackColor(control) : control.BackColor;
            using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, bounds);
            float scale = DpiScale(control);
            int side = (int)Math.Round(14f * scale);
            int maxSide = Math.Max(8, bounds.Height - 2);
            if (side > maxSide) side = maxSide;
            if (side < 8) side = Math.Min(8, bounds.Height);
            int inset = Math.Max(1, (int)Math.Round(2f * scale));
            int gap = Math.Max(3, (int)Math.Round(5f * scale));
            bool rightToLeft = control.RightToLeft == RightToLeft.Yes;
            int glyphX = rightToLeft ? bounds.Right - inset - side : bounds.X + inset;
            int glyphY = bounds.Y + Math.Max(0, (bounds.Height - side) / 2);
            Rectangle glyph = new Rectangle(glyphX, glyphY, side, side);
            CheckBox check = control as CheckBox;
            RadioButton radio = control as RadioButton;
            if (radio != null)
            {
                using (SolidBrush brush = new SolidBrush(back)) graphics.FillEllipse(brush, glyph);
                Color ring = enabled ? CheckBorder : CheckBorderDisabled;
                if (enabled && Hovered.Contains(control)) ring = Text;
                using (Pen pen = new Pen(ring, Math.Max(1f, 1.3f * scale)))
                    graphics.DrawEllipse(pen, glyph.X, glyph.Y, Math.Max(0, glyph.Width - 1), Math.Max(0, glyph.Height - 1));
                if (radio.Checked)
                {
                    int dot = Math.Max(2, (int)Math.Round(side * 0.58f));
                    Rectangle dotRect = new Rectangle(
                        glyph.X + (side - dot) / 2,
                        glyph.Y + (side - dot) / 2, dot, dot);
                    using (SolidBrush brush = new SolidBrush(enabled ? CheckBlue : CheckBlueDisabled))
                        graphics.FillEllipse(brush, dotRect);
                }
            }
            else
            {
                bool indeterminate = check != null && check.CheckState == CheckState.Indeterminate;
                bool on = indeterminate || (check != null && check.Checked);
                if (on)
                {
                    using (GraphicsPath path = Logo.Rounded(glyph, Math.Max(1f, side * 0.18f)))
                    using (SolidBrush brush = new SolidBrush(enabled ? CheckBlue : CheckBlueDisabled))
                        graphics.FillPath(brush, path);
                    if (indeterminate)
                    {
                        int barW = Math.Max(2, (int)Math.Round(side * 0.5f));
                        int barH = Math.Max(2, (int)Math.Round(side * 0.16f));
                        // The tick stays white even when disabled: legibility first, the
                        // dimmer blue fill + DisabledText label carry the off state.
                        using (SolidBrush brush = new SolidBrush(Color.White))
                            graphics.FillRectangle(brush, glyph.X + (side - barW) / 2, glyph.Y + (side - barH) / 2, barW, barH);
                    }
                    else
                    {
                        DrawTick(graphics, glyph, Color.White);
                    }
                }
                else
                {
                    using (GraphicsPath path = Logo.Rounded(glyph, Math.Max(1f, side * 0.18f)))
                    using (SolidBrush brush = new SolidBrush(back))
                        graphics.FillPath(brush, path);
                    Color edge = enabled ? CheckBorder : CheckBorderDisabled;
                    if (enabled && Hovered.Contains(control)) edge = Text;
                    using (GraphicsPath path = Logo.Rounded(new RectangleF(glyph.X + 0.5f, glyph.Y + 0.5f, Math.Max(0, glyph.Width - 1), Math.Max(0, glyph.Height - 1)), Math.Max(1f, side * 0.18f)))
                    using (Pen pen = new Pen(edge, Math.Max(1f, 1.3f * scale)))
                        graphics.DrawPath(pen, path);
                }
            }

            Rectangle textRect;
            if (rightToLeft)
                textRect = new Rectangle(bounds.X, bounds.Y, Math.Max(0, glyphX - gap - bounds.X), bounds.Height);
            else
                textRect = new Rectangle(glyphX + side + gap, bounds.Y, Math.Max(0, bounds.Right - (glyphX + side + gap)), bounds.Height);
            string text = control.Text ?? String.Empty;
            if (text.Length > 0 && textRect.Width > 0)
            {
                Color textColor = enabled ? control.ForeColor : DisabledText;
                bool multiline = control.Font != null && bounds.Height > control.Font.Height * 1.4;
                TextFormatFlags flags = AlignmentFlags(control.TextAlign, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                if (multiline) flags |= TextFormatFlags.WordBreak;
                else flags |= TextFormatFlags.EndEllipsis;
                if (rightToLeft) flags |= TextFormatFlags.RightToLeft;
                TextRenderer.DrawText(graphics, text, control.Font, textRect, textColor, flags);
            }
            if (enabled && control.Focused)
            {
                int pad = Math.Max(2, (int)Math.Round(2f * scale));
                Rectangle focus = new Rectangle(glyph.X - pad, glyph.Y - pad, glyph.Width + pad * 2, glyph.Height + pad * 2);
                DrawSolidFocus(graphics, focus);
            }
        }

        private static void PaintLabel(Graphics graphics, Label label)
        {
            if (IsEffectivelyEnabled(label)) return;
            Rectangle bounds = label.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            Color back = EffectiveBackColor(label);
            using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, bounds);
            if (label.Image != null)
            {
                using (System.Drawing.Imaging.ImageAttributes attributes = new System.Drawing.Imaging.ImageAttributes())
                {
                    System.Drawing.Imaging.ColorMatrix matrix = new System.Drawing.Imaging.ColorMatrix();
                    matrix.Matrix33 = 0.55f;
                    attributes.SetColorMatrix(matrix);
                    Rectangle imageBounds = new Rectangle(bounds.X, bounds.Y, label.Image.Width, label.Image.Height);
                    graphics.DrawImage(label.Image, imageBounds, 0, 0, label.Image.Width, label.Image.Height, GraphicsUnit.Pixel, attributes);
                }
            }
            string text = label.Text ?? String.Empty;
            if (text.Length > 0)
            {
                TextFormatFlags flags = AlignmentFlags(label.TextAlign, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                if (label.AutoSize) flags |= TextFormatFlags.EndEllipsis;
                else flags |= TextFormatFlags.WordBreak;
                TextRenderer.DrawText(graphics, text, label.Font, bounds, DisabledText, flags);
            }
        }

        private static void PaintTextBoxBase(Graphics graphics, TextBoxBase control)
        {
            if (IsEffectivelyEnabled(control)) return;
            Rectangle bounds = control.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            Color back = control.BackColor == Color.Transparent ? EffectiveBackColor(control) : control.BackColor;
            using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, bounds);
            string text = control.Text ?? String.Empty;
            TextBox single = control as TextBox;
            if (single != null && (single.PasswordChar != '\0' || single.UseSystemPasswordChar))
            {
                char mask = single.PasswordChar != '\0' ? single.PasswordChar : '●';
                text = new string(mask, text.Length);
            }
            if (control.Multiline)
            {
                try
                {
                    int first = control.GetFirstCharIndexOfCurrentLine();
                    if (first > 0 && first < text.Length) text = text.Substring(first);
                }
                catch (Exception) { }
                TextRenderer.DrawText(graphics, text, control.Font, bounds, DisabledText,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            else
            {
                // The NumericUpDown edit child repaints after its parent, so it must
                // honour the parent's alignment or disabled digits jump to the left.
                TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                NumericUpDown number = control.Parent as NumericUpDown;
                if (number != null)
                {
                    if (number.TextAlign == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
                    else if (number.TextAlign == HorizontalAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
                    bounds.Width = Math.Min(bounds.Width, number.Controls[0].Left - control.Left); // see WidenSpinner
                }
                TextRenderer.DrawText(graphics, text, control.Font, bounds, DisabledText, flags);
            }
        }

        private static void PaintNumericUpDown(Graphics graphics, NumericUpDown control)
        {
            if (IsEffectivelyEnabled(control)) return;
            Rectangle bounds = control.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            Color back = control.BackColor == Color.Transparent ? EffectiveBackColor(control) : control.BackColor;
            using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, bounds);
            int spinnerWidth = 0;
            Rectangle spinner = Rectangle.Empty;
            foreach (Control child in control.Controls)
            {
                if (child.Width > 0 && child.Width < bounds.Width && child.Right >= bounds.Right - 2 && child.Width > spinnerWidth)
                {
                    spinnerWidth = child.Width;
                    spinner = child.Bounds;
                }
            }
            if (spinnerWidth == 0)
            {
                spinnerWidth = Math.Min(bounds.Width, Math.Max(14, (int)Math.Round(17f * DpiScale(control))));
                spinner = new Rectangle(bounds.Right - spinnerWidth, bounds.Y, spinnerWidth, bounds.Height);
            }
            HorizontalAlignment align = control.TextAlign;
            TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            if (align == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
            else if (align == HorizontalAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
            else flags |= TextFormatFlags.Left;
            Rectangle textRect = new Rectangle(bounds.X + 2, bounds.Y, Math.Max(0, bounds.Right - spinnerWidth - 4), bounds.Height);
            TextRenderer.DrawText(graphics, control.Text ?? String.Empty, control.Font, textRect, DisabledText, flags);
            using (SolidBrush brush = new SolidBrush(Raised)) graphics.FillRectangle(brush, spinner);
            using (Pen pen = new Pen(DisabledBorder)) graphics.DrawRectangle(pen, spinner.X, spinner.Y, Math.Max(0, spinner.Width - 1), Math.Max(0, spinner.Height - 1));
            int cx = spinner.X + spinner.Width / 2;
            int half = Math.Max(2, spinner.Width / 5);
            DrawTriangle(graphics, DisabledText, new Point[]
            {
                new Point(cx - half, spinner.Y + spinner.Height / 3),
                new Point(cx + half, spinner.Y + spinner.Height / 3),
                new Point(cx, spinner.Y + spinner.Height / 3 - Math.Max(2, spinner.Height / 8))
            });
            DrawTriangle(graphics, DisabledText, new Point[]
            {
                new Point(cx - half, spinner.Y + spinner.Height * 2 / 3),
                new Point(cx + half, spinner.Y + spinner.Height * 2 / 3),
                new Point(cx, spinner.Y + spinner.Height * 2 / 3 + Math.Max(2, spinner.Height / 8))
            });
        }

        private static void PaintUpDownButtons(Graphics graphics, Control control)
        {
            Rectangle bounds = control.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 2) return;
            bool enabled = IsEffectivelyEnabled(control);
            Color fill = enabled ? Raised : DisabledSurface;
            using (SolidBrush brush = new SolidBrush(fill)) graphics.FillRectangle(brush, bounds);
            using (Pen pen = new Pen(enabled ? LineStrong : DisabledBorder))
            {
                graphics.DrawRectangle(pen, bounds.X, bounds.Y, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1));
                int midY = bounds.Y + bounds.Height / 2;
                graphics.DrawLine(pen, bounds.X, midY, bounds.Right - 1, midY);
            }
            int cx = bounds.X + bounds.Width / 2;
            int halfW = Math.Max(2, bounds.Width / 5);
            int halfH = Math.Max(1, bounds.Height / 8);
            int topCentre = bounds.Y + bounds.Height / 4;
            int bottomCentre = bounds.Y + bounds.Height * 3 / 4;
            Color arrow = enabled ? Muted : DisabledText;
            using (SolidBrush brush = new SolidBrush(arrow))
            using (GraphicsPath path = new GraphicsPath())
            {
                path.Reset();
                path.AddPolygon(new Point[]
                {
                    new Point(cx - halfW, topCentre + halfH),
                    new Point(cx + halfW, topCentre + halfH),
                    new Point(cx, topCentre - halfH)
                });
                path.CloseFigure();
                graphics.FillPath(brush, path);
                path.Reset();
                path.AddPolygon(new Point[]
                {
                    new Point(cx - halfW, bottomCentre - halfH),
                    new Point(cx + halfW, bottomCentre - halfH),
                    new Point(cx, bottomCentre + halfH)
                });
                path.CloseFigure();
                graphics.FillPath(brush, path);
            }
        }

        private static void DrawTriangle(Graphics graphics, Color color, Point[] points)
        {
            using (SolidBrush brush = new SolidBrush(color))
            using (System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddPolygon(points);
                path.CloseFigure();
                graphics.FillPath(brush, path);
            }
        }

        private static void PaintComboDisabled(Graphics graphics, ComboBox combo)
        {
            if (IsEffectivelyEnabled(combo) || combo.DropDownStyle == ComboBoxStyle.DropDownList) return;
            Rectangle bounds = combo.ClientRectangle;
            if (bounds.Width <= 1 || bounds.Height <= 1) return;
            int arrowWidth = Math.Min(bounds.Width, Math.Max(16, (int)Math.Round(17f * DpiScale(combo))));
            Rectangle textRect = new Rectangle(bounds.X, bounds.Y, Math.Max(0, bounds.Width - arrowWidth), bounds.Height);
            Color back = combo.BackColor == Color.Transparent ? EffectiveBackColor(combo) : combo.BackColor;
            using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, textRect);
            Rectangle inner = new Rectangle(textRect.X + 2, textRect.Y, Math.Max(0, textRect.Width - 4), textRect.Height);
            TextRenderer.DrawText(graphics, combo.Text ?? String.Empty, combo.Font, inner, DisabledText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        // Repaints disabled TextBoxBase text in DisabledText after the native paint, on
        // WM_PAINT and on WM_PRINTCLIENT (which TextBoxBase does not turn into a Paint
        // event) so PrintWindow captures match the screen. This painter also owns the
        // themed border and the EDIT scrollbar for the same handle: a second
        // NativeWindow on one HWND would steal the proc and lose one repaint.
        private sealed class DisabledTextPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmNcPaint = 0x0085;
            private const int WmPrint = 0x0317;
            private const int WmPrintClient = 0x0318;
            private readonly TextBoxBase control;

            internal DisabledTextPainter(TextBoxBase control) { this.control = control; }

            internal void Attach()
            {
                if (control == null || control.IsDisposed || !control.IsHandleCreated) return;
                try
                {
                    if (Handle == control.Handle) return;
                    // The handle can be recreated (the NumericUpDown edit child does);
                    // release the stale assignment first or AssignHandle throws.
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(control.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (control == null || control.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint || m.Msg == WmNcPaint)
                    {
                        if (m.Msg == WmPaint)
                        {
                            using (Graphics graphics = Graphics.FromHwnd(control.Handle)) PaintTextBoxBase(graphics, control);
                        }
                        IntPtr dc = GetWindowDC(control.Handle);
                        if (dc != IntPtr.Zero)
                        {
                            try { using (Graphics graphics = Graphics.FromHdc(dc)) DrawChrome(graphics, false); }
                            finally { ReleaseDC(IntPtr.Zero, dc); }
                        }
                    }
                    else if (m.Msg == WmPrint)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) DrawChrome(graphics, false);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam))
                        {
                            PaintTextBoxBase(graphics, control);
                            DrawChrome(graphics, true);
                        }
                    }
                }
                catch (Exception) { }
            }

            private void DrawChrome(Graphics graphics, bool clientCoords)
            {
                // The NumericUpDown edit child sits inside the parent's border (painted
                // by BorderPainter on the parent), so only its scrollbar attempt runs.
                if (!(control.Parent is NumericUpDown))
                    DrawThemedBorder(graphics, control, BorderRect(control, clientCoords));
                ScrollbarPainter.PaintBars(control, graphics, clientCoords);
            }
        }

        // Whole-window themed border for a control with no other NativeWindow painter
        // (the NumericUpDown parent). Paints in window coordinates on WM_PAINT/
        // WM_NCPAINT/WM_PRINT and attempts the same rect in client coordinates on
        // WM_PRINTCLIENT (clipped there; the WM_PRINT pass paints the frame).
        private sealed class BorderPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmNcPaint = 0x0085;
            private const int WmPrint = 0x0317;
            private const int WmPrintClient = 0x0318;
            private readonly Control control;

            internal BorderPainter(Control control) { this.control = control; }

            internal void Attach()
            {
                if (control == null || control.IsDisposed || !control.IsHandleCreated) return;
                try
                {
                    if (Handle == control.Handle) return;
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(control.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (control == null || control.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint || m.Msg == WmNcPaint)
                    {
                        IntPtr dc = GetWindowDC(control.Handle);
                        if (dc != IntPtr.Zero)
                        {
                            try { using (Graphics graphics = Graphics.FromHdc(dc)) DrawThemedBorder(graphics, control, BorderRect(control, false)); }
                            finally { ReleaseDC(IntPtr.Zero, dc); }
                        }
                    }
                    else if (m.Msg == WmPrint)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) DrawThemedBorder(graphics, control, BorderRect(control, false));
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) DrawThemedBorder(graphics, control, BorderRect(control, true));
                    }
                }
                catch (Exception) { }
            }
        }

        // The spinner child does not reliably raise Paint under WM_PRINTCLIENT, so it
        // gets the same NativeWindow repaint as the text painters (native glyphs would
        // otherwise survive in captures and at any DPI the Paint event is skipped).
        private sealed class UpDownButtonsPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmPrint = 0x0317;
            private const int WmPrintClient = 0x0318;
            private readonly Control control;

            internal UpDownButtonsPainter(Control control) { this.control = control; }

            internal void Attach()
            {
                if (control == null || control.IsDisposed || !control.IsHandleCreated) return;
                try
                {
                    if (Handle == control.Handle) return;
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(control.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (control == null || control.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint)
                    {
                        using (Graphics graphics = Graphics.FromHwnd(control.Handle)) PaintUpDownButtons(graphics, control);
                    }
                    else if (m.Msg == WmPrint || m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) PaintUpDownButtons(graphics, control);
                    }
                }
                catch (Exception) { }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COMBOBOXINFO
        {
            public int cbSize;
            public RECT rcItem;
            public RECT rcButton;
            public int stateEdit;
            public int stateButton;
            public IntPtr hwndCombo;
            public IntPtr hwndItem;
            public IntPtr hwndList;
        }

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool GetComboBoxInfo(IntPtr window, ref COMBOBOXINFO info);

        // Owner-draws the combo dropdown button and the whole control border, which
        // the edit-item DrawItem painting cannot reach (native white face/frame).
        // Button colours follow the enabled state so a disabled combo dims wholly.
        private sealed class ComboPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmNcPaint = 0x0085;
            private const int WmPrint = 0x0317;
            private const int WmPrintClient = 0x0318;
            private readonly ComboBox combo;

            internal ComboPainter(ComboBox combo) { this.combo = combo; }

            internal void Attach()
            {
                if (combo == null || combo.IsDisposed || !combo.IsHandleCreated) return;
                try
                {
                    if (Handle == combo.Handle) return;
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(combo.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (combo == null || combo.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint || m.Msg == WmNcPaint)
                    {
                        IntPtr dc = GetWindowDC(combo.Handle);
                        if (dc != IntPtr.Zero)
                        {
                            try { using (Graphics graphics = Graphics.FromHdc(dc)) Overpaint(graphics, false); }
                            finally { ReleaseDC(IntPtr.Zero, dc); }
                        }
                    }
                    else if (m.Msg == WmPrint)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics, false);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics, true);
                    }
                }
                catch (Exception) { }
            }

            private void Overpaint(Graphics graphics, bool clientCoords)
            {
                bool enabled = IsEffectivelyEnabled(combo);
                Rectangle button = ButtonRect();
                if (button.Width <= 0 || button.Height <= 0) return;
                if (!clientCoords)
                {
                    Point offset = ClientOffset(combo);
                    button.X += offset.X;
                    button.Y += offset.Y;
                }
                Color face = enabled ? Raised : DisabledSurface;
                Color edge = enabled ? LineStrong : DisabledBorder;
                // The native button is wider than rcButton says: by a 2px light edge, and by the
                // whole display scaling (rcButton stays at its 100% width). Cover all of it.
                int width = Math.Max(button.Width + 2, (int)Math.Ceiling(19 * WindowDpi(combo.Handle) / 96.0));
                button.X = button.Right - width;
                button.Width = width;
                using (SolidBrush brush = new SolidBrush(face)) graphics.FillRectangle(brush, button);
                using (Pen pen = new Pen(edge)) graphics.DrawRectangle(pen, button.X, button.Y, Math.Max(0, button.Width - 1), Math.Max(0, button.Height - 1));
                int cx = button.X + button.Width / 2;
                int cy = button.Y + button.Height / 2;
                int halfW = Math.Max(2, button.Width / 5);
                int halfH = Math.Max(1, button.Height / 7);
                DrawTriangle(graphics, enabled ? Muted : DisabledText, new Point[]
                {
                    new Point(cx - halfW, cy - halfH),
                    new Point(cx + halfW, cy - halfH),
                    new Point(cx, cy + halfH)
                });
                // Native combo frame rows: 2 (standard) or 3 (FlatStyle, as the wizard
                // uses) — paint that many concentric themed strokes so no native row
                // survives inside the border.
                Rectangle frame = BorderRect(combo, clientCoords);
                int bands = combo.FlatStyle == FlatStyle.Flat ? 3 : 2;
                using (Pen pen = new Pen(edge))
                {
                    for (int i = 0; i < bands; i++)
                        graphics.DrawRectangle(pen, frame.X + i, frame.Y + i,
                            Math.Max(0, frame.Width - 1 - i * 2), Math.Max(0, frame.Height - 1 - i * 2));
                }
            }

            private Rectangle ButtonRect()
            {
                Rectangle client = combo.ClientRectangle;
                try
                {
                    COMBOBOXINFO info = new COMBOBOXINFO();
                    info.cbSize = Marshal.SizeOf(typeof(COMBOBOXINFO));
                    if (GetComboBoxInfo(combo.Handle, ref info)
                        && info.rcButton.Right > info.rcButton.Left && info.rcButton.Bottom > info.rcButton.Top)
                        return new Rectangle(info.rcButton.Left, info.rcButton.Top,
                            info.rcButton.Right - info.rcButton.Left, info.rcButton.Bottom - info.rcButton.Top);
                }
                catch (Exception) { }
                int width = Math.Min(client.Width, Math.Max(16, (int)Math.Round(17f * DpiScale(combo))));
                return new Rectangle(client.Right - width, client.Y, width, client.Height);
            }
        }

        // Repaints a stock TrackBar in theme colours (raised channel, Card thumb), dimmed
        // while disabled; the native control keeps hit-testing and value behaviour.
        private sealed class TrackPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmPrintClient = 0x0318;
            private readonly TrackBar track;

            internal TrackPainter(TrackBar track) { this.track = track; }

            internal void Attach()
            {
                if (track == null || track.IsDisposed || !track.IsHandleCreated) return;
                try
                {
                    if (Handle == track.Handle) return;
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(track.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (track == null || track.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint)
                    {
                        using (Graphics graphics = Graphics.FromHwnd(track.Handle)) Overpaint(graphics);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics);
                    }
                }
                catch (Exception) { }
            }

            private void Overpaint(Graphics graphics)
            {
                Rectangle bounds = track.ClientRectangle;
                if (bounds.Width <= 1 || bounds.Height <= 1) return;
                bool enabled = IsEffectivelyEnabled(track);
                Color back = track.BackColor == Color.Transparent ? EffectiveBackColor(track) : track.BackColor;
                using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, bounds);
                float scale = 1f; // the native slider underneath, which takes the mouse, stays at its 100% size
                int range = track.Maximum - track.Minimum;
                double fraction = range <= 0 ? 0 : (double)(track.Value - track.Minimum) / range;
                if (fraction < 0) fraction = 0;
                if (fraction > 1) fraction = 1;
                Color channelFill = enabled ? Raised : Card;
                Color channelBorder = enabled ? Line : DisabledBorder;
                Color thumbFill = enabled ? Card : DisabledSurface;
                Color thumbBorder = enabled ? LineStrong : DisabledBorder;
                if (track.Orientation == Orientation.Horizontal)
                {
                    int thumbW = Math.Max(8, Math.Min(bounds.Width, (int)Math.Round(11f * scale)));
                    int thumbH = Math.Max(10, Math.Min(bounds.Height, (int)Math.Round(21f * scale)));
                    int tickReserve = track.TickStyle == TickStyle.None ? 0 : Math.Max(6, (int)Math.Round(11f * scale));
                    int channelH = Math.Max(3, (int)Math.Round(4f * scale));
                    int centreY = Math.Max(channelH, (bounds.Height - tickReserve) / 2);
                    Rectangle channel = new Rectangle(thumbW / 2, centreY - channelH / 2, Math.Max(1, bounds.Width - thumbW), channelH);
                    using (SolidBrush brush = new SolidBrush(channelFill)) graphics.FillRectangle(brush, channel);
                    using (Pen pen = new Pen(channelBorder)) graphics.DrawRectangle(pen, channel.X, channel.Y, Math.Max(0, channel.Width - 1), Math.Max(0, channel.Height - 1));
                    if (track.TickStyle != TickStyle.None && track.TickFrequency > 0)
                    {
                        int tickH = Math.Max(3, (int)Math.Round(6f * scale));
                        using (Pen pen = new Pen(enabled ? Muted : DisabledText))
                        {
                            int drawn = 0;
                            for (long value = track.Minimum; value <= track.Maximum && drawn < 10000; value += track.TickFrequency)
                            {
                                double tickFraction = range <= 0 ? 0 : (double)(value - track.Minimum) / range;
                                int x = channel.X + (int)Math.Round(tickFraction * (channel.Width - 1));
                                graphics.DrawLine(pen, x, channel.Bottom + 1, x, channel.Bottom + tickH);
                                drawn++;
                            }
                        }
                    }
                    int thumbX = channel.X + (int)Math.Round(fraction * (channel.Width - 1)) - thumbW / 2;
                    Rectangle thumb = new Rectangle(thumbX, centreY - thumbH / 2, thumbW, thumbH);
                    using (SolidBrush brush = new SolidBrush(thumbFill)) graphics.FillRectangle(brush, thumb);
                    using (Pen pen = new Pen(thumbBorder)) graphics.DrawRectangle(pen, thumb.X, thumb.Y, Math.Max(0, thumb.Width - 1), Math.Max(0, thumb.Height - 1));
                    using (Pen pen = new Pen(enabled ? Muted : DisabledText))
                        graphics.DrawLine(pen, thumb.X + thumb.Width / 2, thumb.Y + 3, thumb.X + thumb.Width / 2, thumb.Bottom - 3);
                }
                else
                {
                    int thumbH = Math.Max(8, Math.Min(bounds.Height, (int)Math.Round(11f * scale)));
                    int thumbW = Math.Max(10, Math.Min(bounds.Width, (int)Math.Round(21f * scale)));
                    int tickReserve = track.TickStyle == TickStyle.None ? 0 : Math.Max(6, (int)Math.Round(11f * scale));
                    int channelW = Math.Max(3, (int)Math.Round(4f * scale));
                    int centreX = Math.Max(channelW, (bounds.Width - tickReserve) / 2);
                    Rectangle channel = new Rectangle(centreX - channelW / 2, thumbH / 2, channelW, Math.Max(1, bounds.Height - thumbH - tickReserve));
                    using (SolidBrush brush = new SolidBrush(channelFill)) graphics.FillRectangle(brush, channel);
                    using (Pen pen = new Pen(channelBorder)) graphics.DrawRectangle(pen, channel.X, channel.Y, Math.Max(0, channel.Width - 1), Math.Max(0, channel.Height - 1));
                    int thumbY = channel.Y + (int)Math.Round((1.0 - fraction) * (channel.Height - 1)) - thumbH / 2;
                    Rectangle thumb = new Rectangle(centreX - thumbW / 2, thumbY, thumbW, thumbH);
                    using (SolidBrush brush = new SolidBrush(thumbFill)) graphics.FillRectangle(brush, thumb);
                    using (Pen pen = new Pen(thumbBorder)) graphics.DrawRectangle(pen, thumb.X, thumb.Y, Math.Max(0, thumb.Width - 1), Math.Max(0, thumb.Height - 1));
                    using (Pen pen = new Pen(enabled ? Muted : DisabledText))
                        graphics.DrawLine(pen, thumb.X + 3, thumb.Y + thumb.Height / 2, thumb.Right - 3, thumb.Y + thumb.Height / 2);
                }
            }
        }

        private static void WireListView(ListView listView)
        {
            if (!ListViewWired.Add(listView)) return;
            // The header area past the last column keeps the light themed fill.
            ListHeaderPainter painter = new ListHeaderPainter(listView);
            ListPainters.Add(painter);
            listView.HandleCreated += delegate { painter.Attach(); };
            listView.Disposed += delegate { painter.Detach(); ListPainters.Remove(painter); };
            if (listView.IsHandleCreated) painter.Attach();
            listView.DrawColumnHeader += delegate(object sender, DrawListViewColumnHeaderEventArgs e)
            {
                using (SolidBrush brush = new SolidBrush(Raised)) e.Graphics.FillRectangle(brush, e.Bounds);
                // Bottom edge plus a vertical separator so adjacent headers (a
                // right-aligned value next to the next column) never run together.
                using (Pen pen = new Pen(Line))
                {
                    e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                    e.Graphics.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top, e.Bounds.Right - 1, e.Bounds.Bottom - 1);
                }
                Rectangle bounds = e.Bounds;
                bounds.X += 4;
                bounds.Width -= 4;
                TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                if (e.Header != null && e.Header.TextAlign == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
                else if (e.Header != null && e.Header.TextAlign == HorizontalAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
                TextRenderer.DrawText(e.Graphics, e.Header != null ? e.Header.Text : String.Empty, listView.Font, bounds, Text, flags);
            };
            listView.DrawItem += delegate(object sender, DrawListViewItemEventArgs e)
            {
                ListView view = (ListView)sender;
                Color back = e.Item.Selected && view.FullRowSelect ? Selection : Card;
                using (SolidBrush brush = new SolidBrush(back)) e.Graphics.FillRectangle(brush, e.Bounds);
            };
            listView.DrawSubItem += delegate(object sender, DrawListViewSubItemEventArgs e)
            {
                ListView view = (ListView)sender;
                bool selected = e.Item.Selected && (view.FullRowSelect || e.ColumnIndex == 0);
                using (SolidBrush brush = new SolidBrush(selected ? Selection : Card))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                Rectangle bounds = e.Bounds;
                bounds.X += 4;
                bounds.Width -= 4;
                TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                HorizontalAlignment align = e.ColumnIndex < view.Columns.Count ? view.Columns[e.ColumnIndex].TextAlign : HorizontalAlignment.Left;
                if (align == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
                else if (align == HorizontalAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
                else flags |= TextFormatFlags.Left;
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, view.Font, bounds, view.Enabled ? Text : DisabledText, flags);
                if (e.ColumnIndex == 0 && e.Item.Selected && view.Focused)
                    DrawSolidFocus(e.Graphics,
                        new Rectangle(e.Bounds.X + 1, e.Bounds.Y + 1, Math.Max(0, e.Bounds.Width - 2), Math.Max(0, e.Bounds.Height - 2)));
            };
        }

        // Checkbox cells keep a light themed glyph on dark grids; paint them ourselves.
        private static void WireGridChecks(DataGridView grid)
        {
            if (!GridWired.Add(grid)) return;
            grid.CellPainting += delegate(object sender, DataGridViewCellPaintingEventArgs e)
            {
                DataGridView view = (DataGridView)sender;
                if (e.RowIndex < 0 && e.ColumnIndex >= 0 && e.ColumnIndex < view.Columns.Count)
                {
                    // Column headers: the native header border is a system grey that
                    // matches nothing in the theme. Fill Raised, separate with Line.
                    e.Handled = true;
                    using (SolidBrush brush = new SolidBrush(Raised)) e.Graphics.FillRectangle(brush, e.CellBounds);
                    using (Pen pen = new Pen(Line))
                    {
                        e.Graphics.DrawLine(pen, e.CellBounds.Left, e.CellBounds.Bottom - 1, e.CellBounds.Right, e.CellBounds.Bottom - 1);
                        e.Graphics.DrawLine(pen, e.CellBounds.Right - 1, e.CellBounds.Top, e.CellBounds.Right - 1, e.CellBounds.Bottom - 1);
                    }
                    Rectangle bounds = e.CellBounds;
                    bounds.X += 4;
                    bounds.Width -= 4;
                    TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                    DataGridViewContentAlignment align = view.Columns[e.ColumnIndex].DefaultCellStyle.Alignment;
                    if (align == DataGridViewContentAlignment.TopRight || align == DataGridViewContentAlignment.MiddleRight || align == DataGridViewContentAlignment.BottomRight)
                        flags |= TextFormatFlags.Right;
                    else if (align == DataGridViewContentAlignment.TopCenter || align == DataGridViewContentAlignment.MiddleCenter || align == DataGridViewContentAlignment.BottomCenter)
                        flags |= TextFormatFlags.HorizontalCenter;
                    string headerText = e.FormattedValue != null ? Convert.ToString(e.FormattedValue) : String.Empty;
                    TextRenderer.DrawText(e.Graphics, headerText, view.Font, bounds, Text, flags);
                    return;
                }
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || e.ColumnIndex >= view.Columns.Count) return;
                if (!(view.Columns[e.ColumnIndex] is DataGridViewCheckBoxColumn)) return;
                bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
                Color back = selected ? Selection : (e.RowIndex % 2 == 0 ? Card : Sidebar);
                e.Handled = true;
                using (SolidBrush brush = new SolidBrush(back)) e.Graphics.FillRectangle(brush, e.CellBounds);
                bool on = e.Value is bool && (bool)e.Value;
                bool disabled = !view.Enabled;
                if (!disabled)
                {
                    try { disabled = view[e.ColumnIndex, e.RowIndex].ReadOnly; }
                    catch (Exception) { }
                }
                int side = Math.Max(8, Math.Min(e.CellBounds.Width, e.CellBounds.Height) * 55 / 100);
                Rectangle box = new Rectangle(e.CellBounds.Left + (e.CellBounds.Width - side) / 2,
                    e.CellBounds.Top + (e.CellBounds.Height - side) / 2, side, side);
                if (on)
                {
                    using (GraphicsPath path = Logo.Rounded(box, Math.Max(1f, side * 0.18f)))
                    using (SolidBrush brush = new SolidBrush(disabled ? CheckBlueDisabled : CheckBlue))
                        e.Graphics.FillPath(brush, path);
                    DrawTick(e.Graphics, box, Color.White);
                }
                else
                {
                    // Same rounded shape as the checked state (standalone checkboxes
                    // already agree); fill with the cell colour, stroke the outline.
                    using (GraphicsPath path = Logo.Rounded(box, Math.Max(1f, side * 0.18f)))
                    using (SolidBrush brush = new SolidBrush(back))
                        e.Graphics.FillPath(brush, path);
                    using (GraphicsPath path = Logo.Rounded(new RectangleF(box.X + 0.5f, box.Y + 0.5f, Math.Max(0, box.Width - 1), Math.Max(0, box.Height - 1)), Math.Max(1f, side * 0.18f)))
                    using (Pen pen = new Pen(disabled ? CheckBorderDisabled : CheckBorder, 1.2f))
                        e.Graphics.DrawPath(pen, path);
                }
                if (view.Focused && view.CurrentCell != null
                    && view.CurrentCell.ColumnIndex == e.ColumnIndex && view.CurrentCell.RowIndex == e.RowIndex)
                    DrawSolidFocus(e.Graphics, e.CellBounds);
            };
        }

        private static void WireCombo(ComboBox combo)
        {
            if (!ComboWired.Add(combo)) return;
            combo.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                ComboBox box = (ComboBox)sender;
                bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
                bool selected = !edit && (e.State & DrawItemState.Selected) != 0;
                // A disabled combo face dims with the control (button/border via ComboPainter).
                Color face = edit ? (box.Enabled ? Card : DisabledSurface) : (selected ? Selection : Card);
                using (SolidBrush brush = new SolidBrush(face))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                string text = String.Empty;
                if (e.Index >= 0 && e.Index < box.Items.Count) text = Convert.ToString(box.Items[e.Index]);
                else if (box.SelectedItem != null) text = Convert.ToString(box.SelectedItem);
                Rectangle bounds = e.Bounds;
                bounds.X += 4;
                bounds.Width -= 4;
                TextRenderer.DrawText(e.Graphics, text, box.Font, bounds, box.Enabled ? Text : DisabledText,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                if (edit && box.Focused)
                    DrawSolidFocus(e.Graphics, new Rectangle(e.Bounds.X + 1, e.Bounds.Y + 1, Math.Max(0, e.Bounds.Width - 2), Math.Max(0, e.Bounds.Height - 2)));
            };
        }

        private static void WireList(ListBox listBox)
        {
            if (!ListWired.Add(listBox)) return;
            listBox.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                ListBox box = (ListBox)sender;
                if (e.Index < 0 || e.Index >= box.Items.Count) return;
                bool selected = (e.State & DrawItemState.Selected) != 0;
                using (SolidBrush brush = new SolidBrush(selected ? Selection : Card))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                Rectangle bounds = e.Bounds;
                bounds.X += 4;
                bounds.Width -= 4;
                TextRenderer.DrawText(e.Graphics, Convert.ToString(box.Items[e.Index]), box.Font, bounds,
                    box.Enabled ? Text : DisabledText,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                if ((e.State & DrawItemState.Focus) != 0 && box.Focused)
                    DrawSolidFocus(e.Graphics,
                        new Rectangle(e.Bounds.X + 1, e.Bounds.Y + 1, Math.Max(0, e.Bounds.Width - 2), Math.Max(0, e.Bounds.Height - 2)));
            };
        }

        private static void WireTabs(TabControl tabs)
        {
            if (!TabsWired.Add(tabs)) return;
            // The themed strip beside the tabs (and the page border) stay light on
            // current Windows even with DarkMode_Explorer; overpaint them after paint.
            TabStripPainter painter = new TabStripPainter(tabs);
            TabPainters.Add(painter);
            tabs.HandleCreated += delegate { painter.Attach(); };
            tabs.Disposed += delegate { painter.Detach(); TabPainters.Remove(painter); };
            if (tabs.IsHandleCreated) painter.Attach();
            tabs.DrawItem += delegate(object sender, DrawItemEventArgs e)
            {
                TabControl control = (TabControl)sender;
                if (e.Index < 0 || e.Index >= control.TabPages.Count) return;
                bool selected = e.Index == control.SelectedIndex;
                // Selection fill separates the current tab from the Sidebar-coloured
                // unselected tabs (unselected text stays Muted, which the retokened
                // palette keeps brighter than DisabledText).
                using (SolidBrush brush = new SolidBrush(selected ? Selection : Sidebar))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                Rectangle border = new Rectangle(e.Bounds.X, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 1), Math.Max(0, e.Bounds.Height - 1));
                using (Pen pen = new Pen(Line))
                    e.Graphics.DrawRectangle(pen, border);
                TextRenderer.DrawText(e.Graphics, control.TabPages[e.Index].Text, control.Font, e.Bounds,
                    selected ? Text : Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                if (selected && control.Focused)
                    DrawSolidFocus(e.Graphics,
                        new Rectangle(e.Bounds.X + 2, e.Bounds.Y + 2, Math.Max(0, e.Bounds.Width - 4), Math.Max(0, e.Bounds.Height - 4)));
            };
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, out RECT rect);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        // NativeWindow subclass that repaints the light tab strip and page border
        // after the TabControl's own (themed) paint. Paint-only: no input handling.
        private sealed class TabStripPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmPrintClient = 0x0318;
            private const uint TcmGetItemRect = 0x130A;
            private readonly TabControl tabs;

            internal TabStripPainter(TabControl tabs) { this.tabs = tabs; }

            internal void Attach()
            {
                if (tabs.IsDisposed || !tabs.IsHandleCreated) return;
                try
                {
                    if (Handle != tabs.Handle) AssignHandle(tabs.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (tabs.IsDisposed || tabs.TabCount == 0) return;
                try
                {
                    if (m.Msg == WmPaint)
                    {
                        using (Graphics graphics = Graphics.FromHwnd(tabs.Handle)) Overpaint(graphics);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics);
                    }
                }
                catch (Exception) { }
            }

            private void Overpaint(Graphics graphics)
            {
                int rowBottom = 0;
                int lastRight = 0;
                List<Rectangle> items = new List<Rectangle>();
                for (int i = 0; i < tabs.TabCount; i++)
                {
                    RECT item;
                    SendMessage(tabs.Handle, TcmGetItemRect, new IntPtr(i), out item);
                    if (item.Bottom > rowBottom) rowBottom = item.Bottom;
                    lastRight = item.Right;
                    items.Add(new Rectangle(item.Left, item.Top, item.Right - item.Left, item.Bottom - item.Top));
                }
                {
                    using (SolidBrush brush = new SolidBrush(Window))
                    {
                        if (lastRight < tabs.ClientSize.Width && rowBottom > 0)
                            graphics.FillRectangle(brush, lastRight, 0, tabs.ClientSize.Width - lastRight, rowBottom);
                        Rectangle display = tabs.DisplayRectangle;
                        // The themed frame ring around the page stays light; repaint it.
                        if (display.X > 0)
                            graphics.FillRectangle(brush, 0, rowBottom, display.X, tabs.ClientSize.Height - rowBottom);
                        if (display.Right < tabs.ClientSize.Width)
                            graphics.FillRectangle(brush, display.Right, rowBottom, tabs.ClientSize.Width - display.Right, tabs.ClientSize.Height - rowBottom);
                        if (display.Bottom < tabs.ClientSize.Height)
                            graphics.FillRectangle(brush, 0, display.Bottom, tabs.ClientSize.Width, tabs.ClientSize.Height - display.Bottom);
                    }
                    // Erase the native rows that sit outside the item rects: two rows
                    // above the items and two columns left of them, the highlight/shadow
                    // rows and columns just inside their edges, and the white row above
                    // the page frame.
                    if (items.Count > 0)
                    {
                        int top = items[0].Y;
                        foreach (Rectangle item in items) if (item.Y < top) top = item.Y;
                        using (SolidBrush brush = new SolidBrush(Window))
                        {
                            graphics.FillRectangle(brush, items[0].X, top - 2, Math.Max(0, lastRight - items[0].X), 2);
                            graphics.FillRectangle(brush, items[0].X - 2, top - 2, 2, rowBottom - top + 2);
                        }
                        for (int i = 0; i < items.Count; i++)
                        {
                            Rectangle item = items[i];
                            Color fill = i == tabs.SelectedIndex ? Selection : Sidebar;
                            using (SolidBrush brush = new SolidBrush(fill))
                            {
                                if (item.Width > 2)
                                {
                                    graphics.FillRectangle(brush, item.X + 1, item.Y + 1, item.Width - 2, 1);
                                    graphics.FillRectangle(brush, item.X + 1, item.Y + item.Height - 3, item.Width - 2, 2);
                                    graphics.FillRectangle(brush, item.X + 1, item.Y + 1, 1, item.Height - 2);
                                    graphics.FillRectangle(brush, item.Right - 2, item.Y + 1, 1, item.Height - 2);
                                }
                            }
                        }
                    }
                    // Stroke every tab item and the page frame in LineStrong: the native
                    // themed edges (#F0F0F0) sit outside the owner-drawn item rects the
                    // fills above repaint, so this pass is what removes them.
                    using (Pen pen = new Pen(LineStrong))
                    {
                        foreach (Rectangle item in items)
                            graphics.DrawRectangle(pen, item.X, item.Y, Math.Max(0, item.Width - 1), Math.Max(0, item.Height - 1));
                        Rectangle page = tabs.DisplayRectangle;
                        graphics.DrawRectangle(pen, page.X - 1, page.Y - 1, page.Width + 1, page.Height + 1);
                        graphics.DrawRectangle(pen, page.X - 1, page.Y - 2, page.Width + 1, page.Height + 2);
                    }
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out RECT rect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetScrollBarInfo(IntPtr window, int objectId, ref SCROLLBARINFO info);

        [DllImport("user32.dll")]
        private static extern bool MapWindowPoints(IntPtr from, IntPtr to, ref RECT rect, uint count);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDC(IntPtr window);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [StructLayout(LayoutKind.Sequential)]
        private struct SCROLLBARINFO
        {
            public int cbSize;
            public RECT rcTrack;
            public int dxyLineButton;
            public int xyThumbTop;
            public int xyThumbBottom;
            public int reserved;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public int[] rgState;
        }

        // Repaints a control's scrollbars (track, arrow buttons, thumb) in theme
        // colours. The native scrollbar keeps hit-testing and scrolling behaviour.
        private sealed class ScrollbarPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmNcPaint = 0x0085;
            private const int WmPrint = 0x0317;
            private const int WmPrintClient = 0x0318;
            private const int ObjIdHScroll = -5;
            private const int ObjIdVScroll = -6;
            private const int StateUnavailable = 1;
            private readonly Control control;
            private readonly bool themedBorder;

            internal ScrollbarPainter(Control control, bool themedBorder)
            {
                this.control = control;
                this.themedBorder = themedBorder;
            }

            internal void Attach()
            {
                if (control.IsDisposed || !control.IsHandleCreated) return;
                try
                {
                    if (Handle != control.Handle) AssignHandle(control.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (control.IsDisposed) return;
                try
                {
                    // The EDIT scrollbar lives in the non-client area, where a
                    // client DC is clipped away; paint it through a window DC.
                    // WM_PRINTCLIENT draws in client coordinates, WM_PRINT in
                    // whole-window coordinates.
                    if (m.Msg == WmPaint || m.Msg == WmNcPaint)
                    {
                        IntPtr dc = GetWindowDC(control.Handle);
                        if (dc != IntPtr.Zero)
                        {
                            try { using (Graphics graphics = Graphics.FromHdc(dc)) Overpaint(graphics, false); }
                            finally { ReleaseDC(IntPtr.Zero, dc); }
                        }
                    }
                    else if (m.Msg == WmPrint)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics, false);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics, true);
                    }
                }
                catch (Exception) { }
            }

            private void Overpaint(Graphics graphics, bool clientCoords)
            {
                if (themedBorder) DrawThemedBorder(graphics, control, BorderRect(control, clientCoords));
                PaintBars(control, graphics, clientCoords);
            }

            // Shared with DisabledTextPainter, which owns TextBoxBase handles (one
            // NativeWindow per HWND) and repaints their EDIT scrollbars itself.
            internal static void PaintBars(Control owner, Graphics graphics, bool clientCoords)
            {
                PaintBar(owner, graphics, ObjIdVScroll, clientCoords);
                PaintBar(owner, graphics, ObjIdHScroll, clientCoords);
            }

            private static void PaintBar(Control control, Graphics graphics, int objectId, bool clientCoords)
            {
                SCROLLBARINFO info = new SCROLLBARINFO();
                info.cbSize = Marshal.SizeOf(typeof(SCROLLBARINFO));
                info.rgState = new int[6];
                if (!GetScrollBarInfo(control.Handle, objectId, ref info)) return;
                RECT track = info.rcTrack;
                if (track.Right <= track.Left || track.Bottom <= track.Top) return;

                // rcTrack/thumb coordinates arrive in screen space on current Windows;
                // normalise to window coordinates (the Graphics.FromHwnd origin).
                RECT windowRect;
                if (!GetWindowRect(control.Handle, out windowRect)) return;
                int centreX = (track.Left + track.Right) / 2, centreY = (track.Top + track.Bottom) / 2;
                bool screenSpace = centreX >= windowRect.Left && centreX <= windowRect.Right
                    && centreY >= windowRect.Top && centreY <= windowRect.Bottom;
                Point clientOrigin = control.PointToScreen(Point.Empty);
                int offsetX = clientOrigin.X - windowRect.Left;
                int offsetY = clientOrigin.Y - windowRect.Top;
                if (screenSpace)
                {
                    MapWindowPoints(IntPtr.Zero, control.Handle, ref track, 2);
                    track.Left += offsetX; track.Right += offsetX;
                    track.Top += offsetY; track.Bottom += offsetY;
                }
                if (clientCoords) { track.Left -= offsetX; track.Right -= offsetX; track.Top -= offsetY; track.Bottom -= offsetY; }
                Rectangle bounds = new Rectangle(track.Left, track.Top, track.Right - track.Left, track.Bottom - track.Top);
                if ((info.rgState[0] & StateUnavailable) != 0) // everything fits: Windows keeps the bar, but it scrolls nothing
                {
                    using (SolidBrush brush = new SolidBrush(control.BackColor)) graphics.FillRectangle(brush, bounds);
                    return;
                }
                // Classify by geometry: EDIT controls report a vertical bar under the
                // horizontal object id on current Windows, so the id is not trusted.
                bool vertical = bounds.Height >= bounds.Width;
                // xyThumbTop/Bottom arrive already in client-axis coordinates.
                int thumbTop = info.xyThumbTop + (clientCoords ? 0 : (vertical ? offsetY : offsetX));
                int thumbBottom = info.xyThumbBottom + (clientCoords ? 0 : (vertical ? offsetY : offsetX));
                int button = Math.Max(1, Math.Min(info.dxyLineButton, (vertical ? bounds.Height : bounds.Width) / 3));
                {
                    // Track Sidebar, arrow buttons Raised with Muted glyphs, thumb in
                    // the strong enabled edge colour with a CheckBorderDisabled outline:
                    // every part reads against the track and against a Card host alike.
                    using (SolidBrush brush = new SolidBrush(Sidebar)) graphics.FillRectangle(brush, bounds);
                    Rectangle first = vertical
                        ? new Rectangle(bounds.X, bounds.Y, bounds.Width, button)
                        : new Rectangle(bounds.X, bounds.Y, button, bounds.Height);
                    Rectangle last = vertical
                        ? new Rectangle(bounds.X, bounds.Bottom - button, bounds.Width, button)
                        : new Rectangle(bounds.Right - button, bounds.Y, button, bounds.Height);
                    using (SolidBrush brush = new SolidBrush(Raised))
                    {
                        graphics.FillRectangle(brush, first);
                        graphics.FillRectangle(brush, last);
                    }
                    DrawArrow(graphics, first, vertical, true);
                    DrawArrow(graphics, last, vertical, false);
                    Rectangle thumb = vertical
                        ? new Rectangle(bounds.X, thumbTop, bounds.Width, Math.Max(1, thumbBottom - thumbTop))
                        : new Rectangle(thumbTop, bounds.Y, Math.Max(1, thumbBottom - thumbTop), bounds.Height);
                    if (thumb.IntersectsWith(bounds))
                    {
                        using (SolidBrush brush = new SolidBrush(LineStrong)) graphics.FillRectangle(brush, thumb);
                        using (Pen pen = new Pen(CheckBorderDisabled)) graphics.DrawRectangle(pen, thumb);
                    }
                }
            }

            private static void DrawArrow(Graphics graphics, Rectangle button, bool vertical, bool first)
            {
                int cx = button.Left + button.Width / 2;
                int cy = button.Top + button.Height / 2;
                int w = Math.Max(2, button.Width / 4);
                int h = Math.Max(2, button.Height / 4);
                Point[] points;
                if (vertical)
                    points = first
                        ? new Point[] { new Point(cx - w, cy + h / 2), new Point(cx, cy - h / 2), new Point(cx + w, cy + h / 2) }
                        : new Point[] { new Point(cx - w, cy - h / 2), new Point(cx, cy + h / 2), new Point(cx + w, cy - h / 2) };
                else
                    points = first
                        ? new Point[] { new Point(cx + w / 2, cy - h), new Point(cx - w / 2, cy), new Point(cx + w / 2, cy + h) }
                        : new Point[] { new Point(cx - w / 2, cy - h), new Point(cx + w / 2, cy), new Point(cx - w / 2, cy + h) };
                using (SolidBrush brush = new SolidBrush(Muted))
                using (System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath())
                {
                    path.AddPolygon(points);
                    path.CloseFigure();
                    graphics.FillPath(brush, path);
                }
            }
        }

        // The header is a child window that paints after the ListView, so the light
        // fill past the last column is repainted from the header's own WM_PAINT.
        private sealed class ListHeaderPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmPrintClient = 0x0318;
            private const uint LvmGetHeader = 0x101F;
            private readonly ListView listView;

            internal ListHeaderPainter(ListView listView) { this.listView = listView; }

            internal void Attach()
            {
                if (listView.IsDisposed || !listView.IsHandleCreated) return;
                IntPtr header = SendMessage(listView.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
                if (header == IntPtr.Zero) return;
                try
                {
                    if (Handle == header) return;
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(header);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (listView.IsDisposed || listView.View != View.Details) return;
                try
                {
                    if (m.Msg == WmPaint)
                    {
                        using (Graphics graphics = Graphics.FromHwnd(Handle)) Overpaint(graphics);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics);
                    }
                }
                catch (Exception) { }
            }

            private void Overpaint(Graphics graphics)
            {
                int width = 0;
                foreach (ColumnHeader column in listView.Columns) width += column.Width;
                RECT rect;
                if (!GetWindowRect(Handle, out rect)) return;
                int headerWidth = rect.Right - rect.Left;
                int headerHeight = rect.Bottom - rect.Top;
                if (width >= headerWidth || headerHeight <= 0) return;
                using (SolidBrush brush = new SolidBrush(Raised))
                    graphics.FillRectangle(brush, new Rectangle(width, 0, headerWidth - width, headerHeight));
                // The header bottom edge continues past the last column too.
                using (Pen pen = new Pen(Line))
                    graphics.DrawLine(pen, width, headerHeight - 1, headerWidth, headerHeight - 1);
            }
        }

        // Repaints a stock ProgressBar's chunky themed blocks as one smooth theme
        // fill (Raised track, CheckBlue fill, LineStrong border). Paint-only, after
        // the native paint and on WM_PRINTCLIENT so PrintWindow screenshots match
        // what is on screen.
        private sealed class ProgressPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmPrintClient = 0x0318;
            private readonly ProgressBar bar;

            internal ProgressPainter(ProgressBar bar) { this.bar = bar; }

            internal void Attach()
            {
                if (bar == null || bar.IsDisposed || !bar.IsHandleCreated) return;
                try
                {
                    if (Handle != bar.Handle) AssignHandle(bar.Handle);
                }
                catch (InvalidOperationException) { }
            }

            internal void Detach()
            {
                try { if (Handle != IntPtr.Zero) ReleaseHandle(); }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (bar == null || bar.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint)
                    {
                        using (Graphics graphics = Graphics.FromHwnd(bar.Handle)) Overpaint(graphics);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) Overpaint(graphics);
                    }
                }
                catch (Exception) { }
            }

            private void Overpaint(Graphics graphics)
            {
                Rectangle bounds = bar.ClientRectangle;
                if (bounds.Width <= 1 || bounds.Height <= 1) return;
                using (SolidBrush track = new SolidBrush(Raised))
                    graphics.FillRectangle(track, bounds);
                if (bar.Style != ProgressBarStyle.Marquee)
                {
                    int range = bar.Maximum - bar.Minimum;
                    int fill = range <= 0 ? 0 : (int)Math.Round(bounds.Width * (double)(bar.Value - bar.Minimum) / range);
                    if (fill > 0)
                    {
                        if (fill > bounds.Width) fill = bounds.Width;
                        using (SolidBrush brush = new SolidBrush(CheckBlue))
                            graphics.FillRectangle(brush, bounds.X, bounds.Y, fill, bounds.Height);
                    }
                }
                using (Pen pen = new Pen(LineStrong))
                    graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
            }
        }

        // A dark renderer for plain ContextMenuStrips (the tray keeps its own, with headers).
        internal static ToolStripProfessionalRenderer MenuRenderer
        {
            get { return new ThemeMenuRenderer(); }
        }

        private sealed class ThemeColorTable : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Card; } }
            public override Color ImageMarginGradientBegin { get { return Card; } }
            public override Color ImageMarginGradientMiddle { get { return Card; } }
            public override Color ImageMarginGradientEnd { get { return Card; } }
            public override Color ImageMarginRevealedGradientBegin { get { return Card; } }
            public override Color ImageMarginRevealedGradientMiddle { get { return Card; } }
            public override Color ImageMarginRevealedGradientEnd { get { return Card; } }
            public override Color MenuBorder { get { return Line; } }
            public override Color MenuItemBorder { get { return Raised; } }
            public override Color MenuItemSelected { get { return Raised; } }
            public override Color MenuItemSelectedGradientBegin { get { return Raised; } }
            public override Color MenuItemSelectedGradientEnd { get { return Raised; } }
            public override Color MenuItemPressedGradientBegin { get { return Raised; } }
            public override Color MenuItemPressedGradientMiddle { get { return Raised; } }
            public override Color MenuItemPressedGradientEnd { get { return Raised; } }
            public override Color SeparatorDark { get { return Line; } }
            public override Color SeparatorLight { get { return Line; } }
            public override Color CheckBackground { get { return Raised; } }
            public override Color CheckSelectedBackground { get { return Raised; } }
            public override Color CheckPressedBackground { get { return Raised; } }
            public override Color ToolStripBorder { get { return Line; } }
        }

        private sealed class ThemeMenuRenderer : ToolStripProfessionalRenderer
        {
            internal ThemeMenuRenderer() : base(new ThemeColorTable()) { }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (SolidBrush brush = new SolidBrush(Card)) e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }

            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
            {
                using (SolidBrush brush = new SolidBrush(Card)) e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                // Draw directly: the base renderer blends disabled text toward the
                // background, which drops it below AA on this palette. DisabledText
                // unblended is 4.6:1 on the Card menu surface.
                Color color = e.Item != null && e.Item.Enabled ? Text : DisabledText;
                Rectangle rect = e.TextRectangle;
                if (rect.Width <= 0 || rect.Height <= 0 || String.IsNullOrEmpty(e.Text)) return;
                Font font = e.Item != null && e.Item.Font != null ? e.Item.Font : Control.DefaultFont;
                TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoClipping;
                if (e.Item != null && e.Item.RightToLeft == RightToLeft.Yes) flags |= TextFormatFlags.RightToLeft;
                TextRenderer.DrawText(e.Graphics, e.Text, font, rect, color, flags);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                using (Pen pen = new Pen(Line)) e.Graphics.DrawLine(pen, 10, e.Item.Height / 2, e.Item.Width - 10, e.Item.Height / 2);
            }
        }
    }
}
