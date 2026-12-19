using System;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Ui;

namespace Murmur.App
{
    // Alerts on the recording pill: the switch, the log, the list of recent problems and the way back
    // to a tray notice. The texts are in Ui/PillAlerts.cs. UI thread only.
    internal sealed partial class TrayApp
    {
        private AsrError _lastAsrError;        // why the last local take gave no text
        private PillAlert? _recordedAlert;     // the last alert written down, so one event is listed once
        private DateTime _recordedAlertUtc;
        private PillAlert? _explained;         // the alert of the latest result, null when it has none

        // Shows an alert on the pill, or as a tray notice when the pill is not on screen. With the
        // switch off it is only written down. One that stays is removed with EndAlert.
        internal void ShowAlert(PillAlert alert)
        {
            if (AlertOnPill(alert) || _settings == null || !_settings.PillAlerts) return;
            PillAlertText text = PillAlerts.Get(alert);
            NotifyTray("Murmur", text.Text);
        }

        internal void EndAlert(PillAlert alert)
        {
            if (_overlay != null) _overlay.EndAlert(alert);
        }

        // The same for callers that have their own tray notice. False: show that notice. Again: put back
        // what is still true, without listing it twice.
        private bool AlertOnPill(PillAlert alert, bool again = false)
        {
            if (_disposed || _overlay == null) return false;
            if (_overlay.HasAlert(alert)) return true;
            PillAlertText text = PillAlerts.Get(alert);
            if (!again) RecordAlert(text, null);
            return _settings.PillAlerts && !_overlayFailed && _overlay.ShowAlert(text);
        }

        // The overlay asks this for every failed result, refused start and copied-only result.
        private PillAlertText ExplainResult(OverlayMode mode, string message, bool takeEnded)
        {
            _explained = null;
            if (_disposed) return null;
            PillAlertText text = PillAlerts.ForMessage(mode == OverlayMode.Done, message);
            if (text == null && takeEnded && mode == OverlayMode.Error) text = PillAlerts.Get(PillAlert.DictationFailed);
            if (text == null) return null;
            string code = null;
            if (text.Alert == PillAlert.TranscriptionFailed)
            {
                text = PillAlerts.Get(AlertFor(_lastAsrError));
                code = _lastAsrError.ToString();
            }
            RecordAlert(text, code);
            if (!_settings.PillAlerts) return null;
            _explained = text.Alert;
            return text;
        }

        internal static PillAlert AlertFor(AsrError error)
        {
            switch (error)
            {
                case AsrError.Timeout: return PillAlert.TranscriptionTimeout;
                case AsrError.InsufficientMemory:
                case AsrError.MemoryLimit: return PillAlert.TranscriptionMemory;
                case AsrError.ModelNotFound:
                case AsrError.LoadFailed: return PillAlert.TranscriptionModel;
                case AsrError.RuntimeMissing:
                case AsrError.AbiMismatch:
                case AsrError.VersionMismatch:
                case AsrError.RuntimeVerificationFailed: return PillAlert.EngineNotReady;
                default: return PillAlert.TranscriptionFailed;
            }
        }

        // The tray notice of the result just shown, unless the pill explains that same result.
        private void NotifyUnlessOnPill(string title, string message)
        {
            if (_overlay == null || _explained == null || !_overlay.HasAlert(_explained.Value)) NotifyTray(title, message);
        }

        internal Action<string, string> TrayNoticeForTests { get; set; }

        private void NotifyTray(string title, string message)
        {
            if (TrayNoticeForTests != null) TrayNoticeForTests(title, message);
            else if (_tray != null) _tray.Notify(title, message);
        }

        private void RecordAlert(PillAlertText text, string code)
        {
            DateTime now = DateTime.UtcNow;
            if (_recordedAlert == text.Alert && now - _recordedAlertUtc < TimeSpan.FromSeconds(2)) return;
            _recordedAlert = text.Alert;
            _recordedAlertUtc = now;
            string line = text.Text + (code == null ? "" : " (" + code + ")");
            _log.Info("Alert " + text.Alert + ": " + line);
            if (_dataDir != null && !ProblemLog.Add(ProblemLog.PathIn(_dataDir), now, line)) _log.Info("The list of recent problems could not be written.");
        }

        private void OnNoMicSound(int take, bool muted)
        {
            if (_disposed || take == 0 || take != _takeId || _stopping) return;
            _log.Info("The microphone has sent only silence since the take began" + (muted ? " (muted in Windows)." : "."));
            ShowAlert(muted ? PillAlert.MicMuted : PillAlert.MicSilent);
        }

        private void OnOtherSideSilent(MeetingSession session)
        {
            if (_meeting == session && IsMeetingRecording) ShowAlert(PillAlert.MeetingOtherSideSilent);
        }
    }
}
