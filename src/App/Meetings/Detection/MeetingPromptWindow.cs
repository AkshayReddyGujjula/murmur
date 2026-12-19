using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Meetings
{
    public enum MeetingPromptChoice { Record, NotNow, Never, TimedOut }

    // The prompt's words, kept pure for tests.
    public sealed class MeetingPromptText
    {
        public string Title;     // "Zoom is using your microphone."
        public string Question;  // "Record this meeting?"
        public string[] Buttons; // Record, Not now, Never for Zoom

        public static MeetingPromptText For(MeetingMatch match)
        {
            MeetingPromptText text = new MeetingPromptText();
            string name = match == null ? "An app" : match.DisplayName;
            text.Title = name + " is using your microphone.";
            text.Question = "Record this meeting?";
            string never = match == null || match.App == null ? "this app" : match.App.ShortName;
            text.Buttons = new string[] { "Record", "Not now", "Never for " + never };
            return text;
        }
    }

    // A small dark toast above the tray. Never takes focus (WS_EX_NOACTIVATE, MA_NOACTIVATE,
    // ShowWithoutActivation), never appears in Alt+Tab or the taskbar, and closes itself after
    // AutoDismissMs. Its one-shot timer exists only while the toast is visible.
    public sealed class MeetingPromptWindow : Form
    {
        public const int AutoDismissMs = 15000;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExTopmost = 0x00000008;
        private const int WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;

        // Colours match the shared theme tokens (Theme.Window/Card/Raised/LineStrong/
        // Muted/Text in Ui/Theme.cs) as literals: the Detection, Meetings and Files
        // test groups compile this folder without the Ui sources, so it cannot
        // reference Theme directly.
        private static readonly Color Surface = Color.FromArgb(0x0B, 0x0B, 0x0D);
        private static readonly Color SecondaryFill = Color.FromArgb(0x16, 0x16, 0x1A);
        private static readonly Color Line = Color.FromArgb(0x5C, 0x5C, 0x68);
        private static readonly Color Hover = Color.FromArgb(0x1F, 0x1F, 0x26);
        private static readonly Color Dim = Color.FromArgb(0x93, 0x93, 0x9E);
        private static readonly Color TextSoft = Color.FromArgb(0xF4, 0xF4, 0xF5);

        private readonly MeetingPromptText _text;
        private readonly Font _titleFont, _bodyFont;
        private Rectangle[] _buttons = new Rectangle[0];
        private int _hover = -1;
        private Timer _dismiss;
        private bool _chosen;

        public event Action<MeetingPromptChoice> Chosen;

        public MeetingPromptWindow(MeetingMatch match)
        {
            _text = MeetingPromptText.For(match);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Surface;
            DoubleBuffered = true;
            AccessibleName = _text.Title + " " + _text.Question;
            _titleFont = new Font("Segoe UI Semibold", 9.75f);
            _bodyFont = new Font("Segoe UI", 9f);
            Text = "Murmur";
            LayoutPrompt();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopmost;
                return p;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmMouseActivate) { m.Result = new IntPtr(MaNoActivate); return; }
            base.WndProc(ref m);
        }

        // Near the tray: bottom-right of the primary working area.
        public void ShowNearTray()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            int margin = Px(12);
            Location = new Point(area.Right - Width - margin, area.Bottom - Height - margin);
            Show();
            _dismiss = new Timer();
            _dismiss.Interval = AutoDismissMs;
            _dismiss.Tick += delegate { Choose(MeetingPromptChoice.TimedOut); };
            _dismiss.Start();
        }

        private int Px(int px)
        {
            using (Graphics g = CreateGraphics()) return (int)Math.Round(px * g.DpiX / 96f);
        }

        // App names can hold an "&".
        private static Size Measure(Graphics g, string text, Font font)
        {
            return TextRenderer.MeasureText(g, text, font, new Size(Int32.MaxValue, Int32.MaxValue), TextFormatFlags.NoPrefix);
        }

        private void LayoutPrompt()
        {
            int pad = Px(14), gap = Px(8), buttonH = Px(28);
            Size titleSize, bodySize;
            Size[] widths = new Size[_text.Buttons.Length];
            using (Graphics g = CreateGraphics())
            {
                titleSize = Measure(g, _text.Title, _titleFont);
                bodySize = Measure(g, _text.Question, _bodyFont);
                for (int i = 0; i < widths.Length; i++) widths[i] = Measure(g, _text.Buttons[i], _bodyFont);
            }
            int rowWidth = 0;
            for (int i = 0; i < widths.Length; i++) rowWidth += widths[i].Width + Px(24) + (i > 0 ? gap : 0);
            int width = Math.Max(Px(300), Math.Max(titleSize.Width, rowWidth) + pad * 2);
            int buttonsTop = pad + titleSize.Height + Px(2) + bodySize.Height + Px(12);
            ClientSize = new Size(width, buttonsTop + buttonH + pad);
            _buttons = new Rectangle[widths.Length];
            int x = pad;
            for (int i = 0; i < widths.Length; i++)
            {
                _buttons[i] = new Rectangle(x, buttonsTop, widths[i].Width + Px(24), buttonH);
                x += _buttons[i].Width + gap;
            }
            using (GraphicsPath path = Rounded(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), Px(12)))
                Region = new Region(path);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int pad = Px(14);
            using (Pen border = new Pen(Line))
            using (GraphicsPath outline = Rounded(new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1), Px(12)))
                g.DrawPath(border, outline);
            Size title = Measure(g, _text.Title, _titleFont);
            TextRenderer.DrawText(g, _text.Title, _titleFont, new Point(pad, pad), TextSoft, TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, _text.Question, _bodyFont, new Point(pad, pad + title.Height + Px(2)), Dim, TextFormatFlags.NoPrefix);
            for (int i = 0; i < _buttons.Length; i++)
            {
                bool primary = i == 0;
                Color fill = primary ? (i == _hover ? Color.FromArgb(0xE6, 0xE6, 0xE6) : TextSoft) : (i == _hover ? Hover : SecondaryFill);
                using (GraphicsPath path = Rounded(_buttons[i], Px(8)))
                using (SolidBrush brush = new SolidBrush(fill))
                using (Pen pen = new Pen(primary ? fill : Line))
                {
                    g.FillPath(brush, path);
                    g.DrawPath(pen, path);
                }
                TextRenderer.DrawText(g, _text.Buttons[i], _bodyFont, _buttons[i], primary ? Surface : TextSoft,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = HitButton(e.Location);
            if (hit == _hover) return;
            _hover = hit;
            Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover != -1) { _hover = -1; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitButton(e.Location);
            if (hit == 0) Choose(MeetingPromptChoice.Record);
            else if (hit == 1) Choose(MeetingPromptChoice.NotNow);
            else if (hit == 2) Choose(MeetingPromptChoice.Never);
        }

        private int HitButton(Point p)
        {
            for (int i = 0; i < _buttons.Length; i++) if (_buttons[i].Contains(p)) return i;
            return -1;
        }

        // Closes the toast without a choice (e.g. a recording started another way).
        public void Dismiss()
        {
            _chosen = true;
            StopTimer();
            Close();
        }

        private void Choose(MeetingPromptChoice choice)
        {
            if (_chosen) return;
            _chosen = true;
            StopTimer();
            Hide();
            Action<MeetingPromptChoice> handler = Chosen;
            if (handler != null) handler(choice);
            Close();
        }

        private void StopTimer()
        {
            if (_dismiss == null) return;
            _dismiss.Stop();
            _dismiss.Dispose();
            _dismiss = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopTimer();
                _titleFont.Dispose();
                _bodyFont.Dispose();
            }
            base.Dispose(disposing);
        }

        private static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = Math.Max(2, radius * 2);
            GraphicsPath path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
