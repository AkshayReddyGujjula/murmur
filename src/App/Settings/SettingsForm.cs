using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // Light, native settings window. Every control saves as it changes: the window reloads the
    // file, applies the one change, saves atomically and tells the tray to reload. A change the
    // tray makes from its own menu shows up the next time this window is activated.
    internal sealed class SettingsForm : Form
    {
        private const int WmDpiChanged = 0x02E0;
        // All colours are the shared dark theme (Ui/Theme.cs); also used by the setup wizard.
        internal static readonly Color Ink = Theme.Text;
        internal static readonly Color Muted = Theme.Muted;
        internal static readonly Color ErrorRed = Theme.Error;
        internal static readonly Color SavedGreen = Theme.Saved;
        internal static readonly Color Surface = Theme.Window;      // window background
        internal static readonly Color SurfaceAlt = Theme.Raised;   // raised areas, empty step marks
        internal static readonly Color Line = Theme.Line;           // borders, empty meter track
        internal static readonly Color Link = Theme.Link;
        internal static readonly Color Warning = Theme.Warning;     // advice, not an error
        internal static readonly Color OnInk = Theme.OnText;        // text on an Ink fill
        internal const float HeadingScale = 1.7f, SectionScale = 1.05f;
        private static readonly Color Sidebar = Theme.Sidebar;
        private static readonly Color SidebarSelected = Theme.Selection;
        private static readonly string[] PaneNames = { "General", "Shortcuts", "Paste", "Engine", "Text", "Models", "Meetings", "Files", "History", "Stats", "About" };

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();

        internal readonly string DataDirectory, SettingsPath, HistoryPath, TextRulesPath, StatsPath, ExecutablePath;
        internal AppSettings Current;
        internal bool Loading;
        private DateTime _settingsStamp;
        private int _dpi = 96, _systemDpi = 96;
        private Rectangle _workArea;
        private readonly Panel _sidebar, _content, _header;
        private readonly ListBox _nav;
        private readonly Label _title, _saved;
        private readonly PictureBox _logo;
        private readonly Label _brand;
        private readonly Timer _savedTimer;
        private readonly SettingsPane[] _panes = new SettingsPane[PaneNames.Length];
        private readonly List<IDisposable> _fonts = new List<IDisposable>();
        private readonly SolidBrush _sidebarBrush = new SolidBrush(Sidebar);
        internal Font HeadingFont, SectionFont, NoteFont;

        // For layout before a window exists.
        internal static int SystemDpi()
        {
            try { return (int)GetDpiForSystem(); }
            catch (EntryPointNotFoundException) { return 96; }
        }

        public SettingsForm(string dataDirectory) : this(dataDirectory, null) { }

        public SettingsForm(string dataDirectory, string initialPaneName)
        {
            DataDirectory = dataDirectory;
            SettingsPath = Path.Combine(dataDirectory, "settings.ini");
            HistoryPath = Path.Combine(dataDirectory, "history.dat");
            TextRulesPath = AppDataLocation.TextRulesPath;
            StatsPath = Path.Combine(dataDirectory, "stats.dat");
            ExecutablePath = Assembly.GetExecutingAssembly().Location;
            Current = AppSettings.Load(SettingsPath);
            _settingsStamp = Stamp(SettingsPath);
            _systemDpi = _dpi = SystemDpi();

            Text = SettingsProgram.WindowTitle;
            Icon = Logo.CreateIcon(32, false);
            BackColor = Surface;
            ForeColor = Ink;
            Theme.StyleForm(this);
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            KeyPreview = true;

            _sidebar = new Panel { Dock = DockStyle.Left, BackColor = Sidebar };
            _sidebar.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Line)) e.Graphics.DrawLine(pen, _sidebar.Width - 1, 0, _sidebar.Width - 1, _sidebar.Height);
            };
            _logo = new PictureBox { BackColor = Sidebar, AccessibleRole = AccessibleRole.Graphic, AccessibleName = "Murmur logo" };
            _logo.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Logo.Draw(e.Graphics, new RectangleF(0, 0, _logo.Width - 1, _logo.Height - 1), false);
            };
            _brand = new Label { Text = "Murmur", AutoSize = true, BackColor = Sidebar, ForeColor = Ink };
            _nav = new ListBox
            {
                BorderStyle = BorderStyle.None, BackColor = Sidebar, ForeColor = Ink, IntegralHeight = false,
                DrawMode = DrawMode.OwnerDrawFixed, AccessibleName = "Settings sections", TabIndex = 0
            };
            _nav.Items.AddRange(PaneNames);
            _nav.DrawItem += DrawNavItem;
            _nav.SelectedIndexChanged += delegate { ShowPane(_nav.SelectedIndex); };
            _sidebar.Controls.Add(_nav);
            _sidebar.Controls.Add(_brand);
            _sidebar.Controls.Add(_logo);

            _content = new Panel { Dock = DockStyle.Fill, BackColor = Surface };
            _header = new Panel { Dock = DockStyle.Top, BackColor = Surface };
            _header.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(Line)) e.Graphics.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
            };
            _title = new Label { AutoSize = true, ForeColor = Ink, AccessibleRole = AccessibleRole.StaticText };
            _saved = new Label { AutoSize = true, ForeColor = SavedGreen, Visible = false, Text = "✓ Saved", AccessibleName = "Saved" };
            _header.Controls.Add(_title);
            _header.Controls.Add(_saved);
            _header.Resize += delegate { PlaceHeader(); };
            Controls.Add(_content);
            Controls.Add(_header);
            Controls.Add(_sidebar);
            _sidebar.TabIndex = 0; // the section list first, then the pane
            _content.TabIndex = 1;
            _header.TabStop = false;
            _savedTimer = new Timer { Interval = 1600 };
            _savedTimer.Tick += delegate { _savedTimer.Stop(); _saved.Visible = false; };

            ApplyDpi(_dpi, false);
            int initial = String.IsNullOrEmpty(initialPaneName) ? 0 : Array.IndexOf(PaneNames, initialPaneName);
            _nav.SelectedIndex = initial < 0 ? 0 : initial;
        }

        internal void ShowPaneByName(string name)
        {
            int index = String.IsNullOrEmpty(name) ? -1 : Array.IndexOf(PaneNames, name);
            if (index >= 0) _nav.SelectedIndex = index;
        }

        internal int Px(int value) { return (int)Math.Round(value * _dpi / 96.0); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dpi = _dpi;
            try { dpi = (int)GetDpiForWindow(Handle); } catch (EntryPointNotFoundException) { }
            if (dpi > 0 && dpi != _dpi)
            {
                ApplyDpi(dpi, true);
                CenterToScreen(); // it was centred with its size for the other scaling
            }
        }

        // Test seam: the work area of the screen a window is on.
        internal static Func<Rectangle, Rectangle> WorkAreaOverride { get; set; }

        // The panes and the section list scroll, so a small or highly scaled screen gets a window that fits it.
        private Size FitScreen(Size wanted, Rectangle window)
        {
            _workArea = WorkAreaOverride != null ? WorkAreaOverride(window) : Screen.FromRectangle(window).WorkingArea;
            Size least = SizeFromClientSize(new Size(Px(760), Px(520)));
            MinimumSize = new Size(Math.Min(least.Width, _workArea.Width), Math.Min(least.Height, _workArea.Height));
            return new Size(Math.Min(wanted.Width, _workArea.Width), Math.Min(wanted.Height, _workArea.Height));
        }

        // Moved to another screen with the same scaling, which sends no WM_DPICHANGED.
        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            Rectangle before = _workArea;
            Size size = FitScreen(Size, Bounds);
            if (_workArea != before) Size = size;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDpiChanged)
            {
                int dpi = (int)(m.WParam.ToInt64() & 0xFFFF);
                RECT suggested = (RECT)Marshal.PtrToStructure(m.LParam, typeof(RECT));
                if (dpi > 0 && dpi != _dpi) ApplyDpi(dpi, true);
                Rectangle bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
                if (WindowState == FormWindowState.Normal) bounds.Size = FitScreen(bounds.Size, bounds);
                Bounds = bounds;
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        // Fonts follow the monitor (points are rendered at the system DPI, so scale by the ratio)
        // and the few pixel sizes come from Px. Built panes are rebuilt: they reload from disk.
        private void ApplyDpi(int dpi, bool rebuild)
        {
            _dpi = dpi;
            float scale = (float)dpi / _systemDpi;
            List<IDisposable> retired = new List<IDisposable>(_fonts);
            _fonts.Clear();
            Font body = Track(CreateFont(scale, 1f, FontStyle.Regular));
            HeadingFont = Track(CreateFont(scale, HeadingScale, FontStyle.Bold));
            SectionFont = Track(CreateFont(scale, SectionScale, FontStyle.Bold));
            NoteFont = body;
            SuspendLayout();
            Font = body;
            _title.Font = HeadingFont;
            _brand.Font = SectionFont;
            Size = FitScreen(SizeFromClientSize(new Size(Px(860), Px(580))), IsHandleCreated ? Bounds : new Rectangle(MousePosition, new Size(1, 1)));
            _sidebar.Width = Px(188);
            _logo.SetBounds(Px(20), Px(20), Px(28), Px(28));
            _brand.Location = new Point(Px(56), Px(24));
            _nav.ItemHeight = Math.Max(Px(34), body.Height + Px(14));
            _header.Height = HeadingFont.Height + Px(36);
            _content.Padding = new Padding(Px(28), 0, Px(20), Px(12));
            PlaceHeader();
            if (rebuild)
            {
                for (int i = 0; i < _panes.Length; i++)
                {
                    if (_panes[i] == null) continue;
                    _content.Controls.Remove(_panes[i]);
                    _panes[i].Dispose();
                    _panes[i] = null;
                }
                if (_nav.SelectedIndex >= 0) ShowPane(_nav.SelectedIndex);
            }
            ResumeLayout(true);
            // Only now has the sidebar its height, which the anchors keep the list to.
            _nav.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            _nav.SetBounds(Px(8), Px(68), _sidebar.Width - Px(16), Math.Max(_nav.ItemHeight, _sidebar.ClientSize.Height - Px(76)));
            foreach (IDisposable font in retired) font.Dispose();
        }

        private Font Track(Font font) { _fonts.Add(font); return font; }

        // The shared theme font: system message font one point larger, scaled by monitor
        // DPI / system DPI and a relative size.
        internal static Font CreateFont(float dpiScale, float relative, FontStyle style)
        {
            return Theme.CreateFont(dpiScale, relative, style);
        }

        private void PlaceHeader()
        {
            _title.Location = new Point(Px(28), Px(22));
            _saved.Location = new Point(Math.Max(_title.Right + Px(16), _header.ClientSize.Width - _saved.Width - Px(24)), Px(22) + (_title.Height - _saved.Height) / 2);
        }

        private void DrawNavItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            e.Graphics.FillRectangle(_sidebarBrush, e.Bounds);
            if (selected)
            {
                Rectangle highlight = new Rectangle(e.Bounds.Left + Px(2), e.Bounds.Top + Px(2),
                    Math.Max(0, e.Bounds.Width - Px(4)), Math.Max(0, e.Bounds.Height - Px(4)));
                using (System.Drawing.Drawing2D.GraphicsPath path = Rounded(highlight, Px(7)))
                using (SolidBrush brush = new SolidBrush(SidebarSelected))
                    e.Graphics.FillPath(brush, path);
            }
            Rectangle text = new Rectangle(e.Bounds.Left + Px(16), e.Bounds.Top, e.Bounds.Width - Px(16), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, PaneNames[e.Index], selected ? SectionFont : Font, text, selected ? Ink : Muted,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            if ((e.State & DrawItemState.Focus) != 0 && _nav.Focused)
                ControlPaint.DrawFocusRectangle(e.Graphics,
                    new Rectangle(e.Bounds.Left + Px(3), e.Bounds.Top + Px(3), Math.Max(0, e.Bounds.Width - Px(6)), Math.Max(0, e.Bounds.Height - Px(6))));
        }

        private static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle bounds, int radius)
        {
            System.Drawing.Drawing2D.GraphicsPath path = new System.Drawing.Drawing2D.GraphicsPath();
            int diameter = Math.Max(0, radius * 2);
            if (diameter == 0) { path.AddRectangle(bounds); return path; }
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void ShowPane(int index)
        {
            if (index < 0 || index >= _panes.Length) return;
            SuspendLayout();
            if (_panes[index] == null)
            {
                SettingsPane pane = CreatePane(index);
                pane.Dock = DockStyle.Fill;
                pane.Visible = false;
                pane.AccessibleName = PaneNames[index] + " settings";
                _content.Controls.Add(pane);
                Loading = true;
                try { pane.Build(); pane.Reload(); }
                finally { Loading = false; }
                Theme.StyleTree(pane);
                pane.KeepRowsReachable();
                _panes[index] = pane;
            }
            for (int i = 0; i < _panes.Length; i++)
                if (_panes[i] != null) _panes[i].Visible = i == index;
            _title.Text = PaneNames[index];
            PlaceHeader();
            ResumeLayout(true);
        }

        private SettingsPane CreatePane(int index)
        {
            switch (PaneNames[index])
            {
                case "General": return new GeneralPane(this);
                case "Shortcuts": return new ShortcutsPane(this);
                case "Paste": return new PastePane(this);
                case "Engine": return new EnginePane(this);
                case "Text": return new TextPane(this);
                case "Models": return new ModelsPane(this);
                case "Meetings": return new MeetingsPane(this);
                case "Files": return new FilesPane(this);
                case "History": return new HistoryPane(this);
                case "Stats": return new StatsPane(this);
                default: return new AboutPane(this);
            }
        }

        // Ctrl+Tab / Ctrl+Shift+Tab move between sections from anywhere in the window.
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.Tab) || keyData == (Keys.Control | Keys.Shift | Keys.Tab))
            {
                int step = (keyData & Keys.Shift) != 0 ? PaneNames.Length - 1 : 1;
                _nav.SelectedIndex = (_nav.SelectedIndex + step) % PaneNames.Length;
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ActiveControl = _nav;
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            bool settingsChanged = Stamp(SettingsPath) != _settingsStamp;
            if (settingsChanged)
            {
                Current = AppSettings.Load(SettingsPath);
                _settingsStamp = Stamp(SettingsPath);
            }
            Loading = true;
            try
            {
                foreach (SettingsPane pane in _panes)
                    if (pane != null) pane.OnExternalChange(settingsChanged);
            }
            finally { Loading = false; }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SettingsIpc.Post(SettingsIpc.ResumeShortcuts, IntPtr.Zero);
            base.OnFormClosing(e);
        }

        // Re-reads settings.ini, applies one change, saves and tells the tray. Returns false
        // (and shows why) when the file could not be written.
        internal bool UpdateSettings(Action<AppSettings> change)
        {
            if (Loading) return false;
            try
            {
                AppSettings fresh = AppSettings.Load(SettingsPath);
                change(fresh);
                fresh.Save(SettingsPath);
                Current = fresh;
                _settingsStamp = Stamp(SettingsPath);
            }
            catch (Exception error)
            {
                ShowError("Couldn't save settings: " + error.Message);
                return false;
            }
            NotifyTray();
            return true;
        }

        internal void NotifyTray()
        {
            SettingsIpc.Post(SettingsIpc.SettingsChanged, IntPtr.Zero);
            ShowSaved();
        }

        internal void ShowSaved(string what = "Saved")
        {
            _saved.ForeColor = SavedGreen;
            _saved.Text = "✓ " + what;
            _saved.AccessibleName = what;
            _saved.Visible = true;
            PlaceHeader();
            _savedTimer.Stop();
            _savedTimer.Start();
        }

        internal void ShowError(string message)
        {
            Theme.ShowAlert(this, message);
        }

        internal void OpenFolder(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception error) { ShowError("Couldn't open the folder: " + error.Message); }
        }

        internal void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception error) { ShowError("Couldn't open the link: " + error.Message); }
        }

        internal void ShowSection(string name)
        {
            int index = Array.IndexOf(PaneNames, name);
            if (index >= 0) _nav.SelectedIndex = index;
        }

        // Adds sounds-like spellings to a vocabulary term. When the Text pane is open it owns the
        // rules (its grid would otherwise overwrite the file on its next save), so it applies them.
        internal string AddVocabulary(string term, IEnumerable<string> heard)
        {
            foreach (SettingsPane pane in _panes)
            {
                TextPane text = pane as TextPane;
                if (text != null) return text.AddVocabulary(term, heard);
            }
            string error = VocabularyTeaching.AddToFile(TextRulesPath, term, heard);
            if (error == null) NotifyTray();
            return error;
        }

        internal static DateTime Stamp(string path)
        {
            try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; }
            catch (Exception) { return DateTime.MinValue; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _savedTimer.Dispose();
                _sidebarBrush.Dispose();
                foreach (IDisposable font in _fonts) font.Dispose();
                _fonts.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
