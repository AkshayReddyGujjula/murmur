using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Murmur.App.Audio
{
    public enum AppCaptureDecision
    {
        SystemAudio,
        AppAudio,
        BuildTooOld,
        AppNotRunning
    }

    public sealed class AppCapturePlan
    {
        public AppCaptureDecision Decision;
        public string ExeName = "";
        public string DisplayName = "";
        public bool Experimental;
        public string Message = "";
    }

    // Pure start-of-meeting decision. Never widens to system audio on its own: the caller asks
    // the user when the plan is BuildTooOld or AppNotRunning.
    public static class AppCapturePlanner
    {
        public static AppCapturePlan Plan(bool appOnly, string exeName, int windowsBuild, IList<ProcessEntry> processes)
        {
            AppCapturePlan plan = new AppCapturePlan();
            string exe = AudioSessionApps.CleanExeName(exeName);
            if (!appOnly || exe.Length == 0)
            {
                plan.Decision = AppCaptureDecision.SystemAudio;
                return plan;
            }
            plan.ExeName = exe;
            plan.DisplayName = AudioSessionApps.FriendlyName(exe);
            LoopbackSupportLevel level = ProcessLoopbackSupport.ForBuild(windowsBuild);
            if (level == LoopbackSupportLevel.Unsupported)
            {
                plan.Decision = AppCaptureDecision.BuildTooOld;
                plan.Message = "Recording only one app needs Windows 10 version 2004 or later (this PC is build " + windowsBuild + ").";
                return plan;
            }
            if (!AudioSessionApps.IsRunning(processes, exe))
            {
                plan.Decision = AppCaptureDecision.AppNotRunning;
                plan.Message = plan.DisplayName + " isn't running. Start " + plan.DisplayName + " first, or record all system audio instead.";
                return plan;
            }
            plan.Decision = AppCaptureDecision.AppAudio;
            plan.Experimental = level == LoopbackSupportLevel.Experimental || AudioSessionApps.IsExperimental(exe);
            if (AudioSessionApps.IsExperimental(exe))
                plan.Message = "The Teams desktop app may record as silence. Murmur will tell you if that happens.";
            else if (level == LoopbackSupportLevel.Experimental)
                plan.Message = "Recording one app is experimental on this Windows build.";
            return plan;
        }
    }

    // Detects the "app is audible but its loopback is all zeros" failure (new Teams desktop).
    // Fires once when capture has been digital silence for SilenceMs while the app's own session
    // meter showed sound on at least MinAudibleProbes probes during that stretch.
    public sealed class SilentCaptureWatchdog
    {
        public const double DefaultSilenceMs = 20000.0;
        public const double DefaultProbeIntervalMs = 3000.0;
        public const int DefaultMinAudibleProbes = 2;

        private readonly double silenceMs;
        private readonly double probeIntervalMs;
        private readonly int minAudibleProbes;
        private double zeroSinceMs = -1.0;
        private double lastProbeMs = double.NegativeInfinity;
        private int audibleProbes;
        private bool fired;

        public SilentCaptureWatchdog() : this(DefaultSilenceMs, DefaultProbeIntervalMs, DefaultMinAudibleProbes) { }

        public SilentCaptureWatchdog(double silenceMs, double probeIntervalMs, int minAudibleProbes)
        {
            this.silenceMs = silenceMs;
            this.probeIntervalMs = probeIntervalMs;
            this.minAudibleProbes = minAudibleProbes;
        }

        public bool Fired { get { return fired; } }

        // Returns true when the caller should probe the app's session meter now.
        public bool NotePacket(double nowMs, bool allZero)
        {
            if (fired) return false;
            if (!allZero)
            {
                zeroSinceMs = -1.0;
                audibleProbes = 0;
                return false;
            }
            if (zeroSinceMs < 0.0) zeroSinceMs = nowMs;
            if (nowMs - zeroSinceMs < probeIntervalMs) return false;
            if (nowMs - lastProbeMs < probeIntervalMs) return false;
            lastProbeMs = nowMs;
            return true;
        }

        // Returns true exactly once, when the warning should be shown.
        public bool NoteProbe(double nowMs, bool appAudible)
        {
            if (fired || zeroSinceMs < 0.0) return false;
            if (appAudible) audibleProbes++;
            if (nowMs - zeroSinceMs >= silenceMs && audibleProbes >= minAudibleProbes)
            {
                fired = true;
                return true;
            }
            return false;
        }
    }

    // Shared state for one meeting's app-only "Them" track. Its CreateBackend is the
    // MeetingOptions.LoopbackBackendFactory; it survives backend reopen cycles (app restart).
    public sealed class AppCaptureController
    {
        public const int ActivationFailuresBeforeWarning = 3;
        public const float AudiblePeak = 0.001f;

        private readonly object gate = new object();
        private readonly IProcessSnapshotSource processes;
        private readonly IAudioSessionSource sessions;
        private readonly Func<double> clockMs;
        private readonly Func<IAudioStreamBackend> systemFactory;
        private readonly SilentCaptureWatchdog watchdog;
        private volatile bool switchedToSystem;
        private int activationFailures;
        private bool cannotCaptureRaised;
        private bool targetMissingNoticed;
        private int lastPid;

        public event Action<string> CannotCaptureSeparately;
        public event Action<string> Notice;
        public event Action<string> Diagnostic;

        public AppCaptureController(string exeName, string displayName)
            : this(exeName, displayName, new ToolhelpProcessSource(), new WasapiAudioSessionSource(), StopwatchClock(), null, new SilentCaptureWatchdog())
        {
        }

        public AppCaptureController(
            string exeName,
            string displayName,
            IProcessSnapshotSource processes,
            IAudioSessionSource sessions,
            Func<double> clockMs,
            Func<IAudioStreamBackend> systemFactory,
            SilentCaptureWatchdog watchdog)
        {
            if (processes == null) throw new ArgumentNullException("processes");
            if (clockMs == null) throw new ArgumentNullException("clockMs");
            ExeName = AudioSessionApps.CleanExeName(exeName);
            if (ExeName.Length == 0) throw new ArgumentException("exeName");
            DisplayName = string.IsNullOrEmpty(displayName) ? AudioSessionApps.FriendlyName(ExeName) : displayName;
            this.processes = processes;
            this.sessions = sessions;
            this.clockMs = clockMs;
            this.systemFactory = systemFactory;
            this.watchdog = watchdog ?? new SilentCaptureWatchdog();
        }

        public string ExeName { get; private set; }
        public string DisplayName { get; private set; }
        public bool SwitchedToSystem { get { return switchedToSystem; } }
        public int LastTargetPid { get { lock (gate) { return lastPid; } } }

        private static Func<double> StopwatchClock()
        {
            Stopwatch sw = Stopwatch.StartNew();
            return delegate { return sw.Elapsed.TotalMilliseconds; };
        }

        // Only the user's consent (via the caller) flips this. The live app backend notices on its
        // next read and the stream reopens onto the system endpoint, recording a short gap.
        public void SwitchToSystem()
        {
            switchedToSystem = true;
            Log("App-only capture switched to all system audio at the user's request.");
        }

        public IAudioStreamBackend CreateBackend()
        {
            if (switchedToSystem)
            {
                return systemFactory != null ? systemFactory() : new WasapiAudioStreamBackend();
            }
            return new ProcessLoopbackBackend(this);
        }

        // Re-resolves the target by exe name on every open, so a restarted app (new PID) is
        // picked up and a reused PID is never trusted.
        public bool ResolveTarget(out int pid, out string error)
        {
            pid = 0;
            error = null;
            List<ProcessEntry> snapshot = processes.Snapshot();
            List<int> audioPids = new List<int>();
            List<AudioSessionInfo> list = SafeSessions();
            if (list != null) foreach (AudioSessionInfo s in list) if (s != null && s.Pid > 0) audioPids.Add(s.Pid);
            pid = ProcessTree.FindRootForExe(snapshot, ExeName, audioPids);
            if (pid <= 0)
            {
                error = DisplayName + " is not running";
                bool notice = false;
                lock (gate)
                {
                    if (!targetMissingNoticed) { targetMissingNoticed = true; notice = true; }
                }
                if (notice) RaiseNotice(DisplayName + " is not running. Murmur keeps recording your mic and resumes " + DisplayName + " audio when it starts again.");
                return false;
            }
            lock (gate)
            {
                if (lastPid != 0 && lastPid != pid) Log("App capture re-attached to " + ExeName + " (new process).");
                lastPid = pid;
                targetMissingNoticed = false;
            }
            return true;
        }

        public void ReportActivation(bool success, string error)
        {
            bool raise = false;
            lock (gate)
            {
                if (success) { activationFailures = 0; return; }
                activationFailures++;
                if (activationFailures >= ActivationFailuresBeforeWarning && !cannotCaptureRaised)
                {
                    cannotCaptureRaised = true;
                    raise = true;
                }
            }
            Log("App capture activation failed: " + (error ?? "unknown"));
            if (raise) RaiseCannotCapture(DisplayName + " can't be recorded separately on this PC (" + (error ?? "activation failed") + ").");
        }

        public void ReportTargetExited()
        {
            Log("App capture target " + ExeName + " exited.");
        }

        public void NotePacket(bool allZero)
        {
            double now = clockMs();
            bool probe;
            lock (gate) { probe = watchdog.NotePacket(now, allZero); }
            if (!probe) return;
            bool audible = AppAudible();
            bool fire;
            lock (gate)
            {
                fire = watchdog.NoteProbe(now, audible) && !cannotCaptureRaised;
                if (fire) cannotCaptureRaised = true;
            }
            if (fire) RaiseCannotCapture(DisplayName + " is playing sound, but Murmur is only getting silence from it. This app can't be recorded separately.");
        }

        // True when any active session in the target's process tree is metering sound.
        public bool AppAudible()
        {
            int root;
            lock (gate) { root = lastPid; }
            if (root <= 0) return false;
            List<AudioSessionInfo> list = SafeSessions();
            if (list == null) return false;
            HashSet<int> tree = ProcessTree.TreeOf(processes.Snapshot(), root);
            foreach (AudioSessionInfo s in list)
            {
                if (s != null && s.Active && tree.Contains(s.Pid) && s.Peak >= AudiblePeak) return true;
            }
            return false;
        }

        private List<AudioSessionInfo> SafeSessions()
        {
            if (sessions == null) return null;
            try { return sessions.Sessions(); }
            catch (Exception) { return null; }
        }

        private void RaiseCannotCapture(string message)
        {
            Log(message);
            Action<string> h = CannotCaptureSeparately;
            if (h == null) return;
            try { h(message); }
            catch (Exception) { }
        }

        private void RaiseNotice(string message)
        {
            Log(message);
            Action<string> h = Notice;
            if (h == null) return;
            try { h(message); }
            catch (Exception) { }
        }

        private void Log(string message)
        {
            Action<string> h = Diagnostic;
            if (h == null) return;
            try { h(message); }
            catch (Exception) { }
        }
    }
}
