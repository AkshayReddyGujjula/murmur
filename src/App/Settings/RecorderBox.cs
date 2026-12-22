using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    internal sealed class RecorderBox : Control
    {
        private const int WmKeyDown = 0x0100, WmKeyUp = 0x0101, WmSysKeyDown = 0x0104, WmSysKeyUp = 0x0105;
        private readonly ShortcutRecorder _recorder = new ShortcutRecorder();
        private readonly Timer _timeout = new Timer { Interval = 30000 };
        private ShortcutBinding _binding = ShortcutBinding.None;
        private bool _recording;
        private const string IdleHint = " — click to record", RecordingHint = "Press keys…  (Esc cancels)";
        private const int SidePadding = 8;
        public bool AllowNone;
        public event Action<ShortcutBinding> Recorded;

        public RecorderBox()
        {
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            BackColor = Theme.Card;
            AccessibleRole = AccessibleRole.PushButton;
            _timeout.Tick += delegate { Stop(); };
        }

        public ShortcutBinding Binding
        {
            get { return _binding; }
            set
            {
                _binding = value ?? ShortcutBinding.None;
                AccessibleDescription = "Current shortcut: " + _binding.Label + ". Press Enter to record a new one.";
                FitText();
                Invalidate();
            }
        }

        // As wide as the longer of its two texts, so neither is cut at any scaling.
        private void FitText()
        {
            int idle = TextRenderer.MeasureText(_binding.Label, Font).Width + TextRenderer.MeasureText(IdleHint, Font).Width;
            Width = Math.Max(idle, TextRenderer.MeasureText(RecordingHint, Font).Width) + 2 * SidePadding;
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            FitText();
        }

        public bool IsRecording { get { return _recording; } }

        private void Start()
        {
            if (_recording) return;
            _recorder.Reset();
            _recording = true;
            SettingsIpc.Post(SettingsIpc.SuspendShortcuts, new IntPtr(Process.GetCurrentProcess().Id));
            _timeout.Start();
            AccessibleDescription = "Recording. Press the new shortcut, or Esc to cancel." + (AllowNone ? " Backspace sets None." : "");
            AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
            Invalidate();
        }

        private void Stop()
        {
            if (!_recording) return;
            _recording = false;
            _timeout.Stop();
            SettingsIpc.Post(SettingsIpc.ResumeShortcuts, IntPtr.Zero);
            Binding = _binding;
            AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Focus();
            Start();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!_recording && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)) { Start(); e.Handled = true; }
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Stop();
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        // While recording, Tab, Enter, Alt and F10 are keys to capture, not dialog navigation.
        public override bool PreProcessMessage(ref Message msg)
        {
            if (_recording) return false;
            return base.PreProcessMessage(ref msg);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            return _recording || base.IsInputKey(keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (_recording && (m.Msg == WmKeyDown || m.Msg == WmSysKeyDown || m.Msg == WmKeyUp || m.Msg == WmSysKeyUp))
            {
                long l = m.LParam.ToInt64();
                int vk = (int)(m.WParam.ToInt64() & 0xFF);
                bool extended = ((l >> 24) & 1) != 0;
                int scan = (int)((l >> 16) & 0xFF);
                bool down = m.Msg == WmKeyDown || m.Msg == WmSysKeyDown;
                RecorderOutcome outcome = down ? _recorder.KeyDown(vk, extended, scan) : _recorder.KeyUp(vk, extended, scan);
                if (outcome == RecorderOutcome.Recorded) Finish(_recorder.Result);
                else if (outcome == RecorderOutcome.Cancelled) Stop();
                else if (outcome == RecorderOutcome.Cleared) { if (AllowNone) Finish(ShortcutBinding.None); else Stop(); }
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        private void Finish(ShortcutBinding binding)
        {
            Stop();
            if (Recorded != null && binding != null) Recorded(binding);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle box = new Rectangle(0, 0, Width - 1, Height - 1);
            using (SolidBrush back = new SolidBrush(_recording ? Theme.Raised : Theme.Card))
                e.Graphics.FillRectangle(back, box);
            Color line = Focused || _recording ? Theme.LineStrong : Theme.Line;
            using (Pen pen = new Pen(line, Focused || _recording ? 2f : 1f))
                e.Graphics.DrawRectangle(pen, Focused || _recording ? new Rectangle(1, 1, Width - 2, Height - 2) : box);
            Rectangle area = new Rectangle(SidePadding, 0, Width - 2 * SidePadding, Height);
            if (_recording)
            {
                TextRenderer.DrawText(e.Graphics, RecordingHint, Font, area,
                    FormStyle.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }
            else
            {
                // Idle: the binding plus a muted click-to-record hint, so the box does not
                // read as a plain read-only text box.
                string text = _binding.Label;
                TextRenderer.DrawText(e.Graphics, text, Font, area,
                    FormStyle.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                int textWidth = TextRenderer.MeasureText(e.Graphics, text, Font).Width;
                TextRenderer.DrawText(e.Graphics, IdleHint, Font,
                    new Rectangle(area.X + textWidth, 0, Math.Max(0, area.Width - textWidth), Height),
                    FormStyle.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { Stop(); _timeout.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
