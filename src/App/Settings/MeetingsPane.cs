using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Meetings;

namespace Murmur.App.Settings
{
    // Local meeting recording settings and past meetings browser.
    internal sealed partial class MeetingsPane : SettingsPane
    {
        private Label _folder, _shortcutError, _empty;
        private RecorderBox _shortcut;
        private NumericUpDown _retention;
        private CheckBox _echoDedup, _detect;
        private readonly List<CheckBox> _detectApps = new List<CheckBox>();
        private Button _claudeAllow, _claudeRemove;
        private Label _claudeStatus, _claudePath, _claudeAuto, _claudeHelp, _claudeError;
        private ListView _list;
        private Button _openTranscript, _openFolder, _delete;

        public MeetingsPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Meetings folder");
            _folder = new Label
            {
                AutoSize = true,
                MaximumSize = new Size(Host.Px(560), 0),
                ForeColor = SettingsForm.Ink,
                AccessibleName = "Meetings folder path"
            };
            Add(_folder);
            FlowLayoutPanel folderButtons = Flow();
            folderButtons.Controls.Add(MakeButton("Change…", delegate { ChangeFolder(); }));
            folderButtons.Controls.Add(MakeButton("Use default", delegate
            {
                if (Host.UpdateSettings(delegate(AppSettings s) { s.MeetingsDirectory = null; })) SyncClaudeSkillAfterFolderChange();
                Reload();
            }));
            folderButtons.Controls.Add(MakeButton("Open folder", delegate
            {
                Host.OpenFolder(MeetingPaths.ResolveDirectory(Host.Current.MeetingsDirectory));
            }));
            Add(folderButtons);
            Note("Recordings are saved locally as 16 kHz mono WAV (~115 MB/hour per track). Pick a drive with plenty of free space.");

            Section("Recording");
            _shortcut = new RecorderBox { AllowNone = true, AccessibleName = "Meeting shortcut" };
            _shortcut.Size = new Size(Host.Px(200), Font.Height + Host.Px(12));
            _shortcut.Recorded += delegate(ShortcutBinding binding) { ApplyMeetingShortcut(binding); };
            Row("Start / stop shortcut", _shortcut);
            _shortcutError = ErrorLabel();

            _retention = Number("Audio retention in days", 0, 3650, 1, delegate(int days)
            {
                Host.UpdateSettings(delegate(AppSettings s) { s.MeetingAudioRetentionDays = days; });
            });
            Row("Keep audio files for", _retention, Inline("days (0 = keep forever; transcripts are always kept)"));

            _echoDedup = Check("Filter speaker echo from your mic (recommended when using speakers)", delegate(bool on)
            {
                Host.UpdateSettings(delegate(AppSettings s) { s.MeetingEchoDedup = on; });
            });
            Note("Meetings always use the local speech engine and never upload audio. Recording others may require their consent — Murmur shows a visible recording indicator whenever a meeting is active.");

            BuildCaptureSection();
            Section("Meeting detection");
            _detect = Check("Ask to record when a meeting starts", delegate(bool on)
            {
                Host.UpdateSettings(delegate(AppSettings s) { s.MeetingDetection = on; });
                UpdateDetectionUi();
            });
            for (int i = 0; i < MeetingApps.Known.Length; i++)
            {
                string key = MeetingApps.Known[i].Key;
                CheckBox app = Check(MeetingApps.Known[i].DisplayName, delegate(bool on)
                {
                    Host.UpdateSettings(delegate(AppSettings s) { s.MeetingDetectionOffApps = MeetingApps.WithApp(s.MeetingDetectionOffApps, key, on); });
                });
                app.Margin = new Padding(Host.Px(22), 0, 0, 0);
                _detectApps.Add(app);
            }
            Note("When one of these apps starts using your microphone, Murmur asks whether to record. It never records on its own. Browsers count only when a window shows a Meet, Teams, Zoom or Webex call.");
            BuildSpeakerLabels();

            Section("Claude Code access");
            _claudeAllow = MakeButton("Allow Claude to access meetings", delegate { AllowClaude(); });
            Add(_claudeAllow);
            _claudeHelp = Note("Adds a Murmur skill to Claude Code so it can read your meeting transcripts (read-only, stays on this PC).");
            _claudeStatus = Add(new Label { AutoSize = true, ForeColor = SettingsForm.Ink, MaximumSize = new Size(Host.Px(560), 0), AccessibleName = "Claude Code access status" });
            _claudePath = Add(new Label { AutoSize = true, ForeColor = SettingsForm.Ink, MaximumSize = new Size(Host.Px(560), 0), AccessibleName = "Claude Code skill path" });
            _claudeAuto = Note("Claude Code will use this automatically when you ask about a meeting");
            _claudeRemove = MakeButton("Remove access", delegate { RemoveClaude(); });
            Add(_claudeRemove);
            _claudeError = ErrorLabel();

            Section("Past meetings");
            _list = new ListView
            {
                View = View.Details,
                FullRowSelect = true,
                HideSelection = false,
                MultiSelect = false,
                Height = Host.Px(170),
                AccessibleName = "Past meetings",
                HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            _list.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _list.Columns.Add("Date", Host.Px(135));
            _list.Columns.Add("Duration", Host.Px(75), HorizontalAlignment.Right);
            _list.Columns.Add("Status", Host.Px(90));
            _list.Columns.Add("Folder", Host.Px(220));
            _list.SelectedIndexChanged += delegate { UpdateListButtons(); };
            _list.DoubleClick += delegate { OpenSelectedTranscriptOrFolder(); };
            _list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
                else if (e.KeyCode == Keys.Enter) { OpenSelectedTranscriptOrFolder(); e.Handled = true; }
            };
            Add(_list);
            _empty = NoteLabel("");
            Add(_empty);

            _openTranscript = MakeButton("Open meeting.md", delegate { OpenSelectedTranscript(); });
            _openFolder = MakeButton("Open folder", delegate { OpenSelectedFolder(); });
            _delete = MakeButton("Delete", delegate { DeleteSelected(); });
            FlowLayoutPanel actions = Flow();
            actions.Controls.Add(_openTranscript);
            actions.Controls.Add(_openFolder);
            actions.Controls.Add(MakeButton("Refresh", delegate { RefreshMeetings(); }));
            _labelSpeakers = MakeButton("Label speakers", delegate { LabelSelectedSpeakers(); });
            actions.Controls.Add(_labelSpeakers);
            actions.Controls.Add(_delete);
            Add(actions);
            VisibleChanged += delegate
            {
                if (!Visible) return;
                ReloadSpeakerLabels();
                UpdateListButtons();
            };
        }

        public override void Reload()
        {
            AppSettings s = Host.Current;
            _folder.Text = MeetingPaths.ResolveDirectory(s.MeetingsDirectory);
            _shortcut.Binding = s.MeetingShortcut;
            _shortcutError.Visible = false;
            SetNumber(_retention, s.MeetingAudioRetentionDays);
            _echoDedup.Checked = s.MeetingEchoDedup;
            ReloadCapture();
            _detect.Checked = s.MeetingDetection;
            for (int i = 0; i < _detectApps.Count; i++)
                _detectApps[i].Checked = MeetingApps.IsAppOn(s.MeetingDetectionOffApps, MeetingApps.Known[i].Key);
            UpdateDetectionUi();
            UpdateClaudeAccessUi();
            RefreshMeetings();
        }

        private void UpdateDetectionUi()
        {
            for (int i = 0; i < _detectApps.Count; i++) _detectApps[i].Enabled = _detect.Checked;
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            Reload();
        }

        // Access state comes from the skill file itself: installed means a file carrying
        // Murmur's marker exists at the central Claude Code skill path.
        private void UpdateClaudeAccessUi()
        {
            string skillPath = ClaudeSkill.DefaultSkillPath();
            bool installed = ClaudeSkill.IsInstalled(skillPath);
            _claudeAllow.Visible = !installed;
            _claudeHelp.Visible = !installed;
            _claudeStatus.Visible = installed;
            _claudeStatus.Text = "✓ Claude Code can read your meetings";
            _claudePath.Visible = installed;
            _claudePath.Text = skillPath ?? "";
            _claudeAuto.Visible = installed;
            _claudeRemove.Visible = installed;
        }

        private void AllowClaude()
        {
            try
            {
                string meetingsRoot = MeetingPaths.ResolveDirectory(Host.Current.MeetingsDirectory);
                ClaudeSkill.Write(ClaudeSkill.DefaultSkillPath(), meetingsRoot);
                _claudeError.Visible = false;
                UpdateClaudeAccessUi();
                Host.ShowSaved("Access allowed");
            }
            catch (Exception ex)
            {
                _claudeError.Text = "Couldn't write the skill file: " + ex.Message;
                _claudeError.Visible = true;
                UpdateClaudeAccessUi();
            }
        }

        private void RemoveClaude()
        {
            string skillPath = ClaudeSkill.DefaultSkillPath();
            try
            {
                if (ClaudeSkill.Remove(skillPath))
                {
                    _claudeError.Visible = false;
                }
                else if (skillPath != null && File.Exists(skillPath))
                {
                    _claudeError.Text = "Couldn't remove the skill file: it was not created by Murmur, so Murmur left it alone.";
                    _claudeError.Visible = true;
                }
                UpdateClaudeAccessUi();
            }
            catch (Exception ex)
            {
                _claudeError.Text = "Couldn't remove the skill file: " + ex.Message;
                _claudeError.Visible = true;
                UpdateClaudeAccessUi();
            }
        }

        private void SyncClaudeSkillAfterFolderChange()
        {
            try
            {
                ClaudeSkill.SyncIfInstalled(ClaudeSkill.DefaultSkillPath(), MeetingPaths.ResolveDirectory(Host.Current.MeetingsDirectory));
            }
            catch (Exception ex)
            {
                _claudeError.Text = "Couldn't update the skill file: " + ex.Message;
                _claudeError.Visible = true;
            }
        }

        private void ApplyMeetingShortcut(ShortcutBinding meeting)
        {
            AppSettings cur = Host.Current;
            string error = ShortcutValidation.Check(cur.DictationShortcut, cur.PasteLastShortcut, meeting);
            if (error != null)
            {
                _shortcutError.Text = error;
                _shortcutError.Visible = true;
                _shortcut.Binding = cur.MeetingShortcut;
                return;
            }
            _shortcutError.Visible = false;
            if (Host.UpdateSettings(delegate(AppSettings s) { s.MeetingShortcut = meeting; }))
            {
                _shortcut.Binding = Host.Current.MeetingShortcut;
            }
        }

        private void ChangeFolder()
        {
            string current = MeetingPaths.ResolveDirectory(Host.Current.MeetingsDirectory);
            using (FolderBrowserDialog dialog = new FolderBrowserDialog
            {
                Description = "Choose where Murmur saves meeting recordings and transcripts.",
                ShowNewFolderButton = true,
                SelectedPath = Directory.Exists(current) ? current : ""
            })
            {
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                string chosen = (dialog.SelectedPath ?? "").Trim();
                if (string.IsNullOrEmpty(chosen) || !Path.IsPathRooted(chosen))
                {
                    Host.ShowError("Please choose a valid folder path.");
                    return;
                }
                if (MeetingPaths.IsReparsePoint(chosen))
                {
                    Host.ShowError("Please choose a regular folder rather than a symbolic link or junction.");
                    return;
                }
                if (Host.UpdateSettings(delegate(AppSettings s) { s.MeetingsDirectory = chosen; })) SyncClaudeSkillAfterFolderChange();
                Reload();
            }
        }

        private void RefreshMeetings()
        {
            ReloadSpeakerLabels();
            _list.BeginUpdate();
            _list.Items.Clear();
            string dir = MeetingPaths.ResolveDirectory(Host.Current.MeetingsDirectory);
            List<MeetingSummary> meetings = MeetingCatalog.ListMeetings(dir);
            for (int i = 0; i < meetings.Count; i++)
            {
                MeetingSummary m = meetings[i];
                string dateText = m.Manifest.StartUtc != DateTime.MinValue
                    ? m.Manifest.StartUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
                    : m.FolderName;
                string duration = MeetingExporter.FormatHms(m.Manifest.DurationMs);
                string status = FormatStatus(m.Manifest.Status);
                ListViewItem item = new ListViewItem(new string[] { dateText, duration, status, m.FolderName });
                item.Tag = m;
                _list.Items.Add(item);
            }
            _list.EndUpdate();
            _empty.Text = meetings.Count == 0
                ? "No meetings recorded yet. Press " + Host.Current.MeetingShortcut.Label + " to start."
                : meetings.Count + (meetings.Count == 1 ? " meeting saved." : " meetings saved.");
            UpdateListButtons();
        }

        private MeetingSummary Selected()
        {
            return _list.SelectedItems.Count == 0 ? null : (MeetingSummary)_list.SelectedItems[0].Tag;
        }

        private void UpdateListButtons()
        {
            MeetingSummary s = Selected();
            _openTranscript.Enabled = s != null && s.HasMarkdown;
            _openFolder.Enabled = s != null;
            _delete.Enabled = !_labelingSpeakers && s != null && !string.Equals(s.Manifest.Status, MeetingManifest.StatusRecording, StringComparison.OrdinalIgnoreCase);
            _labelSpeakers.Enabled = !_labelingSpeakers && _speakerState != MeetingSpeakerLabelState.DownloadRequired && MeetingDiarization.CanLabel(s);
        }

        private void OpenSelectedTranscript()
        {
            MeetingSummary s = Selected();
            if (s == null) return;
            string md = Path.Combine(s.FolderPath, MeetingPaths.MarkdownName);
            if (!File.Exists(md))
            {
                Host.ShowError("meeting.md has not been generated for this meeting yet.");
                return;
            }
            try { Process.Start(new ProcessStartInfo(md) { UseShellExecute = true }); }
            catch (Exception ex) { Host.ShowError("Couldn't open meeting.md: " + ex.Message); }
        }

        private void OpenSelectedFolder()
        {
            MeetingSummary s = Selected();
            if (s != null) Host.OpenFolder(s.FolderPath);
        }

        private void OpenSelectedTranscriptOrFolder()
        {
            MeetingSummary s = Selected();
            if (s == null) return;
            if (s.HasMarkdown) OpenSelectedTranscript();
            else OpenSelectedFolder();
        }

        private void DeleteSelected()
        {
            if (_labelingSpeakers) return;
            MeetingSummary s = Selected();
            if (s == null) return;
            if (string.Equals(s.Manifest.Status, MeetingManifest.StatusRecording, StringComparison.OrdinalIgnoreCase))
            {
                Host.ShowError("Stop the active meeting recording before deleting it.");
                return;
            }
            if (MessageBox.Show(
                FindForm(),
                "Move meeting \"" + s.FolderName + "\" to the Recycle Bin?",
                SettingsProgram.WindowTitle,
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question) != DialogResult.OK)
            {
                return;
            }
            bool recycled;
            try
            {
                using (DiarizationRewrite.Acquire(s.FolderPath)) recycled = RecycleBin.SendToRecycleBin(s.FolderPath);
            }
            catch (IOException error)
            {
                Host.ShowError(error.Message);
                return;
            }
            if (recycled)
            {
                Host.ShowSaved("Deleted");
                RefreshMeetings();
            }
            else
            {
                Host.ShowError("Couldn't move the meeting folder to the Recycle Bin.");
            }
        }

        private static string FormatStatus(string status)
        {
            if (string.Equals(status, MeetingManifest.StatusRecording, StringComparison.OrdinalIgnoreCase)) return "Recording";
            if (string.Equals(status, MeetingManifest.StatusInterrupted, StringComparison.OrdinalIgnoreCase)) return "Recovered";
            return "Finished";
        }
    }
}
