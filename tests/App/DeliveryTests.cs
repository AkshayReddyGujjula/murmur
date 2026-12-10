using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Forms;
using Murmur.App.Core;

namespace Murmur.Tests.App
{
    // Pure delivery logic only: no clipboard write, no SendInput, no real
    // window is touched. Win32 calls used here are read-only queries.
    public static class DeliveryTests
    {
        private static void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new Exception(name);
            }
        }

        public static int Main()
        {
            try
            {
                string baseDir = Path.Combine(Path.GetTempPath(), "murmur-delivery-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(baseDir);
                TestChords();
                TestFlatten();
                TestIntegrityAndDecision();
                TestPasswordEdit();
                Console.WriteLine("PASS: terminal chords, newline flattening, integrity and password decisions.");
                TestModifierRelease();
                TestReleaseDelivery();
                Console.WriteLine("PASS: modifier release planning, tagged strokes, bounded release delivery.");
                TestClipboardFormats();
                TestSettings(baseDir);
                TestInspectionIsSafe();
                Console.WriteLine("PASS: private clipboard formats, delivery settings, safe inspection.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void TestChords()
        {
            Check(AutoPaste.ChordFor("notepad.exe", "Notepad") == PasteChord.CtrlV, "notepad uses ctrl+v");
            Check(AutoPaste.ChordFor("chrome.exe", "Chrome_WidgetWin_1") == PasteChord.CtrlV, "chrome uses ctrl+v");
            Check(AutoPaste.ChordFor("WindowsTerminal.exe", "CASCADIA_HOSTING_WINDOW_CLASS") == PasteChord.CtrlShiftV, "windows terminal uses ctrl+shift+v");
            Check(AutoPaste.ChordFor(null, "CASCADIA_HOSTING_WINDOW_CLASS") == PasteChord.CtrlShiftV, "terminal class alone is enough");
            Check(AutoPaste.ChordFor("WINDOWSTERMINAL.EXE", null) == PasteChord.CtrlShiftV, "process match ignores case");
            Check(AutoPaste.ChordFor("OpenConsole.exe", null) == PasteChord.CtrlShiftV, "openconsole uses ctrl+shift+v");
            Check(AutoPaste.ChordFor("alacritty.exe", "Window Class") == PasteChord.CtrlShiftV, "alacritty uses ctrl+shift+v");
            Check(AutoPaste.ChordFor("wezterm-gui.exe", "org.wezfurlong.wezterm") == PasteChord.CtrlShiftV, "wezterm uses ctrl+shift+v");
            Check(AutoPaste.ChordFor("cmd.exe", "ConsoleWindowClass") == PasteChord.CtrlV, "classic console keeps its default ctrl+v");
            Check(AutoPaste.ChordFor("mintty.exe", "mintty") == PasteChord.ShiftInsert, "mintty uses its default shift+insert");
            Check(AutoPaste.ChordFor("Code.exe", "Chrome_WidgetWin_1") == PasteChord.CtrlV, "vs code is not treated as a terminal");
            Check(AutoPaste.ChordFor(null, null) == PasteChord.CtrlV, "unknown target uses ctrl+v");
            Check(AutoPaste.IsTerminal("cmd.exe", "ConsoleWindowClass"), "classic console is a terminal");
            Check(AutoPaste.IsTerminal("mintty.exe", null), "mintty is a terminal");
            Check(!AutoPaste.IsTerminal("notepad.exe", "Notepad"), "notepad is not a terminal");
            Check(AutoPaste.ChordLabel(PasteChord.CtrlV) == "Ctrl+V", "ctrl+v label");
            Check(AutoPaste.ChordLabel(PasteChord.CtrlShiftV) == "Ctrl+Shift+V", "ctrl+shift+v label");
            Check(AutoPaste.ChordLabel(PasteChord.ShiftInsert) == "Shift+Insert", "shift+insert label");
        }

        private static void TestFlatten()
        {
            Check(AutoPaste.FlattenForTerminal("one line") == "one line", "single line unchanged");
            Check(AutoPaste.FlattenForTerminal("first\r\nsecond") == "first second", "crlf becomes a space");
            Check(AutoPaste.FlattenForTerminal("a\nb\rc") == "a b c", "lf and cr become spaces");
            Check(AutoPaste.FlattenForTerminal("a\r\n\r\n\nb") == "a b", "a run of breaks becomes one space");
            Check(AutoPaste.FlattenForTerminal("a \r\nb") == "a b", "no double space after trailing space");
            Check(AutoPaste.FlattenForTerminal("a\r\n b") == "a b", "no double space before leading space");
            Check(AutoPaste.FlattenForTerminal("\r\nstart and end\r\n") == "start and end", "edge breaks dropped");
            Check(AutoPaste.FlattenForTerminal("") == "", "empty stays empty");
            Check(AutoPaste.FlattenForTerminal(null) == null, "null stays null");
            Check(AutoPaste.FlattenForTerminal("tab\there") == "tab\there", "tabs untouched");
        }

        private static void TestIntegrityAndDecision()
        {
            const int low = 0x1000, medium = 0x2000, high = 0x3000, system = 0x4000;
            Check(!AutoPaste.TargetIsMoreTrusted(medium, medium), "same level injects");
            Check(!AutoPaste.TargetIsMoreTrusted(low, medium), "lower target injects");
            Check(AutoPaste.TargetIsMoreTrusted(high, medium), "elevated target is clipboard only");
            Check(AutoPaste.TargetIsMoreTrusted(system, high), "system target above high");
            Check(AutoPaste.TargetIsMoreTrusted(medium, low), "low murmur cannot reach medium target");
            Check(!AutoPaste.TargetIsMoreTrusted(-1, medium), "unknown target proceeds");
            Check(!AutoPaste.TargetIsMoreTrusted(high, -1), "unknown own level proceeds");

            PasteTargetInfo info = new PasteTargetInfo();
            Check(info.TargetIntegrity == -1 && info.OwnIntegrity == -1 && !info.PasswordField, "inspection defaults are unknown");
            PasteDecision decision = AutoPaste.Decide(info);
            Check(decision.Route == PasteRoute.Inject && decision.Chord == PasteChord.CtrlV && !decision.IsTerminal, "unknown target injects ctrl+v");

            info.ProcessName = "WindowsTerminal.exe";
            info.TargetIntegrity = high;
            info.OwnIntegrity = medium;
            decision = AutoPaste.Decide(info);
            Check(decision.Route == PasteRoute.ClipboardOnlyElevated, "elevated terminal is clipboard only");
            Check(decision.IsTerminal && decision.Chord == PasteChord.CtrlShiftV, "elevated terminal keeps chord for the hint");

            info.PasswordField = true;
            Check(AutoPaste.Decide(info).Route == PasteRoute.RefusePassword, "password refusal wins over elevation");
            info.TargetIntegrity = medium;
            Check(AutoPaste.Decide(info).Route == PasteRoute.RefusePassword, "password field refused");
            info.PasswordField = false;
            Check(AutoPaste.Decide(info).Route == PasteRoute.Inject, "same-level terminal injects");
        }

        private static void TestPasswordEdit()
        {
            Check(AutoPaste.IsPasswordEdit("Edit", 0x50010020), "classic password edit");
            Check(AutoPaste.IsPasswordEdit("EDIT", 0x20), "edit class ignores case");
            Check(AutoPaste.IsPasswordEdit("WindowsForms10.EDIT.app.0.141b42a_r6_ad1", 0x20), "winforms password textbox");
            Check(AutoPaste.IsPasswordEdit("RichEdit20W", 0x20), "richedit password");
            Check(AutoPaste.IsPasswordEdit("RICHEDIT50W", 0x20), "richedit50 password");
            Check(!AutoPaste.IsPasswordEdit("Edit", 0x50010000), "plain edit allowed");
            Check(!AutoPaste.IsPasswordEdit("Button", 0x20), "other classes reuse bit 0x20");
            Check(!AutoPaste.IsPasswordEdit("Chrome_RenderWidgetHostHWND", 0x20), "browser content not classic edit");
            Check(!AutoPaste.IsPasswordEdit(null, 0x20), "unknown class allowed");
        }

        private static void TestModifierRelease()
        {
            Check(AutoPaste.InjectedTag == 0x4D524D52, "injected tag is MRMR");
            Check(AutoPaste.PlanModifierRelease(delegate(int vk) { return false; }).Length == 0, "nothing held, nothing released");

            HashSet<int> down = new HashSet<int> { 0xA0, 0xA3 };
            ushort[] plan = AutoPaste.PlanModifierRelease(delegate(int vk) { return down.Contains(vk); });
            Check(plan.Length == 2 && plan[0] == 0xA0 && plan[1] == 0xA3, "left shift and right ctrl released");

            List<int> queried = new List<int>();
            AutoPaste.PlanModifierRelease(delegate(int vk) { queried.Add(vk); return false; });
            int[] expected = { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C };
            Check(queried.Count == expected.Length, "all eight sided modifiers checked");
            for (int i = 0; i < expected.Length; i++) Check(queried.Contains(expected[i]), "modifier checked " + expected[i].ToString("X"));

            // AltGr is logical Right Alt plus Left Ctrl.
            down = new HashSet<int> { 0xA5, 0xA2 };
            plan = AutoPaste.PlanModifierRelease(delegate(int vk) { return down.Contains(vk); });
            Check(plan.Length == 2, "altgr releases both halves");

            KeyStroke[] strokes = AutoPaste.BuildPasteStrokes(new ushort[0], PasteChord.CtrlV);
            Check(Describe(strokes) == "11d 56d 56u 11u", "plain ctrl+v sequence");
            strokes = AutoPaste.BuildPasteStrokes(new ushort[0], PasteChord.CtrlShiftV);
            Check(Describe(strokes) == "11d 10d 56d 56u 10u 11u", "ctrl+shift+v sequence");
            strokes = AutoPaste.BuildPasteStrokes(new ushort[0], PasteChord.ShiftInsert);
            Check(Describe(strokes) == "10d 2Dd 2Du 10u", "shift+insert sequence");

            strokes = AutoPaste.BuildPasteStrokes(new ushort[] { 0xA0, 0xA3 }, PasteChord.CtrlV);
            Check(Describe(strokes) == "A0u A3u 11d 56d 56u 11u", "held shift/ctrl released first, never re-pressed");
            strokes = AutoPaste.BuildPasteStrokes(new ushort[] { 0xA4 }, PasteChord.CtrlV);
            Check(Describe(strokes) == "E8d E8u A4u 11d 56d 56u 11u", "alt release masked so no menu opens");
            strokes = AutoPaste.BuildPasteStrokes(new ushort[] { 0x5B }, PasteChord.CtrlV);
            Check(Describe(strokes) == "E8d E8u 5Bu 11d 56d 56u 11u", "win release masked so start does not open");
            for (int i = 0; i < strokes.Length; i++)
                if (strokes[i].VirtualKey == 0x5B) Check(strokes[i].KeyUp, "released modifier is never pressed again");
        }

        private static string Describe(KeyStroke[] strokes)
        {
            StringBuilder text = new StringBuilder();
            for (int i = 0; i < strokes.Length; i++)
            {
                if (i > 0) text.Append(' ');
                text.Append(strokes[i].VirtualKey.ToString("X2")).Append(strokes[i].KeyUp ? 'u' : 'd');
            }
            return text.ToString();
        }

        private static void TestReleaseDelivery()
        {
            int normal = 0, releasing = 0;
            bool held = true;
            AutoPaste.Injector send = delegate(out string message) {
                normal++;
                message = held ? AutoPaste.KeysHeldError : null;
                return !held;
            };
            AutoPaste.Injector release = delegate(out string message) { releasing++; message = null; return true; };
            string error;

            AutoPasteDelivery delivery = new AutoPasteDelivery();
            Check(delivery.Attempt(0, send, release, out error) == PasteProgress.WaitingForKeys, "held keys wait first");
            Check(delivery.Attempt(AutoPasteDelivery.ReleaseAfterMilliseconds - 1, send, release, out error) == PasteProgress.WaitingForKeys, "still waits before release point");
            Check(releasing == 0, "no synthetic release during the wait");
            Check(delivery.Attempt(AutoPasteDelivery.ReleaseAfterMilliseconds, send, release, out error) == PasteProgress.Sent, "keys still held are released and paste sent");
            Check(releasing == 1, "release injector used once");
            Check(delivery.Attempt(700, send, release, out error) == PasteProgress.Skipped && releasing == 1, "never sends twice");

            delivery = new AutoPasteDelivery();
            held = false;
            normal = 0;
            Check(delivery.Attempt(0, send, release, out error) == PasteProgress.Sent && normal == 1 && releasing == 1, "released keys paste normally");

            delivery = new AutoPasteDelivery();
            Check(delivery.Attempt(1000, send, release, out error) == PasteProgress.Skipped && releasing == 1, "late timer after deadline never pastes");

            delivery = new AutoPasteDelivery();
            AutoPaste.Injector failing = delegate(out string message) { releasing++; message = "Auto-paste skipped: foreground window changed."; return false; };
            Check(delivery.Attempt(650, send, failing, out error) == PasteProgress.Skipped, "release attempt keeps target guards");
            Check(error == "Auto-paste skipped: foreground window changed.", "release attempt reports guard error");

            delivery = new AutoPasteDelivery();
            AutoPaste.Injector password = delegate(out string message) { message = AutoPaste.PasswordError; return false; };
            Check(delivery.Attempt(0, password, release, out error) == PasteProgress.Skipped && error == AutoPaste.PasswordError, "password focus stops delivery");

            delivery = new AutoPasteDelivery();
            held = true;
            Check(delivery.Attempt(800, send, out error) == PasteProgress.WaitingForKeys, "legacy overload never releases keys");
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalLock(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern UIntPtr GlobalSize(IntPtr handle);

        [DllImport("ole32.dll")]
        private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

        // Renders a format exactly as OleFlushClipboard asks for it, without
        // touching the real clipboard.
        private static byte[] Render(System.Runtime.InteropServices.ComTypes.IDataObject data, string format)
        {
            FORMATETC request = new FORMATETC();
            request.cfFormat = unchecked((short)DataFormats.GetFormat(format).Id);
            request.dwAspect = DVASPECT.DVASPECT_CONTENT;
            request.lindex = -1;
            request.tymed = TYMED.TYMED_HGLOBAL;
            if (data.QueryGetData(ref request) != 0) return null;
            STGMEDIUM medium;
            data.GetData(ref request, out medium);
            try
            {
                Check(medium.tymed == TYMED.TYMED_HGLOBAL, format + " rendered as hglobal");
                int size = (int)GlobalSize(medium.unionmember).ToUInt64();
                IntPtr pointer = GlobalLock(medium.unionmember);
                byte[] bytes = new byte[size];
                Marshal.Copy(pointer, bytes, 0, size);
                GlobalUnlock(medium.unionmember);
                return bytes;
            }
            finally
            {
                ReleaseStgMedium(ref medium);
            }
        }

        private static void TestClipboardFormats()
        {
            Check(ClipboardWriter.PrivacyFormats.Length == 3, "three privacy formats");
            Check(Array.IndexOf(ClipboardWriter.PrivacyFormats, "ExcludeClipboardContentFromMonitorProcessing") >= 0, "monitor exclusion format");
            Check(Array.IndexOf(ClipboardWriter.PrivacyFormats, "CanIncludeInClipboardHistory") >= 0, "history exclusion format");
            Check(Array.IndexOf(ClipboardWriter.PrivacyFormats, "CanUploadToCloudClipboard") >= 0, "cloud exclusion format");

            DataObject privateData = ClipboardWriter.BuildDataObject("hello transcript", true);
            Check((string)privateData.GetData(DataFormats.UnicodeText) == "hello transcript", "private copy keeps unicode text");
            for (int i = 0; i < ClipboardWriter.PrivacyFormats.Length; i++)
            {
                string format = ClipboardWriter.PrivacyFormats[i];
                byte[] bytes = Render(privateData, format);
                Check(bytes != null, format + " offered");
                Check(bytes.Length >= 4 && BitConverter.ToInt32(bytes, 0) == 0, format + " carries dword 0");
            }

            DataObject plainData = ClipboardWriter.BuildDataObject("hello transcript", false);
            Check((string)plainData.GetData(DataFormats.UnicodeText) == "hello transcript", "plain copy keeps unicode text");
            for (int i = 0; i < ClipboardWriter.PrivacyFormats.Length; i++)
                Check(Render(plainData, ClipboardWriter.PrivacyFormats[i]) == null, ClipboardWriter.PrivacyFormats[i] + " absent when setting is off");

            string error;
            Check(!ClipboardWriter.TrySetText("", true, out error) && error != null, "empty text never touches the clipboard");
        }

        private static void TestSettings(string baseDir)
        {
            AppSettings defaults = new AppSettings();
            Check(defaults.PrivateClipboard, "private clipboard on by default");
            Check(!defaults.SendEnterAfterPaste, "enter after paste off by default");

            string legacyPath = Path.Combine(baseDir, "legacy.ini");
            File.WriteAllText(legacyPath, "Hotkey=CtrlSpace\nAutoPaste=True\n", new UTF8Encoding(false));
            AppSettings legacy = AppSettings.Load(legacyPath);
            Check(legacy.PrivateClipboard && !legacy.SendEnterAfterPaste, "missing delivery keys use defaults");

            string path = Path.Combine(baseDir, "settings.ini");
            AppSettings settings = new AppSettings();
            settings.PrivateClipboard = false;
            settings.SendEnterAfterPaste = true;
            settings.Save(path);
            string saved = File.ReadAllText(path);
            Check(saved.Contains("PrivateClipboard=False") && saved.Contains("SendEnterAfterPaste=True"), "delivery keys saved");
            AppSettings loaded = AppSettings.Load(path);
            Check(!loaded.PrivateClipboard && loaded.SendEnterAfterPaste, "delivery keys roundtrip");

            File.WriteAllText(path, "PrivateClipboard=maybe\nSendEnterAfterPaste=??\n", new UTF8Encoding(false));
            loaded = AppSettings.Load(path);
            Check(loaded.PrivateClipboard && !loaded.SendEnterAfterPaste, "invalid delivery values keep defaults");
        }

        private static void TestInspectionIsSafe()
        {
            PasteTargetInfo none = AutoPaste.Inspect(IntPtr.Zero);
            Check(none.ProcessName == null && none.ClassName == null && !none.PasswordField, "no window gives unknown target");
            Check(AutoPaste.Decide(none).Route == PasteRoute.Inject, "no window leaves the paste guard to decide");
            Check(!AutoPaste.FocusIsPassword(IntPtr.Zero), "no window is not a password field");
            int own = AutoPaste.CurrentIntegrity();
            Check(own >= 0x1000 && own <= 0x4000, "own integrity level is readable (" + own.ToString("X") + ")");
        }
    }
}
