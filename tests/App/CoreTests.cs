using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Murmur.App.Core;

namespace Murmur.Tests.App
{
    public static class CoreTests
    {
        private static void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new Exception(name);
            }
        }

        private static int pressedCount;
        private static int cancelCount;

        public static int Main()
        {
            try
            {
                string baseDir = Path.Combine(Path.GetTempPath(), "murmur-core-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(baseDir);
                TestAtomicFile(baseDir);
                Console.WriteLine("PASS: atomic file replacement retries transient locks.");
                TestSettings(baseDir);
                TestWave2Settings(baseDir);
                TestWave1Settings(baseDir);
                TestCaretInsertionFormatter();
                TestContextVocabulary();
                TestContextPipeline();
                TestCorrectionLearner();
                TestCorrectionLearnerV2();
                Console.WriteLine("PASS: wave-2 settings, caret-aware formatting, context vocabulary and correction learner.");
                TestTextReplacements();
                TestTextVocabulary();
                TestTextProtectedSpans();
                TestTextSnippetsAndCleanup();
                TestTextSelfCorrections();
                TestTechnicalTextFormatting();
                TestTextLiveSafe();
                TestTextPunctuation(baseDir);
                TestVocabularyTeachingV2();
                TestMisheardName();
                TestTextRulesPersistence(baseDir);
                TestParseTextRules();
                TestTextPipelineEquivalence();
                TestTextEvaluation();
                TestVoiceCommands();
                TestVoiceCommandSwitch(baseDir);
                TestVoiceCommandRules(baseDir);
                TestVocabularyTeaching();
                Console.WriteLine("PASS: text rules, transcript cleanup, fuzzy vocabulary and bounded JSON persistence.");
                TestHistory(baseDir);
                TestLog(baseDir);
                TestDescribeLabel();
                TestCommandFor();
                Console.WriteLine("PASS: core settings, history, log, hotkey describe, autostart command.");
                TestInputSize();
                TestAutoPasteGuard();
                TestAutoPasteDelivery();
                TestDeleteFile(baseDir);
                TestHotkeyBothIds();
                Console.WriteLine("PASS: core autopaste input size, guarded target validation, history deletefile, hotkey dual ids.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void TestAtomicFile(string baseDir)
        {
            int[] allDelays = { 20, 30, 50, 75, 100, 100, 125, 150, 150 };
            int calls = 0;
            List<int> sleeps = new List<int>();
            AtomicFile.ReplaceWithRetry("t", "d", delegate(string temp, string dest)
            {
                calls++;
                Check(temp == "t" && dest == "d", "atomic replace passes its paths through");
            }, sleeps.Add);
            Check(calls == 1 && sleeps.Count == 0, "atomic replace succeeds first try without sleeping");

            Exception[] transient =
            {
                new IOException("unable to remove replaced", unchecked((int)0x80070497)),
                new IOException("sharing violation", unchecked((int)0x80070020)),
                new UnauthorizedAccessException("access denied")
            };
            foreach (Exception fault in transient)
            {
                Exception current = fault;
                calls = 0;
                sleeps.Clear();
                AtomicFile.ReplaceWithRetry("t", "d", delegate { if (++calls < 3) throw current; }, sleeps.Add);
                Check(calls == 3 && sleeps.SequenceEqual(new int[] { 20, 30 }), "atomic replace recovers on attempt 3: " + current.Message);

                calls = 0;
                sleeps.Clear();
                Exception surfaced = null;
                try { AtomicFile.ReplaceWithRetry("t", "d", delegate { calls++; throw current; }, sleeps.Add); }
                catch (Exception error) { surfaced = error; }
                Check(Object.ReferenceEquals(surfaced, current), "atomic replace rethrows the original error: " + current.Message);
                Check(calls == 10 && sleeps.SequenceEqual(allDelays), "atomic replace stops after 10 attempts: " + current.Message);
            }

            calls = 0;
            sleeps.Clear();
            bool argumentSurfaced = false;
            try { AtomicFile.ReplaceWithRetry("t", "d", delegate { calls++; throw new ArgumentException("bug"); }, sleeps.Add); }
            catch (ArgumentException) { argumentSurfaced = true; }
            Check(argumentSurfaced && calls == 1 && sleeps.Count == 0, "atomic replace never retries unexpected errors");

            string target = Path.Combine(baseDir, "atomic.txt");
            string staged = target + ".tmp";
            File.WriteAllText(staged, "one");
            AtomicFile.ReplaceWithRetry(staged, target);
            Check(File.ReadAllText(target) == "one" && !File.Exists(staged), "atomic replace moves when the destination is missing");
            File.WriteAllText(staged, "two");
            AtomicFile.ReplaceWithRetry(staged, target);
            Check(File.ReadAllText(target) == "two" && !File.Exists(staged), "atomic replace overwrites an existing destination");

            // A real exclusive handle stands in for the scanner; the second wait releases it.
            File.WriteAllText(staged, "three");
            sleeps.Clear();
            using (FileStream scanner = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AtomicFile.ReplaceWithRetry(staged, target, AtomicFile.ReplaceOnce, delegate(int delay)
                {
                    sleeps.Add(delay);
                    if (sleeps.Count == 2) scanner.Dispose();
                });
            }
            Check(sleeps.Count == 2 && File.ReadAllText(target) == "three" && !File.Exists(staged),
                "atomic replace outlasts a real file lock");

            // The destination vanishes between attempts, so the retry has to move instead of replace.
            File.WriteAllText(staged, "four");
            calls = 0;
            AtomicFile.ReplaceWithRetry(staged, target, delegate(string temp, string dest)
            {
                if (++calls == 1)
                {
                    File.Delete(dest);
                    throw new IOException("locked", unchecked((int)0x80070497));
                }
                AtomicFile.ReplaceOnce(temp, dest);
            }, sleeps.Add);
            Check(calls == 2 && File.ReadAllText(target) == "four" && !File.Exists(staged),
                "atomic replace re-checks the destination on every attempt");
        }

        private static void TestParseTextRules()
        {
            TextRules rules;
            string error;
            Check(TextRules.TryParse("{\"Verbatim\":true,\"Replacements\":[{\"From\":\"murmur\",\"To\":\"Murmur\"}]}",
                out rules, out error) && error == null && rules.Verbatim && rules.Replacements.Count == 1,
                "parse text rules directly from JSON");
            Check(!TextRules.TryParse("{\"Verbatim\":true", out rules, out error) && !rules.Verbatim && !String.IsNullOrEmpty(error),
                "direct parser returns defaults and a diagnostic for malformed JSON");
            Check(!TextRules.TryParse("null", out rules, out error) && rules != null, "null JSON does not replace rules");
        }

        private static void TestSettings(string baseDir)
        {
            string path = Path.Combine(baseDir, "settings.ini");
            AppSettings settings = new AppSettings();
            settings.Hotkey = HotkeyChoice.CtrlAltSpace;
            settings.Engine = EngineMode.OnDemand;
            settings.IdleUnloadMinutes = 42;
            settings.Placement = OverlayPlacement.TopCenter;
            settings.KeepHistory = false;
            settings.HistoryLimit = 77;
            settings.AutoPaste = true;
            settings.PasteInto = PasteDestination.OriginalWindow;
            settings.EscapeCancels = false;
            settings.AllowLivePreviewOnBattery = true;
            settings.LiveSpeculativeTyping = false;
            settings.Save(path);
            Check(File.Exists(path), "settings file created");
            Check(!File.Exists(path + ".tmp"), "settings temp cleaned");
            string savedSettings = File.ReadAllText(path);
            Check(savedSettings.Contains("AllowLivePreviewOnBattery=True") && savedSettings.Contains("LiveSpeculativeTyping=False"),
                "live preview battery and speculative typing keys saved");
            AppSettings loaded = AppSettings.Load(path);
            Check(loaded.Hotkey == HotkeyChoice.CtrlAltSpace, "settings hotkey roundtrip");
            Check(loaded.Engine == EngineMode.OnDemand, "settings engine roundtrip");
            Check(loaded.IdleUnloadMinutes == 42, "settings idle roundtrip");
            Check(loaded.Placement == OverlayPlacement.TopCenter, "settings placement roundtrip");
            Check(loaded.KeepHistory == false, "settings keephistory roundtrip");
            Check(loaded.HistoryLimit == 77, "settings historylimit roundtrip");
            Check(loaded.AutoPaste == true, "settings autopaste roundtrip");
            Check(loaded.PasteInto == PasteDestination.OriginalWindow, "paste destination survives restart");
            Check(loaded.EscapeCancels == false, "settings escape roundtrip");
            Check(loaded.AllowLivePreviewOnBattery && !loaded.LiveSpeculativeTyping,
                "live preview battery and speculative typing settings roundtrip");

            AppSettings defaults = new AppSettings();
            Check(!defaults.AllowLivePreviewOnBattery, "live preview on battery defaults to off (AC-only)");
            Check(defaults.LiveSpeculativeTyping, "live speculative typing defaults to on");
            Check(defaults.Hotkey == HotkeyChoice.CtrlSpace, "settings default hotkey");
            Check(defaults.Engine == EngineMode.UnloadWhenIdle, "settings default engine");
            Check(defaults.IdleUnloadMinutes == 60, "settings default idle");
            Check(defaults.Placement == OverlayPlacement.BottomCenter, "settings default placement");
            Check(defaults.KeepHistory == true, "settings default keephistory");
            Check(defaults.HistoryLimit == 25, "settings default historylimit");
            Check(defaults.AutoPaste == false, "settings default autopaste");
            Check(defaults.PasteInto == PasteDestination.OriginalWindow, "paste destination defaults to where dictation started");
            Check(defaults.EscapeCancels == true, "settings default escape");

            string corruptPath = Path.Combine(baseDir, "corrupt.ini");
            File.WriteAllText(corruptPath, "garbage line\nHotkey=!!!\nIdleUnloadMinutes=abc\nAllowLivePreviewOnBattery=maybe\nLiveSpeculativeTyping=nope\n", new UTF8Encoding(false));
            AppSettings corrupt = AppSettings.Load(corruptPath);
            Check(corrupt.Hotkey == HotkeyChoice.CtrlSpace, "settings corrupt hotkey defaults");
            Check(corrupt.IdleUnloadMinutes == 15, "settings corrupt idle defaults");
            Check(corrupt.HistoryLimit == 25, "settings corrupt limit defaults");
            Check(!corrupt.AllowLivePreviewOnBattery && corrupt.LiveSpeculativeTyping,
                "invalid battery/speculative values keep defaults");

            string missingPath = Path.Combine(baseDir, "missing-" + Guid.NewGuid().ToString("N") + ".ini");
            AppSettings missing = AppSettings.Load(missingPath);
            Check(missing.Hotkey == HotkeyChoice.CtrlSpace, "settings missing defaults");
            Check(missing.HistoryLimit == 25, "settings missing limit defaults");
            Check(missing.Engine == EngineMode.UnloadWhenIdle && missing.IdleUnloadMinutes == 60, "fresh install sleeps after 60 minutes");

            AppSettings nullLoad = AppSettings.Load(null);
            Check(nullLoad.Hotkey == HotkeyChoice.CtrlSpace, "settings null path defaults");

            string unknownPath = Path.Combine(baseDir, "unknown.ini");
            File.WriteAllText(unknownPath, "UnknownKey=123\nHotkey=CtrlSpace\nSounds=true\nFutureKey=abc\n", new UTF8Encoding(false));
            AppSettings unknown = AppSettings.Load(unknownPath);
            Check(unknown.Hotkey == HotkeyChoice.CtrlSpace, "settings unknown keys ignored");
            Check(unknown.Engine == EngineMode.AlwaysReady && unknown.IdleUnloadMinutes == 15, "existing INI keeps legacy defaults for missing keys");
            Check(!unknown.AllowLivePreviewOnBattery && unknown.LiveSpeculativeTyping,
                "existing INI without new live settings keeps defaults");
            unknown.Save(unknownPath);
            Check(!File.ReadAllText(unknownPath).Contains("Sounds="), "legacy sound setting is ignored and removed on save");

            string clampPath = Path.Combine(baseDir, "clamp.ini");
            File.WriteAllText(clampPath, "IdleUnloadMinutes=0\nHistoryLimit=9999\n", new UTF8Encoding(false));
            AppSettings clamped = AppSettings.Load(clampPath);
            Check(clamped.IdleUnloadMinutes == 1, "settings clamp low idle");
            Check(clamped.HistoryLimit == 200, "settings clamp high history");

            File.WriteAllText(clampPath, "IdleUnloadMinutes=9999\nHistoryLimit=0\n", new UTF8Encoding(false));
            AppSettings clamped2 = AppSettings.Load(clampPath);
            Check(clamped2.IdleUnloadMinutes == 240, "settings clamp high idle");
            Check(clamped2.HistoryLimit == 1, "settings clamp low history");

            File.WriteAllText(clampPath, "Engine=UnloadWhenIdle\n", new UTF8Encoding(false));
            AppSettings legacy = AppSettings.Load(clampPath);
            Check(legacy.Engine == EngineMode.UnloadWhenIdle && legacy.IdleUnloadMinutes == 15, "existing partial engine settings retain legacy duration");
        }

        private static void TestWave2Settings(string baseDir)
        {
            AppSettings defaults = new AppSettings();
            Check(defaults.LocalModelMode == LocalModelMode.Auto, "local model mode defaults to Auto");
            Check(defaults.AdaptiveMicDsp && defaults.CaretAwareInsertion && defaults.ContextVocabulary && defaults.AutoLearnCorrections,
                "wave-2 feature toggles default on");

            string path = Path.Combine(baseDir, "wave2-settings.ini");
            AppSettings settings = new AppSettings();
            settings.LocalModelMode = LocalModelMode.BestQuality;
            settings.AdaptiveMicDsp = false;
            settings.CaretAwareInsertion = false;
            settings.ContextVocabulary = false;
            settings.AutoLearnCorrections = false;
            settings.Save(path);
            string saved = File.ReadAllText(path);
            Check(saved.Contains("LocalModelMode=BestQuality") && saved.Contains("AdaptiveMicDsp=False")
                && saved.Contains("CaretAwareInsertion=False") && saved.Contains("ContextVocabulary=False")
                && saved.Contains("AutoLearnCorrections=False"), "wave-2 settings keys saved");
            AppSettings loaded = AppSettings.Load(path);
            Check(loaded.LocalModelMode == LocalModelMode.BestQuality && !loaded.AdaptiveMicDsp
                && !loaded.CaretAwareInsertion && !loaded.ContextVocabulary && !loaded.AutoLearnCorrections,
                "wave-2 settings roundtrip");

            string legacyExplicit = Path.Combine(baseDir, "legacy-model-explicit.ini");
            File.WriteAllText(legacyExplicit, "LocalModelId=cohere-transcribe-2.0-Q8_0\n", new UTF8Encoding(false));
            Check(AppSettings.Load(legacyExplicit).LocalModelMode == LocalModelMode.Specific,
                "legacy INI with explicit model id becomes Specific");
            string legacyAuto = Path.Combine(baseDir, "legacy-model-auto.ini");
            File.WriteAllText(legacyAuto, "LocalModelId=\n", new UTF8Encoding(false));
            Check(AppSettings.Load(legacyAuto).LocalModelMode == LocalModelMode.Auto,
                "legacy INI without model id stays Auto");
            string explicitMode = Path.Combine(baseDir, "explicit-mode.ini");
            File.WriteAllText(explicitMode, "LocalModelId=cohere-transcribe-2.0-Q8_0\nLocalModelMode=Fastest\n", new UTF8Encoding(false));
            Check(AppSettings.Load(explicitMode).LocalModelMode == LocalModelMode.Fastest,
                "explicit LocalModelMode wins over model id");
            string badMode = Path.Combine(baseDir, "bad-mode.ini");
            File.WriteAllText(badMode, "LocalModelMode=Invalid\nAdaptiveMicDsp=maybe\nAutoLearnCorrections=nope\n", new UTF8Encoding(false));
            AppSettings bad = AppSettings.Load(badMode);
            Check(bad.LocalModelMode == LocalModelMode.Auto && bad.AdaptiveMicDsp && bad.AutoLearnCorrections,
                "invalid wave-2 values keep defaults");
            Check(AppSettings.Load(Path.Combine(baseDir, "missing-wave2.ini")).LocalModelMode == LocalModelMode.Auto,
                "missing file defaults to Auto");
        }

        private static void TestWave1Settings(string baseDir)
        {
            AppSettings defaults = new AppSettings();
            Check(defaults.PunctuationMode == PunctuationMode.FewerBreaks, "punctuation mode defaults to FewerBreaks");
            Check(defaults.TakeBackupPolicy == TakeBackupPolicy.ArchiveAll, "take backup policy defaults to ArchiveAll");
            Check(defaults.TakeBackupRetentionDays == 3, "take backup retention defaults to 3 days");

            string path = Path.Combine(baseDir, "wave1-settings.ini");
            AppSettings settings = new AppSettings();
            settings.PunctuationMode = PunctuationMode.Minimal;
            settings.TakeBackupPolicy = TakeBackupPolicy.FailuresOnly;
            settings.TakeBackupRetentionDays = 7;
            settings.Save(path);
            string saved = File.ReadAllText(path);
            Check(saved.Contains("PunctuationMode=Minimal") && saved.Contains("TakeBackupPolicy=FailuresOnly")
                && saved.Contains("TakeBackupRetentionDays=7"), "wave-1 settings keys saved");
            AppSettings loaded = AppSettings.Load(path);
            Check(loaded.PunctuationMode == PunctuationMode.Minimal && loaded.TakeBackupPolicy == TakeBackupPolicy.FailuresOnly
                && loaded.TakeBackupRetentionDays == 7, "wave-1 settings roundtrip");

            string legacy = Path.Combine(baseDir, "wave1-legacy.ini");
            File.WriteAllText(legacy, "Hotkey=CtrlSpace\nPunctuationMode=Bogus\nTakeBackupPolicy=Nope\nTakeBackupRetentionDays=abc\n", new UTF8Encoding(false));
            AppSettings legacyLoaded = AppSettings.Load(legacy);
            Check(legacyLoaded.PunctuationMode == PunctuationMode.FewerBreaks && legacyLoaded.TakeBackupPolicy == TakeBackupPolicy.ArchiveAll
                && legacyLoaded.TakeBackupRetentionDays == 3, "missing or unknown wave-1 values keep defaults");

            string clamp = Path.Combine(baseDir, "wave1-clamp.ini");
            File.WriteAllText(clamp, "TakeBackupRetentionDays=0\n", new UTF8Encoding(false));
            Check(AppSettings.Load(clamp).TakeBackupRetentionDays == 1, "take backup retention clamps low");
            File.WriteAllText(clamp, "TakeBackupRetentionDays=999\n", new UTF8Encoding(false));
            Check(AppSettings.Load(clamp).TakeBackupRetentionDays == 30, "take backup retention clamps high");
            AppSettings toSave = new AppSettings();
            toSave.TakeBackupRetentionDays = 999;
            toSave.Save(clamp);
            Check(File.ReadAllText(clamp).Contains("TakeBackupRetentionDays=30"), "take backup retention clamped on save");
            Check(AppSettings.Load(Path.Combine(baseDir, "missing-wave1.ini")).PunctuationMode == PunctuationMode.FewerBreaks,
                "missing file defaults punctuation to FewerBreaks");
        }

        private static void TestCaretInsertionFormatter()
        {
            TextRules rules = new TextRules();
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "TakeAudioBuffer" });

            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested", true) == "Next", "verbatim leaves text");
            Check(CaretInsertionFormatter.FormatForCaret("Next", null, false) == "Next", "unknown caret leaves text");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested\u00A0", false) == "next", "a non-breaking space counts as a space");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested", false, null, true) == " Next", "a capital inside a spoken sentence stays");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested (", false, null, true) == "Next", "also in brackets");
            Check(CaretInsertionFormatter.FormatForCaret("", "We tested", false) == "", "empty text unchanged");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "", false) == "Next", "empty context unchanged");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "Line\n", false) == "Next", "newline starts line");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "Line\r\n", false) == "Next", "CRLF starts line");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "Line\n  ", false) == "Next", "indented new line unchanged");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "   ", false) == "Next", "whitespace-only context unchanged");

            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested", false) == " next",
                "mid-sentence adds space and lowercases");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested ", false) == "next",
                "mid-sentence after space only lowercases");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested,", false) == " next",
                "comma mid-sentence adds space and lowercases");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested, ", false) == "next",
                "comma plus space only lowercases");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested;", false) == " next",
                "semicolon mid-sentence");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "We tested:", false) == " next",
                "colon mid-sentence");
            Check(CaretInsertionFormatter.FormatForCaret("Next", "(see above)", false) == " next",
                "closing paren mid-sentence");
            Check(CaretInsertionFormatter.FormatForCaret(", and more", "We tested", false) == ", and more",
                "left-attaching punctuation gets no space");
            Check(CaretInsertionFormatter.FormatForCaret(".", "We tested", false) == ".",
                "left-attaching period gets no space");
            Check(CaretInsertionFormatter.FormatForCaret("", "We tested", false) == "", "empty text never changes");

            Check(CaretInsertionFormatter.FormatForCaret("Next we test it.", "It works.", false) == " Next we test it.",
                "terminator without space adds space and keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Next we test it.", "It works. ", false) == "Next we test it.",
                "terminator with space adds no extra space and keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Next we test it.", "It works!", false) == " Next we test it.",
                "exclamation without space adds space");
            Check(CaretInsertionFormatter.FormatForCaret("Next we test it.", "It works? ", false) == "Next we test it.",
                "question with space adds no space");

            Check(CaretInsertionFormatter.FormatForCaret("Optional argument", "Call it (", false) == "optional argument",
                "opening paren mid-sentence lowercases plain word");
            Check(CaretInsertionFormatter.FormatForCaret("Optional argument", "(", false) == "Optional argument",
                "opening paren at line start keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Optional argument", "Done. (", false) == "Optional argument",
                "opening paren after a sentence keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Optional argument", "Call it [", false) == "optional argument",
                "opening bracket mid-sentence lowercases plain word");
            Check(CaretInsertionFormatter.FormatForCaret("Optional argument", "Call it {", false) == "optional argument",
                "opening brace mid-sentence lowercases plain word");
            Check(CaretInsertionFormatter.FormatForCaret("API", "Call it (", false) == "API",
                "acronym inside paren stays");
            Check(CaretInsertionFormatter.FormatForCaret("I", "Call it (", false) == "I",
                "I inside paren stays");
            Check(CaretInsertionFormatter.FormatForCaret("I'm ready", "Call it (", false) == "I'm ready",
                "I'm inside paren stays");
            Check(CaretInsertionFormatter.FormatForCaret("GitHub", "Call it (", false) == "GitHub",
                "camel word inside paren stays");
            Check(CaretInsertionFormatter.FormatForCaret("PyTorch", "Call it (", false, rules) == "PyTorch",
                "vocabulary term inside paren stays");
            Check(CaretInsertionFormatter.FormatForCaret("Monday", "Call it (", false) == "Monday",
                "weekday inside paren stays");

            Check(CaretInsertionFormatter.FormatForCaret("Optional", "path/", false) == "Optional",
                "slash attached gets no space or lowercase");
            Check(CaretInsertionFormatter.FormatForCaret("Optional", "path\\", false) == "Optional",
                "backslash attached gets no space or lowercase");
            Check(CaretInsertionFormatter.FormatForCaret("Optional", "Call it -", false) == "Optional",
                "hyphen attached gets no space or lowercase");
            Check(CaretInsertionFormatter.FormatForCaret("Optional", "He said \"", false) == "Optional",
                "double quote attached gets no space or lowercase");
            Check(CaretInsertionFormatter.FormatForCaret("Optional", "He said '", false) == "Optional",
                "single quote attached gets no space or lowercase");

            Check(CaretInsertionFormatter.FormatForCaret("I", "We tested", false) == " I",
                "standalone I keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("I'm ready", "We tested", false) == " I'm ready",
                "I'm keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("API", "We tested", false) == " API",
                "acronym keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("WASAPI", "We tested", false) == " WASAPI",
                "WASAPI acronym keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("GitHub", "We tested", false) == " GitHub",
                "camel identifier keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("TakeAudioBuffer", "We tested", false) == " TakeAudioBuffer",
                "Pascal identifier keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("TakeAudioBuffer", "We tested", false, rules) == " TakeAudioBuffer",
                "vocabulary identifier keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("MicLevelMeter.cs", "We tested", false) == " MicLevelMeter.cs",
                "filename keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("v0.6.0", "We tested", false) == " v0.6.0",
                "version tag keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Monday", "We tested", false) == " Monday",
                "weekday keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Monday's plan", "We tested", false) == " Monday's plan",
                "weekday possessive keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("January", "We tested", false) == " January",
                "month keeps case");
            rules.Vocabulary.Add(new VocabularyRule { Term = "New York" });
            Check(CaretInsertionFormatter.FormatForCaret("New York", "We visited", false, rules) == " New York",
                "multi-word vocabulary term keeps case");
            Check(CaretInsertionFormatter.FormatForCaret("Don't stop", "We tested", false) == " don't stop",
                "contraction lowercases");
            Check(CaretInsertionFormatter.FormatForCaret("Hello, world", "We tested", false) == " hello, world",
                "plain sentence start lowercases");
        }

        private static void TestContextVocabulary()
        {
            ContextTermList terms = ContextVocabularyExtractor.Extract(
                "MicLevelMeter.cs - transcribe.cpp - GitHub - Visual Studio Code",
                "Working on TakeAudioBuffer with WASAPI and LocalModelResolver; run Q4_K_M on RTX 1660 with Q8_0 v0.6.0 and 140V power. " +
                "Use Next.js with PostgreSQL and OAuth. Files: requirements.txt and text_rules; tools sherpa-onnx and cohere-transcribe. " +
                "Also UIA IPC API VRAM CPU GPU GTX PyTorch. e.g. well-known ordinary prose here. " +
                "http://example.com user@example.com sk-abc123456 ghp_abcdef123456 9f86d081884c7d659a2feaa0c55ad015a3bf4f1b " +
                "password=abc Bearer secretToken12345 Xk9mP2qR7tL4vN8wZ3yB6cF1D5eG7hJ9",
                48);
            string[] expected = {
                "MicLevelMeter.cs", "transcribe.cpp", "GitHub", "TakeAudioBuffer", "WASAPI", "LocalModelResolver",
                "Q4_K_M", "RTX", "Q8_0", "v0.6.0", "140V", "Next.js", "PostgreSQL", "OAuth", "requirements.txt",
                "text_rules", "sherpa-onnx", "cohere-transcribe", "UIA", "IPC", "API", "VRAM", "CPU", "GPU",
                "GTX", "PyTorch"
            };
            for (int i = 0; i < expected.Length; i++)
                Check(terms.Contains(expected[i]), "context vocabulary extracts " + expected[i]);
            string[] rejected = { "I", "A", "AM", "PM", "OK", "Visual", "Studio", "Code", "the", "ordinary", "prose", "e.g", "well-known" };
            for (int i = 0; i < rejected.Length; i++)
                Check(!terms.Contains(rejected[i]), "context vocabulary skips plain word " + rejected[i]);
            for (int i = 0; i < terms.Count; i++)
            {
                string term = terms[i];
                Check(term != "secretToken12345" && term != "password" && term != "abc" && term != "Bearer"
                    && term.IndexOf("example", StringComparison.OrdinalIgnoreCase) < 0
                    && term.IndexOf("sk-", StringComparison.OrdinalIgnoreCase) < 0
                    && term.IndexOf("ghp_", StringComparison.OrdinalIgnoreCase) < 0
                    && term.IndexOf("9f86d081", StringComparison.OrdinalIgnoreCase) < 0
                    && term != "Xk9mP2qR7tL4vN8wZ3yB6cF1D5eG7hJ9",
                    "context vocabulary skips URLs, emails and secrets: " + term);
            }

            ContextTermList rich = ContextVocabularyExtractor.Extract("WASAPI", "we use wasapi and Wasapi and wasapi again");
            int wasapiMatches = 0;
            for (int i = 0; i < rich.Count; i++)
                if (String.Equals(rich[i], "wasapi", StringComparison.OrdinalIgnoreCase)) wasapiMatches++;
            Check(wasapiMatches == 1 && rich.Contains("WASAPI"), "context vocabulary dedupes case-insensitively preferring richest casing");

            ContextTermList empty = ContextVocabularyExtractor.Extract("OK AM PM A I", "the and you are not today");
            Check(empty.Count == 0, "context vocabulary ignores stop acronyms and ordinary words");
            Check(ContextVocabularyExtractor.Extract(null, null).Count == 0, "context vocabulary handles null inputs");
            Check(ContextVocabularyExtractor.Extract("MicLevelMeter.cs GitHub", "WASAPI PyTorch", 0).Count == 0, "zero maxTerms yields none");
            ContextTermList capped = ContextVocabularyExtractor.Extract("MicLevelMeter.cs transcribe.cpp GitHub", "WASAPI PyTorch", 2);
            Check(capped.Count == 2 && capped.Length == 2 && capped[0] == "MicLevelMeter.cs" && capped[1] == "transcribe.cpp",
                "context vocabulary respects maxTerms cap");
            string[] converted = ContextVocabularyExtractor.Extract("MicLevelMeter.cs", "");
            Check(converted.Length == 1 && converted[0] == "MicLevelMeter.cs", "context vocabulary list converts to string array");
            ContextTermList modelTerms = ContextVocabularyExtractor.Extract("", "Run cohere-transcribe-2.0-Q8_0 locally; see example.com and DEADBEEF.");
            Check(modelTerms.Contains("cohere-transcribe-2.0-Q8_0") && !modelTerms.Contains("example.com")
                && !modelTerms.Contains("DEADBEEF"), "context vocabulary keeps model ids and skips domains and hex-looking words");

            ContextTermList titleTerms = ContextVocabularyExtractor.Extract(
                "Main.cs - Program.cs - Index.ts - Visual Studio Code - Settings Document Window File Test Build Status Update Release", "");
            Check(titleTerms.Contains("Main.cs") && titleTerms.Contains("Program.cs") && titleTerms.Contains("Index.ts"),
                "context vocabulary keeps filenames in titles with extensions");
            string[] plainTitleWords = { "Main", "Program", "Index", "Visual", "Studio", "Code",
                "Settings", "Document", "Window", "File", "Test", "Build", "Status", "Update", "Release" };
            for (int i = 0; i < plainTitleWords.Length; i++)
                Check(!titleTerms.Contains(plainTitleWords[i]),
                    "context vocabulary does not extract plain capitalized title word " + plainTitleWords[i]);
        }

        private static void TestContextPipeline()
        {
            TextPipeline pipeline = new TextPipeline(new TextRules());
            bool enter, lineBreak;
            string result = pipeline.ApplyWithContext("we use wasapi now", new string[] { "WASAPI" }, out enter, out lineBreak);
            Check(result == "we use WASAPI now" && !enter && !lineBreak, "exact context term restores casing");
            Check(pipeline.ApplyWithContext("open takeaudiobuffer now", new string[] { "TakeAudioBuffer" }) == "open TakeAudioBuffer now",
                "exact context term restores camelCase");
            Check(pipeline.ApplyWithContext("open take audio buffer now", new string[] { "TakeAudioBuffer" }) == "open TakeAudioBuffer now",
                "space-split join restores camelCase term");
            Check(pipeline.ApplyWithContext("show mic level meter dot cs now", new string[] { "MicLevelMeter.cs" }) == "show MicLevelMeter.cs now",
                "spoken dot join restores filename");
            Check(pipeline.ApplyWithContext("show mic level meter.cs now", new string[] { "MicLevelMeter.cs" }) == "show MicLevelMeter.cs now",
                "space-split filename join");
            Check(pipeline.ApplyWithContext("open transcribe dot cpp now", new string[] { "transcribe.cpp" }) == "open transcribe.cpp now",
                "spoken dot join restores dotted term casing");
            Check(pipeline.ApplyLiveSafe("use wasapi now", new string[] { "WASAPI" }) == "use WASAPI now",
                "live-safe context restores exact term");
            Check(pipeline.ApplyLiveSafe("open transcribe dot cpp", new string[] { "transcribe.cpp" }) == "open transcribe.cpp",
                "live-safe context joins spoken dot");
            Check(pipeline.ApplyWithContext("show miclevelmeter.cs with wasapi", ContextVocabularyExtractor.Extract("MicLevelMeter.cs", "WASAPI")) ==
                "show MicLevelMeter.cs with WASAPI", "extracted context list feeds ApplyWithContext directly");

            ContextTermList mainTerms = ContextVocabularyExtractor.Extract("Main.cs - Visual Studio Code", "");
            Check(mainTerms.Contains("Main.cs") && !mainTerms.Contains("Main") && !mainTerms.Contains("Visual"),
                "filename title extracts only the dotted filename");
            Check(pipeline.ApplyWithContext("the main program is here", mainTerms) == "the main program is here",
                "filename context never rewrites ordinary word main");
            Check(pipeline.ApplyWithContext("open main dot cs now", mainTerms) == "open Main.cs now",
                "spoken filename joins to the extracted filename");
            Check(pipeline.ApplyWithContext("open main.cs now", mainTerms) == "open Main.cs now",
                "literal filename restores title casing");
            Check(pipeline.ApplyWithContext("the program failed", ContextVocabularyExtractor.Extract("Program.cs", "")) == "the program failed",
                "filename context never rewrites ordinary word program");
            Check(pipeline.ApplyWithContext("live speculative patcher", new string[] { "LiveSpeculativePatcher" }) == "LiveSpeculativePatcher",
                "camelCase multi-hump context term still joins spoken words");
            Check(pipeline.ApplyWithContext("the main program", new string[] { "Main", "Program", "Visual", "Studio", "Code" }) == "the main program",
                "plain capitalized context terms do not rewrite ordinary prose");

            string plain = "we should take a break today";
            Check(pipeline.ApplyWithContext(plain, new string[] { "WASAPI", "TakeAudioBuffer", "MicLevelMeter.cs" }) == pipeline.Apply(plain),
                "ordinary prose is not rewritten by context terms");
            string[] terms = { "WASAPI" };
            pipeline.ApplyWithContext("we use wasapi now", terms, out enter, out lineBreak);
            Check(terms.Length == 1 && terms[0] == "WASAPI", "context terms array is not mutated");
            Check(pipeline.Apply("we use wasapi now") == "we use wasapi now", "pipeline shared state is not mutated by context pass");
        }

        private static void TestCorrectionLearner()
        {
            CorrectionLearner learner = new CorrectionLearner();
            List<CorrectionSuggestion> ready = learner.ObserveEdit("I use wasapi for audio", "I use WASAPI for audio");
            Check(ready.Count == 0 && learner.PendingSuggestions.Count == 0, "one observation does not suggest");
            ready = learner.ObserveEdit("Please use wasapi today", "Please use WASAPI today");
            Check(ready.Count == 1 && ready[0].Heard == "wasapi" && ready[0].Replacement == "WASAPI" && ready[0].Count == 2,
                "second anchored observation becomes ready");
            Check(learner.PendingSuggestions.Count == 1, "pending suggestions include ready candidate");
            ready = learner.ObserveEdit("I use wasapi for audio", "I use WASAPI for audio");
            Check(ready.Count == 0 && learner.PendingSuggestions.Count == 1 && learner.PendingSuggestions[0].Count == 3,
                "already reported suggestion is not newly-ready again");
            List<CorrectionSuggestion> snapshot = learner.PendingSuggestions;
            snapshot[0].Replacement = "CHANGED";
            Check(learner.PendingSuggestions[0].Replacement == "WASAPI", "pending snapshot is a copy");
            learner.MarkAccepted("wasapi", "WASAPI");
            Check(learner.PendingSuggestions.Count == 0, "accepted suggestion is removed");
            Check(learner.ObserveEdit("I use wasapi for audio", "I use WASAPI for audio").Count == 0
                && learner.ObserveEdit("I use wasapi for audio", "I use WASAPI for audio").Count == 0
                && learner.PendingSuggestions.Count == 0, "accepted pair stays silent");

            CorrectionLearner dismisser = new CorrectionLearner();
            List<CorrectionSuggestion> dismissed = dismisser.ObserveEdit("we use py torch here", "we use PyTorch here");
            Check(dismissed.Count == 0, "two-word heard pair needs two hits");
            dismissed = dismisser.ObserveEdit("we use py torch here", "we use PyTorch here");
            Check(dismissed.Count == 1 && dismissed[0].Heard == "py torch" && dismissed[0].Replacement == "PyTorch",
                "two-word heard normalizes with a space");
            dismisser.MarkDismissed(dismissed[0].Heard, dismissed[0].Replacement);
            Check(dismisser.PendingSuggestions.Count == 0, "dismissed suggestion is removed");
            Check(dismisser.ObserveEdit("we use py torch here", "we use PyTorch here").Count == 0
                && dismisser.ObserveEdit("we use py torch here", "we use PyTorch here").Count == 0
                && dismisser.PendingSuggestions.Count == 0, "dismissed pair stays silent");

            CorrectionLearner reject = new CorrectionLearner();
            reject.ObserveEdit("one two three four five", "one alpha beta gamma delta five");
            reject.ObserveEdit("one two three four five", "one alpha beta gamma delta five");
            Check(reject.PendingSuggestions.Count == 0, "major rewrite is ignored");
            reject.ObserveEdit("wasapi", "WASAPI");
            reject.ObserveEdit("wasapi", "WASAPI");
            Check(reject.PendingSuggestions.Count == 0, "correction without both anchors is ignored");
            reject.ObserveEdit("I use wasapi", "I use WASAPI");
            reject.ObserveEdit("I use wasapi", "I use WASAPI");
            Check(reject.PendingSuggestions.Count == 0, "correction without right anchor is ignored");
            reject.ObserveEdit("the cat sat", "the big cat sat");
            reject.ObserveEdit("the cat sat", "the big cat sat");
            reject.ObserveEdit("the big cat sat", "the cat sat");
            reject.ObserveEdit("the big cat sat", "the cat sat");
            Check(reject.PendingSuggestions.Count == 0, "insertions and deletions are ignored");
            reject.ObserveEdit("it costs 100 dollars", "it costs 200 dollars");
            reject.ObserveEdit("it costs 100 dollars", "it costs 200 dollars");
            Check(reject.PendingSuggestions.Count == 0, "numeric-only corrections are ignored");
            reject.ObserveEdit("the x cat", "the y cat");
            reject.ObserveEdit("the x cat", "the y cat");
            Check(reject.PendingSuggestions.Count == 0, "very short corrections are ignored");
            reject.ObserveEdit("use wasapi, now", "use wasapi now");
            reject.ObserveEdit("use wasapi, now", "use wasapi now");
            reject.ObserveEdit("use foo-bar now", "use foobar now");
            reject.ObserveEdit("use foo-bar now", "use foobar now");
            Check(reject.PendingSuggestions.Count == 0, "identical-ignoring-punctuation pairs are ignored");
            reject.ObserveEdit("my key is very secret here", "my key is sk-abc123456 here");
            reject.ObserveEdit("my key is very secret here", "my key is sk-abc123456 here");
            reject.ObserveEdit("my key is very secret here", "my key is ghp_abcdef123456 here");
            reject.ObserveEdit("my key is very secret here", "my key is ghp_abcdef123456 here");
            reject.ObserveEdit("my key is very secret here", "my key is sk-proj-xyz123 here");
            reject.ObserveEdit("my key is very secret here", "my key is sk-proj-xyz123 here");
            reject.ObserveEdit("my contact is old one here", "my contact is user@localhost here");
            reject.ObserveEdit("my contact is old one here", "my contact is user@localhost here");
            reject.ObserveEdit("my site is old one here", "my site is example.com here");
            reject.ObserveEdit("my site is old one here", "my site is example.com here");
            string longWord = new string('x', 41);
            reject.ObserveEdit("my value is old one here", "my value is " + longWord + " here");
            reject.ObserveEdit("my value is old one here", "my value is " + longWord + " here");
            Check(reject.PendingSuggestions.Count == 0, "secret, email and long replacements are ignored");

            CorrectionLearner bounded = new CorrectionLearner();
            for (int i = 0; i < 70; i++)
            {
                char a = (char)('a' + (i % 26));
                char b = (char)('a' + ((i / 26) % 26));
                string heardWord = "old" + a + b + "word";
                string newWord = "New" + char.ToUpperInvariant(a) + b + "Word";
                string delivered = "prefix " + heardWord + " suffix";
                string observed = "prefix " + newWord + " suffix";
                bounded.ObserveEdit(delivered, observed);
                bounded.ObserveEdit(delivered, observed);
            }
            Check(bounded.PendingSuggestions.Count > 0 && bounded.PendingSuggestions.Count <= 64,
                "correction candidates are bounded to 64 recent pairs");
        }

        private static void TestCorrectionLearnerV2()
        {
            CorrectionLearner dedup = new CorrectionLearner();
            for (int poll = 0; poll < 3; poll++)
            {
                List<CorrectionSuggestion> ready = dedup.ObserveDelivery(101, "I use momo for audio today", "I use Murmur for audio today", false, false);
                Check(ready.Count == 0, "same delivery poll does not become ready");
            }
            Check(dedup.PendingSuggestions.Count == 0 && dedup.GroupedSuggestions.Count == 0 && dedup.ReadySuggestionCount == 0,
                "repeated polls of one delivery count as one observation");
            dedup.ObserveDelivery(102, "We use momo here now please", "We use Murmur here now please", false, false);
            Check(dedup.PendingSuggestions.Count == 1 && dedup.PendingSuggestions[0].Count == 2,
                "second distinct delivery makes the alias ready");
            Check(dedup.ReadySuggestionCount == 1 && dedup.GroupedSuggestions.Count == 1, "ready alias forms one grouped suggestion");
            Check(dedup.PendingChecks.Count == 2, "pending queue holds both deliveries");

            CorrectionLearner grouped = new CorrectionLearner();
            grouped.ObserveDelivery(201, "I use momo for audio today", "I use Murmur for audio today", false, false);
            grouped.ObserveDelivery(202, "We use mama here now please", "We use Murmur here now please", false, false);
            Check(grouped.PendingSuggestions.Count == 0, "single observations are not alias-ready");
            Check(grouped.ReadySuggestionCount == 1 && grouped.GroupedSuggestions.Count == 1, "two mishearings group under one target");
            GroupedCorrectionSuggestion group = grouped.GroupedSuggestions[0];
            Check(group.TargetTerm == "Murmur" && group.Aliases.Count == 2, "group lists both mishearings");
            bool sawMamaCommon = false;
            bool sawMomoPlain = false;
            for (int i = 0; i < group.Aliases.Count; i++)
            {
                if (group.Aliases[i].Heard == "mama")
                    sawMamaCommon = group.Aliases[i].IsCommonWord && !group.Aliases[i].SelectedByDefault;
                if (group.Aliases[i].Heard == "momo")
                    sawMomoPlain = !group.Aliases[i].IsCommonWord && group.Aliases[i].ObservationCount == 1;
            }
            Check(sawMamaCommon && sawMomoPlain, "common mishearing is flagged and not preselected");
            grouped.MarkAccepted("Murmur", new string[] { "momo" });
            Check(grouped.GroupedSuggestions.Count == 0 && grouped.ReadySuggestionCount == 0,
                "accepting one alias un-readies single-alias group");
            Check(grouped.ObserveDelivery(203, "I use momo for audio today", "I use Murmur for audio today", false, false).Count == 0
                && grouped.ObserveDelivery(204, "We use momo here now please", "We use Murmur here now please", false, false).Count == 0
                && grouped.GroupedSuggestions.Count == 0, "accepted grouped alias stays silent");

            CorrectionLearner dismisser = new CorrectionLearner();
            dismisser.ObserveDelivery(301, "I use momo for audio today", "I use Murmur for audio today", false, false);
            dismisser.ObserveDelivery(302, "We use mama here now please", "We use Murmur here now please", false, false);
            dismisser.DismissAlias("mama", "Murmur");
            Check(dismisser.GroupedSuggestions.Count == 0, "dismissing one alias leaves a single-alias group unready");

            CorrectionLearner targetDismiss = new CorrectionLearner();
            targetDismiss.ObserveDelivery(401, "I use momo for audio today", "I use WASAPI for audio today", false, false);
            targetDismiss.ObserveDelivery(402, "We use momo here now please", "We use WASAPI here now please", false, false);
            Check(targetDismiss.ReadySuggestionCount == 1, "target ready before dismiss target");
            targetDismiss.DismissTarget("WASAPI");
            Check(targetDismiss.GroupedSuggestions.Count == 0 && targetDismiss.PendingSuggestions.Count == 0,
                "dismiss target clears the whole group");

            CorrectionLearner start = new CorrectionLearner();
            start.ObserveDelivery(501, "mama is really great today", "Murmur is really great today", true, false);
            start.ObserveDelivery(502, "mama works really well today", "Murmur works really well today", true, false);
            Check(start.PendingSuggestions.Count == 1 && start.PendingSuggestions[0].Heard == "mama",
                "sentence-start boundary anchor with two right words learns");

            CorrectionLearner end = new CorrectionLearner();
            end.ObserveDelivery(601, "I really like mama", "I really like Murmur", false, true);
            end.ObserveDelivery(602, "We really like mama", "We really like Murmur", false, true);
            Check(end.PendingSuggestions.Count == 1 && end.PendingSuggestions[0].Replacement == "Murmur",
                "sentence-end boundary anchor with two left words learns");

            CorrectionLearner noBoundary = new CorrectionLearner();
            noBoundary.ObserveDelivery(701, "mama is really great today", "Murmur is really great today", false, false);
            noBoundary.ObserveDelivery(702, "mama works really well today", "Murmur works really well today", false, false);
            Check(noBoundary.PendingSuggestions.Count == 0, "boundary correction without verified boundary is ignored");

            CorrectionLearner appended = new CorrectionLearner();
            appended.ObserveDelivery(801, "I really like mama", "I really like mama at home today", false, true);
            appended.ObserveDelivery(802, "We really like mama", "We really like mama at home today", false, true);
            Check(appended.PendingSuggestions.Count == 0, "appended typing after unchanged dictation is not a correction");

            CorrectionLearner endAppend = new CorrectionLearner();
            endAppend.ObserveDelivery(901, "I really like mama", "I really like Murmur and then typed more", false, true);
            endAppend.ObserveDelivery(902, "We really like mama", "We really like Murmur and then typed more", false, true);
            Check(endAppend.PendingSuggestions.Count == 1, "end boundary tolerates typing appended after the correction");

            CorrectionLearner queue = new CorrectionLearner();
            string longDelivered = new string('x', 600);
            queue.TrackDelivery(1, longDelivered, new IntPtr(10), new IntPtr(11), "editor-1");
            for (long id = 2; id <= 9; id++) queue.TrackDelivery(id, "short delivered text " + id, IntPtr.Zero, IntPtr.Zero, null);
            Check(queue.PendingChecks.Count == 8, "pending queue is bounded to eight deliveries");
            bool sawFirst = false;
            bool sawNinth = false;
            for (int i = 0; i < queue.PendingChecks.Count; i++)
            {
                if (queue.PendingChecks[i].DeliveryId == 1) sawFirst = true;
                if (queue.PendingChecks[i].DeliveryId == 9) sawNinth = true;
            }
            Check(!sawFirst && sawNinth, "oldest pending delivery is evicted without clobbering newer ones");

            CorrectionLearner suffix = new CorrectionLearner();
            suffix.TrackDelivery(1, longDelivered, IntPtr.Zero, IntPtr.Zero, null);
            Check(suffix.PendingChecks.Count == 1 && suffix.PendingChecks[0].DeliveredSuffix.Length == 512,
                "delivered suffix is bounded to 512 chars");
            Check(suffix.PendingChecks[0].PollCount == 0
                && suffix.PendingChecks[0].NextPollUtc - suffix.PendingChecks[0].DeliveredUtc == TimeSpan.FromSeconds(7),
                "first poll is scheduled seven seconds out");
            suffix.ObserveDelivery(1, "I use momo for audio today", "I use Murmur for audio today", false, false);
            Check(suffix.PendingChecks[0].PollCount == 1
                && suffix.PendingChecks[0].NextPollUtc - suffix.PendingChecks[0].DeliveredUtc == TimeSpan.FromSeconds(25),
                "second poll is scheduled twenty-five seconds out");
            Check(!suffix.PendingChecks[0].Expired, "one poll does not finish the check");
            Check(suffix.ObserveDelivery(1, null, null, false, false).Count == 0 && suffix.PendingChecks[0].PollCount == 2
                && !suffix.PendingChecks[0].Expired
                && suffix.PendingChecks[0].NextPollUtc - suffix.PendingChecks[0].DeliveredUtc == TimeSpan.FromSeconds(90),
                "third poll is scheduled ninety seconds out, even after an unreadable one");
            for (int i = 0; i < 2; i++)
            {
                suffix.ObserveDelivery(1, "I use momo for audio today", "I use Murmur for audio today", false, false);
                Check(suffix.PendingChecks[0].PollCount == 3 && suffix.PendingChecks[0].Expired, "the third poll is the last");
            }
            CorrectionLearner late = new CorrectionLearner();
            for (long id = 1; id <= 2; id++)
            {
                late.ObserveDelivery(id, null, null, false, false);
                late.ObserveDelivery(id, null, null, false, false);
                late.ObserveDelivery(id, "I use momo for audio today", "I use Murmur for audio today", false, false);
            }
            Check(late.ReadySuggestionCount == 1, "a correction first seen by the last poll is learned");

            CorrectionLearner cleared = new CorrectionLearner();
            cleared.ObserveDelivery(1001, "I use momo for audio today", "I use Murmur for audio today", false, false);
            cleared.ObserveDelivery(1002, "We use mama here now please", "We use Murmur here now please", false, false);
            Check(cleared.ReadySuggestionCount == 1 && cleared.PendingChecks.Count == 2, "group ready before clear");
            cleared.ClearPending();
            Check(cleared.PendingChecks.Count == 0 && cleared.PendingSuggestions.Count == 0
                && cleared.GroupedSuggestions.Count == 0 && cleared.ReadySuggestionCount == 0,
                "clear pending invalidates in-flight checks and suggestions");
            cleared.ObserveDelivery(1001, "I use momo for audio today", "I use Murmur for audio today", false, false);
            Check(cleared.PendingSuggestions.Count == 0 && cleared.GroupedSuggestions.Count == 0,
                "cleared delivery observation starts fresh");
        }

        private static void TestTextPunctuation(string baseDir)
        {
            TextRules balancedRules = new TextRules();
            Check(balancedRules.PunctuationMode == PunctuationMode.Balanced, "text rules punctuation defaults to Balanced");
            TextPipeline balanced = new TextPipeline(balancedRules);
            Check(balanced.Apply("between dictation. and okay") == "between dictation and okay", "balanced repairs seam before lowercase and");
            Check(balanced.Apply("in terms of. corrections") == "in terms of corrections", "balanced repairs seam after of");
            Check(balanced.Apply("what I had to do. to fix it") == "what I had to do to fix it", "balanced repairs seam before to");
            Check(balanced.Apply("Yes. That works.") == "Yes. That works.", "balanced keeps crisp sentences");
            Check(balanced.Apply("Stop. And listen.") == "Stop. And listen.", "balanced keeps imperative");
            Check(balanced.Apply("Install Node.js. then restart.") == "Install Node.js. then restart.", "balanced keeps protected technical token");
            Check(balanced.Apply("Version 2.0. That works.") == "Version 2.0. That works.", "balanced keeps version number");
            Check(balanced.Apply("So far, so good, but.") == "So far, so good, but.", "balanced leaves trailing incomplete clause");
            Check(balanced.Apply("Dr. Smith went home. He smiled.") == "Dr. Smith went home. He smiled.", "balanced keeps abbreviation");

            TextRules fewerRules = new TextRules();
            fewerRules.PunctuationMode = PunctuationMode.FewerBreaks;
            TextPipeline fewer = new TextPipeline(fewerRules);
            Check(fewer.Apply("So far, so good, but. Sometimes I wonder.") == "So far, so good, but sometimes I wonder.",
                "fewer breaks softens incomplete but before safe lowercase starter");
            Check(fewer.Apply("in terms of. corrections") == "in terms of corrections", "fewer breaks repairs seam before lowercase");
            Check(fewer.Apply("That is what the money is for. James will pay it.") == "That is what the money is for. James will pay it.",
                "fewer breaks preserves sentence ending in preposition and proper name");
            Check(fewer.Apply("I know who she works with. Sarah told me.") == "I know who she works with. Sarah told me.",
                "fewer breaks preserves sentence ending in with and proper name");
            Check(fewer.Apply("I think it's working. And sometimes it pauses.") == "I think it's working, and sometimes it pauses.",
                "fewer breaks downgrades continuation And");
            Check(fewer.Apply("It stops typing. Because I spoke fast.") == "It stops typing, because I spoke fast.",
                "fewer breaks downgrades Because");
            Check(fewer.Apply("Stop. And listen.") == "Stop. And listen.", "fewer breaks keeps one-word imperative break");
            Check(fewer.Apply("Yes. That works.") == "Yes. That works.", "fewer breaks keeps crisp yes");
            Check(fewer.Apply("Install Node.js. then restart.") == "Install Node.js. then restart.", "fewer breaks keeps protected token");
            Check(fewer.Apply("It was made of. I think so.") == "It was made of. I think so.", "fewer breaks respects pronoun I");
            foreach (string time in new string[] { "3 pm", "3 p.m" })
            {
                string afterTime = "It ended at " + time + ". We left. And then we stayed home late.";
                Check(fewer.Apply(afterTime) == afterTime, "fewer breaks starts a new sentence after " + time);
            }
            StringBuilder longSentence = new StringBuilder();
            for (int w = 0; w < 30; w++)
            {
                if (w > 0) longSentence.Append(' ');
                longSentence.Append('w');
                longSentence.Append((char)('a' + w / 26));
                longSentence.Append((char)('a' + w % 26));
            }
            string longInput = longSentence.ToString() + ". And more text follows here.";
            Check(fewer.Apply(longInput) == longInput, "fewer breaks avoids very long run-ons");

            TextRules minimalRules = new TextRules();
            minimalRules.PunctuationMode = PunctuationMode.Minimal;
            TextPipeline minimal = new TextPipeline(minimalRules);
            Check(minimal.Apply("I think it works. Sometimes it pauses.") == "I think it works, sometimes it pauses.",
                "minimal softens mid-take period before safe starter");
            Check(minimal.Apply("I went to the shop. London was really cold.") == "I went to the shop. London was really cold.",
                "minimal never lowercases proper names like London");
            Check(minimal.Apply("Please do not delete the file. Stop the server now.") == "Please do not delete the file. Stop the server now.",
                "minimal never merges imperative Stop sentence");
            Check(minimal.Apply("Yes. That works.") == "Yes. That works.", "minimal keeps one-word sentence break");
            Check(minimal.Apply("Really? Yes it works. Now we ship!") == "Really? Yes it works, now we ship!",
                "minimal keeps question and exclamation");
            Check(minimal.Apply("Install Node.js. then restart.") == "Install Node.js. then restart.", "minimal keeps protected token");

            TextRules replacementProtect = new TextRules();
            replacementProtect.Replacements.Add(new ReplacementRule { From = "alex tag", To = "Alex. npm rocks." });
            TextPipeline replacementPipeline = new TextPipeline(replacementProtect);
            Check(replacementPipeline.Apply("alex tag") == "Alex. npm rocks.",
                "balanced punctuation stage protects replacement literal spans");
            Check(replacementPipeline.ApplyLiveSafe("alex tag") == "Alex. npm rocks.",
                "live-safe punctuation stage protects replacement literal spans");

            TextRules verbatimRules = new TextRules();
            verbatimRules.Verbatim = true;
            verbatimRules.PunctuationMode = PunctuationMode.Minimal;
            TextPipeline verbatimPipeline = new TextPipeline(verbatimRules);
            Check(verbatimPipeline.Apply("between dictation. and okay") == "between dictation. and okay",
                "verbatim leaves punctuation untouched");
            Check(balanced.ApplyLiveSafe("between dictation. and okay") == "between dictation and okay",
                "live safe applies balanced seam repair");
            Check(balanced.ApplyLiveSafe(balanced.ApplyLiveSafe("between dictation. and okay")) == "between dictation and okay",
                "live safe punctuation is idempotent");
            Check(fewer.ApplyLiveSafe("I think it's working. And sometimes it pauses.") == "I think it's working, and sometimes it pauses.",
                "live safe merges sentences like the final pass");

            // A pause is no "...": gone where the sentence goes on, else a full stop that the mode may soften.
            // heard | Balanced | FewerBreaks | Minimal (null: the same)
            string[][] pauses = {
                new[] { "We can... do it tomorrow.", "We can do it tomorrow.", null, null },
                new[] { "We can\u2026 do it tomorrow\u2026", "We can do it tomorrow.", null, null },
                new[] { "We can \u2026 do it \u2026and go.", "We can do it and go.", null, null },
                new[] { "It is late, \u2026 and dark.", "It is late and dark.", null, null },
                new[] { "Fine but... It is late.", "Fine but. It is late.", "Fine but it is late.", "Fine but it is late." },
                new[] { "Fine but... I am late.", "Fine but. I am late.", "Fine but I am late.", "Fine but I am late." },
                new[] { "We went home... Then we slept...", "We went home. Then we slept.", null, "We went home, then we slept." },
                new[] { "We went home... London was cold.", "We went home. London was cold.", null, null },
                new[] { "No... it is fine.", "No it is fine.", null, null },
                new[] { "A... thing like that.", "A thing like that.", null, null },
                new[] { "Is it?... It is.", "Is it? It is.", null, null },
                new[] { "Is it...? It is...!", "Is it? It is!", null, null },
                new[] { "We stopped. .. The rain came.", "We stopped. The rain came.", null, "We stopped. The rain came." },
                new[] { "Tea, milk, etc... and cake.", "Tea, milk, etc. and cake.", null, null },
                new[] { "Tea, milk, etc... Then cake.", "Tea, milk, etc. Then cake.", null, null },
                new[] { "We went home..., and slept.", "We went home, and slept.", null, null },
                new[] { "... and then we left.", "and then we left.", null, null },
                new[] { ". Then we left.", "Then we left.", null, null },
                new[] { "...", "", null, null },
                new[] { "We paid... 20 pounds.", "We paid 20 pounds.", null, null },
                new[] { "We need Node.js... and npm.", "We need Node.js and npm.", null, null },
                new[] { "It is from 1...10 and 1\u202610.", "It is from 1...10 and 1\u202610.", null, null },
                new[] { "Call f(...args) or f(...) there.", "Call f(...args) or f(...) there.", null, null },
                new[] { "...args is right.", "...args is right.", null, null },
                new[] { "Go to ..\\src or ../src now.", "Go to ..\\src or ../src now.", null, null },
                new[] { "Run `a ... b` now.", "Run `a ... b` now.", null, null },
                // The word before the pause is often said again after it.
                new[] { "I went to the... the shop.", "I went to the shop.", null, null },
                new[] { "We\u2026 we can, and... and... and then we go.", "We can, and then we go.", null, null },
                new[] { "No ... no, wait.", "No, wait.", null, null },
                new[] { "I went to the... um, the shop, and..., um and home.", "I went to the shop, and home.", null, null },
                new[] { "We went to the... um shop, and uh... um, slept.", "We went to the shop, and slept.", null, null },
                new[] { "We went home... Um, then we slept.", "We went home. Then we slept.", null, "We went home, then we slept." },
                new[] { "I... I think I'm... I'm late.", "I think I'm late.", null, null },
                new[] { "We met John... John said hello.", "We met John. John said hello.", null, null },
                new[] { "I think... I think so.", "I think. I think so.", null, null },
                new[] { "It is the...the place.", "It is the...the place.", null, null },
                new[] { "He knew that... that was late.", "He knew that that was late.", null, null },
                // After a word with a slash, too.
                new[] { "It is open 24/7... and free.", "It is open 24/7 and free.", null, null },
                new[] { "It is open 24/7..., and free\u2026, and/or...!", "It is open 24/7, and free, and/or!", null, null },
                new[] { "Ask him/her... Then go and/or\u2026", "Ask him/her. Then go and/or.", null, null },
                new[] { "Open src/app/main.cs... and C:\\work\\notes\u2026 now.", "Open src/app/main.cs and C:\\work\\notes now.", null, null },
                new[] { "Open src/... or \"src/app...\" now.", "Open src/... or \"src/app...\" now.", null, null },
            };
            foreach (string[] c in pauses)
            {
                for (int mode = 0; mode < 3; mode++)
                {
                    TextPipeline pipeline = new[] { balanced, fewer, minimal }[mode];
                    string expected = c[mode + 1] ?? c[1], applied = pipeline.Apply(c[0]), live = pipeline.ApplyLiveSafe(c[0]);
                    Check(applied == expected, "ellipsis: [" + c[0] + "] gave [" + applied + "] in mode " + mode);
                    Check(live == expected, "ellipsis while typing live: [" + c[0] + "] gave [" + live + "] in mode " + mode);
                    Check(pipeline.Apply(applied) == applied, "ellipsis: done once [" + applied + "]");
                }
            }
            Check(verbatimPipeline.Apply("We can... do it\u2026") == "We can... do it\u2026" && verbatimPipeline.ApplyLiveSafe("We can...") == "We can...",
                "verbatim keeps every ellipsis");
            TextRules dotRules = new TextRules();
            dotRules.Replacements.Add(new ReplacementRule { From = "three dots", To = "... yes" });
            string dots = new TextPipeline(dotRules).Apply("Type three dots now.");
            Check(dots == "Type... yes now.", "an ellipsis from a replacement stays [" + dots + "]");
            Check(TextPipeline.ApplyPunctuation("between dictation. and okay", PunctuationMode.Balanced) == "between dictation and okay",
                "static punctuation stage repairs seam");

            TextRules fuzzyRules = new TextRules();
            fuzzyRules.Vocabulary.Add(new VocabularyRule { Term = "Murmur" });
            TextPipeline fuzzy = new TextPipeline(fuzzyRules);
            Check(fuzzy.Apply("the murma app works") == "the Murmur app works", "fuzzy widened match finds Murmur from murma");
            Check(fuzzy.Apply("mama said murma today") == "mama said Murmur today", "fuzzy widening leaves common word mama alone");
            Check(TextPipeline.IsCommonEnglishWord("More") && TextPipeline.IsCommonEnglishWord("mama")
                && TextRules.IsCommonEnglishWord("mama")
                && !TextPipeline.IsCommonEnglishWord("murma") && !TextPipeline.IsCommonEnglishWord("momo"),
                "common english word check");

            string jsonPath = Path.Combine(baseDir, "punctuation-rules.json");
            TextRules jsonRules = new TextRules();
            jsonRules.PunctuationMode = PunctuationMode.Minimal;
            jsonRules.Save(jsonPath);
            Check(TextRules.Load(jsonPath).PunctuationMode == PunctuationMode.Minimal,
                "text rules punctuation mode roundtrips through JSON");
            TextRules parsed;
            string parseError;
            Check(TextRules.TryParse("{}", out parsed, out parseError) && parsed.PunctuationMode == PunctuationMode.Balanced,
                "text rules without punctuation mode default to Balanced");
            Check(TextRules.TryParse("{\"PunctuationMode\":\"FewerBreaks\"}", out parsed, out parseError)
                && parsed.PunctuationMode == PunctuationMode.FewerBreaks, "text rules parse punctuation mode");
        }

        private static TextRules NameRules(params string[] terms)
        {
            TextRules rules = new TextRules();
            foreach (string term in terms) rules.Vocabulary.Add(new VocabularyRule { Term = term });
            return rules;
        }

        // A misheard Claude, only for users who have the name in their vocabulary. Without it nothing changes.
        private static void TestMisheardName()
        {
            string[][] cases = {
                // heard | with the name in the vocabulary
                new[] { "I asked Cloud to water the plants.", "I asked Claude to water the plants." },
                new[] { "Then Cloud, who was late, said no.", "Then Claude, who was late, said no." },
                new[] { "We tried it with Cloud.", "We tried it with Claude." },
                new[] { "We liked Cloud's answer.", "We liked Claude's answer." },
                new[] { "After lunch, Cloud wrote the letter.", "After lunch, Claude wrote the letter." },
                new[] { "Use Cloud Code for the garden plan.", "Use Claude Code for the garden plan." },
                new[] { "We wrote it in Cloud Code and kept it in Cloud.", "We wrote it in Claude Code and kept it in Cloud." },
                new[] { "My friend claud and Claud again.", "My friend Claude and Claude again." },
                new[] { "Try cloud Opus, then cloud sonnet or Cloud Haiku.", "Try Claude Opus, then Claude sonnet or Claude Haiku." },
                new[] { "Cloud Opus wrote it.", "Claude Opus wrote it." },
                // Products, people, headings and the weather.
                new[] { "Google Cloud was down, and Julia Cloud knew why.", null },
                new[] { "We moved to Cloud Storage and Cloud Run.", null },
                new[] { "They read Cloud Atlas and Cloud Weekly.", null },
                new[] { "Cloud cover is low. Cloud drifts by.", null },
                new[] { "The Cloud was grey and our Cloud bill was high.", null },
                new[] { "A cloud hid the sun, so the cloud code waited.", null },
                new[] { "Cloudy skies, a McCloud film and the CLOUD team in multi-Cloud.", null },
                // Quoted text, paths and addresses.
                new[] { "Type `ask Cloud now` and open C:\\Notes\\Cloud\\plan.txt please.", null },
                new[] { "Open C:\\Notes\\a.txt with Cloud and `Cloud` and Cloud again.", "Open C:\\Notes\\a.txt with Claude and `Cloud` and Claude again." }
            };
            TextRules disabled = NameRules("Claude"), verbatim = NameRules("Claude");
            disabled.Vocabulary[0].Enabled = false;
            verbatim.Verbatim = true;
            TextPipeline none = new TextPipeline(new TextRules()), notEnabled = new TextPipeline(disabled), other = new TextPipeline(NameRules("Claudette"));
            TextPipeline exact = new TextPipeline(verbatim), name = new TextPipeline(NameRules("Claude")), longer = new TextPipeline(NameRules("Claude Code"));
            foreach (string[] c in cases)
            {
                string expected = c[1] ?? c[0];
                foreach (TextPipeline off in new[] { none, notEnabled, other })
                    Check(off.Apply(c[0]) == none.Apply(c[0]) && off.ApplyLiveSafe(c[0]) == c[0], "without the name nothing changes [" + off.Apply(c[0]) + "]");
                Check(exact.Apply(c[0]) == c[0] && exact.ApplyLiveSafe(c[0]) == c[0], "verbatim keeps [" + c[0] + "]");
                foreach (TextPipeline on in new[] { name, longer })
                {
                    Check(on.Apply(c[0]) == expected, "misheard name [" + on.Apply(c[0]) + "]");
                    // While typing live a last word is left as it is: the next one decides.
                    Check(on.ApplyLiveSafe(c[0] + " Then we left.") == expected + " Then we left.", "misheard name, live [" + on.ApplyLiveSafe(c[0] + " Then we left.") + "]");
                }
            }
            Check(name.ApplyLiveSafe("We tried it with Cloud") == "We tried it with Cloud" && name.ApplyLiveSafe("We tried it with Cloud.") == "We tried it with Cloud.",
                "a last word is not decided while typing live");

            // The user's own entries with the word decide for themselves.
            TextRules own = NameRules("Claude", "Birch Cloud");
            own.Replacements.Add(new ReplacementRule { From = "with cloud nine", To = "happy" });
            TextPipeline ownPipe = new TextPipeline(own);
            Check(ownPipe.Apply("We asked birch Cloud and Cloud.") == "We asked Birch Cloud and Claude.", "an own term with the word stays [" + ownPipe.Apply("We asked birch Cloud and Cloud.") + "]");
            Check(ownPipe.Apply("I am with Cloud nine.") == "I am happy.", "an own replacement with the word stays");

            // A longer term sounds like the ordinary words, too.
            Check(longer.Apply("We changed the cloud code today.") == "We changed the cloud code today.", "the cloud code is no name");
            Check(longer.Apply("We like cloud code today.") == "We like Claude Code today.", "without an article the longer term is still found");
            Check(longer.Apply("We wrote it in cloud code today.") == "We wrote it in Claude Code today.", "a small word before the longer term changes nothing");
            Check(longer.Apply("We wrote it with Google Cloud Code today.") == "We wrote it with Google Cloud Code today.", "a product keeps its name");
        }

        private static void TestVocabularyTeachingV2()
        {
            Check(VocabularyTeaching.IsCommonWordWarningNeeded("mama"), "common word warning for mama");
            Check(VocabularyTeaching.IsCommonWordWarningNeeded("More"), "common word warning for more");
            Check(VocabularyTeaching.IsCommonWordWarningNeeded("order"), "common word warning for order");
            Check(VocabularyTeaching.IsCommonWordWarningNeeded("cloud"), "common word warning for cloud");
            Check(!VocabularyTeaching.IsCommonWordWarningNeeded("momo"), "no common warning for momo");
            Check(!VocabularyTeaching.IsCommonWordWarningNeeded("murma"), "no common warning for murma");
            Check(!VocabularyTeaching.IsCommonWordWarningNeeded("open mama"), "phrase alias needs no common warning");
            Check(!VocabularyTeaching.IsCommonWordWarningNeeded(null) && !VocabularyTeaching.IsCommonWordWarningNeeded(""),
                "empty alias needs no warning");

            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "open mama") == "mama",
                "extract variant from prompted phrase");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur now", "Murmur", "open mama now") == "mama",
                "extract variant with anchors both sides");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "close mama") == null,
                "anchor mismatch is ambiguous");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "open the mama") == null,
                "word count mismatch is ambiguous");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("Murmur met Murmur", "Murmur", "mama met momo") == null,
                "repeated target is ambiguous");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "open Murmur") == null,
                "correct hearing extracts nothing");

            TextRules rules = new TextRules();
            VocabularyMergeResult created = VocabularyTeaching.MergeVocabularyAliases(rules, "Murmur", new string[] { "momo", "Mama", "momo" });
            Check(created.CreatedTerm && created.AddedAliases.Count == 2 && created.SkippedAlreadyKnown.Count == 0
                && !created.AtCap && created.Error == null, "merge creates term with deduped aliases");
            Check(rules.Vocabulary.Count == 1 && rules.Vocabulary[0].SoundsLike.Length == 2, "merge saves aliases on the rule");
            VocabularyMergeResult again = VocabularyTeaching.MergeVocabularyAliases(rules, "murmur", new string[] { "MOMO", "murmur" });
            Check(!again.CreatedTerm && again.AddedAliases.Count == 0 && again.SkippedAlreadyKnown.Count == 2
                && again.SkippedAlreadyKnown.Contains("murmur") && rules.Vocabulary[0].SoundsLike.Length == 2,
                "merge reports known and term-identical aliases without saving them");
            VocabularyMergeResult spellingOnly = VocabularyTeaching.MergeVocabularyAliases(rules, "Zebra", new string[0]);
            Check(spellingOnly.CreatedTerm && spellingOnly.AddedAliases.Count == 0 && rules.Vocabulary.Count == 2
                && rules.Vocabulary[1].SoundsLike.Length == 0, "merge supports spelling-only term with no aliases");

            TextRules cappedRules = new TextRules();
            string[] fifteen = new string[15];
            for (int i = 0; i < fifteen.Length; i++) fifteen[i] = "alias " + i;
            cappedRules.Vocabulary.Add(new VocabularyRule { Term = "Capped", SoundsLike = fifteen });
            VocabularyMergeResult capped = VocabularyTeaching.MergeVocabularyAliases(cappedRules, "Capped",
                new string[] { "first extra", "second extra" });
            Check(capped.AtCap && capped.AddedAliases.Count == 1 && cappedRules.Vocabulary[0].SoundsLike.Length == 16,
                "merge reports cap and adds up to sixteen");
        }

        private static void TestTextReplacements()
        {
            TextRules rules = new TextRules();
            rules.Replacements.Add(new ReplacementRule { From = "new", To = "fresh" });
            rules.Replacements.Add(new ReplacementRule { From = "new york", To = "NYC" });
            rules.Replacements.Add(new ReplacementRule { From = "NYC", To = "$City" });
            rules.Replacements.Add(new ReplacementRule { From = "York city", To = "overlap" });
            rules.Replacements.Add(new ReplacementRule { From = "city", To = "metro" });
            rules.Replacements.Add(new ReplacementRule { From = "next", To = "ignored", Enabled = false });
            rules.Replacements.Add(new ReplacementRule { From = "ignore me", To = "" });
            rules.Replacements.Add(new ReplacementRule { From = "literal", To = "  exact  spacing !  " });
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("NEW YORK city, New, NYC, Newark, next, ignore me please.") ==
                "NYC metro, fresh, $City, Newark, next, please.", "replacements are whole-word, longest first, left-to-right and do not re-match");
            Check(pipeline.Apply("newish renew new's new_york ønew newé") ==
                "newish renew new's new_york ønew newé", "replacements do not match parts of words, contractions or identifiers");
            Check(pipeline.Apply("literal") == "  exact  spacing !  ", "replacement output keeps its exact spacing");
            rules.Replacements[0].To = "changed";
            Check(pipeline.Apply("new") == "fresh", "pipeline owns a snapshot of the rules");
        }

        private static void TestTextVocabulary()
        {
            TextRules rules = new TextRules();
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana Labs" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Whare" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Place" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Dork" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "JetBrains", SoundsLike = new string[] { "jet brains" }, Enabled = false });
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("pytorch, pie torch, kubernetis, grafana lobs; jet brains") ==
                "PyTorch, pie torch, Kubernetes, Grafana Labs; jet brains", "vocabulary casing, single and multi-word fuzzy matching, word count and disabled rule");
            Check(pipeline.Apply("where plice dorke kubernationzzzz tubernetes kubernetisé kubernetis_cli grafana, lobs") ==
                "where plice dorke kubernationzzzz tubernetes kubernetisé kubernetis_cli Grafana, lobs",
                "fuzzy rejects common source and target words, short targets, excess distance, unequal Soundex, and partial or interrupted words");
            rules.Vocabulary[0].SoundsLike = new string[] { "pie torch" };
            rules.Replacements.Add(new ReplacementRule { From = "pytorch project", To = "PyTorch repo" });
            rules.FuzzyVocabulary = false;
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("PIE TORCH project, pytorch, kubernetis, pypytorch") ==
                "PyTorch repo, PyTorch, kubernetis, pypytorch", "explicit aliases cross word counts, feed replacements and work without fuzzy matching");
            rules.FuzzyVocabulary = true;
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetos" });
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("kubernetis KUBERNETOS") == "kubernetis Kubernetos", "equal fuzzy scores preserve the input and exact casing wins");

            rules = new TextRules();
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetiss" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            Check(new TextPipeline(rules).Apply("kubernetis") == "kubernetis", "normalized scores less than 0.05 apart are ambiguous");
            rules.Vocabulary[0].Term = "Kubernetoss";
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            Check(new TextPipeline(rules).Apply("kubernetis") == "Kubernetes", "a clear winner survives duplicate entries");

            rules = TechnicalVocabulary();
            pipeline = new TextPipeline(rules);
            string[] ordinary = {
                "We placed the modern cabinet by the window, then walked toward the garden.",
                "The economy changed as the market recovered and more people started to travel.",
                "She heard a rumor about a packet in the purple basket by the door.",
                "Each parent kept the room warm and brought a torch for the walk home.",
                "We should post the sequel and collect the work in the morning."
            };
            foreach (string sentence in ordinary)
                Check(pipeline.Apply(sentence) == sentence, "technical vocabulary preserves ordinary text: " + sentence);
            Check(pipeline.Apply("kubernetis, postgress sequel, pie torch") == "Kubernetes, PostgreSQL, PyTorch",
                "a close phonetic match and explicit sounds-like entries resolve technical terms");
            Check(pipeline.Apply("Kubectl uses NPM and ios. KUBECTL calls api.") == "kubectl uses npm and iOS. kubectl calls API.",
                "display casing wins at either sentence start and preserves internal case and acronyms");
            Check(pipeline.Apply("Um, kubectl uses api.") == "kubectl uses API.", "display casing wins after filler removal");
            Check(pipeline.Apply("pytorchs kubernetess mur murs murmurs apis kubectlS") ==
                "pytorchs kubernetess mur murs Murmurs APIs kubectlS", "simple plurals retain s and unsupported plurals stay untouched");
            Check(pipeline.Apply("kubernetes's PYTORCH’S PyTorch's kubectl's") == "Kubernetes's PyTorch’s PyTorch's kubectl's",
                "possessives retain their apostrophe style and append lowercase s");
            Check(pipeline.Apply("kubernetis; kubernetis, `code` kubernetis; kubernetis; pie torch") ==
                "Kubernetes; Kubernetes, `code` Kubernetes; kubernetis; PyTorch", "fuzzy cap spans the whole transcript and excludes explicit aliases");

            rules.Vocabulary.Add(new VocabularyRule { Term = "Econamy" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Modarn Zarmur" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Anyth Ong" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kana", SoundsLike = new string[] { "kah nah" } });
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("economy, modern zarrmur, anyth ing, kanah; kah nah") ==
                "economy, modern zarrmur, anyth ing, kanah; Kana", "common words block fuzzy changes and short terms require an explicit alias");
            Check(pipeline.Apply("grafanna labs") == "grafanna labs", "unconfigured phrases remain untouched");
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana Project" });
            Check(new TextPipeline(rules).Apply("grafanna project") == "Grafana Project",
                "a non-common phrase can preserve a common component while correcting another word");

            rules.Vocabulary.Add(new VocabularyRule { Term = "WASAPI" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "MicLevelMeter.cs", SoundsLike = new[] { "miclevermeter.cs", "mic level meter dot cs" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "sherpa-onnx", SoundsLike = new[] { "sherpa onyx" } });
            rules.Replacements.Add(new ReplacementRule { From = "readme.txt", To = "README.md" });
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("Wasapi or wasapi, with Sherpa Onyx and miclevermeter.cs.") ==
                "WASAPI or WASAPI, with sherpa-onnx and MicLevelMeter.cs.", "casing and explicit aliases work with technical terms");
            Check(pipeline.Apply("open mic level meter dot cs or readme.txt.") == "open MicLevelMeter.cs or README.md.",
                "spoken filename aliases and exact replacements work");
            const string similar = "kubernetis.cs .kubernetis .miclevermeter.cs old.miclevermeter.cs miclevermeter.cs.bak docs/readme.txt \"miclevermeter.cs\" `readme.txt`";
            Check(pipeline.Apply(similar) == similar, "fuzzy and partial explicit filename matches stay protected");
        }

        private static TextRules TechnicalVocabulary()
        {
            TextRules rules = new TextRules();
            foreach (string term in new string[] { "Kubernetes", "Murmur", "Parakeet", "Vulkan", "OAuth", "kubectl", "npm", "iOS", "API" })
                rules.Vocabulary.Add(new VocabularyRule { Term = term });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PostgreSQL", SoundsLike = new string[] { "postgress sequel" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch", SoundsLike = new string[] { "pie torch" } });
            return rules;
        }

        private static void TestTextProtectedSpans()
        {
            TextRules rules = TechnicalVocabulary();
            foreach (string term in new string[] { "Localhost", "Example", "Usr", "Src", "Config", "PM", "MAY", "ABC1234", "Project",
                "MURMURCLIENT", "KUBERNETES_CLIENT", "KUBERNETESCONFIG", "PYTORCHMODEL", "KUBECTLCLIENT", "4096", "07:30", "2026-12-10" })
                rules.Vocabulary.Add(new VocabularyRule { Term = term });
            rules.Replacements.Add(new ReplacementRule { From = "kubernetes", To = "changed" });
            rules.Replacements.Add(new ReplacementRule { From = "path", To = "location" });
            rules.Replacements.Add(new ReplacementRule { From = "Force", To = "Overwrite" });
            rules.Replacements.Add(new ReplacementRule { From = "v", To = "verbose" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "config.json", SoundsLike = new[] { "config.txt" } });
            for (int i = 0; i < 1950; i++)
                rules.Vocabulary.Add(new VocabularyRule { Term = "Technical" + (char)('a' + i / (26 * 26)) +
                    (char)('a' + i / 26 % 26) + (char)('a' + i % 26) });
            TextPipeline pipeline = new TextPipeline(rules);
            string[] corpus = {
                @"C:\src\kubernetis\config.cs /usr/local/kubernetis ./pytorch ~/kubernetes ../../config src/project/kubernetis.cs C:\ ./ ~/",
                @"\\server\pytorch 'C:\my project\pytorch' ""/usr/my project/kubernetis""",
                "https://example.com/kubernetis http://localhost:3000/pytorch www.example.com/pytorch example.com/kubernetis",
                "pytorch@example.com pytorch!tag@example.com postgress.sequel+config@example.org",
                "--pytorch --kubernetis --config=kubernetis murmurClient kubernetes_client kubernetesConfig PyTorchModel _pytorch",
                "abc1234 8c0ffee 0xabc1234 4096 07:30 2026-12-10 2026-12-10T07:30:00Z 3:45 pm 7 p.m. May 5 5 May",
                "`kubernetis` ``pytorch  um um !`` \"pie torch  kubernetes\" 'pytorch' “kubernetis” ‘it's pytorch’",
                "“Tuesday, sorry, Wednesday” `4096, no, 8192` \"Um, um, PyTorch.\"",
                "config.cs README.md kubernetis.cs os.path.join os.kubernetis.join -Force -v -kubernetis",
                "````````kubernetis, uh. `um` ````````"
            };
            foreach (string line in corpus)
                Check(pipeline.Apply(line) == line, "protected text passes through unchanged: " + line);
            string extensions = "cs js ts tsx jsx py json md txt yml yaml toml cpp h hpp c go rs java kt rb php sh ps1 bat cmd html css xml sql gguf onnx wav exe dll";
            foreach (string extension in extensions.Split(' '))
            {
                string filename = "kubernetis." + extension;
                Check(pipeline.Apply(filename) == filename, "technical filename stays unchanged: " + filename);
            }
            Check(pipeline.Apply("`pytorch` kubernetis, pie torch, kubernetes \"um um\"") ==
                "`pytorch` changed, PyTorch, changed \"um um\"", "explicit rules and fuzzy matching still apply outside protected spans");
            Check(pipeline.Apply("Use config.txt and `config.txt`.") == "Use config.json and `config.txt`.",
                "whole-token aliases still apply to bare filenames outside quotes");
            string backticks = new string('`', 24000);
            Stopwatch timer = Stopwatch.StartNew();
            string unchanged = pipeline.Apply(backticks);
            timer.Stop();
            Check(unchanged == backticks && timer.ElapsedMilliseconds < 200,
                "24,000 consecutive backticks stay unchanged in under 200 ms (actual: " + timer.ElapsedMilliseconds + " ms)");
        }

        private static void TestTextSnippetsAndCleanup()
        {
            TextRules rules = new TextRules();
            const string expansion = "  Um, thanks,,  \r\nAlex!\r\n";
            rules.Snippets.Add(new SnippetRule { Trigger = "my signature", Text = "  Um, thanks,,  \nAlex!\n" });
            rules.Snippets.Add(new SnippetRule { Trigger = "disabled snippet", Text = "expand", Enabled = false });
            rules.Snippets.Add(new SnippetRule { Trigger = "empty snippet", Text = "" });
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("  MY SIGNATURE .?!  ") == expansion, "snippet output uses CRLF line endings");
            Check(pipeline.Apply("please add my signature.") == "please add my signature.", "snippet only matches a whole transcript");
            Check(pipeline.Apply("um, my signature") == expansion, "snippet matching also runs after speech cleanup");
            Check(pipeline.Apply("empty snippet") == "empty snippet", "empty snippet expansions are rejected");
            Check(pipeline.Apply("disabled snippet.") == "disabled snippet.", "disabled snippets do not expand");
            Check(pipeline.Apply("Um, uh, i i I think the the answer is is that that had had was was good  .") ==
                "I think the answer is is that that had had was good.", "fillers, stutters, allowlisted doubles, spacing and capitalisation");
            Check(pipeline.Apply("erm, uhm, hmm, all aboard; human summer hammer umami, no, Wednesday.") ==
                "all aboard; human summer hammer umami, no, Wednesday.", "fillers are removed as standalone words");
            Check(pipeline.Apply("mm") == "mm" && pipeline.Apply("hmm, mm") == "hmm, mm", "mm stays and protects an adjacent ambiguous filler");
            Check(pipeline.Apply("er, that's fine, ah, and, hmm, worth doing.") == "that's fine, and, worth doing.",
                "lowercase ambiguous fillers are removed in ordinary speech");
            foreach (string quantity in new[] { "The ER is on the fifth floor.", "The gap is 5 mm wide.", "It is 10 mm.",
                "train an HMM model", "a 5 Ah battery", "a 5 ah battery", "it is two er units", "use hmm 5 volts", "use hmm -5 volts",
                "Use ah kg here." })
                Check(pipeline.Apply(quantity) == quantity, "ambiguous filler stays around numbers or units and when uppercased: " + quantity);
            Check(pipeline.Apply("I think that's fine, uh.") == "I think that's fine.", "filler removal keeps the terminal period");
            Check(pipeline.Apply("So, um. Let's go.") == "So. Let's go.", "filler removal keeps the sentence break");
            Check(pipeline.Apply("Send it to Alice, uh. Thanks.") == "Send it to Alice. Thanks.", "cleanup keeps both sentences");
            Check(pipeline.Apply("Hello , um , world") == "Hello, world", "cleanup keeps one comma around a filler");
            Check(pipeline.Apply("It costs $5, uh.") == "It costs $5.", "filler removal keeps punctuation after a protected number");
            Check(pipeline.Apply("He said `yes`, um.") == "He said `yes`.", "filler removal keeps punctuation after protected code");
            Check(pipeline.Apply("The number is 42. Um, that is all.") == "The number is 42. That is all.",
                "filler removal capitalizes the next word after a sentence break");
            Check(pipeline.Apply("Wait,? Yes,, no,! Go,.") == "Wait? Yes, no! Go." && pipeline.Apply("Done, ") == "Done" &&
                pipeline.Apply("Keep `a,, b,.`.") == "Keep `a,, b,.`.", "punctuation normalization preserves protected text");
            Check(pipeline.Apply("That that that I I, I think.") == "That that I think.", "allowlisted doubles are preserved across whitespace and commas");
            Check(pipeline.Apply("that, that") == "that, that", "an allowlisted comma-separated double retains its comma");
            Check(pipeline.Apply("which is, which is pretty good") == "which is pretty good", "comma-separated phrase repeats collapse");
            Check(pipeline.Apply("we need to we need to, which is which is which is fine.") == "we need to, which is fine.",
                "two- and three-word phrases collapse across runs");
            Check(pipeline.Apply("we need to we  need to.") == "we need to.", "phrase repeats permit varying horizontal whitespace");
            Check(pipeline.Apply("I- I- I know wh- what, and- and- and re- really.") == "I know what, and really.",
                "hyphen stutters collapse only for matching prefixes");
            Check(pipeline.Apply("we need to, we need to; wh- when wo- there, state-of-the-art.") ==
                "we need to; when wo- there, state-of-the-art.", "comma-separated three-word repeats collapse and unrelated fragments stay");
            Check(pipeline.Apply("we need to; we need to. Go. Go.") == "we need to; we need to. Go. Go.",
                "repeat collapse leaves semicolons and sentence breaks alone");
            Check(pipeline.Apply("Um, hmm.") == "", "filler-only speech leaves no stray punctuation");
            Check(pipeline.Apply("Uh-oh, summer!") == "Uh-oh, summer!", "filler cleanup preserves hyphenated words");
            rules.RemoveFillers = false;
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("Um, I I  think  !") == "Um, I I think!", "cleanup toggle preserves speech while tidying whitespace");
            rules.Verbatim = true;
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("  Um, I I think .  ") == "  Um, I I think .  " &&
                pipeline.Apply(" MY SIGNATURE! ") == " MY SIGNATURE! " && pipeline.Apply(null) == null, "verbatim bypasses every pass");
        }

        private static void TestTextSelfCorrections()
        {
            TextRules rules = new TextRules { UseVoiceCommands = true };
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("ship it on Tuesday, sorry, Wednesday") == "ship it on Wednesday", "self-correction with weekday names");
            Check(pipeline.Apply("set it to 4096, no, 8192") == "set it to 8192", "self-correction with integers");
            Check(pipeline.Apply("set it to twenty-one, no wait, twenty-two") == "set it to twenty-two", "self-correction with number words");
            Check(pipeline.Apply("set it to one hundred, no, two hundred") == "set it to two hundred", "self-correction replaces the whole spoken number");
            Check(pipeline.Apply("set it to four thousand and ninety-six, no, 8192") == "set it to 8192", "self-correction accepts mixed number forms");
            Check(pipeline.Apply("send it in March, I mean, April") == "send it in April", "self-correction with month names");
            Check(pipeline.Apply("send it to Alice, actually, Bob") == "send it to Bob", "self-correction with capitalized words");
            Check(pipeline.Apply("I moved from New York, actually, Boston.") == "I moved from Boston.", "the full old name is removed");
            Check(pipeline.Apply("She works at Goldman Sachs, sorry, Morgan Stanley.") == "She works at Morgan Stanley.",
                "the full replacement name is retained");
            Check(pipeline.Apply("I met John Smith, actually, Bob Jones.") == "I met Bob Jones.", "both names can contain multiple words");
            Check(pipeline.Apply("I saw John Paul Jones. Sorry, Mary Jane Watson.") == "I saw Mary Jane Watson.",
                "short replies handle three-word names on both sides");
            Check(pipeline.Apply("Tuesday. Sorry, Wednesday.") == "Wednesday.", "a standalone weekday can be corrected across a sentence break");
            Check(pipeline.Apply("ship Tuesday, no, Wednesday, sorry, Thursday") == "ship Thursday", "chained corrections keep the final item");
            Check(pipeline.Apply("Let's ship it on Tuesday. Sorry, Wednesday.") == "Let's ship it on Wednesday.",
                "a weekday correction can span a sentence break");
            Check(pipeline.Apply("Send it in March. I mean, April! Call Alice. No, Bob.") == "Send it in April! Call Bob.",
                "short month and name corrections keep the correction sentence's punctuation");
            Check(pipeline.Apply("Set it to one hundred. No, two hundred and five.") == "Set it to one hundred. No, two hundred and five.",
                "cross-sentence correction replies have a three-word limit");
            Check(pipeline.Apply("Set it to 4096. No, two hundred five.") == "Set it to two hundred five.",
                "a cross-sentence numeric correction accepts a short spoken number");
            Check(pipeline.Apply("Set it to 4096, no wait, actually 8192.") == "Set it to 8192." &&
                pipeline.Apply("Choose Alice, no wait, actually, Bob.") == "Choose Bob.", "compound cues accept an optional comma after actually");
            string[] untouched = {
                "Well, sorry, John.", "Thanks, sorry, Alice is out today.", "No, sorry, Sam.", "Okay, sorry, Dave.",
                "Alice, sorry, Bob.", "Alice. Sorry, Bob.", "He said thanks, sorry, Bob.", "He said Thank You, sorry, Bob.",
                "I visited New York City Hall, actually, Boston.",
                "No, I think that's right", "there is no way, actually", "I mean, it works",
                "ship it on Tuesday sorry Wednesday", "ship it on Tuesday, sorry Wednesday",
                "set it to Tuesday, no, 8192", "set it to 12:30, no, 13:30", "use 12/10/2026, no, 12/11/2026",
                "choose Alice, actually, BobClient", "choose \"Alice\", actually, Bob", "use --fast, no, --slow",
                "ship on Tuesday, sorry, Wednesday 10", "this is fine, I mean, it works",
                "That's fine. No, I disagree.", "We met on Tuesday. Sorry, I was late.",
                "We'll ship on Tuesday. No, Wednesday works better.", "Let's ship on Tuesday. No, April.",
                "Did you call Alice? No, Bob.", "Call Alice, no wait, Actually Bob is taking the call.",
                "Set it to 12:30. No, 13:30.", "`Ship on Tuesday. Sorry, Wednesday.`", "Open sample.cs. No, test.cs."
            };
            foreach (string line in untouched)
                Check(pipeline.Apply(line) == line, "unsafe self-correction stays untouched: " + line);
            Check(pipeline.Apply("He said Thank  You, sorry, Bob.") == "He said Thank You, sorry, Bob.",
                "the two-word apology guard accepts multiple spaces");
            rules.FixSelfCorrections = false;
            Check(new TextPipeline(rules).Apply("um, Tuesday, sorry, Wednesday") == "Tuesday, sorry, Wednesday",
                "self-correction can be disabled independently of filler removal");
            rules.FixSelfCorrections = true;
            rules.RemoveFillers = false;
            Check(new TextPipeline(rules).Apply("um, Tuesday, sorry, Wednesday") == "um, Wednesday",
                "self-correction still runs with filler removal disabled");
            rules.Verbatim = true;
            Check(new TextPipeline(rules).Apply("um, Tuesday, sorry, Wednesday") == "um, Tuesday, sorry, Wednesday",
                "verbatim bypasses self-correction");
        }

        private static void TestTechnicalTextFormatting()
        {
            TextRules rules = new TextRules();
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("Use localhost 3000, then localhost 8000.") == "Use localhost:3000, then localhost:8000.",
                "localhost ports are joined by colons");
            Check(pipeline.Apply("Email alex.smith at example.com. Then mail ops_team at mail.example.co.uk.") ==
                "Email alex.smith@example.com. Then mail ops_team@mail.example.co.uk.", "email formatting accepts a dotted domain and a single local token");
            Check(pipeline.Apply("Send it to qa-1 at example.dev. test at example.org") ==
                "Send it to qa-1@example.dev. test@example.org", "email formatting recognizes recipient context and a standalone address");
            Check(pipeline.Apply("Open example dot com, sample dot org or demo dot io.") == "Open example.com, sample.org or demo.io.",
                "a spoken dot and known suffix join the immediately preceding domain label");
            Check(pipeline.Apply("Email alex at example dot com.") == "Email alex at example.com.",
                "email formatting requires the input domain to already contain a dot");

            string[] untouched = {
                "I live at home.com.", "Meet me at the office.", "Send the changelog to the team at example.com.",
                "Email Alex at example.com.", "Email alex at example.invalid.", "Email alex at -example.com.",
                "Open dot com.", "Use example dot unknown, and type slash or underscore.",
                "Run the kubectl apply.", "localhost 3000ms or localhost 3,000 or localhost 3000.5",
                "`localhost 3000` \"email alex at example.com\" 'example dot com'",
                "Use alex@example.com, localhost:3000, and https://example.com."
            };
            foreach (string line in untouched)
                Check(pipeline.Apply(line) == line, "technical formatting preserves ambiguous or protected text: " + line);

            rules.Replacements.Add(new ReplacementRule { From = "endpoint", To = "localhost 3000" });
            Check(new TextPipeline(rules).Apply("Use endpoint and localhost 8000.") == "Use localhost 3000 and localhost:8000.",
                "technical formatting preserves literal replacement output");
            rules.FormatTechnicalText = false;
            const string spoken = "Email alex at example.com and open localhost 3000 or example dot com.";
            Check(new TextPipeline(rules).Apply(spoken) == spoken, "technical formatting can be disabled independently");
            rules.FormatTechnicalText = true;
            rules.Verbatim = true;
            Check(new TextPipeline(rules).Apply(spoken) == spoken, "verbatim mode bypasses technical formatting");
        }

        private static void TestTextLiveSafe()
        {
            TextRules rules = new TextRules();
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch", SoundsLike = new[] { "pie torch" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes", SoundsLike = new[] { "kubernetis" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "kubectl" });
            rules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur" });
            rules.Replacements.Add(new ReplacementRule { From = "config.txt", To = "config.json" });
            rules.Replacements.Add(new ReplacementRule { From = "new york", To = "NYC" });
            rules.Snippets.Add(new SnippetRule { Trigger = "my sign off", Text = "Best,\r\nAlex", Anywhere = true, Enabled = true });
            rules.Snippets.Add(new SnippetRule { Trigger = "whole snippet", Text = "Expanded", Enabled = true });
            TextPipeline pipeline = new TextPipeline(rules);

            Check(pipeline.ApplyLiveSafe(null) == null, "live safe null stays null");
            Check(pipeline.ApplyLiveSafe("") == "", "live safe empty stays empty");
            Check(pipeline.ApplyLiveSafe("PIE TORCH project, kubectl, KUBERNETES") == "PyTorch project, kubectl, Kubernetes",
                "live safe exact vocabulary casing and SoundsLike aliases");
            Check(pipeline.ApplyLiveSafe("murmur app ships config.txt") == "Murmur ships config.json",
                "live safe replacements run");
            Check(pipeline.ApplyLiveSafe("Email alex at example.com") == "Email alex@example.com",
                "live safe email technical formatting");
            Check(pipeline.ApplyLiveSafe("Open example dot com and localhost 3000") == "Open example.com and localhost:3000",
                "live safe domain and host technical formatting");
            Check(pipeline.ApplyLiveSafe("Um, hello uh world") == "Hello world",
                "live safe removes non-trailing fillers");
            Check(pipeline.ApplyLiveSafe("hello um") == "hello um",
                "live safe keeps a trailing filler until more speech arrives");
            Check(pipeline.Apply("hello um") == "hello",
                "final cleanup strips the trailing filler that live safe kept");
            Check(pipeline.ApplyLiveSafe("I I think the the answer") == "I think the answer",
                "live safe collapses stutters");
            Check(pipeline.ApplyLiveSafe("we need to we need to go") == "we need to go",
                "live safe collapses phrase repeats");
            Check(pipeline.ApplyLiveSafe("hello , world .") == "hello, world.", "live safe tidies punctuation");
            Check(pipeline.ApplyLiveSafe("Use config.txt and `config.txt`.") == "Use config.json and `config.txt`.",
                "live safe keeps protected spans intact");

            Check(pipeline.ApplyLiveSafe("my sign off") == "my sign off"
                && pipeline.ApplyLiveSafe("whole snippet") == "whole snippet",
                "live safe never expands whole-take or anywhere snippets");
            Check(pipeline.ApplyLiveSafe("first sentence new line") == "first sentence new line",
                "live safe never runs voice commands");
            Check(pipeline.ApplyLiveSafe("ship it on Tuesday, sorry, Wednesday") == "ship it on Tuesday, sorry, Wednesday",
                "live safe never runs destructive self-corrections");

            string[] samples = {
                "Um, hello uh world", "PIE TORCH project, kubectl, KUBERNETES", "murmur app ships config.txt",
                "Email alex at example.com", "Open example dot com and localhost 3000", "I I think the the answer",
                "we need to we need to go", "hello , world .", "hello um", "Use config.txt and `config.txt`."
            };
            for (int i = 0; i < samples.Length; i++)
            {
                string once = pipeline.ApplyLiveSafe(samples[i]);
                Check(pipeline.ApplyLiveSafe(once) == once, "live safe is idempotent: " + samples[i]);
            }

            TextRules fuzzyRules = new TextRules();
            fuzzyRules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            TextPipeline fuzzyPipeline = new TextPipeline(fuzzyRules);
            Check(fuzzyPipeline.Apply("kubernetis") == "Kubernetes", "fuzzy vocabulary still runs in the final pass");
            Check(fuzzyPipeline.ApplyLiveSafe("kubernetis") == "kubernetis", "live safe skips fuzzy vocabulary");
            Check(fuzzyPipeline.ApplyLiveSafe("Um, helllo wrold") == "Helllo wrold", "live safe does not guess fuzzy words");

            rules.RemoveFillers = false;
            TextPipeline noFillers = new TextPipeline(rules);
            Check(noFillers.ApplyLiveSafe("I I think, um") == "I I think, um", "live safe respects RemoveFillers=false");

            rules.Verbatim = true;
            TextPipeline verbatim = new TextPipeline(rules);
            Check(verbatim.ApplyLiveSafe("  Um, PIE TORCH  ") == "  Um, PIE TORCH  ", "verbatim bypasses live safe cleanup");
        }

        private static void TestTextEvaluation()
        {
            string evaluation = File.ReadAllText(Path.Combine("tools", "spikes", "eval", "take1.md"));
            string verbatim = EvaluationLine(evaluation, "## Verbatim reference");
            string reference = EvaluationLine(evaluation, "## Clean reference");
            string checklist = EvaluationLine(evaluation, "## Term checklist");
            TextRules rules = new TextRules { UseVoiceCommands = true };
            foreach (string term in checklist.Split(new string[] { ", " }, StringSplitOptions.None))
                rules.Vocabulary.Add(new VocabularyRule { Term = term });
            Check(rules.Vocabulary.Count == 22, "eval vocabulary includes the 22 checklist terms");
            rules.Vocabulary.Add(new VocabularyRule { Term = "API" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "sherpa-onnx", SoundsLike = new[] { "sherpa onyx" } });
            foreach (VocabularyRule rule in rules.Vocabulary)
            {
                switch (rule.Term)
                {
                    case "Murmur": rule.SoundsLike = new[] { "merma" }; break;
                    case "GitHub Actions": rule.SoundsLike = new[] { "git hub actions" }; break;
                    case "Claude Code": rule.SoundsLike = new[] { "clued code" }; break;
                    case "MicLevelMeter.cs": rule.SoundsLike = new[] { "miclevermeter.cs", "mic level meter dot cs", "miclevelmeter dot cs" }; break;
                    case "transcribe.cpp": rule.SoundsLike = new string[] { "transcribe dot cpp" }; break;
                    case "GTX 1660 Ti": rule.SoundsLike = new string[] { "gtx sixteen sixty ti" }; break;
                    case "PostgreSQL": rule.SoundsLike = new[] { "postgress sequel" }; break;
                    case "Next.js": rule.SoundsLike = new string[] { "next js" }; break;
                    case "localhost:3000": rule.SoundsLike = new string[] { "localhost three thousand" }; break;
                    case "PyTorch": rule.SoundsLike = new[] { "pie torch" }; break;
                    case "requirements.txt": rule.SoundsLike = new string[] { "requirements dot txt" }; break;
                    case "4096": rule.SoundsLike = new string[] { "four thousand and ninety six" }; break;
                    case "16,000": rule.SoundsLike = new string[] { "sixteen thousand" }; break;
                    case "300 milliseconds": rule.SoundsLike = new string[] { "three hundred milliseconds" }; break;
                    case "team@example.com": rule.SoundsLike = new string[] { "team at example dot com" }; break;
                }
            }
            TextPipeline pipeline = new TextPipeline(rules);
            string result = pipeline.Apply(verbatim);
            Check(result.Contains("tuesday sorry Wednesday"), "the punctuation-free eval reference retains the unpunctuated correction");

            string punctuated = pipeline.Apply(verbatim.Replace("tuesday sorry wednesday", "tuesday, sorry, wednesday"));
            Check(punctuated.Contains("Wednesday") && punctuated.IndexOf("Tuesday", StringComparison.OrdinalIgnoreCase) < 0,
                "eval correction keeps Wednesday when cue commas are present");

            string spike = File.ReadAllText(Path.Combine("docs", "TRANSCRIBE-CPP-SPIKE.md"));
            string raw = EvaluationLine(spike, "### 6.1 `cohere-transcribe-2.0`");
            Check(raw.StartsWith("> ", StringComparison.Ordinal), "Cohere eval fixture contains a transcript");
            raw = raw.Substring(2);
            result = pipeline.Apply(raw);
            Console.WriteLine("Eval take 1 (Cohere Transcribe 2.0, clean): " + result);
            foreach (string term in new[] { "WASAPI", "MicLevelMeter.cs", "sherpa-onnx", "localhost:3000", "Wednesday" })
                Check(result.Contains(term), "Cohere eval contains " + term);
            Check(result.IndexOf("Tuesday", StringComparison.OrdinalIgnoreCase) < 0, "Cohere eval drops the corrected weekday");
            Check(result.IndexOf("which is, which is", StringComparison.OrdinalIgnoreCase) < 0, "Cohere eval drops the comma-separated repeat");
            Check(result.Contains("run the kubectl apply") && result.Contains("the team at example.com"),
                "Cohere eval preserves original wording and the prose domain reference");

            string[] referenceWords = NormalizeEvaluationWords(reference);
            int before = WordDistance(referenceWords, NormalizeEvaluationWords(raw));
            int after = WordDistance(referenceWords, NormalizeEvaluationWords(result));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Normalised clean WER: {0:P2} ({1}/{2}) before, {3:P2} ({4}/{2}) after.",
                (double)before / referenceWords.Length, before, referenceWords.Length, (double)after / referenceWords.Length, after));
            Check(after < before && after * 10000 <= 1077 * referenceWords.Length,
                "pipeline improves the Cohere eval's normalised clean WER and stays at or below 10.77%");
        }

        private static string Say(TextPipeline pipeline, string spoken)
        {
            bool enter, lineBreak;
            return pipeline.Apply(spoken, out enter, out lineBreak);
        }

        private static string Say(TextPipeline pipeline, string spoken, out bool lineBreakCommand)
        {
            bool enter;
            return pipeline.Apply(spoken, out enter, out lineBreakCommand);
        }

        private static void TestVoiceCommands()
        {
            TextPipeline p = new TextPipeline(new TextRules { UseVoiceCommands = true });
            string nl = "\r\n";
            Check(Say(p, "The end. New paragraph. Next part.") == "The end." + nl + nl + "Next part.", "new paragraph between sentences");
            Check(Say(p, "Dear Bob, new line, thanks for the update.") == "Dear Bob" + nl + "thanks for the update.", "new line between commas drops the dangling comma");
            Check(Say(p, "Hello. NEW LINE! World") == "Hello." + nl + "World", "casing and trailing punctuation variants");
            Check(Say(p, "Hello.new line") == "Hello.new line", "a boundary needs whitespace after punctuation");
            Check(Say(p, "Hello. New-line. World") == "Hello." + nl + "World", "hyphenated trigger");
            Check(Say(p, "Hello. Newline. World") == "Hello." + nl + "World", "joined newline");
            Check(Say(p, "Hello. Um, new line. World") == "Hello." + nl + "World", "fillers around a command are ignored");
            Check(Say(p, "I need a new line of code.") == "I need a new line of code.", "a phrase inside a sentence never triggers");
            Check(Say(p, "Add a new line.") == "Add a new line.", "a sentence ending in the phrase never triggers");
            Check(Say(p, "He said \"new line\" twice.") == "He said \"new line\" twice.", "quoted phrases never trigger");
            Check(Say(p, "Type 'new line.'") == "Type 'new line.'", "quoted clause never triggers");
            bool lineBreakCommand;
            Check(Say(p, "New line.", out lineBreakCommand) == nl && lineBreakCommand,
                "a command alone gives the break and marks it deliverable");
            Check(Say(p, "New paragraph.", out lineBreakCommand) == nl + nl && lineBreakCommand,
                "a paragraph command alone marks a bare break deliverable");
            Check(Say(p, "New line. New paragraph.", out lineBreakCommand) == nl + nl + nl && lineBreakCommand,
                "a take of only break commands is deliverable");
            Check(Say(p, "New paragraph. Scratch that.", out lineBreakCommand) == "" && lineBreakCommand,
                "scratch that can still empty a break-only take");
            Check(Say(p, "Um, uh.", out lineBreakCommand) == "" && !lineBreakCommand,
                "fillers alone stay empty and are not a line-break command");
            Check(Say(p, "New paragraph. Thanks", out lineBreakCommand) == nl + nl + "Thanks" && lineBreakCommand,
                "normal text around a break is not command-only");
            Check(Say(p, "New paragraph. Hello, um, world.") == nl + nl + "Hello, world.", "leading break kept and the rest cleaned");
            Check(Say(p, "New paragraph. thanks") == nl + nl + "Thanks", "paragraph break capitalises the next word");
            Check(Say(p, "New line. thanks") == nl + "thanks", "new line keeps the engine's casing");
            Check(Say(p, "New paragraph. git push") == nl + nl + "Git push", "a plain lowercase word is capitalised after a paragraph");
            Check(Say(p, "New paragraph. src/app") == nl + nl + "src/app", "a path stays lowercase after a paragraph");
            Check(Say(p, "New paragraph. npm_run") == nl + nl + "npm_run", "a code identifier stays lowercase after a paragraph");
            Check(Say(p, "New paragraph. config.cs") == nl + nl + "config.cs", "a filename stays lowercase after a paragraph");
            Check(Say(p, "New paragraph. New line. thanks") == nl + nl + nl + "thanks",
                "a following new line keeps its own casing rule");
            Check(Say(p, "One. New line. New line. Two.") == "One." + nl + nl + "Two.", "two breaks in a row");
            Check(Say(p, "um I was going home. New line. the the next thing") == "I was going home." + nl + "the next thing",
                "each line is cleaned up on its own");
            Check(Say(p, "Visit example.com. New line. Done.") == "Visit example.com." + nl + "Done.", "protected text before a command");

            // Scratch that
            Check(Say(p, "I want pizza. Scratch that. I want pasta.") == "I want pasta.", "scratch that removes the previous sentence");
            Check(Say(p, "I like cats, scratch that, I like dogs.") == "I like dogs.", "scratch that removes the clause it follows");
            Check(Say(p, "we like cats. Scratch that, we like dogs.") == "we like dogs.", "no capital invented when the removed sentence had none");
            Check(Say(p, "First thing. I like cats, scratch that, i like dogs.") == "First thing. I like dogs.", "the following word takes the removed sentence's capital");
            Check(Say(p, "Scratch that. Hello there.") == "Hello there.", "scratch that at the start removes only itself");
            Check(Say(p, "Hello there. Wrong part. Scratch that.") == "Hello there.", "scratch that at the end");
            Check(Say(p, "One. Two. Three. Scratch that. Scratch that.") == "One.", "scratch that twice in a row");
            Check(Say(p, "One. Scratch that. Scratch that. Two.") == "Two.", "scratch that with nothing left is harmless");
            Check(Say(p, "Keep this. Delete this. Um. Scratch that.") == "Keep this.", "a filler-only sentence does not count");
            Check(Say(p, "Hello. New paragraph. Scratch that. World.") == "Hello. World.", "scratch that removes a line break");
            Check(Say(p, "Don't scratch that surface.") == "Don't scratch that surface.", "scratch inside a sentence is text");

            // Press Enter
            bool enter;
            Check(p.Apply("Looks good to me. Send.", out enter) == "Looks good to me." && enter, "send at the end presses Enter");
            Check(p.Apply("Looks good to me, press enter", out enter) == "Looks good to me" && enter, "press enter at the end without punctuation");
            Check(p.Apply("Looks good. Press Enter. Um.", out enter) == "Looks good." && enter, "trailing fillers after press enter");
            Check(p.Apply("Looks good. Press Enter..", out enter) == "Looks good." && enter, "stray trailing period after press enter consumed");
            Check(p.Apply("Looks good. Send. ...", out enter) == "Looks good." && enter, "stray ellipsis after send consumed");
            Check(p.Apply("Looks good. Press Enter!?", out enter) == "Looks good." && enter, "stray punctuation pair after press enter consumed");
            Check(p.Apply("Looks good. Press Enter. !", out enter) == "Looks good." && enter, "stray trailing exclamation after press enter consumed");
            Check(p.Apply("Send. Then wait for a reply.", out enter) == "Send. Then wait for a reply." && !enter, "send in the middle is ordinary text");
            Check(p.Apply("Please send the file.", out enter) == "Please send the file." && !enter, "send inside a sentence is text");
            Check(p.Apply("Hi. New line. Thanks. Send.", out enter) == "Hi." + nl + "Thanks." && enter, "commands combine");
            Check(p.Apply("No commands here.", out enter) == "No commands here." && !enter, "no command, no Enter");

            // Custom phrases: snippets that also work inside a dictation
            TextRules custom = new TextRules { UseVoiceCommands = true };
            custom.Snippets.Add(new SnippetRule { Trigger = "my signature", Text = "Thanks," + nl + "Alex", Anywhere = true });
            custom.Snippets.Add(new SnippetRule { Trigger = "line feed", Text = "one\ntwo", Anywhere = true });
            custom.Snippets.Add(new SnippetRule { Trigger = "whole only", Text = "WHOLE" });
            TextPipeline c = new TextPipeline(custom);
            Check(Say(c, "See you. Line feed.") == "See you. one" + nl + "two", "mid-dictation snippets also use CRLF");
            Check(Say(c, "See you soon. My signature.") == "See you soon. Thanks," + nl + "Alex", "custom phrase inside a dictation");
            Check(Say(c, "My signature") == "Thanks," + nl + "Alex", "custom phrase alone");
            Check(Say(c, "Add my signature here.") == "Add my signature here.", "custom phrase inside a sentence is text");
            Check(Say(c, "Hello. Whole only.") == "Hello. Whole only.", "ordinary snippets still need the whole dictation");
            Check(Say(c, "Whole only.") == "WHOLE", "ordinary snippet still works alone");

            // Disabled and edited commands
            TextRules edited = new TextRules { UseVoiceCommands = true };
            edited.VoiceCommands[(int)VoiceCommand.NewLine].Enabled = false;
            edited.VoiceCommands[(int)VoiceCommand.ScratchThat].Phrases = new[] { "delete that" };
            TextPipeline e = new TextPipeline(edited);
            Check(Say(e, "A. New line. B.") == "A. New line. B.", "a disabled command is text");
            Check(Say(e, "A. Scratch that. B.") == "A. Scratch that. B." && Say(e, "A. Delete that. B.") == "B.", "edited trigger phrases");
            Check(Say(new TextPipeline(new TextRules { UseVoiceCommands = true, Verbatim = true }), "A. New line. B.") == "A. New line. B.", "verbatim skips commands");
            Check(Say(p, "Hello. Um new line uh. World") == "Hello." + nl + "World" &&
                  Say(new TextPipeline(new TextRules { UseVoiceCommands = true, RemoveFillers = false }), "Hello. Um new line. World") == "Hello. Um new line. World",
                "fillers are only skipped when filler removal is on");

            // Meetings never act on commands.
            Check(Murmur.App.Core.TextRules.Load(Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N") + ".json")).VoiceCommands.Count == 4,
                "missing rules file has the four default commands");
        }

        private static void TestVoiceCommandRules(string baseDir)
        {
            string path = Path.Combine(baseDir, "voice-rules.json");
            TextRules rules = new TextRules();
            rules.VoiceCommands[(int)VoiceCommand.PressEnter].Phrases = new[] { "submit", "go ahead" };
            rules.VoiceCommands[(int)VoiceCommand.NewParagraph].Enabled = false;
            rules.Snippets.Add(new SnippetRule { Trigger = "sig", Text = "Alex", Anywhere = true });
            rules.Save(path);
            TextRules loaded = TextRules.Load(path);
            Check(loaded.VoiceCommands.Count == 4, "round trip keeps four commands");
            Check(String.Join("|", loaded.VoiceCommands[(int)VoiceCommand.PressEnter].Phrases) == "submit|go ahead", "round trip keeps edited phrases");
            Check(!loaded.VoiceCommands[(int)VoiceCommand.NewParagraph].Enabled && loaded.VoiceCommands[(int)VoiceCommand.NewLine].Enabled, "round trip keeps toggles");
            Check(loaded.Snippets.Count == 1 && loaded.Snippets[0].Anywhere, "round trip keeps Anywhere snippets");

            // A file from before voice commands: defaults, and snippets stay whole-dictation only.
            string old = "{\"Verbatim\":false,\"Snippets\":[{\"Trigger\":\"sig\",\"Text\":\"Alex\",\"Enabled\":true}]}";
            TextRules legacy;
            string error;
            Check(TextRules.TryParse(old, out legacy, out error), "old rules file parses");
            Check(legacy.VoiceCommands.Count == 4 && legacy.VoiceCommands[(int)VoiceCommand.NewLine].Enabled &&
                  String.Join("|", legacy.VoiceCommands[(int)VoiceCommand.NewLine].Phrases) == "new line|newline", "old file gets default commands");
            Check(!legacy.Snippets[0].Anywhere, "old snippets stay whole-dictation only");

            // Partial and unknown entries.
            string partial = "{\"VoiceCommands\":[{\"Command\":\"scratchthat\",\"Phrases\":[],\"Enabled\":true},{\"Command\":\"Undo\",\"Phrases\":[\"undo\"]},null]}";
            Check(TextRules.TryParse(partial, out legacy, out error), "partial command list parses");
            Check(legacy.VoiceCommands.Count == 4 && legacy.VoiceCommands[(int)VoiceCommand.ScratchThat].Phrases.Length == 0 &&
                  legacy.VoiceCommands[(int)VoiceCommand.PressEnter].Phrases.Length == 2, "missing commands get defaults, emptied phrases stay empty");
            Check(Say(new TextPipeline(legacy), "A. Scratch that. B.") == "A. Scratch that. B.", "a command without phrases never triggers");
            Check(TextRules.TryParse("{\"VoiceCommands\":null}", out legacy, out error) && legacy.VoiceCommands[0].Phrases.Length == 2, "null list gets defaults");

            TextRules meeting = Murmur.App.Core.TextRules.Load(path);
            Check(meeting.VoiceCommands[0].Enabled, "loaded rules have commands on");
        }

        // One switch for voice commands and spoken corrections: off unless the user turned it on.
        private static void TestVoiceCommandSwitch(string baseDir)
        {
            string[] spoken = { "Buy milk. New line. Buy bread.", "Hello. New paragraph. Bye.", "That was wrong. Scratch that.", "Looks good to me. Send.",
                "Looks good. Press Enter.", "Scratch that.", "Send.", "I am sorry, I was late.", "ship it on Tuesday, no, Wednesday", "set it to 4096, sorry, 8192" };
            bool enter, lineBreak;
            TextRules old;
            string error;
            // An installation from before the switch: everything else in its file still counts.
            Check(TextRules.TryParse("{\"FixSelfCorrections\":true,\"Replacements\":[{\"From\":\"milk\",\"To\":\"oat milk\"}],\"Snippets\":[{\"Trigger\":\"my sign off\",\"Text\":\"Best\",\"Anywhere\":true}],"
                + "\"VoiceCommands\":[{\"Command\":\"PressEnter\",\"Phrases\":[\"submit\"],\"Enabled\":true}]}", out old, out error), "old rules file reads");
            Check(!new TextRules().UseVoiceCommands && !old.UseVoiceCommands, "voice commands are off by default and for an old rules file");
            foreach (string text in spoken)
            {
                Check(new TextPipeline(new TextRules()).Apply(text, out enter, out lineBreak) == text && !enter && !lineBreak, "off types it as spoken: " + text);
                Check(new TextPipeline(old).Apply(text, out enter, out lineBreak) == text.Replace("milk", "oat milk") && !enter && !lineBreak, "an old rules file types it as spoken: " + text);
            }
            Check(new TextPipeline(old).Apply("Um, thanks. My sign off.") == "thanks. Best" || new TextPipeline(old).Apply("Um, thanks. My sign off.") == "Thanks. Best", "snippets and fillers do not depend on the switch");
            // The table and the corrections setting keep their values through a save while off.
            string path = Path.Combine(baseDir, "voice-switch.json");
            old.FixSelfCorrections = false;
            old.Save(path);
            TextRules loaded = TextRules.Load(path);
            Check(!loaded.UseVoiceCommands && !loaded.FixSelfCorrections && loaded.VoiceCommands[(int)VoiceCommand.PressEnter].Phrases[0] == "submit", "saved values survive while off");
            loaded.UseVoiceCommands = loaded.FixSelfCorrections = true;
            loaded.Save(path);
            loaded = TextRules.Load(path);
            Check(loaded.UseVoiceCommands, "the switch is saved");
            TextPipeline on = new TextPipeline(loaded);
            Check(on.Apply("Hello. New line. Bye. Submit.", out enter) == "Hello.\r\nBye." && enter && on.Apply("ship it on Tuesday, no, Wednesday") == "ship it on Wednesday", "on brings both back");
        }

        private static void TestVocabularyTeaching()
        {
            Check(VocabularyTeaching.NormalizeHeard("  Cooper net, ease. ") == "cooper net ease", "normalise heard attempt");
            Check(VocabularyTeaching.NormalizeHeard("\"Next.js!\"") == "next.js", "inner punctuation kept, outer dropped");
            Check(VocabularyTeaching.NormalizeHeard("...") == "", "punctuation-only attempt is empty");
            Check(VocabularyTeaching.SameAsTerm("Kubernetes", "kubernetes.") && !VocabularyTeaching.SameAsTerm("Kubernetes", "cooper net ease"), "same as term");
            System.Collections.Generic.List<string> variants = VocabularyTeaching.Variants("Kubernetes",
                new[] { "Cooper net ease.", "cooper  net ease", "Kubernetes!", "", "  ", "Kuber Nettis" });
            Check(String.Join("|", variants.ToArray()) == "cooper net ease|kuber nettis", "variants are normalised and de-duplicated");

            TextRules rules = new TextRules();
            Check(VocabularyTeaching.AddSoundsLike(rules, " Kubernetes ", variants) == null && rules.Vocabulary.Count == 1 &&
                  rules.Vocabulary[0].Term == "Kubernetes" && rules.Vocabulary[0].SoundsLike.Length == 2, "teach adds a new term");
            Check(VocabularyTeaching.AddSoundsLike(rules, "kubernetes", new[] { "Cooper Net Ease", "cube rnetes" }) == null &&
                  rules.Vocabulary.Count == 1 && rules.Vocabulary[0].SoundsLike.Length == 3, "teach merges into the existing term");
            rules.Vocabulary[0].Enabled = false;
            Check(VocabularyTeaching.AddSoundsLike(rules, "Kubernetes", new string[0]) == null && rules.Vocabulary[0].Enabled, "teach turns a disabled term on");
            Check(new TextPipeline(rules).Apply("We deploy to cooper net ease today.") == "We deploy to Kubernetes today.", "taught variant is used");
            Check(VocabularyTeaching.AddSoundsLike(rules, "  ", variants) != null, "empty term rejected");
            string[] many = new string[20];
            for (int i = 0; i < many.Length; i++) many[i] = "variant " + i;
            Check(VocabularyTeaching.AddSoundsLike(rules, "Kubernetes", many) != null && rules.Vocabulary[0].SoundsLike.Length == 3, "alias limit leaves rules unchanged");

            string path = Path.Combine(Path.GetTempPath(), "murmur-teach-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Check(VocabularyTeaching.AddToFile(path, "PyTorch", new[] { "pie torch" }) == null, "add to a missing rules file");
                Check(VocabularyTeaching.AddToFile(path, "PyTorch", new[] { "pi torch" }) == null, "add again");
                TextRules saved = TextRules.Load(path);
                Check(saved.Vocabulary.Count == 1 && String.Join("|", saved.Vocabulary[0].SoundsLike) == "pie torch|pi torch", "saved into rules");
                File.WriteAllText(path, "{ broken");
                Check(VocabularyTeaching.AddToFile(path, "PyTorch", new[] { "x" }) != null && File.ReadAllText(path) == "{ broken", "an unreadable file is never overwritten");
            }
            finally { File.Delete(path); }
        }

        private static string EvaluationLine(string markdown, string heading)
        {
            int start = markdown.IndexOf(heading, StringComparison.Ordinal);
            Check(start >= 0, "missing eval heading " + heading);
            return markdown.Substring(start).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[1];
        }

        private static string[] NormalizeEvaluationWords(string text)
        {
            // Match the spike's raw normalization for the English fixture.
            text = Regex.Replace(text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\''), @"(?<=\d),(?=\d{3}\b)", "");
            return Regex.Split(text, "[^a-z0-9']+").Where(word => word.Length > 0).ToArray();
        }

        private static int WordDistance(string[] reference, string[] hypothesis)
        {
            int[] row = new int[hypothesis.Length + 1];
            for (int j = 0; j <= hypothesis.Length; j++) row[j] = j;
            for (int i = 1; i <= reference.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                for (int j = 1; j <= hypothesis.Length; j++)
                {
                    int previous = row[j];
                    int substitution = diagonal + (reference[i - 1] == hypothesis[j - 1] ? 0 : 1);
                    row[j] = Math.Min(substitution, Math.Min(previous, row[j - 1]) + 1);
                    diagonal = previous;
                }
            }
            return row[hypothesis.Length];
        }

        private static void TestTextRulesPersistence(string baseDir)
        {
            string path = Path.Combine(baseDir, "text-rules.json");
            TextRules defaults = TextRules.Load(path);
            Check(defaults.RemoveFillers && defaults.FixSelfCorrections && defaults.FuzzyVocabulary && defaults.FormatTechnicalText && !defaults.Verbatim &&
                defaults.Replacements.Count == 0, "missing word rules use defaults");
            File.WriteAllText(path, "{broken", new UTF8Encoding(false));
            TextRules corrupt = TextRules.Load(path);
            Check(corrupt.RemoveFillers && corrupt.FixSelfCorrections && corrupt.FuzzyVocabulary && corrupt.FormatTechnicalText && !corrupt.Verbatim &&
                corrupt.Snippets.Count == 0, "corrupt word rules use defaults");
            File.WriteAllText(path, "{\"Vocabulary\":[{\"Term\":\"PyTorch\"}],\"Snippets\":null}", new UTF8Encoding(false));
            TextRules partial = TextRules.Load(path);
            Check(partial.RemoveFillers && partial.FixSelfCorrections && partial.FuzzyVocabulary && partial.FormatTechnicalText && partial.Snippets.Count == 0 &&
                new TextPipeline(partial).Apply("pytorch") == "PyTorch", "partial word rules retain default booleans and enabled entries");

            TextRules rules = new TextRules { RemoveFillers = false, FixSelfCorrections = false, FuzzyVocabulary = false,
                FormatTechnicalText = false, Verbatim = true };
            rules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur", Enabled = false });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch", SoundsLike = new string[] { "pie torch" } });
            rules.Snippets.Add(new SnippetRule { Trigger = "signature", Text = "Thanks,\n\"Alex\" 🐦" });
            rules.Save(path);
            TextRules loaded = TextRules.Load(path);
            Check(!loaded.RemoveFillers && !loaded.FixSelfCorrections && !loaded.FuzzyVocabulary && !loaded.FormatTechnicalText && loaded.Verbatim,
                "word rules roundtrip flags");
            Check(loaded.Replacements[0].From == "murmur app" && loaded.Replacements[0].To == "Murmur" &&
                !loaded.Replacements[0].Enabled && loaded.Vocabulary[0].SoundsLike[0] == "pie torch" &&
                loaded.Snippets[0].Text == rules.Snippets[0].Text, "word rules roundtrip all three collections and preserve text");
            Check(File.ReadAllText(path).Contains("\"_help\"") && Directory.GetFiles(baseDir, "text-rules.json.*.tmp").Length == 0,
                "atomic save includes editing help and clears the staging file");
            File.WriteAllText(path, "{\"Snippets\":[{\"Trigger\":\"empty\",\"Text\":\"\"}," +
                "{\"Trigger\":\"blank\",\"Text\":\" \\t\"},{\"Trigger\":\"keep rule\",\"Text\":\"kept\"}]}", new UTF8Encoding(false));
            loaded = TextRules.Load(path);
            Check(loaded.Snippets.Count == 1 && loaded.Snippets[0].Trigger == "keep rule",
                "loading drops empty and whitespace-only snippets while keeping valid entries");

            string overlongPhrase = new string('a', 201);
            string overlongSnippet = new string('x', 4001);
            StringBuilder oversized = new StringBuilder("{\"Replacements\":[");
            oversized.Append("{\"From\":\"").Append(overlongPhrase).Append("\",\"To\":\"oversized\"},");
            for (int i = 0; i < 2000; i++) oversized.Append("{\"From\":\"phrase\",\"To\":\"word\"},");
            oversized.Append("{\"From\":\"outside cap\",\"To\":\"word\"}],\"Vocabulary\":[{\"Term\":\"")
                .Append(overlongPhrase).Append("\"}],\"Snippets\":[{\"Trigger\":\"example\",\"Text\":\"")
                .Append(overlongSnippet).Append("\"}]}");
            File.WriteAllText(path, oversized.ToString(), new UTF8Encoding(false));
            TextRules capped = TextRules.Load(path);
            Check(capped.Replacements.Count == 1999 && capped.Vocabulary.Count == 0 && capped.Snippets.Count == 0,
                "word rules cap entry count and ignore oversized fields");

            // Custom JSON parser edge cases: escapes, case-insensitive keys, unknown nested values, null lists, strict errors.
            string richJson = "{\"_help\":[1,2.5,{\"nested\":[true,false,null]}],\"verbatim\":false,\"removefillers\":true," +
                "\"Replacements\":[null,{\"from\":\"a\\tb\",\"to\":\"x\\\"y\\\\z\\/\\b\\f\\r\\n\\u0041\"}]," +
                "\"Vocabulary\":[{\"term\":\"Emoji\",\"soundslike\":[\"\\uD83D\\uDC26\",null,\"ok\"]}],\"Snippets\":null}";
            File.WriteAllText(path, richJson, new UTF8Encoding(false));
            TextRules rich = TextRules.Load(path);
            Check(rich.Replacements.Count == 1 && rich.Replacements[0].From == "a\tb" &&
                rich.Replacements[0].To == "x\"y\\z/\b\f\r\nA" && rich.Replacements[0].Enabled &&
                rich.Vocabulary.Count == 1 && rich.Vocabulary[0].SoundsLike.Length == 2 &&
                rich.Vocabulary[0].SoundsLike[0] == "\uD83D\uDC26" && rich.Vocabulary[0].SoundsLike[1] == "ok" &&
                rich.Snippets.Count == 0, "JSON parser handles escapes, case-insensitive keys, unknown values and nulls");

            string[] badJsonSamples = {
                "{} trailing",
                "null",
                "{\"Verbatim\":\"notbool\"}",
                "{\"Replacements\":\"notarray\"}",
                "{\"Vocabulary\":[{\"Term\":123}]}",
                "{\"_help\":[[[[[[[[[[[[[[[[[[1]]]]]]]]]]]]]]]]]]}"
            };
            for (int b = 0; b < badJsonSamples.Length; b++)
            {
                File.WriteAllText(path, badJsonSamples[b], new UTF8Encoding(false));
                TextRules parsed;
                Check(!TextRules.TryLoad(path, null, out parsed), "JSON parser rejects invalid input #" + b);
            }
        }

        // Randomized equivalence test comparing the optimized TextPipeline (PhraseIndex,
        // protected and technical scanners, repeat collapse and integer Soundex) against a direct
        // reference. Filler removal and self-corrections have separate regression cases.
        private static void TestTextPipelineEquivalence()
        {
            TextRules rules = TechnicalVocabulary();
            rules.FixSelfCorrections = false;
            rules.Vocabulary.Add(new VocabularyRule { Term = ".NET", SoundsLike = new[] { "dot net" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "C++", SoundsLike = new[] { "see plus plus" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "MicLevelMeter.cs", SoundsLike = new[] { "miclevermeter.cs", "mic level meter dot cs" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "sherpa-onnx", SoundsLike = new[] { "sherpa onyx" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana Labs" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Next.js" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "TypeScript" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "café" });
            rules.Replacements.Add(new ReplacementRule { From = "new", To = "fresh" });
            rules.Replacements.Add(new ReplacementRule { From = "new york", To = "NYC" });
            rules.Replacements.Add(new ReplacementRule { From = "new york city", To = "Big Apple" });
            rules.Replacements.Add(new ReplacementRule { From = "readme.txt", To = "README.md" });
            rules.Replacements.Add(new ReplacementRule { From = "--old", To = "--new" });
            rules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur" });
            for (int i = 0; i < 60; i++)
                rules.Vocabulary.Add(new VocabularyRule { Term = "Zark" + (char)('a' + (i % 26)) + (char)('a' + ((i * 5) % 26)) + "on" });

            TextPipeline fast = new TextPipeline(rules);
            ReferenceTextPipeline reference = new ReferenceTextPipeline(rules);

            string[] fragments = {
                "the", "the", "that", "that", "that,", "had", "had", "is", "is",
                "we need to", "we need to,", "which is", "I- I know", "re- really",
                "new", "new york", "new york city", "new's", "pytorch", "PyTorch's", "pytorch’s", "murmurs", "apis",
                "pie torch", "postgress sequel", "sherpa onyx", "dot net", "see plus plus", "miclevermeter.cs",
                "kubernetis", "grafana lobs", "zarkaaom", "readme.txt", "os.path.join", "--old", "--fast", "-Force", "-v", "murmur app",
                "Tuesday, sorry, Wednesday", "(4096, no, 8192)", "twenty-one, no wait, twenty-two",
                "March. I mean, April!", "Alice, no wait, actually Bob.", "Tuesday, no, Wednesday, sorry, Thursday",
                "localhost 3000", "email alex at example.com", "mail ops_team at mail.example.co.uk",
                "example dot com", "email alex at example dot com", "the team at example.com",
                "`kubernetis um um`", "\"pie torch new york\"", "'pytorch'", "“Tuesday, sorry, Wednesday”",
                "https://example.com/kubernetis", "pytorch!tag@example.com", "abc`def@example.com",
                @"C:\src\kubernetis\config.cs", "murmurClient", "kubernetes_client", "2026-12-10T07:30:00Z",
                "3:45 pm", "May 5", "don't", "I'll", "café", "cafés", "morning.", "  ,  ", "!", "?"
            };

            Random rng = new Random(20261210);
            for (int trial = 0; trial < 250; trial++)
            {
                int count = 3 + rng.Next(18);
                StringBuilder sb = new StringBuilder();
                for (int k = 0; k < count; k++)
                {
                    if (k > 0)
                    {
                        int sep = rng.Next(10);
                        sb.Append(sep == 0 ? "  " : sep == 1 ? "\t" : sep == 2 ? ", " : sep == 3 ? ". " : " ");
                    }
                    sb.Append(fragments[rng.Next(fragments.Length)]);
                }
                string input = sb.ToString();
                string actual = fast.Apply(input);
                string expected = reference.Apply(input);
                if (actual != expected)
                {
                    throw new Exception("TextPipeline equivalence mismatch on trial " + trial +
                        "\nInput:    " + input +
                        "\nExpected: " + expected +
                        "\nActual:   " + actual);
                }
            }
        }

        // Direct regex and linear-scan reference for the stages exercised by the randomized corpus.
        private sealed class ReferenceTextPipeline
        {
            private const RegexOptions WordOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
            private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
            private const string SpeechWord = @"\p{L}[\p{L}\p{M}]*(?:['’][\p{L}\p{M}]+)*";
            private const string Months = "january|february|march|april|may|june|july|august|september|october|november|december";
            private const string Weekdays = "monday|tuesday|wednesday|thursday|friday|saturday|sunday";
            private const string DayOfMonth = @"\d{1,2}(?:st|nd|rd|th)?";
            private const string NumericToken = @"(?<![\w+-])[+-]?\p{Nd}+";
            private const string TimeSuffix = @"[ \t]*(?i:[ap](?:\.?m)\b\.?)";
            private const string PathTail = @"[^\s<>""'`“”‘’]";
            private const string RepeatSeparator = @"(?:[ \t]+|[ \t]*,[ \t]*)";
            private const string TechnicalTld = "com|org|net|io|dev|ai|co|uk|edu|gov";
            private const string DomainLabel = @"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?";
            private const string TechnicalStart = @"(?<![\w@./\\:+-])";
            private const string TechnicalEnd = @"(?![\w@/\\:#%'-]|’|\.[\w.-]|,\d|\?\S)";
            private static readonly Regex Stutters = new Regex(
                @"(?<![\w'’-])(?<word>" + SpeechWord + @")(?<second>" + RepeatSeparator + @"\k<word>(?![\w'’-]))" +
                @"(?:" + RepeatSeparator + @"\k<word>(?![\w'’-]))*", WordOptions, MatchTimeout);
            private static readonly Regex PhraseRepeats = new Regex(
                @"(?<![\w'’-])(?<phrase>(?<first>" + SpeechWord + @")[ \t]+(?<second>" + SpeechWord + @")" +
                @"(?:[ \t]+(?<third>" + SpeechWord + @"))?)(?:" + RepeatSeparator +
                @"\k<first>[ \t]+\k<second>(?(third)[ \t]+\k<third>)(?![\w'’-]))+", WordOptions, MatchTimeout);
            private static readonly Regex HyphenStutters = new Regex(
                @"(?<![\w'’-])(?<fragment>[\p{L}\p{M}]+)-[ \t]+(?=\k<fragment>)", WordOptions, MatchTimeout);
            private static readonly Regex ProtectedText = new Regex(
                @"(?<quoted>(?<!`)(?<ticks>`{1,8})(?!`)[\s\S]*?(?<!`)\k<ticks>(?!`)" +
                @"|""(?:\\[^\r\n]|[^""\\])*""|“[^”]*”|‘(?:’(?=\w)|[^’])*’(?!\w)" +
                @"|(?<!\w)'(?:\\[^\r\n]|'(?=\w)|[^'\\\r\n])*'(?!\w))" +
                @"|(?<![\w@])[\w.!#$%&'*+/=?^_{}`|~\-]+@[\w\-]+(?:\.[\w\-]+)+(?![\w@])" +
                @"|(?<!\w)(?i:[a-z][a-z0-9+.\-]*://|www\.)" + PathTail + "+" +
                @"|(?<!\w)(?:[a-zA-Z]:[/\\]|(?:\.\.?|~)?/|\\\\|[\w.\-]+[/\\])" + PathTail + "*" +
                @"|(?<![\w@.-])(?i:(?:[a-z0-9-]+\.)+(?:com|org|net|edu|gov|io|dev|app|ai|me|co|uk|us|ca|au|de))(?![\w-]|\.[\w-])" +
                @"(?:/" + PathTail + "*|[?:#]" + PathTail + "+)?" +
                @"|(?<![\w@.-])(?=[\w.-]*\p{L})(?:\.[\w-]+|[\w-]+\.[\w-]+)(?:\.[\w-]+)*(?![\w-]|\.[\w-])" +
                @"|(?<![\w@.-])(?i:localhost):[0-9]+(?!\w)" +
                @"|(?<![\w-])-(?:-[\w-]+|\p{L}[\w-]*)(?:=" + PathTail + "+)?" +
                @"|(?<!\w)(?=[\w]*[\p{L}\p{Nd}])\w*_\w*(?!\w)" +
                @"|(?<!\w)(?=\w*\p{Ll})\p{L}[\p{L}\p{M}\p{Nd}]*\p{Lu}[\p{L}\p{M}\p{Nd}]*(?!\w)" +
                @"|(?<!\w)(?i:[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})(?!\w)" +
                @"|(?<!\w)(?i:(?:0x[0-9a-f]+|(?=[0-9a-f]*[0-9])(?=[0-9a-f]*[a-f])[0-9a-f]{7,}))(?!\w)" +
                @"|(?<!\w)(?i:(?:(?:" + Weekdays + @"),?[ \t]+)?(?:(?:" + Months + @")[ \t]+" + DayOfMonth +
                    @"(?:,?[ \t]+\d{4})?|" + DayOfMonth + @"[ \t]+(?:" + Months + @"))|(?:" + Weekdays + @")[ \t]+" + DayOfMonth + @")(?!\w)" +
                @"|(?<!\w)\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:[Zz]|[+-]\d{2}:?\d{2})?(?!\w)" +
                "|" + NumericToken + @"(?:[.,:/-]\p{Nd}+)+(?:" + TimeSuffix + @"|%)?(?!\w)" +
                "|" + NumericToken + "(?:" + TimeSuffix + "|%)" +
                "|(?<integer>" + NumericToken + @")(?!\w)", RegexOptions.CultureInvariant, MatchTimeout);
            private static readonly Regex Spaces = new Regex(@"[ \t]+", RegexOptions.None, MatchTimeout);
            private static readonly Regex RedundantCommas = new Regex(@",(?=[,.!?])", RegexOptions.None, MatchTimeout);
            private static readonly Regex TechnicalText = new Regex(
                TechnicalStart + @"(?:(?<host>(?i:localhost))[ \t]+(?<port>[0-9]+)" +
                @"|(?<=\A|[.!?][ \t]+|\n[ \t]*|\b(?i:to|email|mail|at)[ \t]+)" +
                @"(?<name>[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)[ \t]+(?i:at)[ \t]+(?<domain>(?i:(?:" + DomainLabel + @"\.)+(?:" + TechnicalTld + @")))" +
                @"|(?<label>" + DomainLabel + @")[ \t]+(?i:dot)[ \t]+(?<tld>(?i:" + TechnicalTld + @")))" + TechnicalEnd,
                RegexOptions.CultureInvariant, MatchTimeout);
            private static readonly Regex AsciiWords = new Regex(@"[A-Za-z]+", RegexOptions.None, MatchTimeout);
            private static readonly Regex AsciiPhrase = new Regex(@"\A[A-Za-z]+(?:[ \t]+[A-Za-z]+)*\z", RegexOptions.None, MatchTimeout);
            private static readonly System.Collections.Generic.HashSet<string> Doubles =
                new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "that", "had", "is" };
            private sealed class P { public string F, T; public P(string f, string t) { F = f; T = t; } }
            private sealed class FT { public string Term, Letters; public string[] Words; public FT(string t, string[] w) { Term = t; Words = w; Letters = string.Concat(w).ToLowerInvariant(); } }
            private struct Sp { public int S, E; public bool Pr; public Sp(int s, int e, bool pr = false) { S = s; E = e; Pr = pr; } }

            private readonly System.Collections.Generic.Dictionary<char, P[]> aliases, casing, replacements;
            private readonly System.Collections.Generic.Dictionary<int, System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>>> fuzzy =
                new System.Collections.Generic.Dictionary<int, System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>>>();
            private readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>> fuzzySkeleton =
                new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>>(StringComparer.Ordinal);
            private readonly int maxFuzzyWords;
            private readonly PunctuationMode punctuationMode;

            public ReferenceTextPipeline(TextRules rules)
            {
                punctuationMode = Enum.IsDefined(typeof(PunctuationMode), rules.PunctuationMode)
                    ? rules.PunctuationMode : PunctuationMode.Balanced;
                var sl = new System.Collections.Generic.List<P>();
                var terms = new System.Collections.Generic.List<P>();
                var infl = new System.Collections.Generic.List<P>();
                foreach (VocabularyRule r in rules.Vocabulary)
                {
                    if (!r.Enabled) continue;
                    terms.Add(new P(r.Term, r.Term));
                    if (IsWordCharAt(r.Term, r.Term.Length - 1))
                    {
                        infl.Add(new P(r.Term + "'s", r.Term + "'s"));
                        infl.Add(new P(r.Term + "’s", r.Term + "’s"));
                        if (!r.Term.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
                            !r.Term.EndsWith("ch", StringComparison.OrdinalIgnoreCase) &&
                            !r.Term.EndsWith("sh", StringComparison.OrdinalIgnoreCase) &&
                            !r.Term.EndsWith("x", StringComparison.OrdinalIgnoreCase) &&
                            !r.Term.EndsWith("z", StringComparison.OrdinalIgnoreCase))
                            infl.Add(new P(r.Term + "s", r.Term + "s"));
                    }
                    if (r.SoundsLike != null) foreach (string a in r.SoundsLike) sl.Add(new P(a, r.Term));
                    if (!rules.FuzzyVocabulary || !AsciiPhrase.IsMatch(r.Term)) continue;
                    string[] w = r.Term.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    FT ft = new FT(r.Term, w);
                    if (ft.Letters.Length < 5) continue;
                    System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>> codes;
                    if (!fuzzy.TryGetValue(w.Length, out codes)) fuzzy.Add(w.Length, codes = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>>(StringComparer.Ordinal));
                    string code = Soundex(ft.Letters);
                    System.Collections.Generic.List<FT> list;
                    if (!codes.TryGetValue(code, out list)) codes.Add(code, list = new System.Collections.Generic.List<FT>());
                    list.Add(ft);
                    string skeleton = Skeleton(ft.Letters);
                    if (skeleton.Length > 0)
                    {
                        int minPrefix = skeleton.Length >= 3 ? 3 : skeleton.Length;
                        for (int p = minPrefix; p <= skeleton.Length; p++)
                        {
                            string key = w.Length + "|" + skeleton.Substring(0, p);
                            System.Collections.Generic.List<FT> skeletonList;
                            if (!fuzzySkeleton.TryGetValue(key, out skeletonList)) fuzzySkeleton.Add(key, skeletonList = new System.Collections.Generic.List<FT>());
                            if (!skeletonList.Contains(ft)) skeletonList.Add(ft);
                        }
                    }
                    maxFuzzyWords = Math.Max(maxFuzzyWords, w.Length);
                }
                aliases = Index(sl);
                casing = Index(terms.Concat(infl));
                replacements = Index(rules.Replacements.Where(r => r.Enabled).Select(r => new P(r.From, r.To)));
            }

            public string Apply(string text)
            {
                StringBuilder res = new StringBuilder(text.Length);
                var lit = new System.Collections.Generic.List<Sp>();
                int start = 0, rem = 3;
                foreach (Match m in ProtectedText.Matches(text))
                {
                    AppendPart(text, start, m.Index, res, lit, ref rem);
                    string tok = m.Value, rw = null;
                    if (!m.Groups["quoted"].Success && !tok.Any(char.IsWhiteSpace))
                    {
                        string al = MatchWhole(tok, aliases);
                        rw = MatchWhole(al ?? tok, replacements) ?? al;
                    }
                    tok = rw ?? tok;
                    lit.Add(new Sp(res.Length, res.Length + tok.Length, rw == null));
                    res.Append(tok);
                    start = m.Index + m.Length;
                }
                AppendPart(text, start, text.Length, res, lit, ref rem);
                text = Tidy(res.ToString(), lit);
                return TextPipeline.ApplyPunctuation(FormatTechnical(text, lit), punctuationMode);
            }

            private void AppendPart(string text, int start, int end, StringBuilder res, System.Collections.Generic.List<Sp> lit, ref int rem)
            {
                if (start == end) return;
                string part = text.Substring(start, end - start);
                part = CollapseRepeats(part, start == 0 ? text : null);
                part = Rewrite(part, aliases, null);
                var exact = maxFuzzyWords > 0 && rem > 0 ? new System.Collections.Generic.List<Sp>() : null;
                part = Rewrite(part, casing, exact);
                if (exact != null) part = RewriteFuzzy(part, exact, ref rem);
                part = Rewrite(part, replacements, lit, res.Length);
                res.Append(part);
            }

            private static string CollapseRepeats(string part, string original)
            {
                string clean = HyphenStutters.Replace(part, "");
                clean = PhraseRepeats.Replace(clean, "${phrase}");
                clean = Stutters.Replace(clean, m => {
                    string word = m.Groups["word"].Value;
                    return Doubles.Contains(word) ? word + m.Groups["second"].Value : word;
                });
                if (original == null || !char.IsUpper(original.FirstOrDefault(char.IsLetter))) return clean;
                int first = Array.FindIndex(clean.ToCharArray(), char.IsLetter);
                return first >= 0 && char.IsLower(clean[first])
                    ? clean.Substring(0, first) + char.ToUpperInvariant(clean[first]) + clean.Substring(first + 1)
                    : clean;
            }

            private static System.Collections.Generic.Dictionary<char, P[]> Index(System.Collections.Generic.IEnumerable<P> ps)
            {
                return ps.GroupBy(p => char.ToUpperInvariant(p.F[0])).ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.F.Length).ToArray());
            }
            private static string MatchWhole(string tok, System.Collections.Generic.Dictionary<char, P[]> idx)
            {
                P[] ps;
                if (tok.Length > 0 && idx.TryGetValue(char.ToUpperInvariant(tok[0]), out ps))
                    foreach (P p in ps) if (string.Equals(tok, p.F, StringComparison.OrdinalIgnoreCase)) return p.T;
                return null;
            }
            private static string Rewrite(string text, System.Collections.Generic.Dictionary<char, P[]> idx, System.Collections.Generic.List<Sp> ms, int off = 0)
            {
                if (idx.Count == 0) return text;
                StringBuilder res = null; int copied = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    P[] ps;
                    if (IsWordAt(text, i - 1) || !idx.TryGetValue(char.ToUpperInvariant(text[i]), out ps)) continue;
                    foreach (P p in ps)
                    {
                        int end = i + p.F.Length;
                        if (end > text.Length || IsWordAt(text, end)) continue;
                        if (string.Compare(text, i, p.F, 0, p.F.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                        if (res == null) res = new StringBuilder(text.Length);
                        res.Append(text, copied, i - copied);
                        if (ms != null) ms.Add(new Sp(off + res.Length, off + res.Length + p.T.Length));
                        res.Append(p.T);
                        copied = end; i = end - 1; break;
                    }
                }
                return res == null ? text : res.Append(text, copied, text.Length - copied).ToString();
            }
            private static string Tidy(string text, System.Collections.Generic.List<Sp> lit)
            {
                lit.RemoveAll(s => s.S == s.E);
                if (lit.Count == 0) return TidyPart(text, 0, text.Length, false);
                StringBuilder res = new StringBuilder(text.Length); int start = 0;
                for (int i = 0; i < lit.Count; i++)
                {
                    Sp s = lit[i];
                    res.Append(TidyPart(text, start, s.S, s.Pr));
                    int os = res.Length;
                    res.Append(text, s.S, s.E - s.S);
                    lit[i] = new Sp(os, res.Length, s.Pr);
                    start = s.E;
                }
                return res.Append(TidyPart(text, start, text.Length, false)).ToString();
            }
            private static string TidyPart(string text, int start, int end, bool nextPr)
            {
                bool isLast = end == text.Length;
                if (start == 0) while (start < end && char.IsWhiteSpace(text[start])) start++;
                if (isLast) while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
                string part = Spaces.Replace(text.Substring(start, end - start), m => {
                    int next = start + m.Index + m.Length;
                    if (next < text.Length && (next < end || !nextPr) && ",.?!:;".IndexOf(text[next]) >= 0) return "";
                    return m.Length == 1 ? m.Value : " ";
                });
                part = RedundantCommas.Replace(part, "");
                return isLast ? part.TrimEnd(',') : part;
            }
            private static string FormatTechnical(string text, System.Collections.Generic.List<Sp> lit)
            {
                StringBuilder res = null; int copied = 0, si = 0;
                foreach (Match m in TechnicalText.Matches(text))
                {
                    Group port = m.Groups["port"], name = m.Groups["name"], domain = m.Groups["domain"];
                    while (si < lit.Count && lit[si].E <= m.Index) si++;
                    bool blocked = false;
                    for (int i = si; i < lit.Count && lit[i].S < m.Index + m.Length; i++)
                    {
                        Sp s = lit[i];
                        if (s.Pr && (Cov(s, port) || Cov(s, name) || Cov(s, domain))) continue;
                        blocked = true; break;
                    }
                    if (blocked) continue;
                    if (res == null) res = new StringBuilder(text.Length);
                    res.Append(text, copied, m.Index - copied);
                    if (port.Success) res.Append(m.Groups["host"].Value).Append(':').Append(port.Value);
                    else if (domain.Success) res.Append(name.Value).Append('@').Append(domain.Value);
                    else res.Append(m.Groups["label"].Value).Append('.').Append(m.Groups["tld"].Value.ToLowerInvariant());
                    copied = m.Index + m.Length;
                }
                return res == null ? text : res.Append(text, copied, text.Length - copied).ToString();
            }
            private static bool Cov(Sp s, Group g) { return g.Success && s.S == g.Index && s.E == g.Index + g.Length; }
            private static bool IsWordAt(string t, int idx)
            {
                if (idx < 0 || idx >= t.Length) return false;
                char c = t[idx];
                if (c == '\'' || c == '’') return IsWordCharAt(t, idx - 1) && IsWordCharAt(t, idx + 1);
                return IsWordCharAt(t, idx);
            }
            private static bool IsWordCharAt(string t, int idx)
            {
                if (idx < 0 || idx >= t.Length) return false;
                char c = t[idx];
                if (char.IsLetterOrDigit(c)) return true;
                if (char.IsLowSurrogate(c) && idx > 0 && char.IsHighSurrogate(t[idx - 1])) idx--;
                UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(t, idx);
                return cat <= UnicodeCategory.EnclosingMark || cat == UnicodeCategory.DecimalDigitNumber || cat == UnicodeCategory.ConnectorPunctuation;
            }
            private string RewriteFuzzy(string text, System.Collections.Generic.List<Sp> exactTerms, ref int rem)
            {
                StringBuilder res = null, letters = new StringBuilder();
                var words = new System.Collections.Generic.List<string>();
                var ew = new System.Collections.Generic.List<bool>();
                int[] row = new int[251]; int exact = 0, copied = 0;
                for (Match first = AsciiWords.Match(text); first.Success && rem > 0; first = first.NextMatch())
                {
                    if (first.Index < copied || IsWordAt(text, first.Index - 1)) continue;
                    while (exact < exactTerms.Count && exactTerms[exact].E <= first.Index) exact++;
                    letters.Clear(); words.Clear(); ew.Clear();
                    int si = exact, end = first.Index, bestEnd = end; FT best = null;
                    for (Match w = first; w.Success && words.Count < maxFuzzyWords; w = w.NextMatch())
                    {
                        bool hs = true; for (int k = end; k < w.Index; k++) if (text[k] != ' ' && text[k] != '\t') { hs = false; break; }
                        if (!hs) break;
                        end = w.Index + w.Length;
                        if (IsWordAt(text, end) || letters.Length + w.Length > 250) break;
                        words.Add(w.Value); letters.Append(w.Value.ToLowerInvariant());
                        while (si < exactTerms.Count && exactTerms[si].E <= w.Index) si++;
                        ew.Add(si < exactTerms.Count && exactTerms[si].S < end);
                        System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<FT>> codes;
                        if (letters.Length < 4 || !fuzzy.TryGetValue(words.Count, out codes)) continue;
                        string joined = letters.ToString();
                        System.Collections.Generic.List<FT> ts;
                        if (!codes.TryGetValue(Soundex(joined), out ts)) ts = SkeletonTerms(words.Count, joined);
                        if (ts == null) continue;
                        FT m = Nearest(ts, words, ew, joined, row);
                        if (m == null) continue;
                        best = m; bestEnd = end;
                    }
                    if (best == null) continue;
                    if (res == null) res = new StringBuilder(text.Length);
                    res.Append(text, copied, first.Index - copied).Append(best.Term);
                    copied = bestEnd; rem--;
                }
                return res == null ? text : res.Append(text, copied, text.Length - copied).ToString();
            }
            private static FT Nearest(System.Collections.Generic.List<FT> ts, System.Collections.Generic.List<string> words, System.Collections.Generic.List<bool> ew, string joined, int[] row)
            {
                FT best = null, second = null; int bd = 0, bl = 1, sd = 0, sl = 1;
                foreach (FT t in ts)
                {
                    int len = Math.Max(t.Letters.Length, joined.Length), lim = len / 5;
                    if (lim < 2 && t.Letters.Length >= 6 && joined.Length >= 5
                        && t.Letters[0] == joined[0] && t.Letters[1] == joined[1] && t.Letters[2] == joined[2]
                        && SkeletonPrefixRelated(Skeleton(t.Letters), Skeleton(joined))) lim = 2;
                    if (Math.Abs(t.Letters.Length - joined.Length) > lim) continue;
                    if (joined.Length == t.Letters.Length + 1 && joined[joined.Length - 1] == 's' && joined.StartsWith(t.Letters, StringComparison.Ordinal)) continue;
                    bool blocked = false;
                    for (int i = 0; i < words.Count; i++) if (ew[i] && words[i] != t.Words[i]) { blocked = true; break; }
                    if (blocked) continue;
                    int d = Lev(t.Letters, joined, lim, row);
                    if (d > lim) continue;
                    if (best == null || d * bl < bd * len)
                    {
                        if (best != null && t.Term != best.Term) { second = best; sd = bd; sl = bl; }
                        best = t; bd = d; bl = len;
                    }
                    else if (t.Term != best.Term && (second == null || d * sl < sd * len)) { second = t; sd = d; sl = len; }
                }
                if (second != null && 20 * (sd * bl - bd * sl) < bl * sl) return null;
                return best;
            }
            private System.Collections.Generic.List<FT> SkeletonTerms(int wordCount, string joined)
            {
                string skeleton = Skeleton(joined);
                if (skeleton.Length == 0) return null;
                System.Collections.Generic.List<FT> merged = null;
                int minPrefix = skeleton.Length >= 3 ? 3 : skeleton.Length;
                for (int p = minPrefix; p <= skeleton.Length; p++)
                {
                    System.Collections.Generic.List<FT> ts;
                    if (!fuzzySkeleton.TryGetValue(wordCount + "|" + skeleton.Substring(0, p), out ts)) continue;
                    if (merged == null) merged = new System.Collections.Generic.List<FT>();
                    foreach (FT t in ts) if (!merged.Contains(t)) merged.Add(t);
                }
                return merged;
            }
            private static string Skeleton(string letters)
            {
                if (String.IsNullOrEmpty(letters)) return "";
                var sb = new StringBuilder(letters.Length);
                sb.Append(letters[0]);
                for (int i = 1; i < letters.Length; i++)
                {
                    char c = letters[i];
                    if (c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u') continue;
                    if (sb.Length > 0 && sb[sb.Length - 1] == c) continue;
                    sb.Append(c);
                }
                return sb.ToString();
            }
            private static bool SkeletonPrefixRelated(string a, string b)
            {
                return !String.IsNullOrEmpty(a) && !String.IsNullOrEmpty(b)
                    && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
            }
            private static string Soundex(string letters)
            {
                const string codes = "01230120022455012623010202";
                char[] r = { letters[0], '0', '0', '0' }; char prev = codes[letters[0] - 'a']; int c = 1;
                for (int i = 1; i < letters.Length && c < 4; i++)
                {
                    char l = letters[i]; if (l == 'h' || l == 'w') continue;
                    char code = codes[l - 'a']; if (code != '0' && code != prev) r[c++] = code; prev = code;
                }
                return new string(r);
            }
            private static int Lev(string a, string b, int lim, int[] row)
            {
                for (int j = 0; j <= b.Length; j++) row[j] = j;
                for (int i = 1; i <= a.Length; i++)
                {
                    int diag = row[0]; row[0] = i; int min = i;
                    for (int j = 1; j <= b.Length; j++)
                    {
                        int ab = row[j];
                        row[j] = Math.Min(Math.Min(ab, row[j - 1]) + 1, diag + (a[i - 1] == b[j - 1] ? 0 : 1));
                        min = Math.Min(min, row[j]); diag = ab;
                    }
                    if (min > lim) return lim + 1;
                }
                return row[b.Length];
            }
        }

        private static void TestHistory(string baseDir)
        {
            string path = Path.Combine(baseDir, "history.dat");
            TranscriptHistory history = new TranscriptHistory(path, 3);
            Check(history.Items.Count == 0, "history empty start");
            Check(history.Limit == 3, "history limit ctor");
            history.Add("");
            Check(history.Items.Count == 0, "history ignore empty");
            history.Add("   ");
            Check(history.Items.Count == 0, "history ignore whitespace");
            history.Add(null);
            Check(history.Items.Count == 0, "history ignore null");
            history.Add("first");
            history.Add("second");
            history.Add("third");
            Check(history.Items.Count == 3, "history add 3");
            Check(history.Items[0].Text == "third", "history newest first");
            Check(history.Items[2].Text == "first", "history oldest last");
            history.Add("fourth");
            Check(history.Items.Count == 3, "history limit trims");
            Check(history.Items[0].Text == "fourth", "history newest after trim");
            Check(history.Items[2].Text == "second", "history oldest evicted");
            history.Limit = 2;
            Check(history.Items.Count == 2, "history limit setter trims");
            Check(history.Items[0].Text == "fourth", "history limit setter newest");
            Check(history.Limit == 2, "history limit getter");

            string persistPath = Path.Combine(baseDir, "history2.dat");
            TranscriptHistory a = new TranscriptHistory(persistPath, 10);
            a.Add("hello persist");
            a.Add("second persist");
            Check(File.Exists(persistPath), "history file persisted");
            byte[] raw = File.ReadAllBytes(persistPath);
            string decoded = Encoding.UTF8.GetString(raw);
            Check(decoded.IndexOf("hello persist") < 0, "history file encrypted");
            TranscriptHistory b = new TranscriptHistory(persistPath, 10);
            Check(b.Items.Count == 2, "history persist count");
            Check(b.Items[0].Text == "second persist", "history persist newest");
            Check(b.Items[1].Text == "hello persist", "history persist oldest");

            a.Clear();
            Check(a.Items.Count == 0, "history clear count");
            Check(!File.Exists(persistPath), "history clear deletes file");
            TranscriptHistory c = new TranscriptHistory(persistPath, 10);
            Check(c.Items.Count == 0, "history clear persists");

            a.Add("held while cleared");
            File.WriteAllText(persistPath + ".tmp", "leftover");
            using (new FileStream(persistPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) a.Clear();
            Check(new TranscriptHistory(persistPath, 10).Items.Count == 0 && !File.Exists(persistPath + ".tmp"),
                "history clear empties a file another program holds and removes the temp file");

            File.WriteAllBytes(persistPath, new byte[] { 1, 2, 3, 4, 5 });
            TranscriptHistory d = new TranscriptHistory(persistPath, 10);
            Check(d.Items.Count == 0, "history corrupt empty");
            d.Add("after corrupt");
            Check(d.Items.Count == 1, "history add after corrupt");
            Check(d.Items[0].Text == "after corrupt", "history text after corrupt");
        }

        private static void TestLog(string baseDir)
        {
            string logPath = Path.Combine(baseDir, "app.log");
            AppLog log = new AppLog(logPath);
            log.Info("hello log");
            Check(File.Exists(logPath), "log file created");
            string content = File.ReadAllText(logPath, new UTF8Encoding(false));
            Check(content.IndexOf("INFO") >= 0, "log info level");
            Check(content.IndexOf("hello log") >= 0, "log info message");

            log.Info("line1\nline2\rline3");
            string content2 = File.ReadAllText(logPath, new UTF8Encoding(false));
            Check(content2.IndexOf("line1 line2 line3") >= 0, "log single line");

            log.Error("oops", new InvalidOperationException("bad thing"));
            string content3 = File.ReadAllText(logPath, new UTF8Encoding(false));
            Check(content3.IndexOf("ERROR") >= 0, "log error level");
            Check(content3.IndexOf("oops") >= 0, "log error message");
            Check(content3.IndexOf("bad thing") >= 0, "log error detail");

            string rollPath = Path.Combine(baseDir, "roll.log");
            string rollOld = Path.Combine(baseDir, "roll.old.log");
            string filler = new string('a', 600 * 1024);
            File.WriteAllText(rollPath, filler, new UTF8Encoding(false));
            AppLog rollLog = new AppLog(rollPath);
            rollLog.Info("rolled message");
            Check(File.Exists(rollOld), "log roll creates old log");
            Check(File.Exists(rollPath), "log roll new log exists");
            string newContent = File.ReadAllText(rollPath, new UTF8Encoding(false));
            Check(newContent.IndexOf("rolled message") >= 0, "log rolled message");
            Check(newContent.IndexOf("INFO") >= 0, "log rolled level");
        }

        private static void TestDescribeLabel()
        {
            uint modifiers;
            uint key;
            GlobalHotkeys.Describe(HotkeyChoice.CtrlSpace, out modifiers, out key);
            Check(modifiers == 0x0002 && key == 0x20, "describe ctrlspace");
            GlobalHotkeys.Describe(HotkeyChoice.CtrlShiftSpace, out modifiers, out key);
            Check(modifiers == (0x0002 | 0x0004) && key == 0x20, "describe ctrlshiftspace");
            GlobalHotkeys.Describe(HotkeyChoice.CtrlAltSpace, out modifiers, out key);
            Check(modifiers == (0x0002 | 0x0001) && key == 0x20, "describe ctrlaltspace");
            GlobalHotkeys.Describe(HotkeyChoice.AltShiftSpace, out modifiers, out key);
            Check(modifiers == (0x0001 | 0x0004) && key == 0x20, "describe altshiftspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.CtrlSpace) == "Ctrl+Space", "label ctrlspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.CtrlShiftSpace) == "Ctrl+Shift+Space", "label ctrlshiftspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.CtrlAltSpace) == "Ctrl+Alt+Space", "label ctrlaltspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.AltShiftSpace) == "Alt+Shift+Space", "label altshiftspace");
        }

        private static void TestCommandFor()
        {
            string command = Autostart.CommandFor("C:\\Tools\\Murmur.exe");
            Check(command == "\"C:\\Tools\\Murmur.exe\" --background", "autostart command quotes path and launches quietly");
            string empty = Autostart.CommandFor("");
            Check(empty == "\"\"", "commandfor empty");
        }

        private static void TestInputSize()
        {
            if (IntPtr.Size == 8)
            {
                Check(AutoPaste.InputSize == 40, "autopaste input size 40 on x64");
            }
            else
            {
                Check(AutoPaste.InputSize >= 28, "autopaste input size sane on x86");
            }
            System.Reflection.MethodInfo trySend = typeof(AutoPaste).GetMethod("TrySendCtrlV");
            Check(trySend != null, "autopaste trysend exists");
            Check(trySend.ReturnType == typeof(bool), "autopaste trysend returns bool");
            System.Reflection.ParameterInfo[] pars = trySend.GetParameters();
            Check(pars.Length == 1, "autopaste trysend one param");
            System.Reflection.MethodInfo send = typeof(AutoPaste).GetMethod("SendCtrlV");
            Check(send != null, "autopaste sendctrlv kept");
            Check(send.ReturnType == typeof(void), "autopaste sendctrlv void");
        }

        private static void TestAutoPasteGuard()
        {
            IntPtr window = new IntPtr(4242);
            AutoPasteTarget target = new AutoPasteTarget(window, 7);
            Check(target.IsCaptured, "autopaste captured target");
            Check(!new AutoPasteTarget(IntPtr.Zero, 7).IsCaptured, "autopaste zero hwnd not captured");

            string error;
            Check(AutoPaste.ValidateTarget(target, window, 7, false, out error), "autopaste valid snapshot accepted");
            Check(error == null, "autopaste valid snapshot no error");

            Check(!AutoPaste.ValidateTarget(new AutoPasteTarget(IntPtr.Zero, 7), IntPtr.Zero, 7, false, out error), "autopaste zero hwnd rejected");
            Check(error != null, "autopaste zero hwnd error");
            Check(!AutoPaste.ValidateTarget(target, new IntPtr(99), 7, false, out error), "autopaste changed window rejected");
            Check(error != null, "autopaste changed window error");
            Check(!AutoPaste.ValidateTarget(target, window, 8, false, out error), "autopaste changed clipboard rejected");
            Check(error != null, "autopaste changed clipboard error");
            Check(!AutoPaste.ValidateTarget(target, window, 7, true, out error), "autopaste held modifier rejected");
            Check(error != null, "autopaste held modifier error");

            bool injected;
            Check(RunGuardedAutoPaste(target, window, 7, false, out injected, out error), "autopaste guard delegate accepts valid snapshot");
            Check(injected, "autopaste guard delegate injects once");
            Check(error == null, "autopaste guard delegate valid no error");

            Check(!RunGuardedAutoPaste(new AutoPasteTarget(IntPtr.Zero, 7), IntPtr.Zero, 7, false, out injected, out error), "autopaste guard delegate zero hwnd");
            Check(!injected, "autopaste guard delegate zero hwnd no inject");
            Check(!RunGuardedAutoPaste(target, new IntPtr(99), 7, false, out injected, out error), "autopaste guard delegate changed window");
            Check(!injected, "autopaste guard delegate changed window no inject");
            Check(!RunGuardedAutoPaste(target, window, 8, false, out injected, out error), "autopaste guard delegate changed clipboard");
            Check(!injected, "autopaste guard delegate changed clipboard no inject");
            Check(!RunGuardedAutoPaste(target, window, 7, true, out injected, out error), "autopaste guard delegate held modifier");
            Check(!injected, "autopaste guard delegate held modifier no inject");

            bool injectorCalled = false;
            bool sent = AutoPaste.TrySendToTarget(
                target,
                delegate { return window; },
                delegate { return 7u; },
                delegate { return false; },
                delegate(out string injectError)
                {
                    injectorCalled = true;
                    injectError = "inject failed";
                    return false;
                },
                out error);
            Check(!sent, "autopaste injector failure returns false");
            Check(injectorCalled, "autopaste injector failure reached injector");
            Check(error == "inject failed", "autopaste injector failure error kept");

            injectorCalled = false;
            sent = AutoPaste.TrySendToTarget(
                target,
                ThrowForeground,
                delegate { return 7u; },
                delegate { return false; },
                delegate(out string injectError)
                {
                    injectorCalled = true;
                    injectError = null;
                    return true;
                },
                out error);
            Check(!sent, "autopaste provider failure returns false");
            Check(!injectorCalled, "autopaste provider failure no inject");
            Check(error != null, "autopaste provider failure error");

            Check(!AutoPaste.TrySendToTarget(target, null, null, null, null, out error), "autopaste guard null providers rejected");
            Check(error != null, "autopaste guard null providers error");

            System.Reflection.MethodInfo capture = typeof(AutoPaste).GetMethod("CaptureTarget");
            Check(capture != null, "autopaste capture target exists");
            Check(capture.ReturnType == typeof(AutoPasteTarget), "autopaste capture target returns target");
            Check(capture.GetParameters().Length == 0, "autopaste capture target takes no args");
            System.Reflection.MethodInfo guarded = typeof(AutoPaste).GetMethod(
                "TrySendToTarget",
                new Type[] { typeof(AutoPasteTarget), typeof(string).MakeByRefType() });
            Check(guarded != null, "autopaste guarded send exists");
            Check(guarded.ReturnType == typeof(bool), "autopaste guarded send returns bool");
        }

        private static void TestAutoPasteDelivery()
        {
            IntPtr current = new IntPtr(20);
            AutoPasteTarget snapshot = new AutoPasteTarget(current, 77);

            AutoPasteDelivery delivery = new AutoPasteDelivery();
            int sends = 0;
            bool held = true;
            AutoPaste.Injector guarded = delegate(out string message) {
                return AutoPaste.TrySendToTarget(snapshot, delegate { return current; }, delegate { return 77u; }, delegate { return held; },
                    delegate(out string failure) { sends++; failure = null; return true; }, out message);
            };
            string error;
            Check(delivery.Attempt(0, guarded, out error) == PasteProgress.WaitingForKeys && sends == 0, "held Ctrl waits instead of dropping paste");
            held = false;
            Check(delivery.Attempt(25, guarded, out error) == PasteProgress.Sent && sends == 1, "paste sends as soon as modifier released");
            Check(delivery.Attempt(50, guarded, out error) == PasteProgress.Skipped && sends == 1, "completed paste never sends twice");

            delivery = new AutoPasteDelivery();
            held = true;
            Check(delivery.Attempt(1000, guarded, out error) == PasteProgress.Skipped && sends == 1, "held-key retry is bounded");
            held = false;
            Check(delivery.Attempt(1025, guarded, out error) == PasteProgress.Skipped && sends == 1, "expired paste cannot fire later");

            delivery = new AutoPasteDelivery();
            Check(delivery.Attempt(1500, guarded, out error) == PasteProgress.Skipped && sends == 1, "late UI timer cannot paste after deadline even when keys are released");

            delivery = new AutoPasteDelivery();
            current = new IntPtr(30);
            Check(delivery.Attempt(0, guarded, out error) == PasteProgress.Skipped && sends == 1, "changed focus cancels even inside retry period");
            current = snapshot.WindowHandle;
            Check(delivery.Attempt(25, guarded, out error) == PasteProgress.Skipped && sends == 1, "returning focus never resurrects cancelled paste");
        }

        private static bool RunGuardedAutoPaste(
            AutoPasteTarget target,
            IntPtr foregroundWindow,
            uint clipboardSequence,
            bool modifierKeyHeld,
            out bool injected,
            out string error)
        {
            bool called = false;
            bool sent = AutoPaste.TrySendToTarget(
                target,
                delegate { return foregroundWindow; },
                delegate { return clipboardSequence; },
                delegate { return modifierKeyHeld; },
                delegate(out string injectError)
                {
                    called = true;
                    injectError = null;
                    return true;
                },
                out error);
            injected = called;
            return sent;
        }

        private static IntPtr ThrowForeground()
        {
            throw new InvalidOperationException("foreground lookup failed");
        }

        private static void TestDeleteFile(string baseDir)
        {
            string path = Path.Combine(baseDir, "todelete.dat");
            File.WriteAllText(path, "junk", new UTF8Encoding(false));
            Check(File.Exists(path), "deletefile setup exists");
            TranscriptHistory.DeleteFile(path);
            Check(!File.Exists(path), "deletefile deletes");
            bool threw = false;
            try
            {
                TranscriptHistory.DeleteFile(path);
            }
            catch
            {
                threw = true;
            }
            Check(!threw, "deletefile missing no throw");
            threw = false;
            try
            {
                TranscriptHistory.DeleteFile(null);
                TranscriptHistory.DeleteFile("");
            }
            catch
            {
                threw = true;
            }
            Check(!threw, "deletefile null empty no throw");
            string nested = Path.Combine(baseDir, "nested-delete.dat");
            File.WriteAllText(nested, "data", new UTF8Encoding(false));
            TranscriptHistory.DeleteFile(nested);
            Check(!File.Exists(nested), "deletefile nested deletes");
            TranscriptHistory history = new TranscriptHistory(nested, 5);
            history.Add("still works after deletefile");
            Check(history.Items.Count == 1, "deletefile history usable");
            Check(history.Items[0].Text == "still works after deletefile", "deletefile history text");
        }

        private static void TestHotkeyBothIds()
        {
            GlobalHotkeys hotkeys = new GlobalHotkeys();
            try
            {
                pressedCount = 0;
                cancelCount = 0;
                hotkeys.Pressed += OnTestPressed;
                hotkeys.CancelPressed += OnTestCancel;
                SendHotkey(hotkeys, 1);
                Check(pressedCount == 1, "hotkey id 1 raises pressed");
                SendHotkey(hotkeys, 3);
                Check(pressedCount == 2, "hotkey id 3 raises pressed");
                Check(cancelCount == 0, "hotkey main ids do not raise cancel");
                SendHotkey(hotkeys, 2);
                Check(cancelCount == 1, "hotkey cancel id raises cancel");
                Check(pressedCount == 2, "hotkey cancel does not raise pressed");
            }
            finally
            {
                hotkeys.Dispose();
            }
            Check(!hotkeys.SetCancelActive(true), "disposed hotkey owner reports cancel registration failure");
        }

        private static void OnTestPressed()
        {
            pressedCount++;
        }

        private static void OnTestCancel()
        {
            cancelCount++;
        }

        private static void SendHotkey(GlobalHotkeys hotkeys, int id)
        {
            System.Reflection.MethodInfo method = typeof(GlobalHotkeys).GetMethod("WndProc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Check(method != null, "hotkey wndproc exists");
            Message m = new Message();
            m.Msg = 0x0312;
            m.WParam = new IntPtr(id);
            m.LParam = IntPtr.Zero;
            m.HWnd = IntPtr.Zero;
            object[] args = new object[1];
            args[0] = m;
            try
            {
                method.Invoke(hotkeys, args);
            }
            catch (System.Reflection.TargetInvocationException)
            {
            }
        }
    }
}
