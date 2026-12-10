using System;
using System.Collections.Generic;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;

namespace Murmur.App.Settings
{
    // "Record audio from": all system audio (default) or only one app's process tree.
    internal sealed partial class MeetingsPane
    {
        private ComboBox _captureSource, _captureApp;
        private Label _captureNote, _captureSourceCaption, _captureAppCaption;
        private List<CaptureAppChoice> _captureChoices;
        private LoopbackSupportLevel _captureSupport;

        private void BuildCaptureSection()
        {
            _captureSupport = ProcessLoopbackSupport.ForBuild(ProcessLoopbackSupport.CurrentBuild());
            Section("Record audio from");
            _captureSource = Combo("Record audio from", new string[] { "All system audio", "Only this app" }, delegate(int index)
            {
                bool appOnly = index == 1;
                string exe = SelectedCaptureExe();
                Host.UpdateSettings(delegate(AppSettings s)
                {
                    s.MeetingCaptureAppOnly = appOnly;
                    if (appOnly && exe.Length > 0) s.MeetingCaptureApp = exe;
                });
                UpdateCaptureUi();
            });
            _captureSourceCaption = RowCaption(Row("Other side's audio", _captureSource));
            _captureApp = Combo("App to record", new string[0], delegate(int index)
            {
                string exe = SelectedCaptureExe();
                if (exe.Length > 0) Host.UpdateSettings(delegate(AppSettings s) { s.MeetingCaptureApp = exe; });
                UpdateCaptureUi();
            });
            _captureAppCaption = RowCaption(Row("Only this app", _captureApp, MakeButton("Refresh", delegate { LoadCaptureChoices(); ReloadCapture(); })));
            _captureNote = Note("");
        }

        private void ReloadCapture()
        {
            AppSettings s = Host.Current;
            if (_captureChoices == null) LoadCaptureChoices();
            bool supported = _captureSupport != LoopbackSupportLevel.Unsupported;
            _captureSource.Enabled = supported;
            Select(_captureSource, supported && s.MeetingCaptureAppOnly ? 1 : 0);
            int found = -1;
            for (int i = 0; i < _captureChoices.Count; i++)
            {
                if (string.Equals(_captureChoices[i].ExeName, s.MeetingCaptureApp, StringComparison.OrdinalIgnoreCase)) { found = i; break; }
            }
            if (found < 0 && _captureChoices.Count > 0) found = 0;
            if (found >= 0) Select(_captureApp, found);
            UpdateCaptureUi();
        }

        private void LoadCaptureChoices()
        {
            try { _captureChoices = AudioSessionApps.ListChoices(Host.Current.MeetingCaptureApp); }
            catch (Exception) { _captureChoices = new List<CaptureAppChoice>(); }
            _captureApp.BeginUpdate();
            _captureApp.Items.Clear();
            foreach (CaptureAppChoice c in _captureChoices) _captureApp.Items.Add(c.Label);
            _captureApp.EndUpdate();
        }

        private string SelectedCaptureExe()
        {
            int i = _captureApp.SelectedIndex;
            return _captureChoices != null && i >= 0 && i < _captureChoices.Count ? _captureChoices[i].ExeName : "";
        }

        private void UpdateCaptureUi()
        {
            bool appOnly = _captureSource.SelectedIndex == 1;
            _captureApp.Enabled = appOnly;
            DimCaption(_captureSourceCaption, _captureSource.Enabled);
            DimCaption(_captureAppCaption, _captureApp.Enabled);
            string exe = SelectedCaptureExe();
            string name = AudioSessionApps.FriendlyName(exe);
            if (_captureSupport == LoopbackSupportLevel.Unsupported)
                _captureNote.Text = "Recording only one app needs Windows 10 version 2004 or later. Meetings record all system audio.";
            else if (!appOnly)
                _captureNote.Text = "Records everything this PC plays, including videos and notifications.";
            else if (exe.Length == 0)
                _captureNote.Text = "Choose the meeting app to record.";
            else if (AudioSessionApps.IsExperimental(exe))
                _captureNote.Text = "Experimental: the Teams desktop app may record as silence. Murmur will warn you and ask before switching to all system audio. Teams in a browser works.";
            else if (AudioSessionApps.IsBrowser(exe))
                _captureNote.Text = "Records every tab and window of " + name + "; one tab can't be separated. Other apps' sound is left out.";
            else
                _captureNote.Text = "Only " + name + "'s sound is recorded for the other side. Videos, music and notifications from other apps are left out.";
            if (appOnly && _captureSupport == LoopbackSupportLevel.Experimental)
                _captureNote.Text += " This Windows build supports it experimentally.";
        }
    }
}
