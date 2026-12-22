using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Murmur.App.Core
{
    // Live typing into the edit box of Windows 11 Notepad. That box reads a burst of SendInput characters
    // as the last one repeated, so it gets the same edit as window messages. UnicodeTextInjector runs its
    // checks first and calls this in place of SendInput.
    internal static class NotepadTyping
    {
        internal const uint EmGetSel = 0xB0, EmSetSel = 0xB1, EmReplaceSel = 0xC2;
        private const uint AbortIfHung = 2, TimeoutMs = 200;

        // Test seams. The sender gets EM_GETSEL's results or EM_SETSEL's range in start and end.
        internal delegate bool MessageSender(IntPtr box, uint message, ref int start, ref int end, string text);
        internal static MessageSender SenderOverride { get; set; }
        internal static Func<IntPtr, string> ClassNameOverride { get; set; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendGetSel(IntPtr window, uint message, ref int start, ref int end, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendSetSel(IntPtr window, uint message, IntPtr start, IntPtr end, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendText(IntPtr window, uint message, IntPtr canUndo, string text, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr window, uint message, IntPtr start, IntPtr end);

        private static IntPtr deselectedBox;   // whose selection was taken back, while it may still be there
        private static int deselectedEnd;

        internal static bool Handles(IntPtr box)
        {
            if (box == IntPtr.Zero) return false;
            if (ClassNameOverride != null) return ClassNameOverride(box) == "RichEditD2DPT";
            StringBuilder name = new StringBuilder(64);
            return GetClassNameW(box, name, name.Capacity) > 0 && name.ToString() == "RichEditD2DPT";
        }

        // Answers like SendInput: how many of the inputs went in. All of them, none, or only the
        // backspaces when nobody can tell: the text may still arrive, so nothing may be typed again, and
        // it counts as missing, because a word twice in the copied part is better than one that is gone.
        internal static uint Send(IntPtr box, int backspaces, string text, int inputs, Func<bool> shouldAbort)
        {
            MessageSender send = SenderOverride ?? SendNative;
            int start = 0, end = 0;
            if (!send(box, EmGetSel, ref start, ref end, null)) return 0;
            if (backspaces > 0 && (start != end || end < backspaces)) return 0;
            // Still the selection of an edit that failed: text would replace it. The user's own selection it may replace.
            if (start != end && box == deselectedBox && end == deselectedEnd)
            {
                Deselect(box, end);
                return 0;
            }
            deselectedBox = IntPtr.Zero;
            if (shouldAbort()) return 0; // messages ignore the focus, and the box may have taken a while to answer
            if (backspaces > 0)
            {
                start = end - backspaces;
                if (!send(box, EmSetSel, ref start, ref end, null))
                {
                    Deselect(box, end); // it may still be selected later
                    return 0;
                }
                if (shouldAbort()) // the user may have typed or left in the meantime
                {
                    Deselect(box, end);
                    return 0;
                }
            }
            if (send(box, EmReplaceSel, ref start, ref end, text)) return (uint)inputs;
            // Not answered in time. Windows drops a message the box had not started on, and one it had
            // started on lands; the box answers again only after that, so the caret then tells which.
            int from = 0, to = 0;
            bool answered = send(box, EmGetSel, ref from, ref to, null);
            if (answered && from == to && from == start + text.Length) return (uint)inputs;
            // The box selects whole emoji, so the selection may start earlier than asked.
            bool untouched = answered && to == end && (backspaces > 0 ? from < to : from == start);
            if (backspaces > 0 && (untouched || !answered)) Deselect(box, end);
            return untouched ? 0 : (uint)Math.Min(inputs - 1, Math.Max(1, backspaces * 2)); // never all of them
        }

        // Takes back the selection of the characters to replace, or the next key would replace them. The
        // caret goes behind them, and stays where it is when they are not selected (any more).
        private static void Deselect(IntPtr box, int selectedEnd)
        {
            deselectedBox = box;
            deselectedEnd = selectedEnd;
            int start = -1, end = 0;
            if (SenderOverride != null) SenderOverride(box, EmSetSel, ref start, ref end, null);
            else PostMessageW(box, EmSetSel, new IntPtr(start), new IntPtr(end));
        }

        private static bool SendNative(IntPtr box, uint message, ref int start, ref int end, string text)
        {
            IntPtr result;
            if (message == EmGetSel) return SendGetSel(box, message, ref start, ref end, AbortIfHung, TimeoutMs, out result) != IntPtr.Zero;
            if (message == EmSetSel) return SendSetSel(box, message, new IntPtr(start), new IntPtr(end), AbortIfHung, TimeoutMs, out result) != IntPtr.Zero;
            return SendText(box, message, new IntPtr(1), text, AbortIfHung, TimeoutMs, out result) != IntPtr.Zero;
        }
    }
}
