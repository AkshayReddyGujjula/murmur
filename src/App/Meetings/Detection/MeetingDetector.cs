using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Murmur.App.Meetings
{
    public sealed class MeetingDetectorOptions
    {
        public Func<string, bool> AppAllowed;        // app key -> on in Settings (called on the detector thread)
        public Func<bool> IsBusy;                    // Murmur is recording a meeting or a dictation
        public int OwnPid;                           // 0 = this process
        public int DebounceMs = DetectionCoordinator.DefaultDebounceMs;
        public Func<IList<IMicActivitySource>> Sources;  // null = capture sessions + consent store
        public Func<IProcessView> ProcessViews;          // null = a fresh Toolhelp snapshot per check
    }

    // Watches for meeting apps opening the microphone and raises PromptRequested. It never
    // records anything. One dedicated MTA thread blocks in WaitAny on the sources' event
    // handles; its timeout is Infinite unless a candidate is being debounced, so an idle
    // detector has no timer and no wakeups.
    public sealed class MeetingDetector : IDisposable, IMicActivitySink
    {
        private readonly MeetingDetectorOptions _options;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private readonly ManualResetEvent _started = new ManualResetEvent(false);
        private readonly List<IMicActivitySource> _sources = new List<IMicActivitySource>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private DetectionCoordinator _coordinator;
        private Thread _thread;
        private volatile bool _timerArmed;
        private volatile int _liveAtStop = -1;
        private int _disposed;

        public event Action<MeetingMatch> PromptRequested;   // raised on the detector thread
        public event Action<string> Diagnostic;

        public MeetingDetector(MeetingDetectorOptions options)
        {
            _options = options ?? new MeetingDetectorOptions();
        }

        public bool IsRunning { get { Thread t = _thread; return t != null && t.IsAlive; } }

        // True only while a candidate is being debounced or a browser call title re-checked.
        public bool IsTimerArmed { get { return _timerArmed; } }

        // Native registrations still held. After Dispose this is the count left when the
        // thread finished releasing them (expected 0).
        public int LiveRegistrations
        {
            get
            {
                if (_liveAtStop >= 0) return _liveAtStop;
                int total = 0;
                lock (_sources) for (int i = 0; i < _sources.Count; i++) total += _sources[i].LiveRegistrations;
                return total;
            }
        }

        public void Start()
        {
            if (_thread != null) throw new InvalidOperationException("Meeting detector already started.");
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException("MeetingDetector");
            _thread = new Thread(Run);
            _thread.Name = "Murmur meeting detection";
            _thread.IsBackground = true;
            _thread.SetApartmentState(ApartmentState.MTA); // WASAPI session notifications need MTA
            _thread.Start();
        }

        public bool WaitStarted(int milliseconds)
        {
            return _started.WaitOne(milliseconds);
        }

        private void Run()
        {
            try
            {
                int ownPid = _options.OwnPid != 0 ? _options.OwnPid : Process.GetCurrentProcess().Id;
                MeetingClassifier classifier = new MeetingClassifier(ownPid);
                Func<IProcessView> views = _options.ProcessViews ?? delegate { return ProcessView.Snapshot(); };
                _coordinator = new DetectionCoordinator(
                    delegate { return _clock.ElapsedMilliseconds; },
                    delegate(int pid, string exe, out MeetingMatch match) { return classifier.Classify(views(), pid, exe, out match); },
                    _options.AppAllowed, _options.IsBusy, _options.DebounceMs);
                _coordinator.Diagnostic += Log;
                _coordinator.Prompt += delegate(MeetingMatch match)
                {
                    Action<MeetingMatch> handler = PromptRequested;
                    if (handler != null) handler(match);
                };
                IList<IMicActivitySource> candidates = _options.Sources != null ? _options.Sources() : DefaultSources();
                for (int i = 0; i < candidates.Count; i++)
                {
                    try
                    {
                        candidates[i].Start(this);
                        lock (_sources) _sources.Add(candidates[i]);
                    }
                    catch (Exception error)
                    {
                        Log("Meeting detection: " + candidates[i].Name + " unavailable (" + error.GetType().Name + ").");
                        try { candidates[i].Dispose(); } catch (Exception) { }
                    }
                }
                Log("Meeting detection on (" + _sources.Count + " signal" + (_sources.Count == 1 ? "" : "s") + ").");
                _started.Set();
                Loop();
            }
            catch (Exception error) { Log("Meeting detection stopped (" + error.GetType().Name + ")."); }
            finally
            {
                int live = 0;
                lock (_sources)
                {
                    for (int i = 0; i < _sources.Count; i++)
                    {
                        try { _sources[i].Dispose(); } catch (Exception) { }
                        live += _sources[i].LiveRegistrations;
                    }
                    _sources.Clear();
                }
                _liveAtStop = live;
                _timerArmed = false;
                _started.Set();
            }
        }

        private void Loop()
        {
            List<WaitHandle> handles = new List<WaitHandle>();
            handles.Add(_stop);
            for (int i = 0; i < _sources.Count; i++) handles.Add(_sources[i].WakeHandle);
            WaitHandle[] waits = handles.ToArray();
            while (true)
            {
                int timeout = _coordinator.NextDueMs();
                _timerArmed = timeout != Timeout.Infinite;
                int signaled = WaitHandle.WaitAny(waits, timeout);
                if (signaled == 0) return;
                if (signaled > 0 && signaled < waits.Length)
                {
                    try { _sources[signaled - 1].Service(); }
                    catch (Exception error) { Log("Meeting detection: " + _sources[signaled - 1].Name + " failed (" + error.GetType().Name + ")."); }
                }
                _coordinator.Tick();
            }
        }

        private static IList<IMicActivitySource> DefaultSources()
        {
            return new IMicActivitySource[] { new AudioSessionWatcher(), new ConsentStoreWatcher() };
        }

        // ---- IMicActivitySink (detector thread) ----

        void IMicActivitySink.Active(string key, int pid, string exeHint) { _coordinator.Active(key, pid, exeHint); }
        void IMicActivitySink.Inactive(string key) { _coordinator.Inactive(key); }
        void IMicActivitySink.Note(string line) { Log("Meeting detection: " + line + "."); }

        private void Log(string line)
        {
            Action<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(line); } catch (Exception) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Set();
            Thread thread = _thread;
            if (thread != null && thread.IsAlive && thread != Thread.CurrentThread) thread.Join(5000);
        }
    }
}
