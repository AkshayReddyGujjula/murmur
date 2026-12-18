using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Murmur.App.Settings
{
    // The settings process and the tray talk through registered window messages sent to a
    // message-only window the tray owns. Settings themselves travel through settings.ini and
    // text-rules.json (atomic writes); the messages only say "reload" or ask for one action.
    internal static class SettingsIpc
    {
        internal const string SettingsChanged = "Murmur.SettingsChanged";
        internal const string SuspendShortcuts = "Murmur.SuspendShortcuts";   // wParam = settings process id
        internal const string ResumeShortcuts = "Murmur.ResumeShortcuts";
        internal const string HistoryDelete = "Murmur.HistoryDelete";         // lParam = entry time in UTC ticks
        internal const string HistoryClear = "Murmur.HistoryClear";
        internal const string StatsReset = "Murmur.StatsReset";
        internal const string OpenTeachWord = "Murmur.OpenTeachWord";
        internal const string OpenCorrectionReview = "Murmur.OpenCorrectionReview";
        internal const string OpenBackupRecovery = "Murmur.OpenBackupRecovery";
        internal const string TrayWindowTitle = "Murmur.TrayMessages.v1";
        internal const int SuspendTimeoutMs = 60000;   // the tray resumes on its own after this
        private const int SendTimeoutMs = 3000;
        private static readonly IntPtr MessageParent = new IntPtr(-3);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterWindowMessage(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        internal static uint Id(string name)
        {
            return RegisterWindowMessage(name);
        }

        internal static IntPtr FindTray()
        {
            return FindWindowEx(MessageParent, IntPtr.Zero, null, TrayWindowTitle);
        }

        // False when no tray is running (the change still lands on disk and is read at startup).
        internal static bool Post(string name, IntPtr wParam)
        {
            IntPtr tray = FindTray();
            uint id = Id(name);
            return tray != IntPtr.Zero && id != 0 && PostMessage(tray, id, wParam, IntPtr.Zero);
        }

        // Waits for the tray to finish (bounded). Null when no tray answered.
        internal static bool? Send(string name, IntPtr lParam)
        {
            IntPtr tray = FindTray();
            uint id = Id(name);
            if (tray == IntPtr.Zero || id == 0) return null;
            IntPtr result;
            if (SendMessageTimeout(tray, id, IntPtr.Zero, lParam, 0x0002 /* SMTO_ABORTIFHUNG */, SendTimeoutMs, out result) == IntPtr.Zero)
                return null;
            return result != IntPtr.Zero;
        }
    }

    // Owned by the tray, on its UI thread. Handlers run synchronously inside WndProc.
    internal sealed class TrayMessageWindow : NativeWindow, IDisposable
    {
        private readonly uint _changed, _suspend, _resume, _delete, _clear, _setup, _statsReset;
        private readonly uint _openTeachWord, _openCorrectionReview, _openBackupRecovery;
        public Action SettingsChanged;
        public Action<int> SuspendShortcuts;
        public Action ResumeShortcuts;
        public Func<long, bool> DeleteHistory;
        public Func<bool> ClearHistory;
        public Action<int, IntPtr> SetupRequest;   // Murmur.SetupRequest: action code, wizard window
        public Func<bool> ResetStats;
        public Action OpenTeachWord;
        public Action OpenCorrectionReview;
        public Action OpenBackupRecovery;

        public TrayMessageWindow()
        {
            _changed = SettingsIpc.Id(SettingsIpc.SettingsChanged);
            _suspend = SettingsIpc.Id(SettingsIpc.SuspendShortcuts);
            _resume = SettingsIpc.Id(SettingsIpc.ResumeShortcuts);
            _delete = SettingsIpc.Id(SettingsIpc.HistoryDelete);
            _clear = SettingsIpc.Id(SettingsIpc.HistoryClear);
            _setup = SettingsIpc.Id(Murmur.App.Setup.SetupIpc.SetupRequest);
            _statsReset = SettingsIpc.Id(SettingsIpc.StatsReset);
            _openTeachWord = SettingsIpc.Id(SettingsIpc.OpenTeachWord);
            _openCorrectionReview = SettingsIpc.Id(SettingsIpc.OpenCorrectionReview);
            _openBackupRecovery = SettingsIpc.Id(SettingsIpc.OpenBackupRecovery);
            CreateParams cp = new CreateParams();
            cp.Caption = SettingsIpc.TrayWindowTitle;
            cp.Parent = new IntPtr(-3); // HWND_MESSAGE: never visible, never activated
            CreateHandle(cp);
        }

        protected override void WndProc(ref Message m)
        {
            uint msg = (uint)m.Msg;
            if (msg != 0 && msg >= 0xC000)
            {
                if (msg == _changed) { if (SettingsChanged != null) SettingsChanged(); return; }
                if (msg == _suspend) { if (SuspendShortcuts != null) SuspendShortcuts(unchecked((int)m.WParam.ToInt64())); return; }
                if (msg == _resume) { if (ResumeShortcuts != null) ResumeShortcuts(); return; }
                if (msg == _delete) { m.Result = new IntPtr(DeleteHistory != null && DeleteHistory(m.LParam.ToInt64()) ? 1 : 0); return; }
                if (msg == _clear) { m.Result = new IntPtr(ClearHistory != null && ClearHistory() ? 1 : 0); return; }
                if (msg == _setup) { if (SetupRequest != null) SetupRequest(unchecked((int)m.WParam.ToInt64()), m.LParam); return; }
                if (msg == _statsReset) { m.Result = new IntPtr(ResetStats != null && ResetStats() ? 1 : 0); return; }
                if (msg == _openTeachWord) { if (OpenTeachWord != null) OpenTeachWord(); return; }
                if (msg == _openCorrectionReview) { if (OpenCorrectionReview != null) OpenCorrectionReview(); return; }
                if (msg == _openBackupRecovery) { if (OpenBackupRecovery != null) OpenBackupRecovery(); return; }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }
}
