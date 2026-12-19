using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Murmur.App.Core;

namespace Murmur.Tests.App
{
    // Pure shortcut tests: the state machine is fed synthetic events. No hook is
    // installed, no hotkey is registered and no input is sent.
    public static class InputTests
    {
        private const int Space = 0x20, Esc = 0x1B, KeyC = 0x43, KeyV = 0x56, KeyM = 0x4D;
        private const int LCtrl = 0xA2, RCtrl = 0xA3, LAlt = 0xA4, RAlt = 0xA5, LShift = 0xA0;

        private static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception(name);
        }

        public static int Main()
        {
            try
            {
                TestBindings();
                TestConflicts();
                Console.WriteLine("PASS: shortcut parse/format round-trip, labels, validation and conflicts.");
                TestToggle();
                TestHold();
                TestHybrid();
                TestModifierOnlyChord();
                TestRepeatInjectedAltGr();
                TestEscape();
                TestEscapeClosesMenuFirst();
                TestExtrasAndMouse();
                TestTakeSync();
                TestDeduper();
                TestForeignInputDetection();
                TestForeignInputFlag();
                TestForeignInputGenerationAndAbort();
                Console.WriteLine("PASS: toggle, hold, hybrid, chord cancel, repeat, injected, AltGr, Esc, extras, mouse, hook/RegisterHotKey de-dup, foreign-input detection.");
                TestForeignInputClassification();
                TestForeignInputDetails();
                TestForceRelease();
                TestHookSessionLock();
                TestDesktopGuard();
                Console.WriteLine("PASS: window-switch chords, bounded foreign-input details and target-aware classification, lost key-ups, session lock and desktop guard.");
                string baseDir = Path.Combine(Path.GetTempPath(), "murmur-input-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(baseDir);
                TestSettings(baseDir);
                Console.WriteLine("PASS: shortcut settings defaults, legacy files and conflict fallback.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static ShortcutMachine Machine(string dictation, ShortcutMode mode)
        {
            ShortcutConfig config = new ShortcutConfig();
            config.Dictation = ShortcutBinding.Parse(dictation);
            config.PasteLast = ShortcutBinding.Parse("Ctrl+Alt+V");
            config.Meeting = ShortcutBinding.Parse("Ctrl+Alt+M");
            config.Mode = mode;
            ShortcutMachine machine = new ShortcutMachine();
            machine.Configure(config);
            return machine;
        }

        private static InputResult Down(ShortcutMachine m, int vk, long t) { return m.Feed(new InputEvent(vk, true, t)); }
        private static InputResult Up(ShortcutMachine m, int vk, long t) { return m.Feed(new InputEvent(vk, false, t)); }

        // Ctrl+Space pressed and released: returns the Space down/up results.
        private static InputResult[] Chord(ShortcutMachine m, long t, long holdMs)
        {
            Down(m, LCtrl, t);
            InputResult down = Down(m, Space, t + 10);
            InputResult up = Up(m, Space, t + 10 + holdMs);
            Up(m, LCtrl, t + 20 + holdMs);
            return new InputResult[] { down, up };
        }

        private static void TestBindings()
        {
            string[] samples = { "RCtrl", "Ctrl+Space", "Ctrl+Alt+V", "Ctrl+Shift+Space", "Alt+Shift+Space", "LWin+F9", "RAlt", "Ctrl+Shift", "Ctrl+VKBA", "None" };
            foreach (string sample in samples)
                Check(ShortcutBinding.Parse(sample).ToString() == sample, "round-trip " + sample);
            Check(ShortcutBinding.Parse(" ctrl + alt + v ").ToString() == "Ctrl+Alt+V", "parse is case and space tolerant");
            Check(ShortcutBinding.Parse("Shift+Ctrl+Space").ToString() == "Ctrl+Shift+Space", "canonical modifier order");
            Check(ShortcutBinding.Parse("RightCtrl").Equals(ShortcutBinding.Parse("RCtrl")), "long side names");
            Check(ShortcutBinding.Parse("Control+Left").Key == 0x25, "Left alone is the arrow key");
            Check(ShortcutBinding.Parse("RCtrl").Label == "Right Ctrl", "modifier-only label");
            Check(ShortcutBinding.Parse("Ctrl+Space").Label == "Ctrl+Space", "chord label");
            Check(ShortcutBinding.Parse("RCtrl").IsModifierOnly, "modifier-only flag");
            ShortcutBinding ignored;
            foreach (string bad in new string[] { "", "Ctrl+", "Ctrl+Ctrl+V", "Ctrl+A+B", "Esc", "Ctrl+Escape", "Banana", "Ctrl+RCtrl" })
                Check(!ShortcutBinding.TryParse(bad, out ignored), "rejects " + bad);
            Check(ShortcutBinding.Parse("RCtrl").IsValidFor(true) && !ShortcutBinding.Parse("RCtrl").IsValidFor(false), "extras need a main key");
            Check(!ShortcutBinding.None.IsValidFor(true), "None is not a dictation binding");
            uint mods, key;
            Check(ShortcutBinding.Parse("Ctrl+Alt+V").TryDescribeHotKey(out mods, out key) && mods == 3 && key == KeyV, "RegisterHotKey form");
            Check(!ShortcutBinding.Parse("RCtrl").TryDescribeHotKey(out mods, out key), "modifier-only cannot use RegisterHotKey");
            foreach (HotkeyChoice choice in (HotkeyChoice[])Enum.GetValues(typeof(HotkeyChoice)))
            {
                HotkeyChoice back;
                Check(ShortcutBinding.TryGetChoice(ShortcutBinding.FromChoice(choice), out back) && back == choice, "preset maps both ways " + choice);
                uint m1, k1, m2, k2;
                GlobalHotkeys.Describe(choice, out m1, out k1);
                ShortcutBinding.FromChoice(choice).TryDescribeHotKey(out m2, out k2);
                Check(m1 == m2 && k1 == k2, "preset registers the same keys " + choice);
            }
        }

        private static void TestConflicts()
        {
            Check(ShortcutBinding.Conflicts(ShortcutBinding.Parse("Ctrl+Alt+V"), ShortcutBinding.Parse("Alt+Ctrl+V")), "same binding conflicts");
            Check(ShortcutBinding.Conflicts(ShortcutBinding.Parse("Ctrl+Space"), ShortcutBinding.Parse("LCtrl+Space")), "side-agnostic overlaps a side");
            Check(!ShortcutBinding.Conflicts(ShortcutBinding.Parse("LCtrl+Space"), ShortcutBinding.Parse("RCtrl+Space")), "different sides do not conflict");
            Check(!ShortcutBinding.Conflicts(ShortcutBinding.Parse("Ctrl+Space"), ShortcutBinding.Parse("Ctrl+Shift+Space")), "extra modifier is distinct");
            Check(!ShortcutBinding.Conflicts(ShortcutBinding.Parse("RCtrl"), ShortcutBinding.Parse("RAlt")), "different modifier-only bindings");
            Check(!ShortcutBinding.Conflicts(ShortcutBinding.None, ShortcutBinding.None), "None never conflicts");
        }

        private static void TestToggle()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Toggle);
            InputResult[] first = Chord(m, 1000, 50);
            Check(first[0].Action == ShortcutAction.Start && first[0].Swallow, "toggle press starts and swallows Space");
            Check(first[1].Action == ShortcutAction.None && first[1].Swallow, "toggle release does nothing, Space up swallowed");
            Check(first[0].Mask, "action with Ctrl held asks for the menu mask");
            InputResult[] second = Chord(m, 5000, 900);
            Check(second[0].Action == ShortcutAction.Stop, "toggle second press stops");
            Check(second[1].Action == ShortcutAction.None, "stop press release does nothing");
            Check(!Down(m, 0x41, 7100).Swallow, "ordinary keys pass through");
            Up(m, 0x41, 7110);
            Check(!Down(m, Space, 7200).Swallow, "Space without Ctrl passes through");
            Up(m, Space, 7210);
            Down(m, LCtrl, 7300); Down(m, LShift, 7301);
            Check(Down(m, Space, 7302).Action == ShortcutAction.None, "Ctrl+Shift+Space is not Ctrl+Space");
        }

        private static void TestHold()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Hold);
            InputResult[] r = Chord(m, 1000, 100);
            Check(r[0].Action == ShortcutAction.Start && r[1].Action == ShortcutAction.Stop, "hold: press starts, release stops");
            m.SetTakeActive(false);
            r = Chord(m, 3000, 2000);
            Check(r[0].Action == ShortcutAction.Start && r[1].Action == ShortcutAction.Stop, "hold: long press also stops on release");
        }

        private static void TestHybrid()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Hybrid);
            InputResult[] tap = Chord(m, 1000, 120);
            Check(tap[0].Action == ShortcutAction.Start && tap[1].Action == ShortcutAction.Lock, "hybrid tap locks the take on");
            Check(m.TakeActive, "locked take stays active");
            InputResult[] stop = Chord(m, 8000, 100);
            Check(stop[0].Action == ShortcutAction.Stop && stop[1].Action == ShortcutAction.None, "hybrid: next press stops a locked take");
            m.SetTakeActive(false);
            InputResult[] hold = Chord(m, 20000, 1500);
            Check(hold[0].Action == ShortcutAction.Start && hold[1].Action == ShortcutAction.Stop, "hybrid long hold stops on release");
            m.SetTakeActive(false);
            ShortcutConfig custom = m.Config;
            custom.HoldThresholdMs = 600;
            m.Configure(custom);
            InputResult[] mid = Chord(m, 30000, 450);
            Check(mid[1].Action == ShortcutAction.Lock, "hybrid threshold is configurable");
        }

        private static void TestModifierOnlyChord()
        {
            ShortcutMachine m = Machine("RCtrl", ShortcutMode.Hybrid);
            InputResult start = Down(m, RCtrl, 1000);
            Check(start.Action == ShortcutAction.Start && !start.Swallow && start.Mask, "modifier-only starts on press, never swallows, masks");
            InputResult c = Down(m, KeyC, 1100);
            Check(c.Action == ShortcutAction.Discard && !c.Swallow, "young chord (Ctrl+C) discards and passes the key");
            Check(!m.TakeActive, "discarded take is not active");
            Up(m, KeyC, 1150);
            Check(Up(m, RCtrl, 1200).Action == ShortcutAction.None, "release after discard does nothing");

            InputResult again = Down(m, RCtrl, 5000);
            Check(again.Action == ShortcutAction.Start, "next press starts again");
            InputResult late = Down(m, KeyC, 5400);
            Check(late.Action == ShortcutAction.None && !late.Swallow, "chord after 300 ms keeps recording");
            Up(m, KeyC, 5450);
            Check(Up(m, RCtrl, 6000).Action == ShortcutAction.Stop, "long modifier hold stops on release");
            m.SetTakeActive(false);

            Down(m, RCtrl, 9000);
            Check(Down(m, LShift, 9050).Action == ShortcutAction.Discard, "another modifier also counts as a chord");
            Up(m, LShift, 9060); Up(m, RCtrl, 9070);

            Down(m, KeyC, 9900);
            Check(Down(m, RCtrl, 9910).Action == ShortcutAction.None, "modifier pressed while another key is held does not start");
            Up(m, RCtrl, 9920); Up(m, KeyC, 9930);

            ShortcutMachine alt = Machine("RAlt", ShortcutMode.Hybrid);
            InputResult a = Down(alt, RAlt, 100);
            Check(a.Action == ShortcutAction.Start && a.Mask, "Right Alt start asks for the menu mask");
            Check(Up(alt, RAlt, 200).Action == ShortcutAction.Lock, "Right Alt tap locks");
            Check(Down(alt, RAlt, 3000).Action == ShortcutAction.Stop, "Right Alt press stops");
        }

        private static void TestRepeatInjectedAltGr()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Hybrid);
            Down(m, LCtrl, 1000);
            Check(Down(m, Space, 1010).Action == ShortcutAction.Start, "start");
            for (int i = 1; i <= 20; i++)
            {
                InputResult repeat = Down(m, Space, 1010 + i * 33);
                Check(repeat.Action == ShortcutAction.None && repeat.Swallow, "auto-repeat ignored but swallowed");
            }
            Check(Up(m, Space, 1800).Action == ShortcutAction.Stop, "held past threshold despite repeats");
            Up(m, LCtrl, 1810);
            m.SetTakeActive(false);

            InputEvent injected = new InputEvent(Space, true, 2000);
            injected.Injected = true;
            injected.ExtraInfo = AutoPaste.InjectedTag;
            Down(m, LCtrl, 1990);
            InputResult ignored = m.Feed(injected);
            Check(ignored.Action == ShortcutAction.None && !ignored.Swallow, "Murmur's own injected keys are ignored");
            Up(m, LCtrl, 2010);

            ShortcutMachine r = Machine("RCtrl", ShortcutMode.Hybrid);
            InputEvent fakeCtrl = new InputEvent(LCtrl, true, 3000);
            fakeCtrl.ScanCode = 0x21D;
            Check(r.Feed(fakeCtrl).Action == ShortcutAction.None, "AltGr synthetic Left Ctrl dropped");
            Down(r, RAlt, 3000);
            Up(r, RAlt, 3050);
            InputEvent fakeUp = new InputEvent(LCtrl, false, 3050);
            fakeUp.ScanCode = 0x21D;
            r.Feed(fakeUp);
            Check(Down(r, RCtrl, 4000).Action == ShortcutAction.Start, "AltGr left no stuck Ctrl behind");

            ShortcutMachine l = Machine("Ctrl+Alt+Space", ShortcutMode.Toggle);
            Down(l, LCtrl, 5000); // AltGr without the scan-code marker: same timestamp as Right Alt
            Down(l, RAlt, 5000);
            Check(Down(l, Space, 5010).Action == ShortcutAction.None, "AltGr+Space is not Ctrl+Alt+Space");
            Up(l, Space, 5020); Up(l, RAlt, 5030); Up(l, LCtrl, 5030);
            Down(l, LCtrl, 6000); Down(l, LAlt, 6020);
            Check(Down(l, Space, 6030).Action == ShortcutAction.Start, "real Ctrl+Alt+Space still works");

            ShortcutMachine s = Machine("Ctrl+Space", ShortcutMode.Toggle);
            Down(s, 0x5B, 100); // Win+L: the Win key-up goes to the secure desktop, never to the hook
            Down(s, LCtrl, 300);
            Check(Down(s, Space, 310).Action == ShortcutAction.None, "a stale Win blocks Ctrl+Space");
            Up(s, Space, 320);
            s.Reconcile(delegate(int vk) { return vk == LCtrl; }, -1);
            Check(Down(s, Space, 400).Action == ShortcutAction.Start, "reconcile clears the stale modifier");
        }

        private static void TestEscape()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Toggle);
            InputResult idle = Down(m, Esc, 100);
            Check(idle.Action == ShortcutAction.None && !idle.Swallow, "Esc passes through when no take is active");
            Up(m, Esc, 110);
            Chord(m, 1000, 50);
            InputResult cancel = Down(m, Esc, 2000);
            Check(cancel.Action == ShortcutAction.Cancel && cancel.Swallow, "Esc cancels an active take");
            Check(Up(m, Esc, 2010).Swallow, "Esc release swallowed with its press");
            Check(!m.TakeActive, "cancelled take is inactive");
            Check(Chord(m, 3000, 50)[0].Action == ShortcutAction.Start, "next press starts a new take");
            ShortcutConfig off = m.Config;
            off.EscapeCancels = false;
            m.Configure(off);
            Check(Down(m, Esc, 4000).Action == ShortcutAction.None, "Esc ignored when Esc cancel is off");
        }

        // Esc closes the menu that the last key or click opened, and only the next press cancels.
        private static void TestEscapeClosesMenuFirst()
        {
            const int MenuKey = 0x5D, F10 = 0x79, ArrowDown = 0x28, Right = 0x204, Left = 0x201;
            foreach (string how in new[] { "right click", "right click, held", "menu key", "Shift+F10", "right click, arrow key", "right click, stop",
                "right click, left click", "right click, letter", "F10", "left click", "Ctrl+Esc first", "right click before the take", "take ended" })
            {
                List<ShortcutAction> actions = new List<ShortcutAction>();
                List<ForeignInputInfo> details = new List<ForeignInputInfo>();
                HashSet<int> down = new HashSet<int>();
                using (ShortcutHook hook = new ShortcutHook(actions.Add, down.Contains))
                {
                    hook.ForeignInputDetail += details.Add;
                    ShortcutMachine machine = (ShortcutMachine)typeof(ShortcutHook).GetField("_machine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(hook);
                    Action<int> press = delegate(int vk) { InvokeHookKeyboard(hook, vk); InvokeHookKeyboard(hook, vk, false); };
                    Action trigger = delegate { down.Add(LCtrl); InvokeHookKeyboard(hook, LCtrl); press(Space); down.Remove(LCtrl); InvokeHookKeyboard(hook, LCtrl, false); };
                    if (how == "right click before the take") InvokeHookMouse(hook, Right);
                    trigger();
                    if (how.StartsWith("right click", StringComparison.Ordinal) && how != "right click before the take") InvokeHookMouse(hook, Right);
                    if (how == "menu key") press(MenuKey);
                    if (how == "Shift+F10" || how == "F10")
                    {
                        if (how == "Shift+F10") { down.Add(0x10); InvokeHookKeyboard(hook, LShift); down.Add(LShift); }
                        press(F10);
                        down.Clear();
                        InvokeHookKeyboard(hook, LShift, false);
                    }
                    if (how == "right click, arrow key") press(ArrowDown);
                    if (how == "right click, stop") trigger();
                    if (how == "left click" || how == "right click, left click") InvokeHookMouse(hook, Left);
                    if (how == "right click, letter") press(KeyC);
                    if (how == "Ctrl+Esc first") { InvokeHookMouse(hook, Right); down.Add(0x11); press(Esc); down.Clear(); }
                    if (how == "take ended")
                    {
                        InvokeHookMouse(hook, Right);
                        machine.SetTakeActive(false); // what the hook thread does when the tray reports it
                        trigger();
                    }
                    bool through = how == "right click" || how == "right click, held" || how == "menu key" || how == "Shift+F10" || how == "right click, arrow key" || how == "right click, stop";
                    long before = hook.ForeignInputGeneration;
                    for (int i = 0; i < (how == "right click, held" ? 20 : 1); i++) { InvokeHookKeyboard(hook, Esc); down.Add(Esc); }
                    down.Clear();
                    InvokeHookKeyboard(hook, Esc, false);
                    Check(actions.Contains(ShortcutAction.Cancel) == !through && machine.TakeActive == through, how + ": the first Esc " + (through ? "only closes the menu" : "cancels"));
                    Check(hook.ForeignInputGeneration > before == through, how + ": live typing hears of an Esc that the app got");
                    if (!through) continue;
                    press(Esc);
                    Check(actions[actions.Count - 1] == ShortcutAction.Cancel && !machine.TakeActive, how + ": the second one cancels");
                }
            }
            ShortcutMachine m = HeldSpace(ShortcutMode.Toggle);
            m.MenuOpen = true;
            Check(!Down(m, Esc, 2000).Swallow && !Down(m, Esc, 2500).Swallow && !Up(m, Esc, 2600).Swallow && m.TakeActive, "an Esc for the menu reaches the app, with its repeats and its release");
            InputResult cancel = Down(m, Esc, 3000);
            Check(cancel.Swallow && cancel.Action == ShortcutAction.Cancel, "and the next one does not");
        }

        private static void TestExtrasAndMouse()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Hybrid);
            Down(m, LCtrl, 100); Down(m, LAlt, 110);
            InputResult paste = Down(m, KeyV, 120);
            Check(paste.Action == ShortcutAction.PasteLast && paste.Swallow && paste.Mask, "Ctrl+Alt+V pastes last");
            Check(Up(m, KeyV, 130).Swallow, "V release swallowed");
            InputResult meeting = Down(m, KeyM, 140);
            Check(meeting.Action == ShortcutAction.Meeting && meeting.Swallow, "Ctrl+Alt+M meeting stub");
            Up(m, KeyM, 150); Up(m, LAlt, 160); Up(m, LCtrl, 170);
            Check(!Down(m, KeyV, 200).Swallow, "plain V passes through");
            Up(m, KeyV, 210);

            InputResult side = Down(m, 0x05, 300);
            Check(side.Action == ShortcutAction.None && !side.Swallow, "mouse trigger off by default");
            Up(m, 0x05, 310);
            ShortcutConfig config = m.Config;
            config.Mouse = MouseTrigger.XButton1;
            m.Configure(config);
            InputResult press = Down(m, 0x05, 400);
            Check(press.Action == ShortcutAction.Start && press.Swallow, "side button starts and is swallowed");
            Check(Up(m, 0x05, 500).Action == ShortcutAction.Lock, "side button tap locks (hybrid)");
            Check(Down(m, 0x05, 3000).Action == ShortcutAction.Stop, "side button press stops");
            Up(m, 0x05, 3050);
            Check(!Down(m, 0x06, 3100).Swallow, "other side button untouched");
        }

        private static void TestTakeSync()
        {
            ShortcutMachine m = Machine("Ctrl+Space", ShortcutMode.Toggle);
            m.SetTakeActive(true); // started from the tray menu
            Check(Chord(m, 100, 50)[0].Action == ShortcutAction.Stop, "press stops a tray-started take");
            m.SetTakeActive(false); // transcript delivered
            Check(Chord(m, 1000, 50)[0].Action == ShortcutAction.Start, "press after completion starts");
            ShortcutMachine h = Machine("Ctrl+Space", ShortcutMode.Hold);
            Down(h, LCtrl, 100);
            Check(Down(h, Space, 110).Action == ShortcutAction.Start, "hold start");
            h.SetTakeActive(false); // Program refused the start (e.g. sign-in window open)
            Check(Up(h, Space, 900).Action == ShortcutAction.None, "no stop for a refused take");
        }

        private static bool NothingDown(int vk) { return false; }

        private static ShortcutMachine HeldSpace(ShortcutMode mode)
        {
            ShortcutMachine m = Machine("Ctrl+Space", mode);
            Down(m, LCtrl, 1000);
            Check(Down(m, Space, 1010).Action == ShortcutAction.Start && m.TriggerHeld, mode + " press starts");
            return m;
        }

        // After Win+L or a UAC prompt the key-ups never arrive, the swallowed Space included.
        private static void TestForceRelease()
        {
            ShortcutMachine hold = HeldSpace(ShortcutMode.Hold);
            hold.Reconcile(NothingDown, 0);
            Check(hold.TriggerHeld, "an ordinary reconcile cannot see a swallowed key");
            InputResult result = hold.ForceReleaseAll(NothingDown, 1100);
            Check(result.Action == ShortcutAction.Stop && !result.Swallow && !result.Mask && !hold.TriggerHeld, "hold: a lost release stops the take");
            Check(hold.ForceReleaseAll(NothingDown, 1200).Action == ShortcutAction.None, "a second reset does nothing");
            InputResult late = Up(hold, Space, 1300);
            Check(late.Action == ShortcutAction.None && !late.Swallow, "a late release is an ordinary key-up");
            hold.SetTakeActive(false);
            Check(Down(hold, Space, 2000).Action == ShortcutAction.None, "Ctrl was forgotten too");
            Up(hold, Space, 2010);
            Check(Chord(hold, 3000, 400)[0].Action == ShortcutAction.Start, "the next press starts a take at once");

            ShortcutMachine hybrid = HeldSpace(ShortcutMode.Hybrid);
            Check(hybrid.ForceReleaseAll(NothingDown, 1010 + hybrid.Config.HoldThresholdMs).Action == ShortcutAction.Stop
                && !hybrid.TriggerHeld, "hybrid: a lost release after a long hold stops the take");
            ShortcutMachine tap = HeldSpace(ShortcutMode.Hybrid);
            Check(tap.ForceReleaseAll(NothingDown, 1020).Action == ShortcutAction.Lock && !tap.TriggerHeld && tap.TakeActive,
                "hybrid: a lost release of a tap locks the take on like any tap");

            ShortcutMachine toggle = HeldSpace(ShortcutMode.Toggle);
            Check(toggle.ForceReleaseAll(NothingDown, 9000).Action == ShortcutAction.None && !toggle.TriggerHeld && toggle.TakeActive,
                "toggle: the take goes on and the key is free again");
            Check(Chord(toggle, 10000, 50)[0].Action == ShortcutAction.Stop, "toggle: the next press stops it");

            ShortcutMachine stillDown = HeldSpace(ShortcutMode.Hold);
            Check(stillDown.ForceReleaseAll(delegate(int vk) { return true; }, 5000).Action == ShortcutAction.None && stillDown.TriggerHeld,
                "keys that are really down stay held");
            Check(Up(stillDown, Space, 5100).Action == ShortcutAction.Stop, "their real release still counts");
            ShortcutMachine ctrlDown = HeldSpace(ShortcutMode.Hold);
            Check(ctrlDown.ForceReleaseAll(delegate(int vk) { return vk == LCtrl; }, 5000).Action == ShortcutAction.Stop, "only the trigger key was lost");
            ctrlDown.SetTakeActive(false);
            Check(Down(ctrlDown, Space, 6000).Action == ShortcutAction.Start, "Ctrl is still known to be down");

            ShortcutMachine modifier = Machine("RCtrl", ShortcutMode.Hold);
            Check(Down(modifier, RCtrl, 100).Action == ShortcutAction.Start, "modifier-only hold starts");
            Check(modifier.ForceReleaseAll(NothingDown, 900).Action == ShortcutAction.Stop, "modifier-only: a lost release stops the take");

            ShortcutMachine escape = HeldSpace(ShortcutMode.Toggle);
            Check(Down(escape, Esc, 2000).Action == ShortcutAction.Cancel, "Esc cancels");
            Check(escape.ForceReleaseAll(NothingDown, 2100).Action == ShortcutAction.None && !Up(escape, Esc, 2200).Swallow, "a swallowed Esc is forgotten");

            ShortcutMachine mouse = Machine("Ctrl+Space", ShortcutMode.Hold);
            ShortcutConfig config = mouse.Config;
            config.Mouse = MouseTrigger.XButton2;
            mouse.Configure(config);
            Check(Down(mouse, 0x06, 100).Action == ShortcutAction.Start, "side button hold starts");
            Check(mouse.ForceReleaseAll(delegate(int vk) { return vk == 0x06; }, 500).Action == ShortcutAction.None && mouse.TriggerHeld, "a held side button stays held");
            Check(mouse.ForceReleaseAll(NothingDown, 900).Action == ShortcutAction.Stop && !mouse.TriggerHeld, "a lost side button release stops the take");
            Check(Machine("Ctrl+Space", ShortcutMode.Hold).ForceReleaseAll(NothingDown, 1).Action == ShortcutAction.None, "an idle machine does nothing");

            // The hook died while F9 was held and was reinstalled later: the next tap ends the stale hold.
            ShortcutMachine stale = Machine("F9", ShortcutMode.Hold);
            Check(Down(stale, 0x78, 100).Action == ShortcutAction.Start, "F9 hold starts");
            stale.Reconcile(NothingDown, 0x78);
            Check(Down(stale, 0x78, 400000).Action == ShortcutAction.None && Up(stale, 0x78, 400100).Action == ShortcutAction.Stop && !stale.TriggerHeld,
                "the next F9 tap stops the take whose release was lost");
            stale.SetTakeActive(false);
            Check(Down(stale, 0x78, 401000).Action == ShortcutAction.Start, "F9 works normally again");
        }

        private static void TestHookSessionLock()
        {
            Check(ShortcutHook.ShouldReinstall(false, true, 0, true) && ShortcutHook.ShouldReinstall(false, false, 5 * 60 * 1000, false),
                "a dead hook and the periodic refresh reinstall");
            Check(!ShortcutHook.ShouldReinstall(false, false, 5 * 60 * 1000, true) && !ShortcutHook.ShouldReinstall(false, false, 1000, false),
                "no reinstall while a trigger is held or too soon");
            Check(!ShortcutHook.ShouldReinstall(true, true, 5 * 60 * 1000, false), "nothing is reinstalled while the session is locked");

            List<ShortcutAction> actions = new List<ShortcutAction>();
            using (ShortcutHook hook = new ShortcutHook(actions.Add, NothingDown))
            {
                hook.SetSessionLocked(true); // before Start: remembered, nothing to post to
                FieldInfo locked = typeof(ShortcutHook).GetField("_sessionLocked", BindingFlags.Instance | BindingFlags.NonPublic);
                Check((bool)locked.GetValue(hook), "session lock is visible at once");
                hook.SetSessionLocked(false);
                Check(!(bool)locked.GetValue(hook), "session unlock is visible at once");
                hook.ResetHeldKeys();

                FieldInfo machineField = typeof(ShortcutHook).GetField("_machine", BindingFlags.Instance | BindingFlags.NonPublic);
                ShortcutMachine machine = (ShortcutMachine)machineField.GetValue(hook);
                ShortcutConfig config = new ShortcutConfig();
                config.Dictation = ShortcutBinding.Parse("F9");
                config.Mode = ShortcutMode.Hybrid;
                machine.Configure(config);
                // Event times are unsigned ticks, so this hold is long whatever the machine's uptime.
                long pressed = unchecked((uint)Environment.TickCount) - 5000L;
                Check(machine.Feed(new InputEvent(0x78, true, pressed)).Action == ShortcutAction.Start && machine.TriggerHeld, "F9 press starts");
                MethodInfo reset = typeof(ShortcutHook).GetMethod("ResetHeldOnHookThread", BindingFlags.Instance | BindingFlags.NonPublic);
                reset.Invoke(hook, null);
                Check(actions.Count == 1 && actions[0] == ShortcutAction.Stop && !machine.TriggerHeld, "the lost release reaches the sink");
                reset.Invoke(hook, null);
                Check(actions.Count == 1, "a repeated reset sends nothing");
            }
        }

        private static void TestDesktopGuard()
        {
            Check(DesktopGuard.IsDefaultDesktopName("Default") && DesktopGuard.IsDefaultDesktopName("default"), "the user desktop is recognised");
            foreach (string other in new string[] { "Winlogon", "Screen-saver", "", null })
                Check(!DesktopGuard.IsDefaultDesktopName(other), "not the user desktop: " + other);
            try
            {
                DesktopGuard.IsDefaultDesktopOverride = delegate { return false; };
                Check(!DesktopGuard.IsDefaultInputDesktop(), "seam reports a secure desktop");
                DesktopGuard.IsDefaultDesktopOverride = delegate { return true; };
                Check(DesktopGuard.IsDefaultInputDesktop(), "seam reports the user desktop");
            }
            finally { DesktopGuard.IsDefaultDesktopOverride = null; }
            // The real answer depends on whether this session is locked, so only the call is checked.
            Console.WriteLine("Real input desktop is the default one: " + DesktopGuard.IsDefaultInputDesktop());
        }

        private static void TestDeduper()
        {
            ShortcutDeduper d = new ShortcutDeduper();
            Check(d.Accept(ShortcutSource.Hook, ShortcutAction.Start, 1000), "dedup: first hook start");
            Check(!d.Accept(ShortcutSource.HotKey, ShortcutAction.Start, 1050), "dedup: WM_HOTKEY right after the hook is dropped");
            Check(!d.Accept(ShortcutSource.HotKey, ShortcutAction.Stop, 1100), "dedup: same dictation group, other source, still dropped");
            Check(d.Accept(ShortcutSource.Hook, ShortcutAction.Lock, 1150), "dedup: the hook's own release (Lock) passes");
            Check(d.Accept(ShortcutSource.Hook, ShortcutAction.Stop, 1200), "dedup: same source repeats pass (quick double tap)");
            Check(d.Accept(ShortcutSource.HotKey, ShortcutAction.Start, 1200 + ShortcutDeduper.WindowMs), "dedup: other source after the window passes");
            Check(!d.Accept(ShortcutSource.Hook, ShortcutAction.Start, 1210 + ShortcutDeduper.WindowMs), "dedup: hook right after WM_HOTKEY is dropped");
            Check(d.Accept(ShortcutSource.HotKey, ShortcutAction.PasteLast, 1220 + ShortcutDeduper.WindowMs), "dedup: paste-last is its own group");
            Check(!d.Accept(ShortcutSource.Hook, ShortcutAction.PasteLast, 1230 + ShortcutDeduper.WindowMs), "dedup: paste-last double report dropped");
            Check(d.Accept(ShortcutSource.Hook, ShortcutAction.Cancel, 1240 + ShortcutDeduper.WindowMs) && d.Accept(ShortcutSource.HotKey, ShortcutAction.Cancel, 1241 + ShortcutDeduper.WindowMs), "dedup: Esc is never de-duplicated");
            ShortcutDeduper wrap = new ShortcutDeduper();
            Check(wrap.Accept(ShortcutSource.Hook, ShortcutAction.Start, 5000) && wrap.Accept(ShortcutSource.HotKey, ShortcutAction.Start, 100), "dedup: a clock that went backwards never blocks");
        }

        private static void TestForeignInputDetection()
        {
            InputEvent key = new InputEvent(KeyC, true, 1000);
            InputResult none = new InputResult();
            Check(ShortcutHook.IsForeignKeyboardInput(key, none, true), "ordinary keydown during active take is foreign input");
            Check(!ShortcutHook.IsForeignKeyboardInput(key, none, false), "keydown outside a take is ignored");
            InputEvent up = new InputEvent(KeyC, false, 1010);
            Check(!ShortcutHook.IsForeignKeyboardInput(up, none, true), "keyup is not foreign input");
            InputEvent injected = new InputEvent(KeyC, true, 1020);
            injected.Injected = true;
            Check(!ShortcutHook.IsForeignKeyboardInput(injected, none, true), "injected flag is ignored");
            InputEvent tagged = new InputEvent(KeyC, true, 1030);
            tagged.ExtraInfo = AutoPaste.InjectedTag;
            Check(!ShortcutHook.IsForeignKeyboardInput(tagged, none, true), "MRMR-tagged input is ignored");
            InputResult swallow = new InputResult();
            swallow.Swallow = true;
            swallow.Action = ShortcutAction.Start;
            Check(!ShortcutHook.IsForeignKeyboardInput(new InputEvent(Space, true, 1040), swallow, true), "dictation shortcut is not foreign");
            InputResult stop = new InputResult();
            stop.Swallow = true;
            stop.Action = ShortcutAction.Stop;
            Check(!ShortcutHook.IsForeignKeyboardInput(new InputEvent(Space, true, 1050), stop, true), "stop shortcut is not foreign");
            InputResult cancel = new InputResult();
            cancel.Swallow = true;
            cancel.Action = ShortcutAction.Cancel;
            Check(!ShortcutHook.IsForeignKeyboardInput(new InputEvent(Esc, true, 1060), cancel, true), "cancel shortcut is not foreign");
            InputResult pasteLast = new InputResult();
            pasteLast.Swallow = true;
            pasteLast.Action = ShortcutAction.PasteLast;
            Check(!ShortcutHook.IsForeignKeyboardInput(new InputEvent(0x56, true, 1070), pasteLast, true), "paste-last shortcut is not foreign");
            InputResult modOnly = new InputResult();
            modOnly.Action = ShortcutAction.Start;
            Check(!ShortcutHook.IsForeignKeyboardInput(new InputEvent(LCtrl, true, 1080), modOnly, true), "lone modifier key is not foreign");
            Check(!ShortcutHook.IsForeignKeyboardInput(new InputEvent(LShift, true, 1090), none, true), "lone shift key is not foreign");
            InputEvent altgr = new InputEvent(LCtrl, true, 1100);
            altgr.ScanCode = 0x21D;
            Check(!ShortcutHook.IsForeignKeyboardInput(altgr, none, true), "AltGr synthetic Ctrl is not foreign");

            Check(ShortcutHook.IsForeignMouseButton(0x201, false, 0, true), "left mouse down during active take is foreign");
            Check(ShortcutHook.IsForeignMouseButton(0x204, false, 0, true), "right mouse down during active take is foreign");
            Check(ShortcutHook.IsForeignMouseButton(0x207, false, 0, true), "middle mouse down during active take is foreign");
            Check(!ShortcutHook.IsForeignMouseButton(0x201, false, 0, false), "mouse down outside take is ignored");
            Check(!ShortcutHook.IsForeignMouseButton(0x201, true, 0, true), "injected mouse is ignored");
            Check(!ShortcutHook.IsForeignMouseButton(0x201, false, AutoPaste.InjectedTag, true), "MRMR-tagged mouse is ignored");
            Check(!ShortcutHook.IsForeignMouseButton(0x202, false, 0, true), "mouse up is ignored");
            Check(!ShortcutHook.IsForeignMouseButton(0x20B, false, 0, true), "side button is handled by the trigger machine");
        }

        private static void TestForeignInputClassification()
        {
            IntPtr target = new IntPtr(10);
            IntPtr away = new IntPtr(20);
            ForeignInputInfo[] switches = {
                new ForeignInputInfo(ForeignInputKind.Keyboard, 0x09, false, true, false, false, 0, 0, 1),
                new ForeignInputInfo(ForeignInputKind.Keyboard, 0x1B, false, true, false, false, 0, 0, 2),
                new ForeignInputInfo(ForeignInputKind.Keyboard, 0x1B, true, false, false, false, 0, 0, 3),
                new ForeignInputInfo(ForeignInputKind.Keyboard, 0x1B, true, false, true, false, 0, 0, 4),
                new ForeignInputInfo(ForeignInputKind.Keyboard, 0x44, false, false, false, true, 0, 0, 5),
                new ForeignInputInfo(ForeignInputKind.Keyboard, 0x09, false, false, false, true, 0, 0, 6)
            };
            foreach (ForeignInputInfo key in switches)
            {
                Check(ShortcutHook.IsWindowSwitchKeystroke(key.Vk, key.Ctrl, key.Alt, key.Shift, key.Win),
                    "window switch chord " + key.Generation);
                Check(ShortcutHook.ClassifyForeignInput(key, target, target, IntPtr.Zero, false, true)
                    == ForeignInputDisposition.PauseAway, "window switch from target pauses");
                Check(ShortcutHook.ClassifyForeignInput(key, target, away, IntPtr.Zero, false, true)
                    == ForeignInputDisposition.IgnoreAway, "window switch from another app is ignored");
            }
            foreach (int vk in new[] { 0x41, 0x08, 0x2E, 0x0D, 0x25, 0x26, 0x27, 0x28, 0x09, 0x1B })
                CheckTargetEditingKey(vk, false, false, target, away);
            foreach (int vk in new[] { 0x43, 0x56, 0x58, 0x5A, 0x41, 0x46 })
                CheckTargetEditingKey(vk, true, false, target, away);
            CheckTargetEditingKey(0x73, false, true, target, away); // Alt+F4
            CheckTargetEditingKey(0x41, false, true, target, away);

            ForeignInputInfo click = new ForeignInputInfo(ForeignInputKind.MouseButton, 0,
                false, false, false, false, -1200, -80, 7);
            Check(click.MouseX == -1200 && click.MouseY == -80, "click preserves signed screen coordinates");
            foreach (int vk in new[] { 0, 0x02 })
                Check(ShortcutHook.OpensMenu(new ForeignInputInfo(ForeignInputKind.MouseButton, vk, false, false, false, false, 0, 0, 7)) == (vk == 0x02), "only the right button opens a menu");
            Check(ShortcutHook.OpensMenu(new ForeignInputInfo(ForeignInputKind.Keyboard, 0x5D, false, false, false, false, 0, 0, 7))
                && ShortcutHook.OpensMenu(new ForeignInputInfo(ForeignInputKind.Keyboard, 0x79, false, false, true, false, 0, 0, 7))
                && !ShortcutHook.OpensMenu(new ForeignInputInfo(ForeignInputKind.Keyboard, 0x79, false, false, false, false, 0, 0, 7)), "the menu key and Shift+F10 do, F10 does not");
            Check(ShortcutHook.ClassifyForeignInput(click, IntPtr.Zero, away, away, true, true)
                == ForeignInputDisposition.IgnoreAway, "click without a captured target is ignored");
            Check(ShortcutHook.ClassifyForeignInput(switches[0], IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, false, true)
                == ForeignInputDisposition.IgnoreAway, "key without a captured target is ignored");

            foreach (bool tierA in new[] { false, true })
            {
                foreach (bool client in new[] { false, true })
                {
                    ForeignInputDisposition inside = tierA ? ForeignInputDisposition.VerifyOnTargetClick
                        : client ? ForeignInputDisposition.DivergeTargetEdit : ForeignInputDisposition.PauseAway;
                    Check(ShortcutHook.ClassifyForeignInput(click, target, away, away, client, tierA)
                        == ForeignInputDisposition.IgnoreAway, "click in another app while away is ignored");
                    Check(ShortcutHook.ClassifyForeignInput(click, target, away, IntPtr.Zero, client, tierA)
                        == ForeignInputDisposition.IgnoreAway, "unresolved click while away is ignored");
                    Check(ShortcutHook.ClassifyForeignInput(click, target, away, target, client, tierA)
                        == inside, "click returning to target respects tier and client area");
                    Check(ShortcutHook.ClassifyForeignInput(click, target, target, away, client, tierA)
                        == ForeignInputDisposition.PauseAway, "click leaving target pauses before foreground changes");
                    Check(ShortcutHook.ClassifyForeignInput(click, target, target, target, client, tierA)
                        == inside, "click within foreground target respects tier and client area");
                    Check(ShortcutHook.ClassifyForeignInput(click, target, target, IntPtr.Zero, client, tierA)
                        == inside, "unresolved click while foreground uses target click rules");
                }
            }
        }

        private static void CheckTargetEditingKey(int vk, bool ctrl, bool alt, IntPtr target, IntPtr away)
        {
            Check(!ShortcutHook.IsWindowSwitchKeystroke(vk, ctrl, alt, false, false), "editing key " + vk);
            ForeignInputInfo key = new ForeignInputInfo(ForeignInputKind.Keyboard, vk, ctrl, alt, false, false, 0, 0, 8);
            Check(ShortcutHook.ClassifyForeignInput(key, target, target, away, false, false)
                == ForeignInputDisposition.DivergeTargetEdit, "editing key in target diverges");
            Check(ShortcutHook.ClassifyForeignInput(key, target, away, target, true, true)
                == ForeignInputDisposition.IgnoreAway, "editing key while away is ignored");
        }

        private static void TestForeignInputFlag()
        {
            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { });
            try
            {
                FieldInfo flagField = typeof(ShortcutHook).GetField("_foreignInputFlag", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(flagField != null, "foreign input flag field exists");
                Check(!hook.HasForeignInput, "foreign input flag starts clear");
                flagField.SetValue(hook, 1);
                Check(hook.HasForeignInput, "foreign input flag reports synchronous state");
                hook.ResetForeignInput();
                Check(!hook.HasForeignInput, "ResetForeignInput clears the flag");
                flagField.SetValue(hook, 1);
                hook.SetTakeActive(true);
                Check(!hook.HasForeignInput, "starting a take clears a stale foreign-input flag");
                flagField.SetValue(hook, 1);
                hook.SetTakeActive(true);
                Check(hook.HasForeignInput, "repeated active=true does not clear the flag mid-take");
                hook.SetTakeActive(false);
                hook.SetTakeActive(true);
                Check(!hook.HasForeignInput, "a new take after the previous one ended clears the flag");
            }
            finally
            {
                hook.Dispose();
            }
        }

        private static void InvokeHookKeyboard(ShortcutHook hook, int vk, bool down = true)
        {
            IntPtr memory = Marshal.AllocHGlobal(32);
            try
            {
                for (int i = 0; i < 32; i++) Marshal.WriteByte(memory, i, 0);
                Marshal.WriteInt32(memory, 0, vk);
                MethodInfo callback = typeof(ShortcutHook).GetMethod("KeyboardCallback", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(callback != null, "keyboard hook callback exists");
                callback.Invoke(hook, new object[] { 0, new IntPtr(down ? 0x100 : 0x101), memory });
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        private static void InvokeHookMouse(ShortcutHook hook, int message, int x = 0, int y = 0)
        {
            IntPtr memory = Marshal.AllocHGlobal(32);
            try
            {
                for (int i = 0; i < 32; i++) Marshal.WriteByte(memory, i, 0);
                Marshal.WriteInt32(memory, 0, x);
                Marshal.WriteInt32(memory, 4, y);
                MethodInfo callback = typeof(ShortcutHook).GetMethod("MouseCallback", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(callback != null, "mouse hook callback exists");
                callback.Invoke(hook, new object[] { 0, new IntPtr(message), memory });
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        private static void TestForeignInputDetails()
        {
            List<ShortcutAction> actions = new List<ShortcutAction>();
            List<ForeignInputInfo> details = new List<ForeignInputInfo>();
            bool ctrlHeld = true, shiftHeld = false, escapeHeld = false;
            using (ShortcutHook hook = new ShortcutHook(actions.Add, delegate(int vk)
            {
                if (vk == LCtrl || vk == 0x11) return ctrlHeld;
                if (vk == LShift || vk == 0x10) return shiftHeld;
                return vk == Esc && escapeHeld;
            }))
            {
                hook.ForeignInputDetail += details.Add;
                InvokeHookKeyboard(hook, LCtrl);
                InvokeHookKeyboard(hook, Space);
                InvokeHookKeyboard(hook, Space, false);
                shiftHeld = true;
                InvokeHookKeyboard(hook, LShift);
                InvokeHookKeyboard(hook, Esc); // Ctrl+Shift+Esc opens Task Manager.
                Check(actions.Count == 1 && actions[0] == ShortcutAction.Start, "Task Manager chord passes without cancelling");

                ctrlHeld = shiftHeld = false;
                InvokeHookKeyboard(hook, LCtrl, false);
                InvokeHookKeyboard(hook, LShift, false);
                escapeHeld = true;
                InvokeHookKeyboard(hook, Esc);
                Check(actions.Count == 1, "repeat of a switch chord after modifier release does not cancel");
                escapeHeld = false;
                InvokeHookKeyboard(hook, Esc, false);

                InvokeHookMouse(hook, 0x201, -1230, -20);
                Check(details.Count == 0, "foreign details are never raised inside a hook callback");
                MethodInfo drain = typeof(ShortcutHook).GetMethod("DrainForeignInputDetails", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(drain != null, "hook thread detail drain exists");
                drain.Invoke(hook, null);
                Check(details.Count == 3 && details[0].Kind == ForeignInputKind.Keyboard && details[0].Vk == Esc
                    && details[0].Ctrl && details[0].Shift && !details[0].Alt && !details[0].Win
                    && details[0].Generation == 1, "keyboard details capture modifiers and generation");
                Check(details[2].Kind == ForeignInputKind.MouseButton && details[2].MouseX == -1230
                    && details[2].MouseY == -20 && details[2].Generation == 3, "mouse details follow keyboard with signed coordinates");

                details.Clear();
                for (int i = 0; i < 70; i++) InvokeHookMouse(hook, 0x201, i, 10);
                drain.Invoke(hook, null);
                Check(details.Count == 64 && details[0].Generation == 10 && details[63].Generation == hook.ForeignInputGeneration,
                    "bounded detail queue drops oldest entries and keeps the latest generation");
                InvokeHookKeyboard(hook, Esc);
                Check(actions.Count == 2 && actions[1] == ShortcutAction.Cancel
                    && hook.ForeignInputGeneration == 73, "plain Escape still cancels and skips the foreign-input stream");
            }
        }

        private static void TestForeignInputGenerationAndAbort()
        {
            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { });
            try
            {
                long start = hook.ForeignInputGeneration;
                hook.SetTakeActive(true);
                hook.SetTakeActive(false);
                hook.SetDeliveryWatch(true);
                Check(hook.DeliveryWatchActive, "delivery watch activates after take stop");
                InvokeHookKeyboard(hook, KeyC);
                Check(hook.ForeignInputGeneration == start + 1, "foreign keyboard input increments the generation counter");
                InvokeHookMouse(hook, 0x201);
                Check(hook.ForeignInputGeneration == start + 2, "foreign mouse input increments the generation counter");
                hook.SetDeliveryWatch(false);
                InvokeHookKeyboard(hook, KeyC);
                Check(hook.ForeignInputGeneration == start + 2, "foreign input outside monitoring does not increment");
            }
            finally
            {
                hook.Dispose();
            }

            int abortChecks = 0;
            bool sent = UnicodeTextInjector.SendPatch(0, "hello", delegate
            {
                abortChecks++;
                return true;
            });
            Check(!sent && abortChecks == 1, "shouldAbort stops SendPatch before SendInput");
            abortChecks = 0;
            sent = UnicodeTextInjector.SendText("hello", delegate
            {
                abortChecks++;
                return true;
            });
            Check(!sent && abortChecks == 1, "shouldAbort stops SendText before SendInput");
            abortChecks = 0;
            uint sentInputs;
            string error;
            bool rawSent = UnicodeTextInjector.TrySendRaw(0, "hello", delegate
            {
                abortChecks++;
                return true;
            }, out sentInputs, out error);
            Check(!rawSent && abortChecks == 1 && sentInputs == 0 && !String.IsNullOrEmpty(error),
                "shouldAbort stops TrySendRaw before SendInput with zero inputs sent");
        }

        private static void TestSettings(string baseDir)
        {
            AppSettings fresh = AppSettings.Load(Path.Combine(baseDir, "missing.ini"));
            Check(fresh.ShortcutMode == ShortcutMode.Hybrid, "new installs default to Hybrid");
            Check(fresh.HoldThresholdMs == 300 && fresh.MouseTrigger == MouseTrigger.None, "new install hold threshold and mouse");
            Check(fresh.DictationShortcut.ToString() == "Ctrl+Space", "default dictation shortcut");
            Check(fresh.PasteLastShortcut.ToString() == "Ctrl+Alt+V" && fresh.MeetingShortcut.ToString() == "Ctrl+Alt+M", "default extras");
            Check(!fresh.AllowLivePreviewOnBattery && fresh.LiveSpeculativeTyping,
                "new installs are AC-only for live preview and enable speculative typing by default");

            string legacy = Path.Combine(baseDir, "legacy.ini");
            File.WriteAllText(legacy, "Hotkey=CtrlShiftSpace\nAutoPaste=True\n", new UTF8Encoding(false));
            AppSettings old = AppSettings.Load(legacy);
            Check(old.ShortcutMode == ShortcutMode.Toggle, "existing settings without ShortcutMode keep Toggle");
            Check(old.DictationShortcut.ToString() == "Ctrl+Shift+Space" && old.Hotkey == HotkeyChoice.CtrlShiftSpace, "legacy Hotkey maps to the binding");

            string path = Path.Combine(baseDir, "settings.ini");
            AppSettings custom = new AppSettings();
            custom.DictationShortcut = ShortcutBinding.Parse("RCtrl");
            custom.ShortcutMode = ShortcutMode.Hold;
            custom.HoldThresholdMs = 450;
            custom.PasteLastShortcut = ShortcutBinding.Parse("Ctrl+Shift+F9");
            custom.MeetingShortcut = ShortcutBinding.None;
            custom.MouseTrigger = MouseTrigger.XButton2;
            custom.Save(path);
            string text = File.ReadAllText(path);
            Check(text.Contains("DictationShortcut=RCtrl") && !text.Contains("Hotkey="), "modifier-only binding saved without a legacy Hotkey line");
            AppSettings loaded = AppSettings.Load(path);
            Check(loaded.DictationShortcut.ToString() == "RCtrl" && loaded.ShortcutMode == ShortcutMode.Hold, "binding and mode round-trip");
            Check(loaded.HoldThresholdMs == 450 && loaded.MouseTrigger == MouseTrigger.XButton2, "threshold and mouse round-trip");
            Check(loaded.PasteLastShortcut.ToString() == "Ctrl+Shift+F9" && loaded.MeetingShortcut.IsEmpty, "extras round-trip, None stays off");

            custom.DictationShortcut = ShortcutBinding.Parse("Ctrl+Alt+Space");
            custom.Save(path);
            Check(File.ReadAllText(path).Contains("Hotkey=CtrlAltSpace"), "presets also write the legacy key for downgrades");

            string both = Path.Combine(baseDir, "both.ini");
            File.WriteAllText(both, "DictationShortcut=RAlt\nHotkey=CtrlAltSpace\n", new UTF8Encoding(false));
            Check(AppSettings.Load(both).DictationShortcut.ToString() == "RAlt", "DictationShortcut wins over Hotkey in any order");

            string clash = Path.Combine(baseDir, "clash.ini");
            File.WriteAllText(clash, "DictationShortcut=Ctrl+Alt+V\nPasteLastShortcut=Ctrl+Alt+V\nMeetingShortcut=Ctrl+Alt+V\nHoldThresholdMs=5\n", new UTF8Encoding(false));
            AppSettings c = AppSettings.Load(clash);
            Check(c.DictationShortcut.ToString() == "Ctrl+Alt+V", "dictation keeps a clashing binding");
            Check(c.PasteLastShortcut.IsEmpty, "paste-last whose default also clashes is turned off");
            Check(c.MeetingShortcut.ToString() == "Ctrl+Alt+M", "meeting falls back to its default");
            Check(c.HoldThresholdMs == 100, "hold threshold clamped");

            string dup = Path.Combine(baseDir, "dup.ini");
            File.WriteAllText(dup, "PasteLastShortcut=Ctrl+Shift+P\nMeetingShortcut=Shift+Ctrl+P\nDictationShortcut=Esc\nMouseTrigger=Banana\nShortcutMode=Nope\n", new UTF8Encoding(false));
            AppSettings d = AppSettings.Load(dup);
            Check(d.MeetingShortcut.ToString() == "Ctrl+Alt+M", "duplicate extra binding falls back to default");
            Check(d.DictationShortcut.ToString() == "Ctrl+Space", "invalid dictation binding ignored");
            Check(d.MouseTrigger == MouseTrigger.None && d.ShortcutMode == ShortcutMode.Toggle, "invalid enums ignored");

            string modOnly = Path.Combine(baseDir, "modonly.ini");
            File.WriteAllText(modOnly, "PasteLastShortcut=RCtrl\n", new UTF8Encoding(false));
            Check(AppSettings.Load(modOnly).PasteLastShortcut.ToString() == "Ctrl+Alt+V", "modifier-only extra falls back to default");
        }
    }
}
