using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Update
{
    // Automatic checks: about 2 minutes after the tray starts, then at most once every 24 hours,
    // counted from the last check of any kind. Only one one-shot timer is ever armed; nothing
    // polls while idle. The timer is injected (a WinForms one-shot in the tray, fake in tests).
    public sealed class UpdateScheduler
    {
        public static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
        private readonly Func<DateTime> _clock;
        private readonly Func<TimeSpan, Action, IDisposable> _scheduleOnce;
        private readonly Func<DateTime?> _lastCheckUtc;
        private readonly Func<bool> _enabled;
        private readonly Action _check;   // must record the check time, then call Rearm when done
        private DateTime _startUtc;
        private DateTime? _firedUtc;   // guards the 24 h limit even if the check time can't be saved
        private IDisposable _armed;

        public UpdateScheduler(Func<DateTime> clockUtc, Func<TimeSpan, Action, IDisposable> scheduleOnce,
            Func<DateTime?> lastCheckUtc, Func<bool> enabled, Action check)
        {
            _clock = clockUtc;
            _scheduleOnce = scheduleOnce;
            _lastCheckUtc = lastCheckUtc;
            _enabled = enabled;
            _check = check;
        }

        public static DateTime NextDue(DateTime startUtc, DateTime? lastCheckUtc, DateTime nowUtc)
        {
            DateTime due = startUtc + StartupDelay;
            // A last check in the future means the clock moved back; ignore it.
            if (lastCheckUtc.HasValue && lastCheckUtc.Value <= nowUtc + TimeSpan.FromMinutes(5) && lastCheckUtc.Value + Interval > due)
                due = lastCheckUtc.Value + Interval;
            return due;
        }

        public void Start()
        {
            _startUtc = _clock();
            Rearm();
        }

        // Arms the single timer for the next due time (after a check, or a manual check).
        public void Rearm()
        {
            DateTime now = _clock();
            Arm(NextDue(_startUtc, LastCheck(), now) - now);
        }

        private DateTime? LastCheck()
        {
            DateTime? saved = _lastCheckUtc();
            if (!_firedUtc.HasValue) return saved;
            return saved.HasValue && saved.Value > _firedUtc.Value ? saved : _firedUtc;
        }

        private void Arm(TimeSpan delay)
        {
            Stop();
            if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
            if (delay > Interval) delay = Interval;
            _armed = _scheduleOnce(delay, Fire);
        }

        private void Fire()
        {
            _armed = null;
            DateTime now = _clock();
            DateTime due = NextDue(_startUtc, LastCheck(), now);
            if (now < due - TimeSpan.FromSeconds(1)) { Arm(due - now); return; } // a manual check moved it
            if (!_enabled()) { Arm(Interval); return; }
            _firedUtc = now;
            _check();
        }

        public void Stop()
        {
            if (_armed != null) { _armed.Dispose(); _armed = null; }
        }
    }

    // <data>\app\update.ini: shared by the tray (writes check results) and the settings window
    // (writes AutoCheck). Each writer re-reads, changes its keys and replaces the file atomically.
    public sealed class UpdateState
    {
        public bool AutoCheck = true;
        public string SkipVersion = "";
        public DateTime? LastCheckUtc;
        public string LastResult = "";
        public string AvailableVersion = "";   // newest version seen by the last check, or empty
        public string PendingVersion = "";     // set just before handing over to --apply-update

        public const int MaxFileBytes = 16 * 1024;

        // Any same-user process can write update.ini: values are untrusted UI text (one line, no
        // control or direction characters, at most 300 chars), and a link or oversized file is ignored.
        public static UpdateState Load(string path)
        {
            UpdateState state = new UpdateState();
            try
            {
                if (!File.Exists(path)) return state;
                FileInfo info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxFileBytes) return state;
                foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim(), value = Clean(line.Substring(eq + 1));
                    if (key == "AutoCheck") state.AutoCheck = value != "0";
                    else if (key == "SkipVersion") state.SkipVersion = value;
                    else if (key == "LastResult") state.LastResult = value;
                    else if (key == "AvailableVersion") state.AvailableVersion = value;
                    else if (key == "PendingVersion") state.PendingVersion = value;
                    else if (key == "LastCheckUtc")
                    {
                        DateTime when;
                        if (DateTime.TryParseExact(value, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when))
                            state.LastCheckUtc = when.ToUniversalTime();
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return state;
        }

        public void Save(string path)
        {
            List<string> lines = new List<string>();
            lines.Add("AutoCheck=" + (AutoCheck ? "1" : "0"));
            lines.Add("SkipVersion=" + Clean(SkipVersion));
            lines.Add("LastCheckUtc=" + (LastCheckUtc.HasValue ? LastCheckUtc.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : ""));
            lines.Add("LastResult=" + Clean(LastResult));
            lines.Add("AvailableVersion=" + Clean(AvailableVersion));
            lines.Add("PendingVersion=" + Clean(PendingVersion));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("update.ini is a link; Murmur won't write through it.");
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temp, lines.ToArray(), new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        // Re-reads, applies one change and saves, so concurrent writers keep each other's keys.
        public static UpdateState Update(string path, Action<UpdateState> change)
        {
            UpdateState state = Load(path);
            change(state);
            try { state.Save(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return state;
        }

        internal static string Clean(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            StringBuilder flat = new StringBuilder(Math.Min(value.Length, 300));
            foreach (char c in value)
            {
                bool control = c < ' ' || (c >= '\u007F' && c <= '\u009F') || (c >= '\u200E' && c <= '\u200F')
                    || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c == '\uFEFF';
                flat.Append(control ? ' ' : c);
                if (flat.Length >= 300) break;
            }
            return flat.ToString().Trim();
        }
    }
}
