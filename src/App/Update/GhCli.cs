using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Murmur.App.Update
{
    internal sealed class GhResult
    {
        public bool Missing, TimedOut;
        public int ExitCode;
        public string Output = "", Error = "";
        public bool Ok { get { return !Missing && !TimedOut && ExitCode == 0; } }
    }

    // Runs the GitHub CLI that is already signed in on this PC. Murmur never sees its login: gh
    // reads that itself, and no token is passed, read, stored or logged here.
    internal sealed class GhCli : IDisposable
    {
        private readonly Func<string> _find;
        private readonly object _sync = new object();
        private readonly List<Process> _running = new List<Process>();
        private bool _disposed;

        public GhCli() : this(delegate { return Find(Environment.GetEnvironmentVariable("PATH"), InstallFolders()); }) { }

        internal GhCli(Func<string> find) { _find = find; }

        internal static string[] InstallFolders()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GitHub CLI"),
                Path.Combine(local, "Programs", "GitHub CLI"),
                Path.Combine(local, "Microsoft", "WinGet", "Links"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin"),
            };
        }

        // PATH first, then the usual install folders: a tray started at sign-in can have an older PATH.
        internal static string Find(string path, string[] folders)
        {
            List<string> all = new List<string>((path ?? "").Split(';'));
            all.AddRange(folders);
            foreach (string entry in all)
            {
                try
                {
                    string folder = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                    if (folder.Length < 3 || !Path.IsPathRooted(folder)) continue;
                    string candidate = Path.Combine(folder, "gh.exe");
                    if (File.Exists(candidate) && new FileInfo(candidate).Length > 0) return candidate;
                }
                catch (ArgumentException) { } // not a usable path
                catch (IOException) { } // a candidate that cannot be inspected is not usable
            }
            return null;
        }

        private static void Prepare(StringDictionary environment)
        {
            foreach (string name in new[] { "GH_DEBUG", "DEBUG", "GH_FORCE_TTY", "CLICOLOR_FORCE", "GH_HOST", "GH_REPO" })
                environment.Remove(name);
            foreach (string name in new[] { "GH_PROMPT_DISABLED", "GH_NO_UPDATE_NOTIFIER", "GH_NO_EXTENSION_UPDATE_NOTIFIER", "GH_SPINNER_DISABLED", "NO_COLOR" })
                environment[name] = "1";
            environment["GH_TELEMETRY"] = "false";
        }

        // Pool thread. Never throws.
        public GhResult Run(string arguments, int timeoutMs)
        {
            string exe = _find();
            if (exe == null) return new GhResult { Missing = true };
            ProcessStartInfo info = new ProcessStartInfo(exe, arguments);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = Encoding.UTF8;
            info.WorkingDirectory = Path.GetDirectoryName(exe);
            Prepare(info.EnvironmentVariables);
            Process process = new Process { StartInfo = info };
            try
            {
                lock (_sync)
                {
                    if (_disposed) return new GhResult { ExitCode = -1 };
                    process.Start();
                    _running.Add(process);
                }
                process.StandardInput.Close(); // in a UTF-8 console .NET has already sent a byte order mark; gh reads no input
                // Both pipes are drained at once, so a full one can never block gh.
                Task<string> output = process.StandardOutput.ReadToEndAsync(), error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(timeoutMs))
                {
                    Kill(process);
                    return new GhResult { TimedOut = true };
                }
                if (!Task.WaitAll(new Task[] { output, error }, 5000)) return new GhResult { TimedOut = true };
                return new GhResult { ExitCode = process.ExitCode, Output = output.Result, Error = error.Result };
            }
            catch (Exception error) { return new GhResult { ExitCode = -1, Error = error.GetType().Name }; }
            finally
            {
                lock (_sync) _running.Remove(process);
                process.Dispose();
            }
        }

        private static void Kill(Process process)
        {
            try { process.Kill(); process.WaitForExit(2000); }
            catch (Exception) { } // already gone
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                foreach (Process process in _running) Kill(process);
            }
        }
    }
}
