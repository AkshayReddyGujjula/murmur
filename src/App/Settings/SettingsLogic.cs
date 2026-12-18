using System;
using System.Collections.Generic;
using System.Text;
using Murmur.App.Core;

namespace Murmur.App.Settings
{
    // What the tray must re-apply after the settings window saved. Settings it reads live
    // (paste options, idle minutes, private clipboard) need no action beyond the reload.
    [Flags]
    internal enum SettingsChange
    {
        None = 0,
        Shortcuts = 1,      // hook configuration or RegisterHotKey fallback
        Engine = 2,         // Claude lifetime mode
        Overlay = 4,        // overlay placement
        KeepHistory = 8,    // history on/off (off clears and deletes the file)
        HistoryLimit = 16,  // trim the in-memory history
        Paste = 32,         // auto paste or destination: cancel a pending paste
        Models = 64,        // models folder: reconfigure the local engine
        Local = 128,        // transcriber or local engine options: reconfigure, apply Claude lifetime
        Meetings = 256,     // meetings directory, retention, echo dedup, meeting detection
        Backups = 512       // dictation backup policy or retention days
    }

    internal static class SettingsDiff
    {
        public static SettingsChange Compare(AppSettings before, AppSettings after)
        {
            if (before == null || after == null) throw new ArgumentNullException(before == null ? "before" : "after");
            SettingsChange change = SettingsChange.None;
            if (!Equals(before.DictationShortcut, after.DictationShortcut) || before.ShortcutMode != after.ShortcutMode
                || before.HoldThresholdMs != after.HoldThresholdMs || !Equals(before.PasteLastShortcut, after.PasteLastShortcut)
                || !Equals(before.MeetingShortcut, after.MeetingShortcut) || before.MouseTrigger != after.MouseTrigger
                || before.EscapeCancels != after.EscapeCancels)
                change |= SettingsChange.Shortcuts;
            if (before.Engine != after.Engine) change |= SettingsChange.Engine;
            if (before.Placement != after.Placement) change |= SettingsChange.Overlay;
            if (before.KeepHistory != after.KeepHistory) change |= SettingsChange.KeepHistory;
            if (before.HistoryLimit != after.HistoryLimit) change |= SettingsChange.HistoryLimit;
            if (before.AutoPaste != after.AutoPaste || before.PasteInto != after.PasteInto) change |= SettingsChange.Paste;
            if (!String.Equals(before.ModelsDirectory, after.ModelsDirectory, StringComparison.OrdinalIgnoreCase)) change |= SettingsChange.Models;
            if (before.Transcriber != after.Transcriber || before.ClaudeOptIn != after.ClaudeOptIn || before.LocalBackend != after.LocalBackend || before.LocalStyle != after.LocalStyle
                || before.LocalIdleMinutes != after.LocalIdleMinutes
                || before.LocalModelMode != after.LocalModelMode
                || before.LivePreview != after.LivePreview
                || before.LiveSpeculativeTyping != after.LiveSpeculativeTyping
                || !String.Equals(before.LocalModelId, after.LocalModelId, StringComparison.OrdinalIgnoreCase)
                || !String.Equals(before.RuntimeDirectory, after.RuntimeDirectory, StringComparison.OrdinalIgnoreCase))
                change |= SettingsChange.Local;
            if (!String.Equals(before.MeetingsDirectory, after.MeetingsDirectory, StringComparison.OrdinalIgnoreCase)
                || before.MeetingAudioRetentionDays != after.MeetingAudioRetentionDays
                || before.MeetingEchoDedup != after.MeetingEchoDedup
                || before.MeetingDetection != after.MeetingDetection
                || !String.Equals(before.MeetingDetectionOffApps, after.MeetingDetectionOffApps, StringComparison.Ordinal)
                || before.MeetingSpeakerLabels != after.MeetingSpeakerLabels)
                change |= SettingsChange.Meetings;
            if (before.TakeBackupPolicy != after.TakeBackupPolicy
                || before.TakeBackupRetentionDays != after.TakeBackupRetentionDays)
                change |= SettingsChange.Backups;
            return change;
        }
    }

    internal static class ShortcutValidation
    {
        // Null when the three shortcuts can be saved as they are; otherwise a one-line message.
        // AppSettings.NormalizeShortcuts would silently repair them, so the window checks first.
        public static string Check(ShortcutBinding dictation, ShortcutBinding pasteLast, ShortcutBinding meeting)
        {
            if (dictation == null || dictation.IsEmpty) return "Dictation needs a shortcut.";
            if (!dictation.IsValidFor(true)) return dictation.Label + " can't be used for dictation.";
            if (pasteLast != null && !pasteLast.IsEmpty && !pasteLast.IsValidFor(false))
                return "Paste last needs a key with the modifiers, for example Ctrl+Alt+V.";
            if (meeting != null && !meeting.IsEmpty && !meeting.IsValidFor(false))
                return "Meeting needs a key with the modifiers, for example Ctrl+Alt+M.";
            if (ShortcutBinding.Conflicts(dictation, pasteLast)) return pasteLast.Label + " is already the dictation shortcut.";
            if (ShortcutBinding.Conflicts(dictation, meeting)) return meeting.Label + " is already the dictation shortcut.";
            if (ShortcutBinding.Conflicts(pasteLast, meeting)) return meeting.Label + " is already the paste-last shortcut.";
            return null;
        }
    }

    internal enum RecorderOutcome { Pending, Recorded, Cancelled, Cleared }

    // Turns the key events a focused window sees into a binding. A main key completes a chord
    // with side-agnostic modifiers ("Ctrl+Space"); releasing modifiers pressed alone records
    // them with their sides ("RCtrl"). Esc cancels; Backspace on its own clears.
    internal sealed class ShortcutRecorder
    {
        private const int VkBack = 0x08, VkEscape = 0x1B;
        private readonly bool[] _down = new bool[256];
        private readonly bool[] _pressed = new bool[256];   // modifiers seen since the last reset

        public ShortcutBinding Result { get; private set; }

        public void Reset()
        {
            Array.Clear(_down, 0, _down.Length);
            Array.Clear(_pressed, 0, _pressed.Length);
            Result = null;
        }

        // WM_KEYDOWN reports generic Shift/Ctrl/Alt; the extended flag (Ctrl, Alt) or the scan
        // code (Shift, 0x36 = right) gives the side.
        public static int Sided(int vk, bool extended, int scanCode)
        {
            switch (vk)
            {
                case 0x10: return scanCode == 0x36 ? 0xA1 : 0xA0;
                case 0x11: return extended ? 0xA3 : 0xA2;
                case 0x12: return extended ? 0xA5 : 0xA4;
                default: return vk;
            }
        }

        public RecorderOutcome KeyDown(int vk, bool extended, int scanCode)
        {
            int key = Sided(vk, extended, scanCode);
            if (key <= 0 || key > 255) return RecorderOutcome.Pending;
            if (ShortcutBinding.FamilyOf(key) >= 0)
            {
                _down[key] = true;
                _pressed[key] = true;
                return RecorderOutcome.Pending;
            }
            if (key == VkEscape) { Reset(); return RecorderOutcome.Cancelled; }
            if (key == VkBack && !AnyDown()) { Reset(); return RecorderOutcome.Cleared; }
            if (!ShortcutBinding.IsBindableKey(key)) return RecorderOutcome.Pending;
            ModifierSide[] sides = new ModifierSide[4];
            for (int f = 0; f < 4; f++)
                if (_down[ShortcutBinding.LeftKey(f)] || _down[ShortcutBinding.RightKey(f)]) sides[f] = ModifierSide.Either;
            Finish(new ShortcutBinding(sides[0], sides[1], sides[2], sides[3], key));
            return RecorderOutcome.Recorded;
        }

        public RecorderOutcome KeyUp(int vk, bool extended, int scanCode)
        {
            int key = Sided(vk, extended, scanCode);
            if (key <= 0 || key > 255 || ShortcutBinding.FamilyOf(key) < 0) return RecorderOutcome.Pending;
            _down[key] = false;
            if (AnyDown()) return RecorderOutcome.Pending;
            ModifierSide[] sides = new ModifierSide[4];
            bool any = false;
            for (int f = 0; f < 4; f++)
            {
                bool left = _pressed[ShortcutBinding.LeftKey(f)], right = _pressed[ShortcutBinding.RightKey(f)];
                sides[f] = left && right ? ModifierSide.Either : left ? ModifierSide.Left : right ? ModifierSide.Right : ModifierSide.None;
                any |= left || right;
            }
            if (!any) return RecorderOutcome.Pending;
            Finish(new ShortcutBinding(sides[0], sides[1], sides[2], sides[3], 0));
            return RecorderOutcome.Recorded;
        }

        private void Finish(ShortcutBinding binding)
        {
            Reset();
            Result = binding;
        }

        private bool AnyDown()
        {
            for (int f = 0; f < 4; f++)
                if (_down[ShortcutBinding.LeftKey(f)] || _down[ShortcutBinding.RightKey(f)]) return true;
            return false;
        }
    }

    // Vocabulary CSV: one term per line, "Term,SoundsLike1|SoundsLike2", RFC 4180 quoting.
    internal static class VocabularyCsv
    {
        public const string Header = "Term,SoundsLike";

        public static string Export(IEnumerable<VocabularyRule> rules)
        {
            StringBuilder csv = new StringBuilder();
            csv.Append(Header).Append("\r\n");
            foreach (VocabularyRule rule in rules)
            {
                if (rule == null || String.IsNullOrWhiteSpace(rule.Term)) continue;
                string aliases = rule.SoundsLike == null ? "" : String.Join("|", rule.SoundsLike);
                csv.Append(Quote(rule.Term)).Append(',').Append(Quote(aliases)).Append("\r\n");
            }
            return csv.ToString();
        }

        public static List<VocabularyRule> Import(string text)
        {
            List<VocabularyRule> rules = new List<VocabularyRule>();
            List<List<string>> records = Parse(text ?? "");
            for (int i = 0; i < records.Count; i++)
            {
                List<string> fields = records[i];
                string term = fields.Count > 0 ? fields[0].Trim() : "";
                if (term.Length == 0) continue;
                if (i == 0 && String.Equals(term, "Term", StringComparison.OrdinalIgnoreCase)) continue;
                List<string> aliases = new List<string>();
                if (fields.Count > 1)
                    foreach (string alias in fields[1].Split('|'))
                        if (alias.Trim().Length > 0) aliases.Add(alias.Trim());
                VocabularyRule rule = new VocabularyRule();
                rule.Term = term;
                rule.SoundsLike = aliases.ToArray();
                rules.Add(rule);
            }
            return rules;
        }

        private static string Quote(string value)
        {
            if (value.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) < 0 && value.Trim() == value) return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static List<List<string>> Parse(string text)
        {
            List<List<string>> records = new List<List<string>>();
            List<string> fields = new List<string>();
            StringBuilder field = new StringBuilder();
            bool quoted = false, any = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else field.Append(c);
                    continue;
                }
                if (c == '"') { quoted = true; any = true; }
                else if (c == ',') { fields.Add(field.ToString()); field.Length = 0; any = true; }
                else if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    if (any || field.Length > 0) { fields.Add(field.ToString()); records.Add(fields); }
                    fields = new List<string>();
                    field.Length = 0;
                    any = false;
                }
                else if (c != '﻿' || i != 0) { field.Append(c); any = true; }
            }
            if (any || field.Length > 0) { fields.Add(field.ToString()); records.Add(fields); }
            return records;
        }
    }
}
