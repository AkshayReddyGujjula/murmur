using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Core
{
    public sealed class GlobalHotkeys : NativeWindow, IDisposable
    {
        public event Action Pressed;
        public event Action CancelPressed;
        public event Action PasteLastPressed;
        public event Action MeetingPressed;

        private const int HotId = 1;
        private const int HotIdAlt = 3;
        private const int CancelId = 2;
        private const int PasteLastId = 4;
        private const int MeetingId = 5;

        private int activeHotId;
        private bool cancelActive;
        private bool disposed;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public bool Register(HotkeyChoice choice)
        {
            uint modifiers;
            uint key;
            Describe(choice, out modifiers, out key);
            return Register(modifiers, key);
        }

        // Fallback when the keyboard hook is unavailable. False for bindings
        // RegisterHotKey cannot express (modifier-only).
        public bool Register(ShortcutBinding binding)
        {
            uint modifiers;
            uint key;
            if (binding == null || !binding.TryDescribeHotKey(out modifiers, out key))
            {
                return false;
            }
            return Register(modifiers, key);
        }

        public bool RegisterPasteLast(ShortcutBinding binding)
        {
            uint modifiers;
            uint key;
            if (disposed || binding == null || !binding.TryDescribeHotKey(out modifiers, out key))
            {
                return false;
            }
            EnsureHandle();
            try
            {
                return RegisterHotKey(Handle, PasteLastId, modifiers | 0x4000, key);
            }
            catch
            {
                return false;
            }
        }

        public bool RegisterMeeting(ShortcutBinding binding)
        {
            uint modifiers;
            uint key;
            if (disposed || binding == null || !binding.TryDescribeHotKey(out modifiers, out key))
            {
                return false;
            }
            EnsureHandle();
            try
            {
                return RegisterHotKey(Handle, MeetingId, modifiers | 0x4000, key);
            }
            catch
            {
                return false;
            }
        }

        private bool Register(uint modifiers, uint key)
        {
            if (disposed)
            {
                return false;
            }
            EnsureHandle();
            int newId;
            if (activeHotId == HotId)
            {
                newId = HotIdAlt;
            }
            else
            {
                newId = HotId;
            }
            bool ok = false;
            try
            {
                ok = RegisterHotKey(Handle, newId, modifiers | 0x4000, key);
            }
            catch
            {
                ok = false;
            }
            if (!ok)
            {
                return false;
            }
            if (activeHotId != 0 && activeHotId != newId)
            {
                try
                {
                    UnregisterHotKey(Handle, activeHotId);
                }
                catch
                {
                }
            }
            activeHotId = newId;
            return true;
        }

        // Releases the dictation and paste-last shortcuts (the settings window is recording a
        // shortcut). Register and RegisterPasteLast restore them.
        public void Unregister()
        {
            if (disposed || Handle == IntPtr.Zero)
            {
                return;
            }
            try
            {
                if (activeHotId != 0)
                {
                    UnregisterHotKey(Handle, activeHotId);
                }
                UnregisterHotKey(Handle, PasteLastId);
                UnregisterHotKey(Handle, MeetingId);
            }
            catch
            {
            }
            activeHotId = 0;
        }

        public bool SetCancelActive(bool active)
        {
            if (disposed)
            {
                return false;
            }
            if (active == cancelActive)
            {
                return true;
            }
            if (active)
            {
                EnsureHandle();
                bool ok = false;
                try
                {
                    ok = RegisterHotKey(Handle, CancelId, 0x4000, 0x1B);
                }
                catch
                {
                    ok = false;
                }
                if (ok)
                {
                    cancelActive = true;
                }
            }
            else
            {
                try
                {
                    if (Handle != IntPtr.Zero)
                    {
                        UnregisterHotKey(Handle, CancelId);
                    }
                }
                catch
                {
                }
                cancelActive = false;
            }
            return !active || cancelActive;
        }

        public static void Describe(HotkeyChoice choice, out uint modifiers, out uint key)
        {
            switch (choice)
            {
                case HotkeyChoice.CtrlShiftSpace:
                    modifiers = 0x0002 | 0x0004;
                    key = 0x20;
                    break;
                case HotkeyChoice.CtrlAltSpace:
                    modifiers = 0x0002 | 0x0001;
                    key = 0x20;
                    break;
                case HotkeyChoice.AltShiftSpace:
                    modifiers = 0x0001 | 0x0004;
                    key = 0x20;
                    break;
                default:
                    modifiers = 0x0002;
                    key = 0x20;
                    break;
            }
        }

        public static string Label(HotkeyChoice choice)
        {
            switch (choice)
            {
                case HotkeyChoice.CtrlShiftSpace:
                    return "Ctrl+Shift+Space";
                case HotkeyChoice.CtrlAltSpace:
                    return "Ctrl+Alt+Space";
                case HotkeyChoice.AltShiftSpace:
                    return "Alt+Shift+Space";
                default:
                    return "Ctrl+Space";
            }
        }

        private void EnsureHandle()
        {
            if (Handle == IntPtr.Zero)
            {
                CreateParams cp = new CreateParams();
                cp.Parent = new IntPtr(-3);
                CreateHandle(cp);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312)
            {
                int id = m.WParam.ToInt32();
                if (id == HotId || id == HotIdAlt)
                {
                    Action handler = Pressed;
                    if (handler != null)
                    {
                        handler();
                    }
                }
                else if (id == CancelId)
                {
                    Action handler = CancelPressed;
                    if (handler != null)
                    {
                        handler();
                    }
                }
                else if (id == PasteLastId)
                {
                    Action handler = PasteLastPressed;
                    if (handler != null)
                    {
                        handler();
                    }
                }
                else if (id == MeetingId)
                {
                    Action handler = MeetingPressed;
                    if (handler != null)
                    {
                        handler();
                    }
                }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                try
                {
                    if (Handle != IntPtr.Zero)
                    {
                        try
                        {
                            UnregisterHotKey(Handle, HotId);
                        }
                        catch
                        {
                        }
                        try
                        {
                            UnregisterHotKey(Handle, HotIdAlt);
                        }
                        catch
                        {
                        }
                        try
                        {
                            UnregisterHotKey(Handle, CancelId);
                        }
                        catch
                        {
                        }
                        try
                        {
                            UnregisterHotKey(Handle, PasteLastId);
                        }
                        catch
                        {
                        }
                        try
                        {
                            UnregisterHotKey(Handle, MeetingId);
                        }
                        catch
                        {
                        }
                    }
                }
                finally
                {
                    DestroyHandle();
                }
                GC.SuppressFinalize(this);
            }
        }
    }
}
