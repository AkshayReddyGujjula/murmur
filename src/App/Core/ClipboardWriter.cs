using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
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

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr owner);

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        private static extern IntPtr GetClipboardData(uint format);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern UIntPtr GlobalSize(IntPtr handle);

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
            uint format = (uint)DataFormats.GetFormat(MarkerFormat).Id;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0) Thread.Sleep(10);
                if (!OpenClipboard(IntPtr.Zero)) continue;
                try
                {
                    IntPtr handle = GetClipboardData(format);
                    if (handle == IntPtr.Zero) return false;
                    if ((long)GlobalSize(handle).ToUInt64() < 16) return false;
                    IntPtr pointer = GlobalLock(handle);
                    if (pointer == IntPtr.Zero) return false;
                    try
                    {
                        byte[] bytes = new byte[16];
                        Marshal.Copy(pointer, bytes, 0, 16);
                        return new Guid(bytes) == marker;
                    }
                    finally { GlobalUnlock(handle); }
                }
                finally { CloseClipboard(); }
            }
            return false;
        }
    }
}
