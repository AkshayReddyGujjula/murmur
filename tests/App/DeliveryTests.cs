using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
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
                TestClipboardRestoreRules();
                TestSettings(baseDir);
                TestInspectionIsSafe();
                Console.WriteLine("PASS: private clipboard formats, delivery settings, safe inspection.");
                TestEnterAllowed();
                TestStalledDelivery();
                TestRulesReader(baseDir);
                Console.WriteLine("PASS: enter focus re-check, stall-tolerant paste wait, rules reload keeps last good rules.");
                TestTargetRestore();
                TestFrontWindow();
                TestPasteIntoSettings(baseDir);
                Console.WriteLine("PASS: paste into the original window: restore, guards, return, copy-only fallbacks, settings.");
                TestLiveTypingGuardsAndFocusStop();
                TestLiveTypingReconciliation();
                TestLiveTypingCommandGuardAndUnicode();
                TestLiveTypingFindsCommandsLikeFinalPass();
                TestLiveTypingPacing();
                TestTailPatchDelivery();
                TestUiaPasswordCheck();
                TestLiveTargetClassification();
                TestLiveSpeculativePatcher();
                TestLiveTypingTailVerifiedUia();
                TestUiaTailCacheAndIme();
                TestUiaSeparateWorkersAndTailResolution();
                TestWindowTitleAndExtendedTail();
                TestLiveTypingReviewFindings();
                TestLiveSendTargetRecheck();
                TestNotepadTyping();
                TestLiveCaretSpacing();
                TestSpeculativeOverhangAndRebase();
                TestReconciliationWordAlignment();
                TestReconciliationSuffixAnchor();
                TestHolesInTheTypedText();
                TestSealedEndIsFound();
                TestEvaluateEditable();
                TestUiaElementTraits();
                TestUiaEditorContinuity();
                Console.WriteLine("PASS: live typing guards, focus-change stop, reconciliation, command guard, narrowing, tiers, patcher, tail-patch retry, UIA password/tail and IME checks.");
                TestChunkedCatchUp();
                TestLivePauseResumeGate();
                TestFocusLostWordAlignment();
                Console.WriteLine("PASS: chunked live typing catch-up, pause and resume, and focus-lost word alignment.");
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

            IList<int> retryDelays = ClipboardWriter.RetryDelays;
            Check(retryDelays.Count == 10, "clipboard writes keep all ten retries");
            Check(retryDelays[0] > 0 && retryDelays[0] <= 5
                && retryDelays[1] <= 10 && retryDelays[2] <= 15,
                "clipboard retries ramp fast for brief clipboard locks");
            int totalRetryDelay = 0;
            for (int i = 0; i < retryDelays.Count; i++)
            {
                Check(retryDelays[i] > 0 && retryDelays[i] <= 60, "clipboard retry delay stays bounded");
                totalRetryDelay += retryDelays[i];
            }
            Check(totalRetryDelay == 385, "clipboard retry schedule keeps its full resilience window");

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

        private static void TestClipboardRestoreRules()
        {
            Check(ClipboardRestore.SettleMilliseconds == 1800, "slow targets get 1800 ms to read the clipboard");
            Check(ClipboardSnapshot.IsUncapturable(true, 0), "contents that could not be copied are reported");
            Check(!ClipboardSnapshot.IsUncapturable(false, 0), "an empty clipboard is not a failure");
            Check(!ClipboardSnapshot.IsUncapturable(true, 1), "a partly copied clipboard can still be restored");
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

                string olePath = Path.Combine(baseDir, "clipboard-ole.log");
                SetFixture(window, new Dictionary<uint, byte[]> {
                    { ClipboardSnapshot.RegisterClipboardFormat("Object Descriptor"), new byte[] { 1, 2, 3, 4 } },
                }, null);
                WriteForTest(restore, window, true, PasteRoute.Inject, "After an OLE clipboard", new AppLog(olePath));
                restore.FinishPaste(PasteProgress.Sent, null);
                PumpClipboardTimer();
                Check(Clipboard.GetText() == "After an OLE clipboard", "an uncapturable clipboard is not restored as empty");
                Check(File.ReadAllText(olePath).Contains("can't be kept"), "losing an uncapturable clipboard is logged");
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

        // Paste last from the tray menu goes to the window the user was in before the menu.
        private static void TestFrontWindow()
        {
            FakeWindows api = Desktop();
            IntPtr taskbar = new IntPtr(0x300), desktop = new IntPtr(0x301), own = new IntPtr(0x302);
            api.Add(taskbar, 30, 3000, IntPtr.Zero);
            api.Add(desktop, 30, 3000, IntPtr.Zero);
            api.Add(own, 99, 9000, IntPtr.Zero);
            IntPtr hidden = IntPtr.Zero;
            Func<IntPtr, string> classOf = delegate(IntPtr w) { return w == hidden ? null : w == taskbar ? "Shell_TrayWnd" : w == desktop ? "Progman" : "AppWindow"; };
            int shellOpened = 0;
            FrontWindow front = new FrontWindow(api, classOf, 99, delegate { shellOpened++; });
            string why;
            Check(!front.TryBringBack(false, out why) && why != null && api.Activations == 0, "with no window known nothing is brought back");
            front.Note(Browser);
            front.Note(Editor);
            front.Note(taskbar);
            front.Note(own);
            front.Note(IntPtr.Zero);
            Check(front.Last.Window == Editor && front.Last.ProcessId == 10 && front.Last.ProcessStart == 1000, "the taskbar and Murmur's own menu do not replace the window");
            Check(shellOpened == 1, "the way to the taskbar is reported once");
            api.Front = taskbar;
            Check(front.TryBringBack(false, out why) && api.Front == Editor && api.FocusOf(Editor) == EditorBox, "the window comes back with its own focus");

            api.Front = taskbar;
            api.Windows[Editor].Focus = IntPtr.Zero;
            Check(!front.TryBringBack(false, out why) && why == "nothing in the window has the focus.", "a window where nothing gets the focus gets no paste");
            api.Windows[Editor].Focus = EditorBox;
            api.Front = taskbar;
            hidden = Editor;
            Check(!front.TryBringBack(false, out why) && api.Front == taskbar, "a window that went into the background for good gets no paste");
            hidden = Browser;
            front.Note(Browser);
            Check(front.Last.Window == Editor, "a window that is hidden again does not count");
            hidden = IntPtr.Zero;
            api.LockForeground = true;
            Check(!front.TryBringBack(false, out why) && api.Front == taskbar, "a window that does not come back gets no paste");
            api.LockForeground = false;
            api.Windows[Editor].Minimized = true;
            Check(!front.TryBringBack(false, out why) && front.TryBringBack(true, out why), "a minimized window follows the setting");
            api.Starts[10] = 5555;
            Check(!front.TryBringBack(false, out why), "a restarted app is another window");
            api.Windows.Remove(Editor);
            Check(!front.TryBringBack(false, out why), "a closed window gets no paste");

            front.Note(Browser);
            front.Note(desktop);
            Check(front.Last == null && !front.TryBringBack(false, out why), "on the desktop there is no window to paste into");
            foreach (string shell in new[] { "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland", "Windows.UI.Core.CoreWindow" })
                Check(FrontWindow.KindOf(shell) == FrontWindow.Kind.Shell, shell + " is passed through on the way to the icon");
            Check(FrontWindow.KindOf("CabinetWClass") == FrontWindow.Kind.App && FrontWindow.KindOf("") == FrontWindow.Kind.App, "Explorer folders and unknown windows count as apps");
            using (FrontWindow real = new FrontWindow(null)) Check(real.Start(), "Windows accepts the hook");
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

            // Boundary: 25 chars diff -> what was typed stays.
            string old25 = new string('a', 25);
            ReconcilePlan boundary25 = LiveTypingReconciler.Plan(prefix + old25, prefix + "changed", false, true, false);
            CheckAdds(boundary25, " changed", "25 chars are not deleted");

            // Pure append with newline (voice command "new line") -> PasteRemainder (never types Enter).
            ReconcilePlan multiLine = LiveTypingReconciler.Plan("first line", "first line\r\nsecond line", false, true, false);
            Check(multiLine.Action == ReconcileAction.PasteRemainder && multiLine.PasteText == "\r\nsecond line", "multiline append uses paste path");

            // Focus lost when final extends typed -> hand remainder to normal Deliver path (TargetRestore decides).
            ReconcilePlan lostExt = LiveTypingReconciler.Plan("best hiking", "best hiking trails near tahoe", true, false, false);
            Check(lostExt.Action == ReconcileAction.FocusLostDeliverRemainder && lostExt.PasteText == " trails near tahoe", "focus lost hands remainder to Deliver");

            // Focus lost and an earlier word differs: nothing is missing.
            ReconcilePlan lostDiv = LiveTypingReconciler.Plan("hello world", "goodbye world", true, false, false);
            CheckAdds(lostDiv, "", "focus lost with another early word needs nothing more");

            // Target became password field -> RefusePassword.
            ReconcilePlan pwd = LiveTypingReconciler.Plan("hello", "hello world", false, false, true);
            Check(pwd.Action == ReconcileAction.RefusePassword, "password field refused on reconciliation");

            // Surrogate pairs and combining marks: never split a surrogate pair in CommonPrefixLength,
            // and never backspace over surrogates, combining marks or ZWJ clusters.
            string grin = "\uD83D\uDE00";
            string beam = "\uD83D\uDE01";
            Check(LiveTypingReconciler.CommonPrefixLength("hi " + grin, "hi " + beam) == 3, "CommonPrefixLength never splits a surrogate pair");
            ReconcilePlan emojiDiff = LiveTypingReconciler.Plan("hi " + grin, "hi " + beam, false, true, false);
            CheckAdds(emojiDiff, " " + beam, "emoji suffix never backspaced");
            ReconcilePlan combiningDiff = LiveTypingReconciler.Plan("cafe\u0301", "cafe", false, true, false);
            CheckAdds(combiningDiff, "", "combining mark suffix never backspaced");
            ReconcilePlan zwjDiff = LiveTypingReconciler.Plan("a\u200Db", "a", false, true, false);
            CheckAdds(zwjDiff, " a", "ZWJ suffix never backspaced");
            ReconcilePlan safeAfterEmoji = LiveTypingReconciler.Plan("hi " + grin + " ab", "hi " + grin + " cd", false, true, false);
            Check(safeAfterEmoji.Action == ReconcileAction.TailPatch && safeAfterEmoji.Backspaces == 2 && safeAfterEmoji.TypeText == "cd", "emoji in unchanged prefix still allows safe ASCII tail patch");

            // TailPatch remainder length cap when backspaces > 0 (<= MaxDirectAppendChars).
            string rem64 = new string('x', LiveTypingReconciler.MaxDirectAppendChars);
            string rem65 = new string('x', LiveTypingReconciler.MaxDirectAppendChars + 1);
            ReconcilePlan capOk = LiveTypingReconciler.Plan("hello abc", "hello " + rem64, false, true, false);
            Check(capOk.Action == ReconcileAction.TailPatch && capOk.Backspaces == 3 && capOk.TypeText == rem64, "backspaces>0 with 64-char remainder allowed");
            ReconcilePlan capOver = LiveTypingReconciler.Plan("hello abc", "hello " + rem65, false, true, false);
            CheckAdds(capOver, " " + rem65, "nothing is deleted before a >64-char remainder");

            // Empty finalText after live typing (e.g. "scratch that" or filler cleanup).
            ReconcilePlan emptyShort = LiveTypingReconciler.Plan("hello world", "", false, true, false);
            Check(emptyShort.Action == ReconcileAction.TailPatch && emptyShort.Backspaces == 11 && emptyShort.TypeText == "" && emptyShort.ClipboardText == "", "short safe empty final erases with backspaces");
            ReconcilePlan emptyLong = LiveTypingReconciler.Plan(new string('a', 25), "", false, true, false);
            Check(emptyLong.Action == ReconcileAction.EmptyLeftInPlace && emptyLong.ClipboardText == "" && emptyLong.OverlayMessage == LiveTypingMessages.LeftInPlace, "long empty final leaves text in place without copying empty");
            ReconcilePlan emptyEmoji = LiveTypingReconciler.Plan("hi " + grin, "", false, true, false);
            Check(emptyEmoji.Action == ReconcileAction.EmptyLeftInPlace && emptyEmoji.ClipboardText == "", "empty final with surrogate never backspaces or copies empty");
            ReconcilePlan emptyFocusLost = LiveTypingReconciler.Plan("hello", "", true, false, false);
            Check(emptyFocusLost.Action == ReconcileAction.EmptyLeftInPlace && emptyFocusLost.ClipboardText == "", "empty final after focus loss never produces empty ClipboardText");

            // Input-diverged: nothing more goes into the document, and only the missing part is offered.
            ReconcilePlan diverged = LiveTypingReconciler.Plan("hello", "hello world", false, true, false, true);
            CheckOffers(diverged, " world", false, "inputDiverged offers the missing part");
            CheckAdds(LiveTypingReconciler.Plan("hello world", "Hello, world.", false, true, false, true), "", "inputDiverged with only a full stop missing offers nothing");
            CheckOffers(LiveTypingReconciler.Plan("we talked about six quite different things here today", "nothing of all that was said then", false, true, false, true),
                "nothing of all that was said then", true, "the whole text only when the place cannot be found");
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
            Check(wrongWord.Action == ReconcileAction.TailPatch && wrongWord.Backspaces == 0 && wrongWord.TypeText == " our minds."
                && wrongWord.PreservedEarlierWording, "a different early word is left as typed and only the rest is added");
            ReconcilePlan lineBreak = LiveTypingReconciler.Plan(early, earlyFinal.Replace("us, because", "us,\nbecause"), false, true, false);
            CheckAdds(lineBreak, " our minds.", "a line break inside the typed part stays as typed");

            ReconcilePlan divergedFirstWord = LiveTypingReconciler.Plan("", "hello", false, true, false, true);
            CheckOffers(divergedFirstWord, "hello", false, "inputDiverged on first word still falls back safely");
            ReconcilePlan divergedEmpty = LiveTypingReconciler.Plan("hello", "", false, true, false, true);
            Check(divergedEmpty.Action == ReconcileAction.EmptyLeftInPlace && divergedEmpty.ClipboardText == "", "inputDiverged with empty final never copies empty");
        }

        private static void TestLiveTypingPacing()
        {
            Check(LiveTypingPace.RunDelayMs == 10 && LiveTypingPace.MaxWordDelayMs == 15 && LiveTypingPace.MaxRunChars == 32,
                "faster live typing pace constants");
            Check(LiveTypingPace.WordDelayMs(2, 650) == 15, "small updates get a visible pause between words");
            Check(LiveTypingPace.WordDelayMs(8, 650) * 7 <= 325, "larger updates drain within half a decode interval");
            Check(LiveTypingPace.RunLength("abcdefghijk", 0) == 11, "short words send one input run");
            Check(LiveTypingPace.RunLength(new string('a', 40), 0) == 32, "long words send 32-char input runs");
            string withPair = new string('a', 31) + "\U0001F600b";
            Check(LiveTypingPace.RunLength(withPair, 0) == 31 && LiveTypingPace.RunLength(withPair, 31) == 3,
                "a UTF-16 surrogate pair stays in one input run");
            string catchUp = "ab" + new string('x', 95) + "\U0001F600z";
            Check(LiveTypingPace.CatchUpRunChars == 96 && LiveTypingPace.CatchUpRunLength(catchUp, 0) == 96,
                "catch-up runs use a 96-code-unit cap");
            Check(LiveTypingPace.CatchUpRunLength(catchUp, 2) == 95
                && LiveTypingPace.CatchUpRunLength(catchUp, 97) == 3
                && LiveTypingPace.CatchUpRunLength(catchUp, catchUp.Length) == 0,
                "catch-up honors offsets, preserves a surrogate pair and reaches the end");
        }

        private static void TestLiveTypingCommandGuardAndUnicode()
        {
            TextRules rules = new TextRules { UseVoiceCommands = true };
            rules.Snippets.Add(new SnippetRule { Trigger = "my sign off", Text = "Best,\r\nAlex", Anywhere = true, Enabled = true });
            LiveTypingCommandGuard guard = new LiveTypingCommandGuard(rules);

            Check(guard.EndsWithCommandPrefix("please scratch"), "multi-word command prefix held back");
            Check(guard.EndsWithCommandPrefix("insert a new"), "new-line prefix held back");
            Check(guard.EndsWithCommandPrefix("thanks my"), "3-word snippet 1-word prefix held back");
            Check(guard.EndsWithCommandPrefix("thanks my sign") && guard.TrailingCommandPrefixWordCount("thanks my sign") == 2, "3-word snippet 2-word prefix held back");
            Check(guard.TrailingCommandPrefixWordCount(new[] { "thanks", "my", "sign" }) == 2, "raw-word multi-token prefix count is 2");
            Check(guard.TrailingCommandPrefixWordCount("thanks my sign off") == 0, "completed 3-word trigger is a full match, not a proper prefix");
            Check(!guard.EndsWithCommandPrefix("thanks my sign board"), "non-matching continuation releases held prefix");
            Check(!guard.EndsWithCommandPrefix("hello world"), "normal ending not held back");

            // Unicode injection: strips Enter/Tab/control chars and unpaired surrogates, keeps valid pairs atomic, tags MRMR.
            Check(UnicodeTextInjector.SanitizeForTyping("hi\r\nthere\t!\x01") == "hithere!", "Enter/Tab/control stripped");
            Check(UnicodeTextInjector.SanitizeForTyping("ok \uD83D\uDE00!") == "ok \uD83D\uDE00!", "valid surrogate pair preserved");
            Check(UnicodeTextInjector.SanitizeForTyping("a\uD83Db\uDE00c") == "abc", "unpaired high and low surrogates stripped");
            // What went in of a patch that broke off never ends in half an emoji.
            const string smile = "\uD83D\uDE00";
            string[] landed = { "abc", "abc", "abc", "abc" + smile, "abc" + smile, "abc" + smile + "x" };
            for (int inputs = 0; inputs < landed.Length; inputs++)
                Check(UnicodeTextInjector.AfterPartialSend("abc", 0, smile + "xy", inputs) == landed[inputs], "an emoji counts once both halves are in (" + inputs + ")");
            Check(UnicodeTextInjector.AfterPartialSend("abc" + smile, 1, "zz", 1) == "abc", "a backspace takes the whole emoji");
            Check(UnicodeTextInjector.AfterPartialSend("abc" + smile, 1, "zz", 3) == "abcz", "also when text follows");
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

        // Live typing and the final pass must agree on what a command is.
        private static void TestLiveTypingFindsCommandsLikeFinalPass()
        {
            TextRules rules = new TextRules { UseVoiceCommands = true };
            rules.Snippets.Add(new SnippetRule { Trigger = "my sign off", Text = "Best,\r\nAlex", Anywhere = true, Enabled = true });
            LiveTypingCommandGuard guard = new LiveTypingCommandGuard(rules);
            TextPipeline pipeline = new TextPipeline(rules);
            int end;
            bool closed;

            foreach (string text in new[] { "Please send the file to Ann", "We need a new line of products", "I am sorry, I was late",
                "It is this, actually, that one", "thanks my sign off", "best hiking trails scratch that", "Send. And then we left." })
            {
                Check(guard.FindCommand(text, out end, out closed) < 0, "no command: " + text);
                Check(pipeline.ApplyCorrections(text) == text, "no correction: " + text);
            }
            foreach (string command in new[] { "New line", "new paragraph", "Scratch that", "um, newline", "my sign off" })
            {
                string before = "Buy milk. ";
                int at = guard.FindCommand(before + command, out end, out closed);
                Check(at >= before.Length - 1 && !closed, "an unfinished command may still change: " + command);
                at = guard.FindCommand(before + command + ". Buy bread", out end, out closed);
                Check(at >= before.Length - 1 && closed && end == before.Length + command.Length + 1, "a finished command: " + command);
            }
            Check(guard.FindCommand("New line. Scratch that.", out end, out closed) == 0 && end == 9, "the first command is found");
            Check(guard.FindCommand("It is ready. Send.", out end, out closed) == 12 && !closed, "Send can always become ordinary speech");

            Check(pipeline.ApplyCorrections("Meet on Tuesday, sorry, Wednesday at three") == "Meet on Wednesday at three", "a correction as in the final pass");
            rules.FixSelfCorrections = false;
            Check(new TextPipeline(rules).ApplyCorrections("Tuesday, sorry, Wednesday") == "Tuesday, sorry, Wednesday", "corrections switched off");
            rules.FixSelfCorrections = true;
            rules.UseVoiceCommands = false;
            LiveTypingCommandGuard off = new LiveTypingCommandGuard(rules);
            Check(off.FindCommand("Buy milk. New line. Scratch that.", out end, out closed) < 0 && off.TrailingCommandPrefixWordCount("please scratch") == 0
                && off.TrailingCommandPrefixWordCount("well I") == 0 && new TextPipeline(rules).ApplyCorrections("Tuesday, sorry, Wednesday") == "Tuesday, sorry, Wednesday",
                "with voice commands off there is nothing to look for");
            Check(off.FindCommand("thanks. My sign off.", out end, out closed) == 7 && off.TrailingCommandPrefixWordCount("thanks my") == 1, "snippets do not depend on the switch");
            rules.UseVoiceCommands = true;
            rules.Verbatim = true;
            Check(new LiveTypingCommandGuard(rules).FindCommand("Scratch that.", out end, out closed) < 0, "verbatim takes have no commands");
        }

        private static void TestLiveTargetClassification()
        {
            PasteDecision inject = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "chrome.exe", ClassName = "Chrome_WidgetWin_1",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000
            });
            Check(LiveTargetClassifier.Classify(inject, "notepad.exe", "Notepad", false, false) == LiveTargetTier.TierA_Verified,
                "notepad is verified");
            Check(LiveTargetClassifier.Classify("notepad.exe", "Edit", false, false) == LiveTargetTier.TierA_Verified
                && LiveTargetClassifier.Classify("app.exe", "RichEdit20W", false, false) == LiveTargetTier.TierA_Verified
                && LiveTargetClassifier.Classify("app.exe", "RICHEDIT50W", false, false) == LiveTargetTier.TierA_Verified,
                "classic edit and richedit are verified");
            Check(LiveTargetClassifier.Classify("chrome.exe", "Chrome_WidgetWin_1", false, true) == LiveTargetTier.TierA_Verified,
                "UIA TextPattern readback upgrades a safe window to verified");
            Check(LiveTargetClassifier.Classify("chrome.exe", "Chrome_WidgetWin_1", false, false) == LiveTargetTier.TierB_Guarded,
                "general safe browser is guarded");

            PasteDecision terminal = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "WindowsTerminal.exe", ClassName = "CASCADIA_HOSTING_WINDOW_CLASS",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000
            });
            Check(LiveTargetClassifier.Classify(terminal, "WindowsTerminal.exe", "CASCADIA_HOSTING_WINDOW_CLASS", false, true) == LiveTargetTier.TierC_CommittedOnly,
                "terminals are committed-only");
            Check(LiveTargetClassifier.Classify("WindowsTerminal.exe", "CASCADIA_HOSTING_WINDOW_CLASS", false, true) == LiveTargetTier.TierC_CommittedOnly,
                "terminal process/class alone is committed-only");
            PasteDecision password = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad", TargetIntegrity = 0x2000, OwnIntegrity = 0x2000, PasswordField = true
            });
            Check(LiveTargetClassifier.Classify(password, "notepad.exe", "Notepad", false, true) == LiveTargetTier.TierC_CommittedOnly,
                "password field is committed-only");
            PasteDecision elevated = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad", TargetIntegrity = 0x3000, OwnIntegrity = 0x2000
            });
            Check(LiveTargetClassifier.Classify(elevated, "notepad.exe", "Notepad", false, true) == LiveTargetTier.TierC_CommittedOnly,
                "elevated target is committed-only");
            PasteDecision unknown = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad", TargetIntegrity = -1, OwnIntegrity = 0x2000
            });
            Check(LiveTargetClassifier.Classify(unknown, "notepad.exe", "Notepad", false, true) == LiveTargetTier.TierC_CommittedOnly,
                "unknown integrity target is committed-only");
            Check(LiveTargetClassifier.Classify(inject, "notepad.exe", "Edit", true, true) == LiveTargetTier.TierC_CommittedOnly,
                "IME composing overrides verified tier");

            string[] denied = { "Code.exe", "code", "Cursor.exe", "Windsurf.exe", "Slack.exe", "Discord.exe", "discordptb.exe" };
            foreach (string process in denied)
                Check(LiveTargetClassifier.Classify(inject, process, "Chrome_WidgetWin_1", false, true) == LiveTargetTier.TierC_CommittedOnly,
                    "heuristic auto-pair app is committed-only: " + process);

            IntPtr window = new IntPtr(0x5101), focus = new IntPtr(0x5102);
            try
            {
                LiveTargetClassifier.TextPatternProbeOverride = delegate { return false; };
                LiveTypingTarget chrome = new LiveTypingTarget(window, focus, inject, "chrome.exe", "Chrome_WidgetWin_1");
                Check(LiveTargetClassifier.Classify(chrome) == LiveTargetTier.TierB_Guarded, "target overload probes UIA and returns guarded");
                LiveTypingTarget slack = new LiveTypingTarget(window, focus, inject, "Slack.exe", "Chrome_WidgetWin_1");
                Check(LiveTargetClassifier.Classify(slack) == LiveTargetTier.TierC_CommittedOnly, "target overload denies heuristic picker apps");

                LiveTargetClassifier.TextPatternProbeOverride = delegate { return true; };
                Check(LiveTargetClassifier.Classify(chrome) == LiveTargetTier.TierA_Verified, "target overload upgrades with UIA probe");
                LiveTargetClassifier.TextPatternProbeOverride = delegate { return false; };
                ImeState.ProbeOverride = delegate { return true; };
                Check(LiveTargetClassifier.Classify(chrome) == LiveTargetTier.TierC_CommittedOnly, "target overload backs off during IME composition");
                ImeState.ProbeOverride = delegate { return false; };
                LiveTypingTarget notepad = new LiveTypingTarget(window, focus, inject, "notepad.exe", "Notepad");
                Check(LiveTargetClassifier.Classify(notepad) == LiveTargetTier.TierA_Verified, "notepad target verified without UIA");
            }
            finally
            {
                LiveTargetClassifier.TextPatternProbeOverride = null;
                ImeState.ProbeOverride = null;
            }
        }

        private static void TestLiveSpeculativePatcher()
        {
            LivePatchPlan plan;
            bool diverged;

            LiveSpeculativePatcher p = new LiveSpeculativePatcher();
            plan = p.PlanUpdate("hello", "world", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == "hello world",
                "initial speculative plan types committed plus tentative");
            Check(p.TypedText == "" && p.CommittedText == "", "planning does not mutate state before SendInput");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.TypedText == "hello world" && p.CommittedText == "hello",
                "record applied splits committed and provisional tail");

            plan = p.PlanUpdate("hello world", "today", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == " today",
                "committed catch-up appends the next tentative word");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.TypedText == "hello world today" && p.CommittedText == "hello world",
                "state advances after applied append");

            p = new LiveSpeculativePatcher("hello", "hello world");
            plan = p.PlanUpdate("hello", "word", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 2 && plan.InsertText == "d",
                "tentative tail is refined in place with minimal backspaces");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.TypedText == "hello word" && p.CommittedText == "hello", "in-place tail fix updates both zones");

            p = new LiveSpeculativePatcher("hello", "hello");
            plan = p.PlanUpdate("hello", "!", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == "!", "trailing punctuation attaches left");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.TypedText == "hello!" && p.CommittedText == "hello", "attached punctuation joins typed text");
            char[] attach = { ',', '.', '!', '?', ';', ':', ')', ']', '}', '\u2026' };
            for (int i = 0; i < attach.Length; i++)
                Check(UnicodeTextInjector.AttachesLeftForTyping(attach[i]), "attaches-left helper covers " + attach[i]);
            Check(!UnicodeTextInjector.AttachesLeftForTyping('(') && !UnicodeTextInjector.AttachesLeftForTyping('a'),
                "opening bracket and letters do not attach left");

            char[] triggers = { '(', '[', '{', '"', '\'', '@', '#', ':' };
            for (int i = 0; i < triggers.Length; i++)
            {
                char trigger = triggers[i];
                p = new LiveSpeculativePatcher("hello", "hello");
                plan = p.PlanUpdate("hello", trigger + "x", LiveTargetTier.TierB_Guarded, true, out diverged);
                Check(!diverged && plan.IsNoOp, "Tier B holds back trailing anti-trigger token " + trigger);
                plan = p.PlanUpdate("hello", "ok " + trigger + "x", LiveTargetTier.TierB_Guarded, true, out diverged);
                Check(!diverged && plan.Backspaces == 0 && plan.InsertText == " ok",
                    "Tier B types the prefix before an anti-trigger token " + trigger);
                p = new LiveSpeculativePatcher("hello", "hello");
                plan = p.PlanUpdate("hello", trigger + "x", LiveTargetTier.TierA_Verified, true, out diverged);
                string expectedTierA = UnicodeTextInjector.AttachesLeftForTyping(trigger) ? trigger + "x" : " " + trigger + "x";
                Check(!diverged && plan.Backspaces == 0 && plan.InsertText == expectedTierA,
                    "Tier A allows trailing token " + trigger);
            }

            // A guess cut short at a stop waits with it: the word that decides about the stop is not typed yet.
            foreach (string[] c in new[] {
                new[] { "We went", "home. Unfortunately", "We went home" }, new[] { "We went home.", "@x", "We went home" },
                new[] { "We went", "home. But", "We went home. But" }, new[] { "", ". Unfortunately", "" } })
            {
                p = new LiveSpeculativePatcher();
                plan = p.PlanUpdate(c[0], c[1], LiveTargetTier.TierB_Guarded, true, out diverged);
                Check(!diverged && (plan.InsertText ?? "") == c[2], "Tier B, " + c[0] + "|" + c[1] + ": [" + plan.InsertText + "]");
            }
            p = new LiveSpeculativePatcher();
            plan = p.PlanUpdate("We went", "to the old harbour with the boats. Unfortunately", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.InsertText == "We went to the old harbour with the boats", "Tier A, cut at a stop: [" + plan.InsertText + "]");

            p = new LiveSpeculativePatcher();
            plan = p.PlanUpdate("hello", " world", LiveTargetTier.TierC_CommittedOnly, true, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == "hello", "Tier C types committed text only");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.TypedText == "hello" && p.CommittedText == "hello", "Tier C record applied");
            plan = p.PlanUpdate("hello world", "today", LiveTargetTier.TierC_CommittedOnly, true, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == " world", "Tier C appends committed words and ignores tentative");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.TypedText == "hello world" && p.CommittedText == "hello world", "Tier C state after append");
            plan = p.PlanUpdate("hello", "", LiveTargetTier.TierC_CommittedOnly, true, out diverged);
            Check(diverged && plan.IsNoOp, "Tier C refuses non-append committed revision");
            plan = p.PlanUpdate("hello world now", "more", LiveTargetTier.TierA_Verified, false, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == " now", "allowSpeculative=false stays committed-only append");

            p = new LiveSpeculativePatcher("hello", "hello");
            plan = p.PlanUpdate("hello", "a\nb", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "live patch never inserts a line break");
            plan = p.PlanUpdate("hello\tworld", "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "live patch never inserts a tab");
            plan = p.PlanUpdate("hello", "a\rb", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "live patch never inserts a carriage return");

            string grin = "\uD83D\uDE00";
            p = new LiveSpeculativePatcher("hi " + grin, "hi " + grin + " ab");
            plan = p.PlanUpdate("hi " + grin + " cd", "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 2 && plan.InsertText == "cd",
                "safe tail after emoji can be patched");
            p = new LiveSpeculativePatcher("", "hi " + grin);
            plan = p.PlanUpdate("hi ", "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "surrogate pair is never backspaced");
            p = new LiveSpeculativePatcher("", "cafe\u0301");
            plan = p.PlanUpdate("cafe", "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "combining mark is never backspaced");
            p = new LiveSpeculativePatcher("", "a\u200Db");
            plan = p.PlanUpdate("a", "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "ZWJ is never backspaced");

            p = new LiveSpeculativePatcher("", new string('a', 48));
            plan = p.PlanUpdate(new string('b', 48), "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 48 && plan.InsertText == new string('b', 48),
                "Tier A allows 48 backspaces");
            p = new LiveSpeculativePatcher("", new string('a', 49));
            plan = p.PlanUpdate(new string('b', 49), "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(diverged && plan.IsNoOp, "Tier A refuses 49 backspaces");
            p = new LiveSpeculativePatcher("", new string('a', 16));
            plan = p.PlanUpdate(new string('b', 16), "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(!diverged && plan.Backspaces == 16 && plan.InsertText == new string('b', 16),
                "Tier B allows 16 backspaces");
            p = new LiveSpeculativePatcher("", new string('a', 17));
            plan = p.PlanUpdate(new string('b', 17), "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(diverged && plan.IsNoOp, "Tier B refuses 17 backspaces");

            // Tier B never backspaces into CommittedText: only the provisional tail can change.
            p = new LiveSpeculativePatcher("hello", "hello world");
            plan = p.PlanUpdate("hello", "there", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(!diverged && plan.Backspaces == 5 && plan.InsertText == "there",
                "Tier B patches within the provisional tail only");
            p = new LiveSpeculativePatcher("hello", "hello world");
            plan = p.PlanUpdate("hellx", "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(diverged && plan.IsNoOp, "Tier B refuses backspaces into committed text");

            p = new LiveSpeculativePatcher(new string('a', 20), new string('a', 22));
            plan = p.PlanUpdate(new string('a', 7) + new string('z', 15), "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(diverged && plan.IsNoOp, "Tier B backspaces stay within provisional tail plus 0 committed chars");
            p = new LiveSpeculativePatcher(new string('a', 20), new string('a', 22));
            plan = p.PlanUpdate(new string('a', 6) + new string('z', 16), "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.Backspaces == 16 && plan.InsertText == new string('z', 16),
                "Tier A may refine recent committed tail");

            p = new LiveSpeculativePatcher("hello", "hello world");
            plan = p.PlanUpdate("hello world", "", LiveTargetTier.TierA_Verified, true, out diverged);
            Check(!diverged && plan.IsNoOp, "catching committed up to the typed tail needs no SendInput");
            Check(p.CommittedText == "hello world", "no-op plan advances committed immediately");
            p.RecordApplied(0, "");
            Check(p.CommittedText == "hello world" && p.TypedText == "hello world",
                "RecordApplied keeps committed on a no-op send");

            // Q1: Tier B provisional text promoted to committed on a no-op, then revised.
            p = new LiveSpeculativePatcher();
            plan = p.PlanUpdate("hello", "world", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == "hello world",
                "Tier B initial provisional typing starts empty");
            p.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(p.CommittedText == "hello" && p.TypedText == "hello world",
                "Tier B initial split has committed hello and provisional world");
            plan = p.PlanUpdate("hello world", "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(!diverged && plan.IsNoOp && p.CommittedText == "hello world",
                "Tier B no-op commitment promotion advances CommittedText immediately");
            // No RecordApplied call: callers skip no-op plans.
            plan = p.PlanUpdate("hello work", "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(diverged && plan.IsNoOp && plan.Backspaces == 0,
                "Tier B never backspaces committed text after no-op promotion");
            Check(p.CommittedText == "hello world" && p.TypedText == "hello world",
                "Tier B committed boundary stays monotonic and intact");
            plan = p.PlanUpdate("hello", "", LiveTargetTier.TierB_Guarded, true, out diverged);
            Check(plan.IsNoOp && p.CommittedText == "hello world",
                "Tier B committed boundary never shrinks on later revisions");
        }

        private static void TestLiveCaretSpacing()
        {
            foreach (char terminator in new[] { '.', '!', '?' })
            {
                string before = "Previous sentence" + terminator;
                Check(CaretInsertionFormatter.FormatForCaret(" Next", before, false) == " Next"
                    && CaretInsertionFormatter.FormatForCaret("\tNext", before, false) == "\tNext",
                    "sentence boundary preserves incoming whitespace");
                Check(CaretInsertionFormatter.FormatForCaret(".", before, false) == "."
                    && CaretInsertionFormatter.FormatForCaret(", more", before, false) == ", more",
                    "sentence boundary leaves left-attaching punctuation adjacent");
                Check(CaretInsertionFormatter.FormatForCaret("Next", before, false) == " Next",
                    "sentence boundary still adds missing space");
            }
            LiveSpeculativePatcher patcher = new LiveSpeculativePatcher();
            bool diverged;
            LivePatchPlan plan = patcher.PlanUpdate("", " First", LiveTargetTier.TierA_Verified, true, out diverged, 0);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == " First", "first tentative preserves the caret space");
            patcher.RecordApplied(plan.Backspaces, plan.InsertText);
            plan = patcher.PlanUpdate("First", "word", LiveTargetTier.TierA_Verified, true, out diverged, 0);
            Check(!diverged && plan.Backspaces == 0 && plan.InsertText == " word" && plan.StopReason == LivePatchStopReason.None,
                "promotion preserves the caret space and appends with zero verified characters");
            patcher.RecordApplied(plan.Backspaces, plan.InsertText);
            Check(patcher.TypedText == " First word" && patcher.CommittedText == " First", "caret space stays in both typed zones");
        }

        private static void TestChunkedCatchUp()
        {
            const int maxChars = LiveTypingPace.CatchUpRunChars;
            const string original = "All right we can review the discussion notes together first thing tomorrow";
            const string revised = "Alright we can review the discussion notes together first thing tomorrow";
            foreach (bool rebase in new[] { false, true })
            {
                foreach (bool replaceTail in new[] { false, true })
                {
                    foreach (bool unicode in new[] { false, true })
                    {
                        string backlog = unicode
                            ? " " + new string('x', 94) + "\U0001F600" + new string('y', 303)
                            : " " + new string('x', 399);
                        string desired = (rebase ? revised : original) + backlog;
                        string typed = original + (replaceTail ? " later" : "");
                        int expectedBackspaces = replaceTail ? (rebase ? 6 : 5) : 0;
                        CheckChunkedCatchUp(original, typed, desired, "and then", maxChars, expectedBackspaces,
                            maxChars, unicode && (!replaceTail || rebase) ? 95 : maxChars);
                    }
                }
            }

            // AlignWords leaves the missing punctuation in the insertion. The first
            // chunk must finish that token before RecordApplied locks its boundary.
            CheckChunkedCatchUp(original, original, revised + new string('.', 112) + " " + new string('x', 287),
                "then", maxChars, 0, 112, 112);
            CheckChunkedCatchUp("", "", "\U0001F600ab", "", 1, 0, 2, 2);
        }

        private static void CheckChunkedCatchUp(string committed, string typed, string desired, string tentative,
            int maxChars, int expectedBackspaces, int firstLimit, int firstLength)
        {
            const LiveTargetTier tier = LiveTargetTier.TierA_Verified;
            LiveSpeculativePatcher single = new LiveSpeculativePatcher(committed, typed);
            bool diverged;
            LivePatchPlan whole = single.PlanUpdate(desired, tentative, tier, true, out diverged);
            Check(!diverged && whole.Backspaces == expectedBackspaces, "single-shot catch-up establishes the expected edit");
            single.RecordApplied(whole.Backspaces, whole.InsertText);

            LiveSpeculativePatcher chunked = new LiveSpeculativePatcher(committed, typed);
            bool hasMore;
            int chunks = 0;
            do
            {
                LivePatchPlan patch = chunked.PlanUpdate(desired, tentative, tier, true, out diverged, -1, maxChars, out hasMore);
                Check(!diverged && patch.Backspaces == (chunks == 0 ? expectedBackspaces : 0),
                    "only the first catch-up chunk can backspace");
                Check(patch.InsertText.Length > 0 && patch.InsertText.Length <= (chunks == 0 ? firstLimit : maxChars),
                    "catch-up chunk makes progress within its cap");
                if (chunks == 0)
                    Check(patch.InsertText.Length == firstLength, "first chunk expected " + firstLength
                        + " code units but planned " + patch.InsertText.Length);
                Check(!Char.IsHighSurrogate(patch.InsertText[patch.InsertText.Length - 1])
                    && !Char.IsLowSurrogate(patch.InsertText[0]), "chunk boundary preserves surrogate pairs");

                if (chunks == 1)
                {
                    // Lose focus after planning but before sending this chunk. On
                    // return a fresh plan must start at the last applied boundary.
                    string before = chunked.TypedText;
                    bool retryMore;
                    LivePatchPlan retry = chunked.PlanUpdate(desired, tentative, tier, true,
                        out diverged, -1, maxChars, out retryMore);
                    Check(!diverged && chunked.TypedText == before && retry.Backspaces == 0
                        && retry.InsertText == patch.InsertText && retryMore == hasMore, "interrupted catch-up restarts at the unsent chunk");
                    patch = retry;
                }
                chunked.RecordApplied(patch.Backspaces, patch.InsertText);
                Check(single.TypedText.StartsWith(chunked.TypedText, StringComparison.Ordinal)
                    && chunked.TypedText.StartsWith(chunked.CommittedText, StringComparison.Ordinal),
                    "chunk commits only text already sent to the editor");
                Check(++chunks < 10, "catch-up converges in bounded chunks");
            }
            while (hasMore);
            Check(chunks > 1 && chunked.TypedText == single.TypedText && chunked.CommittedText == single.CommittedText,
                "catch-up yields identical typed and committed text to single-shot planning");
            LivePatchPlan done = chunked.PlanUpdate(desired, tentative, tier, true, out diverged, -1, maxChars, out hasMore);
            Check(!diverged && !hasMore && done.IsNoOp, "completed catch-up has no duplicate insertion");
        }

        private static void TestLivePauseResumeGate()
        {
            LivePauseResumeGate gate = new LivePauseResumeGate();
            gate.Reset(10);
            Check(!gate.IsPaused && gate.SafeForeignGeneration == 10, "take starts with the observed foreign-input generation");
            Check(gate.EvaluateTick(0, true, false, false, true) == LiveResumeAction.None, "focused active tick needs no resume");
            Check(gate.EvaluateTick(10, false, false, false, true) == LiveResumeAction.None
                && gate.State == LivePauseState.PausedAway && gate.RequiresPostReturnVerification,
                "Tier A focus loss pauses and requires verification");
            Check(gate.EvaluateTick(500, false, true, true, true) == LiveResumeAction.Wait
                && gate.SafeForeignGeneration == 10 && gate.VerifyAttempts == 0, "away input cannot acknowledge a new generation");

            gate.EnterPendingTargetClickVerify();
            Check(gate.State == LivePauseState.PendingTargetClickVerify, "return click requires editor verification");
            bool modifierHeld = false, mouseHeld = true;
            UnicodeTextInjector.ModifierHeldOverride = delegate { return modifierHeld; };
            UnicodeTextInjector.MouseButtonHeldOverride = delegate { return mouseHeld; };
            try
            {
                Check(gate.EvaluateTick(600, true, UnicodeTextInjector.IsModifierHeld(), UnicodeTextInjector.IsMouseButtonHeld(), true)
                    == LiveResumeAction.Wait, "mouse button keeps the return unsettled");
                mouseHeld = false;
                Check(gate.EvaluateTick(700, true, UnicodeTextInjector.IsModifierHeld(), UnicodeTextInjector.IsMouseButtonHeld(), true)
                    == LiveResumeAction.Wait, "mouse release starts settle delay");
                modifierHeld = true;
                Check(gate.EvaluateTick(810, true, UnicodeTextInjector.IsModifierHeld(), UnicodeTextInjector.IsMouseButtonHeld(), true)
                    == LiveResumeAction.Wait, "held modifier restarts the settle delay");
                modifierHeld = false;
                Check(gate.EvaluateTick(820, true, UnicodeTextInjector.IsModifierHeld(), UnicodeTextInjector.IsMouseButtonHeld(), true)
                    == LiveResumeAction.Wait, "modifier release starts a fresh settle delay");
            }
            finally
            {
                UnicodeTextInjector.ModifierHeldOverride = null;
                UnicodeTextInjector.MouseButtonHeldOverride = null;
            }

            Check(gate.EvaluateTick(919, true, false, false, true) == LiveResumeAction.Wait, "settle delay is 100 ms");
            long now = 920;
            for (int attempt = 1; attempt <= LivePauseResumeGate.DefaultMaxVerifyAttempts; attempt++)
            {
                Check(gate.EvaluateTick(now, true, false, false, true) == LiveResumeAction.VerifyNow
                    && gate.VerifyAttempts == attempt, "UIA probes consume one attempt each");
                gate.OnVerifyTimedOutOrUnsupported();
                long waitDelta = attempt < LivePauseResumeGate.DefaultMaxVerifyAttempts
                    ? LivePauseResumeGate.DefaultVerifyRetryMs
                    : LivePauseResumeGate.SlowVerifyRetryMs;
                Check(gate.EvaluateTick(now + waitDelta - 1, true, false, false, true) == LiveResumeAction.Wait,
                    "UIA retry respects fast then slow backoff interval");
                now += waitDelta;
            }
            Check(gate.EvaluateTick(now, true, false, false, true) == LiveResumeAction.VerifyNow
                && gate.VerifyAttempts == LivePauseResumeGate.DefaultMaxVerifyAttempts + 1,
                "unresponsive UIA keeps recovering on a slow backoff interval without stalling forever");
            gate.OnVerifyTimedOutOrUnsupported();
            Check(gate.EvaluateTick(now + LivePauseResumeGate.SlowVerifyRetryMs - 1, true, false, false, true) == LiveResumeAction.Wait,
                "slow backoff stays rate-limited between probes");

            now += LivePauseResumeGate.SlowVerifyRetryMs + 100;
            Check(gate.EvaluateTick(now, false, false, false, true) == LiveResumeAction.Wait && gate.VerifyAttempts == 0,
                "leaving after the retries resets the attempt budget");
            Check(gate.EvaluateTick(now + 1, true, false, false, true) == LiveResumeAction.Wait, "fresh return settles");
            now += 101;
            for (int i = 0; i < 10; i++)
            {
                Check(gate.EvaluateTick(now, true, false, false, true) == LiveResumeAction.VerifyNow
                    && gate.VerifyAttempts == 1, "responsive editor mismatches get a fresh timeout budget");
                gate.OnVerifyDifferentEditorOrSelection(now);
                Check(gate.State == LivePauseState.PausedAway
                    && gate.EvaluateTick(now + 349, true, false, false, true) == LiveResumeAction.Wait,
                    "different editor or selection waits 350 ms before a new probe");
                now += 350;
            }
            Check(gate.EvaluateTick(now, true, false, false, true) == LiveResumeAction.VerifyNow, "original editor can be verified again");
            gate.CompleteResume(33);
            Check(!gate.IsPaused && gate.SafeForeignGeneration == 33 && gate.VerifyAttempts == 0
                && !gate.RequiresPostReturnVerification, "verified resume acknowledges generation and clears pause state");

            gate.NoteFocusLeft();
            Check(gate.IsPaused && gate.EvaluateTick(now + 1, true, false, false, false) == LiveResumeAction.Wait,
                "second cycle pauses and settles for Tier B/C");
            Check(gate.EvaluateTick(now + 101, true, false, false, false) == LiveResumeAction.ResumeDirectly
                && gate.IsPaused && gate.SafeForeignGeneration == 33, "direct resume still requires caller confirmation");
            gate.CompleteResume(34);
            gate.EnterPausedAway(true);
            gate.EnterPausedAway(false);
            Check(gate.RequiresPostReturnVerification, "repeated pauses preserve a verification requirement");
            gate.KeepPausedOnMismatch(true);
            Check(gate.EvaluateTick(now + 200, true, false, false, false) == LiveResumeAction.Wait
                && gate.EvaluateTick(now + 1000, true, false, false, false) == LiveResumeAction.Wait,
                "a mismatch can explicitly wait for focus to change");
            gate.NoteFocusLeft();
            Check(gate.EvaluateTick(now + 1100, true, false, false, false) == LiveResumeAction.Wait
                && gate.EvaluateTick(now + 1200, true, false, false, false) == LiveResumeAction.VerifyNow,
                "focus departure resets the wait without clearing the verification requirement");
        }

        private static void TestFocusLostWordAlignment()
        {
            ReconcilePlan append = LiveTypingReconciler.Plan("Hello, world", "hello world and more", true, true, false);
            Check(append.Action == ReconcileAction.FocusLostDeliverRemainder && append.Backspaces == 0
                && append.PasteText == " and more" && append.PreservedEarlierWording
                && append.OverlayMessage == "Focus changed - delivering rest", "focus-lost wording changes deliver only the remainder");
            ReconcilePlan exact = LiveTypingReconciler.Plan("Hello, world", "hello world", false, false, false);
            Check(exact.Action == ReconcileAction.ExactMatch && exact.Backspaces == 0 && exact.PreservedEarlierWording
                && exact.OverlayMessage == "Typed", "invalid target still accepts equivalent wording with no remainder");
            ReconcilePlan correction = LiveTypingReconciler.Plan("Hello, world later", "hello world today", true, false, false);
            CheckAdds(correction, " today", "focus loss never deletes: a changed last word is added");
            ReconcilePlan lineBreak = LiveTypingReconciler.Plan("Hello world", "hello\nworld again", true, false, false);
            CheckAdds(lineBreak, " again", "a line break in the preserved prefix stays as typed");
        }

        private static void TestSpeculativeOverhangAndRebase()
        {
            const string overhang = "123456 123456 123456 123456 123456 123456";
            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierA_Verified, LiveTargetTier.TierB_Guarded })
            {
                bool diverged;
                bool verified = tier == LiveTargetTier.TierA_Verified;
                int cap = verified ? LiveSpeculativePatcher.VerifiedMaxBackspaces : LiveSpeculativePatcher.GuardedMaxBackspaces;
                string expected = verified ? " 123456 123456 123456 123456 123456" : " 123456 123456";
                LiveSpeculativePatcher patcher = new LiveSpeculativePatcher("start", "start");
                LivePatchPlan plan = patcher.PlanUpdate("start", overhang, tier, true, out diverged);
                Check(!diverged && plan.InsertText == expected, "tentative budget counts the separating space and keeps complete words");
                string longWord = new string('a', cap - 1);
                plan = patcher.PlanUpdate("start", longWord + " more", tier, true, out diverged);
                Check(!diverged && plan.InsertText == " " + longWord, "an oversized first word can use the hard cap on its own");
                plan = patcher.PlanUpdate("start", longWord + "a more", tier, true, out diverged);
                Check(!diverged && plan.IsNoOp && plan.StopReason == LivePatchStopReason.NoOp,
                    "an oversized first word beyond the hard cap is held");
            }

            CheckLiveLockedRebase("All right", "Alright");
            CheckLiveLockedRebase("one off", "one-off");
            CheckLiveLockedRebase("well, then", "well then");

            string shared = " and review the rest of the document together in the morning";
            string withoutPunctuation = "All right" + shared;
            LiveSpeculativePatcher punctuation = new LiveSpeculativePatcher(withoutPunctuation, withoutPunctuation);
            bool punctuationDiverged;
            LivePatchPlan finish = punctuation.PlanUpdate("Alright" + shared + ".", "", LiveTargetTier.TierA_Verified, true,
                out punctuationDiverged, 0);
            Check(!punctuationDiverged && finish.Backspaces == 0 && finish.InsertText == ".", "rebasing can append missing punctuation");
            punctuation.RecordApplied(finish.Backspaces, finish.InsertText);
            LivePatchPlan continueTyping = punctuation.PlanUpdate("Alright" + shared + ".", "Then", LiveTargetTier.TierA_Verified, true,
                out punctuationDiverged, 0);
            Check(!punctuationDiverged && continueTyping.Backspaces == 0 && continueTyping.InsertText == " Then",
                "a rebase followed by punctuation keeps a usable word boundary");

            string typed = "do not delete" + shared;
            LiveSpeculativePatcher guarded = new LiveSpeculativePatcher(typed, typed);
            bool rejected;
            LivePatchPlan refusal = guarded.PlanUpdate("delete" + shared, "please", LiveTargetTier.TierA_Verified, true, out rejected);
            Check(rejected && refusal.Diverged && refusal.IsNoOp && refusal.StopReason == LivePatchStopReason.ExceedsBudget
                && guarded.TypedText == typed, "a rebase never skips a semantic or negation change");
        }

        private static void CheckLiveLockedRebase(string original, string revised)
        {
            const string shared = " we can review the discussion notes together first thing tomorrow";
            string typedBase = original + shared;
            string desiredBase = revised + shared;
            LiveSpeculativePatcher patcher = new LiveSpeculativePatcher(typedBase, typedBase + " later");
            bool diverged;
            LivePatchPlan first = patcher.PlanUpdate(desiredBase, "today", LiveTargetTier.TierA_Verified, true, out diverged, 6);
            Check(!diverged && first.Backspaces == 6 && first.InsertText == " today", "the rebase only replaces the verified tail");
            LivePatchPlan retry = patcher.PlanUpdate(desiredBase, "today", LiveTargetTier.TierA_Verified, true, out diverged, 6);
            Check(!diverged && retry.Backspaces == first.Backspaces && retry.InsertText == first.InsertText
                && patcher.TypedText == typedBase + " later" && patcher.CommittedText == typedBase,
                "an unsent rebase leaves both text zones intact and can be retried");
            patcher.RecordApplied(retry.Backspaces, retry.InsertText);
            Check(patcher.TypedText == typedBase + " today" && patcher.CommittedText == typedBase,
                "rebased text and boundary use editor coordinates");
            typedBase += " today";
            desiredBase += ", today";
            for (int i = 0; i < 12; i++)
            {
                string nextWord = " update" + i;
                LivePatchPlan append = patcher.PlanUpdate(desiredBase + nextWord, "", LiveTargetTier.TierA_Verified, true, out diverged, 0);
                Check(!diverged && append.Backspaces == 0 && append.InsertText == nextWord, "locked prefix permits successive pure appends");
                patcher.RecordApplied(append.Backspaces, append.InsertText);
                typedBase += nextWord;
                desiredBase += nextWord;
                Check(patcher.TypedText == typedBase && patcher.CommittedText == typedBase, "rebased appends preserve all words");
            }
            LivePatchPlan changed = patcher.PlanUpdate("Cancel" + shared, "", LiveTargetTier.TierA_Verified, true, out diverged, 0);
            Check(diverged && changed.StopReason == LivePatchStopReason.ExceedsBudget, "later speech must still agree with the locked words");
        }

        private static void TestReconciliationWordAlignment()
        {
            string[,] equivalent = {
                { "one-off", "one off" }, { "all right", "alright" }, { "well known", "well-known" },
                { "real-time", "real time" }, { "auto paste", "auto-paste" }, { "anymore", "any more" },
                { "everyday", "every day" }, { "sometime", "some time" }, { "hello, world", "hello world" }
            };
            for (int i = 0; i < equivalent.GetLength(0); i++)
            {
                int typedEnd, finalEnd;
                string typed = equivalent[i, 0], final = equivalent[i, 1];
                Check(LiveTypingReconciler.AlignWords(typed, final, out typedEnd, out finalEnd)
                    && typedEnd == typed.Length && finalEnd == final.Length, "word alignment accepts conservative compounds and punctuation");
            }
            string[,] different = {
                { "do not delete", "delete" }, { "apart", "a part" }, { "is", "it's" }, { "maybe", "may be" },
                { "42", "43" }, { ".5", "5" }, { "x-1", "x 1" }, { "re-sign", "res ign" },
                { "Alice", "Alex" }, { "foo.Bar", "foo.Baz" }, { "!enabled", "enabled" }, { ".gitignore", "gitignore" }
            };
            for (int i = 0; i < different.GetLength(0); i++)
            {
                int typedEnd, finalEnd;
                Check(!LiveTypingReconciler.AlignWords(different[i, 0], different[i, 1], out typedEnd, out finalEnd),
                    "word alignment refuses semantic and unsafe compound changes");
            }

            const string oldText = "hello, we have a longer typed agreement already";
            const string finalText = "hello we have a longer typed agreement already and more.";
            ReconcilePlan append = LiveTypingReconciler.Plan(oldText, finalText, false, true, false, false, true, 0);
            Check(append.Action == ReconcileAction.TailPatch && append.Backspaces == 0 && append.TypeText == " and more."
                && append.PreservedEarlierWording, "early punctuation can be preserved with zero verified backspaces");
            ReconcilePlan tail = LiveTypingReconciler.Plan(oldText + " extra", finalText, false, true, false, false, true, 6);
            Check(tail.Action == ReconcileAction.TailPatch && tail.Backspaces == 6 && tail.TypeText == " and more."
                && tail.PreservedEarlierWording, "early punctuation can be preserved while correcting a verified tail");
            ReconcilePlan compound = LiveTypingReconciler.Plan("All right", "Alright.", false, true, false, false, true, 0);
            Check(compound.Action == ReconcileAction.TailPatch && compound.Backspaces == 0 && compound.TypeText == "."
                && compound.PreservedEarlierWording, "compound alignment still appends missing final punctuation");
            ReconcilePlan punctuation = LiveTypingReconciler.Plan("hello world.", "hello world, how are you?", false, true, false, false, true, 1);
            Check(punctuation.Action == ReconcileAction.TailPatch && punctuation.Backspaces == 1
                && punctuation.TypeText == ", how are you?" && !punctuation.PreservedEarlierWording,
                "within-budget tail patch uses authoritative final punctuation");
            ReconcilePlan clipboard = LiveTypingReconciler.Plan("old", "new", false, true, false, true);
            CheckOffers(clipboard, " new", false, "a word that differs is rather repeated than lost");
        }

        // What was typed stays and only the rest is added behind it.
        private static void CheckAdds(ReconcilePlan plan, string rest, string name)
        {
            bool added = plan.Action == ReconcileAction.TailPatch || plan.Action == ReconcileAction.PasteRemainder
                || plan.Action == ReconcileAction.FocusLostDeliverRemainder || (rest == "" && plan.Action == ReconcileAction.ExactMatch);
            Check(added && plan.Backspaces == 0 && plan.ClipboardText == "" && plan.TypeText + plan.PasteText == rest && plan.PreservedEarlierWording,
                name + " (" + plan.Action + ", " + plan.Backspaces + ", '" + plan.TypeText + plan.PasteText + plan.ClipboardText + "')");
        }

        // The caret is unknown: the user gets this to place, and the message says what it is.
        // The end of the typed words in a text that was reworded: where the words that follow begin.
        private static void TestSealedEndIsFound()
        {
            string[][] cases = {
                // typed or sealed | later text | what follows when nobody edited | what follows after an edit
                new[] { "Please meet at noon tomorrow", "Please meet at the park at noon tomorrow we leave early", " we leave early", null },
                new[] { "the quick brown fox jumps over", "the quick brown hare leaps over the fence today", " the fence today", null },
                new[] { "We met at the old station on Monday", "We met with her at the very old station on Monday and left", " and left", null },
                new[] { "We met at the station on Monday", "We met at the station Monday and left", " and left", null },
                new[] { "I like it. I like it.", "I like it. I like it. I like it.", " I like it.", null },
                new[] { "we went to the big ship", "we went to the big shop and home", " and home", null },
                new[] { "we went to the big ship", "we went to the big garden and home", " garden and home", " and home" },
                new[] { "we went to the old gate", "we went to a new garden and home", " garden and home", " and home" },
                new[] { "please send the recog", "please send the recognition rate", "nition rate", " rate" },
                new[] { "he paid 24 pounds", "he paid 42 pounds in cash", " in cash", null },
                new[] { "Send the files", "Send the file today", " today", null },
                new[] { "I think we can", "I think we can't go there", " can't go there", " go there" },
                new[] { "I think we are not", "I think we are now leaving", " now leaving", " leaving" },
                new[] { "we start in 2025", "we start in 2026 again", " 2026 again", " again" },
                new[] { "one two three four five six", "something else entirely was said here today", "", null },
                new[] { "please tell everyone incorrectly I want to go there", "please tell everyone one two three four five six seven I want to go there now", "", null },
            };
            foreach (string[] c in cases)
            {
                foreach (bool ratherRepeat in new[] { true, false })
                {
                    string expected = ratherRepeat ? c[2] : c[3] ?? c[2];
                    // The same with a long beginning in common, and with one that differs far back.
                    for (int before = 0; before < 3; before++)
                    {
                        if (before > 0 && expected == "") continue; // there the long beginning says it is the same text
                        string lead = before == 0 ? "" : String.Join(" ", Array.ConvertAll(new int[40], delegate { return "and so on it goes"; })) + " ";
                        int end = LiveSeal.FindEnd((before == 2 ? "Well " : "") + lead + c[0], lead + c[1], ratherRepeat);
                        string rest = end < 0 ? "" : (lead + c[1]).Substring(end);
                        Check(rest == expected && (end < 0) == (expected == ""), "the end of '" + c[0] + "' in '" + c[1] + "' (" + ratherRepeat + ", " + before + "): '" + rest + "'");
                    }
                }
            }
            // A long beginning in common does not make up for an end that cannot be found.
            string known = String.Join(" ", Array.ConvertAll(new int[40], delegate { return "and so on it goes"; })) + " ";
            foreach (bool ratherRepeat in new[] { true, false })
            {
                Check(LiveSeal.FindEnd(known + "big red ship near old harbour", known + "seven quiet people walked home yesterday evening", ratherRepeat) == -1, "six other words at the end are not counted off");
                Check(LiveSeal.FindEnd(known + "I want to go there", known + "many quiet people walked home yesterday evening I want to go there now", ratherRepeat) == -1, "seven added words are never skipped silently");
                Check(LiveSeal.FindEnd(known + "I really want to go there with you", known + "many quiet people walked home yesterday evening I really want to go there with you now", ratherRepeat) == -1, "not even when many words after them match");
            }
            // A replacement rule makes one typed word of three spoken ones.
            Check(LiveSeal.Extend("", "we met in new york city and went home", "we met in NYC", delegate(string raw) { return raw.Replace("new york city", "NYC"); }) == "we met in new york city",
                "the spoken words behind a replaced last word are found");
            foreach (string[] c in new[] {
                // before | typed | shown | characters of typed that are there
                new[] { "Dear Ann, ", "we walked to the harbour", "Dear Ann, we walked to", "12" },
                new[] { "Dear Ann, ", "we walked to the harbour", "walked to", "-1" },            // short, and not the whole box
                new[] { "", "we walked to the harbour", "we walk", "7" },
                new[] { "a", "we walked to the harbour", "other words before we walked to the har", "-1" },
                new[] { "", "we walked to the harbour", "we walked to the harbour", "-1" },
                new[] { "", "we walked to the harbour", "we talked to the", "-1" },
                new[] { "", "we walked to the harbour", "", "-1" },
                new[] { "", "ab ab ab ab ab ab ab ab ab ab ab ab", "b ab ab ab ab ab ab ab", "-1" }, // several places fit
                new[] { "", "we walked\u2019 to the harbour", "we walked'\u00A0to", "13" } })
                Check(LiveSeal.ShownChars(c[0], c[1], c[2]).ToString() == c[3], "shown of '" + c[1] + "' in '" + c[2] + "': " + LiveSeal.ShownChars(c[0], c[1], c[2]));
            LiveSpeculativePatcher shortened = new LiveSpeculativePatcher("we walked to", "we walked to the old harbour");
            shortened.Truncate(6);
            Check(shortened.TypedText == "we wal" && shortened.CommittedText == "we wal", "lost words leave the record");
            bool rewound;
            LivePatchPlan again = shortened.PlanUpdate("we walked to the old harbour", "", LiveTargetTier.TierA_Verified, true, out rewound);
            Check(!rewound && again.Backspaces == 0 && again.InsertText == "ked to the old harbour", "and are planned again");
            // Where the text after the dictation begins.
            foreach (string[] c in new[] {
                // end of the box | the text after | how far before the end, or -1
                new[] { "to the harbour", "", "0" }, new[] { "to the harbour\n", "", "0" }, new[] { "to the harbour\n- ", "", "0" },
                new[] { "to the harbour \n\n", "\n\n", "2" }, new[] { "to the harbour ", "\n", "1" }, new[] { "to the harbour\u00A0Regards", " Regards", "8" },
                new[] { "to the harbour Regards", " Regards", "8" }, new[] { "to the harbour Regards\r\n", " Regards", "10" }, new[] { "to the harbour Regards", " Regards\n", "8" },
                new[] { "to the harbour regards", " Regards", "-1" }, new[] { "to the harbour", " Regards", "-1" }, new[] { "\n\n", "", "-1" }, new[] { "", "", "-1" } })
                Check(LiveSeal.CharsFromEnd(c[0], c[1]).ToString() == c[2], "from the end: '" + c[0] + "' and '" + c[1] + "' (" + LiveSeal.CharsFromEnd(c[0], c[1]) + ")");
            int offset;
            Check(LiveSeal.FindOnce("we walked ", "home. Regards", ". Reg", out offset) && offset == 4, "ahead of the caret (" + offset + ")");
            Check(LiveSeal.FindOnce("we walked home. Reg", "ards", ". Reg", out offset) && offset == -5, "behind it (" + offset + ")");
            Check(LiveSeal.FindOnce("we walked home. R", "egards", ". Reg", out offset) && offset == -3, "and around it (" + offset + ")");
            Check(LiveSeal.FindOnce("we walked home.\u00A0Reg", "ards", " Reg", out offset) && offset == -4, "with the space the editor has changed (" + offset + ")");
            Check(!LiveSeal.FindOnce("one. Reg", " two. Reg", ". Reg", out offset) && !LiveSeal.FindOnce("a", "aa", "aa", out offset), "twice is nowhere");
            Check(!LiveSeal.FindOnce("we walked", " home", ". Reg", out offset), "not there");
            // The place up to which an earlier wording was accepted goes with the words it stood in.
            LiveSpeculativePatcher locked = new LiveSpeculativePatcher("the colour of the harbour we saw", "the colour of the harbour we saw");
            LivePatchPlan first = locked.PlanUpdate("The colour of the harbour we saw today", "", LiveTargetTier.TierB_Guarded, true, out rewound);
            Check(!rewound && first.Backspaces == 0 && first.InsertText == " today", "an earlier capital stays (" + first.Backspaces + "," + first.InsertText + ")");
            locked.RecordApplied(first.Backspaces, first.InsertText);
            locked.Truncate(13);
            LivePatchPlan further = locked.PlanUpdate("The colour of the harbour we saw today", "", LiveTargetTier.TierB_Guarded, true, out rewound);
            Check(!rewound && further.Backspaces == 0 && further.InsertText == " the harbour we saw today", "and the rest is typed behind it (" + rewound + "," + further.Backspaces + "," + further.InsertText + ")");
            shortened.Truncate(50);
            Check(shortened.TypedText == "we wal", "nothing is added");
            Check(LiveSeal.FindEnd("we went to the big ship", "we went") == 7, "a text that became shorter has nothing to follow");
        }

        // A run of words that never reached the box must not pass as a complete text; other wording must not raise the alarm.
        private static void TestHolesInTheTypedText()
        {
            const string one = "We met the new customer this morning and showed them the plan for the summer",
                two = "Then we had lunch at the old harbour", three = "Please send everyone the report about the budget before the end of this week and tell them that the work starts on Monday";
            int same;
            string lead = "";
            for (int i = 0; i < 60; i++) lead += "on day " + i + " we walked " + (i * 7 % 60) + " miles ";
            foreach (string tail in new[] { "", " and call Anna" })
            foreach (bool focusLost in new[] { false, true })
            foreach (bool diverged in new[] { false, true })
            foreach (bool verified in new[] { false, true })
            {
                string name = " (" + tail + ", " + focusLost + ", " + diverged + ", " + verified + ")";
                Func<string, string, bool> hole = delegate(string typed, string final)
                {
                    ReconcilePlan plan = LiveTypingReconciler.Plan(typed, final, focusLost, !focusLost, false, diverged, verified);
                    if (plan.WholeText) return true;
                    if (!LiveTypingReconciler.LeavesHole(plan, typed, final)) return false;
                    LiveTypingReconciler.OfferWholeText(plan, final);
                    CheckOffers(plan, final, true, "the whole text is offered");
                    return true;
                };
                Check(hole(one + " " + three, one + ". " + two + ". " + three + tail), "eight words in the middle" + name);
                Check(hole(one + " of the report " + three, one + " of the report " + two + ". " + three + tail), "behind a stretch that is the same" + name);
                Check(hole(three, two + ". " + three + tail), "at the start" + name);
                Check(hole(lead + one + " " + three, lead + one + ". " + two + ". " + three + tail), "in a long text" + name);
                Check(hole(lead + one + " " + three.Replace("Monday", "Sunday"), lead + one + ". " + two + ". " + three + tail), "with another last word" + name);
                Check(hole(one + " " + three.Replace("starts on Monday", "start"), one + ". " + two + ". " + three + tail), "with the last words missing" + name);
                Check(hole(one + " " + lead + three, one + ". " + two + ". " + lead + three + tail), "long ago" + name);
                Check(hole("The " + one + " " + three, one + ". " + two + ". " + three + tail), "behind another first word" + name);
                foreach (string[] c in new[] {
                    // typed | final: nothing is missing
                    new[] { "went for a walk in town", "had some food by the sea" },
                    new[] { "um we had lunch at uh the harbour", "we had lunch at the harbour" },
                    new[] { "we had lunch at the harbour", "um we uh had um lunch at er the harbour" },
                    new[] { "it costs 23 pounds", "it costs twenty three pounds" },
                    new[] { "it costs twenty three pounds", "it costs 23 pounds" },
                    new[] { "it costs 1,250 pounds", "it costs one thousand two hundred and fifty pounds" },
                    new[] { "call 0207 555 1234 today", "call zero two zero seven five five five one two three four today" },
                    new[] { "write to ann@example.com today", "write to ann at example dot com today" },
                    new[] { "a well-known anymore", "a well known any more" },
                    new[] { "we can not do it we can do it", "we cannot do it" },
                    new[] { "we had five words less", "we had" },
                    new[] { "we had two three words", "we had one two three four words there" },
                })
                {
                    Check(!hole(one + " " + c[0] + " " + three, one + ". " + c[1] + ". " + three + tail), "other wording: " + c[1] + name);
                    Check(!hole(c[0] + " " + lead + three, c[1] + " " + lead + three + tail), "other wording at the start: " + c[1] + name);
                }
                Check(!hole(one, one + ". " + two + ". " + three + tail), "a long missing end is no hole" + name);
            }
            // The limit: five words are still taken for other wording, six are not.
            for (int words = 4; words < 8; words++)
            {
                string final = one + " " + String.Join(" ", two.Split(' '), 0, words) + " " + three;
                Check(LiveSeal.MostSkippedWords(one + " " + three, final, out same) == words && LiveSeal.HasHole(one + " " + three, final, final.Length) == words >= 6, words + " words");
            }
            // Words that happen to stand in the hole as well, and a sentence that was said twice.
            Check(LiveSeal.MostSkippedWords(one + " the end " + three, one + " the one of us who found this went to the end " + three, out same) == 9, "typed words in a hole count against it");
            Check(LiveSeal.MostSkippedWords(one + " we had " + three, one + " we then took four had lunch at the harbour " + three, out same) == 7, "a short match does not split a hole");
            string twice = one + " " + two + " " + one + " " + three;
            Check(LiveSeal.HasHole(one + " " + three, twice, twice.Length), "the second of two equal sentences");
            Check(!LiveSeal.HasHole("", "", 0) && !LiveSeal.HasHole("a b c d e f g", "", 0) && LiveSeal.HasHole("", "a b c d e f", 11), "empty texts");
            // The same sentence said again behind the end of the typed text is no sign of a wrong end.
            string again = one + " " + two + " " + two.Replace("old", "cold");
            Check(!LiveSeal.HasHole(one + " " + two.Replace("old", "cold"), again, (one + " " + two).Length), "a sentence said again");
            // With a short stretch behind the hole its end is not found, and the words would be there twice.
            string near = one + " " + two + " please send everyone the report about the budget this week";
            Check(LiveSeal.HasHole(one + " please send everyone the report about the budget this week", near, (one + " " + two + " please").Length), "an end that is too early");
        }

        private static void CheckOffers(ReconcilePlan plan, string text, bool whole, string name)
        {
            Check(plan.Action == ReconcileAction.DivergedClipboardOnly && plan.ClipboardText == text && plan.WholeText == whole && plan.Backspaces == 0
                && plan.OverlayMessage == (whole ? LiveTypingMessages.WholeTextCopied : LiveTypingMessages.MissingPartCopied),
                name + " (" + plan.Action + ", '" + plan.ClipboardText + "', " + plan.OverlayMessage + ")");
        }

        private static void CheckAnchorPlan(ReconcilePlan plan, ReconcileAction action, int backspaces, string rest, string name)
        {
            Check(plan.Action == action && plan.Backspaces == backspaces && plan.PreservedEarlierWording
                && (action == ReconcileAction.PasteRemainder ? plan.PasteText : plan.TypeText) == rest
                && plan.ClipboardText == "", name + " (" + plan.Action + ", " + plan.Backspaces + ", '" + plan.TypeText + plan.PasteText + "')");
        }

        // Every typed text here differs from the final one far more than a plain tail fix may delete.
        private static void TestReconciliationSuffixAnchor()
        {
            const string typed = "It makes the least sense for us because it keeps the running cost down for every team and we can change";
            const string same = "It makes the most sense for us because it keeps the running cost down for every team and we can change";
            const string final = same + " our minds.";
            const ReconcileAction Clipboard = ReconcileAction.DivergedClipboardOnly;

            CheckAnchorPlan(LiveTypingReconciler.Plan(typed, same, false, true, false), ReconcileAction.ExactMatch, 0, "",
                "nothing is added when only an early word differs");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed, same + ".", false, true, false), ReconcileAction.TailPatch, 0, ".",
                "a missing final full stop is still added");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed, final.Replace("us because it", "us, because, it"), false, true, false),
                ReconcileAction.TailPatch, 0, " our minds.", "punctuation differences do not break the match");
            CheckAnchorPlan(LiveTypingReconciler.Plan("Honestly " + typed, final, false, true, false), ReconcileAction.TailPatch, 0,
                " our minds.", "a different first word still finds the end");

            string longRest = " our minds " + new string('x', 80);
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed, same + longRest, false, true, false), ReconcileAction.PasteRemainder, 0, longRest,
                "a long rest is pasted");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed, same + longRest, false, true, false, false, true), ReconcileAction.TailPatch, 0, longRest,
                "a verified caret allows the longer rest to be typed");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed, same + "\r\nour minds.", false, true, false), ReconcileAction.PasteRemainder, 0,
                "\r\nour minds.", "a line break in the rest is pasted, never typed");

            // One or two revised words at the very end, within the backspace cap.
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed + " hour", final, false, true, false), ReconcileAction.TailPatch, 5, " our minds.",
                "one revised last word is replaced");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed + " hour mine", final, false, true, false), ReconcileAction.TailPatch, 10, " our minds.",
                "two revised last words are replaced");
            CheckAdds(LiveTypingReconciler.Plan(typed + " hour mine too", final, false, true, false), " minds.", "three revised words are not deleted");
            CheckAdds(LiveTypingReconciler.Plan(typed + " hour", same + longRest, false, true, false), longRest.Substring(4),
                "nothing is deleted when the rest is too long to type, and a respelled last word is not repeated");
            string longWord = " " + new string('h', 29);
            CheckAdds(LiveTypingReconciler.Plan(typed + longWord, final, false, true, false), " our minds.", "30 unverified backspaces are refused");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed + longWord, final, false, true, false, false, true), ReconcileAction.TailPatch, 30,
                " our minds.", "30 verified backspaces are allowed");
            CheckAnchorPlan(LiveTypingReconciler.Plan(typed + " hour", final, false, true, false, false, true, 5), ReconcileAction.TailPatch, 5,
                " our minds.", "exactly the verified characters may be deleted");
            CheckAdds(LiveTypingReconciler.Plan(typed + " hour", final, false, true, false, false, true, 4), " minds.",
                "no more than the verified characters may be deleted");
            CheckAdds(LiveTypingReconciler.Plan(typed + " \uD83D\uDE00", final, false, true, false), " our minds.", "an emoji is never deleted");

            // The place behind the typed words, whatever was respelled on the way.
            CheckOffers(LiveTypingReconciler.Plan(typed + " our recog", same + " our recognition rate.", false, true, false, true), "nition rate.", false,
                "half a word is continued");
            CheckOffers(LiveTypingReconciler.Plan(typed + " all of the old plans now", same + " all of our own plans now and then.", false, true, false, true),
                " and then.", false, "words respelled before the last ones do not hide the end");
            CheckOffers(LiveTypingReconciler.Plan(typed + " files", same + " file names.", false, true, false, true), " names.", false,
                "a word that lost its ending is the same word");
            CheckOffers(LiveTypingReconciler.Plan(typed + " uh", same + " our plans.", false, true, false, true), " our plans.", false,
                "a word that may be new is never skipped");

            // Repeated phrases.
            CheckAnchorPlan(LiveTypingReconciler.Plan("I want to go home because wrongly it was getting late so then I want to go",
                "I want to go home because honestly it was getting dark so yeah I want to go now please", false, true, false),
                ReconcileAction.TailPatch, 0, " now please", "a phrase inside the aligned start is not used as the end");
            CheckAnchorPlan(LiveTypingReconciler.Plan("please tell everyone incorrectly I want to go there",
                "please tell everyone correctly I want to go there and then I want to go there tomorrow", false, true, false),
                ReconcileAction.TailPatch, 0, " and then I want to go there tomorrow", "a later repeat never swallows the words before it");
            CheckAnchorPlan(LiveTypingReconciler.Plan("first thing incorrectly we can do it now and after lunch we can do it",
                "first thing correctly we can do it now or after lunch we can do it again", false, true, false),
                ReconcileAction.TailPatch, 0, " again", "the last of two repeats matches the last typed words");
            CheckOffers(LiveTypingReconciler.Plan("please tell everyone incorrectly I want to go there",
                "please tell everyone one two three four five six seven I want to go there now", false, true, false),
                "please tell everyone one two three four five six seven I want to go there now", true,
                "many unspoken-for words before the match are never dropped silently");

            string middle = "";
            for (int i = 1; i <= 30; i++) middle += " w" + i;
            string repeatTyped = "bad" + middle + " we need to w31 w32 w33 we need to";
            string repeatFinal = "good" + middle + " we need to w31 w32 w33 we need two more";
            CheckAnchorPlan(LiveTypingReconciler.Plan(repeatTyped, repeatFinal, false, true, false), ReconcileAction.TailPatch, 3, " two more",
                "a long match before a revised last word beats a short repeat at the end");
            CheckAdds(LiveTypingReconciler.Plan(repeatTyped, repeatFinal, false, true, false, false, true, 2), " two more",
                "the short repeat is not used when the long match needs too many backspaces");

            CheckOffers(LiveTypingReconciler.Plan("completely different opening sentence over here can change",
                "nothing like the other text at all we can change it", false, true, false), "nothing like the other text at all we can change it", true, "two matching words do not make it the same text");
            CheckAdds(LiveTypingReconciler.Plan("a different opening sentence over here can change",
                "another opening sentence over there we can change it", false, true, false), " it", "but few changed words do not hide the end");
            CheckOffers(LiveTypingReconciler.Plan("completely different opening sentence over here can change",
                "nothing like the other text at all so it is here that we can change it", false, true, false),
                "nothing like the other text at all so it is here that we can change it", true, "two matching words elsewhere are not");
            CheckAnchorPlan(LiveTypingReconciler.Plan("completely different opening sentence here we can change",
                "nothing like the other text we can change it", false, true, false), ReconcileAction.TailPatch, 0, " it", "three matching words are enough");
            Check(LiveTypingReconciler.Plan("completely different opening sentence here can - change",
                "so nothing at all like the other text was can - change it", false, true, false).Action == Clipboard, "a lone dash is not a matching word");
            CheckAdds(LiveTypingReconciler.Plan(typed, final.Replace("us because", "us\nbecause"), false, true, false), " our minds.",
                "a line break inside the kept part stays as typed");

            CheckOffers(LiveTypingReconciler.Plan(typed, final, false, true, false, true), " our minds.", false, "diverged input still gets the clipboard only");
            CheckAdds(LiveTypingReconciler.Plan(typed, final, true, false, false), " our minds.", "lost focus hands on only the rest");
            Check(LiveTypingReconciler.Plan(typed, final, false, true, true).Action == ReconcileAction.RefusePassword, "a password field is still refused");

            int typedEnd, finalEnd;
            Check(LiveTypingReconciler.TryAlignSuffixAnchor("a b c d", "x b c d e", 0, 0, 24, out typedEnd, out finalEnd)
                && typedEnd == 7 && finalEnd == 7, "the anchor ends on the last typed word");
            Check(!LiveTypingReconciler.TryAlignSuffixAnchor("a b c d", "x b c d e", 3, 3, 24, out typedEnd, out finalEnd)
                && typedEnd == 0 && finalEnd == 0, "no matched word lies inside the aligned prefix");
            Check(!LiveTypingReconciler.TryAlignSuffixAnchor("", "a b c", 0, 0, 24, out typedEnd, out finalEnd)
                && !LiveTypingReconciler.TryAlignSuffixAnchor("a b c", "", 0, 0, 24, out typedEnd, out finalEnd), "empty text has no anchor");
        }

        private static UiaTextTailResult Element(int controlType)
        {
            UiaTextTailResult tail = new UiaTextTailResult(false, false, "", false, false, true);
            tail.ControlTypeId = controlType;
            tail.IsEnabledKnown = true;
            tail.IsEnabled = true;
            return tail;
        }

        private static void CheckEditable(UiaTextTailResult tail, LiveTargetEditableState expected, string name)
        {
            Check(LiveTypingGuard.EvaluateEditable(tail, "app.exe", "AppWindow") == expected, name);
            bool known;
            bool editable = LiveTypingGuard.EvaluateEditable(tail, "app.exe", "AppWindow", out known);
            Check(editable == (expected == LiveTargetEditableState.Editable) && known == (expected != LiveTargetEditableState.Unknown), name + " (known flag)");
        }

        private static void TestEvaluateEditable()
        {
            const LiveTargetEditableState Yes = LiveTargetEditableState.Editable, No = LiveTargetEditableState.NotEditable,
                Unknown = LiveTargetEditableState.Unknown;
            UiaTextTailResult timedOut = new UiaTextTailResult(false, false, "", true);
            foreach (string[] verified in new string[][] { new string[] { "notepad.exe", "Notepad" }, new string[] { "app.exe", "Edit" },
                new string[] { "app.exe", "RICHEDIT50W" }, new string[] { "notepad", "" } })
                Check(LiveTypingGuard.EvaluateEditable(timedOut, verified[0], verified[1]) == Yes, "verified class is editable even when UIA fails: " + verified[1]);

            CheckEditable(timedOut, Unknown, "a timed-out probe is unknown");
            CheckEditable(new UiaTextTailResult(), Unknown, "no probe is unknown");
            UiaTextTailResult unverified = Element(50000);
            unverified.IdentityVerified = false;
            CheckEditable(unverified, Unknown, "an unverified element is unknown");
            CheckEditable(Element(0), Unknown, "a verified element of unread type is unknown");

            foreach (int type in new int[] { 50003, 50004, 50030 }) CheckEditable(Element(type), Yes, "text control type " + type);
            // Button, Hyperlink, Image, ListItem, List, MenuItem, TabItem, TreeItem, Group, Window, Pane.
            foreach (int type in new int[] { 50000, 50005, 50006, 50007, 50008, 50011, 50019, 50024, 50026, 50032, 50033 })
                CheckEditable(Element(type), No, "non-text control type " + type);

            UiaTextTailResult element = Element(50033);
            element.Supported = true;
            CheckEditable(element, Yes, "a pane with a readable caret takes text");
            element = Element(50033);
            element.TextPatternPresent = true;
            CheckEditable(element, Yes, "a pane whose caret could not be read still has a text pattern");
            element = Element(50033);
            element.ValuePatternPresent = true;
            CheckEditable(element, Yes, "a writable value takes text");
            element = Element(50004);
            element.ValuePatternPresent = true;
            element.ValueIsReadOnly = true;
            element.Supported = true;
            CheckEditable(element, No, "a read-only field does not take text");
            element = Element(50004);
            element.Supported = true;
            element.IsEnabled = false;
            CheckEditable(element, No, "a disabled field does not take text");
            element.IsEnabledKnown = false;
            CheckEditable(element, Yes, "an unread enabled state does not block");
            element = Element(50004);
            element.IsPassword = true;
            CheckEditable(element, No, "a password field is refused");

            // The single probe behind Classify is handed on, with the decision filled in.
            PasteDecision inject = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "chrome.exe", ClassName = "Chrome_WidgetWin_1", TargetIntegrity = 0x2000, OwnIntegrity = 0x2000
            });
            LiveTypingTarget chrome = new LiveTypingTarget(new IntPtr(0x5301), new IntPtr(0x5302), inject, "chrome.exe", "Chrome_WidgetWin_1");
            int probes = 0;
            string runtimeId;
            UiaTextTailResult initial;
            try
            {
                ImeState.ProbeOverride = delegate { return false; };
                UiaPasswordCheck.TailProbeOverride = delegate { probes++; return Element(50000); };
                Check(LiveTargetClassifier.Classify(chrome, out runtimeId, out initial) == LiveTargetTier.TierB_Guarded && probes == 1
                    && runtimeId == "" && initial.ControlTypeId == 50000 && initial.EditableKnown && !initial.IsEditable, "a focused button is reported by the one probe");
                UiaPasswordCheck.TailProbeOverride = delegate { probes++; return new UiaTextTailResult(true, false, "x", false, false, true, "42.7"); };
                Check(LiveTargetClassifier.Classify(chrome, out runtimeId, out initial) == LiveTargetTier.TierA_Verified && probes == 2
                    && runtimeId == "42.7" && initial.Supported && initial.EditableKnown && initial.IsEditable, "a readable editor is reported as editable");
                ImeState.ProbeOverride = delegate { return true; };
                LiveTargetClassifier.Classify(chrome, out runtimeId, out initial);
                Check(probes == 2 && initial.TailText == "" && initial.ElementRuntimeId == "" && !initial.EditableKnown, "without a probe the answer is unknown");
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                ImeState.ProbeOverride = null;
            }
        }

        // Reads real controls of this process through UI Automation, so a wrong vtable slot shows up.
        // They are found by handle: nothing is shown and the focus does not move.
        private static void TestUiaElementTraits()
        {
            using (Form form = new Form())
            {
                TextBox edit = new TextBox(), readOnly = new TextBox(), disabled = new TextBox();
                Button button = new Button();
                readOnly.ReadOnly = true;
                disabled.Enabled = false;
                form.Controls.AddRange(new Control[] { edit, readOnly, disabled, button });
                IntPtr[] handles = { form.Handle, edit.Handle, readOnly.Handle, disabled.Handle, button.Handle };
                UiaTextTailResult[] read = new UiaTextTailResult[handles.Length];
                Exception failure = null;
                Thread reader = new Thread(delegate()
                {
                    try { for (int i = 1; i < handles.Length; i++) read[i] = ReadTraits(handles[i]); }
                    catch (Exception error) { failure = error; }
                });
                reader.SetApartmentState(ApartmentState.MTA);
                reader.IsBackground = true;
                reader.Start();
                Stopwatch elapsed = Stopwatch.StartNew();
                while (!reader.Join(5) && elapsed.ElapsedMilliseconds < 10000) Application.DoEvents();
                Check(!reader.IsAlive, "reading own controls through UIA finishes");
                Check(failure == null, "reading own controls through UIA: " + failure);
                CheckTraits(read[1], 50004, true, true, false, LiveTargetEditableState.Editable, "text box");
                CheckTraits(read[2], 50004, true, true, true, LiveTargetEditableState.NotEditable, "read-only text box");
                CheckTraits(read[3], 50004, false, true, false, LiveTargetEditableState.NotEditable, "disabled text box");
                CheckTraits(read[4], 50000, true, false, false, LiveTargetEditableState.NotEditable, "button");
            }
        }

        private static void CheckTraits(UiaTextTailResult read, int type, bool enabled, bool value, bool readOnly,
            LiveTargetEditableState expected, string name)
        {
            Check(read.ControlTypeId == type && read.IsEnabledKnown && read.IsEnabled == enabled && read.ValuePatternPresent == value
                && read.ValueIsReadOnly == readOnly, name + " traits (" + read.ControlTypeId + ", enabled " + read.IsEnabled + ", value "
                + read.ValuePatternPresent + ", read-only " + read.ValueIsReadOnly + ")");
            read.IdentityVerified = true;
            CheckEditable(read, expected, name);
        }

        private static UiaTextTailResult ReadTraits(IntPtr handle)
        {
            const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;
            Type check = typeof(UiaPasswordCheck);
            object uia = Activator.CreateInstance(check.GetNestedType("CUIAutomation", BindingFlags.NonPublic), true);
            object[] lookup = { handle, null };
            check.GetNestedType("IUIAutomation", BindingFlags.NonPublic).GetMethod("ElementFromHandle").Invoke(uia, lookup);
            Check(lookup[1] != null, "own control has a UIA element");
            return (UiaTextTailResult)check.GetMethod("ReadElementTraits", Private).Invoke(null, new object[] { lookup[1] });
        }

        private static void TestLiveTypingTailVerifiedUia()
        {
            Check(LiveTypingReconciler.MaxTailFixChars == 24 && LiveTypingReconciler.MaxDirectAppendChars == 64,
                "default reconciler caps stay backward compatible");
            string prefix = "prefix ";
            string old25 = new string('a', 25);
            string new25 = new string('b', 25);
            ReconcilePlan normal25 = LiveTypingReconciler.Plan(prefix + old25, prefix + new25, false, true, false, false);
            CheckAdds(normal25, " " + new25, "25 char fix falls back without UIA verification");
            ReconcilePlan verified25 = LiveTypingReconciler.Plan(prefix + old25, prefix + new25, false, true, false, false, true);
            Check(verified25.Action == ReconcileAction.TailPatch && verified25.Backspaces == 25 && verified25.TypeText == new25,
                "UIA verification widens tail patch to 25 chars");

            string old80 = new string('a', 80), new80 = new string('b', 80);
            ReconcilePlan verified80 = LiveTypingReconciler.Plan(prefix + old80, prefix + new80, false, true, false, false, true);
            Check(verified80.Action == ReconcileAction.TailPatch && verified80.Backspaces == 80 && verified80.TypeText == new80,
                "UIA verification allows 80 backspaces");
            ReconcilePlan verified81 = LiveTypingReconciler.Plan(prefix + new string('a', 81), prefix + new string('b', 81), false, true, false, false, true);
            CheckAdds(verified81, " " + new string('b', 81), "81 backspaces are never sent");

            string rem100 = new string('x', 100);
            ReconcilePlan normalLongRem = LiveTypingReconciler.Plan("hello abc", "hello " + rem100, false, true, false, false);
            CheckAdds(normalLongRem, " " + rem100, "long remainder with backspaces falls back without UIA");
            ReconcilePlan verifiedLongRem = LiveTypingReconciler.Plan("hello abc", "hello " + rem100, false, true, false, false, true);
            Check(verifiedLongRem.Action == ReconcileAction.TailPatch && verifiedLongRem.Backspaces == 3 && verifiedLongRem.TypeText == rem100,
                "UIA verification allows a 100-char replacement remainder");
            ReconcilePlan verified161 = LiveTypingReconciler.Plan("hello abc", "hello " + new string('x', 161), false, true, false, false, true);
            CheckAdds(verified161, " " + new string('x', 161), "nothing is deleted before a 161-char remainder");

            // Q2: verifiedTailChars caps destructive backspaces to exactly what UIA verified.
            bool verified;
            bool tailDiverged;
            bool capDiverged;
            int verifiedChars;
            string typed60 = new string('a', 60);
            UiaTextTailResult tail16 = new UiaTextTailResult(true, false, typed60.Substring(44), false, false, true);
            LiveTypingReconciler.VerifyUiaTail(typed60, tail16, out verified, out tailDiverged, out verifiedChars);
            Check(verified && !tailDiverged && verifiedChars == 16, "VerifyUiaTail returns the 16 verified chars");
            LiveTypingReconciler.VerifyUiaTail(tail16, typed60, out tailDiverged, out verifiedChars);
            Check(!tailDiverged && verifiedChars == 16, "tail-first VerifyUiaTail overload returns verified count");
            ReconcilePlan capped24 = LiveTypingReconciler.Plan(typed60,
                typed60.Substring(0, 36) + new string('b', 24), false, true, false, false, true, 16);
            Check(capped24.Action == ReconcileAction.ExactMatch && capped24.Backspaces == 0, "16 verified chars refuse a 24-char backspace");
            ReconcilePlan capped48 = LiveTypingReconciler.Plan(typed60,
                typed60.Substring(0, 12) + new string('b', 48), false, true, false, false, true, 16);
            CheckAdds(capped48, " " + typed60.Substring(0, 12) + new string('b', 48),
                "16 verified chars refuse a 48-char backspace");
            ReconcilePlan allowed16 = LiveTypingReconciler.Plan(typed60,
                typed60.Substring(0, 44) + new string('b', 16), false, true, false, false, true, 16);
            Check(allowed16.Action == ReconcileAction.TailPatch && allowed16.Backspaces == 16,
                "16 verified chars allow at most a 16-char backspace");
            ReconcilePlan cappedZero = LiveTypingReconciler.Plan(typed60,
                typed60.Substring(0, 44) + new string('b', 16), false, true, false, false, true, 0);
            Check(cappedZero.Action == ReconcileAction.ExactMatch && cappedZero.Backspaces == 0, "zero verified chars refuse any backspace");
            LiveSpeculativePatcher cappedPatcher = new LiveSpeculativePatcher("", typed60);
            LivePatchPlan capPlan = cappedPatcher.PlanUpdate(typed60.Substring(0, 36) + new string('b', 24), "",
                LiveTargetTier.TierA_Verified, true, out capDiverged, 16);
            Check(capDiverged && capPlan.IsNoOp, "verifiedTailChars refuses a 24-char Tier A backspace");
            capPlan = cappedPatcher.PlanUpdate(typed60.Substring(0, 12) + new string('b', 48), "",
                LiveTargetTier.TierA_Verified, true, out capDiverged, 16);
            Check(capDiverged && capPlan.IsNoOp, "verifiedTailChars refuses a 48-char Tier A backspace");
            capPlan = cappedPatcher.PlanUpdate(typed60.Substring(0, 44) + new string('b', 16), "",
                LiveTargetTier.TierA_Verified, true, out capDiverged, 16);
            Check(!capDiverged && capPlan.Backspaces == 16 && capPlan.InsertText == new string('b', 16),
                "verifiedTailChars allows a matching 16-char Tier A backspace");

            string append100 = " " + rem100;
            ReconcilePlan normalAppend = LiveTypingReconciler.Plan("hello", "hello" + append100, false, true, false, false);
            Check(normalAppend.Action == ReconcileAction.PasteRemainder, "long pure append uses paste path without UIA");
            ReconcilePlan verifiedAppend = LiveTypingReconciler.Plan("hello", "hello" + append100, false, true, false, false, true);
            Check(verifiedAppend.Action == ReconcileAction.TailPatch && verifiedAppend.Backspaces == 0 && verifiedAppend.TypeText == append100,
                "UIA verification allows 101-char direct append");
            string append160 = " " + new string('x', 159);
            ReconcilePlan verifiedAppend160 = LiveTypingReconciler.Plan("hello", "hello" + append160, false, true, false, false, true);
            Check(verifiedAppend160.Action == ReconcileAction.TailPatch && verifiedAppend160.Backspaces == 0 && verifiedAppend160.TypeText == append160,
                "160-char append boundary is a tail patch");
            ReconcilePlan verifiedAppend161 = LiveTypingReconciler.Plan("hello", "hello " + new string('x', 160), false, true, false, false, true);
            Check(verifiedAppend161.Action == ReconcileAction.PasteRemainder, "161-char pure append uses paste path");
        }

        private static void TestUiaTailCacheAndIme()
        {
            long fakeNow = 1000;
            int probes = 0;
            UiaPasswordCheck.ResetCacheForTests();
            UiaPasswordCheck.ClockOverride = delegate { return fakeNow; };
            UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f) { probes++; return PasswordCheckResult.NotPassword; };
            IntPtr pw = new IntPtr(0x3101), pf = new IntPtr(0x4101);
            try
            {
                Check(UiaPasswordCheck.CheckForeground(pw, pf, false, UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.TakeBurstCacheMilliseconds) == PasswordCheckResult.NotPassword && probes == 1,
                    "fresh 5-arg password check runs the probe");
                fakeNow += 1000;
                Check(UiaPasswordCheck.CheckForeground(pw, pf, true, UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.TakeBurstCacheMilliseconds) == PasswordCheckResult.NotPassword && probes == 1,
                    "take burst cache holds for 5 s");
                fakeNow += 3999;
                Check(UiaPasswordCheck.CheckForeground(pw, pf, true, UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.TakeBurstCacheMilliseconds) == PasswordCheckResult.NotPassword && probes == 1,
                    "take burst cache still valid at 4.999 s");
                fakeNow += 2;
                Check(UiaPasswordCheck.CheckForeground(pw, pf, true, UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.TakeBurstCacheMilliseconds) == PasswordCheckResult.NotPassword && probes == 2,
                    "take burst cache expires after 5 s");
                UiaPasswordCheck.ResetCacheForTests();
                probes = 0;
                Check(UiaPasswordCheck.CheckForeground(pw, pf, false) == PasswordCheckResult.NotPassword && probes == 1, "fresh 4-arg check");
                fakeNow += 200;
                Check(UiaPasswordCheck.CheckForeground(pw, pf, true) == PasswordCheckResult.NotPassword && probes == 1,
                    "4-arg default cache still uses 250 ms");
                fakeNow += 100;
                Check(UiaPasswordCheck.CheckForeground(pw, pf, true) == PasswordCheckResult.NotPassword && probes == 2,
                    "4-arg default cache expires after 250 ms");
            }
            finally
            {
                UiaPasswordCheck.ProbeOverride = null;
                UiaPasswordCheck.ClockOverride = null;
                UiaPasswordCheck.ResetCacheForTests();
            }

            int lastMax = 0;
            try
            {
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr tw, IntPtr tf, int maxChars)
                {
                    lastMax = maxChars;
                    return new UiaTextTailResult(true, false, "tail", false);
                };
                UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x5001), new IntPtr(0x5002), 12, 100);
                Check(tail.Supported && !tail.HasSelection && tail.TailText == "tail" && !tail.TimedOut && lastMax == 12,
                    "tail probe returns caret tail through seam");

                UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(true, true, "", false); };
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x5001), new IntPtr(0x5002), 8, 100);
                Check(tail.Supported && tail.HasSelection && !tail.TimedOut && tail.TailText == "", "selection flag is surfaced");

                UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(false, false, "", false); };
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x5001), new IntPtr(0x5002), 8, 100);
                Check(!tail.Supported && !tail.TimedOut, "unsupported TextPattern is surfaced");

                UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(true, false, "x", false); };
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(IntPtr.Zero, IntPtr.Zero, 8, 100);
                Check(!tail.Supported && !tail.TimedOut, "zero window returns unsupported without probing");
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x5001), IntPtr.Zero, 0, 100);
                Check(!tail.Supported, "non-positive maxChars returns unsupported");

                ManualResetEvent release = new ManualResetEvent(false);
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr tw, IntPtr tf, int maxChars)
                {
                    release.WaitOne(2000);
                    return new UiaTextTailResult(true, false, "late", false);
                };
                Stopwatch sw = Stopwatch.StartNew();
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x5001), new IntPtr(0x5002), 16, 60);
                sw.Stop();
                Check(tail.TimedOut && !tail.Supported && tail.TailText == "", "hung tail probe returns TimedOut");
                Check(sw.ElapsedMilliseconds >= 40 && sw.ElapsedMilliseconds < 800,
                    "tail probe is bounded by timeout (" + sw.ElapsedMilliseconds + " ms)");
                release.Set();
                Thread.Sleep(30);
                release.Dispose();
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                UiaPasswordCheck.ClockOverride = null;
                UiaPasswordCheck.ResetCacheForTests();
            }

            try
            {
                ImeState.ProbeOverride = delegate(IntPtr hwnd) { return hwnd == new IntPtr(0x7001); };
                Check(ImeState.IsComposing(new IntPtr(0x7001)) && !ImeState.IsComposing(new IntPtr(0x7002)),
                    "IME composing seam reports per-window state");
                Check(!ImeState.IsComposing(IntPtr.Zero), "zero hwnd is never composing");
                ImeState.IsComposingOverride = delegate { return true; };
                Check(ImeState.IsComposing(new IntPtr(0x7003)), "IME alias seam works");
                ImeState.ProbeOverride = null;
                Check(!ImeState.IsComposing(new IntPtr(0x7003)), "IME reset defaults cleanly");
            }
            finally
            {
                ImeState.ProbeOverride = null;
            }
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

            // A password check that is too slow is asked again, within the same second.
            d = new TailPatchDelivery();
            calls = 0;
            TailPatchSender slow = delegate(out string msg) { msg = null; return ++calls < 3 ? LiveSendResult.UiaTimeout : LiveSendResult.Sent; };
            Check(d.Attempt(0, slow, out res, out error) == TailPatchProgress.WaitingForKeys && d.Attempt(150, slow, out res, out error) == TailPatchProgress.WaitingForKeys
                && d.Attempt(300, slow, out res, out error) == TailPatchProgress.Sent, "a slow password check delays the tail patch only");

            // Other failures stop immediately without retrying.
            foreach (LiveSendResult fatal in new[] { LiveSendResult.FocusLost, LiveSendResult.PasswordField, LiveSendResult.InputFailed })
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

        private static void TestUiaEditorContinuity()
        {
            const string editorId = "42,7";
            UiaTextTailResult verifiedTail = new UiaTextTailResult(true, false, "draft", false, false, true, editorId);
            bool verified, diverged;
            int chars;
            LiveTypingReconciler.VerifyUiaTail("draft", verifiedTail, editorId, out verified, out diverged, out chars);
            Check(verified && !diverged && chars == 5, "the same logical editor can verify the typed tail");
            LiveTypingReconciler.VerifyUiaTail("draft", verifiedTail, "42,8", out verified, out diverged, out chars);
            Check(!verified && diverged && chars == 0, "identical text in a different logical editor still diverges");
            UiaTextTailResult missingId = new UiaTextTailResult(true, false, "draft", false, false, true, null);
            LiveTypingReconciler.VerifyUiaTail("draft", missingId, editorId, out verified, out diverged, out chars);
            Check(!verified && diverged && chars == 0 && missingId.ElementRuntimeId == "", "a missing known runtime ID fails closed");
            LiveTypingReconciler.VerifyUiaTail("draft", missingId, null, out verified, out diverged, out chars);
            Check(verified && !diverged && chars == 5, "takes started without a runtime ID retain suffix verification");

            int singleReads = 0;
            Func<UiaTextTailResult> read = delegate { singleReads++; return verifiedTail; };
            Check(!UiaPasswordCheck.ReadTailForSelectionCount(0, 0, true, editorId, read).Supported
                && !UiaPasswordCheck.ReadTailForSelectionCount(0, -1, true, editorId, read).Supported
                && !UiaPasswordCheck.ReadTailForSelectionCount(-1, 1, true, editorId, read).Supported,
                "failed length reads and missing caret ranges are unsupported");
            UiaTextTailResult multiple = UiaPasswordCheck.ReadTailForSelectionCount(0, 2, true, editorId, read);
            Check(multiple.Supported && multiple.HasSelection && multiple.IdentityVerified
                && multiple.ElementRuntimeId == editorId && multiple.TailText == "" && singleReads == 0,
                "multiple selections never read the first selection as a caret");
            Check(UiaPasswordCheck.ReadTailForSelectionCount(0, 1, true, editorId, read).TailText == "draft" && singleReads == 1,
                "one selection delegates to the caret range reader");

            LiveTypingTarget chrome = new LiveTypingTarget(new IntPtr(0x5101), new IntPtr(0x5102), null,
                "chrome.exe", "Chrome_WidgetWin_1");
            LiveTypingTarget withIdentity = new LiveTypingTarget(chrome.WindowHandle, chrome.FocusHandle, chrome.Decision,
                chrome.ProcessName, chrome.ClassName, editorId);
            Check(chrome.EditorRuntimeId == null && withIdentity.EditorRuntimeId == editorId, "target can retain a take's logical editor ID");
            try
            {
                ImeState.ProbeOverride = delegate { return false; };
                UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(true, false, "", false, false, false, editorId); };
                string captured;
                Check(LiveTargetClassifier.Classify(chrome, out captured) == LiveTargetTier.TierB_Guarded && captured == "",
                    "unverified browser read cannot upgrade the target or supply an initial editor ID");
                UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(true, false, "", false, true, true, editorId); };
                Check(LiveTargetClassifier.Classify(chrome, out captured) == LiveTargetTier.TierB_Guarded && captured == "",
                    "password read cannot upgrade the target");
                int reads = 0;
                UiaPasswordCheck.TailProbeOverride = delegate { reads++; return verifiedTail; };
                Check(LiveTargetClassifier.Classify(chrome, out captured) == LiveTargetTier.TierA_Verified
                    && captured == editorId && reads == 1, "verified target tier and ID come from one tail read");
            }
            finally
            {
                ImeState.ProbeOverride = null;
                UiaPasswordCheck.TailProbeOverride = null;
            }
        }

        private static void TestUiaSeparateWorkersAndTailResolution()
        {
            IntPtr w1 = new IntPtr(0x5101), f1 = new IntPtr(0x5102);
            IntPtr w2 = new IntPtr(0x5201), f2 = new IntPtr(0x5202);

            // Finding #8: a hung tail probe does not block or poison password checks.
            ManualResetEvent tailStarted = new ManualResetEvent(false);
            ManualResetEvent releaseTail = new ManualResetEvent(false);
            UiaTextTailResult tailResult = new UiaTextTailResult();
            UiaPasswordCheck.ResetCacheForTests();
            try
            {
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr w, IntPtr f, int maxChars)
                {
                    tailStarted.Set();
                    releaseTail.WaitOne(3000);
                    return new UiaTextTailResult(true, false, "tail", false);
                };
                Thread tailCaller = new Thread(delegate()
                {
                    tailResult = UiaPasswordCheck.TryReadTailBeforeCaret(w1, f1, 12, 1500);
                });
                tailCaller.IsBackground = true;
                tailCaller.Start();
                Check(tailStarted.WaitOne(1500), "tail worker entered its hung probe");

                Check(UiaPasswordCheck.IsUiaTailBusy, "active tail read marks UIA busy");
                Stopwatch backgroundWait = Stopwatch.StartNew();
                UiaTextTailResult yielded = UiaPasswordCheck.TryReadTailBeforeCaret(w2, f2, 12, 1000, true);
                Check(yielded.TimedOut && !yielded.Supported && backgroundWait.ElapsedMilliseconds < 500,
                    "low priority tail read yields immediately while live UIA is busy");

                int probes = 0;
                UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f) { probes++; return PasswordCheckResult.NotPassword; };
                Stopwatch sw = Stopwatch.StartNew();
                PasswordCheckResult pwd = UiaPasswordCheck.CheckForeground(w2, f2, false, 500, UiaPasswordCheck.TakeBurstCacheMilliseconds);
                sw.Stop();
                Check(pwd == PasswordCheckResult.NotPassword && probes == 1 && sw.ElapsedMilliseconds < 400,
                    "hung tail probe does not make password check Unknown or slow");
                pwd = UiaPasswordCheck.CheckForeground(w2, f2, true, 500, UiaPasswordCheck.TakeBurstCacheMilliseconds);
                Check(pwd == PasswordCheckResult.NotPassword && probes == 1,
                    "password cache works normally while tail worker is busy");

                releaseTail.Set();
                Check(tailCaller.Join(1500), "tail caller finishes after release");
                Check(tailResult.Supported && !tailResult.TimedOut && tailResult.TailText == "tail",
                    "tail result returned independently");
                Check(!UiaPasswordCheck.IsUiaTailBusy, "finished tail read clears UIA busy state");
                UiaTextTailResult idle = UiaPasswordCheck.TryReadTailBeforeCaret(w2, f2, 12, 500, true);
                Check(idle.Supported && !idle.TimedOut, "low priority tail read can use an idle worker");
            }
            finally
            {
                releaseTail.Set();
                UiaPasswordCheck.TailProbeOverride = null;
                UiaPasswordCheck.ProbeOverride = null;
                UiaPasswordCheck.ResetCacheForTests();
            }

            // Finding #8 reverse: a hung password probe does not block a tail read.
            ManualResetEvent pwdStarted = new ManualResetEvent(false);
            ManualResetEvent releasePwd = new ManualResetEvent(false);
            PasswordCheckResult hungPwd = PasswordCheckResult.NotPassword;
            try
            {
                UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f)
                {
                    pwdStarted.Set();
                    releasePwd.WaitOne(3000);
                    return PasswordCheckResult.NotPassword;
                };
                UiaPasswordCheck.ResetCacheForTests();
                Thread pwdCaller = new Thread(delegate()
                {
                    hungPwd = UiaPasswordCheck.CheckForeground(w1, f1, false, 1500, UiaPasswordCheck.LiveBurstCacheMilliseconds);
                });
                pwdCaller.IsBackground = true;
                pwdCaller.Start();
                Check(pwdStarted.WaitOne(1500), "password worker entered its hung probe");
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr w, IntPtr f, int maxChars)
                {
                    return new UiaTextTailResult(true, false, "ok tail", false);
                };
                Stopwatch sw = Stopwatch.StartNew();
                UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(w2, f2, 8, 500);
                sw.Stop();
                Check(tail.Supported && tail.TailText == "ok tail" && sw.ElapsedMilliseconds < 400,
                    "hung password probe does not block a tail read");
                // A new take begins while this question of the last one is still open: its answer may be about another box.
                UiaPasswordCheck.ForgetTakeAnswers();
                releasePwd.Set();
                Check(pwdCaller.Join(1500), "password caller finishes after release");
                Check(hungPwd == PasswordCheckResult.NotPassword, "password result returned independently");
                int asked = 0;
                UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f) { asked++; return PasswordCheckResult.IsPassword; };
                for (int i = 0; i < 20; i++)
                {
                    Check(!UiaPasswordCheck.HasTakeAnswer(w1, f1), "an answer from before the take does not count");
                    Thread.Sleep(5);
                }
                Check(asked == 1, "the box is asked again, but not all the time (" + asked + ")");
                UiaPasswordCheck.ProbeOverride = delegate(IntPtr w, IntPtr f) { return PasswordCheckResult.NotPassword; };
                Stopwatch later = Stopwatch.StartNew();
                while (!UiaPasswordCheck.HasTakeAnswer(w1, f1) && later.ElapsedMilliseconds < 3000) Thread.Sleep(20);
                Check(UiaPasswordCheck.HasTakeAnswer(w1, f1), "an answer from this take does");
            }
            finally
            {
                releasePwd.Set();
                UiaPasswordCheck.ProbeOverride = null;
                UiaPasswordCheck.TailProbeOverride = null;
                UiaPasswordCheck.ResetCacheForTests();
            }

            // Finding #9: focused element lookup runs first and must match the target window.
            List<string> calls = new List<string>();
            bool released = false;
            string element = UiaPasswordCheck.ResolveTailElement<string>(
                delegate { calls.Add("focused"); return "focused-element"; },
                delegate(IntPtr h) { calls.Add(h == f1 ? "focus-handle" : "window-handle"); return "handle-element"; },
                w1, f1,
                delegate(string e) { return e == "focused-element"; },
                delegate(string e) { released = true; });
            Check(element == "focused-element" && !released && calls.Count == 1 && calls[0] == "focused",
                "tail lookup uses the matching focused element first without handle fallback");

            calls.Clear();
            released = false;
            bool identityVerified = false;
            element = UiaPasswordCheck.ResolveTailElement<string>(
                delegate { calls.Add("focused"); return "other-window"; },
                delegate(IntPtr h) { calls.Add(h == f1 ? "focus-handle" : "window-handle"); return h == w1 ? "window-element" : null; },
                w1, f1,
                delegate(string e) { return false; },
                delegate(string e) { released = true; },
                out identityVerified);
            Check(released && element == null && calls.Count == 1 && calls[0] == "focused" && !identityVerified,
                "mismatched focused element is rejected without handle fallback");

            calls.Clear();
            released = false;
            identityVerified = false;
            element = UiaPasswordCheck.ResolveTailElement<string>(
                delegate { calls.Add("focused"); return "focused-element"; },
                delegate(IntPtr h) { calls.Add("handle-fallback"); return "handle-element"; },
                w1, f1,
                delegate(string e) { throw new InvalidOperationException("identity check failed"); },
                delegate(string e) { released = true; },
                out identityVerified);
            Check(released && element == null && calls.Count == 1 && !identityVerified,
                "identity-check exception is rejected, not accepted as a match");

            calls.Clear();
            released = false;
            identityVerified = false;
            element = UiaPasswordCheck.ResolveTailElement<string>(
                delegate { calls.Add("focused"); return null; },
                delegate(IntPtr h) { calls.Add(h == f1 ? "focus-handle" : "window-handle"); return h == f1 ? "focus-element" : null; },
                w1, f1,
                delegate(string e) { return true; },
                delegate(string e) { released = true; },
                out identityVerified);
            Check(element == "focus-element" && !released && identityVerified
                && calls.Count == 2 && calls[0] == "focused" && calls[1] == "focus-handle",
                "null focused element falls back to ElementFromHandle(focus) and verifies child focus identity");

            calls.Clear();
            released = false;
            identityVerified = true;
            element = UiaPasswordCheck.ResolveTailElement<string>(
                delegate { calls.Add("focused"); return null; },
                delegate(IntPtr h) { calls.Add(h == f1 ? "focus-handle" : "window-handle"); return h == w1 ? "window-element" : null; },
                w1, w1,
                delegate(string e) { return true; },
                delegate(string e) { released = true; },
                out identityVerified);
            Check(element == "window-element" && !released && !identityVerified
                && calls.Count == 2 && calls[0] == "focused" && calls[1] == "window-handle",
                "top-level window handle fallback never verifies logical editor identity");

            Check(UiaPasswordCheck.ProcessMatchesWindow(123, 123), "matching process ids are accepted");
            Check(!UiaPasswordCheck.ProcessMatchesWindow(123, 124), "different process ids are rejected");
            Check(UiaPasswordCheck.ProcessMatchesWindow(0, 124) && UiaPasswordCheck.ProcessMatchesWindow(123, 0),
                "unavailable process ids are not treated as a mismatch");

            // Q4: password flag blocks extraction and verification.
            UiaTextTailResult plainTail = new UiaTextTailResult(true, false, "tail", false);
            Check(!plainTail.IsPassword && !plainTail.IdentityVerified, "tail result flags default false");
            UiaTextTailResult passwordTail = new UiaTextTailResult(true, false, "secret text", false, true, true);
            bool passwordVerified, passwordDiverged;
            LiveTypingReconciler.VerifyUiaTail("secret text", passwordTail, out passwordVerified, out passwordDiverged);
            Check(!passwordVerified && !passwordDiverged, "password-flagged tail is refused without authorizing verification");
            try
            {
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr w, IntPtr f, int maxChars)
                {
                    return new UiaTextTailResult(true, false, "secret text", false, true, true);
                };
                UiaTextTailResult blocked = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x6301), new IntPtr(0x6302), 16, 200);
                Check(blocked.IsPassword && !blocked.Supported && blocked.TailText == "",
                    "password-flagged tail never exposes text to callers");
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
            }
        }

        private static void TestWindowTitleAndExtendedTail()
        {
            try
            {
                UiaPasswordCheck.WindowTitleOverride = null;
                Check(UiaPasswordCheck.GetWindowTitleSafe(IntPtr.Zero) == "", "zero window title is empty");
                UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { return "  Project - Editor  "; };
                Check(UiaPasswordCheck.GetWindowTitleSafe(new IntPtr(0x6001)) == "  Project - Editor  ",
                    "window title seam returns the title");
                UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { return new string('T', 400); };
                string boundedTitle = UiaPasswordCheck.GetWindowTitleSafe(new IntPtr(0x6001));
                Check(boundedTitle.Length == 256 && boundedTitle[0] == 'T', "window title is bounded to 256 chars");
                UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { throw new InvalidOperationException("boom"); };
                Check(UiaPasswordCheck.GetWindowTitleSafe(new IntPtr(0x6001)) == "", "window title read never throws");
            }
            finally
            {
                UiaPasswordCheck.WindowTitleOverride = null;
            }

            using (Form form = new Form())
            {
                form.Text = "MicLevelMeter.cs - Test";
                IntPtr handle = form.Handle;
                Check(UiaPasswordCheck.GetWindowTitleSafe(handle) == "MicLevelMeter.cs - Test",
                    "window title reads a real window handle");
            }

            int lastMax = 0;
            try
            {
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr w, IntPtr f, int maxChars)
                {
                    lastMax = maxChars;
                    return new UiaTextTailResult(true, false, new string('x', maxChars), false);
                };
                UiaTextTailResult tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x6101), new IntPtr(0x6102), 512, 500);
                Check(tail.Supported && !tail.TimedOut && tail.TailText.Length == 512 && lastMax == 512,
                    "tail read supports 512 chars");
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x6101), new IntPtr(0x6102), 2000, 500);
                Check(lastMax == 512 && tail.TailText.Length == 512, "tail max is clamped to 512 chars");

                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr w, IntPtr f, int maxChars)
                {
                    return new UiaTextTailResult(true, false, new string('y', 20), false);
                };
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x6101), new IntPtr(0x6102), 8, 500);
                Check(tail.TailText.Length == 8, "tail result is truncated to the requested max");
                tail = UiaPasswordCheck.TryReadTailBeforeCaret(new IntPtr(0x6101), new IntPtr(0x6102), 0, 500);
                Check(!tail.Supported && !tail.TimedOut, "non-positive tail max stays unsupported");
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
            }
        }

        private static void TestLiveSendTargetRecheck()
        {
            IntPtr win = new IntPtr(0x8101), focus = new IntPtr(0x8102);
            PasteDecision inject = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000
            });
            LiveTypingTarget target = new LiveTypingTarget(win, focus, inject, "notepad.exe", "Notepad");
            int sendCalls = 0;
            try
            {
                UnicodeTextInjector.SendInputOverride = delegate(int count)
                {
                    sendCalls++;
                    return (uint)count;
                };
                string error;
                bool partialInsert;

                // Focus changes between CheckTargetLive and the pre-SendInput re-check.
                int focusCalls = 0;
                UnicodeTextInjector.ForegroundWindowOverride = delegate { return win; };
                UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window)
                {
                    focusCalls++;
                    return focusCalls <= 1 ? focus : new IntPtr(0x8103);
                };
                LiveSendResult result = UnicodeTextInjector.TrySendGuarded(target, 2, "hi", false, out partialInsert, out error);
                Check(result == LiveSendResult.TargetChanged && !partialInsert && !String.IsNullOrEmpty(error) && sendCalls == 0,
                    "focus change right after UIA check aborts before SendInput");

                // Foreground window changes between CheckTargetLive and the pre-SendInput re-check.
                int foregroundCalls = 0;
                UnicodeTextInjector.ForegroundWindowOverride = delegate
                {
                    foregroundCalls++;
                    return foregroundCalls <= 1 ? win : new IntPtr(0x8104);
                };
                UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window) { return focus; };
                result = UnicodeTextInjector.TrySendGuarded(target, 2, "hi", false, out partialInsert, out error);
                Check(result == LiveSendResult.TargetChanged && !partialInsert && !String.IsNullOrEmpty(error) && sendCalls == 0,
                    "foreground change right after UIA check aborts before SendInput");

                // Focus changes at the last abort check immediately before native SendInput.
                focusCalls = 0;
                UnicodeTextInjector.ForegroundWindowOverride = delegate { return win; };
                UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window)
                {
                    focusCalls++;
                    return focusCalls <= 2 ? focus : new IntPtr(0x8103);
                };
                result = UnicodeTextInjector.TrySendGuarded(target, 2, "hi", false, out partialInsert, out error);
                Check(result == LiveSendResult.TargetChanged && !partialInsert && !String.IsNullOrEmpty(error) && sendCalls == 0,
                    "focus change inside pre-SendInput abort check returns TargetChanged");

                // Matching target still proceeds through the guarded send.
                UnicodeTextInjector.ForegroundWindowOverride = delegate { return win; };
                UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window) { return focus; };
                result = UnicodeTextInjector.TrySendGuarded(target, 1, "ok", false, out partialInsert, out error);
                Check(result == LiveSendResult.Sent && !partialInsert && error == null && sendCalls == 1,
                    "unchanged target sends once through the guarded path");
            }
            finally
            {
                UnicodeTextInjector.ForegroundWindowOverride = null;
                UnicodeTextInjector.FocusOfOverride = null;
                UnicodeTextInjector.SendInputOverride = null;
            }
        }

        // Windows 11 Notepad's edit box gets messages instead of SendInput, after the same checks.
        private static void TestNotepadTyping()
        {
            IntPtr win = new IntPtr(0x8101), box = new IntPtr(0x8102);
            PasteDecision inject = AutoPaste.Decide(new PasteTargetInfo
            {
                HasWindow = true, ProcessName = "notepad.exe", ClassName = "Notepad",
                TargetIntegrity = 0x2000, OwnIntegrity = 0x2000
            });
            LiveTypingTarget target = new LiveTypingTarget(win, box, inject, "notepad.exe", "Notepad");
            string content = "one tow", className = "RichEditD2DPT", error;
            int from = 7, to = 7, keys = 0;
            uint failing = 0;
            IntPtr focus = box;
            bool partial = false, abort = false;
            List<uint> messages = new List<uint>();
            Action afterRead = null, afterSelect = null;
            Action<string> whileFailing = null;
            try
            {
                UnicodeTextInjector.SendInputOverride = delegate(int count) { keys++; return (uint)count; };
                UnicodeTextInjector.ModifierHeldOverride = delegate { return false; };
                UnicodeTextInjector.ForegroundWindowOverride = delegate { return win; };
                UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window) { return focus; };
                NotepadTyping.ClassNameOverride = delegate(IntPtr window) { return window == box ? className : ""; };
                NotepadTyping.SenderOverride = delegate(IntPtr window, uint message, ref int start, ref int end, string text)
                {
                    Check(window == box, "only the focused box gets messages");
                    messages.Add(message);
                    if (message == failing && !(message == NotepadTyping.EmSetSel && start < 0))
                    {
                        if (message == NotepadTyping.EmReplaceSel && whileFailing != null) whileFailing(text);
                        return false;
                    }
                    if (message == NotepadTyping.EmGetSel)
                    {
                        start = from;
                        end = to;
                        if (afterRead != null) afterRead();
                    }
                    else if (message == NotepadTyping.EmSetSel && start < 0) from = to;
                    else if (message == NotepadTyping.EmSetSel)
                    {
                        from = start;
                        to = end;
                        if (afterSelect != null) afterSelect();
                    }
                    else
                    {
                        content = content.Substring(0, from) + text + content.Substring(to);
                        from = to = from + text.Length;
                    }
                    return true;
                };
                Func<int, string, LiveSendResult> send = delegate(int backspaces, string text)
                {
                    messages.Clear();
                    return UnicodeTextInjector.TrySendGuarded(target, backspaces, text, false, out partial, out error, delegate { return abort; });
                };

                Check(send(2, "wo \u201Cthr\u00EBe\u201D \uD83D\uDE00\r\n") == LiveSendResult.Sent && content == "one two \u201Cthr\u00EBe\u201D \uD83D\uDE00" && from == content.Length,
                    "Notepad: the last characters are replaced, without line breaks");
                Check(send(0, "!") == LiveSendResult.Sent && content.EndsWith("\uD83D\uDE00!", StringComparison.Ordinal) && messages.Count == 2, "Notepad: text is added at the caret");
                Check(send(1, "") == LiveSendResult.Sent && content.EndsWith("\uDE00", StringComparison.Ordinal), "Notepad: backspaces alone");
                string before = content;

                from = 0;
                Check(send(1, "x") == LiveSendResult.InputFailed && messages.Count == 1, "Notepad: a selection is not replaced by backspaces");
                from = to = 2;
                Check(send(3, "x") == LiveSendResult.InputFailed && messages.Count == 1, "Notepad: never more than what is before the caret");
                from = to = content.Length;
                foreach (uint message in new[] { NotepadTyping.EmGetSel, NotepadTyping.EmSetSel, NotepadTyping.EmReplaceSel })
                {
                    failing = message;
                    from = to = content.Length;
                    Check(send(2, "x") == LiveSendResult.InputFailed && !partial && content == before, "Notepad: a message that fails changes nothing");
                    Check(from == content.Length && to == from, "Notepad: no selection is left behind");
                }

                // The selection is not answered in time but happens all the same, and is taken back only later.
                failing = NotepadTyping.EmSetSel;
                from = to = content.Length;
                Check(send(2, "x") == LiveSendResult.InputFailed, "Notepad: the selection timed out");
                failing = 0;
                from = content.Length - 2;
                Check(send(0, " more") == LiveSendResult.InputFailed && content == before && from == to, "Notepad: a try that only adds text does not replace it");
                Check(send(0, " more") == LiveSendResult.Sent && content == before + " more", "Notepad: the next one adds the text");
                Check(send(5, "") == LiveSendResult.Sent && content == before, "Notepad: and it goes again");
                from = content.Length - 1;
                Check(send(0, before.Substring(before.Length - 1)) == LiveSendResult.Sent && content == before, "Notepad: words said over the user's own selection replace it");

                // The insert is not answered in time.
                failing = NotepadTyping.EmReplaceSel;
                Check(send(0, "x") == LiveSendResult.InputFailed && !partial, "Notepad: the caret has not moved, so the text was dropped and may be typed again");
                from = 0;
                Check(send(0, "x") == LiveSendResult.InputFailed && !partial && from == 0 && to == content.Length, "Notepad: the user's own selection stays");
                from = to = content.Length;
                whileFailing = delegate(string text) { content = content.Substring(0, from) + text + content.Substring(to); from = to = from + text.Length; };
                Check(send(0, " late") == LiveSendResult.Sent && content == before + " late", "Notepad: the caret is behind the text, so it landed late");
                Check(send(5, "") == LiveSendResult.Sent && content == before && from == content.Length, "Notepad: the same when characters only go");
                Func<string, int, string, string> landed = delegate(string typed, int backspaces, string text) { return UnicodeTextInjector.AfterPartialSend(typed, backspaces, text, UnicodeTextInjector.LastSentInputs); };
                whileFailing = delegate { from = to = 1; };
                Check(send(1, "! word") == LiveSendResult.InputFailed && partial && landed("one two!", 1, "! word") == "one two", "Notepad: a caret elsewhere: never typed again, and the text counts as missing");
                from = to = content.Length;
                Check(send(0, " word") == LiveSendResult.InputFailed && partial && landed("one two!", 0, " word") == "one two! ", "Notepad: the same without backspaces");
                from = to = content.Length;
                whileFailing = delegate { failing = NotepadTyping.EmGetSel; };
                Check(send(2, "x") == LiveSendResult.InputFailed && partial && from == content.Length && to == from, "Notepad: no answer at all: never typed again, and the selection is taken back");
                failing = NotepadTyping.EmReplaceSel;
                Check(send(2, "") == LiveSendResult.InputFailed && partial && landed("one two", 2, "") == "one t", "Notepad: no answer to a deletion is not a success either");
                whileFailing = null;
                failing = 0;
                from = to = content.Length;

                abort = true;
                Check(send(0, "x") == LiveSendResult.Aborted && messages.Count == 0, "Notepad: the checks run before any message");
                abort = false;
                afterRead = delegate { focus = new IntPtr(0x8103); };
                Check(send(1, "x") == LiveSendResult.TargetChanged && messages.Count == 1, "Notepad: a dialog that opens meanwhile stops the edit");
                afterRead = null;
                focus = box;
                afterSelect = delegate { abort = true; };
                Check(send(1, "x") != LiveSendResult.Sent && !partial && from == content.Length && to == from, "Notepad: stopped with the characters selected: they stay, and the selection is taken back");
                afterSelect = null;
                abort = false;
                Check(content == before && keys == 0, "Notepad: SendInput is never used");
                className = "RICHEDIT50W";
                Check(send(1, "x") == LiveSendResult.Sent && messages.Count == 0 && keys == 1, "every other box still gets SendInput");
            }
            finally
            {
                UnicodeTextInjector.SendInputOverride = null;
                UnicodeTextInjector.ModifierHeldOverride = null;
                UnicodeTextInjector.ForegroundWindowOverride = null;
                UnicodeTextInjector.FocusOfOverride = null;
                NotepadTyping.ClassNameOverride = null;
                NotepadTyping.SenderOverride = null;
            }
        }

        private static void TestLiveTypingReviewFindings()
        {
            // Findings #4/#10: strict UIA tail verification.
            bool verified, diverged;
            LiveTypingReconciler.VerifyUiaTail(null, new UiaTextTailResult(true, false, "", false), out verified, out diverged);
            Check(!verified && !diverged, "empty typed text cannot be verified or diverged");
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(true, false, "hello", false), out verified, out diverged);
            Check(!verified && !diverged, "unverified-identity tail is refused without diverging");
            int unverifiedChars;
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(true, false, "hello", false), out verified, out diverged, out unverifiedChars);
            Check(!verified && !diverged && unverifiedChars == 0, "unverified-identity tail reports zero verified chars");
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(false, false, "", false), out verified, out diverged);
            Check(!verified && !diverged, "unsupported tail is unknown, not diverged");
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(true, false, "", true), out verified, out diverged);
            Check(!verified && !diverged, "timed-out tail is unknown, not diverged");
            int timedOutChars;
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(false, false, "", true, false, false, ""), "42,100", out verified, out diverged, out timedOutChars);
            Check(!verified && !diverged && timedOutChars == 0, "timed-out tail with expected runtime ID is unknown, not diverged");
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(false, false, "", false, false, false, ""), "42,100", out verified, out diverged, out timedOutChars);
            Check(!verified && !diverged && timedOutChars == 0, "unsupported tail with expected runtime ID is unknown, not diverged");
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(true, true, "", false, false, true), out verified, out diverged);
            Check(!verified && diverged, "selection tail diverged");
            LiveTypingReconciler.VerifyUiaTail("hello", new UiaTextTailResult(true, false, "", false, false, true), out verified, out diverged);
            Check(!verified && diverged, "empty tail text diverged");

            string typed50 = new string('a', 50);
            LiveTypingReconciler.VerifyUiaTail(typed50, new UiaTextTailResult(true, false, "a", false, false, true), out verified, out diverged);
            Check(!verified && diverged, "1-char tail cannot verify 50 typed chars");
            string suffix16 = typed50.Substring(typed50.Length - 16);
            LiveTypingReconciler.VerifyUiaTail(typed50, new UiaTextTailResult(true, false, suffix16, false, false, true), out verified, out diverged);
            Check(verified && !diverged, "16-char matching tail verifies a long take");
            LiveTypingReconciler.VerifyUiaTail(typed50, new UiaTextTailResult(true, false, new string('b', 16), false, false, true), out verified, out diverged);
            Check(!verified && diverged, "mismatched tail diverged");
            LiveTypingReconciler.VerifyUiaTail("abc", new UiaTextTailResult(true, false, "abc", false, false, true), out verified, out diverged);
            Check(verified && !diverged, "short typed text verifies with a full matching tail");
            LiveTypingReconciler.VerifyUiaTail("world", new UiaTextTailResult(true, false, "hello world", false, false, true), out verified, out diverged);
            Check(verified && !diverged, "longer matching tail suffix verifies");
            LiveTypingReconciler.VerifyUiaTail("hello world", new UiaTextTailResult(true, false, "world", false, false, true), out verified, out diverged);
            Check(!verified && diverged, "5-char tail cannot verify 11 typed chars");

            // Finding #12: trailing filler holdback for committed-only typing.
            TextRules fillerRules = new TextRules();
            LiveTypingCommandGuard fillerGuard = new LiveTypingCommandGuard(fillerRules);
            Check(fillerGuard.TrailingFillerWordCount(new[] { "hello", "um", "uh," }) == 2,
                "trailing fillers are counted ignoring outer punctuation/case");
            Check(fillerGuard.TrailingFillerWordCount(new[] { "hello", "UM...", "(Er)", "'Ah'", "\"hmm!\"" }) == 4,
                "all standalone trailing fillers are counted");
            Check(fillerGuard.TrailingFillerWordCount(new[] { "umbrella", "um" }) == 1,
                "only whole filler words count");
            Check(fillerGuard.TrailingFillerWordCount(new[] { "um", "hello" }) == 0,
                "non-trailing fillers are not held back");
            Check(fillerGuard.TrailingFillerWordCount(new[] { "uh-huh", "um's" }) == 0,
                "filler-like words with inner punctuation are not held");
            Check(LiveTypingReconciler.TrailingFillerWordCount(new[] { "x", "erm" }) == 1,
                "static trailing filler helper is exposed");
            fillerRules.RemoveFillers = false;
            Check(new LiveTypingCommandGuard(fillerRules).TrailingFillerWordCount(new[] { "hello", "um" }) == 0,
                "RemoveFillers=false disables trailing filler holdback");
            fillerRules.RemoveFillers = true;
            fillerRules.Verbatim = true;
            Check(new LiveTypingCommandGuard(fillerRules).TrailingFillerWordCount(new[] { "hello", "um" }) == 0,
                "Verbatim disables trailing filler holdback");

            // P2: JoinParts agrees with AttachesLeftForTyping for all attachment chars.
            string[] attachSamples = { "hello", "world", ",", ".", "!", "?", ";", ":", ")", "]", "}", "\u2026", "(", "[" };
            for (int i = 0; i < attachSamples.Length; i++)
            {
                string part = attachSamples[i];
                string joined = LiveSpeculativePatcher.JoinParts("hello", part);
                string expected = UnicodeTextInjector.AttachesLeftForTyping(part[0]) ? "hello" + part : "hello " + part;
                Check(joined == expected, "JoinParts matches AttachesLeftForTyping for " + part);
            }
        }
    }
}
