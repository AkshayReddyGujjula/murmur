using System;
using System.Collections.Generic;

namespace Murmur.App.Meetings
{
    public struct ProcessFacts
    {
        public int Pid;
        public int ParentPid;
        public string Name;          // exe file name, e.g. "zoom.exe"
        public long CreatedTicks;    // FILETIME ticks; 0 when unknown
    }

    // A point-in-time view of processes and their visible top-level window titles.
    // Titles are only matched in memory: never logged, stored or shown.
    public interface IProcessView
    {
        bool TryGet(int pid, out ProcessFacts facts);
        IList<int> FindByName(string exeName);
        IList<string> WindowTitles(int pid);
    }

    public enum DetectVerdict
    {
        Meeting,
        NotMeetingApp,
        OwnProcess,       // Murmur, its descendants, or claude.exe
        SystemSession,    // system sounds, PID 0, svchost/audiodg
        BrowserNoCall,    // a browser holds the mic but no window shows a call
        ProcessGone
    }

    public sealed class MeetingMatch
    {
        public MeetingApp App;
        public string Service;   // "Zoom", or for a browser the call service ("Google Meet")
        public int Pid;          // the process that owns the capture session (0 if unknown)
        public int RootPid;      // top-most same-exe ancestor
        public string ExeName;

        // "Zoom", "Google Meet in Chrome"
        public string DisplayName
        {
            get
            {
                if (App == null) return Service ?? "An app";
                if (!App.IsBrowser) return App.ShortName;
                return (Service ?? "A meeting") + " in " + BrowserName(ExeName);
            }
        }

        private static string BrowserName(string exe)
        {
            string name = (exe ?? "").ToLowerInvariant();
            if (name == "chrome.exe") return "Chrome";
            if (name == "msedge.exe") return "Edge";
            if (name == "firefox.exe") return "Firefox";
            return "your browser";
        }
    }

    // Decides whether a process holding the microphone is a meeting Murmur may ask about.
    public sealed class MeetingClassifier
    {
        private const int MaxAncestors = 32;
        private readonly int _ownPid;

        public MeetingClassifier(int ownPid)
        {
            _ownPid = ownPid;
        }

        // pid = session owner (0 when only the exe name is known, as with the ConsentStore).
        public DetectVerdict Classify(IProcessView view, int pid, string exeHint, out MeetingMatch match)
        {
            match = null;
            if (view == null) return DetectVerdict.ProcessGone;
            if (pid <= 0) return ClassifyByName(view, exeHint, out match);

            List<ProcessFacts> chain = Ancestry(view, pid);
            if (chain.Count == 0) return DetectVerdict.ProcessGone;
            string first = chain[0].Name;
            if (IsSystemExe(first)) return DetectVerdict.SystemSession;
            if (IsOwnTree(chain)) return DetectVerdict.OwnProcess;

            for (int i = 0; i < chain.Count; i++)
            {
                MeetingApp app = MeetingApps.FindByProcess(chain[i].Name);
                if (app == null) continue;
                int root = chain[i].Pid;
                for (int j = i + 1; j < chain.Count && String.Equals(chain[j].Name, chain[i].Name, StringComparison.OrdinalIgnoreCase); j++)
                    root = chain[j].Pid;
                return Finish(view, app, chain[0].Pid, root, chain[i].Name, new int[] { root }, out match);
            }
            return DetectVerdict.NotMeetingApp;
        }

        private DetectVerdict ClassifyByName(IProcessView view, string exeName, out MeetingMatch match)
        {
            match = null;
            if (String.IsNullOrEmpty(exeName)) return DetectVerdict.SystemSession;
            if (IsSystemExe(exeName)) return DetectVerdict.SystemSession;
            if (IsClaude(exeName)) return DetectVerdict.OwnProcess;
            MeetingApp app = MeetingApps.FindByProcess(exeName);
            if (app == null) return DetectVerdict.NotMeetingApp;
            IList<int> pids = view.FindByName(exeName);
            if (pids == null || pids.Count == 0) return DetectVerdict.ProcessGone; // stale ConsentStore entry
            List<int> outside = new List<int>();
            for (int i = 0; i < pids.Count; i++)
                if (!IsOwnTree(Ancestry(view, pids[i]))) outside.Add(pids[i]);
            if (outside.Count == 0) return DetectVerdict.OwnProcess;
            return Finish(view, app, 0, outside[0], exeName, outside.ToArray(), out match);
        }

        private static DetectVerdict Finish(IProcessView view, MeetingApp app, int pid, int root, string exe, int[] titlePids, out MeetingMatch match)
        {
            match = null;
            string service = app.ShortName;
            if (app.IsBrowser)
            {
                service = null;
                for (int i = 0; i < titlePids.Length && service == null; i++)
                {
                    IList<string> titles = view.WindowTitles(titlePids[i]);
                    if (titles == null) continue;
                    for (int t = 0; t < titles.Count && service == null; t++) service = CallService(titles[t]);
                }
                if (service == null) return DetectVerdict.BrowserNoCall;
            }
            match = new MeetingMatch();
            match.App = app;
            match.Service = service;
            match.Pid = pid;
            match.RootPid = root;
            match.ExeName = exe;
            return DetectVerdict.Meeting;
        }

        // The call service a browser window title shows, or null. Patterns are deliberately
        // narrow: landing pages ("Google Meet"), chats ("Chat | Microsoft Teams") do not match.
        public static string CallService(string title)
        {
            if (String.IsNullOrEmpty(title)) return null;
            string t = title.Trim();
            if (t.StartsWith("Meet - ", StringComparison.Ordinal) || t.StartsWith("Meet – ", StringComparison.Ordinal)
                || t.StartsWith("Meet — ", StringComparison.Ordinal) || Has(t, "meet.google.com/"))
                return "Google Meet";
            if (Has(t, "Microsoft Teams") && (Has(t, "Meeting") || Has(t, "| Call") || Has(t, "Call with")))
                return "Microsoft Teams";
            if (Has(t, "Zoom Meeting") || Has(t, "Zoom Webinar") || Has(t, "app.zoom.us/wc"))
                return "Zoom";
            if (Has(t, "Webex Meeting") || Has(t, "Webex Webinar") || Has(t, "Meeting Center"))
                return "Webex";
            if (Has(t, "Huddle") && Has(t, "Slack"))
                return "Slack huddle";
            return null;
        }

        private static bool Has(string text, string part)
        {
            return text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool IsOwnTree(List<ProcessFacts> chain)
        {
            for (int i = 0; i < chain.Count; i++)
                if (chain[i].Pid == _ownPid || IsClaude(chain[i].Name)) return true;
            return false;
        }

        private static bool IsClaude(string name)
        {
            return String.Equals(name, "claude.exe", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSystemExe(string name)
        {
            return String.Equals(name, "svchost.exe", StringComparison.OrdinalIgnoreCase)
                || String.Equals(name, "audiodg.exe", StringComparison.OrdinalIgnoreCase)
                || String.Equals(name, "system", StringComparison.OrdinalIgnoreCase);
        }

        // Self first, then parents. Stops at a cycle, at an unknown parent, or when the
        // "parent" started after the child (its PID was reused, so it is not the real parent).
        private static List<ProcessFacts> Ancestry(IProcessView view, int pid)
        {
            List<ProcessFacts> chain = new List<ProcessFacts>();
            HashSet<int> seen = new HashSet<int>();
            ProcessFacts current;
            if (!view.TryGet(pid, out current)) return chain;
            chain.Add(current);
            seen.Add(current.Pid);
            while (chain.Count < MaxAncestors && current.ParentPid > 0 && !seen.Contains(current.ParentPid))
            {
                ProcessFacts parent;
                if (!view.TryGet(current.ParentPid, out parent)) break;
                if (parent.CreatedTicks != 0 && current.CreatedTicks != 0 && parent.CreatedTicks > current.CreatedTicks) break;
                chain.Add(parent);
                seen.Add(parent.Pid);
                current = parent;
            }
            return chain;
        }
    }
}
