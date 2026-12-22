using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // One short recording. Everything is raised on the thread that made it.
    internal interface ITake : IDisposable
    {
        event Action Started;             // the microphone delivers sound now
        event Action<float> Level;        // 0..1, about 20 times a second
        event Action<float[]> Finished;   // the sound, 16 kHz
        event Action<string> Failed;      // a key of Texts.txt
        void Start(int recording, int mostMs, int quietMs);   // recording: as asked with SpeechSource.Prepare
        void Stop();
    }

    // Records from the Windows default microphone until it is quiet again (RecordingStopPolicy).
    internal sealed class MicTake : ITake
    {
        private readonly TakeAudioBuffer buffer = new TakeAudioBuffer();
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        private readonly Dispatcher ui = Dispatcher.CurrentDispatcher;
        private readonly Stopwatch clock = new Stopwatch();
        private readonly object peakLock = new object();
        private readonly bool dsp;
        private MicLevelMeter mic;
        private RecordingStopPolicy policy;
        private float peak;
        private int number, recording, mostMs, quietMs;
        private bool running, flowing;

        public event Action Started;
        public event Action<float> Level;
        public event Action<float[]> Finished;
        public event Action<string> Failed;

        internal MicTake(bool dsp) { this.dsp = dsp; timer.Tick += delegate { Tick(); }; }

        public void Start(int recording, int mostMs, int quietMs)
        {
            if (running) return;
            if (mic == null)
            {
                mic = new MicLevelMeter(buffer) { EnableDsp = dsp };
                mic.Level += delegate(float level) { lock (peakLock) if (level > peak) peak = level; };
                mic.CaptureStarted += delegate { ui.BeginInvoke(new Action(OnFlowing)); };
                mic.Error += delegate { ui.BeginInvoke(new Action(delegate { if (running) { End(); if (Failed != null) Failed(MicProblem()); } })); };
            }
            this.recording = recording;
            this.mostMs = mostMs; this.quietMs = quietMs;
            running = true; flowing = false;
            peak = 0;
            buffer.Begin(++number);
            mic.Start();
            timer.Start();
        }

        // The clock starts with the first sound, so a slow microphone never eats into the time to speak.
        private void OnFlowing()
        {
            if (!running || flowing) return;
            flowing = true;
            policy = new RecordingStopPolicy(mostMs, quietMs);
            clock.Restart();
            if (Started != null) Started();
        }

        private void Tick()
        {
            float level;
            lock (peakLock) { level = peak; peak = 0; }
            if (!running || !flowing) return;
            if (Level != null) Level(level);
            if (policy.ShouldStop(clock.ElapsedMilliseconds, level)) Stop();
        }

        public void Stop()
        {
            if (!running) return;
            float[] sound = End();
            if (Finished != null) Finished(sound);
        }

        private float[] End()
        {
            running = false;
            timer.Stop();
            mic.Stop();
            buffer.End();
            float[] sound = buffer.IsAvailable ? buffer.SnapshotFloat32() : new float[0];
            buffer.Discard();
            SettingsIpc.Post(SettingsIpc.ResumeShortcuts, new IntPtr(recording));   // SpeechSource.Prepare paused them
            return sound;
        }

        // The Windows privacy switches are the usual reason; the meter only says it could not open.
        private static string MicProblem()
        {
            foreach (string key in new string[] { @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone", @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged" })
                try
                {
                    using (Microsoft.Win32.RegistryKey consent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key))
                        if (consent != null && String.Equals(consent.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase)) return "teach.errors.micBlocked";
                }
                catch (Exception) { }
            return "teach.errors.micUnavailable";
        }

        public void Dispose()
        {
            if (running) End();
            if (mic != null) mic.Dispose();
            mic = null;
        }
    }

    // Where recordings become text: the model the tray has loaded, or an own one when no tray runs.
    // Tests replace the parts.
    internal class SpeechSource : IDisposable
    {
        private readonly SettingsStore store;
        private readonly object gate = new object(), asking = new object();
        private readonly ManualResetEvent answered = new ManualResetEvent(false);
        private readonly HwndSource replies;
        private LocalTranscriber own;
        private LocalHardwareFacts facts;
        private int number;
        private LocalOutcome answer;
        private bool viaTray, disposed;

        // On the window's thread: the tray's answers arrive there.
        internal SpeechSource(SettingsStore store)
        {
            this.store = store;
            replies = new HwndSource(new HwndSourceParameters("Murmur.SettingsReplies") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
            replies.AddHook(OnReply);
        }

        // Both look without opening the microphone or loading anything; call them from a background thread.
        internal virtual string Microphone(out bool missing)
        {
            bool handsFree;
            return Murmur.App.Setup.MicDevice.DefaultCapture(out missing, out handsFree);
        }

        internal virtual bool HasModel()
        {
            string reason;
            using (LocalTranscriber files = new LocalTranscriber(null)) { files.Configure(OwnEngine(store)); return files.IsReady(out reason); }
        }

        internal virtual ITake NewTake() { return new MicTake(store.Current.AdaptiveMicDsp); }

        // Null when a model is there; it loads in the background from now on. Otherwise a key of Texts.txt.
        // recording: the number of one that starts right after this, or 0. The tray then starts no dictation and no meeting until
        // ResumeShortcuts. Blocks for up to three seconds: call it from a background thread.
        internal virtual string Prepare(int recording)
        {
            lock (asking)
            {
                if (disposed) return "teach.errors.noAnswer";
                // Any program can name its window like the tray's; only another process of this Murmur.exe counts.
                viaTray = SettingsIpc.IsOurWindow(SettingsIpc.FindTray());
                if (viaTray)
                {
                    int answer = SettingsIpc.AskPrepareSpeech(recording);
                    // A silent tray is busy. An own model beside its model would fill the memory.
                    return answer == SettingsIpc.SpeechReady ? null : answer == SettingsIpc.SpeechMissing ? "teach.errors.modelMissing"
                        : answer == SettingsIpc.SpeechBusy ? "teach.errors.busy" : "teach.errors.noAnswer";
                }
                if (own == null) own = new LocalTranscriber(delegate { lock (gate) return facts ?? (facts = HardwareFactsMapping.ProbeChild(store.ExecutablePath, store.DataDirectory)); });
                own.Configure(OwnEngine(store));
                string reason;
                if (!own.IsReady(out reason)) return "teach.errors.modelMissing";
                own.Prewarm();
                return null;
            }
        }

        // The engine as the settings describe it, for this process.
        internal static LocalEngineConfig OwnEngine(SettingsStore store)
        {
            AppSettings s = store.Current;
            LocalEngineConfig config = new LocalEngineConfig();
            config.WorkerPath = store.ExecutablePath;
            config.ModelsRoot = ModelInstall.StoreRoot(s);
            config.RuntimeDirectory = s.RuntimeDirectory;
            config.ModelId = s.LocalModelId;
            config.Preset = EngineSetup.ToLocalModelPreset(s.LocalModelMode);
            config.Backend = s.LocalBackend == LocalBackendMode.Vulkan ? AsrBackend.Vulkan : s.LocalBackend == LocalBackendMode.Cpu ? AsrBackend.Cpu : (AsrBackend?)null;
            TextRules rules;
            bool verbatim = TextRules.TryLoad(store.TextRulesPath, null, out rules) && rules.Verbatim;   // wins, as dictation writes it
            config.Style = verbatim || s.LocalStyle == LocalStyleMode.Verbatim ? AsrStyle.Verbatim : AsrStyle.Clean;
            config.IdleMinutes = 1;
            return config;
        }

        // Blocks: call it from a background thread. The result replaces the sound, which is cleared.
        internal virtual LocalOutcome Transcribe(float[] sound)
        {
            if (!viaTray) return own.Transcribe(sound, null);
            short[] pcm = new short[sound.Length];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Max(-32768, Math.Min(32767, Math.Round(sound[i] * 32768f)));
            int mine;
            lock (gate) { mine = ++number; answer = null; answered.Reset(); }
            IntPtr tray = SettingsIpc.FindTray();
            bool sent = SettingsIpc.IsOurWindow(tray) && SettingsIpc.SendSpeech(tray, replies.Handle, mine, pcm);
            Array.Clear(pcm, 0, pcm.Length);
            // Loading a large model from a slow disk can take a minute.
            if (sent) answered.WaitOne(120000);
            lock (gate) return answer ?? new LocalOutcome { Error = AsrError.RunFailed, Message = "Murmur did not answer" };
        }

        private IntPtr OnReply(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            int replied;
            bool ok;
            string text;
            if (message != 0x004A /* WM_COPYDATA */ || !SettingsIpc.ReadSpeechReply(lParam, out replied, out ok, out text)) return IntPtr.Zero;
            handled = true;
            lock (gate)
            {
                if (replied != number) return IntPtr.Zero;
                answer = new LocalOutcome { Ok = ok, Text = ok ? text : "", Message = ok ? "" : text, Error = ok ? default(AsrError) : AsrError.RunFailed };
                answered.Set();
            }
            return new IntPtr(1);
        }

        public virtual void Dispose()
        {
            if (disposed) return;
            disposed = true;
            answered.Set();
            replies.Dispose();
            LocalTranscriber local = own;
            if (local != null) local.Dispose();
        }
    }
}
