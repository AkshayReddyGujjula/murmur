using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Murmur.App.Update
{
    // Replaces the installed Murmur.exe while it runs. Windows lets a running program be replaced this
    // way (its speech worker too), so no helper process is needed: the tray swaps the files and quits as
    // usual, then Main starts the new version and goes back to the old one if the new tray doesn't come up.
    // File.Replace is one call into Windows, so no step of Murmur's own leaves Murmur.exe missing.
    internal sealed class UpdateInstaller
    {
        internal const int StartTimeoutMs = 60000;
        private readonly string _exe, _next, _previous, _copy;

        // Replaceable by tests, to fail one step at a time.
        internal Action<string, byte[]> Write = WriteThrough;
        internal Action<string, string, string> Replace = delegate(string from, string to, string backup) { File.Replace(from, to, backup, true); };
        internal Action<string, string> Move = File.Move;
        internal Action<int> Sleep = Thread.Sleep;

        public UpdateInstaller(string folder)
        {
            _exe = Path.Combine(folder, "Murmur.exe");
            _next = Path.Combine(folder, "Murmur.next.exe");
            _previous = Path.Combine(folder, "Murmur.previous.exe");
            _copy = Path.Combine(folder, "Murmur.copy.exe");
        }

        internal bool ExeExists { get { return File.Exists(_exe); } }

        // Can take seconds. Throws when it fails; Murmur.exe is then still the old version.
        public void Install(byte[] bytes)
        {
            Retry(delegate { Write(_next, bytes); });
            Retry(delegate
            {
                try { Replace(_next, _exe, _previous); }
                catch (Exception) { PutBack(); throw; }
            });
        }

        // Puts the old version back, from a copy: Murmur.previous.exe is the running old tray itself here,
        // and Windows does not let File.Replace move a running program into place.
        internal void Restore()
        {
            Retry(delegate { Write(_copy, File.ReadAllBytes(_previous)); });
            Action back = delegate { if (ExeExists) Replace(_copy, _exe, _next); else Move(_copy, _exe); };
            try { Retry(back); }
            catch (Exception)
            {
                if (ExeExists) throw;
                back();
            }
            try { File.Delete(_next); }
            catch (Exception) { } // only a leftover; the next update overwrites it
        }

        // Windows documents one rare error where File.Replace stops halfway and Murmur.exe is missing.
        private void PutBack()
        {
            if (ExeExists || !File.Exists(_previous)) return;
            try { Move(_previous, _exe); return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Write(_copy, File.ReadAllBytes(_previous)); // it can't be moved, so a copy takes its place
            Move(_copy, _exe);
        }

        // Runs once the old tray is gone. `ready` is set by the new tray when it is up
        // (TrayApp.StartUpdates). True when the new version runs.
        public bool Restart(EventWaitHandle ready, int timeoutMs, Action<string> log)
        {
            try
            {
                using (Process started = Start(StartupArguments.UpdatedSwitch))
                {
                    if (CameUp(started, ready, timeoutMs)) return true;
                    log("Update failed: the new version did not start" + (started.HasExited ? " (exit code " + started.ExitCode + ")." : " in time."));
                    try { if (!started.HasExited) { started.Kill(); started.WaitForExit(5000); } }
                    catch (Exception) { } // it ended by itself
                }
            }
            catch (Exception error) { log("Update failed: the new version could not be started (" + error.GetType().Name + ")."); }
            try
            {
                Restore();
                log("Put the previous version back.");
            }
            catch (Exception error) { log("Could not put the previous version back (" + error.GetType().Name + "). It is " + Path.GetFileName(_previous) + "."); }
            try { using (Start(StartupArguments.UpdateFailedSwitch)) { } }
            catch (Exception error) { log("Could not restart Murmur (" + error.GetType().Name + ")."); }
            return false;
        }

        private static bool CameUp(Process started, EventWaitHandle ready, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (ready.WaitOne(100)) return true;
                // Exit code 0 without the signal: the user had opened Murmur in between, so it is running.
                if (started.HasExited) return ready.WaitOne(0) || started.ExitCode == 0;
            }
            return false;
        }

        private Process Start(string argument)
        {
            return Process.Start(new ProcessStartInfo(_exe, argument) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(_exe) });
        }

        // Fresh bytes rather than a copy of the download (no download mark), on the disk before any rename.
        private static void WriteThrough(string path, byte[] bytes)
        {
            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }

        // Virus scanners hold new programs open for a moment, sometimes seconds: up to 9 s in all.
        private void Retry(Action step)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { step(); return; }
                catch (IOException) { if (attempt >= 9) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= 9) throw; }
                Sleep(Math.Min(50 << attempt, 2000));
            }
        }
    }
}
