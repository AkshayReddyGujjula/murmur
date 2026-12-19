using System;
using System.Threading;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App
{
    internal sealed partial class TrayApp
    {
        private const int MicNameLength = 30;
        private FrontWindow _front;
        private string _micName;       // last known name of the microphone Murmur records from, or null
        private int _micNameReading;   // 1 while a read runs

        private void StartFrontWindow()
        {
            _front = new FrontWindow(RefreshMicName); // on the way to the tray icon, so the menu opens with a fresh name
            if (!_front.Start()) _log.Info("Windows does not report window changes; Paste last dictation in the tray menu only copies.");
        }

        private void StopFrontWindow()
        {
            if (_front != null) { _front.Dispose(); _front = null; }
        }

        // Asking Windows can take seconds, so it happens on a pool thread and the menu shows the last answer.
        private void RefreshMicName()
        {
            if (_disposed || Interlocked.Exchange(ref _micNameReading, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    bool missing, handsFree;
                    string name = Murmur.App.Setup.MicDevice.DefaultCapture(out missing, out handsFree);
                    if (missing || !String.IsNullOrEmpty(name)) Volatile.Write(ref _micName, missing ? null : name); // no answer: keep the last name
                }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref _micNameReading, 0); }
            });
        }

        // Null without a known microphone: the menu then has no such line.
        internal static string MicHeader(string name)
        {
            name = name == null ? "" : name.Trim();
            if (name.Length == 0) return null;
            return "Microphone: " + (name.Length <= MicNameLength ? name : name.Substring(0, MicNameLength - 1).TrimEnd() + "\u2026");
        }

        private bool MenuStartsTake { get { return (_takeId == 0 || _stopping) && !_queuedByCap; } }

        private TrayItem DictationItem()
        {
            if (!MenuStartsTake) return Item("Stop dictation", OnHotkey);
            return Item("Start dictation", delegate { Post(StartFromMenu); }); // once the menu has closed
        }

        // The menu took the focus. Without the user's window back in front, the take would belong to the
        // taskbar: no live typing, and the text would be pasted nowhere.
        private void StartFromMenu()
        {
            string why;
            if (MenuStartsTake && _front != null && !_front.TryBringBack(_settings.RestoreMinimizedTarget, out why))
                _log.Info("Dictation started from the menu without a window to go back to: " + why);
            OnHotkey();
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
