using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Core
{
    public enum ForeignInputKind { Keyboard = 0, MouseButton = 1 }
    public enum ForeignInputDisposition { IgnoreAway = 0, PauseAway = 1, VerifyOnTargetClick = 2, DivergeTargetEdit = 3 }

    public struct ForeignInputInfo
    {
        public readonly ForeignInputKind Kind;
        public readonly int Vk;
        public readonly bool Ctrl, Alt, Shift, Win;
        public readonly int MouseX, MouseY;
        public readonly long Generation;
        public readonly IntPtr ForegroundWindow;

        public ForeignInputInfo(ForeignInputKind kind, int vk, bool ctrl, bool alt, bool shift, bool win,
            int mouseX, int mouseY, long generation)
            : this(kind, vk, ctrl, alt, shift, win, mouseX, mouseY, generation, IntPtr.Zero)
        {
        }

        public ForeignInputInfo(ForeignInputKind kind, int vk, bool ctrl, bool alt, bool shift, bool win,
            int mouseX, int mouseY, long generation, IntPtr foregroundWindow)
        {
            Kind = kind;
            Vk = vk;
            Ctrl = ctrl;
            Alt = alt;
            Shift = shift;
            Win = win;
            MouseX = mouseX;
            MouseY = mouseY;
            Generation = generation;
            ForegroundWindow = foregroundWindow;
        }
    }

    // WH_KEYBOARD_LL (and WH_MOUSE_LL for mouse triggers or input monitoring) on a
    // dedicated thread with its own message loop. The callback only feeds the
    // pure ShortcutMachine and hands actions to the sink, which must return
    // immediately (Program posts them to the UI thread). Foreign input is queued
    // on the same hook thread. Window inspection happens after the callback.
    //
    // Watchdog: Windows silently removes a low-level hook whose callback exceeds
    // LowLevelHooksTimeout. Once a second the thread checks whether a modifier is
    // physically down (GetAsyncKeyState) while no keyboard callback arrived for
    // 1.5 s; a held key auto-repeats, so silence means the hook is gone and it is
    // reinstalled. The hooks are also reinstalled every 5 minutes, unless a trigger
    // is held and keys still arrive, which bounds any undetected outage. While the session is locked no
    // keys can arrive, so the watchdog rests and unlocking reinstalls the hooks.
    //
    // Menu mask: Murmur never swallows modifier keys, so they can't get stuck.
    // When an action fires while a modifier is down, the thread injects the unused
    // key 0xE8 (tagged MRMR) right after the callback returns, so the later real
    // release of Alt or Win opens no menu bar or Start menu.
    public sealed class ShortcutHook : IDisposable
    {
        private const int WH_KEYBOARD_LL = 13, WH_MOUSE_LL = 14;
        private const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
        private const int VkEscape = 0x1B;
        private const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207;
        private const int WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C;
        private const uint WM_TIMER = 0x113, WM_QUIT = 0x12, WM_APP = 0x8000;
        private const uint MsgConfig = WM_APP + 1, MsgTake = WM_APP + 2, MsgMask = WM_APP + 3, MsgForeign = WM_APP + 4, MsgDeliveryWatch = WM_APP + 5;
        private const uint MsgSessionLock = WM_APP + 6, MsgResetHeld = WM_APP + 7;
        private const uint LLKHF_INJECTED = 0x10, LLMHF_INJECTED = 0x01;
        private const int SilenceMs = 1500, ReinstallMs = 5 * 60 * 1000;
        private const int MaxForeignInputDetails = 64;
        private const uint GA_ROOT = 2;

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll", SetLastError = true)] private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref RECT points, uint count);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern void SetLastError(uint error);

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
        private volatile bool _takeActiveRequested;
        private volatile bool _deliveryWatchActive;
        private volatile bool _sessionLocked;
        private int _lastKeyboardTick;
        private bool _switchEscapeHeld;
        private volatile int _foreignInputFlag;
        private long _foreignInputGeneration;
        // Low-level hook callbacks and the message loop both run on the installing thread.
        private readonly Queue<ForeignInputInfo> _foreignInputDetails = new Queue<ForeignInputInfo>(MaxForeignInputDetails);

        public event Action<string> Diagnostic; // raised on the hook thread, never from the callback
        public event Action ForeignInput;       // posted to the hook thread queue, never raised in the callback
        public event Action<ForeignInputInfo> ForeignInputDetail; // raised on the hook thread

        public bool HasForeignInput { get { return _foreignInputFlag != 0; } }
        public long ForeignInputGeneration { get { return Interlocked.Read(ref _foreignInputGeneration); } }

        public void ResetForeignInput()
        {
            _foreignInputFlag = 0;
        }

        public ShortcutHook(Action<ShortcutAction> sink)
            : this(sink, delegate(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; })
        {
        }

        internal ShortcutHook(Action<ShortcutAction> sink, Func<int, bool> isDown)
        {
            _sink = sink;
            _keyboardProc = KeyboardCallback;
            _mouseProc = MouseCallback;
            _isDown = isDown;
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
            if (active)
            {
                if (!_takeActiveRequested)
                {
                    _takeActiveRequested = true;
                    _foreignInputFlag = 0;
                }
            }
            else
            {
                _takeActiveRequested = false;
            }
            Post(MsgTake, new IntPtr(active ? 1 : 0));
        }

        // Keeps keyboard/mouse foreign-input detection (and the mouse hook) live while a
        // modifier-delayed final tail patch is pending after the take itself has ended.
        public void SetDeliveryWatch(bool active)
        {
            _deliveryWatchActive = active;
            Post(MsgDeliveryWatch, new IntPtr(active ? 1 : 0));
        }

        public bool DeliveryWatchActive { get { return _deliveryWatchActive; } }

        // Any thread. true on session lock; false on unlock or resume, which also reinstalls the
        // hooks at once in case Windows dropped them meanwhile.
        public void SetSessionLocked(bool locked)
        {
            _sessionLocked = locked;
            Post(MsgSessionLock, new IntPtr(locked ? 1 : 0));
        }

        // Any thread. Call after a lock, unlock or resume: keys released on the secure desktop were
        // never reported. May raise the action of the lost trigger release (see ForceReleaseAll).
        public void ResetHeldKeys()
        {
            Post(MsgResetHeld, IntPtr.Zero);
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
                else if (msg.message == MsgTake)
                {
                    _machine.SetTakeActive(msg.wParam != IntPtr.Zero);
                    if (_installed)
                    {
                        if (WantMouseHook()) InstallMouse();
                        else UninstallMouseIfUnwanted();
                    }
                }
                else if (msg.message == MsgDeliveryWatch)
                {
                    _deliveryWatchActive = msg.wParam != IntPtr.Zero;
                    if (_installed)
                    {
                        if (WantMouseHook()) InstallMouse();
                        else UninstallMouseIfUnwanted();
                    }
                }
                else if (msg.message == MsgSessionLock)
                {
                    if (msg.wParam == IntPtr.Zero)
                    {
                        Reinstall();
                        sinceReinstall = 0;
                    }
                }
                else if (msg.message == MsgResetHeld) ResetHeldOnHookThread();
                else if (msg.message == MsgForeign)
                {
                    DrainForeignInputDetails();
                    Action handler = ForeignInput;
                    if (handler != null)
                    {
                        try { handler(); }
                        catch (Exception) { }
                    }
                }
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
                    bool dead = silent && ModifierPhysicallyDown();
                    // A held trigger defers the refresh only while keys still arrive (a held F9 repeats).
                    if (ShouldReinstall(_sessionLocked, dead, sinceReinstall, _machine.TriggerHeld && !silent))
                    {
                        if (dead) Log("Keyboard hook stopped receiving keys; reinstalling.");
                        Reinstall();
                        sinceReinstall = 0;
                    }
                }
            }
            if (timerId != UIntPtr.Zero) KillTimer(IntPtr.Zero, timerId);
            Uninstall();
        }

        internal static bool ShouldReinstall(bool sessionLocked, bool hookDead, int sinceReinstallMs, bool triggerHeld)
        {
            return !sessionLocked && (hookDead || (sinceReinstallMs >= ReinstallMs && !triggerHeld));
        }

        private void ResetHeldOnHookThread()
        {
            if (!_isDown(VkEscape)) _switchEscapeHeld = false;
            // Hook event times are unsigned ticks; a signed count would go negative after 25 days.
            Handle(_machine.ForceReleaseAll(_isDown, unchecked((uint)Environment.TickCount)));
        }

        private void ApplyConfig()
        {
            ShortcutConfig config = _pendingConfig;
            if (config == null) return;
            _machine.Configure(config);
            if (_installed)
            {
                if (WantMouseHook()) InstallMouse();
                else UninstallMouseIfUnwanted();
            }
        }

        private bool WantMouseHook()
        {
            return (_pendingConfig != null && _pendingConfig.Mouse != MouseTrigger.None)
                || _machine.TakeActive || _deliveryWatchActive;
        }

        private void UninstallMouseIfUnwanted()
        {
            if (_mouseHook != IntPtr.Zero && !WantMouseHook())
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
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
            if (_mouseHook != IntPtr.Zero || !WantMouseHook()) return;
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero) Log("Mouse hook could not be installed; side-button trigger and foreign-input detection are off.");
        }

        private void Reinstall()
        {
            if (!InstallKeyboard()) Log("Keyboard hook reinstall failed; keeping the previous hook.");
            if (_mouseHook != IntPtr.Zero || WantMouseHook())
            {
                IntPtr old = _mouseHook;
                _mouseHook = IntPtr.Zero;
                InstallMouse();
                if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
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
                InputResult result = FeedKeyboard(e);
                bool monitoring = _machine.TakeActive || _takeActiveRequested || _deliveryWatchActive;
                if (IsForeignKeyboardInput(e, result, monitoring))
                {
                    IntPtr foreground = GetForegroundWindow();
                    long generation = Interlocked.Increment(ref _foreignInputGeneration);
                    QueueForeignInput(new ForeignInputInfo(ForeignInputKind.Keyboard, e.Vk,
                        _isDown(0x11), _isDown(0x12), _isDown(0x10), _isDown(0x5B) || _isDown(0x5C),
                        0, 0, generation, foreground));
                }
                if (Handle(result)) return new IntPtr(1);
            }
            return CallNextHookEx(_keyboardHook, code, wParam, lParam);
        }

        private InputResult FeedKeyboard(InputEvent input)
        {
            if (input.Vk != VkEscape || input.Injected || input.ExtraInfo == AutoPaste.InjectedTag)
                return _machine.Feed(input);

            if (!input.Down)
            {
                _switchEscapeHeld = false;
                return _machine.Feed(input);
            }

            // Escape is reserved for cancelling a take. Let Windows see its
            // window-switch chords, including repeats after a modifier is released.
            if (_switchEscapeHeld && _isDown(VkEscape)) return new InputResult();
            _switchEscapeHeld = _machine.TakeActive && _machine.Config.EscapeCancels
                && IsWindowSwitchKeystroke(VkEscape, _isDown(0x11), _isDown(0x12), false, _isDown(0x5B) || _isDown(0x5C));
            return _switchEscapeHeld ? new InputResult() : _machine.Feed(input);
        }

        private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            int message = wParam.ToInt32();
            if (code >= 0)
            {
                if (message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN || message == WM_MBUTTONDOWN)
                {
                    uint flags = (uint)Marshal.ReadInt32(lParam, 12);
                    IntPtr extra = Marshal.ReadIntPtr(lParam, MouseExtraInfoOffset);
                    bool monitoring = _machine.TakeActive || _takeActiveRequested || _deliveryWatchActive;
                    if (IsForeignMouseButton(message, (flags & LLMHF_INJECTED) != 0, extra.ToInt64(), monitoring))
                    {
                        IntPtr foreground = GetForegroundWindow();
                        int mouseX = Marshal.ReadInt32(lParam, 0);
                        int mouseY = Marshal.ReadInt32(lParam, 4);
                        long generation = Interlocked.Increment(ref _foreignInputGeneration);
                        QueueForeignInput(new ForeignInputInfo(ForeignInputKind.MouseButton, message == WM_RBUTTONDOWN ? VkRightButton : 0,
                            false, false, false, false, mouseX, mouseY, generation, foreground));
                    }
                    return CallNextHookEx(_mouseHook, code, wParam, lParam);
                }
                if (message == WM_XBUTTONDOWN || message == WM_XBUTTONUP)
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
            }
            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        private void QueueForeignInput(ForeignInputInfo info)
        {
            _foreignInputFlag = 1;
            _machine.MenuOpen = OpensMenu(info) || (_machine.MenuOpen && IsCaretKey(info)); // the arrow keys only move about in it
            if (_foreignInputDetails.Count == MaxForeignInputDetails) _foreignInputDetails.Dequeue();
            _foreignInputDetails.Enqueue(info);
            Post(MsgForeign, IntPtr.Zero);
        }

        private void DrainForeignInputDetails()
        {
            int pending = _foreignInputDetails.Count;
            while (pending-- > 0 && _foreignInputDetails.Count > 0)
            {
                ForeignInputInfo info = _foreignInputDetails.Dequeue();
                Action<ForeignInputInfo> handler = ForeignInputDetail;
                if (handler != null)
                {
                    try { handler(info); }
                    catch (Exception) { }
                }
            }
        }

        public static bool IsWindowSwitchKeystroke(int vk, bool ctrl, bool alt, bool shift, bool win)
        {
            return win || (alt && (vk == 0x09 || vk == VkEscape)) || (ctrl && vk == VkEscape);
        }

        // Keys that type, edit or move the caret. Any other chord (Ctrl+Tab, Ctrl+N, Alt+Left) may show
        // another document in the same box.
        internal static bool StaysInDocument(ForeignInputInfo key)
        {
            if (key.Ctrl == key.Alt) return true; // a plain key, or AltGr
            return key.Ctrl && (key.Vk == 0x08 || key.Vk == 0x0D || key.Vk == 0x2E || (key.Vk >= 0x23 && key.Vk <= 0x28)
                || (key.Vk > 0 && "ACXVZYBIU".IndexOf((char)key.Vk) >= 0));
        }

        // Changes the text at the caret: a typed character, Backspace, Delete, cut, paste, undo. Enter is none of
        // them, as it ends a line or sends the message.
        internal static bool IsEditKey(ForeignInputInfo key)
        {
            int vk = key.Vk;
            if (vk == 0x08 || vk == 0x2E) return true;
            if (key.Ctrl != key.Alt) return key.Ctrl && (vk == 0x58 || vk == 0x56 || vk == 0x59 || vk == 0x5A);
            return vk == 0x20 || (vk >= 0x30 && vk <= 0x5A) || (vk >= 0x60 && vk <= 0x6F) || (vk >= 0xBA && vk <= 0xE7);
        }

        private const int VkRightButton = 0x02;

        // Right click, the menu key, Shift+F10.
        internal static bool OpensMenu(ForeignInputInfo input)
        {
            return input.Kind == ForeignInputKind.MouseButton ? input.Vk == VkRightButton : input.Vk == 0x5D || (input.Vk == 0x79 && input.Shift);
        }

        internal static bool IsCaretKey(ForeignInputInfo key) { return key.Vk >= 0x21 && key.Vk <= 0x28; }

        public static ForeignInputDisposition ClassifyForeignInput(ForeignInputInfo info, IntPtr targetWindow,
            IntPtr foregroundWindow, IntPtr clickRootWindow, bool clickInTargetClientRect, bool isTierA)
        {
            if (targetWindow == IntPtr.Zero) return ForeignInputDisposition.IgnoreAway;
            bool targetForeground = foregroundWindow == targetWindow;
            if (info.Kind == ForeignInputKind.Keyboard)
            {
                if (!targetForeground) return ForeignInputDisposition.IgnoreAway;
                return IsWindowSwitchKeystroke(info.Vk, info.Ctrl, info.Alt, info.Shift, info.Win)
                    ? ForeignInputDisposition.PauseAway : ForeignInputDisposition.DivergeTargetEdit;
            }

            if (info.Kind != ForeignInputKind.MouseButton) return ForeignInputDisposition.IgnoreAway;
            if (!targetForeground && clickRootWindow != targetWindow) return ForeignInputDisposition.IgnoreAway;
            if (targetForeground && clickRootWindow != IntPtr.Zero && clickRootWindow != targetWindow)
                return ForeignInputDisposition.PauseAway;
            if (isTierA) return ForeignInputDisposition.VerifyOnTargetClick;
            return clickInTargetClientRect ? ForeignInputDisposition.DivergeTargetEdit : ForeignInputDisposition.PauseAway;
        }

        // Call on the UI thread. The hook reports per-monitor screen coordinates.
        public static void InspectClickPoint(int screenX, int screenY, IntPtr targetWindow,
            out IntPtr rootWindow, out bool inTargetClientRect)
        {
            IntPtr previousDpi = IntPtr.Zero;
            try { previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-3)); } // per-monitor aware
            catch (EntryPointNotFoundException) { }
            try
            {
                IntPtr hwnd = WindowFromPoint(new POINT { X = screenX, Y = screenY });
                rootWindow = hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, GA_ROOT);
                if (rootWindow == IntPtr.Zero) rootWindow = hwnd;

                // A failed geometry query cannot prove that a target click was non-client.
                inTargetClientRect = targetWindow != IntPtr.Zero
                    && (rootWindow == targetWindow || rootWindow == IntPtr.Zero);
                RECT rect;
                if (targetWindow == IntPtr.Zero || !GetClientRect(targetWindow, out rect)) return;
                SetLastError(0);
                if (MapWindowPoints(targetWindow, IntPtr.Zero, ref rect, 2) == 0 && Marshal.GetLastWin32Error() != 0)
                    return;
                inTargetClientRect = screenX >= rect.Left && screenX < rect.Right
                    && screenY >= rect.Top && screenY < rect.Bottom;
            }
            finally
            {
                if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
            }
        }

        internal static bool IsForeignKeyboardInput(InputEvent e, InputResult result, bool takeActive, bool deliveryWatchActive)
        {
            return IsForeignKeyboardInput(e, result, takeActive || deliveryWatchActive);
        }

        internal static bool IsForeignKeyboardInput(InputEvent e, InputResult result, bool takeActive)
        {
            if (!takeActive || !e.Down || e.Injected || e.ExtraInfo == AutoPaste.InjectedTag) return false;
            if (result.Swallow || result.Action != ShortcutAction.None) return false;
            int vk = e.Vk;
            if (vk <= 0 || vk > 255) return false;
            // AltGr's synthetic Left Ctrl is not a user keystroke.
            if (vk == 0xA2 && (e.ScanCode & 0x200) != 0) return false;
            if (vk >= 0xAD && vk <= 0xB3) return false; // volume and media keys edit nothing
            // A lone modifier key is a shortcut chord in progress, not foreign typing.
            if (ShortcutBinding.FamilyOf(vk) >= 0) return false;
            return true;
        }

        internal static bool IsForeignMouseButton(int message, bool injected, long extraInfo, bool takeActive, bool deliveryWatchActive)
        {
            return IsForeignMouseButton(message, injected, extraInfo, takeActive || deliveryWatchActive);
        }

        internal static bool IsForeignMouseButton(int message, bool injected, long extraInfo, bool takeActive)
        {
            if (!takeActive || injected || extraInfo == AutoPaste.InjectedTag) return false;
            return message == WM_LBUTTONDOWN || message == WM_RBUTTONDOWN || message == WM_MBUTTONDOWN;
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
