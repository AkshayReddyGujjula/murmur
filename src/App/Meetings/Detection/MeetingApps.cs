using System;
using System.Collections.Generic;
using System.Text;

namespace Murmur.App.Meetings
{
    // One meeting app the detector may ask about. Process names are lower-case exe names.
    public sealed class MeetingApp
    {
        public readonly string Key;
        public readonly string DisplayName;   // shown in Settings and in the prompt ("Never for <ShortName>")
        public readonly string ShortName;
        public readonly string[] ProcessNames;
        public readonly string[] PackagePrefixes; // ConsentStore packaged (MSIX) key prefixes
        public readonly bool IsBrowser;          // needs a call title in one of its windows

        public MeetingApp(string key, string displayName, string shortName, string[] processNames, string[] packagePrefixes, bool isBrowser)
        {
            Key = key;
            DisplayName = displayName;
            ShortName = shortName;
            ProcessNames = processNames;
            PackagePrefixes = packagePrefixes;
            IsBrowser = isBrowser;
        }

        public bool HasProcess(string exeName)
        {
            if (String.IsNullOrEmpty(exeName)) return false;
            for (int i = 0; i < ProcessNames.Length; i++)
                if (String.Equals(ProcessNames[i], exeName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    // The strict allowlist and the settings helpers for "which apps count".
    // Settings store the keys the user turned OFF, so every known app is on by default
    // and an app added in a later version starts on too.
    public static class MeetingApps
    {
        public const string BrowserKey = "browser";

        public static readonly MeetingApp[] Known = new MeetingApp[]
        {
            new MeetingApp("zoom", "Zoom", "Zoom", new string[] { "zoom.exe" }, new string[0], false),
            new MeetingApp("teams", "Microsoft Teams", "Teams", new string[] { "ms-teams.exe", "teams.exe" }, new string[] { "MSTeams_", "MicrosoftTeams_" }, false),
            new MeetingApp("webex", "Webex", "Webex", new string[] { "webex.exe", "ciscowebexstart.exe", "atmgr.exe", "webexmta.exe", "ptmeetingshost.exe", "ciscocollabhost.exe" }, new string[] { "Cisco.Webex" }, false),
            new MeetingApp("slack", "Slack", "Slack", new string[] { "slack.exe" }, new string[] { "91750D7E.Slack_" }, false),
            new MeetingApp("discord", "Discord", "Discord", new string[] { "discord.exe" }, new string[0], false),
            new MeetingApp(BrowserKey, "Meetings in a browser (Google Meet, Teams, Zoom, Webex)", "browser meetings", new string[] { "chrome.exe", "msedge.exe", "firefox.exe" }, new string[0], true)
        };

        public static MeetingApp FindByKey(string key)
        {
            for (int i = 0; i < Known.Length; i++)
                if (String.Equals(Known[i].Key, key, StringComparison.OrdinalIgnoreCase)) return Known[i];
            return null;
        }

        public static MeetingApp FindByProcess(string exeName)
        {
            for (int i = 0; i < Known.Length; i++)
                if (Known[i].HasProcess(exeName)) return Known[i];
            return null;
        }

        public static MeetingApp FindByPackage(string packageFamilyName)
        {
            if (String.IsNullOrEmpty(packageFamilyName)) return null;
            for (int i = 0; i < Known.Length; i++)
                for (int j = 0; j < Known[i].PackagePrefixes.Length; j++)
                    if (packageFamilyName.StartsWith(Known[i].PackagePrefixes[j], StringComparison.OrdinalIgnoreCase)) return Known[i];
            return null;
        }

        // Normalized comma list of known keys (lower case, known only, no duplicates, table order).
        public static string NormalizeOffList(string offList)
        {
            HashSet<string> off = ParseOffList(offList);
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < Known.Length; i++)
            {
                if (!off.Contains(Known[i].Key)) continue;
                if (text.Length > 0) text.Append(',');
                text.Append(Known[i].Key);
            }
            return text.ToString();
        }

        public static bool IsAppOn(string offList, string key)
        {
            return !ParseOffList(offList).Contains((key ?? "").Trim().ToLowerInvariant());
        }

        public static string WithApp(string offList, string key, bool on)
        {
            HashSet<string> off = ParseOffList(offList);
            string clean = (key ?? "").Trim().ToLowerInvariant();
            if (on) off.Remove(clean); else off.Add(clean);
            return NormalizeOffList(String.Join(",", new List<string>(off).ToArray()));
        }

        private static HashSet<string> ParseOffList(string offList)
        {
            HashSet<string> off = new HashSet<string>(StringComparer.Ordinal);
            if (String.IsNullOrEmpty(offList)) return off;
            string[] parts = offList.Split(new char[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string key = parts[i].Trim().ToLowerInvariant();
                if (FindByKey(key) != null) off.Add(key);
            }
            return off;
        }
    }
}
