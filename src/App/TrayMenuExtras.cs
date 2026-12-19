using System;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App
{
    internal sealed partial class TrayApp
    {
        private FrontWindow _front;

        private void StartFrontWindow()
        {
            _front = new FrontWindow();
            if (!_front.Start()) _log.Info("Windows does not report window changes; Paste last dictation in the tray menu only copies.");
        }

        private void StopFrontWindow()
        {
            if (_front != null) { _front.Dispose(); _front = null; }
        }

        private TrayItem PasteLastItem()
        {
            string shortcut = _settings.PasteLastShortcut.IsEmpty ? "" : "   " + _settings.PasteLastShortcut.Label;
            TrayItem item = Item("Paste last dictation" + shortcut, delegate { Post(PasteLastFromMenu); }); // once the menu has closed
            // The first, hidden menu build must not decrypt the history (see Recent).
            bool ready = !_settings.KeepHistory || _tray != null || _history != null;
            item.Enabled = _takeId == 0 && !_overlayFailed && ready && !String.IsNullOrEmpty(PasteLastText());
            return item;
        }

        // The menu took the focus, so the window the user came from is brought back first. From there it
        // is the shortcut's own paste with all its checks. Without that window the text is only copied.
        private void PasteLastFromMenu()
        {
            if (_disposed || _takeId != 0 || _overlayFailed) return;
            string why = "no window was in front.";
            if (_front != null && _front.TryBringBack(_settings.RestoreMinimizedTarget, out why)) { PasteLast(); return; }
            string text = PasteLastText();
            if (String.IsNullOrEmpty(text)) { PasteLast(); return; } // says there is nothing to paste
            _log.Info("Paste last from the menu only copied: " + why);
            CancelPendingPaste();
            string error;
            bool copied = ClipboardWriter.TrySetText(text, _settings.PrivateClipboard, out error);
            _lastResultNotice = copied ? "Copied - press Ctrl+V to paste" : "Couldn't copy - open Recent to try again";
            _overlay.ShowResult(copied, _lastResultNotice);
        }
    }
}
