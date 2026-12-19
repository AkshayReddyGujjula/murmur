using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Settings
{
    // A window that follows the scaling of the screen it is on and never gets larger than that
    // screen's work area. The settings window and the setup wizard; the pages of both scroll.
    internal abstract class ScaledForm : Form
    {
        private const int WmDpiChanged = 0x02E0;

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();

        protected int _dpi, _systemDpi;
        private Rectangle _workArea;

        protected ScaledForm()
        {
            _systemDpi = _dpi = SystemDpi();
        }

        // For layout before a window exists.
        internal static int SystemDpi()
        {
            try { return (int)GetDpiForSystem(); }
            catch (EntryPointNotFoundException) { return 96; }
        }

        internal int Px(int value) { return (int)Math.Round(value * _dpi / 96.0); }

        // Smallest client size at 100%, where the screen has room for it.
        protected abstract Size LeastClientSize { get; }

        protected abstract void ApplyDpi(int dpi, bool rebuild);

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

        private Size FitScreen(Size wanted, Rectangle window)
        {
            _workArea = WorkAreaOverride != null ? WorkAreaOverride(window) : Screen.FromRectangle(window).WorkingArea;
            Size least = SizeFromClientSize(new Size(Px(LeastClientSize.Width), Px(LeastClientSize.Height)));
            MinimumSize = new Size(Math.Min(least.Width, _workArea.Width), Math.Min(least.Height, _workArea.Height));
            return new Size(Math.Min(wanted.Width, _workArea.Width), Math.Min(wanted.Height, _workArea.Height));
        }

        // The window opens on the screen with the pointer.
        protected void SetClientSize(Size client)
        {
            Size = FitScreen(SizeFromClientSize(client), IsHandleCreated ? Bounds : new Rectangle(MousePosition, new Size(1, 1)));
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
    }
}
