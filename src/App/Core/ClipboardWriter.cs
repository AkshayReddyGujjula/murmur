using System;
using System.IO;
using System.Windows.Forms;

namespace Murmur.App.Core
{
    public static class ClipboardWriter
    {
        // Registered formats that keep a transcript out of Win+V history,
        // cloud clipboard sync and clipboard monitors. The two Can* formats
        // carry a DWORD 0; the exclusion format only needs to be present.
        public static readonly string[] PrivacyFormats = {
            "ExcludeClipboardContentFromMonitorProcessing",
            "CanIncludeInClipboardHistory",
            "CanUploadToCloudClipboard"
        };
        private static readonly byte[] ZeroDword = new byte[4];

        public static bool TrySetText(string text, out string error)
        {
            return TrySetText(text, true, out error);
        }

        public static bool TrySetText(string text, bool privateClipboard, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(text))
            {
                error = "Nothing to copy.";
                return false;
            }
            try
            {
                Clipboard.SetDataObject(BuildDataObject(text, privateClipboard), true, 10, 60);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        // WinForms renders a MemoryStream as a GMEM_MOVEABLE HGLOBAL holding
        // exactly its bytes, and copy=true flushes every format to the clipboard.
        public static DataObject BuildDataObject(string text, bool privateClipboard)
        {
            DataObject data = new DataObject(DataFormats.UnicodeText, text);
            if (privateClipboard)
            {
                for (int i = 0; i < PrivacyFormats.Length; i++)
                    data.SetData(PrivacyFormats[i], false, new MemoryStream(ZeroDword, false));
            }
            return data;
        }
    }
}
