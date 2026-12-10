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
    internal sealed class MeetingsPane : SettingsPane
    {
        private Label _folder, _shortcutError, _empty;
        private RecorderBox _shortcut;
        private NumericUpDown _retention;
        private CheckBox _echoDedup;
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
                Host.UpdateSettings(delegate(AppSettings s) { s.MeetingsDirectory = null; });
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
            actions.Controls.Add(_delete);
            Add(actions);
        }

        public override void Reload()
        {
            AppSettings s = Host.Current;
            _folder.Text = MeetingPaths.ResolveDirectory(s.MeetingsDirectory);
            _shortcut.Binding = s.MeetingShortcut;
            _shortcutError.Visible = false;
            SetNumber(_retention, s.MeetingAudioRetentionDays);
            _echoDedup.Checked = s.MeetingEchoDedup;
            RefreshMeetings();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            Reload();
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
                Host.UpdateSettings(delegate(AppSettings s) { s.MeetingsDirectory = chosen; });
                Reload();
            }
        }

        private void RefreshMeetings()
        {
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
            _delete.Enabled = s != null && !string.Equals(s.Manifest.Status, MeetingManifest.StatusRecording, StringComparison.OrdinalIgnoreCase);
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
            if (RecycleBin.SendToRecycleBin(s.FolderPath))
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
