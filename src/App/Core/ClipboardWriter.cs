using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Murmur.App.Core
{
    public static class ClipboardWriter
    {
        // Registered formats that keep a transcript out of Win+V history,
        // cloud clipboard sync and clipboard monitors. The two Can* formats
        // carry a DWORD 0; the exclusion format only needs to be present.
        public static readonly ReadOnlyCollection<string> PrivacyFormats = Array.AsReadOnly(new[] {
            "ExcludeClipboardContentFromMonitorProcessing",
            "CanIncludeInClipboardHistory",
            "CanUploadToCloudClipboard"
        });
        // Private format holding a per-write GUID, checked right before an
        // auto-paste so Murmur never pastes another app's clipboard.
        public const string MarkerFormat = "Murmur.TranscriptId";
        private static readonly byte[] ZeroDword = new byte[4];
        // Fast initial retries resolve brief clipboard locks quickly instead of
        // blocking the UI thread for 60 ms on every attempt.
        private static readonly int[] RetryDelaysMs = { 5, 10, 15, 25, 40, 50, 60, 60, 60, 60 };

        internal static ReadOnlyCollection<int> RetryDelays
        {
            get { return Array.AsReadOnly(RetryDelaysMs); }
        }

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool OpenClipboard(IntPtr owner);

        [DllImport("user32.dll")]
        internal static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        internal static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        internal static extern IntPtr GetClipboardOwner();

        public static bool TrySetText(string text, out string error)
        {
            return TrySetText(text, true, out error);
        }

        public static bool TrySetText(string text, bool privateClipboard, out string error)
        {
            Guid marker;
            return TrySetText(text, privateClipboard, out marker, out error);
        }

        // marker identifies this write (see HasMarker).
        public static bool TrySetText(string text, bool privateClipboard, out Guid marker, out string error)
        {
            error = null;
            marker = Guid.Empty;
            if (string.IsNullOrEmpty(text))
            {
                error = "Nothing to copy.";
                return false;
            }
            try
            {
                Guid id = Guid.NewGuid();
                Clipboard.SetDataObject(BuildDataObject(text, privateClipboard, id), true, 10, 60);
                marker = id;
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // Capture and replace under one clipboard lock, so the old contents cannot
        // change between the snapshot and the transcript write.
        internal static bool TrySetTextForPaste(string text, bool privateClipboard, IntPtr owner,
            ClipboardSnapshot previous, uint previousSequence, out ClipboardSnapshot snapshot,
            out bool capped, out bool timedOut, out Guid marker, out uint sequence, out string error)
        {
            snapshot = null;
            capped = false;
            timedOut = false;
            marker = Guid.Empty;
            sequence = 0;
            error = "Couldn't write the clipboard.";
            if (string.IsNullOrEmpty(text))
            {
                error = "Nothing to copy.";
                return false;
            }
            try
            {
                Guid id = Guid.NewGuid();
                using (ClipboardSnapshot transcript = new ClipboardSnapshot())
                {
                    uint exclusionFormat = ClipboardSnapshot.RegisterClipboardFormat(PrivacyFormats[0]);
                    if (privateClipboard)
                    {
                        foreach (string name in PrivacyFormats)
                            if (!transcript.TryAddBytes(ClipboardSnapshot.RegisterClipboardFormat(name), ZeroDword)) return false;
                    }
                    if (!transcript.TryAddBytes(ClipboardSnapshot.RegisterClipboardFormat(MarkerFormat), id.ToByteArray())
                        || !transcript.TryAddBytes(ClipboardSnapshot.UnicodeText, Encoding.Unicode.GetBytes(text + '\0'))) return false;
                    for (int attempt = 0; attempt <= RetryDelaysMs.Length; attempt++)
                    {
                        if (attempt > 0) Thread.Sleep(RetryDelaysMs[attempt - 1]);
                        if (!OpenClipboard(owner)) continue;
                        ClipboardSnapshot captured = null;
                        try
                        {
                            bool inherit = previous != null && GetClipboardOwner() == owner
                                && previousSequence == GetClipboardSequenceNumber();
                            if (!inherit) captured = ClipboardSnapshot.CaptureOpen(exclusionFormat, ZeroDword, out capped, out timedOut);
                            if (!ClipboardSnapshot.EmptyClipboard()) return false;
                            if (!transcript.PublishOpen())
                            {
                                ClipboardSnapshot recover = inherit ? previous : captured;
                                if (recover != null && ClipboardSnapshot.EmptyClipboard()) recover.PublishOpen();
                                return false;
                            }
                            snapshot = inherit ? previous : captured;
                            captured = null;
                            marker = id;
                            error = null;
                            return true;
                        }
                        finally
                        {
                            CloseClipboard();
                            // Closing can add Windows' synthesized text formats and advance the sequence.
                            if (marker != Guid.Empty) sequence = GetClipboardSequenceNumber();
                            if (captured != null) captured.Dispose();
                        }
                    }
                    error = "The clipboard is busy.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static DataObject BuildDataObject(string text, bool privateClipboard)
        {
            return BuildDataObject(text, privateClipboard, Guid.Empty);
        }

        // WinForms renders a MemoryStream as a GMEM_MOVEABLE HGLOBAL holding
        // exactly its bytes, and copy=true flushes every format to the clipboard.
        public static DataObject BuildDataObject(string text, bool privateClipboard, Guid marker)
        {
            DataObject data = new DataObject(DataFormats.UnicodeText, text);
            if (privateClipboard)
            {
                for (int i = 0; i < PrivacyFormats.Count; i++)
                    data.SetData(PrivacyFormats[i], false, new MemoryStream(ZeroDword, false));
            }
            if (marker != Guid.Empty) data.SetData(MarkerFormat, false, new MemoryStream(marker.ToByteArray(), false));
            return data;
        }

        // True only if the clipboard still holds Murmur's write with this
        // marker. A clipboard that cannot be opened counts as changed.
        public static bool HasMarker(Guid marker)
        {
            if (marker == Guid.Empty) return false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0) Thread.Sleep(10);
                if (!OpenClipboard(IntPtr.Zero)) continue;
                try { return HasMarkerOpen(marker); }
                finally { CloseClipboard(); }
            }
            return false;
        }

        internal static bool HasMarkerOpen(Guid marker)
        {
            uint format = ClipboardSnapshot.RegisterClipboardFormat(MarkerFormat);
            if (format == 0 || marker == Guid.Empty) return false;
            IntPtr handle = ClipboardSnapshot.GetClipboardData(format);
            if (handle == IntPtr.Zero || ClipboardSnapshot.GlobalSize(handle).ToUInt64() < 16) return false;
            IntPtr pointer = ClipboardSnapshot.GlobalLock(handle);
            if (pointer == IntPtr.Zero) return false;
            try
            {
                byte[] bytes = new byte[16];
                Marshal.Copy(pointer, bytes, 0, 16);
                return new Guid(bytes) == marker;
            }
            finally { ClipboardSnapshot.GlobalUnlock(handle); }
        }
    }
}
