using System;
using System.Collections.Generic;
using System.Text;

namespace Murmur.App.Core
{
    public enum ShortcutMode { Toggle, Hold, Hybrid }

    public enum MouseTrigger { None, XButton1, XButton2 }

    // Either = left or right; Left/Right = that physical key.
    public enum ModifierSide { None, Either, Left, Right }

    // A shortcut: optional modifiers (Ctrl, Alt, Shift, Win, each side-agnostic
    // or sided) plus an optional main key. Key 0 = modifier-only (e.g. "RCtrl").
    // Serialized as "Ctrl+Alt+V", "RCtrl", "LWin+F9" or "None".
    public sealed class ShortcutBinding
    {
        public const int Ctrl = 0, Alt = 1, Shift = 2, Win = 3;
        private static readonly string[] FamilyNames = { "Ctrl", "Alt", "Shift", "Win" };
        // Left and right virtual keys per family, as a low-level hook reports them.
        private static readonly int[] LeftVk = { 0xA2, 0xA4, 0xA0, 0x5B };
        private static readonly int[] RightVk = { 0xA3, 0xA5, 0xA1, 0x5C };
        private static readonly Dictionary<string, int> NamedKeys = BuildNames();

        public static readonly ShortcutBinding None = new ShortcutBinding(new ModifierSide[4], 0);

        private readonly ModifierSide[] _sides;
        public readonly int Key;

        public ShortcutBinding(ModifierSide ctrl, ModifierSide alt, ModifierSide shift, ModifierSide win, int key)
            : this(new ModifierSide[] { ctrl, alt, shift, win }, key)
        {
        }

        private ShortcutBinding(ModifierSide[] sides, int key)
        {
            _sides = sides;
            Key = key;
        }

        public ModifierSide Side(int family) { return _sides[family]; }

        public bool IsEmpty
        {
            get { return Key == 0 && _sides[0] == ModifierSide.None && _sides[1] == ModifierSide.None && _sides[2] == ModifierSide.None && _sides[3] == ModifierSide.None; }
        }

        public bool IsModifierOnly { get { return Key == 0 && !IsEmpty; } }

        // Family index for a sided or generic modifier virtual key, else -1.
        public static int FamilyOf(int vk)
        {
            switch (vk)
            {
                case 0x11: case 0xA2: case 0xA3: return Ctrl;
                case 0x12: case 0xA4: case 0xA5: return Alt;
                case 0x10: case 0xA0: case 0xA1: return Shift;
                case 0x5B: case 0x5C: return Win;
                default: return -1;
            }
        }

        public static int LeftKey(int family) { return LeftVk[family]; }
        public static int RightKey(int family) { return RightVk[family]; }

        // True when vk is one of this binding's own modifiers (right family and side).
        public bool UsesModifierKey(int vk)
        {
            int family = FamilyOf(vk);
            if (family < 0) return false;
            ModifierSide side = _sides[family];
            if (side == ModifierSide.Either) return true;
            if (side == ModifierSide.Left) return vk == LeftVk[family];
            if (side == ModifierSide.Right) return vk == RightVk[family];
            return false;
        }

        // A main key Murmur may bind: not Esc (reserved for cancel), not a modifier, not a mouse button.
        public static bool IsBindableKey(int vk)
        {
            return vk > 0x07 && vk < 0xFF && vk != 0x1B && FamilyOf(vk) < 0;
        }

        // Dictation accepts modifier-only bindings; paste-last and meeting need a main key.
        public bool IsValidFor(bool allowModifierOnly)
        {
            if (IsEmpty) return false;
            if (Key == 0) return allowModifierOnly;
            return IsBindableKey(Key);
        }

        public static bool TryParse(string text, out ShortcutBinding binding)
        {
            binding = null;
            if (text == null) return false;
            string trimmed = text.Trim();
            if (string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase))
            {
                binding = None;
                return true;
            }
            if (trimmed.Length == 0) return false;
            ModifierSide[] sides = new ModifierSide[4];
            int key = 0;
            string[] tokens = trimmed.Split('+');
            for (int i = 0; i < tokens.Length; i++)
            {
                string token = tokens[i].Trim();
                if (token.Length == 0) return false;
                int family;
                ModifierSide side;
                if (TryModifier(token, out family, out side))
                {
                    if (sides[family] != ModifierSide.None) return false;
                    sides[family] = side;
                    continue;
                }
                int vk;
                if (key != 0 || !TryKey(token, out vk) || !IsBindableKey(vk)) return false;
                key = vk;
            }
            binding = new ShortcutBinding(sides, key);
            return true;
        }

        public static ShortcutBinding Parse(string text)
        {
            ShortcutBinding binding;
            if (!TryParse(text, out binding)) throw new FormatException("Not a shortcut: " + text);
            return binding;
        }

        // Settings form: "Ctrl+Alt+V", "RCtrl", "None".
        public override string ToString()
        {
            if (IsEmpty) return "None";
            StringBuilder text = new StringBuilder();
            for (int f = 0; f < 4; f++)
            {
                if (_sides[f] == ModifierSide.None) continue;
                if (text.Length > 0) text.Append('+');
                if (_sides[f] == ModifierSide.Left) text.Append('L');
                else if (_sides[f] == ModifierSide.Right) text.Append('R');
                text.Append(FamilyNames[f]);
            }
            if (Key != 0)
            {
                if (text.Length > 0) text.Append('+');
                text.Append(KeyName(Key));
            }
            return text.ToString();
        }

        // Display form: "Ctrl+Space", "Right Ctrl".
        public string Label
        {
            get
            {
                if (IsEmpty) return "None";
                List<string> parts = new List<string>();
                for (int f = 0; f < 4; f++)
                {
                    if (_sides[f] == ModifierSide.Left) parts.Add("Left " + FamilyNames[f]);
                    else if (_sides[f] == ModifierSide.Right) parts.Add("Right " + FamilyNames[f]);
                    else if (_sides[f] == ModifierSide.Either) parts.Add(FamilyNames[f]);
                }
                if (Key != 0) parts.Add(KeyName(Key));
                return string.Join("+", parts.ToArray());
            }
        }

        // Two bindings conflict when one key state can trigger both: same main key
        // and, per family, equal sides or one side-agnostic against any side.
        public static bool Conflicts(ShortcutBinding a, ShortcutBinding b)
        {
            if (a == null || b == null || a.IsEmpty || b.IsEmpty || a.Key != b.Key) return false;
            for (int f = 0; f < 4; f++)
            {
                ModifierSide x = a._sides[f], y = b._sides[f];
                if (x == y) continue;
                if (x == ModifierSide.None || y == ModifierSide.None) return false;
                if (x != ModifierSide.Either && y != ModifierSide.Either) return false;
            }
            return true;
        }

        // RegisterHotKey form (MOD_ALT 1, MOD_CONTROL 2, MOD_SHIFT 4, MOD_WIN 8). Sides
        // are approximated as either side; modifier-only bindings cannot be registered.
        public bool TryDescribeHotKey(out uint modifiers, out uint key)
        {
            modifiers = 0;
            key = 0;
            if (Key == 0 || !IsBindableKey(Key)) return false;
            if (_sides[Ctrl] != ModifierSide.None) modifiers |= 0x0002;
            if (_sides[Alt] != ModifierSide.None) modifiers |= 0x0001;
            if (_sides[Shift] != ModifierSide.None) modifiers |= 0x0004;
            if (_sides[Win] != ModifierSide.None) modifiers |= 0x0008;
            key = (uint)Key;
            return true;
        }

        public static ShortcutBinding FromChoice(HotkeyChoice choice)
        {
            return Parse(GlobalHotkeys.Label(choice));
        }

        public static bool TryGetChoice(ShortcutBinding binding, out HotkeyChoice choice)
        {
            foreach (HotkeyChoice candidate in (HotkeyChoice[])Enum.GetValues(typeof(HotkeyChoice)))
            {
                if (FromChoice(candidate).Equals(binding))
                {
                    choice = candidate;
                    return true;
                }
            }
            choice = HotkeyChoice.CtrlSpace;
            return false;
        }

        public override bool Equals(object obj)
        {
            ShortcutBinding other = obj as ShortcutBinding;
            if (other == null || other.Key != Key) return false;
            for (int f = 0; f < 4; f++) if (other._sides[f] != _sides[f]) return false;
            return true;
        }

        public override int GetHashCode()
        {
            return Key ^ ((int)_sides[0] << 8) ^ ((int)_sides[1] << 11) ^ ((int)_sides[2] << 14) ^ ((int)_sides[3] << 17);
        }

        private static bool TryModifier(string token, out int family, out ModifierSide side)
        {
            string t = token.ToUpperInvariant();
            side = ModifierSide.Either;
            if (t.StartsWith("LEFT")) { side = ModifierSide.Left; t = t.Substring(4).Trim(); }
            else if (t.StartsWith("RIGHT")) { side = ModifierSide.Right; t = t.Substring(5).Trim(); }
            else if (t.Length > 1 && t[0] == 'L' && FamilyIndex(t.Substring(1)) >= 0) { side = ModifierSide.Left; t = t.Substring(1); }
            else if (t.Length > 1 && t[0] == 'R' && FamilyIndex(t.Substring(1)) >= 0) { side = ModifierSide.Right; t = t.Substring(1); }
            family = FamilyIndex(t);
            return family >= 0;
        }

        private static int FamilyIndex(string upper)
        {
            switch (upper)
            {
                case "CTRL": case "CONTROL": return Ctrl;
                case "ALT": return Alt;
                case "SHIFT": return Shift;
                case "WIN": case "WINDOWS": return Win;
                default: return -1;
            }
        }

        private static bool TryKey(string token, out int vk)
        {
            if (NamedKeys.TryGetValue(token.ToUpperInvariant(), out vk)) return true;
            vk = 0;
            // Any other key as "VK" plus two hex digits, e.g. "VKBA".
            if (token.Length == 4 && token.StartsWith("VK", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(token.Substring(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out vk);
            return false;
        }

        private static string KeyName(int vk)
        {
            foreach (KeyValuePair<string, int> pair in NamedKeys)
                if (pair.Value == vk) return Pretty(pair.Key);
            return "VK" + vk.ToString("X2");
        }

        private static string Pretty(string upper)
        {
            switch (upper)
            {
                case "PAGEUP": return "PageUp";
                case "PAGEDOWN": return "PageDown";
                case "CAPSLOCK": return "CapsLock";
                case "PRINTSCREEN": return "PrintScreen";
                case "SCROLLLOCK": return "ScrollLock";
            }
            if (upper.Length == 1 || (upper[0] == 'F' && upper.Length <= 3 && char.IsDigit(upper[1]))) return upper;
            if (upper.StartsWith("NUM")) return "Num" + upper.Substring(3);
            return upper.Substring(0, 1) + upper.Substring(1).ToLowerInvariant();
        }

        private static Dictionary<string, int> BuildNames()
        {
            Dictionary<string, int> names = new Dictionary<string, int>();
            names["SPACE"] = 0x20; names["TAB"] = 0x09; names["ENTER"] = 0x0D; names["BACKSPACE"] = 0x08;
            names["INSERT"] = 0x2D; names["DELETE"] = 0x2E; names["HOME"] = 0x24; names["END"] = 0x23;
            names["PAGEUP"] = 0x21; names["PAGEDOWN"] = 0x22; names["UP"] = 0x26; names["DOWN"] = 0x28;
            names["LEFT"] = 0x25; names["RIGHT"] = 0x27; names["CAPSLOCK"] = 0x14; names["PAUSE"] = 0x13;
            names["PRINTSCREEN"] = 0x2C; names["SCROLLLOCK"] = 0x91; names["APPS"] = 0x5D;
            for (char c = 'A'; c <= 'Z'; c++) names[c.ToString()] = c;
            for (char c = '0'; c <= '9'; c++) names[c.ToString()] = c;
            for (int i = 1; i <= 24; i++) names["F" + i] = 0x6F + i;
            for (int i = 0; i <= 9; i++) names["NUM" + i] = 0x60 + i;
            return names;
        }
    }

    // Everything the shortcut state machine needs, built from settings.
    public sealed class ShortcutConfig
    {
        public ShortcutBinding Dictation = ShortcutBinding.Parse("Ctrl+Space");
        public ShortcutBinding PasteLast = ShortcutBinding.None;
        public ShortcutBinding Meeting = ShortcutBinding.None;
        public ShortcutMode Mode = ShortcutMode.Toggle;
        public int HoldThresholdMs = 300;
        public MouseTrigger Mouse = MouseTrigger.None;
        public bool EscapeCancels = true;

        public static ShortcutConfig From(AppSettings settings)
        {
            ShortcutConfig config = new ShortcutConfig();
            config.Dictation = settings.DictationShortcut;
            config.PasteLast = settings.PasteLastShortcut;
            config.Meeting = settings.MeetingShortcut;
            config.Mode = settings.ShortcutMode;
            config.HoldThresholdMs = settings.HoldThresholdMs;
            config.Mouse = settings.MouseTrigger;
            config.EscapeCancels = settings.EscapeCancels;
            return config;
        }
    }
}
