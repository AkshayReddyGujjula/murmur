using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // Tray-hosted backup recovery dialog: lists private local dictation backups,
    // transcribes selected audio via the active local engine, and displays text
    // for manual review and copy (never auto-pastes or runs voice commands).
    // The list carries only recorded/duration/status/size metadata — no transcript
    // text — and a recovered transcript is shown only while this dialog is open.
    internal sealed class BackupRecoveryDialog : Form
    {
        private readonly string backupRoot;
        private readonly Func<TakeBackupRecord, LocalOutcome> transcribeBackup;
        private readonly Func<string, string> applyTextPipeline;
        private readonly Func<TakeBackupRecord, bool> deleteBackup;
        private readonly bool privateClipboard;
        private readonly ListView list;
        private readonly TextBox transcript;
        private readonly Label status;
        private readonly Button transcribe, copy, openFolder, delete, refresh;
        private bool busy;

        public BackupRecoveryDialog(
            string backupRoot,
            Func<TakeBackupRecord, LocalOutcome> transcribeBackup,
            Func<string, string> applyTextPipeline,
            Func<TakeBackupRecord, bool> deleteBackup,
            bool privateClipboard = true)
        {
            this.backupRoot = backupRoot;
            this.transcribeBackup = transcribeBackup;
            this.applyTextPipeline = applyTextPipeline;
            this.deleteBackup = deleteBackup;
            this.privateClipboard = privateClipboard;

            Text = "Backup recordings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            ForeColor = SettingsForm.Ink;
            BackColor = Theme.Window;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            TableLayoutPanel layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Px(14)) };
            int width = Px(560);
            layout.Controls.Add(new Label
            {
                Text = "Recover a backup recording by transcribing it here. The text stays in this window for you to copy — " +
                    "Murmur never pastes it into another app or runs it as a voice command.",
                AutoSize = true,
                MaximumSize = new Size(width, 0),
                ForeColor = SettingsForm.Muted,
                Margin = new Padding(0, 0, 0, Px(8))
            });

            list = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Width = width, Height = Px(180), AccessibleName = "Backup recordings", HeaderStyle = ColumnHeaderStyle.Nonclickable };
            list.Columns.Add("Recorded", Px(170));
            list.Columns.Add("Duration", Px(90));
            list.Columns.Add("Status", Px(150));
            list.Columns.Add("Size", Px(100));
            list.SelectedIndexChanged += delegate { UpdateButtons(); };
            layout.Controls.Add(list);

            layout.Controls.Add(new Label { Text = "Recovered transcript:", AutoSize = true, Margin = new Padding(0, Px(10), 0, Px(2)) });
            transcript = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Width = width, Height = Px(110), AccessibleName = "Recovered transcript" };
            transcript.TextChanged += delegate { UpdateButtons(); };
            layout.Controls.Add(transcript);

            status = new Label { AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = SettingsForm.Muted, Margin = new Padding(0, Px(6), 0, Px(6)) };
            status.AccessibleRole = AccessibleRole.StatusBar;
            layout.Controls.Add(status);

            FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, MaximumSize = new Size(width, 0) };
            transcribe = MakeButton("&Transcribe selected", delegate { TranscribeSelected(); });
            copy = MakeButton("&Copy transcript", delegate { CopyTranscript(); });
            openFolder = MakeButton("&Open folder", delegate { OpenFolder(); });
            delete = MakeButton("&Delete selected", delegate { DeleteSelected(); });
            refresh = MakeButton("&Refresh", delegate { RefreshList(true); });
            Button close = MakeButton("Close", delegate { Close(); });
            buttons.Controls.Add(transcribe);
            buttons.Controls.Add(copy);
            buttons.Controls.Add(openFolder);
            buttons.Controls.Add(delete);
            buttons.Controls.Add(refresh);
            buttons.Controls.Add(close);
            layout.Controls.Add(buttons);
            CancelButton = close;
            Controls.Add(layout);
            Theme.StyleForm(this);

            RefreshList(true);
        }

        internal static string FormatDuration(long durationMs)
        {
            long seconds = durationMs > 0 ? durationMs / 1000 : 0;
            return (seconds / 60).ToString(CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        internal static string FormatSize(long sizeBytes)
        {
            if (sizeBytes < 1024) return sizeBytes.ToString(CultureInfo.InvariantCulture) + " B";
            if (sizeBytes < 1024 * 1024) return (sizeBytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            return (sizeBytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
        }

        private int Px(int value)
        {
            float dpi = 96f;
            try
            {
                int deviceDpi = DeviceDpi;
                if (deviceDpi > 0) dpi = deviceDpi;
                else if (IsHandleCreated)
                {
                    using (Graphics graphics = Graphics.FromHwnd(Handle)) dpi = graphics.DpiX;
                }
            }
            catch (Exception) { }
            return (int)Math.Round(value * dpi / 96.0);
        }

        private Button MakeButton(string text, EventHandler click)
        {
            Button button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, UseVisualStyleBackColor = true };
            button.MinimumSize = new Size(0, Px(30));
            button.Padding = new Padding(Px(8), Px(2), Px(8), Px(2));
            button.Click += click;
            return button;
        }

        private void RefreshList(bool clearTranscript)
        {
            if (clearTranscript) transcript.Text = "";
            list.Items.Clear();
            List<TakeBackupRecord> records = new List<TakeBackupRecord>();
            string error = null;
            try { records = new TakeBackupRecorder().ListBackups(backupRoot) ?? records; }
            catch (Exception exception) { error = exception.Message; }
            for (int i = 0; i < records.Count; i++)
            {
                TakeBackupRecord record = records[i];
                DateTime when = record.EndedUtc.HasValue ? record.EndedUtc.Value : record.StartedUtc;
                string whenText = when == DateTime.MinValue ? "" : when.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                string state = record.State.ToString() + (record.Complete ? "" : " (incomplete)");
                ListViewItem item = new ListViewItem(new string[] { whenText, FormatDuration(record.DurationMs), state, FormatSize(record.SizeBytes) });
                item.Tag = record;
                list.Items.Add(item);
            }
            if (error != null) SetStatus("Couldn't read the backup folder: " + error, true);
            else if (records.Count == 0) SetStatus("No backup recordings yet.", false);
            else SetStatus(records.Count == 1 ? "1 backup recording." : records.Count + " backup recordings.", false);
            UpdateButtons();
        }

        private TakeBackupRecord SelectedRecord()
        {
            return list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Tag as TakeBackupRecord;
        }

        private void UpdateButtons()
        {
            if (transcribe == null) return;
            bool selected = SelectedRecord() != null;
            transcribe.Enabled = !busy && selected && transcribeBackup != null;
            delete.Enabled = !busy && selected && deleteBackup != null;
            copy.Enabled = !busy && transcript.TextLength > 0;
            openFolder.Enabled = !String.IsNullOrEmpty(backupRoot);
            refresh.Enabled = !busy;
        }

        private void TranscribeSelected()
        {
            TakeBackupRecord record = SelectedRecord();
            if (record == null || busy) return;
            if (transcribeBackup == null) { SetStatus("Transcription isn't available right now.", true); return; }
            busy = true;
            transcript.Text = "";
            SetStatus("Transcribing backup…", false);
            UpdateButtons();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text = null;
                string error = null;
                try
                {
                    LocalOutcome outcome = transcribeBackup(record);
                    if (outcome == null || !outcome.Ok)
                    {
                        error = outcome == null ? "the local engine gave no result."
                            : !String.IsNullOrEmpty(outcome.Message) ? outcome.Message
                            : outcome.Error.ToString();
                    }
                    else
                    {
                        text = outcome.Text ?? "";
                        if (applyTextPipeline != null && text.Length > 0)
                        {
                            try
                            {
                                string cleaned = applyTextPipeline(text);
                                if (cleaned != null) text = cleaned;
                            }
                            catch (Exception) { /* keep the raw transcription */ }
                        }
                    }
                }
                catch (Exception exception) { error = exception.Message; }
                string resultText = text;
                string resultError = error;
                Post(delegate
                {
                    busy = false;
                    if (resultError != null)
                    {
                        transcript.Text = "";
                        SetStatus("Couldn't transcribe that backup: " + resultError, true);
                    }
                    else
                    {
                        transcript.Text = resultText ?? "";
                        SetStatus(transcript.TextLength == 0
                            ? "Nothing was heard in that backup."
                            : "Transcribed — copy it if you need it. Murmur won't paste it anywhere.", false);
                    }
                    UpdateButtons();
                });
            });
        }

        private void CopyTranscript()
        {
            if (transcript.TextLength == 0) return;
            string error;
            if (ClipboardWriter.TrySetText(transcript.Text, privateClipboard, out error)) SetStatus("Copied", false);
            else SetStatus("Couldn't copy: " + error, true);
        }

        private void OpenFolder()
        {
            if (String.IsNullOrEmpty(backupRoot)) return;
            try { using (Process.Start("explorer.exe", "\"" + backupRoot + "\"")) { } }
            catch (Exception exception) { SetStatus("Couldn't open the folder: " + exception.Message, true); }
        }

        private void DeleteSelected()
        {
            TakeBackupRecord record = SelectedRecord();
            if (record == null || busy || deleteBackup == null) return;
            if (!Theme.ShowConfirm(this, "Delete this backup recording permanently? This cannot be undone.", "Delete", "Cancel")) return;
            bool deleted;
            try { deleted = deleteBackup(record); }
            catch (Exception exception) { SetStatus("Couldn't delete that backup: " + exception.Message, true); return; }
            RefreshList(true);
            SetStatus(deleted ? "Deleted." : "That backup couldn't be deleted.", !deleted);
        }

        private void SetStatus(string text, bool error)
        {
            status.ForeColor = error ? SettingsForm.ErrorRed : SettingsForm.Muted;
            status.Text = text;
        }

        private void Post(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }
    }
}
