using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Ui
{
    // The one dark theme for every Murmur window. SettingsForm's Ink/Muted/... members and
    // the setup wizard's colours point here, so retokening this class restyles the app.
    // Palette (all text pairings meet WCAG AA on Window/Card):
    //   Window #0B0B0D, Sidebar #111114, Card #16161A inputs/cards, Raised #1F1F26 hover,
    //   Line #26262B, Text #F4F4F5, Muted #8B8B95, Link #84B8FF, Error #FF6A5E,
    //   Saved #4ADE80, Warning #FFB224. The accent is soft white: primary action fills are
    //   Text with OnText (near-black) lettering.
    internal static class Theme
    {
        internal static readonly Color Window = Color.FromArgb(11, 11, 13);     // window background
        internal static readonly Color Sidebar = Color.FromArgb(17, 17, 20);    // settings sidebar
        internal static readonly Color Card = Color.FromArgb(22, 22, 26);       // cards, inputs, secondary buttons
        internal static readonly Color Raised = Color.FromArgb(31, 31, 38);      // hover / raised surfaces
        internal static readonly Color Line = Color.FromArgb(38, 38, 43);        // borders, dividers
        internal static readonly Color LineStrong = Color.FromArgb(63, 63, 72);  // focus borders, logo ring
        internal static readonly Color Text = Color.FromArgb(244, 244, 245);     // primary text (soft white accent)
        internal static readonly Color Muted = Color.FromArgb(139, 139, 149);    // secondary text
        internal static readonly Color OnText = Color.FromArgb(11, 11, 13);      // text on a Text fill
        internal static readonly Color Selection = Color.FromArgb(44, 44, 53);   // selected row / sidebar item
        internal static readonly Color Link = Color.FromArgb(132, 184, 255);
        internal static readonly Color LinkActive = Color.FromArgb(170, 205, 255);
        internal static readonly Color Error = Color.FromArgb(255, 106, 94);
        internal static readonly Color Saved = Color.FromArgb(74, 222, 128);
        internal static readonly Color Warning = Color.FromArgb(255, 178, 36);
        internal static readonly Color Recording = Color.FromArgb(255, 69, 58);  // recording dot (overlay/logo)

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
        private static bool processDark;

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
        // Windows 11 caption/border colours where the OS understands them (35/36).
        internal static void ApplyDarkTitleBar(IntPtr window)
        {
            if (window == IntPtr.Zero) return;
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(window, 20, ref on, 4) != 0)
                    DwmSetWindowAttribute(window, 19, ref on, 4);
                int caption = ColorRef(Window);
                DwmSetWindowAttribute(window, 35, ref caption, 4);
                int border = ColorRef(Line);
                DwmSetWindowAttribute(window, 36, ref border, 4);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private static int ColorRef(Color color)
        {
            return color.R | (color.G << 8) | (color.B << 16);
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
                    int labelHeight = TextRenderer.MeasureText(text ?? "", dialogFont,
                        new Size(labelWidth, 10000), TextFormatFlags.WordBreak).Height;
                    labelHeight = Math.Max(dialogFont.Height, Math.Min(labelHeight, 280));
                    int buttonsY = 16 + labelHeight + 14;
                    dialog.ClientSize = new Size(clientWidth, buttonsY + 30 + 16);

                    Label message = new Label { Text = text, AutoSize = false };
                    message.SetBounds(16, 16, labelWidth, labelHeight);
                    dialog.Controls.Add(message);

                    int result = fallback;
                    int right = clientWidth - 16;
                    for (int i = buttons.Length - 1; i >= 0; i--)
                    {
                        int index = i;
                        Button button = new Button { Text = buttons[i] };
                        button.SetBounds(right - widths[i], buttonsY, widths[i], 30);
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
            if (!ScrollbarWatched.Add(control)) return;
            ScrollbarPainter painter = new ScrollbarPainter(control);
            ScrollbarPainters.Add(painter);
            control.HandleCreated += delegate { painter.Attach(); };
            control.Disposed += delegate { painter.Detach(); ScrollbarPainters.Remove(painter); ScrollbarWatched.Remove(control); };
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
                    button.FlatAppearance.BorderColor = Line;
                    button.FlatAppearance.MouseOverBackColor = Raised;
                    button.FlatAppearance.MouseDownBackColor = Selection;
                }
                return;
            }

            CheckBox check = control as CheckBox;
            if (check != null)
            {
                check.FlatStyle = FlatStyle.Flat;
                check.ForeColor = Text;
                if (check.Parent != null) check.BackColor = check.Parent.BackColor;
                return;
            }

            RadioButton radio = control as RadioButton;
            if (radio != null)
            {
                radio.FlatStyle = FlatStyle.Flat;
                radio.ForeColor = Text;
                if (radio.Parent != null) radio.BackColor = radio.Parent.BackColor;
                return;
            }

            TextBox textBox = control as TextBox;
            if (textBox != null)
            {
                textBox.BackColor = Card;
                textBox.ForeColor = Text;
                WatchScrollbar(textBox);
                return;
            }

            RichTextBox richText = control as RichTextBox;
            if (richText != null)
            {
                richText.BackColor = Card;
                richText.ForeColor = Text;
                WatchScrollbar(richText);
                return;
            }

            NumericUpDown number = control as NumericUpDown;
            if (number != null)
            {
                number.BackColor = Card;
                number.ForeColor = Text;
                return;
            }

            ProgressBar progress = control as ProgressBar;
            if (progress != null)
            {
                // The stock bar paints a chunky accent fill on a light track even with
                // DarkMode_Explorer; repaint it smooth in theme colours (track Raised,
                // fill Text, border Line) like the setup wizard's LevelBar.
                WatchProgress(progress);
                return;
            }

            ComboBox combo = control as ComboBox;
            if (combo != null)
            {
                combo.BackColor = Card;
                combo.ForeColor = Text;
                if (combo.DropDownStyle == ComboBoxStyle.DropDownList)
                {
                    combo.DrawMode = DrawMode.OwnerDrawFixed;
                    WireCombo(combo);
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
                WatchScrollbar(listBox);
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
                WatchScrollbar(listView);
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
                WatchScrollbar(grid);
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
                link.LinkColor = Link;
                link.ActiveLinkColor = LinkActive;
                link.VisitedLinkColor = Link;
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
                using (Pen pen = new Pen(Line)) e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                Rectangle bounds = e.Bounds;
                bounds.X += 4;
                bounds.Width -= 4;
                TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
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
                TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
                HorizontalAlignment align = e.ColumnIndex < view.Columns.Count ? view.Columns[e.ColumnIndex].TextAlign : HorizontalAlignment.Left;
                if (align == HorizontalAlignment.Right) flags |= TextFormatFlags.Right;
                else if (align == HorizontalAlignment.Center) flags |= TextFormatFlags.HorizontalCenter;
                else flags |= TextFormatFlags.Left;
                TextRenderer.DrawText(e.Graphics, e.SubItem.Text, view.Font, bounds, view.Enabled ? Text : Muted, flags);
                if (e.ColumnIndex == 0 && e.Item.Selected && view.Focused)
                    ControlPaint.DrawFocusRectangle(e.Graphics,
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
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || e.ColumnIndex >= view.Columns.Count) return;
                if (!(view.Columns[e.ColumnIndex] is DataGridViewCheckBoxColumn)) return;
                bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
                Color back = selected ? Selection : (e.RowIndex % 2 == 0 ? Card : Sidebar);
                e.Handled = true;
                using (SolidBrush brush = new SolidBrush(back)) e.Graphics.FillRectangle(brush, e.CellBounds);
                bool on = e.Value is bool && (bool)e.Value;
                int side = Math.Max(8, Math.Min(e.CellBounds.Width, e.CellBounds.Height) * 55 / 100);
                Rectangle box = new Rectangle(e.CellBounds.Left + (e.CellBounds.Width - side) / 2,
                    e.CellBounds.Top + (e.CellBounds.Height - side) / 2, side, side);
                using (SolidBrush brush = new SolidBrush(Card)) e.Graphics.FillRectangle(brush, box);
                using (Pen pen = new Pen(Selection)) e.Graphics.DrawRectangle(pen, box);
                if (on)
                {
                    using (Pen pen = new Pen(Text, Math.Max(1.4f, side / 6f)))
                    {
                        pen.StartCap = System.Drawing.Drawing2D.LineCap.Round;
                        pen.EndCap = System.Drawing.Drawing2D.LineCap.Round;
                        e.Graphics.DrawLines(pen, new Point[]
                        {
                            new Point(box.Left + side / 5, box.Top + side / 2),
                            new Point(box.Left + side * 2 / 5, box.Bottom - side / 4),
                            new Point(box.Right - side / 6, box.Top + side / 5)
                        });
                    }
                }
                if (view.Focused && view.CurrentCell != null
                    && view.CurrentCell.ColumnIndex == e.ColumnIndex && view.CurrentCell.RowIndex == e.RowIndex)
                    ControlPaint.DrawFocusRectangle(e.Graphics, e.CellBounds,
                        view.ForeColor, view.BackColor);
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
                using (SolidBrush brush = new SolidBrush(edit ? Card : (selected ? Selection : Card)))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                string text = String.Empty;
                if (e.Index >= 0 && e.Index < box.Items.Count) text = Convert.ToString(box.Items[e.Index]);
                else if (box.SelectedItem != null) text = Convert.ToString(box.SelectedItem);
                Rectangle bounds = e.Bounds;
                bounds.X += 4;
                bounds.Width -= 4;
                TextRenderer.DrawText(e.Graphics, text, box.Font, bounds, box.Enabled ? Text : Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                if (edit && box.Focused)
                    ControlPaint.DrawFocusRectangle(e.Graphics, new Rectangle(e.Bounds.X + 1, e.Bounds.Y + 1, e.Bounds.Width - 2, e.Bounds.Height - 2));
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
                    box.Enabled ? Text : Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                if ((e.State & DrawItemState.Focus) != 0 && box.Focused)
                    ControlPaint.DrawFocusRectangle(e.Graphics,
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
                using (SolidBrush brush = new SolidBrush(selected ? Card : Sidebar))
                    e.Graphics.FillRectangle(brush, e.Bounds);
                Rectangle border = new Rectangle(e.Bounds.X, e.Bounds.Y, Math.Max(0, e.Bounds.Width - 1), Math.Max(0, e.Bounds.Height - 1));
                using (Pen pen = new Pen(Line))
                    e.Graphics.DrawRectangle(pen, border);
                TextRenderer.DrawText(e.Graphics, control.TabPages[e.Index].Text, control.Font, e.Bounds,
                    selected ? Text : Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                if (selected && control.Focused)
                    ControlPaint.DrawFocusRectangle(e.Graphics,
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
                for (int i = 0; i < tabs.TabCount; i++)
                {
                    RECT item;
                    SendMessage(tabs.Handle, TcmGetItemRect, new IntPtr(i), out item);
                    if (item.Bottom > rowBottom) rowBottom = item.Bottom;
                    lastRight = item.Right;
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
                    Rectangle page = tabs.DisplayRectangle;
                    using (Pen pen = new Pen(Line))
                        graphics.DrawRectangle(pen, page.X - 1, page.Y - 1, page.Width + 1, page.Height + 1);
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
            private readonly Control control;

            internal ScrollbarPainter(Control control) { this.control = control; }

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
                PaintBar(graphics, ObjIdVScroll, clientCoords);
                PaintBar(graphics, ObjIdHScroll, clientCoords);
            }

            private void PaintBar(Graphics graphics, int objectId, bool clientCoords)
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
                // Classify by geometry: EDIT controls report a vertical bar under the
                // horizontal object id on current Windows, so the id is not trusted.
                bool vertical = bounds.Height >= bounds.Width;
                // xyThumbTop/Bottom arrive already in client-axis coordinates.
                int thumbTop = info.xyThumbTop + (clientCoords ? 0 : (vertical ? offsetY : offsetX));
                int thumbBottom = info.xyThumbBottom + (clientCoords ? 0 : (vertical ? offsetY : offsetX));
                int button = Math.Max(1, Math.Min(info.dxyLineButton, (vertical ? bounds.Height : bounds.Width) / 3));
                {
                    using (SolidBrush brush = new SolidBrush(Window)) graphics.FillRectangle(brush, bounds);
                    Rectangle first = vertical
                        ? new Rectangle(bounds.X, bounds.Y, bounds.Width, button)
                        : new Rectangle(bounds.X, bounds.Y, button, bounds.Height);
                    Rectangle last = vertical
                        ? new Rectangle(bounds.X, bounds.Bottom - button, bounds.Width, button)
                        : new Rectangle(bounds.Right - button, bounds.Y, button, bounds.Height);
                    using (SolidBrush brush = new SolidBrush(Card))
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
                        using (SolidBrush brush = new SolidBrush(Raised)) graphics.FillRectangle(brush, thumb);
                        using (Pen pen = new Pen(LineStrong)) graphics.DrawRectangle(pen, thumb);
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
            }
        }

        // Repaints a stock ProgressBar's chunky themed blocks as one smooth theme
        // fill (the setup wizard's LevelBar colours: Raised track, Text fill, Line
        // border). Paint-only, after the native paint and on WM_PRINTCLIENT so
        // PrintWindow screenshots match what is on screen.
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
                        using (SolidBrush brush = new SolidBrush(Text))
                            graphics.FillRectangle(brush, bounds.X, bounds.Y, fill, bounds.Height);
                    }
                }
                using (Pen pen = new Pen(Line))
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
                e.TextColor = e.Item.Enabled ? Text : Muted;
                base.OnRenderItemText(e);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                using (Pen pen = new Pen(Line)) e.Graphics.DrawLine(pen, 10, e.Item.Height / 2, e.Item.Width - 10, e.Item.Height / 2);
            }
        }
    }
}
