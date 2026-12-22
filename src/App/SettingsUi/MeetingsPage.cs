using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Meetings;
using Murmur.App.Models;
using Murmur.App.Settings;

namespace Murmur.App.SettingsUi
{
    // The saved meetings first, then how meetings are recorded, noticed, labelled and shared with Claude Code.
    internal sealed class MeetingsPage : Page
    {
        private const string SpeakerModel = "meeting-speaker-model";
        // Tests: never the real profile folder or the programs running on this PC.
        internal static Func<string> SkillPath = ClaudeSkill.DefaultSkillPath;
        internal static Func<string, List<CaptureAppChoice>> ListApps = AudioSessionApps.ListChoices;
        internal static LoopbackSupportLevel Support = ProcessLoopbackSupport.ForBuild(ProcessLoopbackSupport.CurrentBuild());

        private readonly ListPanel meetings;
        private readonly Button openTranscript, label, delete;
        private readonly ComboBox source, app = new ComboBox { Width = 290 };
        private readonly Button refreshApps;
        private readonly TextBlock sourceNote, speakerInstalled = Make.Text("", "Ok"), claudeState = Make.Live("Ok"), claudeProblem = Make.Live("Err");
        private readonly CheckBox speakers;
        private readonly WrapPanel detectedBox = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        private readonly Button download, allow, remove;
        private readonly StackPanel claudeDetails = new StackPanel();
        private readonly TextBlock claudePath = Make.Text("", "Mut", 13);
        private readonly WorkView work;
        private List<CaptureAppChoice> apps;
        private MeetingSpeakerLabelState speakerState;
        private bool labelling, listed;
        private int look;

        internal MeetingsPage(SettingsWindow host) : base(host)
        {
            Group(null, "past");
            meetings = new ListPanel(UiText.Of("past-meetings").Label, DrawMeeting, delegate(object m) { return Title((MeetingSummary)m) + ", " + Detail((MeetingSummary)m); }, 262);
            meetings.Main = delegate(object m) { if (((MeetingSummary)m).HasMarkdown) OpenTranscript(); else OpenMeetingFolder(); };
            meetings.Remove = Delete;
            meetings.Chosen += ShowMeetingButtons;
            openTranscript = meetings.Button(UiText.Say("meetings.openTranscript"), OpenTranscript, 0);
            meetings.Button(UiText.Say("folder.open"), OpenMeetingFolder, 1);
            label = meetings.Button(UiText.Say("meetings.label"), LabelSpeakers, 0);
            delete = meetings.Button(UiText.Say("meetings.delete"), Delete, 0);
            meetings.Button(UiText.Say("meetings.refresh"), Look, 0);
            meetings.Loading(UiText.Say("meetings.loading"));
            Row("past-meetings", meetings, true);

            Group("Recording", "recording");
            Put(Make.Text(UiText.Say("meetings.consent"), "Mut", 13));
            Shortcut("meetings-shortcut", true, delegate(AppSettings s) { return s.MeetingShortcut; }, delegate(AppSettings s, ShortcutBinding keys) { s.MeetingShortcut = keys; });
            Folder("meetings-folder", delegate { return MeetingPaths.ResolveDirectory(Store.Current.MeetingsDirectory); }, ChangeFolder,
                delegate { if (Host.Save(delegate(AppSettings s) { s.MeetingsDirectory = null; })) FolderChanged(); });
            Number("meeting-audio-days", 0, 3650, 1, delegate(AppSettings s) { return s.MeetingAudioRetentionDays; }, delegate(AppSettings s, int days) { s.MeetingAudioRetentionDays = days; });
            Switch("meeting-echo-filter", delegate(AppSettings s) { return s.MeetingEchoDedup; }, delegate(AppSettings s, bool on) { s.MeetingEchoDedup = on; });

            Group("Other side's audio", "audio");
            source = Choice("meeting-audio-source", delegate { return Support != LoopbackSupportLevel.Unsupported && Store.Current.MeetingCaptureAppOnly ? "true" : "false"; }, delegate(string value)
            {
                string exe = ChosenApp();
                Host.Save(delegate(AppSettings s) { s.MeetingCaptureAppOnly = value == "true"; if (value == "true" && exe.Length > 0) s.MeetingCaptureApp = exe; });
                ShowAudioState();
            });
            sourceNote = Below(source, "Mut");
            app.SelectionChanged += delegate
            {
                if (Loading || ChosenApp().Length == 0) return;
                string exe = ChosenApp();
                Host.Save(delegate(AppSettings s) { s.MeetingCaptureApp = exe; });
                ShowAudioState();
            };
            app.Named(UiText.Of("meeting-audio-app").Label);
            refreshApps = Make.Button(UiText.Say("meetings.refresh"), ListAppsAgain);
            refreshApps.Named(UiText.Say("meetings.refreshApps"));
            Row("meeting-audio-app", Make.Line(app, refreshApps));

            Group("Meeting detection", "detection");
            Switch("meeting-detection", delegate(AppSettings s) { return s.MeetingDetection; }, delegate(AppSettings s, bool on) { s.MeetingDetection = on; Enable(detectedBox, on); });
            foreach (MeetingApp known in MeetingApps.Known)
            {
                string key = known.Key;
                CheckBox box = SmallSwitch(known.DisplayName, delegate { return MeetingApps.IsAppOn(Store.Current.MeetingDetectionOffApps, key); },
                    delegate(bool on) { Host.Save(delegate(AppSettings s) { s.MeetingDetectionOffApps = MeetingApps.WithApp(s.MeetingDetectionOffApps, key, on); }); });
                box.MinWidth = 208;
                detectedBox.Children.Add(box.At(0, 0, 8, 12));
            }
            Row("meeting-detection-apps", detectedBox, true);

            Group("Speaker labels", "speakers");
            download = Make.Button(UiText.Say("models.download"), DownloadSpeakerModel);
            download.Named(UiText.Say("models.download") + ", " + UiText.Of(SpeakerModel).Label);
            speakerInstalled.Text = UiText.Say("models.installedMark");
            speakerInstalled.VerticalAlignment = VerticalAlignment.Center;
            Row(SpeakerModel, Make.Line(download, speakerInstalled));
            work = new WorkView(Host.Work, SpeakerModel);
            Inside(work);
            speakers = Switch("meeting-speaker-labels", delegate { return speakerState == MeetingSpeakerLabelState.Enabled; }, delegate(bool on)
            {
                Host.Save(delegate(AppSettings s) { s.MeetingSpeakerLabels = on; });
                speakerState = on ? MeetingSpeakerLabelState.Enabled : MeetingSpeakerLabelState.Installed;
            });

            Group("Claude Code", "claude");
            allow = Make.Button(UiText.Say("meetings.allowClaude"), AllowClaude);
            remove = Make.Button(UiText.Say("meetings.removeClaude"), RemoveClaude);
            Row("meeting-claude-access", Make.Line(allow, remove.At(0, 0, 0, 0)));
            claudeState.Text = "\u2713  " + UiText.Say("meetings.claudeAllowed");
            claudeDetails.Children.Add(claudeState);
            claudeDetails.Children.Add(Make.Text(UiText.Say("meetings.claudeHow"), "Mut", 13).At(0, 2, 0, 0));
            claudeDetails.Children.Add(claudePath.At(0, 2, 0, 0));
            StackPanel claude = new StackPanel();
            claude.Children.Add(claudeDetails);
            claude.Children.Add(claudeProblem);
            Inside(claude);
            Make.Visible(claudeProblem, false);
            Host.Work.Changed += WorkChanged;
        }

        internal ListPanel List { get { return meetings; } }

        internal override void Reload()
        {
            base.Reload();
            Enable(detectedBox, Store.Current.MeetingDetection);
            ShowClaude();
            ShowSpeakers();
            if (apps == null) ListAppsAgain(); else ShowApps();
            Look();
        }

        internal override void Closed() { Host.Work.Changed -= WorkChanged; work.Leave(); }

        // Past meetings.

        // The folder may be on a slow drive, so it is read on another thread.
        private void Look()
        {
            int mine = ++look;
            AppSettings s = Store.Current;
            string folder = MeetingPaths.ResolveDirectory(s.MeetingsDirectory), data = Store.DataDirectory;
            List<MeetingSummary> found = null;
            MeetingSpeakerLabelState state = MeetingSpeakerLabelState.DownloadRequired;
            Later(delegate { state = MeetingDiarization.State(s, data); found = MeetingCatalog.ListMeetings(folder); }, delegate(Exception error)
            {
                if (mine != look) return;
                listed = true;
                speakerState = state;
                meetings.Fill(found ?? new List<MeetingSummary>(), error != null ? UiText.Say("meetings.unreadable", "why", error.Message)
                    : s.MeetingShortcut.IsEmpty ? UiText.Say("meetings.noneNoShortcut") : UiText.Say("meetings.none", "keys", s.MeetingShortcut.Label));
                ShowSpeakers();
                ShowMeetingButtons();
            });
        }

        private static FrameworkElement DrawMeeting(object item)
        {
            MeetingSummary m = (MeetingSummary)item;
            FrameworkElement right = Is(m, MeetingManifest.StatusRecording) ? Make.Text(UiText.Say("meetings.recording"), "Rec", 13, true) : null;
            return ListPanel.Row(Title(m), Detail(m), right);
        }

        private static string Title(MeetingSummary m)
        {
            return m.Manifest.StartUtc == DateTime.MinValue ? m.FolderName : m.Manifest.StartUtc.ToLocalTime().ToString("f", CultureInfo.CurrentCulture);
        }

        private static string Detail(MeetingSummary m)
        {
            string state = Is(m, MeetingManifest.StatusRecording) ? UiText.Say("meetings.recording") : Is(m, MeetingManifest.StatusInterrupted) ? UiText.Say("meetings.recovered") : UiText.Say("meetings.finished");
            return MeetingExporter.FormatHms(m.Manifest.DurationMs) + "  \u00B7  " + state + (m.HasMarkdown ? "" : "  \u00B7  " + UiText.Say("meetings.noTranscriptShort")) + "  \u00B7  " + m.FolderName;
        }

        private static bool Is(MeetingSummary m, string status) { return String.Equals(m.Manifest.Status, status, StringComparison.OrdinalIgnoreCase); }

        private MeetingSummary Selected { get { return (MeetingSummary)meetings.Selected; } }

        private void ShowMeetingButtons()
        {
            MeetingSummary m = Selected;
            openTranscript.IsEnabled = m != null && m.HasMarkdown;
            delete.IsEnabled = m != null && !labelling && !Is(m, MeetingManifest.StatusRecording);
            label.IsEnabled = !labelling && speakerState != MeetingSpeakerLabelState.DownloadRequired && MeetingDiarization.CanLabel(m);
        }

        private void OpenTranscript()
        {
            MeetingSummary m = Selected;
            if (m == null) return;
            string file = Path.Combine(m.FolderPath, MeetingPaths.MarkdownName);
            if (File.Exists(file)) Host.OpenFile(file);
            else Host.Alert(UiText.Say("meetings.notOpened"), UiText.Say("meetings.noTranscript"));
        }

        private void OpenMeetingFolder() { if (Selected != null) Host.OpenFolder(Selected.FolderPath); }

        private void Delete()
        {
            MeetingSummary m = Selected;
            if (m == null || labelling) return;
            if (Is(m, MeetingManifest.StatusRecording)) { Host.Alert(UiText.Say("meetings.notDeleted"), UiText.Say("meetings.stopFirst")); return; }
            Host.Confirm(UiText.Say("meetings.deleteTitle"), UiText.Say("meetings.deleteText", "meeting", Title(m)), UiText.Say("meetings.delete"), "Cancel", delegate
            {
                string problem = null;
                try
                {
                    using (DiarizationRewrite.Acquire(m.FolderPath)) if (!RecycleBin.SendToRecycleBin(m.FolderPath)) problem = UiText.Say("meetings.recycleFailed");
                }
                catch (IOException error) { problem = error.Message; }
                if (problem != null) Host.Alert(UiText.Say("meetings.notDeleted"), problem); else Host.Saved(UiText.Say("deleted"));
                Look();
            });
        }

        private void LabelSpeakers()
        {
            MeetingSummary m = Selected;
            if (labelling || speakerState == MeetingSpeakerLabelState.DownloadRequired || !MeetingDiarization.CanLabel(m)) return;
            labelling = true;
            label.Content = Make.Line(new Spinner(15), Make.Text(UiText.Say("meetings.labelling")));
            ShowMeetingButtons();
            AppSettings s = Store.Current;
            string status = null;
            Later(delegate { using (UpdateBusy.Hold(UpdateBusy.Labels)) status = MeetingDiarization.LabelExisting(m, s, Store.DataDirectory, Store.ExecutablePath); }, delegate(Exception error)
            {
                labelling = false;
                label.Content = UiText.Say("meetings.label");
                if (error == null) Host.Saved(status);
                else
                {
                    new AppLog(Path.Combine(Store.DataDirectory, "murmur.log")).Error("Could not label meeting speakers", error);
                    Host.Alert(UiText.Say("meetings.labelFailed"), error.Message);
                }
                ShowMeetingButtons();
            });
        }

        // The folder.

        private void ChangeFolder()
        {
            string chosen = Host.PickFolder(UiText.Say("meetings.chooseFolder"), MeetingPaths.ResolveDirectory(Store.Current.MeetingsDirectory), true);
            if (chosen == null) return;
            if (!Path.IsPathRooted(chosen)) { Host.Alert(UiText.Say("folder.notUsed"), UiText.Say("folder.invalid")); return; }
            if (MeetingPaths.IsReparsePoint(chosen)) { Host.Alert(UiText.Say("folder.notUsed"), UiText.Say("folder.link")); return; }
            if (Host.Save(delegate(AppSettings s) { s.MeetingsDirectory = chosen; })) FolderChanged();
        }

        // Claude Code keeps access to the folder that is used now.
        private void FolderChanged()
        {
            Reload();
            meetings.Loading(UiText.Say("meetings.loading"));
            try { ClaudeSkill.SyncIfInstalled(SkillPath(), MeetingPaths.ResolveDirectory(Store.Current.MeetingsDirectory)); }
            catch (Exception error) { Tell(claudeProblem, UiText.Say("meetings.claudeUpdateFailed", "why", error.Message), "Err"); }
        }

        // Which programs can be recorded.

        private void ListAppsAgain()
        {
            string saved = Store.Current.MeetingCaptureApp;
            refreshApps.IsEnabled = false;
            Later(delegate { apps = ListApps(saved); }, delegate(Exception error)
            {
                refreshApps.IsEnabled = true;
                if (error != null || apps == null) apps = new List<CaptureAppChoice>();
                Loading = true;
                app.Items.Clear();
                foreach (CaptureAppChoice choice in apps) app.Items.Add(choice.Label);
                Loading = false;
                ShowApps();
            });
        }

        private void ShowApps()
        {
            int at = apps.FindIndex(delegate(CaptureAppChoice c) { return String.Equals(c.ExeName, Store.Current.MeetingCaptureApp, StringComparison.OrdinalIgnoreCase); });
            Loading = true;
            app.SelectedIndex = at >= 0 ? at : apps.Count > 0 ? 0 : -1;
            Loading = false;
            ShowAudioState();
        }

        private string ChosenApp() { return apps != null && app.SelectedIndex >= 0 && app.SelectedIndex < apps.Count ? apps[app.SelectedIndex].ExeName : ""; }

        private void ShowAudioState()
        {
            bool one = Support != LoopbackSupportLevel.Unsupported && Store.Current.MeetingCaptureAppOnly;
            Enable(source, Support != LoopbackSupportLevel.Unsupported);
            Enable((FrameworkElement)app.Parent, one);
            string exe = ChosenApp(), name = AudioSessionApps.FriendlyName(exe);
            string note = Support == LoopbackSupportLevel.Unsupported ? UiText.Say("meetings.audioUnsupported")
                : !one ? UiText.Say("meetings.audioAll")
                : exe.Length == 0 ? UiText.Say("meetings.audioChoose")
                : AudioSessionApps.IsExperimental(exe) ? UiText.Say("meetings.audioTeams")
                : AudioSessionApps.IsBrowser(exe) ? UiText.Say("meetings.audioBrowser", "app", name)
                : UiText.Say("meetings.audioOne", "app", name);
            if (one && Support == LoopbackSupportLevel.Experimental) note += " " + UiText.Say("meetings.audioBuild");
            Tell(sourceNote, note, "Mut");
        }

        // The speaker model.

        private void DownloadSpeakerModel()
        {
            string root = MeetingDiarization.ModelsRoot(Store.Current, Store.DataDirectory);
            Host.Work.Run(SpeakerModel, UiText.Say("work.starting"), UiText.Say("meetings.speakersReady"), true, delegate(System.Threading.CancellationToken token)
            {
                MeetingDiarization.Download(root, Host.Work.Report, token);
                return null;
            }, UiText.Say("work.cancelled"));
        }

        private bool wasBusy;

        private void WorkChanged()
        {
            ShowSpeakers();
            if (wasBusy && !Host.Work.Busy) Look();   // it is installed now
            wasBusy = Host.Work.Busy;
        }

        private void ShowSpeakers()
        {
            bool installed = speakerState != MeetingSpeakerLabelState.DownloadRequired;
            Make.Visible(speakerInstalled, listed && installed);
            Make.Visible(download, listed && !installed && !(Host.Work.Busy && Host.Work.Area == SpeakerModel));
            download.IsEnabled = !Host.Work.Busy;
            Enable(speakers, installed);
            Loading = true;
            speakers.IsChecked = speakerState == MeetingSpeakerLabelState.Enabled;
            Loading = false;
        }

        // Claude Code. Access is on when a file with Murmur's own mark is where Claude Code looks for skills.

        private void ShowClaude()
        {
            string path = SkillPath();
            bool allowed = ClaudeSkill.IsInstalled(path);
            Make.Visible(allow, !allowed);
            Make.Visible(remove, allowed);
            Make.Visible(claudeDetails, allowed);
            claudePath.Text = path ?? "";
        }

        private void AllowClaude()
        {
            string problem = null;
            try { ClaudeSkill.Write(SkillPath(), MeetingPaths.ResolveDirectory(Store.Current.MeetingsDirectory)); Host.Saved(UiText.Say("meetings.accessAllowed")); }
            catch (Exception error) { problem = UiText.Say("meetings.claudeWriteFailed", "why", error.Message); }
            Tell(claudeProblem, problem, "Err");
            ShowClaude();
            if (problem == null) Host.FocusSoon(remove);
        }

        private void RemoveClaude()
        {
            string path = SkillPath(), problem = null;
            try
            {
                if (ClaudeSkill.Remove(path)) Host.Saved(UiText.Say("meetings.accessRemoved"));
                else if (path != null && File.Exists(path)) problem = UiText.Say("meetings.claudeNotOurs");
            }
            catch (Exception error) { problem = UiText.Say("meetings.claudeRemoveFailed", "why", error.Message); }
            Tell(claudeProblem, problem, "Err");
            ShowClaude();
            if (problem == null) Host.FocusSoon(allow);
        }
    }
}
