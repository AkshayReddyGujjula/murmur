using System;
using System.Collections.Generic;
using System.IO;
using Murmur.App.Core;

namespace Murmur.App.Setup
{
    // Window messages between the setup process and the tray. Requests go to the tray's
    // message-only window (SettingsIpc.TrayWindowTitle); the Claude status comes back to the
    // wizard's own top-level window.
    internal static class SetupIpc
    {
        internal const string SetupRequest = "Murmur.SetupRequest";            // wParam = action, lParam = wizard window
        internal const string ClaudeStatusReply = "Murmur.SetupClaudeStatus";  // wParam = ClaudeStatus
        internal const int CheckClaude = 1, InstallClaude = 2, SignIn = 3, FirstTimeSetup = 4;

        internal static bool IsKnownAction(int action)
        {
            return action >= CheckClaude && action <= FirstTimeSetup;
        }

        // What the tray does with a verified wizard request. Install and sign-in need Claude to be
        // allowed (never in Local-only mode); an account window never cancels a take in progress.
        internal static SetupRoute Route(int action, bool claudeAllowed, bool claudeInstalled, bool takeActive, bool accountBusy)
        {
            if (!IsKnownAction(action)) return SetupRoute.Ignore;
            if (action == CheckClaude) return SetupRoute.Check;
            if (!claudeAllowed) return SetupRoute.NotAllowed;
            if (action == InstallClaude) return SetupRoute.Install;
            if (!claudeInstalled) return SetupRoute.NotInstalled;
            if (takeActive || accountBusy) return SetupRoute.Busy;
            return SetupRoute.Account;
        }
    }

    internal enum SetupRoute { Ignore, Check, Install, Account, NotInstalled, Busy, NotAllowed }

    // What the tray found when the wizard asked about Claude Code.
    internal enum ClaudeStatus { Unknown = 0, NotInstalled = 1, SignedOut = 2, SignedIn = 3, Busy = 4, Installing = 5 }

    internal static class ClaudeAuth
    {
        // `claude auth status` prints JSON with "loggedIn" and exits 1 when signed out. Anything else
        // (a timeout, a changed format) is Unknown: never claim a sign-in that was not reported.
        public static ClaudeStatus Parse(int exitCode, string output)
        {
            string compact = (output ?? "").Replace(" ", "").Replace("\t", "");
            if (exitCode != 0 && compact.IndexOf("\"loggedIn\":false", StringComparison.Ordinal) >= 0) return ClaudeStatus.SignedOut;
            if (exitCode == 0 && compact.IndexOf("\"loggedIn\":true", StringComparison.Ordinal) >= 0) return ClaudeStatus.SignedIn;
            return ClaudeStatus.Unknown;
        }
    }

    internal enum FirstRunAction { None, MarkCompleted, Offer }

    // What the tray does about setup when it starts.
    internal static class FirstRun
    {
        internal const int MaxPrompts = 2;   // the first start, then once more if closed early

        // settingsFileExisted and usedBefore (a murmur.log in the data folder) are read before the
        // tray writes anything. A settings.ini from before this feature loads SetupCompleted=True.
        // A log without settings.ini means someone used Murmur on defaults: also not a new user.
        public static FirstRunAction Decide(bool settingsFileExisted, bool usedBefore, AppSettings settings)
        {
            if (settings == null || settings.SetupCompleted) return FirstRunAction.None;
            if (!settingsFileExisted && usedBefore) return FirstRunAction.MarkCompleted;
            return settings.SetupPrompts < MaxPrompts ? FirstRunAction.Offer : FirstRunAction.None;
        }
    }

    // Cloud-synced folders upload meeting recordings. Detection is by path prefix only.
    internal static class SyncFolders
    {
        // env: OneDrive, OneDriveConsumer, OneDriveCommercial (and any value is optional).
        // Returns the provider name, or null when the folder is not inside a known sync root.
        public static string Detect(string folder, IDictionary<string, string> env, string userProfile, IEnumerable<string> extraRoots)
        {
            if (String.IsNullOrWhiteSpace(folder)) return null;
            string path = Normalize(folder);
            if (path == null) return null;
            if (env != null)
            {
                foreach (string key in new string[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
                {
                    string value;
                    if (env.TryGetValue(key, out value) && Inside(path, value)) return "OneDrive";
                }
            }
            if (!String.IsNullOrEmpty(userProfile))
            {
                if (Inside(path, Path.Combine(userProfile, "Dropbox"))) return "Dropbox";
                if (Inside(path, Path.Combine(userProfile, "Google Drive"))) return "Google Drive";
                if (Inside(path, Path.Combine(userProfile, "iCloudDrive"))) return "iCloud Drive";
                // OneDrive folders created without the environment variables ("OneDrive - Contoso").
                string rest = Relative(path, userProfile);
                if (rest != null && rest.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)) return "OneDrive";
            }
            // Google Drive for desktop mounts a drive whose top folders are "My Drive" and "Shared drives".
            string root = Path.GetPathRoot(path) ?? "";
            string first = Relative(path, root);
            if (first != null && (first.StartsWith("My Drive", StringComparison.OrdinalIgnoreCase)
                || first.StartsWith("Shared drives", StringComparison.OrdinalIgnoreCase))) return "Google Drive";
            if (extraRoots != null)
                foreach (string extra in extraRoots)
                {
                    if (!Inside(path, extra)) continue;
                    string lower = extra.ToLowerInvariant();
                    return lower.Contains("dropbox") ? "Dropbox" : lower.Contains("google") ? "Google Drive" : "a sync service";
                }
            return null;
        }

        // Dropbox writes its real folder (it may be on another drive) to info.json.
        public static IList<string> DropboxRoots(string infoJson)
        {
            List<string> roots = new List<string>();
            if (String.IsNullOrEmpty(infoJson)) return roots;
            int at = 0;
            while ((at = infoJson.IndexOf("\"path\"", at, StringComparison.Ordinal)) >= 0)
            {
                at += 6;
                int colon = infoJson.IndexOf(':', at);
                int open = colon < 0 ? -1 : infoJson.IndexOf('"', colon);
                if (open < 0) break;
                System.Text.StringBuilder value = new System.Text.StringBuilder();
                int i = open + 1;
                for (; i < infoJson.Length && infoJson[i] != '"'; i++)
                {
                    if (infoJson[i] == '\\' && i + 1 < infoJson.Length) { i++; value.Append(infoJson[i]); }
                    else value.Append(infoJson[i]);
                }
                at = i;
                if (value.Length > 0) roots.Add(value.ToString());
            }
            return roots;
        }

        private static bool Inside(string path, string root)
        {
            return Relative(path, root) != null;
        }

        // The part of path below root ("" when equal), or null when path is not inside it.
        private static string Relative(string path, string root)
        {
            string r = Normalize(root);
            if (r == null) return null;
            if (String.Equals(path, r, StringComparison.OrdinalIgnoreCase)) return "";
            string prefix = r.EndsWith("\\") ? r : r + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path.Substring(prefix.Length) : null;
        }

        private static string Normalize(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return null;
            try
            {
                string full = Path.GetFullPath(value.Trim().Replace('/', '\\'));
                return full.Length > 3 ? full.TrimEnd('\\') : full;
            }
            catch (Exception) { return null; }
        }
    }

    internal static class FolderCheck
    {
        // Creates the folder when needed, then creates and deletes a test file. A folder this check
        // created is removed again when it is still empty, so testing a choice leaves nothing behind.
        public static bool TryWritable(string folder, out string error)
        {
            error = null;
            if (String.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder)) { error = "Choose a full folder path."; return false; }
            string created = null;
            try
            {
                if (!Directory.Exists(folder))
                {
                    created = FirstMissing(folder);
                    Directory.CreateDirectory(folder);
                }
                string probe = Path.Combine(folder, ".murmur-write-test-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (FileStream stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose))
                    stream.WriteByte(0);
                if (File.Exists(probe)) File.Delete(probe);
                return true;
            }
            catch (UnauthorizedAccessException) { error = "Windows doesn't let Murmur save files there."; }
            catch (IOException failure) { error = failure.Message; }
            catch (Exception failure) { error = failure.Message; }
            finally
            {
                if (created != null) RemoveIfEmpty(folder, created);
            }
            return false;
        }

        // Meetings create their folder when the first one is recorded.
        private static void RemoveIfEmpty(string folder, string topCreated)
        {
            try
            {
                for (string current = Path.GetFullPath(folder); current != null; current = Path.GetDirectoryName(current))
                {
                    if (!Directory.Exists(current) || Directory.GetFileSystemEntries(current).Length != 0) return;
                    Directory.Delete(current);
                    if (String.Equals(current.TrimEnd('\\'), topCreated.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
                }
            }
            catch (Exception) { }
        }

        private static string FirstMissing(string folder)
        {
            string current = Path.GetFullPath(folder);
            string missing = current;
            while (current != null && !Directory.Exists(current)) { missing = current; current = Path.GetDirectoryName(current); }
            return missing;
        }
    }

    internal sealed class DriveFacts
    {
        public string Name;        // "D:\"
        public bool IsFixed, IsReady;
        public long FreeBytes;
    }

    internal static class DriveAdvice
    {
        internal const long LowSpaceBytes = 10L << 30;   // 10 GB
        internal const string SuggestedFolder = "Murmur\\models";

        // A models folder on a fuller fixed drive when the current one has under 10 GB free.
        // Null when the current drive is fine or no other fixed drive has more room.
        public static string SuggestModelsRoot(string currentRoot, IList<DriveFacts> drives)
        {
            if (String.IsNullOrEmpty(currentRoot) || drives == null) return null;
            string currentDrive = Path.GetPathRoot(currentRoot);
            DriveFacts current = null, best = null;
            foreach (DriveFacts drive in drives)
            {
                if (drive == null || !drive.IsReady) continue;
                if (String.Equals(drive.Name, currentDrive, StringComparison.OrdinalIgnoreCase)) { current = drive; continue; }
                if (!drive.IsFixed) continue;
                if (best == null || drive.FreeBytes > best.FreeBytes) best = drive;
            }
            if (current != null && current.FreeBytes >= LowSpaceBytes) return null;
            if (best == null || best.FreeBytes < LowSpaceBytes || (current != null && best.FreeBytes <= current.FreeBytes)) return null;
            return Path.Combine(best.Name, SuggestedFolder);
        }

        public static IList<DriveFacts> Read()
        {
            List<DriveFacts> list = new List<DriveFacts>();
            try
            {
                foreach (DriveInfo info in DriveInfo.GetDrives())
                {
                    DriveFacts facts = new DriveFacts { Name = info.Name, IsFixed = info.DriveType == DriveType.Fixed };
                    try { facts.IsReady = info.IsReady; if (facts.IsReady) facts.FreeBytes = info.AvailableFreeSpace; }
                    catch (Exception) { facts.IsReady = false; }
                    list.Add(facts);
                }
            }
            catch (Exception) { }
            return list;
        }

        // Free bytes on the drive that holds path, or -1 when unknown.
        public static long FreeBytes(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (String.IsNullOrEmpty(root)) return -1;
                DriveInfo info = new DriveInfo(root);
                return info.IsReady ? info.AvailableFreeSpace : -1;
            }
            catch (Exception) { return -1; }
        }
    }

    // Speech-level audio from the live meter: about -39 dBFS or louder for 300 ms in total.
    // Room noise and a fan stay well below; a short knock is too brief.
    internal sealed class SpeechDetector
    {
        internal const float Threshold = 0.35f;   // LevelMath.ToMeter: -60..0 dBFS -> 0..1
        internal const int RequiredMs = 300;
        private int _aboveMs;
        public float Peak { get; private set; }
        public bool Detected { get { return _aboveMs >= RequiredMs; } }

        public bool Feed(float level, int elapsedMs)
        {
            if (level > Peak) Peak = level;
            if (level >= Threshold) _aboveMs += Math.Max(0, Math.Min(elapsedMs, 100));
            return Detected;
        }

        public void Reset() { _aboveMs = 0; Peak = 0; }
    }

    internal static class KeyTranslate
    {
        // A window sees VK_SHIFT/VK_CONTROL/VK_MENU; the hook and the shortcut machine use the sided
        // codes. The extended-key flag marks the right Ctrl and Alt; scan code 0x36 is right Shift.
        public static int ToHookVk(int vk, bool extended, int scanCode)
        {
            switch (vk)
            {
                case 0x10: return scanCode == 0x36 ? 0xA1 : 0xA0;
                case 0x11: return extended ? 0xA3 : 0xA2;
                case 0x12: return extended ? 0xA5 : 0xA4;
                default: return vk;
            }
        }
    }

    // Setup's question about live words, over the LivePreview setting. "Both" is offered only to someone
    // who already chose it in Settings, so running setup again shows the real choice.
    internal static class LiveWordChoices
    {
        private static readonly LivePreviewMode[] Order = { LivePreviewMode.CaptionPill, LivePreviewMode.TypeLive, LivePreviewMode.Off, LivePreviewMode.Both };
        private static readonly string[] Labels = { "On the pill", "Typed straight into the app", "Not until I finish", "On the pill and typed into the app" };

        public static string[] For(LivePreviewMode current)
        {
            string[] labels = (string[])Labels.Clone();
            if (current != LivePreviewMode.Both) Array.Resize(ref labels, Labels.Length - 1);
            return labels;
        }

        public static LivePreviewMode At(int index) { return Order[index]; }
        public static int IndexOf(LivePreviewMode mode) { return Array.IndexOf(Order, mode); }
    }

    // The wizard's choices. Only fields the user changed are written over a freshly loaded
    // settings.ini, so the Settings window or the tray menu can change other things meanwhile.
    internal sealed class SetupChoices
    {
        public TranscriberMode Transcriber;
        public bool ClaudeOptIn;   // set only by the user's yes to the Claude warning in this wizard (or earlier)
        public string ModelsDirectory, LocalModelId, RuntimeDirectory, MeetingsDirectory;
        public ShortcutBinding Dictation, PasteLast, Meeting;
        public ShortcutMode Mode;
        public bool AutoPaste, MeetingConsent;
        public PasteDestination PasteInto;
        public LivePreviewMode LivePreview;
        private SetupChoices _baseline;

        public static SetupChoices From(AppSettings s)
        {
            SetupChoices c = Copy(s);
            c._baseline = Copy(s);
            return c;
        }

        private static SetupChoices Copy(AppSettings s)
        {
            SetupChoices c = new SetupChoices();
            c.Transcriber = s.Transcriber;
            c.ClaudeOptIn = s.ClaudeOptIn;
            c.ModelsDirectory = s.ModelsDirectory;
            c.LocalModelId = s.LocalModelId;
            c.RuntimeDirectory = s.RuntimeDirectory;
            c.MeetingsDirectory = s.MeetingsDirectory;
            c.Dictation = s.DictationShortcut;
            c.PasteLast = s.PasteLastShortcut;
            c.Meeting = s.MeetingShortcut;
            c.Mode = s.ShortcutMode;
            c.AutoPaste = s.AutoPaste;
            c.PasteInto = s.PasteInto;
            c.LivePreview = s.LivePreview;
            c.MeetingConsent = s.MeetingConsentAcknowledged;
            return c;
        }

        public void ApplyTo(AppSettings s)
        {
            SetupChoices b = _baseline ?? new SetupChoices();
            if (ClaudeOptIn && !b.ClaudeOptIn) s.ClaudeOptIn = true;   // an opt-in is never withdrawn by the wizard
            if (Transcriber != b.Transcriber) s.Transcriber = Transcriber;
            if (!SamePath(ModelsDirectory, b.ModelsDirectory)) s.ModelsDirectory = ModelsDirectory;
            if (!SamePath(LocalModelId, b.LocalModelId)) s.LocalModelId = LocalModelId;
            if (!SamePath(RuntimeDirectory, b.RuntimeDirectory)) s.RuntimeDirectory = RuntimeDirectory;
            if (!SamePath(MeetingsDirectory, b.MeetingsDirectory)) s.MeetingsDirectory = MeetingsDirectory;
            if (!Equals(Dictation, b.Dictation)) s.DictationShortcut = Dictation;
            if (!Equals(PasteLast, b.PasteLast)) s.PasteLastShortcut = PasteLast;
            if (!Equals(Meeting, b.Meeting)) s.MeetingShortcut = Meeting;
            if (Mode != b.Mode) s.ShortcutMode = Mode;
            if (AutoPaste != b.AutoPaste) s.AutoPaste = AutoPaste;
            if (PasteInto != b.PasteInto) s.PasteInto = PasteInto;
            if (LivePreview != b.LivePreview) s.LivePreview = LivePreview;
            if (MeetingConsent && !b.MeetingConsent) s.MeetingConsentAcknowledged = true;
        }

        // After a save the written values become the new baseline.
        public void MarkSaved()
        {
            SetupChoices saved = (SetupChoices)MemberwiseClone();
            saved._baseline = null;
            _baseline = saved;
        }

        private static bool SamePath(string a, string b)
        {
            return String.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }
}
