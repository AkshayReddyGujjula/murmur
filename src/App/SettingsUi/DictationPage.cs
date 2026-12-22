using System;
using System.Windows.Controls;
using Murmur.App.Core;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // Shortcuts, live typing, pasting, the recording pill and how the text is written.
    internal sealed class DictationPage : Page
    {
        private static readonly string[] Presets = { "Ctrl+Space", "Ctrl+Shift+Space", "Ctrl+Alt+Space", "Alt+Shift+Space", "RCtrl", "RAlt" };
        private readonly NumberBox hold;
        private readonly CheckBox fix, back, minimised, enter;
        private readonly ComboBox into;

        internal DictationPage(SettingsWindow host) : base(host)
        {
            Group("Shortcuts", "shortcuts");
            ShortcutBox shortcut = Shortcut("dictation-shortcut", false, delegate(AppSettings s) { return s.DictationShortcut; }, delegate(AppSettings s, ShortcutBinding keys) { s.DictationShortcut = keys; });
            TextBlock clash = null;
            ComboBox preset = Choice("shortcut-preset", delegate
            {
                foreach (string name in Presets) if (ShortcutBinding.Parse(name).Equals(Store.Current.DictationShortcut)) return name;
                return "Custom";
            }, delegate(string name)
            {
                if (name != "Custom") { SaveShortcut(delegate(AppSettings s) { s.DictationShortcut = ShortcutBinding.Parse(name); }, clash); return; }
                Reload();
                Host.FocusSoon(shortcut);
            });
            clash = Below(preset, "Err");
            Choice("shortcut-mode", delegate(AppSettings s) { return s.ShortcutMode.ToString(); }, delegate(AppSettings s, string value) { s.ShortcutMode = Read<ShortcutMode>(value); }, 290).SelectionChanged += delegate { ShowState(); };
            hold = Number("hold-threshold", 100, 1000, 50, delegate(AppSettings s) { return s.HoldThresholdMs; }, delegate(AppSettings s, int value) { s.HoldThresholdMs = value; });
            Choice("mouse-side-button", delegate(AppSettings s) { return s.MouseTrigger.ToString(); }, delegate(AppSettings s, string value) { s.MouseTrigger = Read<MouseTrigger>(value); });
            Switch("escape-cancels", delegate(AppSettings s) { return s.EscapeCancels; }, delegate(AppSettings s, bool on) { s.EscapeCancels = on; });
            Shortcut("paste-last-shortcut", true, delegate(AppSettings s) { return s.PasteLastShortcut; }, delegate(AppSettings s, ShortcutBinding keys) { s.PasteLastShortcut = keys; });
            Shortcut("meeting-shortcut", true, delegate(AppSettings s) { return s.MeetingShortcut; }, delegate(AppSettings s, ShortcutBinding keys) { s.MeetingShortcut = keys; });

            Group("Live typing", "live");
            Choice("live-preview", delegate(AppSettings s) { return s.LivePreview.ToString(); }, delegate(AppSettings s, string value) { s.LivePreview = Read<LivePreviewMode>(value); }).SelectionChanged += delegate { ShowState(); };
            fix = Switch("live-fix-in-place", delegate(AppSettings s) { return s.LiveSpeculativeTyping; }, delegate(AppSettings s, bool on) { s.LiveSpeculativeTyping = on; });

            Group("Pasting", "pasting");
            CheckBox paste = Switch("auto-paste", delegate(AppSettings s) { return s.AutoPaste; }, delegate(AppSettings s, bool on) { s.AutoPaste = on; });
            Make.OnSwitched(paste, ShowState);
            into = Choice("paste-when-switching", delegate(AppSettings s) { return s.PasteInto.ToString(); }, delegate(AppSettings s, string value) { s.PasteInto = Read<PasteDestination>(value); });
            into.SelectionChanged += delegate { ShowState(); };
            back = Switch("return-to-window", delegate(AppSettings s) { return s.ReturnToPreviousWindow; }, delegate(AppSettings s, bool on) { s.ReturnToPreviousWindow = on; });
            minimised = Switch("restore-minimised-window", delegate(AppSettings s) { return s.RestoreMinimizedTarget; }, delegate(AppSettings s, bool on) { s.RestoreMinimizedTarget = on; });
            enter = Switch("press-enter-after-paste", delegate(AppSettings s) { return s.SendEnterAfterPaste; }, delegate(AppSettings s, bool on) { s.SendEnterAfterPaste = on; });
            Switch("restore-clipboard", delegate(AppSettings s) { return s.RestoreClipboardAfterPaste; }, delegate(AppSettings s, bool on) { s.RestoreClipboardAfterPaste = on; });
            Switch("private-clipboard", delegate(AppSettings s) { return s.PrivateClipboard; }, delegate(AppSettings s, bool on) { s.PrivateClipboard = on; });

            Group("Recording pill", "pill");
            Choice("pill-position", delegate(AppSettings s) { return s.Placement.ToString(); }, delegate(AppSettings s, string value) { s.Placement = Read<OverlayPlacement>(value); });
            Switch("pill-alerts", delegate(AppSettings s) { return s.PillAlerts; }, delegate(AppSettings s, bool on) { s.PillAlerts = on; });

            Group("Writing and punctuation", "writing");
            Choice("punctuation-mode", delegate(AppSettings s) { return s.PunctuationMode.ToString(); }, delegate(AppSettings s, string value) { s.PunctuationMode = Read<PunctuationMode>(value); }, 290);
            Switch("smart-spacing", delegate(AppSettings s) { return s.CaretAwareInsertion; }, delegate(AppSettings s, bool on) { s.CaretAwareInsertion = on; });
            RuleSwitch("verbatim-mode", delegate(TextRules r) { return r.Verbatim; }, delegate(TextRules r, bool on) { r.Verbatim = on; });
            RuleSwitch("remove-fillers", delegate(TextRules r) { return r.RemoveFillers; }, delegate(TextRules r, bool on) { r.RemoveFillers = on; });
            RuleSwitch("format-technical-text", delegate(TextRules r) { return r.FormatTechnicalText; }, delegate(TextRules r, bool on) { r.FormatTechnicalText = on; });
        }

        internal override void Reload() { base.Reload(); ShowState(); }

        // Settings that count only together with another one.
        private void ShowState()
        {
            if (Loading || enter == null) return;
            AppSettings s = Store.Current;
            bool original = s.AutoPaste && s.PasteInto == PasteDestination.OriginalWindow;
            Enable(hold, s.ShortcutMode != ShortcutMode.Toggle);
            Enable(fix, s.LivePreview == LivePreviewMode.TypeLive || s.LivePreview == LivePreviewMode.Both);
            Enable(into, s.AutoPaste);
            Enable(enter, s.AutoPaste);
            Enable(back, original);
            Enable(minimised, original);
        }
    }
}
