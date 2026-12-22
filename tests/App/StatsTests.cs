using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Murmur.App.Core;

namespace Murmur.Tests.App
{
    internal static class StatsTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        public static int Main()
        {
            string baseDir = Path.Combine(Path.GetTempPath(), "murmur-stats-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(baseDir);
                TestAggregation(baseDir);
                TestRollover(baseDir);
                TestTrim(baseDir);
                TestMaths();
                TestRoundTripAndCorrupt(baseDir);
                TestOldFile(baseDir);
                TestToggle(baseDir);
                TestPerformance(baseDir);
                TestSettings(baseDir);
                Console.WriteLine("PASS: usage stats aggregation, day rollover, 365-day trim, WPM/time-saved maths, "
                    + "file round-trip, corrupt tolerance, toggle and 10k-take recording speed (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
            finally
            {
                try { Directory.Delete(baseDir, true); }
                catch (Exception) { }
            }
        }

        private static void TestAggregation(string baseDir)
        {
            DateTime wednesday = new DateTime(2026, 12, 9);
            DateTime monday = new DateTime(2026, 12, 7);
            DateTime sunday = new DateTime(2026, 12, 6);
            Func<DateTime> clock = delegate { return wednesday; };
            string path = Path.Combine(baseDir, "aggregation.dat");
            using (UsageStats stats = new UsageStats(path, clock))
            {
                stats.Record(monday, 5, 25, 10000);
                stats.Record(sunday, 7, 35, 10000);
                stats.Record(wednesday, 10, 50, 60000);
                stats.Record(wednesday, 20, 100, 30000);
                UsageStatsSnapshot snapshot = stats.Snapshot(wednesday);
                Check(snapshot.TodayTotals.Words == 30, "today words aggregate");
                Check(snapshot.TodayTotals.Characters == 150, "today characters aggregate");
                Check(snapshot.TodayTotals.Takes == 2, "today take count");
                Check(snapshot.TodayTotals.OtherTakes == 0 && snapshot.TodayTotals.LocalTakes == 2, "today every take is local");
                Check(snapshot.WeekTotals.Words == 35, "this week starts on Monday");
                Check(snapshot.AllTime.Words == 42, "all-time words include older days");
                Check(snapshot.AllTime.Characters == 210, "all-time characters");
                Check(snapshot.AllTime.Takes == 4, "all-time take count");
                Check(snapshot.AllTime.OtherTakes == 0 && snapshot.AllTime.LocalTakes == 4, "all-time every take is local");
                Check(Math.Abs(snapshot.AllTime.WordsPerMinute - (42 * 60000.0 / 110000.0)) < 0.0001, "all-time speaking speed");
                Check(snapshot.Day(sunday) != null && snapshot.Day(sunday).Words == 7, "older day remains addressable");
                Check(snapshot.Day(new DateTime(2026, 12, 8)) == null, "empty day has no bucket");
                Check(UsageStats.WeekStart(wednesday) == monday, "week starts Monday");
            }
        }

        private static void TestRollover(string baseDir)
        {
            DateTime now = new DateTime(2026, 12, 9, 23, 59, 0);
            Func<DateTime> clock = delegate { return now; };
            string path = Path.Combine(baseDir, "rollover.dat");
            using (UsageStats stats = new UsageStats(path, clock))
            {
                stats.Record(100, 500, 60000);
                now = new DateTime(2026, 12, 10, 0, 1, 0);
                stats.Record(50, 250, 30000);
                UsageStatsSnapshot snapshot = stats.Snapshot();
                Check(snapshot.Today == new DateTime(2026, 12, 10), "today follows the local calendar");
                Check(snapshot.TodayTotals.Words == 50, "after midnight only the new day is today");
                Check(snapshot.Day(new DateTime(2026, 12, 9)) != null, "yesterday keeps its bucket");
                Check(snapshot.Day(new DateTime(2026, 12, 9)).Words == 100, "yesterday words");
                Check(snapshot.WeekTotals.Words == 150, "this week spans the rollover");
                Check(snapshot.AllTime.Words == 150, "all time spans the rollover");
            }
        }

        private static void TestTrim(string baseDir)
        {
            DateTime today = new DateTime(2026, 12, 10);
            Func<DateTime> clock = delegate { return today; };
            string path = Path.Combine(baseDir, "trim.dat");
            StringBuilder text = new StringBuilder();
            text.Append("MurmurStats 1\n");
            for (int offset = -400; offset <= 0; offset++)
            {
                DateTime day = today.AddDays(offset);
                text.Append("D ").Append(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .Append(" 1 2 1000 1 1 0\n");
            }
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
            using (UsageStats stats = new UsageStats(path, clock))
            {
                stats.Flush(); // the load found expired buckets, so it saves the trimmed file
                UsageStatsSnapshot snapshot = stats.Snapshot(today);
                Check(snapshot.Days.Count == UsageStats.MaxDays, "365 daily buckets are kept");
                Check(snapshot.Days[0].Day == today.AddDays(-364), "oldest kept day is 364 days back");
                Check(snapshot.Days[snapshot.Days.Count - 1].Day == today, "today is the newest bucket");
                Check(snapshot.Day(today.AddDays(-400)) == null, "expired day is gone from the view");
                Check(snapshot.AllTime.Words == 401, "all-time total survives the trim");
            }
            string[] lines = File.ReadAllLines(path);
            Check(lines.Length == 367, "trimmed file holds the header, all-time line and 365 days");
            Check(lines[0] == "MurmurStats 1" && lines[1].StartsWith("A 401 "), "trimmed file has the all-time aggregate");
            Check(!File.ReadAllText(path).Contains(today.AddDays(-365).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                "day just outside the window was removed from the file");
        }

        private static void TestMaths()
        {
            Check(UsageStats.CountWords(" hello,  world\nagain ") == 3, "word count ignores whitespace runs");
            Check(UsageStats.CountWords("") == 0 && UsageStats.CountWords("   ") == 0, "empty text has no words");
            Check(UsageStats.WordsPerMinute(0, 0) == 0, "zero words and zero duration is zero WPM");
            Check(UsageStats.WordsPerMinute(100, 0) == 0, "zero duration does not divide by zero");
            Check(UsageStats.WordsPerMinute(0, 60000) == 0, "zero words is zero WPM");
            Check(Math.Abs(UsageStats.WordsPerMinute(120, 60000) - 120.0) < 0.0001, "120 words in a minute is 120 WPM");
            Check(Math.Abs(UsageStats.WordsPerMinute(80, 60000) - 80.0) < 0.0001, "80 words in a minute is 80 WPM");
            Check(UsageStats.TimeSavedMs(0, 0, 40) == 0, "no words saves no time");
            Check(UsageStats.TimeSavedMs(40, 60000, 40) == 0, "typing as fast as speaking saves nothing");
            Check(UsageStats.TimeSavedMs(80, 60000, 40) == 60000, "80 words at 40 WPM saves one minute");
            Check(UsageStats.TimeSavedMs(10, 0, 40) == 15000, "time saved works with zero speaking duration");
            Check(UsageStats.TimeSavedMs(10, 20000, 40) == 0, "a slow take never reports negative savings");
            Check(UsageStats.TimeSavedMs(40, 60000, 0) == 0, "zero typing speed is safe");
        }

        private static void TestRoundTripAndCorrupt(string baseDir)
        {
            DateTime today = new DateTime(2026, 12, 10);
            Func<DateTime> clock = delegate { return today; };
            string path = Path.Combine(baseDir, "roundtrip.dat");
            using (UsageStats stats = new UsageStats(path, clock))
            {
                stats.Record(today, 123, 678, 4567);
                stats.Record(today.AddDays(-1), 45, 210, 3000);
                stats.Flush();
            }
            using (UsageStats reloaded = new UsageStats(path, clock))
            {
                UsageStatsSnapshot snapshot = reloaded.Snapshot(today);
                Check(snapshot.AllTime.Words == 168, "round-trip all-time words");
                Check(snapshot.AllTime.Characters == 888, "round-trip characters");
                Check(snapshot.AllTime.DurationMs == 7567, "round-trip duration");
                Check(snapshot.AllTime.Takes == 2, "round-trip takes");
                Check(snapshot.AllTime.OtherTakes == 0 && snapshot.AllTime.LocalTakes == 2, "round-trip local takes");
                Check(snapshot.Days.Count == 2, "round-trip daily buckets");
                Check(snapshot.Day(today).Words == 123 && snapshot.Day(today.AddDays(-1)).Words == 45, "round-trip per-day words");
            }

            string corruptPath = Path.Combine(baseDir, "corrupt.dat");
            File.WriteAllText(corruptPath, "this is not a stats file\nD nonsense\n", new UTF8Encoding(false));
            using (UsageStats corrupt = new UsageStats(corruptPath, clock))
            {
                UsageStatsSnapshot empty = corrupt.Snapshot(today);
                Check(empty.AllTime.Takes == 0 && empty.Days.Count == 0, "corrupt file reads as empty");
                corrupt.Record(today, 9, 42, 1000);
                corrupt.Flush();
            }
            Check(File.ReadAllText(corruptPath).StartsWith("MurmurStats 1"), "recording after a corrupt file rewrites a valid file");
            Check(UsageStats.Read(corruptPath, today).AllTime.Words == 9, "rewritten corrupt file reads back");

            string headerOnly = Path.Combine(baseDir, "header-only.dat");
            File.WriteAllText(headerOnly, "MurmurStats 1\nD 2026-99-99 1 1 1 1 1 0\nD 2026-12-01 bad 1 1 1 1 0\n", new UTF8Encoding(false));
            UsageStatsSnapshot tolerated = UsageStats.Read(headerOnly, today);
            Check(tolerated.AllTime.Takes == 0 && tolerated.Days.Count == 0, "bad rows are ignored, not thrown");

            string missing = Path.Combine(baseDir, "never-written.dat");
            Check(UsageStats.Read(missing, today).AllTime.Takes == 0, "missing file reads as empty");
        }

        // A file of Murmur up to 0.4.1 also counts takes of an engine that is gone: nothing of it is lost.
        private static void TestOldFile(string baseDir)
        {
            DateTime today = new DateTime(2026, 12, 10);
            Func<DateTime> clock = delegate { return today; };
            string path = Path.Combine(baseDir, "old.dat");
            string text = "MurmurStats 1\nA 1000 5000 600000 12 9 3\nD 2026-12-08 400 2000 240000 5 5 0\nD 2026-12-09 100 500 60000 2 1 1\n";
            File.WriteAllText(path, text, new UTF8Encoding(false));
            UsageStatsSnapshot seen = UsageStats.Read(path, today);
            Check(seen.AllTime.Words == 1000 && seen.AllTime.Takes == 12 && seen.AllTime.OtherTakes == 9 && seen.AllTime.LocalTakes == 3, "old all-time totals load");
            Check(seen.Day(new DateTime(2026, 12, 8)).Words == 400 && seen.Day(new DateTime(2026, 12, 9)).Takes == 2, "old days load");
            using (UsageStats stats = new UsageStats(path, clock))
            {
                stats.Record(today, 10, 50, 5000);
                stats.Flush();
            }
            Check(File.ReadAllText(path) == "MurmurStats 1\nA 1010 5050 605000 13 9 4\nD 2026-12-08 400 2000 240000 5 5 0\nD 2026-12-09 100 500 60000 2 1 1\nD 2026-12-10 10 50 5000 1 0 1\n",
                "a new take is added and the old counts are written back unchanged");
        }

        private static void TestToggle(string baseDir)
        {
            DateTime today = new DateTime(2026, 12, 10);
            Func<DateTime> clock = delegate { return today; };
            string path = Path.Combine(baseDir, "toggle.dat");
            using (UsageStats stats = new UsageStats(path, clock))
            {
                stats.Enabled = false;
                stats.Record(today, 50, 250, 30000);
                stats.Flush();
                Check(stats.Snapshot(today).AllTime.Takes == 0, "disabled stats record nothing");
                Check(!File.Exists(path), "disabled stats write no file");
                stats.Enabled = true;
                stats.Record(today, 10, 50, 5000);
                stats.Flush();
                Check(File.Exists(path), "enabled stats write the file");
                stats.Enabled = false;
                stats.Record(today, 99, 400, 10000);
                stats.Flush();
            }
            UsageStatsSnapshot snapshot = UsageStats.Read(path, today);
            Check(snapshot.AllTime.Takes == 1 && snapshot.AllTime.Words == 10, "turning stats off stops recording but keeps saved totals");
            using (UsageStats reset = new UsageStats(path, clock))
            {
                reset.Reset();
                Check(reset.Snapshot(today).AllTime.Takes == 0, "reset clears the in-memory totals");
                Check(!File.Exists(path), "reset deletes the file");
            }
        }

        private static void TestPerformance(string baseDir)
        {
            DateTime today = new DateTime(2026, 12, 10);
            Func<DateTime> clock = delegate { return today; };
            string path = Path.Combine(baseDir, "performance.dat");
            using (UsageStats stats = new UsageStats(path, clock))
            {
                const string sample = "one two three four five six seven eight nine ten eleven twelve";
                int words = UsageStats.CountWords(sample);
                for (int i = 0; i < 100; i++) stats.Record(today, words, sample.Length, 2000);
                Stopwatch watch = Stopwatch.StartNew();
                for (int i = 0; i < 10000; i++)
                    stats.Record(today, words, sample.Length, 2000);
                watch.Stop();
                Check(watch.ElapsedMilliseconds < 50, "10k takes recorded in under 50 ms (took " + watch.ElapsedMilliseconds + " ms)");
                Check(stats.Snapshot(today).AllTime.Takes == 10100, "performance loop recorded every take");
            }
        }

        private static void TestSettings(string baseDir)
        {
            AppSettings defaults = new AppSettings();
            Check(defaults.KeepStats, "keep usage stats defaults on");
            Check(defaults.StatsTypingWpm == 40, "typing speed defaults to 40 WPM");
            string path = Path.Combine(baseDir, "settings.ini");
            defaults.KeepStats = false;
            defaults.StatsTypingWpm = 65;
            defaults.Save(path);
            AppSettings loaded = AppSettings.Load(path);
            Check(!loaded.KeepStats, "keep usage stats round-trips");
            Check(loaded.StatsTypingWpm == 65, "typing speed round-trips");
            File.WriteAllText(path, "AutoPaste=true\r\n", new UTF8Encoding(false));
            AppSettings old = AppSettings.Load(path);
            Check(old.KeepStats && old.StatsTypingWpm == 40, "older settings files default stats on at 40 WPM");
            old.StatsTypingWpm = 1000;
            old.Save(path);
            Check(AppSettings.Load(path).StatsTypingWpm == 200, "typing speed is clamped");
        }
    }
}
