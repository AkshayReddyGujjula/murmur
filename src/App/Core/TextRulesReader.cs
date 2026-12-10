using System;
using System.IO;
using System.Text;

namespace Murmur.App.Core
{
    public enum TextRulesReadStatus { Loaded, Missing, Invalid, Busy }

    // Reads text-rules.json for the tray's reload without disabling all rules
    // on a passing editor lock. Missing and Invalid give defaults; Busy means
    // keep the last good rules and retry on the next take.
    public static class TextRulesReader
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        public static TextRulesReadStatus Read(string path, AppLog log, out TextRules rules)
        {
            rules = null;
            byte[] bytes;
            try
            {
                // ReadWrite|Delete: an editor that merely keeps a write handle
                // open does not stop the read.
                using (FileStream file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = file.Length;
                    if (length > TextRules.MaxFileBytes) return Invalid(log, out rules);
                    bytes = new byte[length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = file.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read != bytes.Length || file.Length != length) return TextRulesReadStatus.Busy;
                }
            }
            catch (FileNotFoundException) { rules = new TextRules(); return TextRulesReadStatus.Missing; }
            catch (DirectoryNotFoundException) { rules = new TextRules(); return TextRulesReadStatus.Missing; }
            catch (IOException) { return TextRulesReadStatus.Busy; }
            catch (UnauthorizedAccessException) { return TextRulesReadStatus.Busy; }

            try
            {
                using (var snapshot = new MemoryStream(bytes, false))
                using (var reader = new StreamReader(snapshot, Utf8))
                {
                    string error;
                    if (TextRules.TryParse(reader.ReadToEnd(), out rules, out error)) return TextRulesReadStatus.Loaded;
                }
            }
            catch (DecoderFallbackException) { }
            // Half-written JSON while another process still holds the file for
            // writing is a save in progress, not a broken file.
            if (IsBeingWritten(path)) { rules = null; return TextRulesReadStatus.Busy; }
            return Invalid(log, out rules);
        }

        private static TextRulesReadStatus Invalid(AppLog log, out TextRules rules)
        {
            if (log != null) log.Error("Word rules are not valid JSON; using defaults until the file is fixed.", null);
            rules = new TextRules();
            return TextRulesReadStatus.Invalid;
        }

        // A read that refuses other writers fails only while someone has the
        // file open for writing.
        private static bool IsBeingWritten(string path)
        {
            try
            {
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) { }
                return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
    }
}
