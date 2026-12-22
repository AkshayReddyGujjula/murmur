using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Murmur.App.Core;

namespace Murmur.App.Settings
{
    // The settings process and the tray talk through registered window messages sent to a
    // message-only window the tray owns. Settings themselves travel through settings.ini and
    // text-rules.json (atomic writes); the messages only say "reload" or ask for one action.
    // The one exception is WM_COPYDATA, which carries a short
    // recording to the tray's loaded speech model and its text back. Those are the user's words: they
    // are never logged or written to disk here.
    internal static class SettingsIpc
    {
        internal const string SettingsChanged = "Murmur.SettingsChanged";
        internal const string SuspendShortcuts = "Murmur.SuspendShortcuts";   // wParam = settings process id
        internal const string ResumeShortcuts = "Murmur.ResumeShortcuts";      // wParam = the recording that ended, 0 after a shortcut was recorded
        internal const string HistoryDelete = "Murmur.HistoryDelete";         // lParam = entry time in UTC ticks
        internal const string HistoryClear = "Murmur.HistoryClear";
        internal const string StatsReset = "Murmur.StatsReset";
        internal const string OpenCorrectionReview = "Murmur.OpenCorrectionReview";
        internal const string OpenBackupRecovery = "Murmur.OpenBackupRecovery";
        internal const string UpdateNow = "Murmur.UpdateNow";                 // the same as clicking Update Murmur in the tray menu
        internal const string PrepareSpeech = "Murmur.PrepareSpeech";         // loads the speech model; wParam = settings process id, lParam = number of the recording that starts right after this, or 0
        internal const int SpeechReady = 1, SpeechMissing = 2, SpeechBusy = 3;   // the answers; 0 = none
        internal const string ShowPlace = "Murmur.ShowSettingsPlace";         // to the Settings window: wParam = SettingsPages number
        internal const string BusyProperty = "Murmur.Busy";                   // set on the Settings window while it asks something
        internal const string TrayWindowTitle = "Murmur.TrayMessages.v1";
        internal const int SuspendTimeoutMs = 60000;   // the tray resumes on its own after this
        private const int SendTimeoutMs = 3000;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const int WM_COPYDATA = 0x004A;
        private static readonly UIntPtr SpeechMagic = new UIntPtr(0x4D525732u);      // "MRW2": number, then 16 kHz 16-bit audio
        private static readonly UIntPtr SpeechReplyMagic = new UIntPtr(0x4D525733u); // "MRW3": number, 1 = text or 0 = problem, then UTF-16
        internal const int MaxSpeechBytes = 4 + 2 * 16000 * 30;
        internal static Func<IntPtr> TrayOverride = null;   // tests: never talk to a Murmur that is really running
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
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, ref COPYDATASTRUCT lParam,
            uint flags, uint timeoutMs, out IntPtr result);

        // Same layout as the native struct on x64: 8, 4 (+ 4 padding), 8 bytes.
        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT
        {
            public UIntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        internal static uint Id(string name)
        {
            return RegisterWindowMessage(name);
        }

        internal static IntPtr FindTray()
        {
            if (TrayOverride != null) return TrayOverride();
            return FindWindowEx(MessageParent, IntPtr.Zero, null, TrayWindowTitle);
        }

        // False when no tray is running (the change still lands on disk and is read at startup).
        internal static bool Post(string name, IntPtr wParam)
        {
            IntPtr tray = FindTray();
            uint id = Id(name);
            return tray != IntPtr.Zero && id != 0 && PostMessage(tray, id, wParam, IntPtr.Zero);
        }

        // SpeechReady: the tray's speech model is there and loads now. recording: the number of the
        // recording that starts next, so that no dictation or meeting starts meanwhile, until it posts ResumeShortcuts or ends.
        internal static int AskPrepareSpeech(int recording)
        {
            IntPtr tray = FindTray(), result;
            uint id = Id(PrepareSpeech);
            if (tray == IntPtr.Zero || id == 0) return 0;
            return SendMessageTimeout(tray, id, new IntPtr(System.Diagnostics.Process.GetCurrentProcess().Id), new IntPtr(recording), SMTO_ABORTIFHUNG, SendTimeoutMs, out result) == IntPtr.Zero ? 0 : result.ToInt32();
        }

        // Waits for the tray to finish (bounded). Null when no tray answered.
        internal static bool? Send(string name, IntPtr lParam)
        {
            IntPtr tray = FindTray();
            uint id = Id(name);
            if (tray == IntPtr.Zero || id == 0) return null;
            IntPtr result;
            if (SendMessageTimeout(tray, id, IntPtr.Zero, lParam, SMTO_ABORTIFHUNG, SendTimeoutMs, out result) == IntPtr.Zero)
                return null;
            return result != IntPtr.Zero;
        }

        // Test seam: the raw send, so malformed payloads can take the real message path.
        internal static bool SendCopyData(IntPtr targetHwnd, UIntPtr magic, byte[] bytes) { return SendCopyData(targetHwnd, IntPtr.Zero, magic, bytes); }

        // A recording for the tray's speech model. The text comes back as SendSpeechReply to replyTo.
        internal static bool SendSpeech(IntPtr tray, IntPtr replyTo, int number, short[] pcm)
        {
            byte[] bytes = new byte[4 + 2 * pcm.Length];
            BitConverter.GetBytes(number).CopyTo(bytes, 0);
            Buffer.BlockCopy(pcm, 0, bytes, 4, 2 * pcm.Length);
            try { return bytes.Length <= MaxSpeechBytes && SendCopyData(tray, replyTo, SpeechMagic, bytes); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }

        internal static bool SendSpeechReply(IntPtr window, int number, bool ok, string text)
        {
            byte[] words = Encoding.Unicode.GetBytes(text ?? "");
            byte[] bytes = new byte[8 + words.Length];
            BitConverter.GetBytes(number).CopyTo(bytes, 0);
            BitConverter.GetBytes(ok ? 1 : 0).CopyTo(bytes, 4);
            words.CopyTo(bytes, 8);
            return SendCopyData(window, IntPtr.Zero, SpeechReplyMagic, bytes);
        }

        internal static bool ReadSpeech(IntPtr lParam, out int number, out short[] pcm)
        {
            number = 0; pcm = null;
            byte[] bytes = Payload(lParam, SpeechMagic, 6, MaxSpeechBytes);
            if (bytes == null) return false;
            number = BitConverter.ToInt32(bytes, 0);
            pcm = new short[(bytes.Length - 4) / 2];
            Buffer.BlockCopy(bytes, 4, pcm, 0, 2 * pcm.Length);
            return true;
        }

        internal static bool ReadSpeechReply(IntPtr lParam, out int number, out bool ok, out string text)
        {
            number = 0; ok = false; text = null;
            byte[] bytes = Payload(lParam, SpeechReplyMagic, 8, 1 << 20);
            if (bytes == null) return false;
            number = BitConverter.ToInt32(bytes, 0);
            ok = BitConverter.ToInt32(bytes, 4) == 1;
            text = Encoding.Unicode.GetString(bytes, 8, bytes.Length - 8);
            return true;
        }

        private static byte[] Payload(IntPtr lParam, UIntPtr magic, int least, int most)
        {
            if (lParam == IntPtr.Zero) return null;
            COPYDATASTRUCT cds = (COPYDATASTRUCT)Marshal.PtrToStructure(lParam, typeof(COPYDATASTRUCT));
            if (cds.dwData != magic || cds.lpData == IntPtr.Zero || cds.cbData < least || cds.cbData > most || cds.cbData % 2 != 0) return null;
            byte[] bytes = new byte[cds.cbData];
            Marshal.Copy(cds.lpData, bytes, 0, bytes.Length);
            return bytes;
        }

        // The window belongs to another process of this same Murmur.exe.
        internal static bool IsOurWindow(IntPtr window)
        {
            uint processId;
            return window != IntPtr.Zero && GetWindowThreadProcessId(window, out processId) != 0 && IpcPeer.IsSiblingProcess(unchecked((int)processId));
        }

        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        private static bool SendCopyData(IntPtr targetHwnd, IntPtr from, UIntPtr magic, byte[] bytes)
        {
            if (targetHwnd == IntPtr.Zero || bytes == null) return false;
            COPYDATASTRUCT cds = new COPYDATASTRUCT();
            cds.dwData = magic;
            cds.cbData = bytes.Length;
            cds.lpData = Marshal.AllocHGlobal(bytes.Length);
            bool release = true;
            try
            {
                Marshal.Copy(bytes, 0, cds.lpData, bytes.Length);
                IntPtr result;
                release = false;
                bool ok = SendMessageTimeout(targetHwnd, WM_COPYDATA, from, ref cds, SMTO_ABORTIFHUNG, SendTimeoutMs, out result) != IntPtr.Zero;
                release = ok;
                return ok && result != IntPtr.Zero;
            }
            finally
            {
                // After a timeout the tray may still read the buffer, so that (small) one is left allocated.
                if (release) Marshal.FreeHGlobal(cds.lpData);
            }
        }

    }

    // Owned by the tray, on its UI thread. Handlers run synchronously inside WndProc.
    internal sealed class TrayMessageWindow : NativeWindow, IDisposable
    {
        private const int WM_COPYDATA = 0x004A;
        private const int WM_POWERBROADCAST = 0x0218;
        private const int PBT_APMSUSPEND = 0x04;
        private const int PBT_APMRESUMESUSPEND = 0x07;
        private const int PBT_APMRESUMEAUTOMATIC = 0x12;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterSuspendResumeNotification(IntPtr recipient, uint flags);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterSuspendResumeNotification(IntPtr registration);

        private IntPtr _powerRegistration;
        private readonly uint _changed, _suspend, _resume, _delete, _clear, _statsReset;
        private readonly uint _openCorrectionReview, _openBackupRecovery, _updateNow, _prepareSpeech;
        public Action SettingsChanged;
        public Action<int> SuspendShortcuts;
        public Action<int> ResumeShortcuts;               // the recording that ended, or 0
        public Func<long, bool> DeleteHistory;
        public Func<bool> ClearHistory;
        public Func<bool> ResetStats;
        public Action OpenCorrectionReview;
        public Action OpenBackupRecovery;
        public Action UpdateNow;
        public Func<int, int, int> PrepareSpeech;         // process, number of its next recording or 0; a Speech... answer
        public Action<IntPtr, int, short[]> Transcribe;   // window to answer, number, audio; answers later
        public Action PowerSuspended = null;
        public Action PowerResumed = null;   // runs twice when the user wakes the PC (automatic, then user resume)

        public TrayMessageWindow()
        {
            _changed = SettingsIpc.Id(SettingsIpc.SettingsChanged);
            _suspend = SettingsIpc.Id(SettingsIpc.SuspendShortcuts);
            _resume = SettingsIpc.Id(SettingsIpc.ResumeShortcuts);
            _delete = SettingsIpc.Id(SettingsIpc.HistoryDelete);
            _clear = SettingsIpc.Id(SettingsIpc.HistoryClear);
            _statsReset = SettingsIpc.Id(SettingsIpc.StatsReset);
            _openCorrectionReview = SettingsIpc.Id(SettingsIpc.OpenCorrectionReview);
            _openBackupRecovery = SettingsIpc.Id(SettingsIpc.OpenBackupRecovery);
            _updateNow = SettingsIpc.Id(SettingsIpc.UpdateNow);
            _prepareSpeech = SettingsIpc.Id(SettingsIpc.PrepareSpeech);
            CreateParams cp = new CreateParams();
            cp.Caption = SettingsIpc.TrayWindowTitle;
            cp.Parent = new IntPtr(-3); // HWND_MESSAGE: never visible, never activated
            CreateHandle(cp);
            // Message-only windows get no broadcasts, so WM_POWERBROADCAST has to be asked for.
            try { _powerRegistration = RegisterSuspendResumeNotification(Handle, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */); }
            catch (EntryPointNotFoundException) { } // before Windows 8
        }

        internal bool ReceivesPowerEvents { get { return _powerRegistration != IntPtr.Zero; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_POWERBROADCAST)
            {
                int power = unchecked((int)m.WParam.ToInt64());
                if (power == PBT_APMSUSPEND)
                {
                    if (PowerSuspended != null) PowerSuspended();
                    m.Result = new IntPtr(1);
                    return;
                }
                if (power == PBT_APMRESUMEAUTOMATIC || power == PBT_APMRESUMESUSPEND)
                {
                    if (PowerResumed != null) PowerResumed();
                    m.Result = new IntPtr(1);
                    return;
                }
            }
            if (m.Msg == WM_COPYDATA)
            {
                m.Result = IntPtr.Zero;
                int number;
                short[] pcm;
                if (Transcribe != null && SettingsIpc.ReadSpeech(m.LParam, out number, out pcm))
                {
                    if (!SettingsIpc.IsOurWindow(m.WParam)) return;
                    Transcribe(m.WParam, number, pcm);
                    m.Result = new IntPtr(1);
                    return;
                }
                return;
            }
            uint msg = (uint)m.Msg;
            if (msg != 0 && msg >= 0xC000)
            {
                if (msg == _changed) { if (SettingsChanged != null) SettingsChanged(); return; }
                if (msg == _suspend) { if (SuspendShortcuts != null) SuspendShortcuts(unchecked((int)m.WParam.ToInt64())); return; }
                if (msg == _resume) { if (ResumeShortcuts != null) ResumeShortcuts(unchecked((int)m.WParam.ToInt64())); return; }
                if (msg == _delete) { m.Result = new IntPtr(DeleteHistory != null && DeleteHistory(m.LParam.ToInt64()) ? 1 : 0); return; }
                if (msg == _clear) { m.Result = new IntPtr(ClearHistory != null && ClearHistory() ? 1 : 0); return; }
                if (msg == _statsReset) { m.Result = new IntPtr(ResetStats != null && ResetStats() ? 1 : 0); return; }
                if (msg == _openCorrectionReview) { if (OpenCorrectionReview != null) OpenCorrectionReview(); return; }
                if (msg == _openBackupRecovery) { if (OpenBackupRecovery != null) OpenBackupRecovery(); return; }
                if (msg == _prepareSpeech) { m.Result = new IntPtr(PrepareSpeech == null ? SettingsIpc.SpeechMissing : PrepareSpeech(unchecked((int)m.WParam.ToInt64()), unchecked((int)m.LParam.ToInt64()))); return; }
                if (msg == _updateNow) { if (UpdateNow != null) UpdateNow(); return; }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_powerRegistration != IntPtr.Zero)
            {
                UnregisterSuspendResumeNotification(_powerRegistration);
                _powerRegistration = IntPtr.Zero;
            }
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }
}
