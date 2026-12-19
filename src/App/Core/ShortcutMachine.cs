using System;

namespace Murmur.App.Core
{
    public enum ShortcutAction
    {
        None,
        Start,      // begin a take
        Stop,       // finish the take and transcribe it
        Lock,       // Hybrid tap: the take keeps recording hands-free
        Discard,    // modifier-only press turned out to be a chord (e.g. Ctrl+C): drop silently
        Cancel,     // Esc while a take is active
        PasteLast,
        Meeting
    }

    // One keyboard or mouse event as the low-level hook saw it. Mouse side
    // buttons use VK_XBUTTON1 (0x05) and VK_XBUTTON2 (0x06).
    public struct InputEvent
    {
        public int Vk;
        public int ScanCode;
        public bool Down;
        public long TimeMs;
        public bool Injected;
        public long ExtraInfo;

        public InputEvent(int vk, bool down, long timeMs)
        {
            Vk = vk;
            ScanCode = 0;
            Down = down;
            TimeMs = timeMs;
            Injected = false;
            ExtraInfo = 0;
        }
    }

    public struct InputResult
    {
        public ShortcutAction Action;
        public bool Swallow;   // hide this event from other apps
        public bool Mask;      // a modifier is held while Murmur acted: send the 0xE8 mask key
    }

    // Pure shortcut state machine. Single-threaded: the hook thread owns it.
    // Toggle: press starts, press again stops. Hold: release stops. Hybrid: a
    // release before HoldThresholdMs locks the take on; a longer hold stops on release.
    public sealed class ShortcutMachine
    {
        public const int ChordWindowMs = 300;
        public const int MaskKey = 0xE8;
        private const int VkEscape = 0x1B;
        private const int Keyboard = 1, Mouse = 2;

        private ShortcutConfig _config = new ShortcutConfig();
        private readonly bool[] _held = new bool[256];
        private readonly bool[] _swallowUp = new bool[256];
        private int _heldCount;
        private int _heldNonModifierCount;
        private bool _active;            // a take exists (from Start until Program reports it ended)
        private bool _menuOpen;          // the last key or click of this take opened a menu, in whatever window
        private int _holding;            // which trigger is physically held: 0, Keyboard or Mouse
        private bool _pressStartedTake;  // the held press began the take (its release may stop/lock)
        private long _pressTime;
        private int _lastDownVk;
        private long _lastDownTime;

        public ShortcutConfig Config { get { return _config; } }
        public bool TakeActive { get { return _active; } }
        public bool TriggerHeld { get { return _holding != 0; } }

        public void Configure(ShortcutConfig config)
        {
            _config = config ?? new ShortcutConfig();
            _holding = 0;
            _pressStartedTake = false;
        }

        // Program reports the real take state (started from the tray, finished, failed).
        public void SetTakeActive(bool active)
        {
            _active = active;
            if (!active) _pressStartedTake = _menuOpen = false;
        }

        // Set by the hook: Esc then closes the menu, and only the next press cancels the take.
        public bool MenuOpen
        {
            get { return _menuOpen; }
            set { _menuOpen = value && _active; }
        }

        // Forget keys Windows says are no longer down (a key-up we never saw, e.g.
        // after Win+L or while the hook was dead). Swallowed keys are skipped: the
        // system never recorded them, so the async state cannot describe them.
        public void Reconcile(Func<int, bool> isDown, int exceptVk)
        {
            if (_heldCount == 0) return;
            // From 1: the held counters include low VKs such as VK_CANCEL (Ctrl+Break).
            for (int vk = 1; vk < 256; vk++)
            {
                if (!_held[vk] || vk == exceptVk || _swallowUp[vk] || isDown(vk)) continue;
                SetHeld(vk, false);
                if (_holding == Keyboard && !DictationStillHeld()) { _holding = 0; _pressStartedTake = false; }
            }
        }

        // For a session lock, unlock or resume, when key-ups were lost: forgets every key that is
        // not physically down, swallowed ones included, and finishes a trigger that is no longer
        // held the way its release would have (Hold and a long Hybrid press stop the take).
        // A swallowed key always reads as up, so never call this during ordinary input.
        // nowMs uses the hook's clock: the unsigned system tick count.
        public InputResult ForceReleaseAll(Func<int, bool> isDown, long nowMs)
        {
            InputResult result = new InputResult();
            for (int vk = 1; vk < 256; vk++)
            {
                if ((!_held[vk] && !_swallowUp[vk]) || isDown(vk)) continue;
                SetHeld(vk, false);
                _swallowUp[vk] = false;
            }
            // Mouse buttons are not tracked in _held, so a held side button is asked for directly.
            bool released = _holding == Keyboard ? !DictationStillHeld()
                : _holding == Mouse && !isDown(MouseTriggerKey());
            if (released) result.Action = Release(nowMs);
            return result;
        }

        private int MouseTriggerKey()
        {
            return _config.Mouse == MouseTrigger.XButton1 ? 0x05 : _config.Mouse == MouseTrigger.XButton2 ? 0x06 : 0;
        }

        private void SetHeld(int vk, bool down)
        {
            if (_held[vk] == down) return;
            _held[vk] = down;
            int delta = down ? 1 : -1;
            _heldCount += delta;
            if (ShortcutBinding.FamilyOf(vk) < 0) _heldNonModifierCount += delta;
        }

        public InputResult Feed(InputEvent e)
        {
            InputResult result = new InputResult();
            // Murmur's own injected keys (paste chord, mask key) never count.
            if (e.ExtraInfo == AutoPaste.InjectedTag) return result;
            int vk = Normalize(e.Vk);
            if (vk <= 0 || vk > 255) return result;
            // AltGr sends a synthetic Left Ctrl (scan code 0x21D) before Right Alt.
            if (vk == 0xA2 && (e.ScanCode & 0x200) != 0) return result;
            if (vk == 0x05 || vk == 0x06) return FeedMouse(vk, e);
            if (e.Down) return KeyDown(vk, e.TimeMs);
            return KeyUp(vk, e.TimeMs);
        }

        private InputResult KeyDown(int vk, long time)
        {
            InputResult result = new InputResult();
            bool repeat = _held[vk];
            SetHeld(vk, true);
            // AltGr fallback: a Left Ctrl immediately followed by Right Alt at the same time is synthetic.
            if (vk == 0xA5 && _lastDownVk == 0xA2 && _lastDownTime == time) SetHeld(0xA2, false);
            _lastDownVk = vk;
            _lastDownTime = time;
            if (repeat)
            {
                result.Swallow = _swallowUp[vk];
                return result;
            }
            if (vk == VkEscape && _active && _config.EscapeCancels)
            {
                if (_menuOpen)
                {
                    _menuOpen = false;
                    return result;
                }
                _active = false;
                _holding = 0;
                _pressStartedTake = false;
                _swallowUp[vk] = true;
                result.Swallow = true;
                result.Action = ShortcutAction.Cancel;
                return result;
            }
            ShortcutBinding dictation = _config.Dictation;
            // Another key during a young modifier-only start was a chord (Ctrl+C):
            // drop the take silently and let the key through. Older holds survive.
            if (_holding == Keyboard && _pressStartedTake && dictation.IsModifierOnly && !dictation.UsesModifierKey(vk))
            {
                if (time - _pressTime < ChordWindowMs)
                {
                    _holding = 0;
                    _pressStartedTake = false;
                    _active = false;
                    result.Action = ShortcutAction.Discard;
                }
                return result;
            }
            if (_holding != Keyboard && Matches(dictation, vk))
            {
                result.Action = Press(Keyboard, time);
                if (!dictation.IsModifierOnly) Swallow(vk, ref result);
                result.Mask = AnyModifierHeld();
                return result;
            }
            if (_holding == 0 && Matches(_config.PasteLast, vk)) return Extra(vk, ShortcutAction.PasteLast);
            if (_holding == 0 && Matches(_config.Meeting, vk)) return Extra(vk, ShortcutAction.Meeting);
            return result;
        }

        private InputResult KeyUp(int vk, long time)
        {
            InputResult result = new InputResult();
            SetHeld(vk, false);
            result.Swallow = _swallowUp[vk];
            _swallowUp[vk] = false;
            if (_holding == Keyboard && EndsDictation(vk)) result.Action = Release(time);
            return result;
        }

        private InputResult FeedMouse(int vk, InputEvent e)
        {
            InputResult result = new InputResult();
            if (vk != MouseTriggerKey()) return result;
            result.Swallow = true; // the side button belongs to Murmur (no browser Back)
            if (e.Down)
            {
                if (_holding == 0) result.Action = Press(Mouse, e.TimeMs);
            }
            else if (_holding == Mouse) result.Action = Release(e.TimeMs);
            return result;
        }

        private ShortcutAction Press(int source, long time)
        {
            _holding = source;
            _pressTime = time;
            if (!_active)
            {
                _active = true;
                _pressStartedTake = true;
                return ShortcutAction.Start;
            }
            // A press during a take stops it; its release does nothing. The take stays
            // "active" (Esc still cancels) until Program reports it finished.
            _pressStartedTake = false;
            return ShortcutAction.Stop;
        }

        private ShortcutAction Release(long time)
        {
            bool started = _pressStartedTake;
            _holding = 0;
            _pressStartedTake = false;
            if (!started || !_active) return ShortcutAction.None;
            switch (_config.Mode)
            {
                case ShortcutMode.Hold:
                    return ShortcutAction.Stop;
                case ShortcutMode.Hybrid:
                    return time - _pressTime < _config.HoldThresholdMs ? ShortcutAction.Lock : ShortcutAction.Stop;
                default:
                    return ShortcutAction.None;
            }
        }

        private InputResult Extra(int vk, ShortcutAction action)
        {
            InputResult result = new InputResult();
            result.Action = action;
            Swallow(vk, ref result);
            result.Mask = AnyModifierHeld();
            return result;
        }

        private void Swallow(int vk, ref InputResult result)
        {
            _swallowUp[vk] = true;
            result.Swallow = true;
        }

        // Key bindings fire on their main key; modifier-only bindings fire on one of
        // their own modifiers once the exact modifier set is down and nothing else is.
        private bool Matches(ShortcutBinding binding, int vk)
        {
            if (binding == null || binding.IsEmpty || !ModifiersMatch(binding)) return false;
            if (binding.Key != 0) return vk == binding.Key;
            if (!binding.UsesModifierKey(vk)) return false;
            return _heldNonModifierCount == 0;
        }

        private bool ModifiersMatch(ShortcutBinding binding)
        {
            for (int f = 0; f < 4; f++)
            {
                bool left = _held[ShortcutBinding.LeftKey(f)], right = _held[ShortcutBinding.RightKey(f)];
                switch (binding.Side(f))
                {
                    case ModifierSide.None: if (left || right) return false; break;
                    case ModifierSide.Either: if (!left && !right) return false; break;
                    case ModifierSide.Left: if (!left) return false; break;
                    case ModifierSide.Right: if (!right) return false; break;
                }
            }
            return true;
        }

        private bool EndsDictation(int vk)
        {
            ShortcutBinding dictation = _config.Dictation;
            if (dictation.Key != 0) return vk == dictation.Key;
            return dictation.UsesModifierKey(vk) && !DictationStillHeld();
        }

        private bool DictationStillHeld()
        {
            ShortcutBinding dictation = _config.Dictation;
            if (dictation.Key != 0) return _held[dictation.Key];
            for (int f = 0; f < 4; f++)
            {
                bool left = _held[ShortcutBinding.LeftKey(f)], right = _held[ShortcutBinding.RightKey(f)];
                switch (dictation.Side(f))
                {
                    case ModifierSide.Either: if (!left && !right) return false; break;
                    case ModifierSide.Left: if (!left) return false; break;
                    case ModifierSide.Right: if (!right) return false; break;
                }
            }
            return true;
        }

        private bool AnyModifierHeld()
        {
            for (int f = 0; f < 4; f++)
                if (_held[ShortcutBinding.LeftKey(f)] || _held[ShortcutBinding.RightKey(f)]) return true;
            return false;
        }

        // Generic modifier codes (from other apps' injected input) count as the left key.
        private static int Normalize(int vk)
        {
            switch (vk)
            {
                case 0x10: return 0xA0;
                case 0x11: return 0xA2;
                case 0x12: return 0xA4;
                default: return vk;
            }
        }
    }

    public enum ShortcutSource { Hook, HotKey }

    // RegisterHotKey stays registered beside the keyboard hook so shortcuts still work while an
    // elevated window has focus (UIPI hides input from a non-elevated hook). When the hook sees
    // the key it swallows it, so WM_HOTKEY should not fire too; if both ever report the same
    // action within the window, the second report from the other source is dropped.
    public sealed class ShortcutDeduper
    {
        public const int WindowMs = 300;
        private readonly long[] lastMs = new long[3];
        private readonly ShortcutSource[] lastSource = new ShortcutSource[3];
        private readonly bool[] seen = new bool[3];

        // Groups: 0 dictation (Start, Stop, Lock, Discard), 1 paste-last, 2 meeting. Others always pass.
        public bool Accept(ShortcutSource source, ShortcutAction action, long nowMs)
        {
            int group = Group(action);
            if (group < 0) return true;
            if (seen[group] && lastSource[group] != source && nowMs - lastMs[group] >= 0 && nowMs - lastMs[group] < WindowMs) return false;
            seen[group] = true;
            lastSource[group] = source;
            lastMs[group] = nowMs;
            return true;
        }

        private static int Group(ShortcutAction action)
        {
            switch (action)
            {
                case ShortcutAction.Start:
                case ShortcutAction.Stop:
                case ShortcutAction.Lock:
                case ShortcutAction.Discard:
                    return 0;
                case ShortcutAction.PasteLast:
                    return 1;
                case ShortcutAction.Meeting:
                    return 2;
                default:
                    return -1;
            }
        }
    }
}
