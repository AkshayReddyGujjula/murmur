using System;
using Murmur.App.Audio;
using Murmur.App.Meetings;

namespace Murmur.App
{
    // "Record audio from: Only this app" wiring for meetings. Never widens to system audio
    // without the user choosing it in a prompt.
    internal sealed partial class TrayApp
    {
        // Fills the Them-track source on options. Returns false when the user cancelled the start.
        private bool ConfigureMeetingCapture(MeetingOptions options)
        {
            if (!_settings.MeetingCaptureAppOnly || String.IsNullOrEmpty(_settings.MeetingCaptureApp)) return true;

            int build = ProcessLoopbackSupport.CurrentBuild();
            AppCapturePlan plan = AppCapturePlanner.Plan(true, _settings.MeetingCaptureApp, build, new ToolhelpProcessSource().Snapshot());
            _log.Info("Meeting capture plan: " + plan.Decision + " for " + plan.ExeName + " (Windows build " + build + ").");
            if (plan.Decision == AppCaptureDecision.SystemAudio) return true;
            if (plan.Decision == AppCaptureDecision.BuildTooOld || plan.Decision == AppCaptureDecision.AppNotRunning)
            {
                return StartupFailure.Ask(
                    plan.Message + "\r\n\r\nAll system audio includes every app's sound, such as videos and notifications.",
                    "Record all system audio",
                    "Cancel");
            }

            AppCaptureController capture = new AppCaptureController(plan.ExeName, plan.DisplayName);
            capture.Diagnostic += delegate(string line) { _log.Info(line); };
            capture.Notice += delegate(string message)
            {
                Post(delegate { if (_tray != null && IsMeetingRecording) _tray.Notify("Meeting audio notice", message); });
            };
            capture.CannotCaptureSeparately += delegate(string message)
            {
                Post(delegate { OfferSystemAudioSwitch(capture, message); });
            };
            options.LoopbackBackendFactory = capture.CreateBackend;
            options.CaptureApp = plan.ExeName;
            options.CaptureAppName = plan.DisplayName;
            if (plan.Message.Length > 0 && _tray != null) _tray.Notify("Recording " + plan.DisplayName + " only", plan.Message);
            return true;
        }

        private void OfferSystemAudioSwitch(AppCaptureController capture, string message)
        {
            if (!IsMeetingRecording || capture.SwitchedToSystem) return;
            bool agreed = StartupFailure.Ask(
                message + "\r\n\r\nSwitch this meeting to all system audio? That also records other apps' sound, such as videos and notifications.",
                "Switch to all system audio",
                "Keep app only");
            if (agreed && IsMeetingRecording) capture.SwitchToSystem();
        }
    }
}
