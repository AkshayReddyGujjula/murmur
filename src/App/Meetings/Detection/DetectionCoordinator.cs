using System;
using System.Collections.Generic;
using System.Threading;

namespace Murmur.App.Meetings
{
    public delegate DetectVerdict MeetingClassify(int pid, string exeHint, out MeetingMatch match);

    // The prompt state machine. Single-threaded: the detector thread calls every member.
    // It owns no timer: NextDueMs() tells the caller how long its wait may block, and is
    // Timeout.Infinite whenever nothing is pending, so an idle detector never wakes up.
    //
    //   mic session Active -> wait DebounceMs, still active? -> classify
    //   meeting + app on + no cooldown + not busy -> Prompt (once per active spell of a session)
    //   browser without a call title -> re-check every BrowserRecheckMs, for BrowserRecheckWindowMs
    //   all prompted sessions of an app end -> that app stays quiet for CooldownMs
    public sealed class DetectionCoordinator
    {
        public const int DefaultDebounceMs = 2000;
        public const int BrowserRecheckMs = 3000;
        public const int BrowserRecheckWindowMs = 60000;
        public const int CooldownMs = 120000;

        private sealed class Pending
        {
            public int Pid;
            public string Exe;
            public long FirstActive;
            public long Due;
        }

        private readonly Func<long> _clock;
        private readonly MeetingClassify _classify;
        private readonly Func<string, bool> _appAllowed;
        private readonly Func<bool> _busy;
        private readonly int _debounceMs;
        private readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _handled = new Dictionary<string, string>(StringComparer.Ordinal); // key -> app
        private readonly Dictionary<string, int> _appHandled = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _cooldownUntil = new Dictionary<string, long>(StringComparer.Ordinal);

        public event Action<MeetingMatch> Prompt;
        public event Action<string> Diagnostic;

        public DetectionCoordinator(Func<long> clockMs, MeetingClassify classify, Func<string, bool> appAllowed, Func<bool> busy, int debounceMs)
        {
            if (clockMs == null) throw new ArgumentNullException("clockMs");
            if (classify == null) throw new ArgumentNullException("classify");
            _clock = clockMs;
            _classify = classify;
            _appAllowed = appAllowed ?? delegate { return true; };
            _busy = busy ?? delegate { return false; };
            _debounceMs = Math.Max(0, debounceMs);
        }

        public int PendingCount { get { return _pending.Count; } }
        public int HandledCount { get { return _handled.Count; } }

        // A capture session (or ConsentStore entry) became active.
        public void Active(string key, int pid, string exeHint)
        {
            if (String.IsNullOrEmpty(key) || _pending.ContainsKey(key) || _handled.ContainsKey(key)) return;
            long now = _clock();
            Pending p = new Pending();
            p.Pid = pid;
            p.Exe = exeHint;
            p.FirstActive = now;
            p.Due = now + _debounceMs;
            _pending[key] = p;
        }

        // The session went inactive, expired, or disconnected. Mute does not end a session.
        public void Inactive(string key)
        {
            if (String.IsNullOrEmpty(key)) return;
            _pending.Remove(key);
            string app;
            if (!_handled.TryGetValue(key, out app)) return;
            _handled.Remove(key);
            int count;
            _appHandled.TryGetValue(app, out count);
            count--;
            if (count > 0) { _appHandled[app] = count; return; }
            _appHandled.Remove(app);
            _cooldownUntil[app] = _clock() + CooldownMs;
        }

        // Milliseconds until Tick has work, or Timeout.Infinite when nothing is pending.
        public int NextDueMs()
        {
            if (_pending.Count == 0) return Timeout.Infinite;
            long now = _clock();
            long min = long.MaxValue;
            foreach (Pending p in _pending.Values) if (p.Due < min) min = p.Due;
            long wait = min - now;
            if (wait <= 0) return 0;
            return wait > int.MaxValue ? int.MaxValue : (int)wait;
        }

        public void Tick()
        {
            if (_pending.Count == 0) return;
            long now = _clock();
            List<string> due = new List<string>();
            foreach (KeyValuePair<string, Pending> entry in _pending)
                if (entry.Value.Due <= now) due.Add(entry.Key);
            for (int i = 0; i < due.Count; i++)
            {
                Pending p;
                if (!_pending.TryGetValue(due[i], out p)) continue;
                _pending.Remove(due[i]);
                Evaluate(due[i], p, now);
            }
        }

        private void Evaluate(string key, Pending p, long now)
        {
            MeetingMatch match;
            DetectVerdict verdict;
            try { verdict = _classify(p.Pid, p.Exe, out match); }
            catch (Exception error)
            {
                Log("classification failed (" + error.GetType().Name + ")");
                return;
            }
            if (verdict == DetectVerdict.BrowserNoCall)
            {
                if (now - p.FirstActive < BrowserRecheckWindowMs)
                {
                    p.Due = now + BrowserRecheckMs;
                    _pending[key] = p;
                }
                else Log("browser mic use without a call window; stopped checking");
                return;
            }
            if (verdict != DetectVerdict.Meeting || match == null || match.App == null)
            {
                Log((p.Exe ?? "process") + " ignored (" + verdict + ")");
                return;
            }
            string app = match.App.Key;
            if (!_appAllowed(app)) { Log(app + " is turned off for meeting prompts"); return; }

            string reason = null;
            if (_appHandled.ContainsKey(app)) reason = "already asked for this meeting";
            else
            {
                long until;
                if (_cooldownUntil.TryGetValue(app, out until) && now < until) reason = "cooldown";
                else if (_busy()) reason = "Murmur is recording";
            }
            MarkHandled(key, app);
            if (reason != null) { Log(app + " prompt suppressed (" + reason + ")"); return; }
            Log(app + " meeting detected; asking");
            Action<MeetingMatch> handler = Prompt;
            if (handler != null) handler(match);
        }

        private void MarkHandled(string key, string app)
        {
            _handled[key] = app;
            int count;
            _appHandled.TryGetValue(app, out count);
            _appHandled[app] = count + 1;
        }

        private void Log(string line)
        {
            Action<string> handler = Diagnostic;
            if (handler != null) handler("Meeting detection: " + line + ".");
        }
    }
}
