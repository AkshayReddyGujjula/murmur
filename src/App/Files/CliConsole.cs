using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Murmur.App.Files
{
    // Murmur.exe is a GUI-subsystem app, so a console that launches it gives it no stdout/stderr.
    // For `--transcribe`, a stream the parent redirected (pipe, file or console handle) is used as is;
    // a missing one is reopened on the parent's console (AttachConsole + CONOUT$). Ctrl+C is re-enabled
    // (`start /b` launches with it ignored) so Console.CancelKeyPress can cancel the job.
    internal static class CliConsole
    {
        private const int AttachParentProcess = -1;
        private const int StdOutputHandle = -11;
        private const int StdErrorHandle = -12;
        internal const uint FileTypeUnknown = 0;
        private const uint GenericWrite = 0x40000000;
        private const uint ShareReadWrite = 0x3;
        private const uint OpenExisting = 3;

        // A std handle needs the parent console only when it is missing or invalid.
        internal static bool NeedsParentConsole(IntPtr handle, uint fileType)
        {
            return handle == IntPtr.Zero || handle == new IntPtr(-1) || fileType == FileTypeUnknown;
        }

        internal static void Connect()
        {
            try
            {
                IntPtr outHandle = GetStdHandle(StdOutputHandle);
                IntPtr errHandle = GetStdHandle(StdErrorHandle);
                bool needOut = NeedsParentConsole(outHandle, SafeFileType(outHandle));
                bool needErr = NeedsParentConsole(errHandle, SafeFileType(errHandle));
                if (!needOut && !needErr) return;
                if (!AttachConsole(AttachParentProcess)) return;   // no parent console: exit codes still report
                SetConsoleCtrlHandler(IntPtr.Zero, false);
                if (needOut) Console.SetOut(OpenConsoleWriter());
                if (needErr) Console.SetError(OpenConsoleWriter());
            }
            catch (Exception) { /* stay silent rather than fail the run */ }
        }

        private static uint SafeFileType(IntPtr handle)
        {
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return FileTypeUnknown;
            return GetFileType(handle);
        }

        private static TextWriter OpenConsoleWriter()
        {
            SafeFileHandle handle = CreateFile("CONOUT$", GenericWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); return TextWriter.Null; }
            StreamWriter writer = new StreamWriter(new FileStream(handle, FileAccess.Write), Console.OutputEncoding);
            writer.AutoFlush = true;
            return TextWriter.Synchronized(writer);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int which);

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);
    }
}
