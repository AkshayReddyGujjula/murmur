using System;
using System.Threading;

namespace Murmur.App
{
    // Command-line boundaries are kept pure so the tests can prove --export-prompt stays an
    // early, inert path and --background is the only quiet-launch switch.
    internal static class StartupArguments
    {
        internal const string ExportPromptSwitch = "--export-prompt";
        internal const string BackgroundSwitch = "--background";

        public static bool IsPromptExport(string[] args)
        {
            return args != null
                && args.Length == 2
                && String.Equals(args[0], ExportPromptSwitch, StringComparison.Ordinal);
        }

        public static bool IsBackground(string[] args)
        {
            return args != null && args.Length == 1 && args[0] == BackgroundSwitch;
        }

        // Started by an update's last step (UpdateInstaller.Restart): a quiet launch that says how it went.
        internal const string UpdatedSwitch = "--updated", UpdateFailedSwitch = "--update-failed";

        public static bool IsAfterUpdate(string[] args)
        {
            return args != null && args.Length == 1
                && (args[0] == UpdatedSwitch || args[0] == UpdateFailedSwitch);
        }

        // The settings window: its own short-lived process, outside the tray's single-instance
        // mutex, self-install and startup checks. Exact and case-sensitive like --background.
        internal const string SettingsSwitch = "--settings";

        public static bool IsSettings(string[] args)
        {
            return args != null && args.Length == 1 && args[0] == SettingsSwitch;
        }

        // The first-run setup wizard: its own short-lived process, like --settings.
        internal const string SetupSwitch = "--setup";

        public static bool IsSetup(string[] args)
        {
            return args != null && args.Length == 1 && args[0] == SetupSwitch;
        }

        // Offline file transcription CLI: `Murmur.exe --transcribe <file> [--out <folder>]
        // [--format txt|md|srt|vtt|all]`. Handled in Main before the tray/single-instance logic;
        // FileTranscriptionCli parses and validates the rest.
        internal const string TranscribeSwitch = "--transcribe";

        public static bool IsTranscribe(string[] args)
        {
            return args != null && args.Length >= 1 && args[0] == TranscribeSwitch;
        }

        // Settings window opened directly on a pane (tray menu "Transcribe a file…").
        internal const string SettingsFilesSwitch = "--settings-files";

        public static bool IsSettingsFiles(string[] args)
        {
            return args != null && args.Length == 1 && args[0] == SettingsFilesSwitch;
        }

        // Prints a hardware summary to stdout and exits. The settings window runs it as a child so
        // the drivers the probe loads (WMI, Vulkan, NVIDIA) never stay in a long-lived process.
        internal const string HardwareSummarySwitch = "--hardware-summary";

        public static bool IsHardwareSummary(string[] args)
        {
            return args != null && args.Length == 1 && args[0] == HardwareSummarySwitch;
        }

        // The local speech worker: `Murmur.exe --asr-worker <pipe-name>`, started by the tray (or the
        // settings window's self-test). Handled first in Main: no tray, mutex, self-install, window
        // or COM UI. AsrWorkerMain validates the pipe name itself.
        internal const string AsrWorkerSwitch = "--asr-worker";

        public static bool IsAsrWorker(string[] args)
        {
            return args != null && args.Length == 2 && args[0] == AsrWorkerSwitch && !String.IsNullOrEmpty(args[1]);
        }

        // Prints LocalHardwareFacts (Vulkan, free VRAM, bench key) for the tray's model resolver.
        internal const string HardwareFactsSwitch = "--hardware-facts";

        public static bool IsHardwareFacts(string[] args)
        {
            return args != null && args.Length == 1 && args[0] == HardwareFactsSwitch;
        }

        public static bool IsValidLaunch(string[] args)
        {
            return args != null && (args.Length == 0 || IsBackground(args) || IsAfterUpdate(args));
        }
    }

    // A second launch signals the running instance through a named event; the running UI waits for
    // it through a registered wait. No idle polling or focus changes are involved.
    internal sealed class InstanceSignal : IDisposable
    {
        internal const string GlobalPrefix = "Global\\Murmur.Reveal.";
        internal const string LocalPrefix = "Local\\Murmur.Reveal.";

        private EventWaitHandle handle;
        private bool disposed;

        private InstanceSignal(EventWaitHandle handle)
        {
            this.handle = handle;
        }

        public static InstanceSignal CreateOwner(string userKey)
        {
            string key = KeyPart(userKey);
            EventWaitHandle created = Create(GlobalPrefix + key);
            if (created == null) created = Create(LocalPrefix + key);
            return created == null ? null : new InstanceSignal(created);
        }

        public static bool TryReveal(string userKey)
        {
            string key = KeyPart(userKey);
            return Signal(GlobalPrefix + key) || Signal(LocalPrefix + key);
        }

        public bool Consume()
        {
            if (disposed || handle == null) return false;
            try
            {
                return handle.WaitOne(0);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public RegisteredWaitHandle Register(Action reveal)
        {
            if (reveal == null) throw new ArgumentNullException("reveal");
            if (disposed) throw new ObjectDisposedException("InstanceSignal");
            return ThreadPool.RegisterWaitForSingleObject(handle,
                delegate { if (!disposed) reveal(); }, null, Timeout.Infinite, false);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            EventWaitHandle closing = handle;
            handle = null;
            if (closing == null) return;
            try
            {
                closing.Close();
            }
            catch (Exception)
            {
            }
        }

        private static EventWaitHandle Create(string name)
        {
            try
            {
                return new EventWaitHandle(false, EventResetMode.AutoReset, name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool Signal(string name)
        {
            try
            {
                using (EventWaitHandle existing = EventWaitHandle.OpenExisting(name))
                {
                    existing.Set();
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string KeyPart(string value)
        {
            if (String.IsNullOrEmpty(value)) return "unknown";
            return value.Replace('\\', '_').Replace('/', '_');
        }
    }
}
