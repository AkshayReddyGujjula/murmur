using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Murmur.App.Core
{
    // Which engine produced a take. Auto rescues count as Local because the text really
    // came from the local model.
    public enum StatsEngine
    {
        Claude = 0,
        Local = 1
    }

    public sealed class UsageStatsTotals
    {
        public long Words;
        public long Characters;
        public long DurationMs;
        public long Takes;
        public long ClaudeTakes;
        public long LocalTakes;

        public double WordsPerMinute
        {
            get { return UsageStats.WordsPerMinute(Words, DurationMs); }
        }
    }

    public sealed class UsageStatsDay
    {
        internal UsageStatsDay(DateTime day)
        {
            Day = day.Date;
        }

        public DateTime Day { get; private set; }
        public long Words { get; internal set; }
        public long Characters { get; internal set; }
        public long DurationMs { get; internal set; }
        public long Takes { get; internal set; }
        public long ClaudeTakes { get; internal set; }
        public long LocalTakes { get; internal set; }

        public double WordsPerMinute
        {
            get { return UsageStats.WordsPerMinute(Words, DurationMs); }
        }
    }

    // A read-only view for the window. The tray keeps its own mutable totals; the settings
    // process reads the file and gets one of these without touching the tray's state.
    public sealed class UsageStatsSnapshot
    {
        private readonly Dictionary<DateTime, UsageStatsDay> _byDay;

        internal UsageStatsSnapshot(DateTime today, UsageStatsTotals todayTotals, UsageStatsTotals weekTotals,
            UsageStatsTotals allTime, List<UsageStatsDay> days)
        {
            Today = today;
            TodayTotals = todayTotals;
            WeekTotals = weekTotals;
            AllTime = allTime;
            Days = days.AsReadOnly();
            _byDay = new Dictionary<DateTime, UsageStatsDay>();
            foreach (UsageStatsDay day in days) _byDay[day.Day] = day;
        }

        public DateTime Today { get; private set; }
        public UsageStatsTotals TodayTotals { get; private set; }
        public UsageStatsTotals WeekTotals { get; private set; }
        public UsageStatsTotals AllTime { get; private set; }
        public IList<UsageStatsDay> Days { get; private set; }

        public UsageStatsDay Day(DateTime localDay)
        {
            UsageStatsDay day;
            return _byDay.TryGetValue(localDay.Date, out day) ? day : null;
        }
    }

    // Aggregates only: no transcript text ever reaches this file. The tray records a take
    // in memory (microseconds) and a debounced timer writes the small file later. Reads are
    // tolerant of a missing, busy or corrupt file so the settings process never fails with it.
    public sealed class UsageStats : IDisposable
    {
        public const int MaxDays = 365;
        private const int WriteDelayMs = 1500;
        private const int MaxFileLines = 4096;
        private const string Header = "MurmurStats 1";

        private readonly string _path;
        private readonly Func<DateTime> _clock;
        private readonly object _lock = new object();
        private readonly object _writeLock = new object();
        private readonly Dictionary<DateTime, UsageStatsDay> _days = new Dictionary<DateTime, UsageStatsDay>();
        private UsageStatsTotals _allTime = new UsageStatsTotals();
        private Timer _timer;
        private bool _enabled, _dirty, _timerArmed, _disposed;
        private DateTime _prunedDay = DateTime.MinValue;

        public UsageStats(string path) : this(path, null) { }

        public UsageStats(string path, Func<DateTime> clock)
        {
            _path = path;
            _clock = clock == null ? new Func<DateTime>(delegate { return DateTime.Now; }) : clock;
            Enabled = true;
            Load();
            if (_dirty && Enabled) ArmTimer();
        }

        public bool Enabled
        {
            get
            {
                lock (_lock) return _enabled;
            }
            set
            {
                bool arm;
                lock (_lock)
                {
                    _enabled = value;
                    arm = value && _dirty && !_disposed;
                }
                if (arm) ArmTimer();
            }
        }

        // Called on the UI thread after a take. It only touches the in-memory totals and
        // arms the background writer; it never waits for the disk.
        public void Record(int words, int characters, long durationMs, StatsEngine engine)
        {
            Record(_clock(), words, characters, durationMs, engine);
        }

        public void Record(DateTime localTime, int words, int characters, long durationMs, StatsEngine engine)
        {
            if (!Enabled) return;
            if (words < 0) words = 0;
            if (characters < 0) characters = 0;
            if (durationMs < 0) durationMs = 0;
            DateTime day = localTime.Date;
            lock (_lock)
            {
                if (_disposed || !_enabled) return;
                DateTime reference = day > _prunedDay ? day : _prunedDay;
                if (reference != _prunedDay)
                {
                    PruneLocked(reference);
                    _prunedDay = reference;
                }
                UsageStatsDay entry;
                if (!_days.TryGetValue(day, out entry))
                {
                    entry = new UsageStatsDay(day);
                    _days[day] = entry;
                }
                entry.Words += words;
                entry.Characters += characters;
                entry.DurationMs += durationMs;
                entry.Takes++;
                _allTime.Words += words;
                _allTime.Characters += characters;
                _allTime.DurationMs += durationMs;
                _allTime.Takes++;
                if (engine == StatsEngine.Local)
                {
                    entry.LocalTakes++;
                    _allTime.LocalTakes++;
                }
                else
                {
                    entry.ClaudeTakes++;
                    _allTime.ClaudeTakes++;
                }
                _dirty = true;
            }
            ArmTimer();
        }

        public UsageStatsSnapshot Snapshot()
        {
            return Snapshot(_clock().Date);
        }

        public UsageStatsSnapshot Snapshot(DateTime localToday)
        {
            lock (_lock)
            {
                Dictionary<DateTime, UsageStatsDay> days = new Dictionary<DateTime, UsageStatsDay>();
                foreach (KeyValuePair<DateTime, UsageStatsDay> pair in _days) days[pair.Key] = CopyDay(pair.Value);
                return BuildSnapshot(days, CopyTotals(_allTime), true, localToday.Date);
            }
        }

        // The settings process's path: parse the file, keep no timer and never write it.
        public static UsageStatsSnapshot Read(string path)
        {
            return Read(path, DateTime.Now);
        }

        public static UsageStatsSnapshot Read(string path, DateTime localToday)
        {
            StatsFile file = ParseFile(path);
            return BuildSnapshot(file.Days, file.AllTime, file.HasAllTime, localToday.Date);
        }

        public void Flush()
        {
            if (String.IsNullOrEmpty(_path)) return;
            lock (_writeLock)
            {
                UsageStatsTotals all;
                List<UsageStatsDay> days;
                lock (_lock)
                {
                    if (!_dirty) return;
                    _dirty = false;
                    all = CopyTotals(_allTime);
                    days = new List<UsageStatsDay>();
                    foreach (UsageStatsDay day in _days.Values) days.Add(CopyDay(day));
                }
                try
                {
                    WriteFile(_path, all, days);
                }
                catch (Exception)
                {
                    lock (_lock) { _dirty = true; }
                }
            }
        }

        public void Reset()
        {
            lock (_writeLock)
            {
                lock (_lock)
                {
                    _days.Clear();
                    _allTime = new UsageStatsTotals();
                    _dirty = false;
                    _prunedDay = DateTime.MinValue;
                }
                if (String.IsNullOrEmpty(_path)) return;
                try { if (File.Exists(_path)) File.Delete(_path); }
                catch (Exception) { }
                try { if (File.Exists(_path + ".tmp")) File.Delete(_path + ".tmp"); }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            Timer timer;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                timer = _timer;
                _timer = null;
            }
            if (timer != null) timer.Dispose();
            Flush();
        }

        private void Load()
        {
            if (String.IsNullOrEmpty(_path)) return;
            StatsFile file = ParseFile(_path);
            DateTime today = _clock().Date;
            DateTime oldest = today.AddDays(1 - MaxDays);
            Dictionary<DateTime, UsageStatsDay> kept = new Dictionary<DateTime, UsageStatsDay>();
            foreach (KeyValuePair<DateTime, UsageStatsDay> pair in file.Days)
                if (pair.Key >= oldest && pair.Key <= today) kept[pair.Key] = CopyDay(pair.Value);
            UsageStatsTotals all = file.HasAllTime ? CopyTotals(file.AllTime) : new UsageStatsTotals();
            if (!file.HasAllTime)
                foreach (UsageStatsDay day in file.Days.Values) AddTo(all, day);
            lock (_lock)
            {
                _days.Clear();
                foreach (KeyValuePair<DateTime, UsageStatsDay> pair in kept) _days[pair.Key] = pair.Value;
                _allTime = all;
                _dirty = kept.Count != file.Days.Count;
                _prunedDay = today;
            }
        }

        private void PruneLocked(DateTime today)
        {
            DateTime oldest = today.AddDays(1 - MaxDays);
            List<DateTime> expired = null;
            foreach (DateTime day in _days.Keys)
            {
                if (day >= oldest && day <= today) continue;
                if (expired == null) expired = new List<DateTime>();
                expired.Add(day);
            }
            if (expired == null) return;
            foreach (DateTime day in expired) _days.Remove(day);
            _dirty = true;
        }

        private void ArmTimer()
        {
            if (_disposed || String.IsNullOrEmpty(_path)) return;
            bool arm = false;
            lock (_lock)
            {
                if (_disposed || _timerArmed) return;
                _timerArmed = true;
                arm = true;
            }
            if (!arm) return;
            Timer timer;
            lock (_lock)
            {
                if (_timer == null) _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
                timer = _timer;
            }
            try { timer.Change(WriteDelayMs, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }

        private void OnTimer(object state)
        {
            lock (_lock) { _timerArmed = false; }
            try { Flush(); }
            catch (Exception) { }
        }

        private static UsageStatsSnapshot BuildSnapshot(Dictionary<DateTime, UsageStatsDay> source,
            UsageStatsTotals lifetime, bool hasLifetime, DateTime today)
        {
            DateTime oldest = today.AddDays(1 - MaxDays);
            DateTime weekStart = WeekStart(today);
            UsageStatsTotals all = hasLifetime ? CopyTotals(lifetime) : new UsageStatsTotals();
            UsageStatsTotals week = new UsageStatsTotals();
            UsageStatsTotals todayTotals = new UsageStatsTotals();
            List<UsageStatsDay> days = new List<UsageStatsDay>();
            foreach (KeyValuePair<DateTime, UsageStatsDay> pair in source)
            {
                DateTime day = pair.Key.Date;
                if (!hasLifetime) AddTo(all, pair.Value);
                if (day < oldest || day > today) continue;
                UsageStatsDay copy = CopyDay(pair.Value);
                days.Add(copy);
                if (day == today) AddTo(todayTotals, copy);
                if (day >= weekStart) AddTo(week, copy);
            }
            days.Sort(delegate(UsageStatsDay left, UsageStatsDay right) { return left.Day.CompareTo(right.Day); });
            return new UsageStatsSnapshot(today, todayTotals, week, all, days);
        }

        // Monday starts the local calendar week.
        public static DateTime WeekStart(DateTime localDay)
        {
            DateTime day = localDay.Date;
            int offset = ((int)day.DayOfWeek + 6) % 7;
            return day.AddDays(-offset);
        }

        public static int CountWords(string text)
        {
            if (String.IsNullOrEmpty(text)) return 0;
            int words = 0;
            bool inWord = false;
            for (int i = 0; i < text.Length; i++)
            {
                if (Char.IsWhiteSpace(text[i]))
                {
                    inWord = false;
                }
                else if (!inWord)
                {
                    words++;
                    inWord = true;
                }
            }
            return words;
        }

        public static double WordsPerMinute(long words, long durationMs)
        {
            if (words <= 0 || durationMs <= 0) return 0.0;
            return words * 60000.0 / durationMs;
        }

        // Time typing the same words at typingWpm minus the time spent speaking. A slow
        // take saves nothing rather than showing a negative figure. Zero inputs stay zero.
        public static long TimeSavedMs(long words, long speakingMs, int typingWpm)
        {
            if (words <= 0 || typingWpm <= 0) return 0;
            if (speakingMs < 0) speakingMs = 0;
            double typingMs = words * 60000.0 / typingWpm;
            double saved = typingMs - speakingMs;
            if (saved <= 0) return 0;
            if (saved >= long.MaxValue) return long.MaxValue;
            return (long)saved;
        }

        private static void AddTo(UsageStatsTotals target, UsageStatsTotals source)
        {
            target.Words += source.Words;
            target.Characters += source.Characters;
            target.DurationMs += source.DurationMs;
            target.Takes += source.Takes;
            target.ClaudeTakes += source.ClaudeTakes;
            target.LocalTakes += source.LocalTakes;
        }

        private static void AddTo(UsageStatsTotals target, UsageStatsDay source)
        {
            target.Words += source.Words;
            target.Characters += source.Characters;
            target.DurationMs += source.DurationMs;
            target.Takes += source.Takes;
            target.ClaudeTakes += source.ClaudeTakes;
            target.LocalTakes += source.LocalTakes;
        }

        private static UsageStatsTotals CopyTotals(UsageStatsTotals source)
        {
            UsageStatsTotals copy = new UsageStatsTotals();
            if (source != null) AddTo(copy, source);
            return copy;
        }

        private static UsageStatsDay CopyDay(UsageStatsDay source)
        {
            UsageStatsDay copy = new UsageStatsDay(source.Day);
            copy.Words = source.Words;
            copy.Characters = source.Characters;
            copy.DurationMs = source.DurationMs;
            copy.Takes = source.Takes;
            copy.ClaudeTakes = source.ClaudeTakes;
            copy.LocalTakes = source.LocalTakes;
            return copy;
        }

        private sealed class StatsFile
        {
            public readonly Dictionary<DateTime, UsageStatsDay> Days = new Dictionary<DateTime, UsageStatsDay>();
            public UsageStatsTotals AllTime = new UsageStatsTotals();
            public bool HasAllTime;
        }

        private static StatsFile ParseFile(string path)
        {
            StatsFile file = new StatsFile();
            if (String.IsNullOrEmpty(path)) return file;
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    string header = reader.ReadLine();
                    if (header == null || header.Trim() != Header) return new StatsFile();
                    int lines = 0;
                    while (!reader.EndOfStream && lines < MaxFileLines)
                    {
                        string line = reader.ReadLine();
                        lines++;
                        if (String.IsNullOrEmpty(line) || line.Length > 512) continue;
                        string[] parts = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 7 && parts[0] == "A")
                        {
                            long words, characters, duration, takes, claude, local;
                            if (!TryReadLong(parts[1], out words) || !TryReadLong(parts[2], out characters)
                                || !TryReadLong(parts[3], out duration) || !TryReadLong(parts[4], out takes)
                                || !TryReadLong(parts[5], out claude) || !TryReadLong(parts[6], out local)) continue;
                            file.AllTime.Words = words;
                            file.AllTime.Characters = characters;
                            file.AllTime.DurationMs = duration;
                            file.AllTime.Takes = takes;
                            file.AllTime.ClaudeTakes = claude;
                            file.AllTime.LocalTakes = local;
                            file.HasAllTime = true;
                        }
                        else if (parts.Length == 8 && parts[0] == "D")
                        {
                            DateTime day;
                            if (!DateTime.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out day)) continue;
                            long words, characters, duration, takes, claude, local;
                            if (!TryReadLong(parts[2], out words) || !TryReadLong(parts[3], out characters)
                                || !TryReadLong(parts[4], out duration) || !TryReadLong(parts[5], out takes)
                                || !TryReadLong(parts[6], out claude) || !TryReadLong(parts[7], out local)) continue;
                            UsageStatsDay entry = new UsageStatsDay(day);
                            entry.Words = words;
                            entry.Characters = characters;
                            entry.DurationMs = duration;
                            entry.Takes = takes;
                            entry.ClaudeTakes = claude;
                            entry.LocalTakes = local;
                            file.Days[entry.Day] = entry;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Missing, locked, truncated or otherwise unreadable: an empty view.
                return new StatsFile();
            }
            return file;
        }

        private static bool TryReadLong(string value, out long result)
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) && result >= 0;
        }

        private static void WriteFile(string path, UsageStatsTotals all, List<UsageStatsDay> days)
        {
            string directory = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            days.Sort(delegate(UsageStatsDay left, UsageStatsDay right) { return left.Day.CompareTo(right.Day); });
            StringBuilder text = new StringBuilder();
            text.Append(Header).Append('\n');
            AppendLine(text, "A", null, all.Words, all.Characters, all.DurationMs, all.Takes, all.ClaudeTakes, all.LocalTakes);
            foreach (UsageStatsDay day in days)
                AppendLine(text, "D", day.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    day.Words, day.Characters, day.DurationMs, day.Takes, day.ClaudeTakes, day.LocalTakes);
            string temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception)
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch (Exception) { }
                throw;
            }
        }

        private static void AppendLine(StringBuilder text, string tag, string day,
            long words, long characters, long durationMs, long takes, long claude, long local)
        {
            text.Append(tag);
            if (day != null) text.Append(' ').Append(day);
            text.Append(' ').Append(words.ToString(CultureInfo.InvariantCulture));
            text.Append(' ').Append(characters.ToString(CultureInfo.InvariantCulture));
            text.Append(' ').Append(durationMs.ToString(CultureInfo.InvariantCulture));
            text.Append(' ').Append(takes.ToString(CultureInfo.InvariantCulture));
            text.Append(' ').Append(claude.ToString(CultureInfo.InvariantCulture));
            text.Append(' ').Append(local.ToString(CultureInfo.InvariantCulture));
            text.Append('\n');
        }
    }
}
