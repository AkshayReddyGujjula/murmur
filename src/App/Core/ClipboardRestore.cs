using System;
using System.Diagnostics;
using System.Windows.Forms;

namespace Murmur.App.Core
{
    // Lifetime of the snapshot and settle timer on the tray's STA thread.
    internal sealed class ClipboardRestore : IDisposable
    {
        // Slow targets can read the clipboard more than a second after Ctrl+V.
        internal const int SettleMilliseconds = 1800;
        private const int RetryMilliseconds = 500;
        private ClipboardSnapshot snapshot;
        private uint sequence;
        private Guid marker;
        private IntPtr owner;
        private Timer timer;

        // Test seam: takes the text instead of the real clipboard.
        internal static Func<string, bool> WriteOverride { get; set; }

        internal bool TryWrite(string text, bool privateClipboard, bool restoreEnabled, PasteRoute? route,
            IntPtr window, AppLog log, out Guid writtenMarker, out uint writtenSequence, out string error)
        {
            writtenSequence = 0;
            if (WriteOverride != null)
            {
                writtenMarker = Guid.NewGuid();
                error = "test";
                return WriteOverride(text);
            }
            bool written;
            ClipboardSnapshot next = null;
            if (restoreEnabled && route == PasteRoute.Inject)
            {
                // A second successful paste can start while the first is settling. Carry
                // the original snapshot through if the clipboard still holds that write.
                ClipboardSnapshot previous = timer == null ? null : snapshot;
                bool capped, timedOut;
                written = ClipboardWriter.TrySetTextForPaste(text, privateClipboard, window, previous, sequence,
                    out next, out capped, out timedOut, out writtenMarker, out writtenSequence, out error);
                if (capped) Log(log, "Clipboard restore skipped: the previous clipboard exceeded 64 MB.");
                else if (timedOut) Log(log, "Clipboard restore skipped: the previous clipboard took too long to copy or holds only formats that can't be kept.");
            }
            else
            {
                written = ClipboardWriter.TrySetText(text, privateClipboard, out writtenMarker, out error);
                if (written) writtenSequence = ClipboardWriter.GetClipboardSequenceNumber();
            }

            if (!written) return false;
            if (next == snapshot) snapshot = null; // transfer ownership to this delivery
            Clear();
            snapshot = next;
            sequence = writtenSequence;
            marker = writtenMarker;
            owner = window;
            if (sequence == 0 || (snapshot != null && ClipboardWriter.GetClipboardOwner() != owner)) Clear();
            return true;
        }

        internal void FinishPaste(PasteProgress progress, AppLog log)
        {
            if (snapshot == null || timer != null || progress == PasteProgress.WaitingForKeys) return;
            if (progress != PasteProgress.Sent)
            {
                Clear(); // the user still needs the transcript for a manual paste
                return;
            }

            Stopwatch elapsed = Stopwatch.StartNew();
            timer = new Timer { Interval = SettleMilliseconds };
            timer.Tick += delegate
            {
                // Reading the sequence under the clipboard lock closes the race between
                // checking and replacing the clipboard. A reader holding it gets more time.
                if (!ClipboardWriter.OpenClipboard(owner))
                {
                    if (elapsed.ElapsedMilliseconds < SettleMilliseconds + RetryMilliseconds)
                    {
                        timer.Interval = 25;
                        return;
                    }
                    Log(log, "Clipboard restore skipped: the clipboard stayed busy.");
                    Clear();
                    return;
                }
                try
                {
                    if (ClipboardWriter.GetClipboardOwner() != owner || ClipboardWriter.GetClipboardSequenceNumber() != sequence
                        || !ClipboardWriter.HasMarkerOpen(marker)
                        || ClipboardWriter.GetClipboardSequenceNumber() != sequence) return;
                    if (!ClipboardSnapshot.EmptyClipboard() || !snapshot.PublishOpen())
                        Log(log, "Couldn't restore the previous clipboard.");
                }
                finally
                {
                    ClipboardWriter.CloseClipboard();
                    Clear();
                }
            };
            timer.Start();
        }

        // Cancellation of a paste or Enter timer must not cancel a paste already sent.
        internal void CancelUnsent()
        {
            if (timer == null) Clear();
        }

        public void Dispose()
        {
            Clear();
        }

        private void Clear()
        {
            if (timer != null) { timer.Stop(); timer.Dispose(); timer = null; }
            if (snapshot != null) { snapshot.Dispose(); snapshot = null; }
            sequence = 0;
            marker = Guid.Empty;
            owner = IntPtr.Zero;
        }

        private static void Log(AppLog log, string message)
        {
            if (log != null) log.Info(message);
        }
    }
}
