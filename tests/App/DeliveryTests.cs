using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Core;

namespace Murmur.Tests.App
{
    // Offline by default. Opt in to the real clipboard tests on a test session.
    public static class DeliveryTests
    {
        private static void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new Exception(name);
            }
        }

        [STAThread]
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
                TestEnterAllowed();
                TestStalledDelivery();
                TestRulesReader(baseDir);
                Console.WriteLine("PASS: enter focus re-check, stall-tolerant paste wait, rules reload keeps last good rules.");
                TestTargetRestore();
                TestPasteIntoSettings(baseDir);
                Console.WriteLine("PASS: paste into the original window: restore, guards, return, copy-only fallbacks, settings.");
                TestLiveTypingGuardsAndFocusStop();
                TestLiveTypingReconciliation();
                TestLiveTypingCommandGuardAndUnicode();
                TestLiveTypingPacing();
                TestTailPatchDelivery();
                TestUiaPasswordCheck();
                Console.WriteLine("PASS: live typing guards, focus-change stop, reconciliation, command guard, tail-patch retry and UIA password checks.");
                if (Environment.GetEnvironmentVariable("MURMUR_TEST_LIVE_CLIPBOARD") == "1")
                {
                    TestLiveClipboard(baseDir);
                    Console.WriteLine("PASS: STA clipboard round-trip, sequence guard, copy-only, consecutive pastes and size cap.");
                }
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
            Check(AutoPaste.ChordFor("putty.exe", "PuTTY") == PasteChord.ShiftInsert && AutoPaste.IsTerminal("putty.exe", "PuTTY"), "putty uses shift+insert");
            Check(AutoPaste.ChordFor(null, "PuTTY") == PasteChord.ShiftInsert, "putty class alone is enough");
            Check(AutoPaste.ChordFor("kitty.exe", "KiTTY") == PasteChord.ShiftInsert && AutoPaste.IsTerminal("kitty.exe", "KiTTY"), "kitty uses shift+insert");
            Check(AutoPaste.ChordFor("ConEmu64.exe", "VirtualConsoleClass") == PasteChord.ShiftInsert && AutoPaste.IsTerminal("ConEmu64.exe", "VirtualConsoleClass"), "conemu uses shift+insert");
            Check(AutoPaste.ChordFor(null, "VirtualConsoleClass") == PasteChord.ShiftInsert, "conemu class alone is enough");
            Check(AutoPaste.ChordFor("Tabby.exe", "Chrome_WidgetWin_1") == PasteChord.CtrlShiftV && AutoPaste.IsTerminal("Tabby.exe", "Chrome_WidgetWin_1"), "tabby uses ctrl+shift+v");
            Check(AutoPaste.ChordFor("Code.exe", "Chrome_WidgetWin_1") == PasteChord.CtrlV && !AutoPaste.IsTerminal("Code.exe", "Chrome_WidgetWin_1"), "vs code is not treated as a terminal");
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
            Check(AutoPaste.FlattenForTerminal("a  \r\n   b") == "a b", "spaces around a break collapse to one");
            Check(AutoPaste.FlattenForTerminal("a\t\n\tb") == "a b", "tabs around a break collapse too");
            Check(AutoPaste.FlattenForTerminal("x  y\nz") == "x  y z", "spaces away from breaks untouched");
            Check(AutoPaste.FlattenForTerminal("end  \r\n") == "end", "trailing spaces before an edge break dropped");
        }

        private static void TestIntegrityAndDecision()
        {
            const int low = 0x1000, medium = 0x2000, high = 0x3000, system = 0x4000;
            Check(!AutoPaste.TargetIsMoreTrusted(medium, medium), "same level injects");
            Check(!AutoPaste.TargetIsMoreTrusted(low, medium), "lower target injects");
            Check(AutoPaste.TargetIsMoreTrusted(high, medium), "elevated target is clipboard only");
            Check(AutoPaste.TargetIsMoreTrusted(system, high), "system target above high");
            Check(AutoPaste.TargetIsMoreTrusted(medium, low), "low murmur cannot reach medium target");
            Check(!AutoPaste.TargetIsMoreTrusted(-1, medium), "unknown target is not 'more trusted'");
            Check(!AutoPaste.TargetIsMoreTrusted(high, -1), "unknown own level is not 'more trusted'");

            PasteTargetInfo info = new PasteTargetInfo();
            Check(info.TargetIntegrity == -1 && info.OwnIntegrity == -1 && !info.PasswordField && !info.HasWindow, "inspection defaults are unknown");
            PasteDecision decision = AutoPaste.Decide(info);
            Check(decision.Route == PasteRoute.Inject && decision.Chord == PasteChord.CtrlV && !decision.IsTerminal, "no window leaves the paste guard to decide");

            // A known window whose integrity cannot be read is clipboard-only, never "Pasted".
            info.HasWindow = true;
            info.OwnIntegrity = medium;
            Check(AutoPaste.Decide(info).Route == PasteRoute.ClipboardOnlyUnknown, "unknown target integrity is clipboard only");
            info.TargetIntegrity = medium;
            info.OwnIntegrity = -1;
            Check(AutoPaste.Decide(info).Route == PasteRoute.ClipboardOnlyUnknown, "unknown own integrity is clipboard only");
            info.OwnIntegrity = medium;
            Check(AutoPaste.Decide(info).Route == PasteRoute.Inject, "known same level injects");
            info.TargetIntegrity = -1;
            info.PasswordField = true;
            Check(AutoPaste.Decide(info).Route == PasteRoute.RefusePassword, "password refusal wins over unknown integrity");
            info = new PasteTargetInfo();
            info.HasWindow = true;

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
            long t = 0;
            while (t + 25 < AutoPasteDelivery.ReleaseAfterMilliseconds)
            {
                t += 25;
                Check(delivery.Attempt(t, send, release, out error) == PasteProgress.WaitingForKeys, "still waits before release point at " + t);
            }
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
            held = true;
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
            Check(ClipboardWriter.PrivacyFormats.Count == 3, "three privacy formats");
            Check(ClipboardWriter.PrivacyFormats.Contains("ExcludeClipboardContentFromMonitorProcessing"), "monitor exclusion format");
            Check(ClipboardWriter.PrivacyFormats.Contains("CanIncludeInClipboardHistory"), "history exclusion format");
            Check(ClipboardWriter.PrivacyFormats.Contains("CanUploadToCloudClipboard"), "cloud exclusion format");
            Check(((ICollection<string>)ClipboardWriter.PrivacyFormats).IsReadOnly, "privacy formats are read-only");

            DataObject privateData = ClipboardWriter.BuildDataObject("hello transcript", true);
            Check((string)privateData.GetData(DataFormats.UnicodeText) == "hello transcript", "private copy keeps unicode text");
            for (int i = 0; i < ClipboardWriter.PrivacyFormats.Count; i++)
            {
                string format = ClipboardWriter.PrivacyFormats[i];
                byte[] bytes = Render(privateData, format);
                Check(bytes != null, format + " offered");
                Check(bytes.Length >= 4 && BitConverter.ToInt32(bytes, 0) == 0, format + " carries dword 0");
            }

            DataObject plainData = ClipboardWriter.BuildDataObject("hello transcript", false);
            Check((string)plainData.GetData(DataFormats.UnicodeText) == "hello transcript", "plain copy keeps unicode text");
            for (int i = 0; i < ClipboardWriter.PrivacyFormats.Count; i++)
                Check(Render(plainData, ClipboardWriter.PrivacyFormats[i]) == null, ClipboardWriter.PrivacyFormats[i] + " absent when setting is off");

            Check(Render(privateData, ClipboardWriter.MarkerFormat) == null, "no marker without an id");
            Guid id = Guid.NewGuid();
            DataObject marked = ClipboardWriter.BuildDataObject("hello transcript", false, id);
            byte[] markerBytes = Render(marked, ClipboardWriter.MarkerFormat);
            Check(markerBytes != null && markerBytes.Length >= 16, "marker format offered");
            byte[] first16 = new byte[16];
            Array.Copy(markerBytes, first16, 16);
            Check(new Guid(first16) == id, "marker carries this write's id");
            Check(!ClipboardWriter.HasMarker(Guid.Empty), "empty marker never matches");

            string error;
            Check(!ClipboardWriter.TrySetText("", true, out error) && error != null, "empty text never touches the clipboard");
            Guid none;
            Check(!ClipboardWriter.TrySetText("", true, out none, out error) && none == Guid.Empty, "failed write has no marker");

            // Delayed-render heavy OLE container formats are excluded from ClipboardSnapshot.
            HashSet<uint> skippedOle = ClipboardSnapshot.BuildSkippedFormatSet();
            Check(skippedOle.Contains(ClipboardSnapshot.RegisterClipboardFormat("Embed Source")), "Embed Source skipped");
            Check(skippedOle.Contains(ClipboardSnapshot.RegisterClipboardFormat("Embedded Object")), "Embedded Object skipped");
            Check(skippedOle.Contains(ClipboardSnapshot.RegisterClipboardFormat("Object Descriptor")), "Object Descriptor skipped");
            Check(skippedOle.Contains(ClipboardSnapshot.RegisterClipboardFormat("Ole Private Data")), "Ole Private Data skipped");
            Check(!skippedOle.Contains(ClipboardSnapshot.UnicodeText) && ClipboardSnapshot.CanClone(ClipboardSnapshot.UnicodeText), "UnicodeText still cloned");
        }

        private static void TestSettings(string baseDir)
        {
            AppSettings defaults = new AppSettings();
            Check(defaults.PrivateClipboard, "private clipboard on by default");
            Check(defaults.RestoreClipboardAfterPaste, "clipboard restoration on by default");
            Check(!defaults.SendEnterAfterPaste, "enter after paste off by default");

            string legacyPath = Path.Combine(baseDir, "legacy.ini");
            File.WriteAllText(legacyPath, "Hotkey=CtrlSpace\nAutoPaste=True\n", new UTF8Encoding(false));
            AppSettings legacy = AppSettings.Load(legacyPath);
            Check(legacy.PrivateClipboard && legacy.RestoreClipboardAfterPaste && !legacy.SendEnterAfterPaste, "missing delivery keys use defaults");

            string path = Path.Combine(baseDir, "settings.ini");
            AppSettings settings = new AppSettings();
            settings.PrivateClipboard = false;
            settings.RestoreClipboardAfterPaste = false;
            settings.SendEnterAfterPaste = true;
            settings.Save(path);
            string saved = File.ReadAllText(path);
            Check(saved.Contains("PrivateClipboard=False") && saved.Contains("SendEnterAfterPaste=True"), "delivery keys saved");
            Check(saved.Contains("RestoreClipboardAfterPaste=False"), "restore setting saved");
            AppSettings loaded = AppSettings.Load(path);
            Check(!loaded.PrivateClipboard && !loaded.RestoreClipboardAfterPaste && loaded.SendEnterAfterPaste, "delivery keys roundtrip");
            settings.RestoreClipboardAfterPaste = true;
            settings.Save(path);
            Check(AppSettings.Load(path).RestoreClipboardAfterPaste, "explicitly enabled restore setting roundtrips");

            File.WriteAllText(path, "PrivateClipboard=maybe\nRestoreClipboardAfterPaste=??\nSendEnterAfterPaste=??\n", new UTF8Encoding(false));
            loaded = AppSettings.Load(path);
            Check(loaded.PrivateClipboard && loaded.RestoreClipboardAfterPaste && !loaded.SendEnterAfterPaste, "invalid delivery values keep defaults");
        }

        private static void TestLiveClipboard(string baseDir)
        {
            using (Control owner = new Control())
            using (ClipboardRestore restore = new ClipboardRestore())
            {
                IntPtr window = owner.Handle;
                uint unicode = ClipboardSnapshot.UnicodeText;
                uint rtf = ClipboardSnapshot.RegisterClipboardFormat(DataFormats.Rtf);
                uint html = ClipboardSnapshot.RegisterClipboardFormat(DataFormats.Html);
                uint custom = ClipboardSnapshot.RegisterClipboardFormat("Murmur.Tests.CustomBinary");
                uint exclusion = ClipboardSnapshot.RegisterClipboardFormat(ClipboardWriter.PrivacyFormats[0]);
                uint history = ClipboardSnapshot.RegisterClipboardFormat(ClipboardWriter.PrivacyFormats[1]);
                uint cloud = ClipboardSnapshot.RegisterClipboardFormat(ClipboardWriter.PrivacyFormats[2]);
                const uint bitmap = 2, dib = 8, files = 15, dibV5 = 17;
                var originals = new Dictionary<uint, byte[]> {
                    { unicode, Encoding.Unicode.GetBytes("Original \u2603\0") },
                    { rtf, Encoding.ASCII.GetBytes("{\\rtf1\\ansi Original}\0") },
                    { html, Encoding.UTF8.GetBytes("<b>Original</b>\0") },
                    { custom, new byte[] { 255, 0, 127, 9 } },
                    { dib, ImageBytes(40) },
                    { dibV5, ImageBytes(124) },
                    { files, FileDropBytes() },
                    { history, BitConverter.GetBytes(0) },
                    { cloud, BitConverter.GetBytes(1) },
                };
                SetFixture(window, originals, null);
                Guid marker = WriteForTest(restore, window, true, PasteRoute.Inject, "Temporary transcript", null);
                Check(Clipboard.GetText() == "Temporary transcript" && ClipboardWriter.HasMarker(marker), "native write exposes Unicode and marker");
                Check(Clipboard.GetText(TextDataFormat.Text) == "Temporary transcript", "native write also exposes synthesized ANSI text");
                Check(ClipboardWriter.OpenClipboard(window), "open temporary clipboard");
                try
                {
                    CheckBytes(exclusion, new byte[4]);
                    CheckBytes(history, new byte[4]);
                    CheckBytes(cloud, new byte[4]);
                }
                finally { ClipboardWriter.CloseClipboard(); }
                restore.FinishPaste(PasteProgress.WaitingForKeys, null);
                PumpClipboardTimer();
                Check(ClipboardWriter.HasMarker(marker), "no restore while waiting to inject");
                restore.FinishPaste(PasteProgress.Sent, null);
                Check(ClipboardWriter.HasMarker(marker), "restore waits for the settle window");
                PumpClipboardTimer();
                Check(Clipboard.GetText() == "Original \u2603" && !ClipboardWriter.HasMarker(marker), "restored Unicode and removed temporary marker");
                Check(Clipboard.GetFileDropList().Count == 2, "restored file drop list readable through WinForms");
                Check(ClipboardWriter.OpenClipboard(window), "open restored clipboard");
                try
                {
                    foreach (var entry in originals) CheckBytes(entry.Key, entry.Value);
                    CheckBytes(exclusion, new byte[4]);
                    Check(ClipboardSnapshot.GetClipboardData(bitmap) != IntPtr.Zero, "Windows can synthesize a bitmap from restored DIBs");
                }
                finally { ClipboardWriter.CloseClipboard(); }

                SetFixture(window, null, delegate
                {
                    IntPtr image = CreateBitmap(3, 2, 1, 32, IntPtr.Zero);
                    Check(image != IntPtr.Zero, "create native bitmap fixture");
                    if (SetClipboardData(bitmap, image) != IntPtr.Zero) return;
                    DeleteObject(image);
                    Check(false, "write native bitmap fixture");
                });
                WriteForTest(restore, window, true, PasteRoute.Inject, "Temporary image replacement", null, false);
                Check(ClipboardWriter.OpenClipboard(window), "open nonprivate temporary clipboard");
                try
                {
                    Check(ClipboardSnapshot.GetClipboardData(exclusion) == IntPtr.Zero
                        && ClipboardSnapshot.GetClipboardData(history) == IntPtr.Zero
                        && ClipboardSnapshot.GetClipboardData(cloud) == IntPtr.Zero, "the privacy setting also applies to native writes");
                }
                finally { ClipboardWriter.CloseClipboard(); }
                restore.FinishPaste(PasteProgress.Sent, null);
                PumpClipboardTimer();
                Check(ClipboardWriter.OpenClipboard(window), "open restored bitmap clipboard");
                try
                {
                    IntPtr image = ClipboardSnapshot.GetClipboardData(bitmap);
                    Check(image != IntPtr.Zero, "restored standalone native bitmap");
                    using (System.Drawing.Bitmap copy = System.Drawing.Image.FromHbitmap(image))
                        Check(copy.Width == 3 && copy.Height == 2, "standalone bitmap dimensions roundtrip");
                }
                finally { ClipboardWriter.CloseClipboard(); }

                SetFixture(window, originals, null);
                marker = WriteForTest(restore, window, true, PasteRoute.Inject, "Temporary transcript", null);
                restore.FinishPaste(PasteProgress.Sent, null);
                // Reuse the marker to prove the sequence check independently rejects the new write.
                SetFixture(window, new Dictionary<uint, byte[]> {
                    { unicode, Encoding.Unicode.GetBytes("Newer copy\0") },
                    { ClipboardSnapshot.RegisterClipboardFormat(ClipboardWriter.MarkerFormat), marker.ToByteArray() },
                }, null);
                PumpClipboardTimer();
                Check(Clipboard.GetText() == "Newer copy", "newer clipboard wins despite the same marker");

                SetFixture(window, originals, null);
                WriteForTest(restore, window, true, PasteRoute.Inject, "First paste", null);
                restore.FinishPaste(PasteProgress.Sent, null);
                WriteForTest(restore, window, true, PasteRoute.Inject, "Second paste", null);
                restore.FinishPaste(PasteProgress.Sent, null);
                PumpClipboardTimer();
                Check(Clipboard.GetText() == "Original \u2603", "rapid pastes restore the original instead of the first transcript");

                foreach (PasteRoute? route in new PasteRoute?[] { null, PasteRoute.ClipboardOnlyElevated, PasteRoute.ClipboardOnlyUnknown, PasteRoute.Inject })
                {
                    SetFixture(window, originals, null);
                    WriteForTest(restore, window, true, route, "Copy only", null);
                    restore.FinishPaste(route == PasteRoute.Inject ? PasteProgress.Skipped : PasteProgress.Sent, null);
                    PumpClipboardTimer();
                    Check(Clipboard.GetText() == "Copy only", "copy only retains the transcript (" + route + ")");
                }
                WriteForTest(restore, window, false, PasteRoute.Inject, "Restore disabled", null);
                restore.FinishPaste(PasteProgress.Sent, null);
                PumpClipboardTimer();
                Check(Clipboard.GetText() == "Restore disabled", "disabled restoration retains the transcript");

                SetFixture(window, null, null);
                WriteForTest(restore, window, true, PasteRoute.Inject, "Before empty restore", null);
                restore.FinishPaste(PasteProgress.Sent, null);
                PumpClipboardTimer();
                Check(!Clipboard.ContainsText(), "restored an empty clipboard");

                string logPath = Path.Combine(baseDir, "clipboard.log");
                SetFixture(window, null, delegate
                {
                    SetLargeFixture("Murmur.Tests.LargeOne");
                    SetLargeFixture("Murmur.Tests.LargeTwo");
                });
                WriteForTest(restore, window, true, PasteRoute.Inject, "Over the size cap", new AppLog(logPath));
                restore.FinishPaste(PasteProgress.Sent, null);
                PumpClipboardTimer();
                Check(Clipboard.GetText() == "Over the size cap", "over-cap clipboard is not partially restored");
                Check(File.ReadAllText(logPath).Contains("exceeded 64 MB"), "the size cap was logged");
            }
        }

        private static Guid WriteForTest(ClipboardRestore restore, IntPtr window, bool enabled, PasteRoute? route, string text, AppLog log,
            bool privateClipboard = true)
        {
            Guid marker;
            uint sequence;
            string error;
            Check(restore.TryWrite(text, privateClipboard, enabled, route, window, log, out marker, out sequence, out error), "write test clipboard: " + error);
            Check(marker != Guid.Empty && sequence == ClipboardWriter.GetClipboardSequenceNumber(), "write returns marker and sequence");
            return marker;
        }

        private static void PumpClipboardTimer()
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                Thread.Sleep(10);
            } while (elapsed.ElapsedMilliseconds < ClipboardRestore.SettleMilliseconds + 100);
        }

        private static void SetFixture(IntPtr window, Dictionary<uint, byte[]> formats, Action extra)
        {
            using (ClipboardSnapshot fixture = new ClipboardSnapshot())
            {
                if (formats != null)
                    foreach (var entry in formats) Check(fixture.TryAddBytes(entry.Key, entry.Value), "allocate clipboard fixture");
                Check(ClipboardWriter.OpenClipboard(window), "open clipboard for fixture");
                try
                {
                    Check(ClipboardSnapshot.EmptyClipboard() && fixture.PublishOpen(), "set clipboard fixture");
                    if (extra != null) extra();
                }
                finally { ClipboardWriter.CloseClipboard(); }
            }
        }

        private static void CheckBytes(uint format, byte[] expected)
        {
            IntPtr data = ClipboardSnapshot.GetClipboardData(format);
            Check(data != IntPtr.Zero && ClipboardSnapshot.GlobalSize(data).ToUInt64() >= (ulong)expected.Length, "restored format " + format);
            IntPtr pointer = ClipboardSnapshot.GlobalLock(data);
            Check(pointer != IntPtr.Zero, "lock restored format " + format);
            try
            {
                for (int i = 0; i < expected.Length; i++)
                    Check(Marshal.ReadByte(pointer, i) == expected[i], "restored bytes for format " + format);
            }
            finally { ClipboardSnapshot.GlobalUnlock(data); }
        }

        private static byte[] ImageBytes(int headerSize)
        {
            using (MemoryStream stream = new MemoryStream(new byte[headerSize + 4]))
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(headerSize);
                writer.Write(1); // width
                writer.Write(1); // height
                writer.Write((short)1); // color planes
                writer.Write((short)24);
                if (headerSize == 124)
                {
                    stream.Position = 56;
                    writer.Write(0x73524742); // LCS_sRGB
                }
                stream.Position = headerSize;
                writer.Write(0x00010203);
                return stream.ToArray();
            }
        }

        private static byte[] FileDropBytes()
        {
            using (MemoryStream stream = new MemoryStream())
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(20); // offset to the file list
                writer.Write(0); // POINT.x
                writer.Write(0); // POINT.y
                writer.Write(0); // client area
                writer.Write(1); // wide paths
                writer.Write(Encoding.Unicode.GetBytes("C:\\one.txt\0C:\\two.txt\0\0"));
                return stream.ToArray();
            }
        }

        private static void SetLargeFixture(string name)
        {
            IntPtr handle = GlobalAlloc(0x0002, (UIntPtr)(ClipboardSnapshot.MaxBytes / 2 + 1));
            Check(handle != IntPtr.Zero, "allocate size cap fixture");
            if (SetClipboardData(ClipboardSnapshot.RegisterClipboardFormat(name), handle) != IntPtr.Zero) return;
            GlobalFree(handle);
            Check(false, "publish size cap fixture");
        }

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint depth, IntPtr bits);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr memory);

        [DllImport("user32.dll")]
        private static extern IntPtr SetClipboardData(uint format, IntPtr data);

        private static void TestInspectionIsSafe()
        {
            PasteTargetInfo none = AutoPaste.Inspect(IntPtr.Zero);
            Check(none.ProcessName == null && none.ClassName == null && !none.PasswordField, "no window gives unknown target");
            Check(!none.HasWindow && AutoPaste.Decide(none).Route == PasteRoute.Inject, "no window leaves the paste guard to decide");
            Check(AutoPaste.FocusOf(IntPtr.Zero) == IntPtr.Zero, "no window has no focus");
            Check(!AutoPaste.FocusIsPassword(IntPtr.Zero), "no window is not a password field");
            int own = AutoPaste.CurrentIntegrity();
            Check(own >= 0x1000 && own <= 0x4000, "own integrity level is readable (" + own.ToString("X") + ")");
        }

        // ---- Paste into the original window (TargetRestore) ----

        // A fake desktop: windows with a process instance, focus, hung and
        // minimized flags. Activate obeys the foreground lock / focus switches
        // the test configures, and every call is logged in order.
        private sealed class FakeWindows : IWindowApi
        {
            public sealed class Win { public uint Pid; public long Start; public IntPtr Focus; public bool Hung, Minimized; }
            public readonly Dictionary<IntPtr, Win> Windows = new Dictionary<IntPtr, Win>();
            public readonly Dictionary<uint, long> Starts = new Dictionary<uint, long>();
            public readonly List<string> Log = new List<string>();
            public IntPtr Front;
            public bool LockForeground;   // SetForegroundWindow refused
            public bool FocusFails;       // SetFocus refused
            public int Activations;

            public Win Add(IntPtr window, uint pid, long start, IntPtr focus)
            {
                Win w = new Win { Pid = pid, Start = start, Focus = focus };
                Windows[window] = w;
                Starts[pid] = start;
                return w;
            }
            public IntPtr Foreground() { return Front; }
            public bool Exists(IntPtr window) { return Windows.ContainsKey(window); }
            public uint ProcessOf(IntPtr window) { Win w; return Windows.TryGetValue(window, out w) ? w.Pid : 0; }
            public long ProcessStart(uint pid) { long s; return Starts.TryGetValue(pid, out s) ? s : 0; }
            public IntPtr FocusOf(IntPtr window) { Win w; return Windows.TryGetValue(window, out w) ? w.Focus : IntPtr.Zero; }
            public bool IsHung(IntPtr window) { return Windows[window].Hung; }
            public bool IsMinimized(IntPtr window) { return Windows[window].Minimized; }
            public void Unminimize(IntPtr window) { Windows[window].Minimized = false; Log.Add("unminimize " + window.ToInt64()); }
            public void Activate(IntPtr window, IntPtr focus)
            {
                Activations++;
                Log.Add("activate " + window.ToInt64());
                if (LockForeground) return;
                Front = window;
                if (!FocusFails && focus != IntPtr.Zero) Windows[window].Focus = focus;
            }
            public void Wait(int milliseconds) { }
        }

        private static readonly IntPtr Editor = new IntPtr(0x100), EditorBox = new IntPtr(0x101), Browser = new IntPtr(0x200), BrowserBox = new IntPtr(0x201);

        private static FakeWindows Desktop()
        {
            FakeWindows api = new FakeWindows();
            api.Add(Editor, 10, 1000, EditorBox);
            api.Add(Browser, 20, 2000, BrowserBox);
            api.Front = Editor;
            return api;
        }

        private static PasteDecision Inject(IntPtr window)
        {
            return AutoPaste.Decide(new PasteTargetInfo { HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad", TargetIntegrity = 0x2000, OwnIntegrity = 0x2000 });
        }

        private static void TestTargetRestore()
        {
            FakeWindows api = Desktop();
            TakeTarget origin = TargetRestore.Capture(api, Editor);
            Check(origin.Window == Editor && origin.ProcessId == 10 && origin.ProcessStart == 1000 && origin.Focus == EditorBox, "take start remembers window, process instance and focus");
            Check(TargetRestore.Capture(api, IntPtr.Zero).ProcessId == 0, "no foreground at take start captures nothing");

            // Target unchanged: a normal paste, no window switching.
            IntPtr window;
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, origin, Editor, EditorBox, out window) == TargetChoice.Paste && window == Editor, "unchanged target pastes normally");
            string error;
            bool pasted = AutoPaste.TrySendToTarget(new AutoPasteTarget(window, 7), api.Foreground, delegate { return 7u; }, delegate { return false; },
                delegate(out string e) { e = null; api.Log.Add("paste"); return true; }, out error);
            Check(pasted && api.Activations == 0, "unchanged target paste never activates a window");

            // Same window, DIFFERENT focused control (e.g. Tab/click to another field): treated as a switch.
            IntPtr otherBox = new IntPtr(0x109);
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, origin, Editor, otherBox, out window) == TargetChoice.Restore && window == Editor, "same window different control restores under OriginalWindow");
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, origin, Editor, IntPtr.Zero, out window) == TargetChoice.Restore && window == Editor, "same window unknown current focus restores when origin focus known");
            Check(TargetRestore.Choose(PasteDestination.CopyOnly, origin, Editor, otherBox, out window) == TargetChoice.CopyOnly, "same window different control copies under CopyOnly");
            Check(TargetRestore.Choose(PasteDestination.CurrentWindow, origin, Editor, otherBox, out window) == TargetChoice.Paste && window == Editor, "same window different control pastes into current under CurrentWindow");
            TakeTarget unknownFocusOrigin = new TakeTarget { Window = Editor, ProcessId = 10, ProcessStart = 1000, Focus = IntPtr.Zero };
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, unknownFocusOrigin, Editor, otherBox, out window) == TargetChoice.Paste && window == Editor, "same window with unknown start focus pastes normally");
            // Same-window focus restore through TrySwitchBack restores origin.Focus, or fails cleanly to copy-only.
            api.Windows[Editor].Focus = otherBox;
            bool sameWinPwd;
            Check(TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out sameWinPwd, out error) && api.FocusOf(Editor) == EditorBox, "same-window switch-back restores original control");
            api.Windows[Editor].Focus = otherBox;
            api.FocusFails = true;
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out sameWinPwd, out error), "same-window focus restore failure falls back to copy-only");
            api.FocusFails = false;
            api.Windows[Editor].Focus = EditorBox;

            // Choices for the other settings, and Paste last.
            Check(TargetRestore.Choose(PasteDestination.CurrentWindow, origin, Browser, BrowserBox, out window) == TargetChoice.Paste && window == Browser, "paste where I am now");
            Check(TargetRestore.Choose(PasteDestination.CopyOnly, origin, Browser, BrowserBox, out window) == TargetChoice.CopyOnly, "just copy when switched");
            Check(TargetRestore.Choose(PasteDestination.CopyOnly, origin, Editor, EditorBox, out window) == TargetChoice.Paste && window == Editor, "just copy still pastes when not switched");
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, null, Browser, BrowserBox, out window) == TargetChoice.Paste && window == Browser, "paste last always targets the current window");
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, TargetRestore.Capture(api, IntPtr.Zero), Browser, BrowserBox, out window) == TargetChoice.CopyOnly && window == IntPtr.Zero, "unknown start window copies only");

            // Target changed: restore, paste, then return.
            api = Desktop();
            origin = TargetRestore.Capture(api, Editor);
            api.Front = Browser;
            Check(TargetRestore.Choose(PasteDestination.OriginalWindow, origin, Browser, out window) == TargetChoice.Restore && window == Editor, "switched target restores");
            TakeTarget previous = TargetRestore.Capture(api, Browser);
            bool password;
            Check(TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out password, out error), "switch back succeeds: " + error);
            Check(api.Front == Editor && api.FocusOf(Editor) == EditorBox, "original window and control in front");
            pasted = AutoPaste.TrySendToTarget(new AutoPasteTarget(Editor, 7), api.Foreground, delegate { return 7u; }, delegate { return false; },
                delegate(out string e) { e = null; api.Log.Add("paste"); return true; }, out error);
            Check(pasted, "paste into restored window");
            Check(TargetRestore.TryReturn(api, previous, Editor, out error), "return succeeds: " + error);
            Check(api.Front == Browser && string.Join(",", api.Log.ToArray()) == "activate 256,paste,activate 512", "restore, paste, then return in order");

            // No return once the user has moved on, or to a closed window.
            api = Desktop();
            previous = TargetRestore.Capture(api, Browser);
            api.Front = Browser;
            Check(!TargetRestore.TryReturn(api, previous, Editor, out error) && api.Activations == 0, "no return after the user moved on");
            api.Front = Editor;
            api.Windows.Remove(Browser);
            Check(!TargetRestore.TryReturn(api, previous, Editor, out error) && api.Activations == 0, "no return to a closed window");

            // Closed, hung, restarted (HWND reused) and minimized targets copy only.
            api = Desktop();
            origin = TargetRestore.Capture(api, Editor);
            api.Front = Browser;
            api.Windows.Remove(Editor);
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out password, out error) && api.Activations == 0, "closed target copies only");
            api.Add(Editor, 11, 1500, EditorBox); // same HWND value, new process
            Check(!TargetRestore.Validate(api, origin, false, out error), "HWND reused by another process copies only");
            api.Add(Editor, 10, 3000, EditorBox); // same PID reused, new process instance
            Check(!TargetRestore.Validate(api, origin, false, out error) && error.Contains("restarted"), "restarted process copies only");
            api.Add(Editor, 10, 1000, EditorBox).Hung = true;
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out password, out error) && api.Activations == 0, "hung target copies only");
            api.Windows[Editor].Hung = false;
            api.Windows[Editor].Minimized = true;
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out password, out error) && api.Activations == 0, "minimized target copies only by default");
            Check(TargetRestore.TrySwitchBack(api, origin, true, PasteChord.CtrlV, Inject, out password, out error) && api.Log[0] == "unminimize 256", "minimized target restored when allowed");

            // Elevated, password and terminal guards run again against the restored window.
            api = Desktop();
            origin = TargetRestore.Capture(api, Editor);
            api.Front = Browser;
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV,
                delegate(IntPtr w) { return AutoPaste.Decide(new PasteTargetInfo { HasWindow = true, TargetIntegrity = 0x3000, OwnIntegrity = 0x2000 }); },
                out password, out error) && !password, "elevated restored target copies only");
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV,
                delegate(IntPtr w) { return AutoPaste.Decide(new PasteTargetInfo { HasWindow = true, TargetIntegrity = 0x2000, OwnIntegrity = 0x2000, PasswordField = true }); },
                out password, out error) && password, "password control in restored target refused");
            PasteDecision terminal = AutoPaste.Decide(new PasteTargetInfo { HasWindow = true, ProcessName = "WindowsTerminal.exe", ClassName = "CASCADIA_HOSTING_WINDOW_CLASS", TargetIntegrity = 0x2000, OwnIntegrity = 0x2000 });
            Check(terminal.Route == PasteRoute.Inject && terminal.IsTerminal && terminal.Chord == PasteChord.CtrlShiftV, "terminal target decided");
            Check(TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlShiftV, delegate(IntPtr w) { return terminal; }, out password, out error), "restored terminal keeps its terminal chord");
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, delegate(IntPtr w) { return terminal; }, out password, out error), "chord mismatch after restore copies only");

            // Foreground lock or focus failure copies only, after a bounded retry.
            api = Desktop();
            origin = TargetRestore.Capture(api, Editor);
            api.Front = Browser;
            api.LockForeground = true;
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out password, out error)
                && api.Activations == TargetRestore.ActivateAttempts && api.Front == Browser, "foreground lock copies only");
            api = Desktop();
            origin = TargetRestore.Capture(api, Editor);
            api.Front = Browser;
            api.Windows[Editor].Focus = new IntPtr(0x102); // the app moved focus to another control
            api.FocusFails = true;
            Check(!TargetRestore.TrySwitchBack(api, origin, false, PasteChord.CtrlV, Inject, out password, out error) && error.Contains("focused"), "focus restore failure copies only");
            // The guarded paste also refuses when the restored window lost the foreground.
            Check(!AutoPaste.TrySendToTarget(new AutoPasteTarget(Editor, 7), delegate { return Browser; }, delegate { return 7u; }, delegate { return false; },
                delegate(out string e) { e = null; return true; }, out error), "never pastes into the wrong window");
        }

        private static void TestPasteIntoSettings(string baseDir)
        {
            AppSettings defaults = new AppSettings();
            Check(defaults.PasteInto == PasteDestination.OriginalWindow && defaults.ReturnToPreviousWindow && !defaults.RestoreMinimizedTarget, "paste-into defaults");
            string path = Path.Combine(baseDir, "paste-into.ini");
            AppSettings settings = new AppSettings();
            settings.PasteInto = PasteDestination.CopyOnly;
            settings.ReturnToPreviousWindow = false;
            settings.RestoreMinimizedTarget = true;
            settings.Save(path);
            AppSettings loaded = AppSettings.Load(path);
            Check(loaded.PasteInto == PasteDestination.CopyOnly && !loaded.ReturnToPreviousWindow && loaded.RestoreMinimizedTarget, "paste-into settings roundtrip");
            File.WriteAllText(path, "AutoPaste=True\nPasteInto=CurrentWindow\n", new UTF8Encoding(false));
            loaded = AppSettings.Load(path);
            Check(loaded.PasteInto == PasteDestination.OriginalWindow && loaded.ReturnToPreviousWindow && !loaded.RestoreMinimizedTarget, "older file moves once to paste where I started");
            // Pre-0.2 migration preserves an explicit ReturnToPreviousWindow=False instead of forcing it to true.
            File.WriteAllText(path, "AutoPaste=True\nPasteInto=CurrentWindow\nReturnToPreviousWindow=False\n", new UTF8Encoding(false));
            loaded = AppSettings.Load(path);
            Check(loaded.PasteInto == PasteDestination.OriginalWindow && !loaded.ReturnToPreviousWindow, "migration preserves explicit ReturnToPreviousWindow=False");
            // After a 0.2 save the user's explicit "paste where I am now" is kept.
            AppSettings chosen = new AppSettings();
            chosen.PasteInto = PasteDestination.CurrentWindow;
            chosen.Save(path);
            Check(AppSettings.Load(path).PasteInto == PasteDestination.CurrentWindow, "explicit current-window choice survives after the migration");
            File.WriteAllText(path, "PasteInto=OriginalWindow\n", new UTF8Encoding(false));
            Check(AppSettings.Load(path).PasteInto == PasteDestination.OriginalWindow, "older file keeps original window");
            File.WriteAllText(path, "AutoPaste=True\n", new UTF8Encoding(false));
            Check(AppSettings.Load(path).PasteInto == PasteDestination.OriginalWindow, "missing key uses paste where I started");
            File.WriteAllText(path, "PasteInto=Elsewhere\nReturnToPreviousWindow=maybe\n", new UTF8Encoding(false));
            loaded = AppSettings.Load(path);
            Check(loaded.PasteInto == PasteDestination.OriginalWindow && loaded.ReturnToPreviousWindow, "invalid values use defaults");
            for (int i = 0; i < PasteDestinations.Labels.Length; i++) Check(PasteDestinations.IndexOf(PasteDestinations.At(i)) == i, "choice index roundtrip " + i);
            Check(PasteDestinations.At(0) == PasteDestination.OriginalWindow && PasteDestinations.Labels[0] == "Paste where I started", "first choice is the default");
        }

        private static void TestEnterAllowed()
        {
            IntPtr edit = new IntPtr(101), other = new IntPtr(102);
            string error;
            Check(AutoPaste.EnterAllowed(edit, edit, false, out error) && error == null, "same focused control gets enter");
            Check(!AutoPaste.EnterAllowed(edit, other, false, out error) && error != null, "moved focus gets no enter");
            Check(!AutoPaste.EnterAllowed(IntPtr.Zero, IntPtr.Zero, false, out error), "unknown focus gets no enter");
            Check(!AutoPaste.EnterAllowed(edit, edit, true, out error) && error != null, "password field gets no enter");
        }

        // UI-thread work after BeginAutoPaste delays the timer; the stall must not
        // use up the wait so the next tick still tries.
        private static void TestStalledDelivery()
        {
            bool held = true;
            int sends = 0;
            AutoPaste.Injector send = delegate(out string message) {
                message = held ? AutoPaste.KeysHeldError : null;
                if (!held) sends++;
                return !held;
            };
            string error;
            AutoPasteDelivery delivery = new AutoPasteDelivery();
            Check(delivery.Attempt(0, send, out error) == PasteProgress.WaitingForKeys, "first attempt waits for held keys");
            held = false;
            Check(delivery.Attempt(1500, send, out error) == PasteProgress.Sent && sends == 1, "first tick after a 1.5 s stall still pastes");

            delivery = new AutoPasteDelivery();
            held = true;
            int releases = 0;
            AutoPaste.Injector release = delegate(out string message) { releases++; message = null; return true; };
            Check(delivery.Attempt(0, send, release, out error) == PasteProgress.WaitingForKeys, "held keys wait");
            Check(delivery.Attempt(2000, send, release, out error) == PasteProgress.WaitingForKeys && releases == 0, "a stall counts as one capped step, not the release point");

            // Steady 25 ms ticks still reach the bound.
            delivery = new AutoPasteDelivery();
            PasteProgress last = PasteProgress.WaitingForKeys;
            long t = 0;
            for (; t <= 2000 && last == PasteProgress.WaitingForKeys; t += 25) last = delivery.Attempt(t, send, out error);
            Check(last == PasteProgress.Skipped && t <= AutoPasteDelivery.DeadlineMilliseconds + 50, "held keys still time out after about one second");

            delivery = new AutoPasteDelivery();
            held = false;
            Check(delivery.Attempt(AutoPasteDelivery.DeadlineMilliseconds, send, out error) == PasteProgress.Skipped, "a delivery whose first attempt is already late never pastes");
        }

        private static void TestRulesReader(string baseDir)
        {
            TextRules rules;
            string missing = Path.Combine(baseDir, "no-such-rules.json");
            Check(TextRulesReader.Read(missing, null, out rules) == TextRulesReadStatus.Missing && rules != null, "missing file gives defaults");
            Check(TextRulesReader.Read(Path.Combine(baseDir, "no-dir", "r.json"), null, out rules) == TextRulesReadStatus.Missing, "missing folder gives defaults");

            string path = Path.Combine(baseDir, "text-rules.json");
            TextRules saved = new TextRules();
            saved.Verbatim = true;
            saved.Save(path);
            Check(TextRulesReader.Read(path, null, out rules) == TextRulesReadStatus.Loaded && rules.Verbatim, "valid file loads");

            File.WriteAllText(path, "{ not json", new UTF8Encoding(false));
            Check(TextRulesReader.Read(path, null, out rules) == TextRulesReadStatus.Invalid && rules != null && !rules.Verbatim, "invalid JSON gives defaults");

            // Busy writer (e.g. an editor mid-save) holding the file with FileShare.Read.
            saved.Save(path);
            using (FileStream writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                byte[] partial = Encoding.UTF8.GetBytes("{ \"Verbatim\": fal");
                writer.Write(partial, 0, partial.Length);
                writer.Flush();
                Check(TextRulesReader.Read(path, null, out rules) == TextRulesReadStatus.Busy && rules == null, "half-written file while held is busy (keep previous rules)");
                byte[] rest = Encoding.UTF8.GetBytes("se }");
                writer.Write(rest, 0, rest.Length);
                writer.Flush();
                // Complete JSON while still held: a writer that just keeps its handle open does not block.
                Check(TextRulesReader.Read(path, null, out rules) == TextRulesReadStatus.Loaded && !rules.Verbatim, "complete file loads even while a writer holds it");
            }
            Check(TextRulesReader.Read(path, null, out rules) == TextRulesReadStatus.Loaded && !rules.Verbatim, "released file loads the new rules");

            // An exclusive lock (no sharing) is busy too.
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(TextRulesReader.Read(path, null, out rules) == TextRulesReadStatus.Busy, "exclusive lock is busy");
            Check(Directory.GetFiles(baseDir, "*.tmp").Length == 0, "no snapshot files left behind");
        }

        private static void TestLiveTypingGuardsAndFocusStop()
        {
            IntPtr winA = new IntPtr(0x1001);
            IntPtr winB = new IntPtr(0x1002);
            IntPtr focusA = new IntPtr(0x2001);
            IntPtr focusB = new IntPtr(0x2002);
            string reason;

            // Search / browser omnibox targets (non-terminal, Inject route) ARE allowed.
            PasteDecision browser = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "chrome.exe", ClassName = "Chrome_WidgetWin_1",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000, PasswordField = false
            });
            Check(LiveTypingGuard.CheckStart(winA, focusA, browser, out reason) && reason == null, "browser search/omnibox allowed");

            // Terminals are refused.
            PasteDecision terminal = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "WindowsTerminal.exe", ClassName = "CASCADIA_HOSTING_WINDOW_CLASS",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000, PasswordField = false
            });
            Check(!LiveTypingGuard.CheckStart(winA, focusA, terminal, out reason), "terminal refused for live typing");

            // Password fields are refused.
            PasteDecision password = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000, PasswordField = true
            });
            Check(!LiveTypingGuard.CheckStart(winA, focusA, password, out reason), "password field refused for live typing");

            // Elevated and unknown-integrity targets are refused.
            PasteDecision elevated = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad",
                TargetIntegrity = 0x3000, OwnIntegrity = 0x2000, PasswordField = false
            });
            Check(!LiveTypingGuard.CheckStart(winA, focusA, elevated, out reason), "elevated target refused for live typing");

            PasteDecision unknown = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad",
                TargetIntegrity = -1, OwnIntegrity = 0x2000, PasswordField = false
            });
            Check(!LiveTypingGuard.CheckStart(winA, focusA, unknown, out reason), "unknown-integrity target refused for live typing");
            Check(!LiveTypingGuard.CheckStart(IntPtr.Zero, IntPtr.Zero, browser, out reason), "no window refused");

            // Focus-change stop checks during active live typing.
            bool focusLost;
            Check(LiveTypingGuard.CheckContinue(winA, focusA, winA, focusA, false, false, out focusLost, out reason) && !focusLost, "same window + focus continues");
            Check(!LiveTypingGuard.CheckContinue(winA, focusA, winB, focusA, false, false, out focusLost, out reason) && focusLost, "foreground window change stops live typing");
            Check(!LiveTypingGuard.CheckContinue(winA, focusA, winA, focusB, false, false, out focusLost, out reason) && focusLost, "focused control change stops live typing");
            Check(!LiveTypingGuard.CheckContinue(winA, focusA, winA, focusA, true, false, out focusLost, out reason) && focusLost, "password field mid-take stops live typing");
            Check(!LiveTypingGuard.CheckContinue(winA, focusA, winA, focusA, false, true, out focusLost, out reason) && !focusLost, "held modifier defers without permanent focus loss");

            // CheckContinueResult distinguishes FocusLost, PasswordField, UiaTimeout, ModifierHeld and Sent.
            Check(LiveTypingGuard.CheckContinueResult(winA, focusA, winA, focusA, PasswordCheckResult.NotPassword, false, out reason) == LiveSendResult.Sent, "continue ok returns Sent");
            Check(LiveTypingGuard.CheckContinueResult(winA, focusA, winA, focusB, PasswordCheckResult.NotPassword, false, out reason) == LiveSendResult.FocusLost, "focus change returns FocusLost");
            Check(LiveTypingGuard.CheckContinueResult(winA, focusA, winA, focusA, PasswordCheckResult.IsPassword, false, out reason) == LiveSendResult.PasswordField, "password returns PasswordField");
            Check(LiveTypingGuard.CheckContinueResult(winA, focusA, winA, focusA, PasswordCheckResult.Unknown, false, out reason) == LiveSendResult.UiaTimeout, "uia timeout returns UiaTimeout");
            Check(LiveTypingGuard.CheckContinueResult(winA, focusA, winA, focusA, PasswordCheckResult.NotPassword, true, out reason) == LiveSendResult.ModifierHeld, "modifier returns ModifierHeld");

            // UIA timeout at take start skips live typing, while AutoPaste.Decide still allows normal paste with existing guards.
            PasteTargetInfo uiaUnknownInfo = new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "chrome.exe", ClassName = "Chrome_WidgetWin_1",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000, PasswordField = false, PasswordCheckUnknown = true
            };
            PasteDecision uiaUnknownDecision = AutoPaste.Decide(uiaUnknownInfo);
            Check(uiaUnknownDecision.Route == PasteRoute.Inject, "normal paste still allowed when UIA times out");
            Check(!LiveTypingGuard.CheckStart(winA, focusA, uiaUnknownInfo, uiaUnknownDecision, out reason), "live typing skipped when UIA times out at start");
        }

        private static void TestLiveTypingReconciliation()
        {
            // Nothing typed -> normal delivery path.
            ReconcilePlan none = LiveTypingReconciler.Plan("", "hello world", false, true, false);
            Check(none.Action == ReconcileAction.DeliverNormally, "empty typed delivers normally");

            // Exact match -> no backspaces, no clipboard write.
            ReconcilePlan exact = LiveTypingReconciler.Plan("best hiking trails", "best hiking trails", false, true, false);
            Check(exact.Action == ReconcileAction.ExactMatch && exact.Backspaces == 0 && exact.TypeText == "", "exact match");

            // Pure short append -> TailPatch with 0 backspaces.
            ReconcilePlan append = LiveTypingReconciler.Plan("best hiking trails", "best hiking trails near lake tahoe", false, true, false);
            Check(append.Action == ReconcileAction.TailPatch && append.Backspaces == 0 && append.TypeText == " near lake tahoe", "short pure append");

            // Tail diff within <= 24 chars -> backspaces + replacement.
            ReconcilePlan tail = LiveTypingReconciler.Plan("best hiking trails near tahoe", "best hiking trails near Lake Tahoe.", false, true, false);
            Check(tail.Action == ReconcileAction.TailPatch && tail.Backspaces == 5 && tail.TypeText == "Lake Tahoe.", "tail fix <= 24 chars");

            // Boundary: exactly 24 chars diff -> still TailPatch.
            string prefix = "prefix ";
            string old24 = new string('a', 24);
            string new24 = new string('b', 24);
            ReconcilePlan boundary24 = LiveTypingReconciler.Plan(prefix + old24, prefix + new24, false, true, false);
            Check(boundary24.Action == ReconcileAction.TailPatch && boundary24.Backspaces == 24 && boundary24.TypeText == new24, "exactly 24 char tail patches");

            // Boundary: 25 chars diff -> diverged clipboard-only fallback.
            string old25 = new string('a', 25);
            ReconcilePlan boundary25 = LiveTypingReconciler.Plan(prefix + old25, prefix + "changed", false, true, false);
            Check(boundary25.Action == ReconcileAction.DivergedClipboardOnly && boundary25.ClipboardText == prefix + "changed" && boundary25.OverlayMessage.Length > 0, "25 char tail falls back to clipboard");

            // Pure append with newline (voice command "new line") -> PasteRemainder (never types Enter).
            ReconcilePlan multiLine = LiveTypingReconciler.Plan("first line", "first line\r\nsecond line", false, true, false);
            Check(multiLine.Action == ReconcileAction.PasteRemainder && multiLine.PasteText == "\r\nsecond line", "multiline append uses paste path");

            // Focus lost when final extends typed -> hand remainder to normal Deliver path (TargetRestore decides).
            ReconcilePlan lostExt = LiveTypingReconciler.Plan("best hiking", "best hiking trails near tahoe", true, false, false);
            Check(lostExt.Action == ReconcileAction.FocusLostDeliverRemainder && lostExt.PasteText == " trails near tahoe", "focus lost hands remainder to Deliver");

            // Focus lost when final diverged -> clipboard-only with full final text.
            ReconcilePlan lostDiv = LiveTypingReconciler.Plan("hello world", "goodbye world", true, false, false);
            Check(lostDiv.Action == ReconcileAction.DivergedClipboardOnly && lostDiv.ClipboardText == "goodbye world", "focus lost with divergence copies full final");

            // Target became password field -> RefusePassword.
            ReconcilePlan pwd = LiveTypingReconciler.Plan("hello", "hello world", false, false, true);
            Check(pwd.Action == ReconcileAction.RefusePassword, "password field refused on reconciliation");

            // Surrogate pairs and combining marks: never split a surrogate pair in CommonPrefixLength,
            // and never backspace over surrogates, combining marks or ZWJ clusters.
            string grin = "\uD83D\uDE00";
            string beam = "\uD83D\uDE01";
            Check(LiveTypingReconciler.CommonPrefixLength("hi " + grin, "hi " + beam) == 3, "CommonPrefixLength never splits a surrogate pair");
            ReconcilePlan emojiDiff = LiveTypingReconciler.Plan("hi " + grin, "hi " + beam, false, true, false);
            Check(emojiDiff.Action == ReconcileAction.DivergedClipboardOnly && emojiDiff.ClipboardText == "hi " + beam, "emoji suffix never backspaced");
            ReconcilePlan combiningDiff = LiveTypingReconciler.Plan("cafe\u0301", "cafe", false, true, false);
            Check(combiningDiff.Action == ReconcileAction.DivergedClipboardOnly && combiningDiff.ClipboardText == "cafe", "combining mark suffix never backspaced");
            ReconcilePlan zwjDiff = LiveTypingReconciler.Plan("a\u200Db", "a", false, true, false);
            Check(zwjDiff.Action == ReconcileAction.DivergedClipboardOnly && zwjDiff.ClipboardText == "a", "ZWJ suffix never backspaced");
            ReconcilePlan safeAfterEmoji = LiveTypingReconciler.Plan("hi " + grin + " ab", "hi " + grin + " cd", false, true, false);
            Check(safeAfterEmoji.Action == ReconcileAction.TailPatch && safeAfterEmoji.Backspaces == 2 && safeAfterEmoji.TypeText == "cd", "emoji in unchanged prefix still allows safe ASCII tail patch");

            // TailPatch remainder length cap when backspaces > 0 (<= MaxDirectAppendChars).
            string rem64 = new string('x', LiveTypingReconciler.MaxDirectAppendChars);
            string rem65 = new string('x', LiveTypingReconciler.MaxDirectAppendChars + 1);
            ReconcilePlan capOk = LiveTypingReconciler.Plan("hello abc", "hello " + rem64, false, true, false);
            Check(capOk.Action == ReconcileAction.TailPatch && capOk.Backspaces == 3 && capOk.TypeText == rem64, "backspaces>0 with 64-char remainder allowed");
            ReconcilePlan capOver = LiveTypingReconciler.Plan("hello abc", "hello " + rem65, false, true, false);
            Check(capOver.Action == ReconcileAction.DivergedClipboardOnly && capOver.ClipboardText == "hello " + rem65, "backspaces>0 with >64-char remainder falls back safely");

            // Empty finalText after live typing (e.g. "scratch that" or filler cleanup).
            ReconcilePlan emptyShort = LiveTypingReconciler.Plan("hello world", "", false, true, false);
            Check(emptyShort.Action == ReconcileAction.TailPatch && emptyShort.Backspaces == 11 && emptyShort.TypeText == "" && emptyShort.ClipboardText == "", "short safe empty final erases with backspaces");
            ReconcilePlan emptyLong = LiveTypingReconciler.Plan(new string('a', 25), "", false, true, false);
            Check(emptyLong.Action == ReconcileAction.EmptyLeftInPlace && emptyLong.ClipboardText == "" && emptyLong.OverlayMessage == LiveTypingReconciler.EmptyLeftInPlaceMessage, "long empty final leaves text in place without copying empty");
            ReconcilePlan emptyEmoji = LiveTypingReconciler.Plan("hi " + grin, "", false, true, false);
            Check(emptyEmoji.Action == ReconcileAction.EmptyLeftInPlace && emptyEmoji.ClipboardText == "", "empty final with surrogate never backspaces or copies empty");
            ReconcilePlan emptyFocusLost = LiveTypingReconciler.Plan("hello", "", true, false, false);
            Check(emptyFocusLost.Action == ReconcileAction.EmptyLeftInPlace && emptyFocusLost.ClipboardText == "", "empty final after focus loss never produces empty ClipboardText");

            // Input-diverged (partial SendInput failure mid-take) always falls back safely, never TailPatch/PasteRemainder.
            ReconcilePlan diverged = LiveTypingReconciler.Plan("hello", "hello world", false, true, false, true);
            Check(diverged.Action == ReconcileAction.DivergedClipboardOnly && diverged.ClipboardText == "hello world", "inputDiverged forces clipboard fallback");
            // Punctuation or case that changed early on: keep what was typed, only finish the tail.
            string early = "It makes the most sense for us because it keeps the cost down and we can change";
            string earlyFinal = "It makes the most sense for us, because it keeps the cost down and we can change our minds.";
            ReconcilePlan comma = LiveTypingReconciler.Plan(early, earlyFinal, false, true, false);
            Check(comma.Action == ReconcileAction.TailPatch && comma.Backspaces == 0 && comma.TypeText == " our minds.", "an early comma only appends the rest");
            ReconcilePlan commaTail = LiveTypingReconciler.Plan(early + " hour", earlyFinal, false, true, false);
            Check(commaTail.Action == ReconcileAction.TailPatch && commaTail.Backspaces == 5 && commaTail.TypeText == " our minds.", "an early comma plus a wrong last word fixes only the tail");
            ReconcilePlan commaOnly = LiveTypingReconciler.Plan(early.ToLowerInvariant() + ".", earlyFinal.Replace(" our minds.", "."), false, true, false);
            Check(commaOnly.Action == ReconcileAction.ExactMatch && commaOnly.Backspaces == 0, "case and punctuation differences alone change nothing");
            ReconcilePlan stop = LiveTypingReconciler.Plan(early, earlyFinal.Replace(" our minds.", "."), false, true, false);
            Check(stop.Action == ReconcileAction.TailPatch && stop.Backspaces == 0 && stop.TypeText == ".", "a missing final full stop is still added");
            ReconcilePlan commaLong = LiveTypingReconciler.Plan(early, earlyFinal + new string('x', 80), false, true, false);
            Check(commaLong.Action == ReconcileAction.PasteRemainder && commaLong.PasteText.StartsWith(" our minds."), "a long rest is pasted");
            ReconcilePlan wrongWord = LiveTypingReconciler.Plan(early.Replace("most", "least"), earlyFinal, false, true, false);
            Check(wrongWord.Action == ReconcileAction.DivergedClipboardOnly, "a different early word still never deletes or duplicates text");
            ReconcilePlan lineBreak = LiveTypingReconciler.Plan(early, earlyFinal.Replace("us, because", "us,\nbecause"), false, true, false);
            Check(lineBreak.Action == ReconcileAction.DivergedClipboardOnly, "a line break inside the typed part is not ignored");

            ReconcilePlan divergedFirstWord = LiveTypingReconciler.Plan("", "hello", false, true, false, true);
            Check(divergedFirstWord.Action == ReconcileAction.DivergedClipboardOnly && divergedFirstWord.ClipboardText == "hello", "inputDiverged on first word still falls back safely");
            ReconcilePlan divergedEmpty = LiveTypingReconciler.Plan("hello", "", false, true, false, true);
            Check(divergedEmpty.Action == ReconcileAction.EmptyLeftInPlace && divergedEmpty.ClipboardText == "", "inputDiverged with empty final never copies empty");
        }

        private static void TestLiveTypingPacing()
        {
            Check(LiveTypingPace.WordDelayMs(2, 650) == 45, "small updates get a visible pause between words");
            Check(LiveTypingPace.WordDelayMs(8, 650) * 7 <= 325, "larger updates drain within half a decode interval");
            Check(LiveTypingPace.RunLength("abcdefghijk", 0) == 8, "long words send short input runs");
            string withPair = "abcdefg\U0001F600h";
            Check(LiveTypingPace.RunLength(withPair, 0) == 7 && LiveTypingPace.RunLength(withPair, 7) == 3,
                "a UTF-16 surrogate pair stays in one input run");
        }

        private static void TestLiveTypingCommandGuardAndUnicode()
        {
            TextRules rules = new TextRules();
            rules.Snippets.Add(new SnippetRule { Trigger = "my sign off", Text = "Best,\r\nAlex", Anywhere = true, Enabled = true });
            LiveTypingCommandGuard guard = new LiveTypingCommandGuard(rules);

            Check(!guard.ContainsCommandOrCorrection("best hiking trails near lake tahoe"), "ordinary speech not paused");
            Check(guard.ContainsCommandOrCorrection("best hiking trails scratch that"), "scratch that pauses live typing");
            Check(guard.ContainsCommandOrCorrection("first sentence new line"), "new line pauses live typing");
            Check(guard.ContainsCommandOrCorrection("hello, sorry, hi"), "self-correction cue pauses live typing");
            Check(guard.ContainsCommandOrCorrection("thanks my sign off"), "anywhere snippet pauses live typing");
            Check(guard.EndsWithCommandPrefix("please scratch"), "multi-word command prefix held back");
            Check(guard.EndsWithCommandPrefix("insert a new"), "new-line prefix held back");
            Check(guard.EndsWithCommandPrefix("thanks my"), "3-word snippet 1-word prefix held back");
            Check(guard.EndsWithCommandPrefix("thanks my sign") && guard.TrailingCommandPrefixWordCount("thanks my sign") == 2, "3-word snippet 2-word prefix held back");
            Check(guard.TrailingCommandPrefixWordCount(new[] { "thanks", "my", "sign" }) == 2, "raw-word multi-token prefix count is 2");
            Check(guard.TrailingCommandPrefixWordCount("thanks my sign off") == 0 && guard.ContainsCommandOrCorrection("thanks my sign off"), "completed 3-word trigger is a full match, not a proper prefix");
            Check(!guard.EndsWithCommandPrefix("thanks my sign board"), "non-matching continuation releases held prefix");
            Check(!guard.EndsWithCommandPrefix("hello world"), "normal ending not held back");

            // Verbatim disables command/correction pauses.
            rules.Verbatim = true;
            LiveTypingCommandGuard verbatimGuard = new LiveTypingCommandGuard(rules);
            Check(!verbatimGuard.ContainsCommandOrCorrection("scratch that new line"), "verbatim disables command pause");

            // Unicode injection: strips Enter/Tab/control chars and unpaired surrogates, keeps valid pairs atomic, tags MRMR.
            Check(UnicodeTextInjector.SanitizeForTyping("hi\r\nthere\t!\x01") == "hithere!", "Enter/Tab/control stripped");
            Check(UnicodeTextInjector.SanitizeForTyping("ok \uD83D\uDE00!") == "ok \uD83D\uDE00!", "valid surrogate pair preserved");
            Check(UnicodeTextInjector.SanitizeForTyping("a\uD83Db\uDE00c") == "abc", "unpaired high and low surrogates stripped");
            UnicodeKeyEvent[] emojiEvents = UnicodeTextInjector.BuildEvents(0, "a\uD83D\uDE00b");
            Check(emojiEvents.Length == 8, "a (2) + surrogate pair (4) + b (2) = 8 events");
            Check(emojiEvents[2].Unicode && emojiEvents[2].ScanCode == 0xD83D && !emojiEvents[2].KeyUp, "high surrogate down");
            Check(emojiEvents[3].Unicode && emojiEvents[3].ScanCode == 0xD83D && emojiEvents[3].KeyUp, "high surrogate up");
            Check(emojiEvents[4].Unicode && emojiEvents[4].ScanCode == 0xDE00 && !emojiEvents[4].KeyUp, "low surrogate down");
            Check(emojiEvents[5].Unicode && emojiEvents[5].ScanCode == 0xDE00 && emojiEvents[5].KeyUp, "low surrogate up");
            Check(UnicodeTextInjector.BuildEvents(0, "\uD83D").Length == 0, "lone surrogate emits zero events");
            UnicodeKeyEvent[] events = UnicodeTextInjector.BuildEvents(2, "ab\r\n\t");
            Check(events.Length == 8, "2 backspaces (4) + 2 unicode chars (4) = 8 events");
            Check(!events[0].Unicode && events[0].VirtualKey == 0x08 && !events[0].KeyUp && events[0].ExtraInfo == AutoPaste.InjectedTag, "backspace down tagged MRMR");
            Check(!events[1].Unicode && events[1].VirtualKey == 0x08 && events[1].KeyUp && events[1].ExtraInfo == AutoPaste.InjectedTag, "backspace up tagged MRMR");
            Check(events[4].Unicode && events[4].ScanCode == 'a' && !events[4].KeyUp && events[4].ExtraInfo == AutoPaste.InjectedTag, "unicode down tagged MRMR");
            Check(events[5].Unicode && events[5].ScanCode == 'a' && events[5].KeyUp && events[5].ExtraInfo == AutoPaste.InjectedTag, "unicode up tagged MRMR");
        }

        private static void TestTailPatchDelivery()
        {
            bool held = true;
            int calls = 0;
            TailPatchSender send = delegate(out string msg)
            {
                calls++;
                msg = held ? "Modifier key held." : null;
                return held ? LiveSendResult.ModifierHeld : LiveSendResult.Sent;
            };
            LiveSendResult res;
            string error;

            // Retries while modifier is held, then succeeds once released.
            TailPatchDelivery d = new TailPatchDelivery();
            Check(d.Attempt(0, send, out res, out error) == TailPatchProgress.WaitingForKeys && res == LiveSendResult.ModifierHeld, "tail patch waits for held modifier");
            Check(d.Attempt(25, send, out res, out error) == TailPatchProgress.WaitingForKeys, "tail patch still waits at 25 ms");
            held = false;
            Check(d.Attempt(50, send, out res, out error) == TailPatchProgress.Sent && res == LiveSendResult.Sent && calls == 3, "tail patch sends once modifier released");
            Check(d.Attempt(75, send, out res, out error) == TailPatchProgress.Failed && calls == 3, "tail patch never sends twice");

            // Stall-tolerant wait: a 1500 ms UI stall counts as one capped 100 ms step.
            d = new TailPatchDelivery();
            held = true;
            Check(d.Attempt(0, send, out res, out error) == TailPatchProgress.WaitingForKeys, "initial wait");
            held = false;
            Check(d.Attempt(1500, send, out res, out error) == TailPatchProgress.Sent, "tail patch survives UI stall");

            // Steady 25 ms ticks bound the wait to ~1 s.
            d = new TailPatchDelivery();
            held = true;
            TailPatchProgress last = TailPatchProgress.WaitingForKeys;
            long t = 0;
            for (; t <= 2000 && last == TailPatchProgress.WaitingForKeys; t += 25)
                last = d.Attempt(t, send, out res, out error);
            Check(last == TailPatchProgress.Failed && t <= TailPatchDelivery.DeadlineMilliseconds + 50, "tail patch times out after ~1 s");

            // Non-modifier failures stop immediately without retrying.
            foreach (LiveSendResult fatal in new[] { LiveSendResult.FocusLost, LiveSendResult.PasswordField, LiveSendResult.UiaTimeout, LiveSendResult.InputFailed })
            {
                d = new TailPatchDelivery();
                LiveSendResult current = fatal;
                int count = 0;
                TailPatchSender fail = delegate(out string msg) { count++; msg = "fail"; return current; };
                Check(d.Attempt(0, fail, out res, out error) == TailPatchProgress.Failed && res == fatal && count == 1, "fatal tail patch error stops at once: " + fatal);
            }
        }

        private static void TestUiaPasswordCheck()
        {
            long fakeNow = 1000;
            int probes = 0;
            PasswordCheckResult next = PasswordCheckResult.NotPassword;
            UiaPasswordCheck.ResetCacheForTests();
            UiaPasswordCheck.ClockOverride = delegate { return fakeNow; };
            UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f) { probes++; return next; };
            try
            {
                IntPtr w1 = new IntPtr(0x3001), w2 = new IntPtr(0x3002), f1 = new IntPtr(0x4001), f2 = new IntPtr(0x4002);

                // Fresh check populates cache; repeated burst check within 250 ms hits cache.
                Check(UiaPasswordCheck.CheckForeground(w1, f1, false) == PasswordCheckResult.NotPassword && probes == 1, "first check runs probe");
                fakeNow += 100;
                Check(UiaPasswordCheck.CheckForeground(w1, f1, true) == PasswordCheckResult.NotPassword && probes == 1, "burst check within 250 ms uses cache");

                // Focus or window change invalidates cache immediately.
                Check(UiaPasswordCheck.CheckForeground(w1, f2, true) == PasswordCheckResult.NotPassword && probes == 2, "focus change misses cache");
                Check(UiaPasswordCheck.CheckForeground(w2, f2, true) == PasswordCheckResult.NotPassword && probes == 3, "window change misses cache");

                // Cache expires at 250 ms.
                fakeNow += UiaPasswordCheck.LiveBurstCacheMilliseconds;
                Check(UiaPasswordCheck.CheckForeground(w2, f2, true) == PasswordCheckResult.NotPassword && probes == 4, "cache expires after 250 ms");

                // Fresh check (allowCache=false) always runs probe.
                Check(UiaPasswordCheck.CheckForeground(w2, f2, false) == PasswordCheckResult.NotPassword && probes == 5, "allowCache=false bypasses cache");

                // Password field is detected and never cached as NotPassword.
                next = PasswordCheckResult.IsPassword;
                Check(UiaPasswordCheck.CheckForeground(w2, f2, false) == PasswordCheckResult.IsPassword && probes == 6, "password detected via UIA");
                Check(UiaPasswordCheck.CheckForeground(w2, f2, true) == PasswordCheckResult.IsPassword && probes == 7, "password is not cached as safe");

                // Hung provider times out cleanly within ~150 ms and returns Unknown without freezing caller.
                ManualResetEvent releaseHung = new ManualResetEvent(false);
                UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f)
                {
                    releaseHung.WaitOne(2000);
                    return PasswordCheckResult.NotPassword;
                };
                Stopwatch sw = Stopwatch.StartNew();
                PasswordCheckResult hungResult = UiaPasswordCheck.CheckForeground(w1, f1, false, 80);
                sw.Stop();
                releaseHung.Set();
                Check(hungResult == PasswordCheckResult.Unknown, "hung UIA provider returns Unknown");
                Check(sw.ElapsedMilliseconds >= 50 && sw.ElapsedMilliseconds < 1000, "hung UIA call bounded by timeout (" + sw.ElapsedMilliseconds + " ms)");
                // Let the worker finish releasing before resetting override.
                Thread.Sleep(30);
                releaseHung.Dispose();
            }
            finally
            {
                UiaPasswordCheck.ProbeOverride = null;
                UiaPasswordCheck.ClockOverride = null;
                UiaPasswordCheck.ResetCacheForTests();
            }
        }
    }
}
