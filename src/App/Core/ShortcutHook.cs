using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Core
{
    // WH_KEYBOARD_LL (and WH_MOUSE_LL only when a mouse trigger is set) on a
    // dedicated thread with its own message loop. The callback only feeds the
    // pure ShortcutMachine and hands actions to the sink, which must return
    // immediately (Program posts them to the UI thread). No I/O or locks in it.
    //
    // Watchdog: Windows silently removes a low-level hook whose callback exceeds
    // LowLevelHooksTimeout. Once a second the thread checks whether a modifier is
    // physically down (GetAsyncKeyState) while no keyboard callback arrived for
    // 1.5 s; a held key auto-repeats, so silence means the hook is gone and it is
    // reinstalled. The hooks are also reinstalled every 5 minutes while no trigger
    // is held, which bounds any undetected outage.
    //
    // Menu mask: Murmur never swallows modifier keys, so they can't get stuck.
    // When an action fires while a modifier is down, the thread injects the unused
    // key 0xE8 (tagged MRMR) right after the callback returns, so the later real
    // release of Alt or Win opens no menu bar or Start menu.
    public sealed class ShortcutHook : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
        private const int WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C;
        private const uint WM_TIMER = 0x113, WM_QUIT = 0x12, WM_APP = 0x8000;
        private const uint MsgConfig = WM_APP + 1, MsgTake = WM_APP + 2, MsgMask = WM_APP + 3;
        private const uint LLKHF_INJECTED = 0x10, LLMHF_INJECTED = 0x01;
        private const int SilenceMs = 1500, ReinstallMs = 5 * 60 * 1000;

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        private static readonly KeyStroke[] MaskStrokes = new KeyStroke[] {
            new KeyStroke(ShortcutMachine.MaskKey, false),
            new KeyStroke(ShortcutMachine.MaskKey, true)
        };
        private static readonly int MouseExtraInfoOffset = IntPtr.Size == 8 ? 24 : 20;

        private readonly Action<ShortcutAction> _sink;
        private readonly ShortcutMachine _machine = new ShortcutMachine();
        private readonly HookProc _keyboardProc, _mouseProc; // kept alive for the native hooks
        private readonly Func<int, bool> _isDown;
        private Thread _thread;
        private uint _threadId;
        private IntPtr _keyboardHook, _mouseHook;
        private volatile ShortcutConfig _pendingConfig;
        private volatile bool _installed, _disposed;
        private int _lastKeyboardTick;

        public event Action<string> Diagnostic; // raised on the hook thread, never from the callback

        public ShortcutHook(Action<ShortcutAction> sink)
        {
            _sink = sink;
            _keyboardProc = KeyboardCallback;
            _mouseProc = MouseCallback;
            _isDown = delegate(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; };
        }

        public bool Installed { get { return _installed; } }

        // Installs the hooks on a new thread; false when SetWindowsHookEx fails.
        public bool Start(ShortcutConfig config, int timeoutMs)
        {
            if (_thread != null || _disposed) return _installed;
            _pendingConfig = config;
            using (ManualResetEvent ready = new ManualResetEvent(false))
            {
                ManualResetEvent signal = ready;
                _thread = new Thread(delegate() { Run(signal); });
                _thread.IsBackground = true;
                _thread.Name = "Murmur shortcut hook";
                _thread.Priority = ThreadPriority.AboveNormal;
                _thread.Start();
                if (!ready.WaitOne(timeoutMs)) return false;
            }
            return _installed;
        }

        public void Configure(ShortcutConfig config)
        {
            _pendingConfig = config;
            Post(MsgConfig, IntPtr.Zero);
        }

        public void SetTakeActive(bool active)
        {
            Post(MsgTake, new IntPtr(active ? 1 : 0));
        }

        private void Post(uint message, IntPtr wParam)
        {
            if (_threadId != 0 && !_disposed) PostThreadMessage(_threadId, message, wParam, IntPtr.Zero);
        }

        private void Run(ManualResetEvent ready)
        {
            MSG msg;
            _threadId = GetCurrentThreadId();
            PeekMessage(out msg, IntPtr.Zero, 0, 0, 0); // create the thread's message queue
            ApplyConfig();
            _installed = InstallKeyboard();
            if (_installed) InstallMouse();
            try { ready.Set(); } catch (ObjectDisposedException) { }
            if (!_installed) { Log("Keyboard hook could not be installed."); return; }
            UIntPtr timerId = SetTimer(IntPtr.Zero, UIntPtr.Zero, 1000, IntPtr.Zero);
            int sinceReinstall = 0;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == MsgConfig) ApplyConfig();
                else if (msg.message == MsgTake) _machine.SetTakeActive(msg.wParam != IntPtr.Zero);
                else if (msg.message == MsgMask)
                {
                    string error;
                    if (!AutoPaste.SendStrokes(MaskStrokes, out error))
                        Log("Menu mask key not sent: " + error);
                }
                else if (msg.message == WM_TIMER)
                {
                    sinceReinstall += 1000;
                    bool silent = unchecked(Environment.TickCount - Volatile.Read(ref _lastKeyboardTick)) > SilenceMs;
                    if (silent && ModifierPhysicallyDown())
                    {
                        Log("Keyboard hook stopped receiving keys; reinstalling.");
                        Reinstall();
                        sinceReinstall = 0;
                    }
                    else if (sinceReinstall >= ReinstallMs && !_machine.TriggerHeld)
                    {
                        Reinstall();
                        sinceReinstall = 0;
                    }
                }
            }
            if (timerId != UIntPtr.Zero) KillTimer(IntPtr.Zero, timerId);
            Uninstall();
        }

        private void ApplyConfig()
        {
            ShortcutConfig config = _pendingConfig;
            if (config == null) return;
            _machine.Configure(config);
            if (_installed)
            {
                if (config.Mouse != MouseTrigger.None) InstallMouse();
                else if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            }
        }

        private bool InstallKeyboard()
        {
            IntPtr hook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) return false;
            IntPtr old = _keyboardHook;
            _keyboardHook = hook; // new hook first, then drop the old one: no gap
            if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
            _lastKeyboardTick = Environment.TickCount;
            return true;
        }

        private void InstallMouse()
        {
            if (_mouseHook != IntPtr.Zero || _pendingConfig == null || _pendingConfig.Mouse == MouseTrigger.None) return;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero) Log("Mouse hook could not be installed; the side-button trigger is off.");
        }

        private void Reinstall()
        {
            if (!InstallKeyboard()) Log("Keyboard hook reinstall failed; keeping the previous hook.");
            if (_mouseHook != IntPtr.Zero)
            {
                IntPtr old = _mouseHook;
                _mouseHook = IntPtr.Zero;
                InstallMouse();
                UnhookWindowsHookEx(old);
            }
        }

        private void Uninstall()
        {
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _installed = false;
        }

        private bool ModifierPhysicallyDown()
        {
            for (int f = 0; f < 4; f++)
                if (_isDown(ShortcutBinding.LeftKey(f)) || _isDown(ShortcutBinding.RightKey(f))) return true;
            return false;
        }

        private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0)
            {
                _lastKeyboardTick = Environment.TickCount;
                // Read KBDLLHOOKSTRUCT fields directly without Marshal.PtrToStructure boxing.
                uint vkCode = (uint)Marshal.ReadInt32(lParam, 0);
                uint scanCode = (uint)Marshal.ReadInt32(lParam, 4);
                uint flags = (uint)Marshal.ReadInt32(lParam, 8);
                uint time = (uint)Marshal.ReadInt32(lParam, 12);
                IntPtr extra = Marshal.ReadIntPtr(lParam, 16);
                int message = wParam.ToInt32();
                InputEvent e = new InputEvent((int)vkCode, message == WM_KEYDOWN || message == WM_SYSKEYDOWN, time);
                e.ScanCode = (int)scanCode;
                e.Injected = (flags & LLKHF_INJECTED) != 0;
                e.ExtraInfo = extra.ToInt64();
                if (e.Down) _machine.Reconcile(_isDown, (int)vkCode);
                if (Handle(_machine.Feed(e))) return new IntPtr(1);
            }
            return CallNextHookEx(_keyboardHook, code, wParam, lParam);
        }

        private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            int message = wParam.ToInt32();
            if (code >= 0 && (message == WM_XBUTTONDOWN || message == WM_XBUTTONUP))
            {
                // Read MSLLHOOKSTRUCT fields directly without Marshal.PtrToStructure boxing.
                uint mouseData = (uint)Marshal.ReadInt32(lParam, 8);
                uint flags = (uint)Marshal.ReadInt32(lParam, 12);
                uint time = (uint)Marshal.ReadInt32(lParam, 16);
                IntPtr extra = Marshal.ReadIntPtr(lParam, MouseExtraInfoOffset);
                int button = (int)(mouseData >> 16);
                InputEvent e = new InputEvent(button == 2 ? 0x06 : 0x05, message == WM_XBUTTONDOWN, time);
                e.Injected = (flags & LLMHF_INJECTED) != 0;
                e.ExtraInfo = extra.ToInt64();
                if (Handle(_machine.Feed(e))) return new IntPtr(1);
            }
            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        private bool Handle(InputResult result)
        {
            if (result.Mask) Post(MsgMask, IntPtr.Zero);
            if (result.Action != ShortcutAction.None)
            {
                try { _sink(result.Action); } catch (Exception) { }
            }
            return result.Swallow;
        }

        private void Log(string message)
        {
            Action<string> handler = Diagnostic;
            if (handler != null) { try { handler(message); } catch (Exception) { } }
        }

        public void Dispose()
        {
            if (_disposed) return;
            if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _disposed = true;
            if (_thread != null && !_thread.Join(1000)) Log("Shortcut hook thread did not stop in time.");
        }
    }
}
