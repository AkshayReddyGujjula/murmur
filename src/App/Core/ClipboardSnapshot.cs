using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Murmur.App.Core
{
    // Owns independent native copies until they are released or transferred to Windows.
    internal sealed class ClipboardSnapshot : IDisposable
    {
        internal const int MaxBytes = 64 * 1024 * 1024;
        internal const long MaxCaptureMilliseconds = 250;
        internal const uint UnicodeText = 13;
        private const uint Bitmap = 2;
        private const uint Dib = 8;
        private const uint DibV5 = 17;
        private const uint RegisteredFirst = 0xC000;
        private const uint GmemMoveable = 0x0002;

        // Heavy OLE container / delayed-render formats that trigger slow cross-process rendering
        // and cannot survive EmptyClipboard transfer safely.
        internal static readonly string[] SkippedOleFormatNames = {
            "Ole Private Data",
            "DataObject",
            "Embed Source",
            "Embedded Object",
            "Object Descriptor",
            "Link Source",
            "Link Source Descriptor",
            "OwnerLink",
            "Native"
        };

        private sealed class Entry
        {
            public uint Format;
            public IntPtr Handle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public int Type, Width, Height, WidthBytes;
            public ushort Planes, BitsPixel;
            public IntPtr Bits;
        }

        private readonly List<Entry> entries = new List<Entry>();

        // timedOut also reports contents that could not be copied at all, such as OLE-only or
        // undeliverable delayed data, so that their loss is never silent.
        internal static ClipboardSnapshot CaptureOpen(uint exclusionFormat, byte[] zeroDword, out bool capped, out bool timedOut)
        {
            capped = false;
            timedOut = false;
            // Never trigger WM_RENDERFORMAT on a hung clipboard owner from the UI thread.
            IntPtr currentOwner = ClipboardWriter.GetClipboardOwner();
            if (currentOwner != IntPtr.Zero && IsHungAppWindow(currentOwner))
            {
                timedOut = true;
                return null;
            }
            ClipboardSnapshot snapshot = new ClipboardSnapshot();
            try
            {
                HashSet<uint> skipped = BuildSkippedFormatSet();
                Stopwatch elapsed = Stopwatch.StartNew();
                ulong total = 0;
                bool hadFormats = false, excluded = false;
                for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
                {
                    hadFormats = true;
                    if (!CanClone(format) || skipped.Contains(format)) continue;
                    if (elapsed.ElapsedMilliseconds >= MaxCaptureMilliseconds)
                    {
                        timedOut = true;
                        return null;
                    }
                    IntPtr source = GetClipboardData(format);
                    if (elapsed.ElapsedMilliseconds >= MaxCaptureMilliseconds)
                    {
                        timedOut = true;
                        return null;
                    }
                    if (source == IntPtr.Zero) continue; // including unrenderable delayed data
                    ulong size = ByteSize(format, source);
                    if (size == 0) continue;
                    if (size > (ulong)MaxBytes - total)
                    {
                        capped = true;
                        return null;
                    }
                    IntPtr clone = OleDuplicateData(source, (ushort)format, GmemMoveable);
                    if (clone == IntPtr.Zero) continue;
                    snapshot.entries.Add(new Entry { Format = format, Handle = clone });
                    total += size;
                    excluded |= format == exclusionFormat;
                }
                // Restoring an item should not create another Win+V or cloud entry for it.
                if (IsUncapturable(hadFormats, snapshot.entries.Count)
                    || (snapshot.entries.Count != 0 && !excluded && !snapshot.TryAddBytes(exclusionFormat, zeroDword)))
                {
                    timedOut = true;
                    return null;
                }
                ClipboardSnapshot result = snapshot;
                snapshot = null;
                return result;
            }
            finally { if (snapshot != null) snapshot.Dispose(); }
        }

        // An empty clipboard is not a failure: it is restored as empty.
        internal static bool IsUncapturable(bool hadFormats, int capturedCount)
        {
            return hadFormats && capturedCount == 0;
        }

        internal static HashSet<uint> BuildSkippedFormatSet()
        {
            HashSet<uint> skipped = new HashSet<uint>();
            for (int i = 0; i < SkippedOleFormatNames.Length; i++)
            {
                uint id = RegisterClipboardFormat(SkippedOleFormatNames[i]);
                if (id != 0) skipped.Add(id);
            }
            return skipped;
        }

        internal static bool CanClone(uint format)
        {
            // Standard flat data, registered HGLOBAL formats, and the GDI-object
            // range (despite its name, Windows defines its handles as HGLOBALs).
            // Owner-display and owner-freed private formats cannot be transferred.
            return format == Bitmap || format == Dib || format == DibV5 || format >= RegisteredFirst
                || (format >= 0x0300 && format <= 0x03FF)
                || format == 1   // CF_TEXT
                || format == 4   // CF_SYLK
                || format == 5   // CF_DIF
                || format == 6   // CF_TIFF
                || format == 7   // CF_OEMTEXT
                || format == 10  // CF_PENDATA
                || format == 11  // CF_RIFF
                || format == 12  // CF_WAVE
                || format == UnicodeText
                || format == 15  // CF_HDROP
                || format == 16  // CF_LOCALE
                || format == 0x81; // CF_DSPTEXT
        }

        private static ulong ByteSize(uint format, IntPtr source)
        {
            if (format != Bitmap) return GlobalSize(source).ToUInt64();
            BitmapInfo info;
            if (GetObject(source, Marshal.SizeOf(typeof(BitmapInfo)), out info) == 0
                || info.Width <= 0 || info.Height <= 0 || info.WidthBytes <= 0) return 0;
            // Budget for a 32-bit copy even when the source bitmap has lower bit depth.
            return Math.Max((ulong)info.WidthBytes, (ulong)info.Width * 4) * (ulong)info.Height;
        }

        internal bool TryAddBytes(uint format, byte[] bytes)
        {
            if (format == 0) return false;
            IntPtr handle = GlobalAlloc(GmemMoveable, (UIntPtr)bytes.Length);
            if (handle == IntPtr.Zero) return false;
            IntPtr pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
            {
                GlobalFree(handle);
                return false;
            }
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(handle); }
            entries.Add(new Entry { Format = format, Handle = handle });
            return true;
        }

        internal bool PublishOpen()
        {
            foreach (Entry entry in entries)
            {
                if (SetClipboardData(entry.Format, entry.Handle) == IntPtr.Zero) return false;
                entry.Handle = IntPtr.Zero; // the system now owns this handle
            }
            return true;
        }

        public void Dispose()
        {
            foreach (Entry entry in entries)
            {
                if (entry.Handle == IntPtr.Zero) continue;
                if (entry.Format == Bitmap) DeleteObject(entry.Handle);
                else GlobalFree(entry.Handle);
            }
            entries.Clear();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint RegisterClipboardFormat(string format);

        [DllImport("user32.dll")]
        internal static extern bool EmptyClipboard();

        [DllImport("user32.dll")]
        private static extern uint EnumClipboardFormats(uint format);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetClipboardData(uint format);

        [DllImport("user32.dll")]
        private static extern IntPtr SetClipboardData(uint format, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool IsHungAppWindow(IntPtr window);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr handle);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GlobalLock(IntPtr handle);

        [DllImport("kernel32.dll")]
        internal static extern bool GlobalUnlock(IntPtr handle);

        [DllImport("kernel32.dll")]
        internal static extern UIntPtr GlobalSize(IntPtr handle);

        [DllImport("ole32.dll")]
        private static extern IntPtr OleDuplicateData(IntPtr source, ushort format, uint flags);

        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
        private static extern int GetObject(IntPtr handle, int length, out BitmapInfo value);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);
    }
}
