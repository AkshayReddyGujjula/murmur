using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Core
{
    internal struct Problem
    {
        internal DateTime TimeUtc;
        internal string Text;
    }

    // The last alerts, newest first, for Settings > Advanced. Only Murmur's own fixed texts and error
    // codes are ever written here. The tray adds lines; the settings window reads and clears the file.
    internal static class ProblemLog
    {
        internal const int Limit = 20;
        private const int MaxTextLength = 200;
        private const long TrimBytes = 16384;

        internal static string PathIn(string dataDirectory) { return Path.Combine(dataDirectory, "problems.txt"); }

        internal static bool Add(string path, DateTime timeUtc, string text)
        {
            try
            {
                FileInfo file = new FileInfo(path);
                if (file.Exists && file.Length > TrimBytes) WriteAll(path, Read(path));
                File.AppendAllText(path, Line(timeUtc, text), new UTF8Encoding(false));
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static List<Problem> Read(string path)
        {
            List<Problem> problems = new List<Problem>();
            string[] lines;
            try { lines = File.Exists(path) ? File.ReadAllLines(path, Encoding.UTF8) : new string[0]; }
            catch (IOException) { return problems; }
            catch (UnauthorizedAccessException) { return problems; }
            for (int i = lines.Length - 1; i >= 0 && problems.Count < Limit; i--)
            {
                int tab = lines[i].IndexOf('\t');
                Problem problem;
                if (tab <= 0 || !DateTime.TryParseExact(lines[i].Substring(0, tab), "s", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out problem.TimeUtc)) continue;
                problem.Text = Clean(lines[i].Substring(tab + 1));
                if (problem.Text.Length > 0) problems.Add(problem);
            }
            return problems;
        }

        internal static bool Clear(string path)
        {
            try { File.Delete(path); return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void WriteAll(string path, List<Problem> newestFirst)
        {
            StringBuilder text = new StringBuilder();
            for (int i = newestFirst.Count - 1; i >= 0; i--) text.Append(Line(newestFirst[i].TimeUtc, newestFirst[i].Text));
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        }

        private static string Line(DateTime timeUtc, string text)
        {
            return timeUtc.ToString("s", CultureInfo.InvariantCulture) + "\t" + Clean(text) + "\r\n";
        }

        private static string Clean(string text)
        {
            string flat = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
            return flat.Length <= MaxTextLength ? flat : flat.Substring(0, MaxTextLength);
        }
    }
}
