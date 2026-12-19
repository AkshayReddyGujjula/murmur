using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Meetings;
using Murmur.App.Models;

namespace Murmur.App.Settings
{
    internal sealed partial class MeetingsPane
    {
        private Label _speakerModelStatus, _speakerDownloadStatus;
        private Button _downloadSpeakerModel, _cancelSpeakerDownload, _labelSpeakers;
        private CheckBox _enableSpeakerLabels;
        private ProgressBar _speakerProgress;
        private CancellationTokenSource _speakerDownload;
        private MeetingSpeakerLabelState _speakerState;
        private bool _refreshingSpeakerLabels, _labelingSpeakers;

        private void BuildSpeakerLabels()
        {
            Section("Speaker labels (who said what on the other side)");
            Note("After a meeting, Murmur can label up to eight voices from system audio as Them 1, Them 2, and so on. The labels are anonymous and stay on this PC.");
            _speakerModelStatus = Note("");
            var buttons = Flow();
            _downloadSpeakerModel = MakeButton("Download", delegate { DownloadSpeakerModel(); });
            _downloadSpeakerModel.AccessibleName = "Download Nemotron-3 Diarization";
            _cancelSpeakerDownload = MakeButton("Cancel download", delegate { if (_speakerDownload != null) _speakerDownload.Cancel(); });
            buttons.Controls.Add(_downloadSpeakerModel);
            buttons.Controls.Add(_cancelSpeakerDownload);
            Add(buttons);
            _speakerProgress = Add(new ProgressBar { Maximum = 1000, Width = Host.Px(250), AccessibleName = "Speaker model download progress" });
            _speakerDownloadStatus = Note("");
            _enableSpeakerLabels = Check("Label speakers after meetings", delegate(bool enabled)
            {
                if (_refreshingSpeakerLabels || _speakerState == MeetingSpeakerLabelState.DownloadRequired) return;
                if (!Host.UpdateSettings(delegate(AppSettings settings) { settings.MeetingSpeakerLabels = enabled; })) ReloadSpeakerLabels();
            });
        }

        private void ReloadSpeakerLabels()
        {
            _speakerState = MeetingDiarization.State(Host.Current, Host.DataDirectory);
            bool installed = _speakerState != MeetingSpeakerLabelState.DownloadRequired;
            _refreshingSpeakerLabels = true;
            try
            {
                _speakerModelStatus.Text = installed ? "Nemotron-3 Diarization is installed." : "Needs an extra download: Nemotron-3 Diarization, 104 MB";
                _downloadSpeakerModel.Visible = !installed && _speakerDownload == null;
                _cancelSpeakerDownload.Visible = _speakerProgress.Visible = _speakerDownload != null;
                _enableSpeakerLabels.Enabled = installed;
                _enableSpeakerLabels.Checked = _speakerState == MeetingSpeakerLabelState.Enabled;
            }
            finally { _refreshingSpeakerLabels = false; }
        }

        private async void DownloadSpeakerModel()
        {
            if (_speakerDownload != null) return;
            string root = MeetingDiarization.ModelsRoot(Host.Current, Host.DataDirectory);
            _speakerDownload = new CancellationTokenSource();
            CancellationToken token = _speakerDownload.Token;
            _speakerProgress.Value = 0;
            _speakerDownloadStatus.Text = "Starting download…";
            ReloadSpeakerLabels();
            var progress = new Progress<ModelDownloadProgress>(delegate(ModelDownloadProgress current)
            {
                if (IsDisposed || _speakerDownload == null) return;
                _speakerProgress.Value = ModelsPane.Permille(current.Bytes, current.TotalBytes);
                _speakerDownloadStatus.Text = ModelsPane.DescribeProgress(current);
            });
            try
            {
                await Task.Run(delegate { using (UpdateBusy.Hold(UpdateBusy.Models)) MeetingDiarization.Download(root, ((IProgress<ModelDownloadProgress>)progress).Report, token); });
                if (!IsDisposed) _speakerDownloadStatus.Text = "";
            }
            catch (OperationCanceledException) { if (!IsDisposed) _speakerDownloadStatus.Text = "Download cancelled. Select Download to resume."; }
            catch (Exception error) { if (!IsDisposed) _speakerDownloadStatus.Text = "Download failed. " + ModelDownloader.Describe(error); }
            finally
            {
                _speakerDownload.Dispose();
                _speakerDownload = null;
            }
            if (!IsDisposed) { ReloadSpeakerLabels(); UpdateListButtons(); }
        }

        private async void LabelSelectedSpeakers()
        {
            MeetingSummary meeting = Selected();
            if (_labelingSpeakers || _speakerState == MeetingSpeakerLabelState.DownloadRequired || !MeetingDiarization.CanLabel(meeting)) return;
            _labelingSpeakers = true;
            _labelSpeakers.Text = "Labeling speakers…";
            UpdateListButtons();
            AppSettings settings = Host.Current;
            string dataDirectory = Host.DataDirectory, executable = Host.ExecutablePath;
            try
            {
                string status = await Task.Run(delegate { using (UpdateBusy.Hold(UpdateBusy.Labels)) return MeetingDiarization.LabelExisting(meeting, settings, dataDirectory, executable); });
                if (!IsDisposed) Host.ShowSaved(status);
            }
            catch (Exception error)
            {
                new AppLog(Path.Combine(dataDirectory, "murmur.log")).Error("Could not label meeting speakers", error);
                if (!IsDisposed) Host.ShowError("Couldn't label speakers. " + error.Message);
            }
            finally
            {
                _labelingSpeakers = false;
                if (!IsDisposed)
                {
                    _labelSpeakers.Text = "Label speakers";
                    UpdateListButtons();
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _speakerDownload != null) _speakerDownload.Cancel();
            base.Dispose(disposing);
        }
    }
}
