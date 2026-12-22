using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Windows.Forms;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Local;
using Thread = System.Threading.Thread;

namespace Murmur.Tests.App
{
    internal static class WiringTests
    {
        [STAThread]
        public static int Main()
        {
            try
            {
                ResetLiveSeams();
                // No test may reach the real clipboard.
                ClipboardRestore.WriteOverride = delegate(string text) { Copied.Add(text); return true; };
                RejectLateTranscript(0, 7, "cancelled take");
                RejectLateTranscript(8, 7, "superseded take");
                RejectLateTranscript(0, 0, "invalid take");
                CancelDelayedPaste();
                StaleLivePreviewResultPreservesInFlight();
                PacedLiveTypingStopsAtKeyUp();
                SpeculativePatchingAndForeignInput();
                QueueDrainsDuringStopping();
                SpeculativePauseAtomicAndSingleShot();
                ForeignInputBeforeAnyTypedPreservesAutoPaste();
                UiaTailMismatchBlocksBackspaces();
                HardwareFactsSetsIntegratedGpu();
                LivePreviewModesRouteCaptionAndTyping();
                PasteRules();
                BareLineBreakDelivery();
                IdleTimerStopsWhenIdle();
                MeetingsIgnoreVoiceCommands();
                FinishingMeetingBlocksDictation();
                LateMeetingStopLeavesTheTakeAlone();
                ExtraWorkMayUseTheGoodModelAgain();
                BuildLocalConfigMapsPreset();
                CaretFormattingConsistencyAndPasswordSkip();
                VerifiedTailCapAndForeignGenerationAbort();
                BackgroundChunkCacheTilingAndFallback();
                CohereChunkSecondsWhenMaxAudioUnknown();
                Wave3LongStreamRecoveryAndAdoptDeadline();
                Wave3ActivityPauseTriggersSpeculativeAndResumeCancels();
                StreamOwnershipAndRecoveryGuards();
                CorrectionLearnerTraySuggestionAndSave();
                ExtraTranscriptionsHonorCancelEpoch();
                CaretPrefixSurvivesTicksAndLateContext();
                CleanHypothesisSplit();
                EditorIdentityGuardsBackspaces();
                TailPatchNeverDuplicatesAndKeepsWatching();
                ChunkRunTokenAndPausePreference();
                CorrectionAlignmentFindsOnlyTheDelivery();
                CorrectionQueueSurvivesNewTakes();
                PunctuationSettingReachesThePipeline();
                TrayDialogsOpenOnce();
                AwayPausesAndReturnCatchesUp();
                RepeatedLeavingKeepsExactProgress();
                ElevatedWindowPausesWithoutInputEvents();
                OtherEditorOrCaretWaitsThenResumes();
                TargetEditDivergesForGood();
                CommandWhileAwayStopsCatchUp();
                CommandWordsInSpeechKeepTyping();
                SpokenCorrectionsTypeCorrected();
                VoiceCommandsOffTypeEverything();
                TypedTextOnlyGrows();
                MisheardNameWaitsForItsNextWord();
                MeetingsAndFilesCorrectTheName();
                SlowBoxKeepsTyping();
                SlowPasswordAnswersKeepTyping();
                FailedInputIsTriedAgain();
                ThinkingPauses();
                StopGoesWithItsWord();
                HeldStopAndTheUser();
                HeldStopAfterAnEdit();
                OpenStopAndTheUser();
                HeldStopOnlyBehindItsSentence();
                HeldStopAndLineBreaks();
                HeldStopInOtherWays();
                EditingKeepsLiveTyping();
                KeysThatAreNoEdit();
                EditedBoxThatCannotBeConfirmed();
                SentMessages();
                LateWordsStayInTheirConversation();
                NewParagraphNeedsNoSpace();
                HarmlessKeyAtTheEnd();
                SameWordsTwiceInTheBox();
                EditsMadeWithTheMouse();
                NothingIsTypedIntoAnOpenMenu();
                EscapeClosesTheMenuAndTheTakeGoesOn();
                LinesThatNeverArrivedAreReported();
                BoxesAsChromeReportsThem();
                BoxThatHidesItsText();
                WordsLostWhileLeaving();
                CaretGoesBack();
                CaretReturnKnowsBlanks();
                TextBehindTheDictationChanges();
                CaretStaysWhenInDoubt();
                CaretWaitsForTheUser();
                EditsWinOverSpeech();
                CaretGoesBackAtTheEnd();
                PillFollowsLiveTyping();
                EditFollowingCostsAndPrivacy();
                EditedTakeKeepsWholeTranscript();
                EveryEndingKeepsTheTextOnce();
                LeavingEarlyAndStoppingAway();
                LateCaretProbeKeepsRecoveredContext();
                CommittedOnlyResumesInsideAWord();
                PasswordOnReturnRefuses();
                ResumePreflightEdges();
                UnverifiableTargetNeverResumesBlind();
                CommittedEditorWithIdCatchesUp();
                UnconfirmedCaretGetsNoRemainder();
                RemainderPasteChecksTheCaret();
                ForeignInputOrderAndGaps();
                InterruptedFirstSendKeepsTheSeparator();
                RejectedResumeChangesNothing();
                SlowUiaRecoversWithoutLeaving();
                FinalPatchIgnoresSettledForeignInput();
                SessionLockAndSleepFinishTheTake();
                ResumeRecyclesTheWorkerOnce();
                NextTakeWaitsForThisOne();
                QueuedStartIsUsedOnce();
                OldEngineSettingsRunLocally();
                QueuedTakeReadsTheCaretLater();
                SecondMeetingIsRefused();
                PillAlertsReplaceTrayNotices();
                PillAlertsOffIsTheOldWay();
                PillAlertWordsMatchTheApp();
                PillAlertWordsMatchTheSource();
                InterruptedTailPatchKeepsTheText();
                SlowBoxGetsTheFinalCorrection();
                CapWarnsAndContinuesOnlyForASpeaker();
                OnlyEditableElementsGetLiveTyping();
                TakeStartChecksTheFocusedElement();
                SleepingChromiumAppIsAskedAgain();
                PowerMessagesReachTheTray();
                PreviewSurvivesWorkerHiccups();
                SlowPauseDecodesDoNotCostLiveWords();
                QuietWordsAreNotSilence();
                BreathsInAPauseAreSilence();
                RefusedDecodesAreNotLate();
                PartsOfALongGapAreTypedAtOnce();
                SlowPcPutsOffTheChunkDecode();
                UnseenWordsAreDecodedSeldom();
                ChunkCacheRetriesAfterAWhile();
                DivergedTakeIsStillLearnedFrom();
                PasteLastInTheTrayMenu();
                // Everything above ran the tray's own code. The Settings window is the only part that uses WPF.
                foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
                    Check(Array.IndexOf(new string[] { "PresentationFramework", "PresentationCore", "WindowsBase", "System.Xaml" }, loaded.GetName().Name) < 0, "the tray never loads " + loaded.GetName().Name);
                Console.WriteLine("PASS: cancelled, superseded and invalid transcript callbacks have no side effects; paste-last always pastes; speculative patching, queue draining, atomic speculative pause, foreign-input and UIA tail guards wired; Wave-3 Int16, activity, long-stream recovery and adopt-deadline checks passed.");
                Console.WriteLine("PASS: live typing pauses while the target is away, resumes after a verified return, catches up exactly once and still refuses edits, passwords and moved carets.");
                Console.WriteLine("PASS: locking, sleeping and the 15-minute cap keep what was said; the next take waits for the last one to settle; worker hiccups are retried; only editable elements get live typing.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
            }
        }

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly List<string> Copied = new List<string>(); // instead of the clipboard
        private const string MissingCopied = LiveTypingMessages.MissingPartCopied;

        private static void Set(TrayApp app, string field, object value)
        {
            typeof(TrayApp).GetField(field, Private).SetValue(app, value);
        }

        private static T Get<T>(TrayApp app, string field)
        {
            return (T)typeof(TrayApp).GetField(field, Private).GetValue(app);
        }

        private static object Call(TrayApp app, string method, params object[] arguments)
        {
            return typeof(TrayApp).GetMethod(method, Private).Invoke(app, arguments);
        }

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
        }

        // The caret space and casing of the first tick must survive every later tick and the final
        // text, and a context read that lands late must not change them.
        private static void CaretPrefixSurvivesTicksAndLateContext()
        {
            List<string> captured = new List<string>();
            TrayApp app = NewSpeculativeApp(captured);
            Set(app, "_textRules", new TextRules());
            Set(app, "_takeTextBeforeCaret", "Dear team");
            UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
            {
                return new UiaTextTailResult(false, false, "", true); // every UIA read times out
            };
            try
            {
                using (Timer typeTimer = new Timer())
                {
                    Set(app, "_liveTypeTimer", typeTimer);
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("", "Hello", "", false));
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("Hello world", "", "Hello world", true));
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("Hello world", "and more", "", false));
                }
                Check(String.Join("#", captured.ToArray()) == "0| hello#0| world#0| and more",
                    "each tick appends to the same caret-formatted prefix, also while UIA times out (got " + String.Join("#", captured.ToArray()) + ")");
                Check(!Get<bool>(app, "_liveTypingDiverged"), "a timed-out tail read never ends live typing");
                Check(Get<bool>(app, "_liveCaretContextLocked"), "the first live send freezes the caret context");

                // The user is in another window at key-up: the text typed live keeps its formatting.
                TakeTarget elsewhere = new TakeTarget();
                elsewhere.Window = new IntPtr(0x7777);
                Set(app, "_takeTarget", elsewhere);
                Check((string)Call(app, "FormatDeliveryTextForCaret", "Hello world and more", false) == " hello world and more",
                    "final text keeps the caret formatting of the text typed live");

                // Committed-only typing keeps the caret space although it queues single words.
                List<string> words = new List<string>();
                TrayApp committed = NewSpeculativeApp(words);
                Set(committed, "_textRules", new TextRules());
                Set(committed, "_takeTextBeforeCaret", "Dear team");
                Set(committed, "_liveUseSpeculative", false);
                using (Timer typeTimer = new Timer())
                {
                    Set(committed, "_liveTypeTimer", typeTimer);
                    Call(committed, "ApplyLivePreviewUpdate", LiveUpdate("Hello world", "", "Hello world", true));
                    TrayApp.LiveInputSender sender = Get<TrayApp.LiveInputSender>(committed, "_liveSenderOverride");
                    for (int i = 0; i < 20 && Get<Queue<string>>(committed, "_liveTypeQueue").Count > 0; i++) committed.SendNextLiveTypeRun(sender);
                    // Punctuation confirmed one preview later waits for the next word and attaches to the one that is typed already.
                    Call(committed, "ApplyLivePreviewUpdate", LiveUpdate("Hello world.", "", ".", true));
                    Check(words.Count == 2, "a full stop alone is not typed");
                    Call(committed, "ApplyLivePreviewUpdate", LiveUpdate("Hello world. Yes", "", "Yes", true));
                    for (int i = 0; i < 20 && Get<Queue<string>>(committed, "_liveTypeQueue").Count > 0; i++) committed.SendNextLiveTypeRun(sender);
                }
                Check(Get<StringBuilder>(committed, "_liveTypedBuilder").ToString() == " hello world. Yes",
                    "committed-only typing keeps the leading caret space and attaches late punctuation (got \"" + Get<StringBuilder>(committed, "_liveTypedBuilder") + "\")");

                // A context probe that lands after live typing began is ignored completely.
                TrayApp late = NewContextProbeApp(typeof(TrayApp), Private);
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                {
                    return new UiaTextTailResult(true, false, "Dear team", false, false, true, "7.1");
                };
                UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { return "Program.cs - Editor"; };
                Call(late, "BeginTakeContextSnapshot", 9);
                Set(late, "_liveCaretContextLocked", true);
                for (int i = 0; i < 60 && Get<string>(late, "_takeEditorRuntimeId") == null; i++)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                }
                Check(Get<string>(late, "_takeEditorRuntimeId") == "7.1", "the context probe ran and remembers the editor");
                Check(Get<string>(late, "_takeTextBeforeCaret") == null && Get<string[]>(late, "_takeContextTerms") == null,
                    "a late context snapshot must not change the take once live typing began");
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                UiaPasswordCheck.WindowTitleOverride = null;
            }

            Check(TrayApp.TrimTrailingWords(" hello big\nworld  ", 1) == " hello big", "trimming words keeps the leading space");
            Check(TrayApp.TrimTrailingWords(" hello", 3) == "", "trimming more words than there are leaves nothing");
        }

        // The combined hypothesis is cleaned once; the split must never put a space inside a token.
        private static void CleanHypothesisSplit()
        {
            string committed, tentative;
            TrayApp.SplitCleanHypothesis("send it", "send it tomorrow", "", out committed, out tentative);
            Check(committed == "send it" && tentative == "tomorrow", "plain split");
            TrayApp.SplitCleanHypothesis("send it", "send it, please", "", out committed, out tentative);
            Check(committed == "send it" && tentative == ", please", "left-attaching punctuation stays with the tentative part");
            TrayApp.SplitCleanHypothesis("open src", "open src/app now", "", out committed, out tentative);
            Check(committed == "open" && tentative == "src/app now", "a token across the seam moves to the tentative part whole");
            TrayApp.SplitCleanHypothesis("use wasapi", "use WASAPI loopback", "loopback", out committed, out tentative);
            Check(committed == "use wasapi" && tentative == "loopback", "a rewritten committed word leaves the stable text alone");
            TrayApp.SplitCleanHypothesis("", "maybe later", "", out committed, out tentative);
            Check(committed == "" && tentative == "maybe later", "nothing committed yet");
        }

        // Only a real identity or text mismatch ends live typing; "unknown" skips one patch.
        private static void EditorIdentityGuardsBackspaces()
        {
            List<string> captured = new List<string>();
            TrayApp app = NewSpeculativeApp(captured);
            Set(app, "_liveTarget", new LiveTypingTarget(new IntPtr(111), new IntPtr(222), null, "chrome.exe", "Chrome_WidgetWin_1", "421.7"));
            try
            {
                using (Timer typeTimer = new Timer())
                {
                    Set(app, "_liveTypeTimer", typeTimer);
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "xyz", "hello world", true));
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars) { return new UiaTextTailResult(false, false, "", true); };
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "abc", "", false));
                    Check(captured.Count == 1 && !Get<bool>(app, "_liveTypingDiverged"), "a timed-out read carries no editor id and is not a different editor");

                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars) { return new UiaTextTailResult(true, false, "hello world xyz", false, false, true, "421.7"); };
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "abc", "", false));
                    Check(captured.Count == 2 && captured[1] == "3|abc", "the same editor allows the patch");

                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars) { return new UiaTextTailResult(true, false, "hello world abc", false, false, true, "42.9"); };
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "def", "", false));
                    Check(captured.Count == 2 && Get<bool>(app, "_liveTypingDiverged"), "another editor in the same window ends live typing without backspaces");
                }
            }
            finally { UiaPasswordCheck.TailProbeOverride = null; }
        }

        private static ReconcilePlan AppendPlan(string text)
        {
            ReconcilePlan plan = new ReconcilePlan();
            plan.Action = ReconcileAction.TailPatch;
            plan.TypeText = text;
            return plan;
        }

        // A tail patch that was partly typed, aborted or aimed at another editor must never be
        // pasted as well, and foreign input is watched without a gap from key-up to the patch.
        private static void TailPatchNeverDuplicatesAndKeepsWatching()
        {
            Check(TrayApp.MayRetryFailedAppend(0, false, LiveSendResult.InputFailed), "nothing was typed: the append may be pasted instead");
            Check(!TrayApp.MayRetryFailedAppend(0, true, LiveSendResult.InputFailed), "a partial insert is never pasted again");
            Check(!TrayApp.MayRetryFailedAppend(0, false, LiveSendResult.Aborted), "an aborted patch is never pasted");
            Check(!TrayApp.MayRetryFailedAppend(0, false, LiveSendResult.TargetChanged), "a changed editor is never pasted into");
            Check(!TrayApp.MayRetryFailedAppend(2, false, LiveSendResult.InputFailed), "a rewrite is never pasted as an append");

            ReconcilePlan rewrite = AppendPlan("now");
            rewrite.Backspaces = 5;
            Check(TrayApp.TextAfterTailPatch("send it later", rewrite) == "send it now", "corrections are learned against what the document holds");

            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { });
            using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
            using (Murmur.App.Audio.MicLevelMeter mic = new Murmur.App.Audio.MicLevelMeter(new Murmur.App.Audio.TakeAudioBuffer()))
            {
                try
                {
                    TrayApp app = NewSpeculativeApp(new List<string>());
                    AppSettings settings = new AppSettings();
                    Set(app, "_settings", settings);
                    Set(app, "_input", hook);
                    Set(app, "_mic", mic);
                    Set(app, "_overlay", overlay);
                    Set(app, "_clipboardRestore", new ClipboardRestore());
                    Set(app, "_ui", overlay);
                    Set(app, "_cachedChunkLock", new object());

                    hook.SetTakeActive(true);
                    hook.SetDeliveryWatch(true);
                    long generation = hook.ForeignInputGeneration;
                    Call(app, "EndTakeUi", false, true);
                    Check(hook.DeliveryWatchActive, "ending the take UI keeps the delivery watch on for the tail patch");
                    InvokeHookKeyboardForWiring(hook, 0x43); // the user types exactly in between
                    Check(hook.ForeignInputGeneration != generation, "input between the take end and the tail patch is still seen");

                    Call(app, "BeginLiveTailPatch", 5, null, AppendPlan(" tail"), "typed", "typed tail", null, "", false, false, null, generation);
                    Check(Get<string>(app, "_lastResultNotice") == MissingCopied && Copied[Copied.Count - 1] == " tail",
                        "the aborted patch leaves the missing part to the user instead of pasting it");
                    Check(!hook.DeliveryWatchActive, "the watch ends with the patch");

                    foreach (LiveSendResult result in new[] { LiveSendResult.InputFailed, LiveSendResult.TargetChanged })
                    {
                        Set(app, "_lastResultNotice", null);
                        Call(app, "HandleTailPatchFailure", 5, AppendPlan(" tail"), "typed", "typed tail", null, "", false, false, result, "test", true, null);
                        string notice = Get<string>(app, "_lastResultNotice");
                        Check(notice == MissingCopied && Copied[Copied.Count - 1] == " tail", result + ": a partial insert is not pasted again");
                    }

                    hook.SetDeliveryWatch(true);
                    Call(app, "EndTakeUi", false, false);
                    Check(!hook.DeliveryWatchActive, "any other take end turns the watch off");
                }
                finally { hook.Dispose(); }
            }
        }

        // ---- Pause while the target is away, verified resume, catch-up ----

        private static readonly IntPtr FakeTarget = new IntPtr(111), FakeFocus = new IntPtr(222);

        // The fake handles other tests type into count as focused, as they would be during a take.
        private static void ResetLiveSeams()
        {
            UnicodeTextInjector.ForegroundWindowOverride = delegate { return FakeTarget; };
            UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window) { return window == FakeTarget ? FakeFocus : IntPtr.Zero; };
            UnicodeTextInjector.ModifierHeldOverride = null;
            UnicodeTextInjector.MouseButtonHeldOverride = null;
            UnicodeTextInjector.SendInputOverride = null;
            UiaPasswordCheck.TailProbeOverride = null;
            UiaPasswordCheck.CaretMoveOverride = null;
            AutoPaste.SendStrokesOverride = null;
            ImeState.ProbeOverride = null;
            DesktopGuard.IsDefaultDesktopOverride = delegate { return true; }; // also when the tests run on a locked PC
        }

        // A take typing into a fake document, with real hook events and a hand-driven clock.
        private sealed class AwayHarness : IDisposable
        {
            public const int Alt = 0x12, Ctrl = 0x11;
            public static readonly IntPtr Other = new IntPtr(999);
            public readonly TrayApp App;
            public readonly StringBuilder Document = new StringBuilder();
            public readonly List<string> Sent = new List<string>();
            public readonly ShortcutHook Hook;
            public IntPtr Foreground = FakeTarget, Focus = FakeFocus;
            public bool Modifier, MouseHeld, Selection, PasswordTail, TailTimesOut;
            public string EditorId = "421.7";
            public int OpenFrom = -1;      // where the committed text of the updates may still change
            public string After;            // what follows the caret; null: an editor that does not tell
            public long Now = 1000;
            public int TailReads;
            public int SlowReads;           // this many reads time out first
            public int ReadMs;              // how long the box needs for each answer
            public LiveSendResult? FailNextSend;
            public int PartialInputs = -1;  // the next send gets only this many events through
            public Action AfterSend;
            public int CaretMoves, CtrlEnds;
            public Action BeforeMove;       // runs between the search and the last look
            public Func<bool> Select;       // what Select really does; null: it moves the caret
            private IntPtr clickRoot;
            private bool clickInClient;
            private readonly string logPath = Path.Combine(Path.GetTempPath(), "murmur-away-" + Guid.NewGuid().ToString("N") + ".log");
            private readonly HashSet<int> down = new HashSet<int>();
            private readonly Timer typeTimer = new Timer();
            private readonly Control ui = new Control();

            public AwayHarness(LiveTargetTier tier, bool speculative, bool editorIdKnown = false)
            {
                App = NewSpeculativeApp(new List<string>());
                Set(App, "_log", new AppLog(logPath));
                Set(App, "_liveTargetTier", tier);
                Set(App, "_liveUseSpeculative", speculative);
                Set(App, "_textRules", new TextRules());
                Set(App, "_liveTypeTimer", typeTimer);
                Set(App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "chrome.exe", "Chrome_WidgetWin_1",
                    tier == LiveTargetTier.TierA_Verified || editorIdKnown ? EditorId : null));
                ui.CreateControl();
                Set(App, "_ui", ui);
                Hook = new ShortcutHook(delegate(ShortcutAction action) { }, delegate(int vk) { return down.Contains(vk); });
                Hook.SetTakeActive(true);
                Set(App, "_input", Hook);
                // The real callback reads the foreground window of this desktop: put the fake one in its place.
                Hook.ForeignInputDetail += delegate(ForeignInputInfo info)
                {
                    Detail(new ForeignInputInfo(info.Kind, info.Vk, info.Ctrl, info.Alt, info.Shift, info.Win,
                        info.MouseX, info.MouseY, info.Generation, Foreground));
                };
                Set(App, "_livePauseClockOverride", new Func<long>(delegate { return Now; }));
                Set(App, "_liveClickInspectorOverride", new TrayApp.LiveClickInspector(
                    delegate(int x, int y, IntPtr target, out IntPtr root, out bool inClient) { root = clickRoot; inClient = clickInClient; }));
                Set(App, "_liveSenderOverride", new TrayApp.LiveInputSender(Send));
                UnicodeTextInjector.ForegroundWindowOverride = delegate { return Foreground; };
                UnicodeTextInjector.FocusOfOverride = delegate(IntPtr window) { return window == FakeTarget ? Focus : IntPtr.Zero; };
                UnicodeTextInjector.ModifierHeldOverride = delegate { return Modifier; };
                UnicodeTextInjector.MouseButtonHeldOverride = delegate { return MouseHeld; };
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                {
                    TailReads++;
                    if (TailTimesOut || SlowReads-- > 0) return new UiaTextTailResult(false, false, "", true);
                    if (ReadMs > 0) Thread.Sleep(ReadMs);
                    string text = Text;
                    if (text.Length > maxChars) text = text.Substring(text.Length - maxChars);
                    UiaTextTailResult result = new UiaTextTailResult(true, Selection, text, false, PasswordTail, true, EditorId);
                    result.TextAfter = After == null || After.Length <= UiaPasswordCheck.MaxTextAfterChars ? After : After.Substring(0, UiaPasswordCheck.MaxTextAfterChars);
                    return result;
                };
                UiaPasswordCheck.CaretMoveOverride = MoveCaret;
                AutoPaste.SendStrokesOverride = delegate(KeyStroke[] keys)
                {
                    Check(keys.Length == 4 && keys[0].VirtualKey == 0x11 && !keys[0].KeyUp && keys[1].VirtualKey == 0x23 && !keys[1].KeyUp
                        && keys[2].VirtualKey == 0x23 && keys[2].KeyUp && keys[3].VirtualKey == 0x11 && keys[3].KeyUp, "Ctrl+End, and Ctrl is let go");
                    CtrlEnds++;
                    if (Select == null || Select()) PlaceCaret(Text.Length + After.Length);
                    return true;
                };
            }

            // The search of UiaPasswordCheck in this box, on the caller's thread.
            private CaretMove MoveCaret(string after, Func<string, string, bool> isPlace, Func<bool> mayMove)
            {
                CaretMoves++;
                if (PasswordTail) return CaretMove.Unreadable;
                if (Selection) return CaretMove.Selection;
                string box = Text + After;
                int place;
                if (after.Length < UiaPasswordCheck.MaxTextAfterChars)
                {
                    place = LiveSeal.CharsFromEnd(box, after);
                    if (place < 0) return CaretMove.NotFound;
                    place = box.Length - place;
                }
                else
                {
                    if (!LiveSeal.FindOnce(Text, After, after, out place)) return CaretMove.NotFound;
                    place += Text.Length;
                }
                string before = box.Substring(0, place), behind = box.Substring(place);
                if (before.Length > UiaPasswordCheck.MaxTailChars) before = before.Substring(before.Length - UiaPasswordCheck.MaxTailChars);
                if (behind.Length > UiaPasswordCheck.MaxTextAfterChars) behind = behind.Substring(0, UiaPasswordCheck.MaxTextAfterChars);
                if (!isPlace(before, behind)) return CaretMove.NotFound;
                if (BeforeMove != null) BeforeMove();
                if (behind.Length == 0) return CaretMove.AtBoxEnd;
                if (!mayMove()) return CaretMove.Interrupted;
                if (Select == null || Select()) PlaceCaret(place);
                return CaretMove.Selected;
            }

            public void PlaceCaret(int place)
            {
                string box = Text + After;
                Edit(box.Substring(0, place), box.Substring(place));
            }

            // Document and After are the box on either side of the caret.
            public void Edit(string before, string after = null)
            {
                Document.Length = 0;
                Document.Append(before);
                if (after != null) After = after;
            }

            public LiveSendResult Send(LiveTypingTarget target, int backspaces, string text, bool allowPasswordCache,
                out bool partialInsert, out string error)
            {
                partialInsert = false;
                error = "test";
                if (FailNextSend.HasValue)
                {
                    LiveSendResult failure = FailNextSend.Value;
                    FailNextSend = null;
                    return failure;
                }
                if (Foreground != FakeTarget) return LiveSendResult.FocusLost;
                if (PartialInputs >= 0)
                {
                    partialInsert = true;
                    Land(backspaces, text, PartialInputs);
                    PartialInputs = -1;
                    return LiveSendResult.InputFailed;
                }
                lock (Document)
                {
                    Document.Length -= backspaces;
                    Document.Append(text);
                }
                Sent.Add(backspaces + "|" + text);
                Action after = AfterSend;
                AfterSend = null;
                if (after != null) after();
                return LiveSendResult.Sent;
            }

            // What SendInput does with these events: a key and its release each, backspaces first.
            public void Land(int backspaces, string text, int inputs)
            {
                UnicodeTextInjector.LastSentInputs = inputs;
                for (int key = 0; key < (inputs + 1) / 2; key++)
                {
                    if (key < backspaces) Document.Length--;
                    else Document.Append(text[key - backspaces]);
                }
            }

            public string Text { get { lock (Document) return Document.ToString(); } }
            public string Recorded { get { return Get<StringBuilder>(App, "_liveTypedBuilder").ToString(); } }
            public LivePauseResumeGate Gate { get { return (LivePauseResumeGate)typeof(TrayApp).GetProperty("PauseGate", Private).GetValue(App, null); } }
            public bool Paused { get { return Gate.IsPaused; } }
            public string Log { get { return File.Exists(logPath) ? File.ReadAllText(logPath) : ""; } }

            public bool Flag(string name) { return Get<bool>(App, name); }

            private string lastCommitted = "", lastTentative = "";

            // The recognizer goes on listening and hears nothing new.
            public void Quiet(int ms)
            {
                Now += ms;
                Say(lastCommitted, lastTentative);
            }

            public void Say(string committed, string tentative)
            {
                lastCommitted = committed;
                lastTentative = tentative;
                LiveAgreementUpdate update = LiveUpdate(committed, tentative, committed, committed.Length > 0);
                update.OpenFrom = OpenFrom;
                Call(App, "ApplyLivePreviewUpdate", update);
                LateAnswer();
            }

            public void Poll(int advanceMs)
            {
                Now += advanceMs;
                do
                {
                    Call(App, "PollLiveTypingPauseResume");
                    while (Flag("_liveCaretMoving"))
                    {
                        System.Threading.Thread.Sleep(1);
                        Application.DoEvents();
                    }
                }
                while (LateAnswer());
            }

            // On a busy PC even this box may need too long for a read: its answer comes through the message loop.
            private bool LateAnswer()
            {
                object read = ReadMs > 0 ? null : typeof(TrayApp).GetField("_liveLateRead", Private).GetValue(App);
                if (read == null) return false;
                Settle(this);
                return true;
            }

            public void Leave()
            {
                Foreground = Other;
                Poll(30);
                Check(Paused, "leaving the target pauses");
            }

            // Back in front; the first tick starts the settle time and the second is past it.
            public void Return()
            {
                Foreground = FakeTarget;
                Poll(30);
                Poll(400);
            }

            public void Drain()
            {
                for (int i = 0; i < 200 && Flag("_liveCatchUpFlushing"); i++)
                {
                    if (Flag("_liveUseSpeculative")) Call(App, "RunLiveCatchUpStep");
                    else App.SendNextLiveTypeRun(Send);
                    LateAnswer();
                }
                Check(!Flag("_liveCatchUpFlushing"), "a catch-up always ends");
                Check(Recorded.Length == 0 || Text.EndsWith(Recorded, StringComparison.Ordinal), "the typed record matches the document");
            }

            public void Key(int vk, params int[] held)
            {
                foreach (int modifier in held) down.Add(modifier);
                InvokeHookKeyboardForWiring(Hook, vk);
                foreach (int modifier in held) down.Remove(modifier);
                DeliverInput();
            }

            public void Click(IntPtr root, bool inClient, bool right = false)
            {
                clickRoot = root;
                clickInClient = inClient;
                IntPtr memory = Marshal.AllocHGlobal(32);
                try
                {
                    for (int i = 0; i < 32; i++) Marshal.WriteByte(memory, i, 0);
                    typeof(ShortcutHook).GetMethod("MouseCallback", Private).Invoke(Hook, new object[] { 0, new IntPtr(right ? 0x204 : 0x201), memory });
                }
                finally { Marshal.FreeHGlobal(memory); }
                DeliverInput();
            }

            // The hook's message loop does not run here: drain its queue, then pump the UI thread.
            public bool HoldInput;          // the UI thread is busy: what the hook saw waits
            public void DeliverInput()
            {
                if (HoldInput) return;
                typeof(ShortcutHook).GetMethod("DrainForeignInputDetails", Private).Invoke(Hook, null);
                Application.DoEvents();
            }

            public void Detail(ForeignInputInfo info)
            {
                Call(App, "OnForeignInputDetailDuringTake", info);
            }

            // Normal committed-only typing: one run per timer tick.
            public void TypeQueued()
            {
                for (int i = 0; i < 200 && Get<Queue<string>>(App, "_liveTypeQueue").Count > 0; i++) App.SendNextLiveTypeRun(Send);
            }

            // Key-up, then the decision where the final text goes (without delivering it).
            public ReconcilePlan Finish(string final)
            {
                Set(App, "_stopping", true);
                typeof(TrayApp).GetMethod("StopLocalLivePreviewForFinal", Private, null, Type.EmptyTypes, null).Invoke(App, null);
                return (ReconcilePlan)Call(App, "PlanLiveReconciliation", Recorded, final);
            }

            public void Dispose()
            {
                Call(App, "StopLiveCatchUpTimer");
                typeTimer.Dispose();
                Hook.Dispose();
                ui.Dispose();
                ResetLiveSeams();
                try { File.Delete(logPath); } catch (IOException) { }
            }
        }

        private const string SlowWords = "we walked along the river until the evening and then the others came back with bread and cheese for all of us";

        // Speech at an even pace into a box that needs readMs for each answer; every third word is first heard wrong.
        // Real time. Reports the longest time in which nothing was typed, the longest time the UI thread was held up,
        // and the words missing when the last one was heard.
        private static void SpeakIntoSlowBox(AwayHarness take, int readMs, int strideMs, string[] words, out long still, out long held, out int missing)
        {
            take.ReadMs = readMs;
            Stopwatch time = Stopwatch.StartNew(), call = new Stopwatch();
            long lastSent = 0;
            int sends = 0;
            still = held = 0;
            for (int i = 1; i <= words.Length; i++)
            {
                string tentative = words[i - 1] + (i % 3 == 0 && i < words.Length ? "ly" : "");
                call.Restart();
                take.Now = 1000 + time.ElapsedMilliseconds;
                take.Say(String.Join(" ", words, 0, i - 1), tentative);
                held = Math.Max(held, call.ElapsedMilliseconds);
                while (time.ElapsedMilliseconds < i * strideMs)
                {
                    call.Restart();
                    Application.DoEvents();
                    take.Now = 1000 + time.ElapsedMilliseconds;
                    Call(take.App, "PollLiveTypingPauseResume");
                    held = Math.Max(held, call.ElapsedMilliseconds);
                    if (take.Sent.Count > sends)
                    {
                        sends = take.Sent.Count;
                        lastSent = time.ElapsedMilliseconds;
                    }
                    still = Math.Max(still, time.ElapsedMilliseconds - lastSent);
                    Thread.Sleep(10);
                }
            }
            missing = words.Length - take.Text.Split(' ').Length;
        }

        private static void SlowBoxKeepsTyping()
        {
            string measure = Environment.GetEnvironmentVariable("MURMUR_TEST_READ_MS"); // one longer case, with numbers
            foreach (int readMs in measure != null ? new[] { Int32.Parse(measure) } : new[] { 60, 300 })
            {
                using (AwayHarness take = VerifiedTake())
                {
                    long still, held;
                    int missing;
                    string[] words = SlowWords.Split(' ');
                    if (measure == null) Array.Resize(ref words, 11);
                    SpeakIntoSlowBox(take, readMs, measure == null ? 100 : 200, words, out still, out held, out missing);
                    if (measure != null)
                        Console.WriteLine("  box answers in {0} ms: nothing typed for {1} ms, UI held up {2} ms, {3} words missing, {4} sends, {5} reads{6}",
                            readMs, still, held, missing, take.Sent.Count, take.TailReads, take.Flag("_liveTypingDiverged") ? ", STOPPED" : take.Paused ? ", paused" : "");
                    // Nobody says anything more: the answer alone brings the words that waited for it.
                    for (int i = 0; i < 300 && take.Text != String.Join(" ", words); i++)
                    {
                        Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    Check(take.Text == String.Join(" ", words) || measure != null, "a box that answers in " + readMs + " ms gets every word (" + take.Text + ")");
                }
            }
            // An answer that comes after a key says nothing about the text any more.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "xyz");
                take.ReadMs = 100;
                take.Say("hello world", "abc");
                int sends = take.Sent.Count;
                take.HoldInput = true;
                take.Key(0x41);
                Pump(300);
                Check(take.Sent.Count == sends && take.TailReads == 1, "nothing is removed after a key");
            }
            // An answer nobody needed when it came is not kept: half a minute later the box may say something else.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "xyz");
                take.ReadMs = 100;
                take.Say("hello world", "abc");
                take.Say("hello world", "xyz");
                Settle(take);
                Check(take.Sent.Count == 1 && take.TailReads == 1, "the answer came when there was nothing to correct");
                take.ReadMs = 0;
                take.Now += 30000;
                take.Edit("hello world, my own");
                take.Say("hello world", "abc");
                Check(take.Text == "hello world, my own" && take.TailReads == 2, "an old answer removes nothing (" + take.Text + ")");
            }
            // The app has not shown the last words yet: that is no edit, and typing goes on when it has.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "xyz");
                string all = take.Text;
                take.Edit("hello wor");
                take.Say("hello world", "abc");
                Settle(take);
                Check(take.Sent.Count == 1 && !take.Flag("_liveTypingDiverged"), "a box that lags behind is no stop");
                take.Edit(all);
                take.Now += 1000;
                take.Say("hello world", "abc");
                Settle(take);
                Check(take.Text == "hello world abc", "it goes on when the box has caught up (" + take.Text + ")");
                take.Edit("something else entirely");
                take.Say("hello world", "def");
                Settle(take);
                take.Now += 3100;
                take.Say("hello world", "def");
                Settle(take);
                Check(take.Text == "something else entirely" && take.Flag("_liveTypingDiverged"), "a text that stays different ends live typing");
            }
        }

        // Notepad did not answer in time and got nothing: the words go out with the next ones, but not for ever.
        private static void FailedInputIsTriedAgain()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                bool speculative = tier != LiveTargetTier.TierC_CommittedOnly;
                using (AwayHarness take = new AwayHarness(tier, speculative))
                {
                    Speak(take, "one two");
                    take.FailNextSend = LiveSendResult.InputFailed;
                    take.Say("one two three", "");
                    Check(take.Text == "one two", tier + ": the send has failed");
                    Speak(take, "one two three four");
                    Check(take.Text == "one two three four" && take.Recorded == take.Text, tier + ": the next one brings all words once (" + take.Text + ")");
                    for (int i = 0; i < 12; i++)
                    {
                        take.Now += 500;
                        take.FailNextSend = LiveSendResult.InputFailed;
                        take.Say("one two three four five" + new string('x', i), "");
                    }
                    take.FailNextSend = null;
                    Speak(take, "one two three four five six");
                    Check(take.Text == "one two three four" && !(take.Flag("_liveTypingEligible") && !take.Flag("_liveTypingDiverged")), tier + ": an app that never takes them ends live typing (" + take.Text + ")");
                }
                using (AwayHarness take = new AwayHarness(tier, speculative))
                {
                    Speak(take, "one two");
                    foreach (string words in new[] { "one two three", "one two three four" })
                    {
                        take.FailNextSend = LiveSendResult.InputFailed;
                        take.Say(words, "");
                        take.Now += 6000;
                    }
                    Speak(take, "one two three four five");
                    Check(take.Text == "one two three four five", tier + ": two failures with a silence in between are not five seconds of them (" + take.Text + ")");
                }
                using (AwayHarness take = new AwayHarness(tier, speculative))
                {
                    Speak(take, "one two");
                    take.PartialInputs = 3;
                    take.Say("one two three", "");
                    Check(take.Flag("_liveTypingDiverged"), tier + ": a send that went in partly is never repeated");
                }
            }
        }

        // An app that needs answerMs to say that the focus is in no password box. The clock of the kept answer runs
        // five times as fast, so its five seconds end several times in this take.
        private static void SlowPasswordAnswersKeepTyping()
        {
            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierA_Verified, LiveTargetTier.TierB_Guarded })
                foreach (int answerMs in new[] { 20, 300 })
                    using (AwayHarness take = new AwayHarness(tier, true))
                    {
                        Stopwatch time = Stopwatch.StartNew();
                        long waited = 0, longest = 0, still = 0, lastSent = 0;
                        int refused = 0, probes = 0;
                        UiaPasswordCheck.ResetCacheForTests();
                        UiaPasswordCheck.ClockOverride = delegate { return 1000 + time.ElapsedMilliseconds * 5; };
                        UiaPasswordCheck.ProbeOverride = delegate { probes++; Thread.Sleep(answerMs); return PasswordCheckResult.NotPassword; };
                        Set(take.App, "_liveSenderOverride", new TrayApp.LiveInputSender(
                            delegate(LiveTypingTarget target, int backspaces, string text, bool cache, out bool partial, out string error)
                            {
                                Stopwatch wait = Stopwatch.StartNew();
                                PasswordCheckResult answer = UiaPasswordCheck.CheckForeground(FakeTarget, FakeFocus, cache,
                                    UiaPasswordCheck.DefaultTimeoutMilliseconds, UiaPasswordCheck.TakeBurstCacheMilliseconds);
                                waited += wait.ElapsedMilliseconds;
                                longest = Math.Max(longest, wait.ElapsedMilliseconds);
                                if (answer == PasswordCheckResult.NotPassword)
                                {
                                    still = Math.Max(still, time.ElapsedMilliseconds - lastSent);
                                    lastSent = time.ElapsedMilliseconds;
                                    return take.Send(target, backspaces, text, cache, out partial, out error);
                                }
                                refused++;
                                partial = false;
                                error = "slow";
                                return LiveSendResult.UiaTimeout;
                            }));
                        try
                        {
                            string[] words = SlowWords.Split(' ');
                            UiaPasswordCheck.CheckForeground(FakeTarget, FakeFocus, false); // at take start, as InspectTarget does
                            for (int i = 1; i <= words.Length; i++)
                            {
                                take.Now = 1000 + time.ElapsedMilliseconds;
                                take.Say(String.Join(" ", words, 0, i), "");
                                for (int j = 0; j < 4; j++)
                                {
                                    Pump(20);
                                    take.Now = 1000 + time.ElapsedMilliseconds;
                                    Call(take.App, "PollLiveTypingPauseResume");
                                }
                            }
                            still = Math.Max(still, time.ElapsedMilliseconds - lastSent);
                            int missing = words.Length - take.Text.Split(' ').Length;
                            if (Environment.GetEnvironmentVariable("MURMUR_TEST_READ_MS") != null)
                                Console.WriteLine("  {0}, password answer in {1} ms: UI waited {2} ms (longest {3}), {4} sends refused, nothing typed for {5} ms, {6} words missing, {7} questions{8}",
                                    tier, answerMs, waited, longest, refused, still, missing, probes, take.Flag("_liveTypingUiaTimedOut") ? ", STOPPED" : take.Paused ? ", paused" : "");
                            else Check(missing <= 1 && !take.Flag("_liveTypingUiaTimedOut"), tier + ", " + answerMs + " ms: slow answers stop nothing (" + take.Text + ")");
                        }
                        finally
                        {
                            Pump(answerMs + 50); // the last question has its answer
                            UiaPasswordCheck.ProbeOverride = null;
                            UiaPasswordCheck.ClockOverride = null;
                            UiaPasswordCheck.ResetCacheForTests();
                        }
                    }
        }

        // A busy PC may need more than the 40 ms for a read.
        private static void Settle(AwayHarness take)
        {
            for (int i = 0; i < 300; i++)
            {
                object read = typeof(TrayApp).GetField("_liveLateRead", Private).GetValue(take.App);
                if (read == null || (bool)read.GetType().GetField("Answered").GetValue(read)) return;
                Pump(10);
            }
        }

        private static void Pump(int ms)
        {
            Stopwatch time = Stopwatch.StartNew();
            while (time.ElapsedMilliseconds < ms)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
        }

        // A pause to think in the middle of a sentence or after one: no stop while it lasts, the right text with the
        // next word, never a stop that is typed and taken back, and the last one at the end of the take.
        private static void ThinkingPauses()
        {
            // heard before the pause | heard after it | typed in the pause | typed after it | final transcript | box at the end
            string[][] cases = {
                new[] { "I went to the.", "I went to the. shop yesterday", "I went to the", "I went to the shop yesterday", "I went to the shop yesterday.", "I went to the shop yesterday." },
                new[] { "this is slow.", "this is slow. because it waits", "this is slow", "this is slow because it waits", "this is slow because it waits.", "this is slow because it waits." },
                new[] { "We went home.", "We went home. Then we slept", "We went home", "We went home. Then we slept", "We went home. Then we slept.", "We went home. Then we slept." },
                new[] { "Is it late?", "Is it late? We can go", "Is it late", "Is it late? We can go", "Is it late? We can go.", "Is it late? We can go." },
                new[] { "but...", "but... It is late", "but", "but it is late", "but it is late.", "but it is late." },
                new[] { "we can...", "we can... do it tomorrow", "we can", "we can do it tomorrow", "we can... do it tomorrow.", "we can do it tomorrow." },
                new[] { "we can\u2026", "we can\u2026 do it tomorrow", "we can", "we can do it tomorrow", "we can do it tomorrow.", "we can do it tomorrow." },
                new[] { "We went home...", "We went home... Then we slept", "We went home", "We went home. Then we slept", "We went home... Then we slept...", "We went home. Then we slept." },
                new[] { "I like it but.", "I like it but. Sometimes it waits", "I like it but", "I like it but sometimes it waits", "I like it but. Sometimes it waits.", "I like it but sometimes it waits." },
                new[] { "We had tea, milk, etc.", "We had tea, milk, etc. and cake", "We had tea, milk, etc", "We had tea, milk, etc. and cake", "We had tea, milk, etc. and cake.", "We had tea, milk, etc. and cake." },
                new[] { "We went home. Um.", "We went home. Um. then we slept", "We went home", "We went home. Then we slept", "We went home. Um. then we slept.", "We went home. Then we slept." },
            };
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string[] c in cases)
                {
                    string name = tier + ", " + c[0] + ": ";
                    foreach (bool away in new[] { false, true })
                    {
                        using (AwayHarness take = PauseTake(tier))
                        {
                            SpeakWords(take, "", c[0]);
                            take.Quiet(2500);
                            take.TypeQueued();
                            Check(take.Text == c[2], name + "no stop in the pause (" + take.Text + ")");
                            Check(take.Sent.TrueForAll(delegate(string sent) { return sent.StartsWith("0|", StringComparison.Ordinal); }), name + "and none taken back");
                            int sends = take.Sent.Count;
                            if (away) take.Leave();
                            SpeakWords(take, c[0], c[1]);
                            if (away) { take.Return(); take.Drain(); }
                            Check(take.Text == c[3], name + "the next word decides (" + take.Text + ")" + (away ? " after being away" : ""));
                            for (int i = sends; i < take.Sent.Count; i++)
                                Check(take.Sent[i].StartsWith("0|", StringComparison.Ordinal), name + "nothing is taken back (" + take.Sent[i] + ")");
                            if (!away) Check(take.Sent[sends].IndexOfAny("abcdefghijklmnopqrstuvwxyz".ToCharArray()) > 0, name + "the stop comes with its word (" + take.Sent[sends] + ")");
                            Check(take.Flag("_liveTypingEligible") && !take.Flag("_liveTypingDiverged"), name + "live typing goes on");
                            string end = Final(take, c[4]);
                            Check(end == c[5], name + "the end of the take (" + end + ")");
                        }
                    }
                    // Stopped in the pause.
                    using (AwayHarness take = PauseTake(tier))
                    {
                        SpeakWords(take, "", c[0]);
                        string end = Final(take, c[2] + "...");
                        Check(end == c[2] + ".", name + "the last stop is typed at the end (" + end + ")");
                    }
                }
            }
        }

        // The recognizer changes its mind about the word after the pause, and with it about the stop.
        private static void StopGoesWithItsWord()
        {
            // the pause | a guess | the next decode | settled | final transcript | box after the guess | box at the end
            string[][] changes = {
                new[] { "We went to.", "We went to.|London", "We went to|London then", "We went to London then", "We went to. London", "We went to London then." },
                new[] { "We went to.", "We went to|London", "We went to|London then", "We went to London then", "We went to London", "We went to London then." },
                new[] { "We went home.", "We went home.|Then", "We went home.|then we", "We went home. then we", "We went home. Then", "We went home then we." },
                new[] { "We went home.", "We went home|then", "We went home.|Then we", "We went home. Then we", "We went home then", "We went home. Then we." },
            };
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string[] c in changes)
                {
                    using (AwayHarness take = PauseTake(tier))
                    {
                        string name = tier + ", " + c[1] + ": ";
                        Speak(take, c[0]);
                        take.Quiet(2500);
                        Check(take.Text == c[0].TrimEnd('.'), name + "no stop in the pause (" + take.Text + ")");
                        for (int i = 1; i < 4; i++)
                        {
                            string[] said = c[i].Split('|');
                            Speak(take, said[0], said.Length > 1 ? said[1] : "");
                            Check(!take.Text.EndsWith(".", StringComparison.Ordinal), name + "never a stop without its word (" + take.Text + ")");
                            // Only settled words are typed here, and a guess that is taken back never was.
                            if (tier == LiveTargetTier.TierC_CommittedOnly) Check(take.Text == (i < 3 ? c[0].TrimEnd('.') : c[5].TrimEnd('.')), name + "settled words only (" + take.Text + ")");
                            else if (i == 1) Check(take.Text == c[4], name + "the guess is shown (" + take.Text + ")");
                        }
                        // A box that gets no backspaces into settled words keeps the guess with its stop, as any reworded guess.
                        string end = Final(take, c[5]);
                        Check(end == c[5] || (tier == LiveTargetTier.TierB_Guarded && end == c[4] + c[5].Substring(c[4].Length - 1)), name + "the end (" + end + ")");
                    }
                }
            }
        }

        // The user does something in the pause while a stop is held back: it never turns up in a wrong place, or twice.
        private static void HeldStopAndTheUser()
        {
            const string heard = "We went home early that day.", all = heard + " Then we slept";
            foreach (LiveTargetTier tier in Tiers)
            {
                // what the user does | box after it | box when speech has gone on
                string[][] cases = {
                    new[] { "types the stop", "We went home early that day.", "We went home early that day. Then we slept" },
                    new[] { "types a comma", "We went home early that day,", "We went home early that day, then we slept" },
                    new[] { "changes a word", "We walked home early that day", "We walked home early that day. Then we slept" },
                    new[] { "changes the last word", "We went home early that night", "We went home early that night. Then we slept" },
                    new[] { "closes a bracket", "We went home (early that day)", "We went home (early that day). Then we slept" },
                    new[] { "leaves a space", "We went home early that night ", "We went home early that night then we slept" },
                    new[] { "deletes the last word", "We went home early that ", "We went home early that then we slept" },
                    new[] { "sends the message", "", "Then we slept" },
                    new[] { "begins a new line", "We went home early that day\r\n", "We went home early that day\r\nThen we slept" },
                };
                foreach (string[] c in cases)
                {
                    foreach (bool finalOnly in new[] { false, true })
                    {
                        using (AwayHarness take = PauseTake(tier))
                        {
                            string name = tier + ", " + c[0] + (finalOnly ? ", then only the final text: " : ": ");
                            SpeakWords(take, "", heard);
                            take.Quiet(1300);
                            take.Edit(c[1]);
                            PressAndWait(take, c[0] == "sends the message" || c[0] == "begins a new line" ? Enter : Back);
                            Check(take.Text == c[1], name + "nothing is typed behind the edit (" + take.Text + ")");
                            if (!finalOnly)
                            {
                                SpeakWords(take, heard, all);
                                Check(take.Text == c[2], name + "speech goes on (" + take.Text + ")");
                            }
                            string end = Final(take, all + ".");
                            Check(end == c[2] + ".", name + "the end (" + end + ")");
                        }
                    }
                    // Stopped in the pause after it: the box stays as the user left it.
                    using (AwayHarness take = PauseTake(tier))
                    {
                        SpeakWords(take, "", heard);
                        take.Quiet(1300);
                        take.Edit(c[1]);
                        PressAndWait(take, c[0] == "sends the message" || c[0] == "begins a new line" ? Enter : Back);
                        string end = Final(take, heard);
                        Check(end == c[1], tier + ", " + c[0] + ": nothing more is said (" + end + ")");
                    }
                }
                // A click elsewhere is no edit: the caret goes back, and the stop comes with the next word.
                using (AwayHarness take = PauseTake(tier))
                {
                    SpeakWords(take, "", heard);
                    take.Quiet(1300);
                    take.Click(FakeTarget, true);
                    take.PlaceCaret(3);
                    SpeakAgain(take, all);
                    for (int i = 0; i < 4 && take.Paused; i++) take.Poll(800);
                    take.Drain();
                    Check(take.Text == all, tier + ": after a click elsewhere (" + take.Text + "|" + take.After + ")");
                }
                // A box that cannot be read: what is offered after a key does not begin with the stop of a message that may be sent.
                foreach (int key in new[] { Enter, LeftKey })
                {
                    if (tier == LiveTargetTier.TierA_Verified) continue;
                    using (AwayHarness take = PauseTake(tier))
                    {
                        Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Custom", null));
                        Set(take.App, "_liveTextAfterCaret", null);
                        UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(false, false, "", false); };
                        SpeakWords(take, "", heard);
                        take.Key(key);
                        string end = Final(take, all + ".");
                        Check(end == "We went home early that day>>" + "Then we slept.", tier + ": unreadable box (" + end + ")");
                    }
                }
            }
        }

        // The same stop where the words come in another way than one by one.
        private static void HeldStopInOtherWays()
        {
            const string heard = "We went home early that day.", all = heard + " Then we slept";
            foreach (LiveTargetTier tier in Tiers)
            {
                // The 15-minute limit in the pause: the first take ends with its stop, and the next one goes on behind it.
                string box;
                using (AwayHarness take = PauseTake(tier))
                {
                    SpeakWords(take, "", heard);
                    Check(take.Text == heard.TrimEnd('.'), tier + ": held at the limit (" + take.Text + ")");
                    box = Final(take, heard);
                    Check(box == heard, tier + ": the first take ends with it (" + box + ")");
                }
                using (AwayHarness take = EditTake(tier, box))
                {
                    SpeakWords(take, "", "Then we slept.");
                    Check(take.Text == all, tier + ": the next take (" + take.Text + ")");
                    string end = Final(take, "Then we slept.");
                    Check(end == all + ".", tier + ": the next take ends (" + end + ")");
                }
                // The engine was late: many words at once, up to the pause.
                using (AwayHarness take = PauseTake(tier))
                {
                    Speak(take, "I was at the. harbour... " + all + ".");
                    Check(take.Text == "I was at the harbour. " + all, tier + ": all at once (" + take.Text + ")");
                    Speak(take, "I was at the. harbour... " + all + ". But");
                    Check(take.Text == "I was at the harbour. " + all + ", but", tier + ": and the next word (" + take.Text + ")");
                }
                // Many words at once, then a filler: the comma before it waits too, as a stop may take its place.
                foreach (string[] c in new[] { new[] { "We went home. Then we slept", "We went home. Then we slept" },
                    new[] { "We went home, um, and slept", "We went home, and slept" }, new[] { "We went home um and slept", "We went home and slept" } })
                {
                    using (AwayHarness take = PauseTake(tier))
                    {
                        Speak(take, "We went home, um");
                        Check(take.Text == "We went home", tier + ": a filler and its comma (" + take.Text + ")");
                        Speak(take, c[0]);
                        Check(take.Text == c[1] && take.Flag("_liveTypingEligible"), tier + ": after the filler (" + take.Text + ")");
                    }
                }
                // A guess that is longer than what may be typed of it, and a word said twice around the pause.
                using (AwayHarness take = PauseTake(tier))
                {
                    Speak(take, "We went", "home. Unfortunately the");
                    Speak(take, "We went", "home. Unfortunately the bus");
                    Speak(take, "We went home", "unfortunately the bus");
                    Speak(take, "We went home unfortunately with the...", "");
                    SpeakWords(take, "We went home unfortunately with the...", "We went home unfortunately with the... the bus");
                    Check(take.Text == "We went home unfortunately with the bus", tier + ": a long guess and a word again (" + take.Text + ")");
                    Check(tier == LiveTargetTier.TierA_Verified || take.Sent.TrueForAll(delegate(string sent) { return sent.StartsWith("0|", StringComparison.Ordinal); }), tier + ": nothing taken back");
                }
                // Native streaming: the engine takes its own stop back, or keeps it.
                foreach (string next in new[] { " shop yesterday", ". Then we slept" })
                {
                    using (AwayHarness take = PauseTake(tier))
                    {
                        object state = Activator.CreateInstance(typeof(TrayApp).GetNestedType("LiveStreamTakeState", BindingFlags.NonPublic), 5);
                        Set(take.App, "_liveStreamState", state);
                        string typed = "";
                        foreach (string text in new[] { "I went to the old harbour", "I went to the old harbour.", "I went to the old harbour" + next })
                        {
                            StreamUpdateResult result = new StreamUpdateResult();
                            result.Error = AsrError.Ok;
                            result.CommittedText = result.FullText = text;
                            Call(take.App, "OnStreamPreviewResult", 5, state, 16000, result);
                            take.TypeQueued();
                            Check(take.Text.StartsWith(typed, StringComparison.Ordinal) && take.Text == text.TrimEnd('.'), tier + ": native streaming (" + take.Text + ")");
                            typed = take.Text;
                        }
                        string end = Final(take, typed + ".");
                        Check(end == typed + ".", tier + ": native streaming, the end (" + end + ")");
                    }
                }
            }
        }

        // The user does something while the word after the pause is settled but the stop and the capital are still open,
        // and then they change: what stood in the box stays as the user left it, and no word is lost or typed twice.
        private static void OpenStopAndTheUser()
        {
            const string home = "We went home early that day", later = home + ", then we slept well";
            foreach (LiveTargetTier tier in Tiers)
            {
                bool waits = tier == LiveTargetTier.TierC_CommittedOnly;   // there the open word is not typed yet
                string open = waits ? home : home + ". Then we", rest = waits ? " then we slept well" : " slept well";
                // what the user does | box after it | box at the end
                string[][] cases = {
                    new[] { "types a letter", open + "x", open + "x" + rest },
                    new[] { "changes a word", open.Replace("went", "ran"), open.Replace("went", "ran") + rest },
                    new[] { "sends the message", "", rest.TrimStart() },
                    new[] { "clicks elsewhere", null, tier == LiveTargetTier.TierB_Guarded ? home + ". Then we slept well" : later },
                };
                foreach (string[] c in cases)
                    foreach (bool finalOnly in new[] { false, true })
                    {
                        if (finalOnly && c[1] == null) continue;
                        using (AwayHarness take = PauseTake(tier))
                        {
                            string name = tier + ", open stop, " + c[0] + (finalOnly ? ", then only the final text: " : ": ");
                            SpeakWords(take, "", home + ".");
                            take.Quiet(1300);
                            take.OpenFrom = home.Length;
                            Speak(take, home + ". Then", "we");
                            Check(take.Text == open, name + "before it (" + take.Text + ")");
                            if (c[1] != null)
                            {
                                take.Edit(c[1]);
                                PressAndWait(take, c[1].Length == 0 ? Enter : Back);
                                Check(take.Text == c[1], name + "nothing is typed behind it (" + take.Text + ")");
                            }
                            else
                            {
                                take.Click(FakeTarget, true);
                                take.PlaceCaret(3);
                            }
                            take.OpenFrom = -1;
                            if (c[1] == null)
                            {
                                SpeakAgain(take, home + ", then we slept");
                                for (int i = 0; i < 4 && take.Paused; i++) take.Poll(800);
                                take.Drain();
                            }
                            if (!finalOnly)
                            {
                                SpeakWords(take, home + ", then we", later);
                                Check(take.Text == c[2], name + "speech goes on (" + take.Text + ")");
                            }
                            string end = Final(take, later + "."), expected = c[1] == null ? later : c[2];
                            Check(end == expected + ".", name + "the end (" + end + ")");
                        }
                    }
            }
        }

        // After an edit the stop before the next word goes out with it, when the clean-up keeps it and the user's text
        // before the caret has none of its own.
        private static void HeldStopAfterAnEdit()
        {
            // heard | box after the edit | heard later | box then | final transcript | box at the end
            string[][] cases = {
                new[] { "We went home early that day.", "We ran home early that day", "We went home early that day. then we slept", "We ran home early that day then we slept", "We went home early that day. then we slept.", "We ran home early that day then we slept." },
                new[] { "We went home early that day.", "We ran home early that day", "We went home early that day. And we slept", "We ran home early that day, and we slept", "We went home early that day. And we slept.", "We ran home early that day, and we slept." },
                new[] { "We went home early that day...", "We ran home early that day", "We went home early that day... Then we slept", "We ran home early that day. Then we slept", "We went home early that day... Then we slept.", "We ran home early that day. Then we slept." },
                new[] { "Was it late when you came home?", "Was it early when you came home", "Was it late when you came home? Monday we slept", "Was it early when you came home? Monday we slept", "Was it late when you came home? Monday we slept.", "Was it early when you came home? Monday we slept." },
                new[] { "I like it when it rains but.", "I liked it when it rains but", "I like it when it rains but. Sometimes it waits", "I liked it when it rains but sometimes it waits", "I like it when it rains but. Sometimes it waits.", "I liked it when it rains but sometimes it waits." },
                new[] { "We went home early that day. Um.", "We ran home early that day", "We went home early that day. Um. Then we slept", "We ran home early that day. Then we slept", "We went home early that day. Um. Then we slept.", "We ran home early that day. Then we slept." },
                new[] { "On that day they said we went.", "On that day they said \"we went\"", "On that day they said we went. Then we slept", "On that day they said \"we went\". Then we slept", "On that day they said we went. Then we slept.", "On that day they said \"we went\". Then we slept." },
                new[] { "On that day they said we went.", "On that day they said (we went.)", "On that day they said we went. Then we slept", "On that day they said (we went.) then we slept", "On that day they said we went. Then we slept.", "On that day they said (we went.) then we slept." },
                // The final text has other punctuation: it wins, as without an edit.
                new[] { "We went home early that day.", "We ran home early that day", "We went home early that day. Then we slept", "We ran home early that day. Then we slept", "We went home early that day, then we slept well.", "We ran home early that day then we slept well." },
                new[] { "We went home early that day", "We ran home early that day", "We went home early that day then we slept", "We ran home early that day then we slept", "We went home early that day. Then we slept well.", "We ran home early that day. Then we slept well." },
            };
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string[] c in cases)
                {
                    using (AwayHarness take = PauseTake(tier))
                    {
                        string name = tier + ", " + c[2] + ": ";
                        SpeakWords(take, "", c[0]);
                        take.Quiet(1300);
                        take.Edit(c[1]);
                        PressAndWait(take, Back);
                        int reads = take.TailReads;
                        SpeakWords(take, c[0], c[2]);
                        Check(take.Text == c[3] && take.TailReads == reads, name + "speech goes on, and the box is not read for it (" + take.Text + ")");
                        string end = Final(take, c[4]);
                        Check(end == c[5], name + "the end (" + end + ")");
                    }
                }
                // Edited once more, after the stop was typed.
                using (AwayHarness take = PauseTake(tier))
                {
                    const string heard = "We went home early that day.", more = heard + " Then we slept", all = more + " well. Monday was warm";
                    SpeakWords(take, "", heard);
                    take.Edit("We ran home early that day");
                    PressAndWait(take, Back);
                    SpeakWords(take, heard, more + " well.");
                    Check(take.Text == "We ran home early that day. Then we slept well", tier + ": once (" + take.Text + ")");
                    take.Edit("We ran home early that day. Then we dozed well");
                    PressAndWait(take, Back);
                    SpeakWords(take, more + " well.", all);
                    Check(take.Text == "We ran home early that day. Then we dozed well. Monday was warm", tier + ": twice (" + take.Text + ")");
                    string end = Final(take, all + ".");
                    Check(end == "We ran home early that day. Then we dozed well. Monday was warm.", tier + ": twice, the end (" + end + ")");
                }
                // The words before the edit are heard differently later: typing goes on.
                using (AwayHarness take = PauseTake(tier))
                {
                    SpeakWords(take, "", "We went to the old harbour.");
                    take.Edit("We ran to the old harbour");
                    PressAndWait(take, Back);
                    SpeakWords(take, "We went to the old harbour.", "We went to the old harbour. Then we slept");
                    Speak(take, "We went to our old harbor. Then we slept well");
                    Speak(take, "We went to our old harbor. Then we slept well today");
                    Check(take.Text == "We ran to the old harbour. Then we slept well today", tier + ": reworded before the cut (" + take.Text + ")");
                }
                // The other settings, and a take that is typed as heard.
                foreach (string how in new[] { "Balanced", "Minimal", "verbatim", "no caret formatting" })
                {
                    foreach (string next in new[] { " Monday we slept", " then we slept" })
                    {
                        using (AwayHarness take = PauseTake(tier))
                        {
                            if (how == "no caret formatting") Get<AppSettings>(take.App, "_settings").CaretAwareInsertion = false;
                            else SetPunctuation(take, how);
                            SpeakWords(take, "", "We went home early that day.");
                            take.Edit("We ran home early that day");
                            PressAndWait(take, Back);
                            SpeakWords(take, "We went home early that day.", "We went home early that day." + next);
                            string stop = next[1] == 'M' || how == "verbatim" ? "." : how == "Minimal" ? "," : "";
                            Check(take.Text == "We ran home early that day" + stop + next, tier + ", " + how + ": " + next + " (" + take.Text + ")");
                        }
                    }
                }
                // A guessed word takes its stop back with it.
                using (AwayHarness take = PauseTake(tier))
                {
                    SpeakWords(take, "", "We went home early that day.");
                    take.Edit("We ran home early that day");
                    PressAndWait(take, Back);
                    Speak(take, "We went home early that day.", "Then");
                    Check(take.Text == "We ran home early that day" + (tier == LiveTargetTier.TierC_CommittedOnly ? "" : ". Then"), tier + ": a guess after the edit (" + take.Text + ")");
                    Speak(take, "We went home early that day", "then we");
                    SpeakWords(take, "We went home early that day", "We went home early that day then we slept");
                    Check(take.Text == "We ran home early that day then we slept", tier + ": and the stop goes back with it (" + take.Text + ")");
                }
            }
            // What was said after the edit is copied, not typed: it does not begin with the stop, and "Paste last" gives the same.
            using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
            using (Murmur.App.Audio.MicLevelMeter mic = new Murmur.App.Audio.MicLevelMeter(new Murmur.App.Audio.TakeAudioBuffer()))
            using (AwayHarness take = PauseTake(LiveTargetTier.TierA_Verified))
            {
                SpeakWords(take, "", "We went home early that day.");
                take.Edit("We ran home early that day");
                PressAndWait(take, Back);
                Deliver(take, overlay, mic, "We went home early that day. Then we slept.", -1, false);
                string copied = String.Join("|", Copied.ToArray()), paste = (string)Call(take.App, "PasteLastText");
                Check(take.Text == "We ran home early that day" && copied == " Then we slept." && paste == copied, "copied after an edit (" + take.Text + ">>" + copied + ">>" + paste + ")");
                // Nor when it goes into another window.
                foreach (bool other in new[] { true, false })
                {
                    TakeTarget origin = new TakeTarget();
                    origin.Window = other ? FakeTarget : AutoPaste.CaptureTarget().WindowHandle;
                    if (origin.Window == IntPtr.Zero) continue; // a locked desktop
                    Set(take.App, "_editedTakeRest", " Then we slept.");
                    Get<AppSettings>(take.App, "_settings").PasteInto = PasteDestination.CurrentWindow;
                    Copied.Clear();
                    UiaPasswordCheck.ProbeOverride = delegate { return PasswordCheckResult.NotPassword; };
                    try { Call(take.App, "Deliver", ". Then we slept.", origin, "take 5", true, false, null, 0, null, null); }
                    finally { UiaPasswordCheck.ProbeOverride = null; Call(take.App, "CancelPendingPaste"); }
                    Check(Copied[0] == (other ? " Then we slept." : ". Then we slept."), "into " + (other ? "another" : "the same") + " window (" + Copied[0] + ")");
                }
            }
        }

        // The stop belongs to the dictated sentence: behind any other text, and in doubt, there is none.
        private static void HeldStopOnlyBehindItsSentence()
        {
            // before the dictation | heard | box after the edit | said then | the new words in the box | the same as heard (null: the same)
            string[][] cases = {
                new[] { "", "We went home late that day.", "Enter:Hi Bob", "Then we slept", " then we slept", " Then we slept" },
                new[] { "", "We went home late that day.", "Enter:We met late that day", "Then we slept", " then we slept", " Then we slept" },
                new[] { "", "We went home late that day.", "Empty:We met late that day", "Then we slept", " then we slept", " Then we slept" },
                new[] { "Dear John", "We went home late that day.", "Dear John", "Then we slept", " then we slept", " Then we slept" },
                new[] { "", "We went home late that day.", "We went home late that day because", "We were tired", " we were tired", " We were tired" },
                new[] { "", "We went to the shop.", "We went to the", "Then we slept", " then we slept", " Then we slept" },
                new[] { "", "We went home late that day.", "We went home late", "Then we slept", " then we slept", " Then we slept" },
                new[] { "", "We went home late. The...", "We ran home late. The", "the shop was shut", " the shop was shut", "... the shop was shut" },
                new[] { "", "We went home late, and...", "We ran home late, and", "and we slept", " and we slept", "... and we slept" },
                new[] { "", "We went home at nite.", "We went home at night", "Then we slept", ". Then we slept", null },
                new[] { "Dear John", "We went home late that day.", "Dear John we ran home late that day", "Then we slept", ". Then we slept", null },
                new[] { "", "We went home late that day.", "We went home (late that day)", "Then we slept", ". Then we slept", null },
                new[] { "", "We went home late that day.", "We went home late on that day", "Then we slept", ". Then we slept", null },
                new[] { "", "We went home late that day\u2026", "We ran home late that day", "Then we slept", ". Then we slept", "\u2026 Then we slept" },
                new[] { "", "We went home late that day.", "We ran home late that day", "\"Then\" is a word", ". \"Then\" is a word", null },
                new[] { "", "We went home late that day.", "We ran home late that day", "$20 is enough", ". $20 is enough", null },
            };
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string how in new[] { "Balanced", "FewerBreaks", "verbatim" })
                {
                    foreach (string[] c in cases)
                    {
                        using (AwayHarness take = EditTake(tier, c[0]))
                        {
                            SetPunctuation(take, how);
                            SpeakWords(take, "", c[1]);
                            take.Quiet(1300);
                            string box = c[2].Substring(c[2].IndexOf(':') + 1);
                            if (box != c[2])
                            {
                                take.Edit("");
                                PressAndWait(take, c[2][1] == 'n' ? Enter : Back);
                            }
                            take.Edit(box);
                            PressAndWait(take, box != c[2] ? 0x41 : Back);
                            SpeakWords(take, c[1], c[1] + " " + c[3]);
                            string expected = box + (how == "verbatim" && c[5] != null ? c[5] : c[4]);
                            Check(take.Text == expected, tier + ", " + how + ": " + c[1] + " became " + c[2] + " (" + take.Text + ")");
                            string end = Final(take, c[1] + " " + c[3] + ".");
                            Check(end == expected + ".", tier + ", " + how + ": " + c[1] + " became " + c[2] + ", the end (" + end + ")");
                        }
                    }
                    // Sent, and the next text typed by hand, before the box was read once.
                    using (AwayHarness take = EditTake(tier))
                    {
                        SetPunctuation(take, how);
                        SpeakWords(take, "", "We went home late that day.");
                        take.Edit("We met late that day");
                        PressAndWait(take, Enter, 0x41);
                        SpeakWords(take, "We went home late that day.", "We went home late that day. Then we slept");
                        Check(take.Text == "We met late that day" + (how == "verbatim" ? " Then we slept" : " then we slept"), tier + ", " + how + ": sent and typed by hand (" + take.Text + ")");
                    }
                }
            }
        }

        // A line break further up leaves the sentence where it was. Enter that sends it, or goes on behind it, does not.
        private static void HeldStopAndLineBreaks()
        {
            const string heard = "We went home late that day.", above = "Dear John,\nthank you.\n";
            // before the dictation | the box after each look, all with Enter | whether the stop comes
            string[][] cases = {
                new[] { above, "Dear John,\n\nthank you.\nWe went home late that day", "yes" },
                new[] { above, "Dear John,\nthank you.\nWe went\nhome late that day", "yes" },
                new[] { "", "We went\r\nhome late that day", "yes" },
                new[] { "", "We went\nhome late that day|We went\nhome\nlate that day", "yes" },
                new[] { LongTake + ". ", LongTake.Replace(" the ", "\nthe ") + ". We went\nhome late that day", "yes" },
                new[] { "", "We went home late that day\n", "no" },
                new[] { "", "We went home late that day\nHi Bob", "no" },
                new[] { "", "We went home late that day\nWe met late that day", "no" },
                new[] { "", "We went home late that day\n|We went home late that day\nWe met late that day", "no" },
                new[] { above, "", "no" },
                new[] { "", "|We met late that day", "no" },
                new[] { "", "|We met\nlate that day", "no" },
                new[] { "", "|We went\nhome late that day", "no" },
                new[] { "", "We met\nlate that day", "no" },
                new[] { above, "We met\nlate that day", "no" },
                new[] { "", "We met him there and we all\nwent home late that day", "no" },
            };
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string how in new[] { "Balanced", "FewerBreaks", "verbatim" })
                {
                    foreach (int shift in new[] { 0, 0x10 })
                    {
                        foreach (string[] c in cases)
                        {
                            using (AwayHarness take = EditTake(tier, c[0]))
                            {
                                SetPunctuation(take, how);
                                SpeakWords(take, "", heard);
                                take.Quiet(1300);
                                string name = tier + ", " + how + (shift != 0 ? ", Shift" : "") + ": " + c[1].Replace("\n", "/");
                                foreach (string box in c[1].Split('|'))
                                {
                                    take.Edit(box);
                                    take.Key(Enter, shift);
                                    if (c[2] == "yes") PressAndWait(take, 0x23);
                                    else if (box.Length > 0 && !box.EndsWith("\n", StringComparison.Ordinal)) PressAndWait(take, 0x41);
                                    else PressAndWait(take);
                                }
                                string left = take.Text;
                                SpeakWords(take, heard, heard + " Then we slept");
                                bool begins = left.Length == 0 || left.EndsWith("\n", StringComparison.Ordinal);
                                string expected = left + (c[2] == "yes" ? ". Then" : begins ? "Then" : how == "verbatim" ? " Then" : " then") + " we slept";
                                Check(take.Text == expected, name + " (" + take.Text + ")");
                                string end = Final(take, heard + " Then we slept.");
                                Check(end == expected + ".", name + ", the end (" + end + ")");
                            }
                        }
                    }
                }
            }
        }

        private static void SetPunctuation(AwayHarness take, string how)
        {
            TextRules rules = new TextRules();
            rules.Verbatim = how == "verbatim";
            if (!rules.Verbatim) rules.PunctuationMode = (PunctuationMode)Enum.Parse(typeof(PunctuationMode), how);
            Set(take.App, "_textRules", rules);
            Set(take.App, "_textPipeline", new TextPipeline(rules));
        }

        // What was typed stays the beginning of what comes later, word by word, in every punctuation mode.
        private static void TypedTextOnlyGrows()
        {
            string[] takes = {
                "So we went to the. shop yesterday. And it was. Closed, which is. fine. But... It is late. I think... we can do it.",
                "We can... Because I said so. Because of that we left. Then. It rained, however. the sun came. Sometimes... I wonder.",
                "Um, I went. Um. to the the shop... er, and. Uh... I bought milk, etc. and 3... 4 eggs. At 3 p.m. we left. etc... Then home.",
                "Is it late? So we go! and then... The end; Or not. Use Node.js. then 2.0. And README.md... and src/app. Which is fine.",
                "One two three four five. While it rained we. Waited for a. Bus. So. The bus came. Although late... Which. was bad. No. it was good.",
                "He said so\u2026 And she\u2026 agreed \u2026 it was. On Monday... Monday was fine. May I. go. A. B. test and I. Will go. Or... or not.",
                "So we went to the... the shop, um, and... and we\u2026 we can't go. Open 24/7... and free, um. Then ask him/her... Then I... I left."
            };
            LiveTypingCommandGuard guard = new LiveTypingCommandGuard(new TextRules());
            foreach (bool verbatim in new[] { false, true })
            {
                foreach (PunctuationMode mode in Enum.GetValues(typeof(PunctuationMode)))
                {
                    TextPipeline pipeline = new TextPipeline(new TextRules { PunctuationMode = mode, Verbatim = verbatim });
                    foreach (string said in takes)
                    {
                        string[] words = said.Split(' ');
                        string typed = "";
                        for (int i = 0; i < words.Length; i++)
                        {
                            string before = String.Join(" ", words, 0, i) + (i > 0 ? " " : "");
                            // A stop may be settled only after its word.
                            foreach (string word in new[] { words[i].TrimEnd('.', '\u2026', '?', '!', ';'), words[i] })
                            {
                                string now = pipeline.ApplyLiveSafe(before + word), none = "";
                                TrayApp.HoldBackEnd(verbatim ? null : guard, ref now, ref none);
                                Check(now.StartsWith(typed, StringComparison.Ordinal), mode + ": [" + typed + "] became [" + now + "]");
                                typed = now;
                            }
                        }
                        Check(verbatim || pipeline.Apply(said).StartsWith(typed, StringComparison.Ordinal), mode + ": the final text goes on from [" + typed + "]: [" + pipeline.Apply(said) + "]");
                    }
                }
            }
        }

        // A word that may be a misheard name is typed with the next word, and only for users who have the name.
        private static void MisheardNameWaitsForItsNextWord()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (PunctuationMode mode in Enum.GetValues(typeof(PunctuationMode)))
                {
                    // said | typed while its last word is open | typed when speech goes on with "then" | the end without going on
                    string[][] cases = {
                        new[] { "Today I asked Cloud", "Today I asked", "Today I asked Claude then", "Today I asked Claude." },
                        new[] { "Today I saw a cloud", "Today I saw a", "Today I saw a cloud then", "Today I saw a cloud." },
                        new[] { "Today we use Google Cloud", "Today we use Google", "Today we use Google Cloud then", "Today we use Google Cloud." },
                        new[] { "Today I asked um Cloud", "Today I asked", "Today I asked Claude then", "Today I asked Claude." }
                    };
                    foreach (string[] c in cases)
                    {
                        foreach (bool goesOn in new[] { true, false })
                        {
                            AwayHarness take = NameTake(tier, mode, true);
                            SpeakWords(take, "", c[0]);
                            Check(take.Text == c[1], tier + " " + mode + ": waits (" + take.Text + ")");
                            if (goesOn) { SpeakWords(take, c[0], c[0] + " then we"); Speak(take, c[0] + " then we left"); }
                            if (goesOn) Check(take.Text.StartsWith(c[2], StringComparison.Ordinal), tier + " " + mode + ": typed with the next word (" + take.Text + ")");
                            string end = Final(take, c[0] + (goesOn ? " then we left." : ".")), expected = goesOn ? c[2] + " we left." : c[3];
                            Check(end == expected, tier + " " + mode + ": the end (" + end + ")");
                        }
                    }
                    AwayHarness off = NameTake(tier, mode, false);
                    SpeakWords(off, "", "Today I asked Cloud");
                    Check(off.Text == "Today I asked Cloud", "without the name nothing waits (" + off.Text + ")");
                }
            }
            // What is typed never changes, whichever word is the last one heard.
            string said = "Um, I asked Cloud. About the garden, and Cloud, um, said. Yes. Google Cloud is fine... Cloud Opus wrote it. The cloud. Code and claud. Then Cloud's friend saw Cloud";
            TextRules rules = NameTakeRules(true);
            LiveTypingCommandGuard guard = new LiveTypingCommandGuard(rules);
            foreach (PunctuationMode mode in Enum.GetValues(typeof(PunctuationMode)))
            {
                rules.PunctuationMode = mode;
                TextPipeline pipeline = new TextPipeline(rules);
                string[] words = said.Split(' ');
                string typed = "";
                for (int i = 1; i <= words.Length; i++)
                {
                    string now = pipeline.ApplyLiveSafe(String.Join(" ", words, 0, i)), none = "";
                    TrayApp.HoldBackEnd(guard, ref now, ref none);
                    Check(now.StartsWith(typed, StringComparison.Ordinal), mode + ": [" + typed + "] became [" + now + "]");
                    typed = now;
                }
                Check(pipeline.Apply(said).StartsWith(typed, StringComparison.Ordinal), mode + ": the final text goes on from [" + typed + "]: [" + pipeline.Apply(said) + "]");
            }
        }

        // Meetings, files and recovered audio run the same text rules.
        private static void MeetingsAndFilesCorrectTheName()
        {
            string said = "um, I asked Cloud about Google Cloud.";
            Check(MeetingTextRules.CreateSafePipeline(NameTakeRules(true), PunctuationMode.Balanced).Apply(said) == "um, I asked Claude about Google Cloud.", "meetings correct the name");
            Check(Murmur.App.Files.FileTranscriptionEngine.CreateFaithfulPipeline(NameTakeRules(true), PunctuationMode.Balanced).Apply(said) == "um, I asked Claude about Google Cloud.", "files correct the name");
            Check(MeetingTextRules.CreateSafePipeline(NameTakeRules(false), PunctuationMode.Balanced).Apply(said) == said, "without the name meetings keep the text");
        }

        private static TextRules NameTakeRules(bool withName)
        {
            TextRules rules = new TextRules();
            if (withName) rules.Vocabulary.Add(new VocabularyRule { Term = "Claude" });
            return rules;
        }

        private static AwayHarness NameTake(LiveTargetTier tier, PunctuationMode mode, bool withName)
        {
            AwayHarness take = EditTake(tier);
            TextRules rules = NameTakeRules(withName);
            rules.PunctuationMode = mode;
            Set(take.App, "_textRules", rules);
            Set(take.App, "_liveCommandGuard", new LiveTypingCommandGuard(rules));
            Set(take.App, "_textPipeline", new TextPipeline(rules));
            return take;
        }

        private static AwayHarness PauseTake(LiveTargetTier tier)
        {
            AwayHarness take = EditTake(tier);
            Get<TextPipeline>(take.App, "_textPipeline").SetPunctuationMode(PunctuationMode.FewerBreaks);
            return take;
        }

        // Each new word is first a guess and then settled, as the recognizer brings them.
        private static void SpeakWords(AwayHarness take, string heard, string all)
        {
            string[] words = all.Split(' ');
            for (int i = LiveSeal.Words(heard).Length; i < words.Length; i++)
            {
                Speak(take, String.Join(" ", words, 0, i), words[i]);
                Speak(take, String.Join(" ", words, 0, i + 1));
            }
        }

        private const string LongRest = "and then we walked along the river until the sun went down behind the hills, "
            + "which took much longer than any of us had planned for that day, so we had to find our way back in the dark "
            + "with only one small lamp between the four of us";

        private static AwayHarness VerifiedTake() { return new AwayHarness(LiveTargetTier.TierA_Verified, true); }

        // 1: Alt+Tab, clicks and typing elsewhere, return, catch-up in large runs.
        private static void AwayPausesAndReturnCatchesUp()
        {
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Key(0x09, AwayHarness.Alt);
                Check(take.Paused && !take.Flag("_liveTypingDiverged"), "Alt+Tab pauses instead of ending live typing");
                take.Leave();
                take.Key(0x41);
                take.Key(0x53, AwayHarness.Ctrl);
                take.Click(AwayHarness.Other, false);
                take.Say("hello world " + LongRest, "");
                take.Say("hello world " + LongRest, "and home");
                Check(take.Text == "hello world" && take.Paused && !take.Flag("_liveTypingDiverged"),
                    "nothing is typed while away and input elsewhere is no divergence");

                take.Modifier = true;
                take.Return();
                Check(take.Paused, "a held modifier keeps the pause");
                take.Modifier = false;
                take.Poll(30);
                Check(take.Paused && take.Text == "hello world", "the return settles before anything is sent");
                take.Poll(120);
                Check(!take.Paused && take.Sent.Count == 2 && take.Sent[1].Length <= LiveTypingPace.CatchUpRunChars + 2,
                    "the first run goes out at once and is capped");
                // Newer words during the catch-up are picked up by its next run.
                take.Say("hello world " + LongRest + " and home", "at last");
                Check(take.Sent.Count == 2, "an update during a catch-up does not send by itself");
                take.Drain();
                Check(take.Text == "hello world " + LongRest + " and home at last", "the return types everything exactly once");
                Check(take.Gate.SafeForeignGeneration == take.Hook.ForeignInputGeneration, "away input is settled by the resume");
                take.Say("hello world " + LongRest + " and home at last", "yes");
                Check(take.Text.EndsWith("at last yes", StringComparison.Ordinal), "normal live typing goes on afterwards");
                string log = take.Log;
                Check(log.IndexOf("Live typing resumed", StringComparison.Ordinal) > 0 && log.IndexOf("river", StringComparison.Ordinal) < 0
                    && log.IndexOf("hello", StringComparison.Ordinal) < 0 && log.IndexOf("421.7", StringComparison.Ordinal) < 0,
                    "no transcript text or editor id is logged");
            }
        }

        // 3: several cycles, each interrupting a catch-up.
        private static void RepeatedLeavingKeepsExactProgress()
        {
            using (AwayHarness take = VerifiedTake())
            {
                string said = "one";
                take.Say(said, "");
                for (int cycle = 0; cycle < 3; cycle++)
                {
                    take.Leave();
                    take.Key(0x41 + cycle);
                    said += " " + LongRest;
                    take.Say(said, "");
                    // The first run of every return is followed by leaving again.
                    take.AfterSend = delegate { take.Foreground = AwayHarness.Other; };
                    take.Return();
                    Call(take.App, "RunLiveCatchUpStep");
                    Check(take.Paused && !take.Flag("_liveCatchUpFlushing") && take.Text.Length < said.Length
                        && said.StartsWith(take.Text, StringComparison.Ordinal) && take.Recorded == take.Text,
                        "leaving in the middle of a catch-up pauses at an exact character");
                    take.Return();
                    take.Drain();
                    Check(take.Text == said, "cycle " + cycle + ": nothing is lost or typed twice");
                }
                // Alt+Tab while a run is being sent, then Esc: the target never left the front.
                take.Leave();
                said += " " + LongRest;
                take.Say(said, "");
                take.AfterSend = delegate { take.Key(0x09, AwayHarness.Alt); };
                take.Return();
                Check(take.Paused && !take.Flag("_liveTypingDiverged"), "Alt+Tab during a catch-up pauses it");
                take.Return();
                take.Drain();
                Check(take.Text == said, "a cancelled Alt+Tab resumes the catch-up");
            }
        }

        // 2: an elevated window hides every key and click, so only the poll can notice it.
        private static void ElevatedWindowPausesWithoutInputEvents()
        {
            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierA_Verified, LiveTargetTier.TierB_Guarded })
            {
                using (AwayHarness take = new AwayHarness(tier, true, true))
                {
                    take.Say("hello world", "");
                    take.Leave();
                    take.Say("hello world again", "");
                    take.Return();
                    take.Drain();
                    Check(take.Text == "hello world again" && take.Hook.ForeignInputGeneration == 0, tier + ": typing goes on after the return");
                }
                using (AwayHarness take = new AwayHarness(tier, true, true))
                {
                    take.Say("hello world", "");
                    take.FailNextSend = LiveSendResult.TargetChanged; // a send runs before the next poll
                    take.Say("hello world again", "");
                    Check(take.Paused && !take.Flag("_liveTypingFocusLost"), tier + ": a send that lost the window pauses as well");
                    take.Return();
                    take.Drain();
                    Check(take.Text == "hello world again", tier + ": the refused text is sent after the return");
                }
            }
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierB_Guarded, false))
            {
                // Neither input detection nor a readable caret: nothing could prove a return safe.
                Set(take.App, "_input", null);
                take.Say("hello", "");
                take.TypeQueued();
                take.Leave();
                take.Say("hello again", "");
                take.Return();
                Check(take.Paused && take.Text == "hello", "no input detection: leaving pauses for the rest of the take");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello", "");
                int checks = 0;
                Set(take.App, "_liveCheckTargetOverride", new Func<LiveTypingTarget, bool, bool, LiveSendResult>(
                    delegate { checks++; return LiveSendResult.UiaTimeout; }));
                take.TailTimesOut = true;
                take.Leave();
                take.Foreground = FakeTarget;
                for (int i = 0; i < 60; i++) take.Poll(120);
                Check(checks >= LivePauseResumeGate.DefaultMaxVerifyAttempts && checks <= 13 && take.Paused && !take.Flag("_liveTypingUiaTimedOut"),
                    "slow password checks are retried, then only now and then (got " + checks + ")");
                take.TailTimesOut = false;
                take.Poll((int)LivePauseResumeGate.SlowVerifyRetryMs);
                Check(!take.Paused && take.Text == "hello", "the box itself says that it takes no password: typing resumes without leaving once more");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello", "");
                Set(take.App, "_liveCheckTargetOverride", new Func<LiveTypingTarget, bool, bool, LiveSendResult>(delegate { return LiveSendResult.UiaTimeout; }));
                take.PasswordTail = true;
                take.Leave();
                take.Return();
                Check(take.Flag("_liveTypingPasswordDetected"), "a password box is refused also when only the box itself says so");
            }
            // A password check that answers too late during a send says nothing about the target.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello", "");
                take.TypeQueued();
                take.FailNextSend = LiveSendResult.UiaTimeout;
                Speak(take, "hello again");
                Check(take.Paused && !take.Flag("_liveTypingDiverged") && take.Text == "hello", "a slow password check during a send only pauses");
                take.Poll(30);
                take.Poll(800);
                take.Drain();
                Check(!take.Paused && take.Text == "hello again", "and live typing goes on once the caret is confirmed (" + take.Text + ")");
            }
            // The tick polls even while a decode is running.
            using (AwayHarness take = VerifiedTake())
            using (Murmur.App.Local.LocalTranscriber local = new Murmur.App.Local.LocalTranscriber(null))
            {
                Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
                audio.Begin(5);
                audio.Append(new short[1600], 0, 1600);
                Set(take.App, "_takeAudio", audio);
                Set(take.App, "_localLock", new object());
                Set(take.App, "_local", local);
                Set(take.App, "_localConfigured", true);
                Set(take.App, "_takeVocabulary", new string[0]);
                Set(take.App, "_liveInFlight", true);
                take.Foreground = AwayHarness.Other;
                Call(take.App, "OnLivePreviewTick", null, EventArgs.Empty);
                Check(take.Paused, "a running decode does not delay the pause");
            }
            // The window started without a focused control: the first return binds the real one.
            using (AwayHarness take = VerifiedTake())
            {
                Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, IntPtr.Zero, null, "chrome.exe", "Chrome_WidgetWin_1"));
                take.Leave();
                take.Say("hello", "");
                take.Return();
                LiveTypingTarget bound = Get<LiveTypingTarget>(take.App, "_liveTarget");
                Check(take.Text == "hello" && bound.FocusHandle == FakeFocus && bound.EditorRuntimeId == "421.7", "the return binds the focused editor");
            }
        }

        // 4: another editor in the same window, a selection or a moved caret only waits.
        private static void OtherEditorOrCaretWaitsThenResumes()
        {
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.MouseHeld = true;
                take.Click(FakeTarget, true);
                Check(take.Gate.State == LivePauseState.PendingTargetClickVerify, "a click in the target waits for a caret check");
                take.EditorId = "42.9";
                take.Say("hello world again", "");
                take.Poll(500);
                take.MouseHeld = false;
                take.Return();
                Check(take.Paused && take.Text == "hello world", "another editor in the same window gets nothing");
                take.EditorId = "421.7";
                take.Selection = true;
                take.Poll(400);
                Check(take.Paused && take.Text == "hello world", "a selection is never typed over");
                take.Selection = false;
                take.Document.Append(" moved");
                take.Poll(400);
                Check(take.Paused && !take.Flag("_liveTypingDiverged"), "a caret elsewhere waits");
                take.Document.Length = "hello world".Length;
                take.TailTimesOut = true;
                for (int i = 0; i < 3; i++) take.Poll(400);
                Check(take.Paused && !take.Flag("_liveTypingUiaTimedOut"), "slow tail reads only wait");
                take.TailTimesOut = false;
                take.Poll(400);
                take.Drain();
                Check(!take.Paused && take.Text == "hello world again", "the caret back after the text resumes");
            }

            // A click moved the caret and the user left before it could be confirmed: the rest must
            // not be pasted there.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Click(FakeTarget, true);
                take.Leave();
                Check(take.Finish("hello world again").Action == ReconcileAction.DivergedClipboardOnly, "an unconfirmed caret gets no remainder");
            }
            // The same click outside the text area (a title bar button) says nothing about the caret.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Click(FakeTarget, false);
                take.Leave();
                Check(take.Finish("hello world again").Action == ReconcileAction.FocusLostDeliverRemainder, "leaving by the title bar keeps the remainder");
            }
        }

        // 5: editing the target ends live typing for the take, whenever the event is handled.
        private static void TargetEditDivergesForGood()
        {
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Foreground = FakeTarget;
                take.Key(0x41);
                take.Document.Append("a");
                Check(take.Flag("_liveTypingDiverged"), "a key in the target after the return diverges");
                take.Say("hello world again", "");
                take.Return();
                Check(take.Text == "hello worlda", "nothing is typed after an edit");
                Check(take.Finish("hello world again").ClipboardText == " again", "only the rest goes to the clipboard");
            }
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierB_Guarded, true))
            {
                take.Say("hello world", "");
                take.Click(FakeTarget, true);
                Check(take.Flag("_liveTypingDiverged"), "a click into a target without a readable caret diverges");
            }
            // The window is read with the input, not when the UI thread gets to it.
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierB_Guarded, true))
            {
                take.Say("hello world", "");
                ForeignInputInfo save = new ForeignInputInfo(ForeignInputKind.Keyboard, 0x53, true, false, false, false, 0, 0, 1);
                take.Foreground = AwayHarness.Other; // Ctrl+S opened a dialog meanwhile
                Call(take.App, "HandleForeignInputDetailOnUi", save, FakeTarget);
                Check(take.Flag("_liveTypingDiverged"), "a key that went to the target is an edit even when a dialog is in front now");
            }
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierB_Guarded, true))
            {
                take.Say("hello world", "");
                ForeignInputInfo enter = new ForeignInputInfo(ForeignInputKind.Keyboard, 0x0D, false, false, false, false, 0, 0, 1);
                Call(take.App, "HandleForeignInputDetailOnUi", enter, AwayHarness.Other); // Enter closed that dialog
                Check(!take.Flag("_liveTypingDiverged") && take.Paused, "a key typed elsewhere is no edit even when the target is in front now");
            }
            // Live typing is over, but an edit before leaving must still keep the remainder out.
            foreach (string ended in new[] { "_stopping", "_liveTypingPausedForCommand", "_liveTypingUiaTimedOut" })
            {
                using (AwayHarness take = VerifiedTake())
                {
                    take.Say("hello world", "");
                    Set(take.App, ended, true);
                    take.Key(0x41);
                    take.Foreground = AwayHarness.Other;
                    Check(take.Finish("hello world again").Action == ReconcileAction.DivergedClipboardOnly, ended + ": an edit is still noticed");
                }
            }
            // Unclassified input holds a send back without ending the take.
            foreach (bool speculative in new[] { true, false })
            {
                using (AwayHarness take = new AwayHarness(LiveTargetTier.TierA_Verified, speculative))
                {
                    take.Say("hello world", "");
                    string typed = take.Text;
                    InvokeHookKeyboardForWiring(take.Hook, 0x41); // seen by the hook, not yet by the UI thread
                    take.Say("hello world again", "");
                    Check(take.Text == typed && !take.Flag("_liveTypingDiverged") && !take.Paused, "a send waits for the classifier");
                    Set(take.App, "_stopping", true);
                    Check(take.Finish("hello world again").Action == ReconcileAction.TailPatch, "at key-up the caret decides: still behind the text");
                    take.Edit("so hello world");
                    Check(take.Finish("hello world again").ClipboardText == "hello world again".Substring(typed.Length), "or not certainly, as two words may stand elsewhere");
                }
            }
            // The guarded sender stopped for the same reason: no text went out, so nothing has failed.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.FailNextSend = LiveSendResult.Aborted;
                take.Say("hello world again", "");
                Check(!take.Flag("_liveTypingDiverged"), "an aborted send is no input failure");
            }
        }

        // 6: a command spoken while away is left to the final pass.
        private static void CommandWhileAwayStopsCatchUp()
        {
            TextRules rules = new TextRules();
            VoiceCommandRule scratch = new VoiceCommandRule();
            scratch.Enabled = true;
            scratch.Phrases = new[] { "scratch that" };
            rules.VoiceCommands = new List<VoiceCommandRule>(new[] { scratch });
            rules.UseVoiceCommands = true;
            foreach (bool speculative in new[] { true, false })
            {
                using (AwayHarness take = new AwayHarness(LiveTargetTier.TierA_Verified, speculative))
                {
                    Set(take.App, "_liveCommandGuard", new LiveTypingCommandGuard(rules));
                    take.Say("hello", "");
                    take.Leave();
                    take.Say("hello. One two. Scratch that.", "");
                    Check(take.Flag("_liveTypingPausedForCommand"), "an update while away finds the command too");
                    take.Return();
                    Check(take.Text == "hello", "and nothing is typed on return");
                }
            }
        }

        // A take in a box that was read at its start: before|after the caret.
        private static AwayHarness EditTake(LiveTargetTier tier, string before = "", string after = "")
        {
            AwayHarness take = RulesTake(tier, tier != LiveTargetTier.TierC_CommittedOnly);
            take.Edit(before, after);
            Set(take.App, "_takeTextBeforeCaret", before);
            Set(take.App, "_liveTextAfterCaret", after);
            Set(take.App, "_liveWordsSeen", true);
            return take;
        }

        // Live words, then everything the queue still holds.
        private static void Speak(AwayHarness take, string committed, string tentative = "")
        {
            take.Say(committed, tentative);
            if (!take.Paused) take.TypeQueued();
        }

        // Keys, then quiet, then the polls that read the box: after 0.7 s, 2.5 s when speech never stopped, or 4 s.
        private static void PressAndWait(AwayHarness take, params int[] keys)
        {
            foreach (int key in keys) take.Key(key);
            Check(take.Paused && !take.Flag("_liveTypingDiverged"), "a key in a box that can be read only pauses");
            take.Poll(30);
            take.Poll(800);
            for (int i = 0; i < 4 && take.Paused; i++) take.Poll(800);
            if (!take.Paused) take.Drain();
        }

        // Key-up with this final transcript: what the document holds afterwards. Goes through the same
        // steps as DeliverTake up to the point where the clipboard would be needed. ">>" marks text that
        // is only offered to the user, "??" text that could not be placed.
        private static string Final(AwayHarness take, string raw)
        {
            Set(take.App, "_stopping", true);
            typeof(TrayApp).GetMethod("StopLocalLivePreviewForFinal", Private, null, Type.EmptyTypes, null).Invoke(take.App, null);
            take.App.SendNextLiveTypeRun(take.Send);
            object[] cut = { 5, raw, null };
            bool edited = (bool)typeof(TrayApp).GetMethod("TryCutEditedTake", Private).Invoke(take.App, cut);
            string rest = (string)cut[2];
            if (edited && rest == null) return take.Text + "??";
            TextPipeline pipeline = Get<TextPipeline>(take.App, "_textPipeline");
            string text = (string)Call(take.App, "FormatDeliveryTextForCaret", pipeline.Apply(edited ? rest : raw), false);
            string typed = take.Recorded;
            if (typed.Length == 0 && !take.Flag("_liveTypingDiverged"))
            {
                if (String.IsNullOrWhiteSpace(text)) return take.Text;
                if (!edited) return take.Text + text;
                string before = Get<string>(take.App, "_takeTextBeforeCaret") ?? "";
                Check(TrayApp.VerifyLiveRemainderTarget(FakeTarget, FakeFocus, before, "421.7") == TrayApp.LiveRemainderCheck.Verified, "the paste after an edit is checked");
                return take.Text + text;
            }
            ReconcilePlan plan = (ReconcilePlan)Call(take.App, "PlanLiveReconciliation", typed, text);
            switch (plan.Action)
            {
                case ReconcileAction.ExactMatch: return take.Text;
                case ReconcileAction.TailPatch:
                    Check(plan.Backspaces <= typed.Length, "the final patch stays inside what was typed since the edit");
                    return take.Text.Substring(0, take.Text.Length - plan.Backspaces) + plan.TypeText;
                case ReconcileAction.PasteRemainder: return take.Text + plan.PasteText;
                case ReconcileAction.DivergedClipboardOnly: return take.Text + (String.IsNullOrWhiteSpace(text) ? "" : ">>" + plan.ClipboardText);
                default: return plan.Action.ToString();
            }
        }

        private const int Back = 0x08, Enter = 0x0D, Delete = 0x2E, LeftKey = 0x25, HomeKey = 0x24;

        // Every way a user edits the dictation while still talking, in all three typing modes: the edit
        // stays, live typing goes on behind it, and the final pass touches only what came after.
        private static void EditingKeepsLiveTyping()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                // said before the edit | box before the caret after it | live after it | final transcript | box at the end
                string[][] cases = {
                    new[] { "last word deleted", "We went to the big ship", "We went to the big ", "We went to the big shop and then we left", "We went to the big shop and then we left.", "We went to the big and then we left." },
                    new[] { "no space left", "We went to the big ship", "We went to the big", "We went to the big ship and then we left", "We went to the big ship and then we left.", "We went to the big and then we left." },
                    new[] { "middle word deleted", "We really went to the big shop", "We went to the big shop", "We really went to the big shop and then", "We really went to the big shop and then we left.", "We went to the big shop and then we left." },
                    new[] { "words typed by hand", "We went to the big ship", "We went to the old harbour", "We went to the big ship and then", "We went to the big ship and then home.", "We went to the old harbour and then home." },
                    new[] { "repeated words", "the big red and the big blue and the big ship", "the big red and the big ship", "the big red and the big blue and the big ship sailed", "The big red and the big blue and the big ship sailed off.", "the big red and the big ship sailed off." },
                    new[] { "repeated sentence", "I like it. I like it.", "I like it.", "I like it. I like it. I like it", "I like it. I like it. I like it.", "I like it. I like it." },
                    new[] { "a new line by Enter", "please send the report", "please send the report\r\n", "please send the report by Friday", "Please send the report by Friday.", "please send the report\r\nby Friday." },
                    new[] { "a respelled word at the cut", "call John about the gonna go", "call John about the ", "call John about the going to go tomorrow", "Call John about the going to go tomorrow.", "call John about the tomorrow." },
                    new[] { "an early word respelled", "a colour we saw on the wall near the old gate", "a colour we saw on the wall near the old ", "a colour we saw on the wall near the old gate and", "A color we saw on the wall near the old gates and left.", "a colour we saw on the wall near the old and left." },
                    new[] { "a name after the cut", "Please share the report to Bob", "Please share the report to ", "Please share the report to Bob Sarah before", "Please share the report to Bob Sarah before lunch today.", "Please share the report to Sarah before lunch today." },
                    new[] { "a name after a non-breaking space", "Please share the report to Bob", "Please share the report to\u00A0", "Please share the report to Bob Sarah before", "Please share the report to Bob Sarah before lunch today.", "Please share the report to\u00A0Sarah before lunch today." },
                    new[] { "a name after no space", "Please share the report to Bob", "Please share the report to", "Please share the report to Bob Sarah before", "Please share the report to Bob Sarah before lunch today.", "Please share the report to Sarah before lunch today." },
                    new[] { "a new sentence after the cut", "We went to the big ship.", "We went to the big ", "We went to the big ship. Then we", "We went to the big ship. Then we left.", "We went to the big then we left." },
                    new[] { "a new sentence and a non-breaking space", "We went to the big ship.", "We went to the big\u00A0", "We went to the big ship. Then we", "We went to the big ship. Then we left.", "We went to the big\u00A0then we left." },
                    new[] { "a filler in the speech", "So um I went to the shop", "So I went to the ", "So um I went to the shop and then", "So um I went to the shop and then home.", "So I went to the and then home." },
                    new[] { "stutters at the cut", "I I went to the the shop um and", "I went to ", "I I went to the the shop um and bought", "I I went to the the shop um and bought milk.", "I went to bought milk." },
                };
                foreach (string[] c in cases)
                {
                    foreach (bool wordsDuringEdit in new[] { false, true })
                    {
                        using (AwayHarness take = EditTake(tier))
                        {
                            string name = tier + ", " + c[0] + (wordsDuringEdit ? ", talking meanwhile" : "") + ": ";
                            Speak(take, c[1]);
                            take.Key(Back);
                            take.Edit(c[2]);
                            if (wordsDuringEdit) Speak(take, c[3]);
                            Check(take.Text == c[2], name + "nothing is typed during the edit");
                            PressAndWait(take, Back);
                            Check(!take.Paused, name + "quiet resumes");
                            if (!wordsDuringEdit) Speak(take, c[3]);
                            Check(take.Text.StartsWith(c[2], StringComparison.Ordinal) && take.Text.Length > c[2].Length, name + "live typing goes on (" + take.Text + ")");
                            string end = Final(take, c[4]);
                            Check(end == c[5], name + "end [" + end + "] expected [" + c[5] + "]");
                        }
                    }
                    // The new words come only with the final transcript.
                    using (AwayHarness take = EditTake(tier))
                    {
                        Speak(take, c[1]);
                        take.Edit(c[2]);
                        PressAndWait(take, Back);
                        string end = Final(take, c[4]);
                        Check(end == c[5], tier + ", " + c[0] + ", nothing typed since: end [" + end + "]");
                    }
                }

                // Stopped right after the edit: nothing is added and nothing is offered.
                foreach (bool quiet in new[] { true, false })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        Speak(take, "We went to the big ship");
                        take.Edit("We went to the big ");
                        if (quiet) PressAndWait(take, Back); else take.Key(Back);
                        Check(Final(take, "We went to the big shop.") == "We went to the big ", tier + ": stopping after an edit leaves the box alone");
                    }
                }
                // Stopped during the edit with new words known: the box is read at key-up.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "We went to the big ship");
                    take.Key(Back);
                    take.Edit("We went to the big ");
                    Check(Final(take, "We went to the big ship and then home.") == "We went to the big and then home.", tier + ": new words still get their place at key-up");
                }
                // A long stretch said during the edit does not hide where the typed words end.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "I I went to the the shop um and");
                    take.Key(Back);
                    take.Edit("I went to ");
                    Speak(take, "I I went to the the shop um and " + LongRest);
                    PressAndWait(take, Back);
                    Check(take.Text.StartsWith("I went to and then we walked along", StringComparison.Ordinal), tier + ": a long stretch during the edit follows (" + take.Text + ")");
                }
                // The same words again after sending are new words.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "please send the report");
                    take.Edit("");
                    PressAndWait(take, Enter);
                    Speak(take, "please send the report please send");
                    Check(take.Text == "please send", tier + ": repeated words are typed again (" + take.Text + ")");
                }
                // Sent as a chat message: only the new words, in the emptied box.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "please send the report");
                    take.Edit("");
                    PressAndWait(take, Enter);
                    Check(!take.Paused, tier + ": an emptied box goes on");
                    Speak(take, "please send the report and call");
                    Check(take.Text == "and call", tier + ": only new words are typed after sending (" + take.Text + ")");
                    Check(Final(take, "Please send the report and call Bob.") == "and call Bob.", tier + ": and the sent text is not delivered again");
                }
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "please send the report");
                    take.Edit("");
                    PressAndWait(take, Enter);
                    Check(Final(take, "Please send the report.") == "", tier + ": nothing is left to deliver after sending");
                }
                // A name keeps its capital while speaking, not only in the final text.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "Please share the report to Bob");
                    take.Edit("Please share the report to ");
                    PressAndWait(take, Back);
                    Speak(take, "Please share the report to Bob Sarah before");
                    Check(take.Text == "Please share the report to Sarah before", tier + ": a name after an edit keeps its capital (" + take.Text + ")");
                }
                // Two edits in one take.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "First we went");
                    take.Edit("First we ");
                    PressAndWait(take, Back);
                    Speak(take, "First we went home early");
                    Check(take.Text == "First we home early", tier + ": first edit (" + take.Text + ")");
                    take.Edit("First we home ");
                    PressAndWait(take, Back);
                    Speak(take, "First we went home early and slept");
                    Check(Final(take, "First we went home early and slept.") == "First we home and slept.", tier + ": two edits");
                }
                // Text around the dictation, and an edit that leaves it alone.
                using (AwayHarness take = EditTake(tier, "Dear Ann, ", "\r\n\r\nBest regards"))
                {
                    Speak(take, "we went to the big ship");
                    take.Key(LeftKey);
                    take.Edit("Dear Ann, we went to the ", "big ship\r\n\r\nBest regards");
                    Speak(take, "we went to the big ship and then");
                    PressAndWait(take, LeftKey);
                    Check(take.Paused && take.Text == "Dear Ann, we went to the ", tier + ": a caret in the middle of the text only waits");
                    take.Edit("Dear Ann, we went to the ship", "\r\n\r\nBest regards");
                    PressAndWait(take, Delete, 0x23);
                    Check(take.Text == "Dear Ann, we went to the ship and then", tier + ": back at the end of the dictation it goes on (" + take.Text + ")");
                    Check(Final(take, "We went to the big ship and then home.") == "Dear Ann, we went to the ship and then home.", tier + ": text around stays");
                }
                // The caret is elsewhere at the end: the box stays alone and only the new words are offered.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "We went to the big ship");
                    take.Key(Delete);
                    take.Edit("We went ", "the big ship");
                    string end = Final(take, "We went to the big ship and then home.");
                    Check(end == "We went >>and then home.", tier + ": a caret elsewhere gets nothing [" + end + "]");
                }
                // Words that cannot be found again are never guessed at.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "one two three four five six");
                    take.Edit("one two three");
                    PressAndWait(take, Back);
                    Speak(take, "something else entirely was said");
                    Check(take.Text == "one two three", tier + ": a hypothesis without the sealed words types nothing");
                    Check(Final(take, "Something else entirely was said here.") == "one two three??", tier + ": and the final text is left in Recent");
                }
            }
        }

        // What does not edit, and what might be another text.
        private static void KeysThatAreNoEdit()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "hello big world");
                    take.Key(0xAF); // volume up
                    Check(!take.Paused, tier + ": a volume key is ignored");
                    take.Key(LeftKey);
                    take.Key(0x43, AwayHarness.Ctrl);
                    take.Key(0x27);
                    take.Poll(30);
                    take.Poll(500);
                    Check(take.Paused, tier + ": the quiet time is counted from the last key");
                    take.Poll(300);
                    Speak(take, "hello big world again");
                    Check(take.Text == "hello big world again" && take.Recorded == take.Text, tier + ": arrows and copying change nothing (" + take.Text + ")");
                    Check(Final(take, "Hello big world again.") == "Hello big world again.", tier + ": and the whole take is still finished");
                }
                // A thread or file switched by a chord may reuse the same box: empty proves nothing then.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "hello big world");
                    take.Key(0x4E, AwayHarness.Ctrl); // Ctrl+N
                    take.Edit("");
                    PressAndWait(take, Back);
                    Speak(take, "hello big world again");
                    Check(take.Paused && take.Text == "", tier + ": another empty text in the same box gets nothing");
                    take.Edit("ok");
                    PressAndWait(take, 0x4B);
                    Check(take.Paused && take.Text == "ok", tier + ": nor does another text");
                    take.Edit("hello big world");
                    PressAndWait(take, 0x23);
                    Check(take.Text == "hello big world again", tier + ": back in the dictation it catches up (" + take.Text + ")");
                }
                // Clicking elsewhere without editing waits for the caret, as before.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "hello big world");
                    take.Click(FakeTarget, true);
                    take.Edit("hello ", "big world");
                    take.Return();
                    Speak(take, "hello big world again");
                    Check(take.Paused && take.Text == "hello ", tier + ": a click alone waits");
                    take.Edit("", "");
                    take.Poll(400);
                    Check(take.Paused, tier + ": a box emptied by a click is not followed");
                    take.Edit("hello big world", "");
                    take.Poll(400);
                    take.Drain();
                    Check(take.Text == "hello big world again", tier + ": and resumes at the end");
                }
                // A short typed word also stands elsewhere.
                foreach (string after in new[] { " so go and so on", " and so on" })
                {
                    using (AwayHarness take = EditTake(tier, "so ", " and so on"))
                    {
                        Speak(take, "go");
                        take.Edit("let it go", after);
                        PressAndWait(take, LeftKey);
                        Check(take.Paused, tier + ": a short match alone does not resume after keys");
                    }
                }
            }
            // Boxes that were never read, or have no id, keep the first key as the end of live typing.
            foreach (string missing in new[] { "after", "id" })
            {
                using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
                {
                    if (missing == "after") Set(take.App, "_liveTextAfterCaret", null);
                    else Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Edit", null));
                    Speak(take, "hello big world");
                    take.Key(Back);
                    Check(take.Flag("_liveTypingDiverged"), "unreadable (" + missing + "): a key still ends live typing");
                    take.Edit("hello big worl");
                    string left = Final(take, "Hello big world again.");
                    Check(left == (missing == "after" ? "hello big worl>>again." : "hello big worl again."), "and only the rest is offered, or added when the box can be read at the end (" + left + ")");
                }
            }
            // A key before the first live word: live typing stays off for the take.
            using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
            {
                take.Key(0x41);
                Speak(take, "hello");
                Check(take.Text == "" && !take.Flag("_liveTypingEligible") && !take.Flag("_liveTypingDiverged"), "a key before the first word leaves the normal delivery");
            }
        }

        // Selections, timeouts, other editors and passwords during an edit: wait or stop, never type.
        private static void EditedBoxThatCannotBeConfirmed()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string fault in new[] { "selection", "timeout", "editor", "after", "away" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        Speak(take, "We went to the big ship");
                        take.Edit("We went to the big ");
                        take.Selection = fault == "selection";
                        take.TailTimesOut = fault == "timeout";
                        if (fault == "editor") take.EditorId = "42.9";
                        if (fault == "after") take.After = null;
                        take.Key(Back);
                        if (fault == "away") take.Foreground = AwayHarness.Other;
                        for (int i = 0; i < 5; i++) take.Poll(500);
                        Speak(take, "We went to the big ship and then");
                        for (int i = 0; i < 5; i++) take.Poll(500);
                        Check(take.Paused && take.Text == "We went to the big ", tier + ", " + fault + ": nothing is typed");
                        // It clears up: the words that were missed follow.
                        take.Selection = take.TailTimesOut = false;
                        take.EditorId = "421.7";
                        take.After = "";
                        take.Foreground = FakeTarget;
                        take.Poll(2000);
                        take.Poll(2000);
                        take.Drain();
                        Check(take.Text == "We went to the big and then", tier + ", " + fault + ": then it catches up (" + take.Text + ")");
                    }
                }
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "We went to the big ship");
                    take.Key(Back);
                    take.PasswordTail = true;
                    take.Poll(30);
                    take.Poll(2600);
                    Check(take.Flag("_liveTypingPasswordDetected"), tier + ": a password box ends live typing");
                }
            }
            // A modifier held for long: waits for its release instead of ending live typing.
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (bool readable in new[] { true, false })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        if (!readable) Set(take.App, "_liveTextAfterCaret", null);
                        Speak(take, "hello big world");
                        Call(take.App, "PauseForHeldModifier");
                        Check(take.Paused == readable && take.Flag("_liveTypingPausedForCommand") == !readable, tier + ": a held modifier pauses where the caret can be checked");
                        take.Modifier = true;
                        Speak(take, "hello big world again");
                        take.Poll(30);
                        take.Poll(800);
                        Check(take.Text == "hello big world", tier + ": nothing is typed while it is held");
                        take.Modifier = false;
                        take.Poll(30);
                        take.Poll(200);
                        if (!take.Paused) take.Drain();
                        Check(take.Text == (readable ? "hello big world again" : "hello big world"), tier + ": and typing goes on after the release (" + take.Text + ")");
                    }
                }
            }
            // A placeholder that an editor reports as text is gone after the first word.
            using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified, "", "Ask anything"))
            {
                Set(take.App, "_liveWordsSeen", false); // it is only remembered until the first read after the words
                Speak(take, "We went to the big ship");
                take.Edit("We went to the big ", "");
                PressAndWait(take, Back);
                Check(!take.Paused, "a vanished placeholder does not hide the end of the dictation");
            }
            using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified, "", "\r\nBest regards"))
            {
                Speak(take, "We went to the big ship");
                take.Edit("We went to the big \r\nBest regards", "");
                PressAndWait(take, Back);
                Check(take.Paused, "the end of the document behind other text is not the end of the dictation");
            }
            // Caret-aware spacing switched off: words after an edit still do not run together.
            using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
            {
                Get<AppSettings>(take.App, "_settings").CaretAwareInsertion = false;
                Speak(take, "We went to the big ship");
                take.Edit("We went to the big");
                PressAndWait(take, Back);
                Speak(take, "We went to the big ship and then");
                Check(Final(take, "We went to the big ship and then home.") == "We went to the big and then home.", "spacing after an edit without caret-aware insertion");
            }
        }

        // A message sent with Enter leaves an empty box, and the next words go there, whatever the user did in
        // between. A box that became empty in another way could be another conversation.
        private static void SentMessages()
        {
            const string said = "please send the report", more = said + " Thanks for the quick answer";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string label in new[] { "", "T" })
                {
                    foreach (string how in new[] { "Enter", "Enter, click", "Enter, away", "Enter, Ctrl+K", "Enter, click later", "Enter, Backspace, click", "Enter, click, Enter", "click, Enter",
                        "only a click", "Backspace, click", "Shift+Enter, click", "Ctrl+K, name, Enter", "Enter, other box" })
                    {
                        using (AwayHarness take = EditTake(tier))
                        {
                            string name = tier + ", " + how + ", label '" + label + "': ";
                            bool goesOn = how.StartsWith("Enter", StringComparison.Ordinal) && how != "Enter, other box" || how == "click, Enter";
                            Speak(take, said);
                            if (how == "click, Enter")
                            {
                                take.Click(FakeTarget, true);
                                take.PlaceCaret(6);
                                take.Poll(30);
                                take.Poll(800);
                                Check(take.Paused, name + "the click pauses");
                            }
                            if (how == "Ctrl+K, name, Enter") { take.Key(0x4B, AwayHarness.Ctrl); take.Key(0x41); }
                            take.Edit("", label);
                            if (how.IndexOf("Enter", StringComparison.Ordinal) >= 0)
                            {
                                if (how.StartsWith("Shift", StringComparison.Ordinal)) take.Key(Enter, 0x10); else take.Key(Enter);
                            }
                            take.Quiet(1300); // the recognizer has heard everything said before
                            if (how == "Backspace, click") take.Key(Back);
                            if (how == "Enter, Backspace, click") { take.Key(Back); take.Key(Delete); }
                            if (how == "Enter, click later") { take.Poll(30); take.Poll(800); Check(!take.Paused, name + "goes on before the click"); }
                            if (how.IndexOf("click", StringComparison.Ordinal) > 0) take.Click(FakeTarget, true);
                            if (how == "Enter, click, Enter") { take.Key(Enter); take.Quiet(1300); }
                            if (how == "Enter, Ctrl+K") take.Key(0x4B, AwayHarness.Ctrl);
                            if (how == "Enter, away") { take.Leave(); take.Foreground = FakeTarget; }
                            if (how == "Enter, other box") { take.Click(FakeTarget, true); take.EditorId = "42.9"; }
                            take.Poll(30);
                            take.Poll(800);
                            if (!goesOn)
                            {
                                take.Poll(800);
                                Speak(take, more);
                                for (int i = 0; i < 4; i++) take.Poll(400);
                                Check(take.Paused && take.Text == "", name + "nothing is typed (" + take.Text + ")");
                                continue;
                            }
                            if (how == "Enter, Backspace, click") for (int i = 0; i < 3; i++) take.Poll(800);
                            Check(!take.Paused, name + "the emptied box is recognized");
                            take.Drain();
                            take.AfterSend = delegate { take.After = ""; }; // the label goes with the first letter
                            Speak(take, more);
                            Check(take.Text == "Thanks for the quick answer" && take.After == "", name + "the next message (" + take.Text + "|" + take.After + ")");
                            // And an edit in it is followed like any other.
                            take.Edit("Thanks for the quick ");
                            PressAndWait(take, Back);
                            Speak(take, more + " and see you");
                            Check(take.Text == "Thanks for the quick and see you", name + "also after an edit (" + take.Text + ")");
                        }
                    }
                }
            }
        }

        // The last words are recognized only after Enter, and by then the user may have opened another conversation in
        // the same box. They are never typed or pasted there, only offered.
        private static void LateWordsStayInTheirConversation()
        {
            const string said = "Hi Ann the salary talk is on Monday", all = said + " but keep it secret";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string before in new[] { "", "silent before the last words, ", "result on its way, " })
                foreach (string how in new[] { "click", "Alt+Down", "Ctrl+K, name, Enter", "click after 900 ms", "Alt+Tab, back with a click", "away, back with a click", "Alt+Tab and back" })
                foreach (string end in new[] { "speaking on", "stopped", "stopped in another window" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", " + before + how + ", " + end + ": ";
                        Speak(take, said);
                        if (before.Length > 0) take.Quiet(1300);
                        take.Now += 400; // the last words
                        take.Edit("");
                        take.Key(Enter);
                        if (before.StartsWith("result", StringComparison.Ordinal)) Call(take.App, "NoteLiveWords", take.Now - 100); // looked only at what came before Enter
                        if (how == "click after 900 ms") { take.Poll(30); take.Poll(870); }
                        if (how == "Alt+Down") take.Key(0x28, AwayHarness.Alt);
                        if (how == "Ctrl+K, name, Enter") { take.Key(0x4B, AwayHarness.Ctrl); take.Key(0x42); take.Key(Enter); }
                        if (how.StartsWith("Alt+Tab", StringComparison.Ordinal)) take.Key(0x09, AwayHarness.Alt);
                        if (how.IndexOf("back", StringComparison.Ordinal) > 0) { take.Leave(); take.Foreground = FakeTarget; }
                        if (how.IndexOf("click", StringComparison.Ordinal) >= 0) take.Click(FakeTarget, true);
                        if (end == "speaking on")
                        {
                            take.Say(all, "");
                            take.Poll(30);
                            for (int i = 0; i < 8; i++) { take.Poll(400); if (!take.Paused) { take.Drain(); take.TypeQueued(); } }
                            take.Quiet(1300);
                            Speak(take, all + " Hello Bob");
                            for (int i = 0; i < 4; i++) { take.Poll(400); if (!take.Paused) take.Drain(); }
                            Check(take.Text == "", name + "nothing is typed (" + take.Text + ")");
                        }
                        if (end == "stopped in another window") take.Foreground = AwayHarness.Other;
                        string result = Final(take, all + ".");
                        Check(result.StartsWith(">>", StringComparison.Ordinal) && result.EndsWith("but keep it secret.", StringComparison.Ordinal), name + "only offered [" + result + "]");
                    }
                }
                // The other conversation is opened only after the stop, while the final text is computed.
                foreach (string order in new[] { "stop, Enter, click", "Enter, stop, click" })
                foreach (bool silent in new[] { false, true })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", " + order + (silent ? ", silent before the last words: " : ": ");
                        Speak(take, said);
                        if (silent) take.Quiet(1300);
                        take.Now += 400;
                        if (order.StartsWith("stop", StringComparison.Ordinal)) Set(take.App, "_stopping", true);
                        take.Edit("");
                        take.Key(Enter);
                        Set(take.App, "_stopping", true);
                        take.Click(FakeTarget, true);
                        take.Now += 300;
                        string result = Final(take, all + ".");
                        Check(result.StartsWith(">>", StringComparison.Ordinal) && result.EndsWith("but keep it secret.", StringComparison.Ordinal), name + "only offered [" + result + "]");
                    }
                }
                // A click after the stop into the text that is still there changes nothing: the rest follows it.
                foreach (bool edited in new[] { false, true })
                foreach (string after in new[] { "", " Regards" })
                foreach (bool middle in new[] { false, true })
                {
                    using (AwayHarness take = EditTake(tier, "", after))
                    {
                        string name = tier + (edited ? ", edited" : "") + ", " + after.Length + " after, stop, click " + (middle ? "in the middle: " : "at the end: "), box = said;
                        Speak(take, said);
                        if (edited)
                        {
                            take.Quiet(1300);
                            take.Edit(box = "Hi Ann the salary talk is on ");
                            PressAndWait(take, Back);
                            Check(!take.Paused && take.Recorded == "", name + "nothing typed since");
                        }
                        Set(take.App, "_stopping", true);
                        take.Click(FakeTarget, true);
                        if (middle) take.PlaceCaret(10);
                        take.Now += 1600;
                        string result = Final(take, all + ".");
                        Check(result == box.TrimEnd() + " but keep it secret." && take.After == after, name + "the rest is pasted behind it [" + result + "|" + take.After + "]");
                    }
                }
                // Nothing was left to say: the next message goes on, also from another window; and so does an edited text.
                foreach (bool sent in new[] { true, false })
                foreach (bool stop in new[] { false, true })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + (sent ? ", sent" : ", edited") + ", away and back: ", box = sent ? "" : "Hi Ann the salary talk is on ";
                        Speak(take, said);
                        if (sent) take.Quiet(1300); // an edit has no such need
                        take.Edit(box);
                        take.Key(sent ? Enter : Back);
                        if (sent) take.Quiet(200);
                        take.Poll(30);
                        for (int i = 0; i < 4; i++) take.Poll(800);
                        Check(!take.Paused, name + "goes on");
                        take.Leave();
                        take.Say(all, "");
                        string result;
                        if (stop) result = Final(take, all);
                        else { take.Return(); take.Drain(); result = take.Text; }
                        Check(result.EndsWith("ut keep it secret", StringComparison.Ordinal) && result.StartsWith(box, StringComparison.Ordinal) && result.IndexOf(">>", StringComparison.Ordinal) < 0, name + (stop ? "pasted" : "typed") + " [" + result + "]");
                    }
                }
            }
        }

        // ProseMirror reports the empty paragraph after Enter only behind the caret. Words there need no space; a
        // box that ignored Enter, and a caret that went back, still do.
        private static void NewParagraphNeedsNoSpace()
        {
            const string said = "please send the report to Mark", more = said + " Then call Anna";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string after in new[] { "", "\n\nRegards, Ann", " " + LongRest.Substring(0, 63) })
                foreach (string how in new[] { "Enter", "Enter at the end", "Enter ignored", "Enter, then back" })
                {
                    using (AwayHarness take = EditTake(tier, "", after))
                    {
                        string name = tier + ", " + after.Length + " after, " + how + ": ";
                        Speak(take, said);
                        take.Key(Enter);
                        if (how != "Enter ignored") take.After = "\n" + after;
                        if (how == "Enter, then back") take.Key(LeftKey);
                        string first;
                        if (how == "Enter at the end") first = Final(take, more + ".").Substring(said.Length);
                        else
                        {
                            take.Poll(30);
                            for (int i = 0; i < 2; i++) take.Poll(800);
                            Speak(take, more);
                            if (!take.Paused) take.Drain();
                            first = take.Text.Substring(said.Length);
                        }
                        bool space = how == "Enter ignored" || (how == "Enter, then back" && after == "");
                        if (how == "Enter, then back" && after != "") continue; // what follows has changed: it depends on the rest
                        Check(first.StartsWith(space ? " " : "Then", StringComparison.Ordinal), name + (space ? "a space" : "no space") + " [" + first + "]");
                        if (how != "Enter") continue;
                        // The first letter makes the paragraph a real one, and an edit in it is followed.
                        take.Edit(said + "\nThen call ", after);
                        PressAndWait(take, Back);
                        Check(!take.Paused, name + "an edit there");
                        Speak(take, more + " and Bob");
                        Check(take.Text == said + "\nThen call and Bob", name + "and the words after it (" + take.Text + ")");
                    }
                }
            }
        }

        // A key right before or after key-up that leaves the caret at the end is no reason to copy the rest, also
        // after an earlier edit.
        private static void HarmlessKeyAtTheEnd()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string how in new[] { "Ctrl+C", "arrow and back" })
                foreach (bool earlierEdit in new[] { false, true })
                foreach (bool afterKeyUp in new[] { false, true })
                foreach (string more in new[] { " so", " and then we walked home" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        Speak(take, "We went to the big ship");
                        if (earlierEdit) { take.Edit("We went to the big "); PressAndWait(take, Back); }
                        string raw = "We went to the big ship" + more;
                        Speak(take, raw);
                        string typed = take.Text;
                        if (afterKeyUp) Set(take.App, "_stopping", true);
                        if (how == "Ctrl+C") take.Key(0x43, AwayHarness.Ctrl); else { take.Key(LeftKey); take.Key(0x27); }
                        string end = Final(take, raw + " again.");
                        Check(end == typed + " again.", tier + ", " + how + (earlierEdit ? ", after an edit" : "") + (afterKeyUp ? ", after key-up" : "") + ", '" + more + "': the rest is typed [" + end + "]");
                    }
                }
            }
        }

        // The same sentence stands in the box twice and the user goes behind the other one: nothing may be
        // typed there, and above all nothing deleted.
        private static void SameWordsTwiceInTheBox()
        {
            const string twice = "We walked along the river";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string how in new[] { "click", "key", "click after key-up", "key after key-up", "click after a stop" })
                {
                    using (AwayHarness take = EditTake(tier, twice + ". ", " The end."))
                    {
                        string name = tier + ", " + how + ": ";
                        Speak(take, twice);
                        if (how == "click after a stop") Set(take.App, "_liveTypingDiverged", true);
                        if (how.EndsWith("key-up", StringComparison.Ordinal))
                        {
                            Set(take.App, "_stopping", true);
                            typeof(TrayApp).GetMethod("StopLocalLivePreviewForFinal", Private, null, Type.EmptyTypes, null).Invoke(take.App, null);
                        }
                        if (how.StartsWith("key", StringComparison.Ordinal)) take.Key(HomeKey); else take.Click(FakeTarget, true);
                        take.Edit(twice, ". " + twice + " The end.");
                        if (how == "click" || how == "key")
                        {
                            for (int i = 0; i < 4; i++) take.Poll(800);
                            Speak(take, twice + " and back");
                            Check(take.Paused && take.Text == twice, name + "live typing waits (" + take.Text + ")");
                        }
                        string end = Final(take, "We walked along the rivers and back.");
                        if (how == "click" || how == "key")
                        {
                            // Long at rest by then: the caret goes back behind the right one.
                            Check(end == twice + ". " + twice + "s and back." && take.After == " The end.", name + "at the end the right sentence goes on [" + end + "]");
                            continue;
                        }
                        Check(end.StartsWith(twice + ">>", StringComparison.Ordinal) && end.EndsWith(" and back.", StringComparison.Ordinal)
                            || end == twice + ">>and back.", name + "the other sentence stays as it is [" + end + "]");
                        if (how.StartsWith("click", StringComparison.Ordinal))
                            Check(Get<string>(take.App, "_liveCaretProblem") == "OtherPlace", name + "the log can say why (" + Get<string>(take.App, "_liveCaretProblem") + ")");
                    }
                }
                // Back behind the dictation it goes on, also when only the end of the take finds the caret there.
                using (AwayHarness take = EditTake(tier, twice + ". ", " The end."))
                {
                    Speak(take, twice);
                    take.Click(FakeTarget, true);
                    take.Edit(twice, ". " + twice + " The end.");
                    take.Poll(800);
                    take.Poll(800);
                    take.Click(FakeTarget, true);
                    take.Edit(twice + ". " + twice, " The end.");
                    for (int i = 0; i < 3; i++) take.Poll(800);
                    take.Drain();
                    Speak(take, twice + " and back");
                    Check(take.Text == twice + ". " + twice + " and back", tier + ": the right place goes on (" + take.Text + ")");
                    take.Click(FakeTarget, true);
                    Check(Final(take, twice + " and back.") == twice + ". " + twice + " and back.", tier + ": and is finished there");
                }
                // Text after the caret that can no longer be read proves nothing.
                using (AwayHarness take = EditTake(tier, "", " The end."))
                {
                    Speak(take, twice);
                    take.Click(FakeTarget, true);
                    take.After = null;
                    for (int i = 0; i < 3; i++) take.Poll(800);
                    Check(take.Paused, tier + ": a box that stops telling what follows only waits");
                }
            }
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();

        // Cut or Delete in the context menu, or a dragged selection: no key is ever pressed.
        private static void EditsMadeWithTheMouse()
        {
            using (Form window = new Form())
            using (Form menu = new Form())
            using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
            {
                Set(take.App, "_liveTarget", new LiveTypingTarget(window.Handle, IntPtr.Zero, null, "app.exe", "Edit", "421.7"));
                foreach (IntPtr front in new[] { IntPtr.Zero, window.Handle, menu.Handle, GetDesktopWindow() })
                {
                    take.Foreground = front;
                    Call(take.App, "NoteLiveTargetAway");
                    Check(take.Flag("_liveTargetAway") == (front == GetDesktopWindow()), "only a window of another process is another app");
                }
                take.Foreground = window.Handle;
                foreach (IntPtr clicked in new[] { GetDesktopWindow(), menu.Handle })
                {
                    Set(take.App, "_liveTargetClicks", 0);
                    take.Click(clicked, false);
                    Check(Get<int>(take.App, "_liveTargetClicks") == (clicked == menu.Handle ? 1 : 0), "a click in a menu of the target may be an edit, one in another app is none");
                }
            }
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (bool menu in new[] { false, true })
                {
                    foreach (bool live in new[] { true, false })
                    {
                        using (AwayHarness take = EditTake(tier, "Dear Ann, ", " Regards"))
                        {
                            string name = tier + (menu ? ", context menu" : ", dragged") + (live ? ": " : ", at the end: ");
                            Speak(take, "we really went to the big ship");
                            take.Click(FakeTarget, true);
                            if (menu) take.Click(AwayHarness.Other, false);
                            take.Edit("Dear Ann, we went to the big ship");
                            if (live)
                            {
                                for (int i = 0; i < 4; i++) take.Poll(800);
                                if (!take.Paused) take.Drain();
                                Speak(take, "we really went to the big ship and then");
                                Check(take.Text == "Dear Ann, we went to the big ship and then", name + "live typing goes on (" + take.Text + ")");
                            }
                            string end = Final(take, "We really went to the big ship and then home.");
                            Check(end == "Dear Ann, we went to the big ship and then home.", name + "the edit stays [" + end + "]");
                        }
                    }
                }
                // Undo in the context menu takes the last words away, as a switch to another window can.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "we walked to the old harbour");
                    Speak(take, "we walked to the old harbour this morning");
                    take.Click(FakeTarget, true);
                    take.Click(AwayHarness.Other, false);
                    take.Edit("we walked to the old harbour");
                    take.Poll(30);
                    for (int i = 0; i < 5; i++) take.Poll(400);
                    take.Drain();
                    Speak(take, "we walked to the old harbour this morning and then");
                    Check(take.Text == "we walked to the old harbour and then", tier + ": undone words stay out (" + take.Text + ")");
                }
                // Nothing left before the caret after a click: it could be any place with nothing before it.
                using (AwayHarness take = EditTake(tier, "", " Regards"))
                {
                    Speak(take, "We went to the big ship");
                    take.Click(FakeTarget, true);
                    take.Edit("");
                    for (int i = 0; i < 3; i++) take.Poll(800);
                    Check(take.Paused, tier + ": a click that leaves nothing before the caret waits");
                }
                // Only clicked, with the caret left in the middle: the whole dictation still counts as typed.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "We went to the big ship");
                    take.Click(FakeTarget, true);
                    take.Edit("We went ", "to the big ship");
                    string end = Final(take, "We went to the big ship and then home.");
                    Check(end == "We went >> and then home." && !take.Flag("_liveTargetEdited"), tier + ": a click is no edit [" + end + "]");
                }
            }
        }

        // Letters typed while a menu is open choose its entries. The menu of a box opens with the right button, the menu
        // key or Shift+F10 and closes with the next key or click, and what was chosen there may be an edit.
        private static void NothingIsTypedIntoAnOpenMenu()
        {
            const string said = "please send the report to Mark", more = said + " and Ann";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string after in new[] { "", " Regards" })
                foreach (string open in new[] { "right click", "menu key", "Shift+F10" })
                foreach (string then in new[] { "Esc", "click back", "Undo", "Undo with the keys", "Paste", "other window", "stopped", "stopped after an edit" })
                {
                    using (AwayHarness take = EditTake(tier, "", after))
                    {
                        string name = tier + ", " + after.Length + " after, " + open + ", " + then + ": ", text = said, all = more;
                        Speak(take, said);
                        if (then == "stopped after an edit")
                        {
                            take.Quiet(1300);
                            take.Edit(text = "please send the report to ");
                            PressAndWait(take, Back);
                            Check(!take.Paused && take.Recorded == "", name + "nothing typed since");
                        }
                        if (open == "right click") take.Click(FakeTarget, true, true);
                        else if (open == "menu key") take.Key(0x5D);
                        else take.Key(0x79, 0x10);
                        take.Say(all, "");
                        for (int i = 0; i < 30; i++) take.Poll(100);
                        Check(take.Paused && take.Text == text, name + "nothing is typed while it is open (" + take.Text + ")");
                        if (then.StartsWith("stopped", StringComparison.Ordinal))
                        {
                            string end = Final(take, all + ".");
                            Check(end == text + ">> and Ann." || end == text + ">>and Ann.", name + "nor at the end [" + end + "]");
                            continue;
                        }
                        if (then == "Undo with the keys")
                        {
                            take.Key(0x28);
                            for (int i = 0; i < 20; i++) take.Poll(100);
                            Check(take.Paused && take.Text == said, name + "an arrow key stays in the menu");
                        }
                        if (then == "Esc") take.Key(0x1B);
                        else if (then == "click back") take.Click(FakeTarget, true);
                        else if (then == "Undo with the keys") take.Key(Enter);
                        else if (then == "other window") { take.Leave(); take.Poll(400); take.Return(); }
                        else take.Click(AwayHarness.Other, false);
                        take.Poll(30);
                        take.Poll(300);
                        if (then.StartsWith("Undo", StringComparison.Ordinal)) take.Edit(text = "please send the report to"); // it takes the box a moment
                        if (then == "Paste") take.Edit(text = said + " the list");
                        for (int i = 0; i < 12; i++) { take.Poll(400); if (!take.Paused) take.Drain(); }
                        Check(!take.Paused && take.Text == text + " and Ann" && take.After == after, name + "then it goes on behind what is there (" + take.Text + "|" + take.After + ")");
                    }
                }
            }
        }

        // With Esc as the cancel key, the first one closes the menu and live typing goes on; the second one cancels.
        private static void EscapeClosesTheMenuAndTheTakeGoesOn()
        {
            const string said = "please send the report to Mark", more = said + " and Ann";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string open in new[] { "right click", "menu key" })
                foreach (bool atOnce in new[] { false, true })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", " + open + (atOnce ? ", Esc at once: " : ", Esc later: ");
                        ShortcutMachine machine = (ShortcutMachine)typeof(ShortcutHook).GetField("_machine", Private).GetValue(take.Hook);
                        machine.SetTakeActive(true); // the hook's own thread does not run here
                        Speak(take, said);
                        take.HoldInput = atOnce; // both come before the tray has handled the first
                        if (open == "right click") take.Click(FakeTarget, true, true); else take.Key(0x5D);
                        if (!atOnce) for (int i = 0; i < 10; i++) take.Poll(100);
                        take.HoldInput = false;
                        take.Key(0x1B);
                        machine.Feed(new InputEvent(0x1B, false, 0)); // let go
                        Check(machine.TakeActive && !take.Flag("_liveMenuOpen"), name + "the take lives and the menu is closed");
                        take.Say(more, "");
                        for (int i = 0; i < 10; i++) { take.Poll(400); if (!take.Paused) take.Drain(); }
                        Check(!take.Paused && take.Text == more, name + "live typing goes on (" + take.Text + ")");
                        take.Key(0x1B);
                        Check(!machine.TakeActive, name + "the second one cancels");
                    }
                }
            }
        }

        // A live decode stalled and the window slid past a whole line: the take does not end as complete.
        private static void LinesThatNeverArrivedAreReported()
        {
            const string one = "we met the new customer this morning and showed them the plan", two = "then we had lunch at the old harbour",
                after = "please send everyone the report about the budget this week and tell them that the work starts on the first of March",
                near = "please send everyone the report about the budget this week";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string how in new[] { "middle", "short rest", "short rest, late key", "start", "other window", "late key", "before an edit", "after an edit", "deleted by the user", "snippet", "rule", "rule on both sides", "scratch that" })
                foreach (string tail in new[] { "", " and call Anna" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string three = how.StartsWith("short rest", StringComparison.Ordinal) ? near : after, name = tier + ", " + how + tail + ": ", final = one + " " + two + " " + three + tail;
                        bool rule = how.StartsWith("rule", StringComparison.Ordinal);
                        if (how == "snippet" || rule || how == "scratch that")
                        {
                            TextRules rules = new TextRules { UseVoiceCommands = how == "scratch that" };
                            if (how == "snippet") rules.Snippets.Add(new SnippetRule { Trigger = "my sign off", Text = "Kind regards from all of us here at the old harbour", Anywhere = true });
                            if (rule) rules.Replacements.Add(new ReplacementRule { From = "my sign off", To = "kind regards from all of us here at the old harbour" });
                            Set(take.App, "_textPipeline", new TextPipeline(rules));
                            final = how == "snippet" || rule ? one + ". My sign off. " + three + tail : one + ". " + three + tail + ". This is wrong. Scratch that.";
                        }
                        if (how != "start") Speak(take, one);
                        if (how == "before an edit") Speak(take, one + " " + three);
                        if (how == "before an edit" || how == "after an edit" || how == "deleted by the user")
                        {
                            if (how == "deleted by the user") Speak(take, one + " " + two);
                            take.Quiet(1300);
                            take.Edit(how == "before an edit" ? take.Text.Substring(0, take.Text.Length - 4) : how == "after an edit" ? one.Substring(0, one.Length - 4) : one + " ");
                            PressAndWait(take, Back);
                            Check(!take.Paused, name + "the edit is followed");
                        }
                        if (how == "deleted by the user") Speak(take, one + " " + two + " " + three);
                        else if (how == "snippet" || rule) Speak(take, one + (how == "rule on both sides" ? ". My sign off. " : ". My sign of. ") + three);
                        else if (how != "before an edit") Speak(take, (how == "start" ? "" : one + " ") + three);
                        if (how.EndsWith("late key", StringComparison.Ordinal)) { take.Key(Back); take.TailTimesOut = true; }
                        if (how == "other window") take.Foreground = AwayHarness.Other;
                        string box = take.Text, end = Final(take, final);
                        bool none = how == "deleted by the user" || how == "snippet" || rule || how == "scratch that";
                        if (none) Check(end.IndexOf("??", StringComparison.Ordinal) < 0 && end.IndexOf(">>we met", StringComparison.OrdinalIgnoreCase) < 0 && end.IndexOf(">>then we", StringComparison.Ordinal) < 0, name + "no alarm [" + end + "]");
                        else if (how == "short rest") Check(end == final, name + "a confirmed box is put right [" + end + "]");
                        else Check(take.Text == box && (end == box + "??" || (end.StartsWith(box + ">>", StringComparison.Ordinal) && end.IndexOf("had lunch at the old harbour", StringComparison.Ordinal) > 0)), name + "the whole text is offered [" + end + "]");
                    }
                }
            }
        }

        // What real Chrome boxes answered: an empty box is no empty string, the text after the caret is only
        // certain after the first words, and a read can take half a second.
        private static void BoxesAsChromeReportsThem()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string empty in new[] { "|", "|\n", "|\uFFFC", "\uFFFC|", "\n|", "|M", "|\u200B" })
                {
                    using (AwayHarness take = EditTake(tier, "a draft ", ""))
                    {
                        Speak(take, "that was here");
                        take.Edit(empty.Split('|')[0], empty.Split('|')[1]);
                        PressAndWait(take, Enter);
                        Check(!take.Paused, tier + ": a sent message leaves an empty box, however it is reported (" + (int)(empty + "  ").Replace("|", "")[0] + ")");
                        Speak(take, "that was here and this is new");
                        Check(take.Text.TrimStart('\uFFFC', '\n') == "and this is new", tier + ": the next words start the next message (" + take.Text + ")");
                    }
                }
                // The whole label comes back as text, as it was when the take started.
                foreach (bool startedEmpty in new[] { true, false })
                {
                    using (AwayHarness take = EditTake(tier, "", "Message someone"))
                    {
                        if (startedEmpty) Set(take.App, "_liveEmptyTextAfter", "Message someone");
                        Set(take.App, "_liveTextAfterCaret", "\n");
                        Speak(take, "hello big world");
                        take.Edit("", "Message someone");
                        PressAndWait(take, Enter);
                        Check(take.Paused == !startedEmpty, tier + ": text after the caret is a label only when it was there at the start");
                    }
                }
                // One read after the first words, in the background; tried again when nothing useful came.
                using (AwayHarness take = EditTake(tier))
                {
                    Set(take.App, "_liveTextAfterCaret", "M");
                    Set(take.App, "_liveTextAfterReadsLeft", 3);
                    take.After = " tail";
                    take.SlowReads = 1;
                    take.Poll(400);
                    take.Poll(400);
                    Thread.Sleep(50);
                    Check(take.TailReads == 0, tier + ": not before the first words");
                    Speak(take, "hello big world");
                    take.Poll(30);
                    Check(take.TailReads == 0, tier + ": nor before they can have arrived");
                    take.Poll(400);
                    WaitForTailReads(take, 1);
                    Check(Get<string>(take.App, "_liveTextAfterCaret") == "M", tier + ": a read that timed out changes nothing");
                    take.Poll(400);
                    Check(take.TailReads == 1, tier + ": and is not repeated at once");
                    take.Poll(2000);
                    WaitForTailReads(take, 2);
                    Check(Get<string>(take.App, "_liveTextAfterCaret") == " tail", tier + ": the next one tells what follows the dictation");
                    take.Poll(2000);
                    take.Poll(2000);
                    Thread.Sleep(20);
                    Check(take.TailReads == 2, tier + ": and it is the last one");
                }
                // A box that shows something else, or input meanwhile, proves nothing.
                foreach (string fault in new[] { "other text", "key", "other box" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        Set(take.App, "_liveTextAfterReadsLeft", 1);
                        Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "chrome.exe", "Chrome_WidgetWin_1", "421.7"));
                        Speak(take, "hello big world");
                        take.After = "wrong";
                        if (fault == "other text") take.Edit("something else");
                        if (fault == "other box") take.EditorId = "42.7";
                        take.Poll(30);
                        take.Poll(400);
                        if (fault == "key") InvokeHookKeyboardForWiring(take.Hook, LeftKey);
                        WaitForTailReads(take, 1);
                        Check(Get<string>(take.App, "_liveTextAfterCaret") == (fault == "other text" ? null : ""), tier + ", " + fault + ": the read is not used");
                    }
                }
            }
            // A browser that was just started had no text to read at take start: the later read names the box.
            using (AwayHarness take = EditTake(LiveTargetTier.TierC_CommittedOnly))
            {
                Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "chrome.exe", "Chrome_WidgetWin_1", null));
                Set(take.App, "_liveTextAfterCaret", null);
                Set(take.App, "_liveTextAfterReadsLeft", 3);
                take.After = "";
                Speak(take, "We went to the big ship");
                take.Poll(30);
                take.Poll(400);
                WaitForTailReads(take, 1);
                take.Edit("We went to the big ");
                PressAndWait(take, Back);
                Speak(take, "We went to the big ship and then");
                Check(take.Text == "We went to the big and then", "and edits are followed from then on (" + take.Text + ")");
            }
            // A slow box at the end of the take is waited for.
            foreach (int slow in new[] { 1, 2 })
            {
                using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
                {
                    Speak(take, "We went to the big ship");
                    take.Edit("We went to the big ");
                    take.Key(Back);
                    take.SlowReads = slow;
                    Check(Final(take, "We went to the big ship and then home.") == (slow == 1 ? "We went to the big and then home." : "We went to the big >>and then home."),
                        "one slow read at the end is no reason to stop (" + slow + ")");
                }
            }
            // Editors swap a space at the line end and the quotes; the text is still the same.
            bool verified, diverged;
            LiveTypingReconciler.VerifyUiaTail("he said \"it's\" fine", new UiaTextTailResult(true, false, "he said \u201Cit\u2019s\u201D\u00A0fine", false, false, true),
                out verified, out diverged);
            Check(verified && !diverged, "swapped quotes and spaces still verify");
        }

        // The background read, then its result on the UI thread.
        // Words sent right before Alt+Tab never arrive, though SendInput took them.
        private static void WordsLostWhileLeaving()
        {
            const string said = "we walked to the old harbour this morning";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string there in new[] { "we walked to the old harbour", "we walked to the old harb", "we walked to the old harbour " })
                {
                    foreach (string how in new[] { "Alt+Tab", "click", "two clicks", "key", "key not seen yet", "at the end", "arrives late", "arrives in parts" })
                    {
                        using (AwayHarness take = EditTake(tier, "Dear Ann, ", " Regards"))
                        {
                            string name = tier + ", " + how + ", '" + there + "': ";
                            Speak(take, said);
                            string typed = take.Text;
                            take.Leave();
                            take.Edit("Dear Ann, " + there);
                            take.Say(said + " and then", "");
                            take.Foreground = FakeTarget;
                            if (how.IndexOf("click", StringComparison.Ordinal) >= 0) take.Click(FakeTarget, true);
                            if (how == "two clicks") take.Click(FakeTarget, true);
                            if (how == "key") take.Key(Back);
                            bool kept = how != "two clicks" && how != "key" && how != "key not seen yet";
                            if (how != "at the end")
                            {
                                take.Poll(30);
                                take.Poll(150);
                                if (how != "key" && how != "two clicks") Check(take.Paused && take.Recorded == said, name + "one look is not enough, the words may be on their way");
                                if (how == "arrives late") take.Edit(typed);
                                if (how == "arrives in parts") take.Edit("Dear Ann, we walked to the old harbour th");
                                if (how == "key not seen yet") InvokeHookKeyboardForWiring(take.Hook, Back);
                                take.Poll(360);
                                if (how == "arrives in parts") Check(take.Paused, name + "what is still changing is not settled");
                                if (how == "key not seen yet") Check(take.Paused && take.Recorded == said, name + "a key that nobody looked at yet may have deleted them");
                                if (how == "key not seen yet") continue;
                                for (int i = 0; i < 3; i++) take.Poll(800);
                                take.Drain();
                                if (kept) Check(take.Text == "Dear Ann, " + said + " and then" && take.Recorded == said + " and then", name + "the missing words follow (" + take.Text + ")");
                                else Check(take.Text.IndexOf("morning", StringComparison.Ordinal) < 0, name + "deleted words stay out (" + take.Text + ")");
                                if (kept && how != "arrives late") Check(take.Log.IndexOf("never arrived", StringComparison.Ordinal) > 0 && take.Log.IndexOf("harb", StringComparison.Ordinal) < 0, name + "logged without the words");
                            }
                            string end = Final(take, "We walked to the old harbour this morning and then home.");
                            string whole = kept ? " this morning and then home." : " and then home.";
                            Check(end.Replace("We walked", "we walked").EndsWith(whole, StringComparison.Ordinal) && end.IndexOf(">>", StringComparison.Ordinal) < 0
                                && (!kept || end.ToLowerInvariant() == ("Dear Ann, " + said + " and then home.").ToLowerInvariant()), name + "and the end is right [" + end + "]");
                        }
                    }
                }
                // Stopped right after coming back, and the box shows the last words late.
                foreach (string how in new[] { "200", "500", "800", "in parts", "lost in parts" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", late words (" + how + "): ", more = said + " and then home";
                        Speak(take, more);
                        take.Leave();
                        take.Foreground = FakeTarget;
                        System.Diagnostics.Stopwatch clock = null;
                        Func<IntPtr, IntPtr, int, UiaTextTailResult> real = UiaPasswordCheck.TailProbeOverride;
                        if (how == "lost in parts") take.Edit(said);
                        UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int max)
                        {
                            if (clock == null) clock = System.Diagnostics.Stopwatch.StartNew();
                            long ms = clock.ElapsedMilliseconds;
                            if (how == "lost in parts") { if (ms > 150) take.Edit(said + " and"); return real(window, focus, max); }
                            string all = take.Text;
                            take.Edit(how == "in parts" ? (ms < 200 ? said : ms < 500 ? said + " and" : all) : ms < Int32.Parse(how) ? said : all);
                            UiaTextTailResult tail = real(window, focus, max);
                            take.Edit(all);
                            return tail;
                        };
                        string end = Final(take, more + " again.");
                        Check(end == more + " again.", name + "nothing stands there twice [" + end + "]");
                    }
                }
                // The queue was inside a word, with more words waiting.
                using (AwayHarness take = EditTake(tier))
                {
                    string words = "pneumonoultramicroscopicsilicovolcanoconiosis two three";
                    take.Say(words, "");
                    string typed = take.Text;
                    Check((Get<string>(take.App, "_liveTypeWord") != null) == (tier == LiveTargetTier.TierC_CommittedOnly), tier + ": the queue stopped inside the word");
                    take.Leave();
                    take.Edit(typed.Substring(0, typed.Length - 5));
                    take.Return();
                    take.Poll(400);
                    take.Poll(400);
                    take.Drain();
                    Check(take.Text == words && take.Recorded == words, tier + ": a queue inside a word goes on (" + take.Text + ", " + typed + ")");
                }
                // After live typing has stopped nobody follows the input any more: the end may be deleted.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, said);
                    Set(take.App, "_liveTypingDiverged", true);
                    take.Edit("we walked to the old harbour");
                    string end = Final(take, said + " and then home.");
                    Check(end == "we walked to the old harbour>> and then home.", tier + ": after a stop nothing is typed again [" + end + "]");
                }
                // Deleted with the mouse, without ever leaving: an edit, even when just the end is gone.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, said);
                    take.Click(FakeTarget, true);
                    take.Edit("we walked to the old harbour");
                    take.Poll(30);
                    for (int i = 0; i < 4; i++) take.Poll(500);
                    take.Drain();
                    Speak(take, said + " and then");
                    Check(take.Text == "we walked to the old harbour and then", tier + ": words deleted with the mouse stay out (" + take.Text + ")");
                }
                // An emptied box is a sent message, not lost words.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, said);
                    take.Leave();
                    take.Edit("");
                    take.Say(said + " and then", "");
                    take.Return();
                    take.Poll(800);
                    take.Poll(800);
                    Check(take.Paused && take.Text == "", tier + ": nothing is typed again into an empty box (" + take.Text + ")");
                }
            }
        }

        // VS Code reads as the first letter of "The editor is not accessible" whatever stands in it.
        // The user stops speaking and typing for a while, and then more words arrive.
        private static void SpeakAgain(AwayHarness take, string words)
        {
            take.Poll(30);
            take.Poll(800);
            take.Quiet(500);
            take.Say(words, "");
            take.Poll(400);
        }

        // Words spoken after an edit in the middle, or after a plain click elsewhere, go to the end of the
        // dictation, and the rest of the box stays as the user left it.
        private static void CaretGoesBack()
        {
            const string said = "we walked to the old harbour this morning", more = said + " and then home", longAfter = " Regards, Ann. PS: please bring the small lamp, the big one has been broken since Friday.";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string after in new[] { "", "\n", " Regards", longAfter, longAfter + " " + longAfter.Substring(0, 40) })
                {
                    foreach (string how in new[] { "click", "click behind it", "edit", "edit, then away", "edit twice", "two takes of words" })
                    {
                        if (how == "click behind it" && after.Trim().Length == 0) continue;
                        using (AwayHarness take = EditTake(tier, "Dear Ann, ", after))
                        {
                            Set(take.App, "_liveTextAfterCaret", after.Substring(0, Math.Min(64, after.Length)));
                            string name = tier + ", " + how + ", " + after.Length + " characters after: ";
                            Speak(take, said);
                            take.Click(FakeTarget, true);
                            string text = said;
                            if (how == "click behind it") take.PlaceCaret(take.Text.Length + 4);
                            else take.PlaceCaret(30);
                            if (how.StartsWith("edit", StringComparison.Ordinal))
                            {
                                take.Key(Back);
                                take.Document.Length -= 4;
                                text = said.Remove(16, 4);
                            }
                            if (how == "edit, then away") take.Leave();
                            string box = take.Text + take.After, spoken = more;
                            if (how == "edit, then away")
                            {
                                take.Poll(800);
                                take.Quiet(500);
                                take.Say(more, "");
                                take.Foreground = FakeTarget;
                                take.Poll(30);
                                take.Poll(800);
                            }
                            else SpeakAgain(take, more);
                            Check(take.Text + take.After == box && take.Text.Length == ("Dear Ann, " + text).Length, name + "the caret is back and nothing else has changed (" + take.Text + "|" + take.After + ")");
                            Check(take.CaretMoves == 1 && take.CtrlEnds == (after.Length == 0 ? 1 : 0) && take.Paused, name + "moved once, and typing waits for the next look");
                            take.Poll(400);
                            Check(!take.Paused, name + "then it goes on");
                            take.Drain();
                            if (how == "edit twice")
                            {
                                take.Now += 3000;
                                take.Key(Back);
                                take.PlaceCaret(20);
                                take.Document.Length -= 5;
                                text = text.Remove(5, 5);
                                spoken = more + " before dark";
                                SpeakAgain(take, spoken);
                                take.Poll(400);
                                take.Drain();
                            }
                            else if (how == "two takes of words")
                            {
                                spoken = more + " before dark";
                                Speak(take, spoken);
                            }
                            string rest = spoken.Substring(said.Length);
                            Check(take.Text + take.After == "Dear Ann, " + text + rest + after, name + "the new words stand at the end once (" + take.Text + "|" + take.After + ")");
                            string log = take.Log;
                            Check(log.IndexOf("caret return (result=" + (after.Length == 0 ? "CtrlEnd" : "Selected") + ", try=1)", StringComparison.Ordinal) > 0
                                && log.IndexOf("harb", StringComparison.Ordinal) < 0 && log.IndexOf("Regards", StringComparison.Ordinal) < 0 && log.IndexOf("421.7", StringComparison.Ordinal) < 0, name + "logged without any text");
                            string end = Final(take, spoken + " again.");
                            Check(end + take.After == "Dear Ann, " + text + rest + " again." + after, name + "and the end is right [" + end + "]");
                        }
                    }
                }
            }
        }

        // Blank characters are text too: the new line the user has begun, and the space that Chrome makes
        // non-breaking when it stands next to the caret.
        private static void CaretReturnKnowsBlanks()
        {
            const string said = "we walked to the old harbour", more = said + " and then home";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string line in new[] { "\r\n", "\n\n", "\r\n- " })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        Speak(take, said);
                        take.Edit(said + line);
                        PressAndWait(take, Enter);
                        take.Click(FakeTarget, true);
                        take.PlaceCaret(6);
                        SpeakAgain(take, more);
                        take.Poll(400);
                        if (!take.Paused) { take.Drain(); take.TypeQueued(); }
                        Check(take.Text == said + line + "and then home" && take.After == "", tier + ": the words go to the new line (" + take.Text + "|" + take.After + ")");
                    }
                }
                foreach (string after in new[] { " Regards", " " + LongRest.Substring(0, 63) })
                {
                    // The space behind the caret, and the same one when the caret has gone elsewhere.
                    foreach (bool elsewhere in new[] { false, true })
                    {
                        using (AwayHarness take = EditTake(tier, "", after))
                        {
                            string name = tier + ", " + after.Length + " characters after" + (elsewhere ? ", clicked elsewhere: " : ": ");
                            Speak(take, said);
                            take.Edit("we walked to the old ", "\u00A0" + after.Substring(1));
                            PressAndWait(take, Back);
                            Check(!take.Paused, name + "the place is recognized");
                            if (elsewhere)
                            {
                                Set(take.App, "_liveTextAfterCaret", after);
                                take.Click(FakeTarget, true);
                                take.PlaceCaret(6);
                            }
                            SpeakAgain(take, more);
                            for (int i = 0; i < 7; i++) take.Poll(400); // the click came more than 2 s after the key
                            if (!take.Paused) { take.Drain(); take.TypeQueued(); }
                            Check(take.Text == "we walked to the old and then home", name + "and typing goes on there (" + take.Text + "|" + take.After + ")");
                        }
                    }
                }
            }
        }

        // The user changes the text behind the dictation. Its end is then known only when the caret is right
        // behind the typed words, and the end of the box is not it.
        private static void TextBehindTheDictationChanges()
        {
            const string said = "we walked to the old harbour this morning", more = said + " and then home";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string after in new[] { " Regards", " " + said + " again" })
                {
                    using (AwayHarness take = EditTake(tier, "", after))
                    {
                        string name = tier + ", " + after.Length + " characters trimmed at the end: ";
                        Speak(take, said);
                        take.Key(0x23); // End
                        string box = (said + after).Substring(0, (said + after).Length - 3);
                        take.Edit(box, "");
                        take.Key(Back);
                        take.Poll(30);
                        for (int i = 0; i < 3; i++) take.Poll(800);
                        SpeakAgain(take, more);
                        for (int i = 0; i < 4; i++) take.Poll(400);
                        Check(take.Paused && take.Text == box, name + "nothing is typed there (" + take.Text + ")");
                        string end = Final(take, more + ".");
                        Check(end.StartsWith(box + ">>", StringComparison.Ordinal) && end.EndsWith(" home.", StringComparison.Ordinal), name + "and the rest is only offered [" + end + "]");
                    }
                }
                // The user writes the same word into the last one: "then|then" reads like the typed text.
                using (AwayHarness take = EditTake(tier))
                {
                    Speak(take, "we went to the big ship and then");
                    take.Click(FakeTarget, true);
                    take.Edit("we went to the big ship and then", "then");
                    foreach (char letter in "then") take.Key(Char.ToUpperInvariant(letter));
                    take.Poll(30);
                    for (int i = 0; i < 5; i++) take.Poll(800);
                    Speak(take, "we went to the big ship and then we left");
                    Check(take.Paused && take.Text + take.After == "we went to the big ship and thenthen", tier + ": nothing is typed into the middle of a word (" + take.Text + "|" + take.After + ")");
                }
                foreach (string before in new[] { "", "Dear Ann, ", new string('x', 600) + " " })
                {
                    foreach (string how in new[] { "written", "deleted", "only seen at the end", "same words elsewhere" })
                    {
                        using (AwayHarness take = EditTake(tier, before, how == "deleted" ? " Regards" : ""))
                        {
                            Set(take.App, "_takeTextBeforeCaret", before.Substring(Math.Max(0, before.Length - UiaPasswordCheck.MaxTailChars)));
                            string name = tier + ", " + before.Length + " before, " + how + ": ";
                            string after = how == "deleted" ? "" : how == "same words elsewhere" ? "\n\nNo. " + said + ", Ann" : "\n\nRegards, Ann";
                            Speak(take, said);
                            take.Edit(before + said + after, "");
                            take.Key(how == "deleted" ? Delete : Enter);
                            if (how == "written") { take.Poll(30); take.Poll(800); if (!take.Paused) take.Drain(); }
                            take.Click(FakeTarget, true);
                            take.PlaceCaret((before + said).Length);
                            if (how == "same words elsewhere") take.PlaceCaret((before + said + "\n\nNo. " + said).Length);
                            if (how != "only seen at the end")
                            {
                                take.Poll(30);
                                for (int i = 0; i < 4 && take.Paused; i++) take.Poll(800);
                                if (how == "same words elsewhere") { Check(take.Paused, name + "not the place"); continue; }
                                Check(!take.Paused && take.CaretMoves == 0, name + "goes on right there");
                                take.Drain();
                                Speak(take, more);
                                Check(take.Text + take.After == before + more + after, name + "in front of the other text (" + take.Text + "|" + take.After + ")");
                            }
                            string end = Final(take, more + " again.");
                            Check(end + take.After == before + more + " again." + after, name + "and the end is right [" + end + "|" + take.After + "]");
                        }
                    }
                }
            }
        }

        // Anything unsure leaves the caret where the user put it, and nothing is typed.
        private static void CaretStaysWhenInDoubt()
        {
            const string said = "we walked to the old harbour this morning", more = said + " and then home";
            string twice = " " + new string('x', 70) + " " + new string('x', 70);
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string after in new[] { "", " Regards" })
                {
                    foreach (string doubt in new[] { "selection", "other box", "password", "other text", "other text, caret at its end", "not seen yet", "end is gone", "after twice", "unreadable", "key before the move", "modifier", "mouse", "other window", "take ends",
                        "select does nothing", "select goes elsewhere", "timeout" })
                    {
                        using (AwayHarness take = EditTake(tier, "", doubt == "after twice" ? twice : after))
                        {
                            string name = tier + ", " + doubt + ", '" + after + "': ";
                            if (doubt == "after twice") Set(take.App, "_liveTextAfterCaret", twice.Substring(1, 64));
                            Speak(take, said);
                            take.Click(FakeTarget, true);
                            take.PlaceCaret(20);
                            int lands = 0;
                            if (doubt == "selection") take.Selection = true;
                            if (doubt == "other box") take.EditorId = "42.9";
                            if (doubt == "other text") take.Edit("Quite another page of words", " and its end" + after);
                            if (doubt == "other text, caret at its end") take.Edit("Quite another page of words", after);
                            if (doubt == "not seen yet")
                            {
                                Set(take.App, "_liveWordsSeen", false);
                                take.Edit("w", "e" + after);
                            }
                            if (doubt == "end is gone") take.Edit("we walked to", after == "" ? new string('z', 600) : " the old harbour");
                            if (doubt == "unreadable") Set(take.App, "_liveTextAfterCaret", null);
                            if (doubt == "key before the move") take.BeforeMove = delegate { InvokeHookKeyboardForWiring(take.Hook, Back); };
                            if (doubt == "modifier") take.BeforeMove = delegate { take.Modifier = true; };
                            if (doubt == "mouse") take.BeforeMove = delegate { take.MouseHeld = true; };
                            if (doubt == "other window") take.BeforeMove = delegate { take.Foreground = AwayHarness.Other; };
                            if (doubt == "take ends") take.BeforeMove = delegate { Set(take.App, "_stopping", true); };
                            if (doubt == "select does nothing") take.Select = delegate { return false; };
                            if (doubt == "select goes elsewhere") take.Select = delegate { take.PlaceCaret(5 + lands++); return false; };
                            if (doubt == "timeout") UiaPasswordCheck.CaretMoveOverride = delegate { take.CaretMoves++; return CaretMove.Timeout; };
                            string box = take.Text + take.After;
                            int caret = take.Text.Length, sent = take.Sent.Count;
                            take.Poll(30);
                            take.Poll(800);
                            if (doubt == "password") take.PasswordTail = true;
                            take.Quiet(500);
                            take.Say(more, "");
                            for (int i = 0; i < 12; i++) take.Poll(400);
                            Check(take.Text + take.After == box && take.Sent.Count == sent && take.CtrlEnds == (after == "" && doubt.StartsWith("select ", StringComparison.Ordinal) ? 2 : 0), name + "nothing is typed (" + take.Text + "|" + take.After + ")");
                            if (doubt != "select goes elsewhere") Check(take.Text.Length == caret, name + "and the caret stays (" + take.Text + "|" + take.After + ")");
                            Check(take.Paused || doubt == "password", name + "still paused");
                            bool tries = doubt.StartsWith("select ", StringComparison.Ordinal) || doubt == "after twice" || doubt == "other text" || doubt == "not seen yet" || doubt == "end is gone";
                            if (tries) Check(take.CaretMoves == 2 && take.Log.IndexOf("caret did not go back (tries=2)", StringComparison.Ordinal) > 0, name + "two tries and the reason in the log (" + take.CaretMoves + ")");
                            else if (doubt == "timeout") Check(take.CaretMoves == 6 && take.Log.IndexOf("caret did not go back", StringComparison.Ordinal) > 0, name + "a hung app is not asked for ever (" + take.CaretMoves + ")");
                            else Check(take.CaretMoves <= 6, name + "only a few tries");
                            if (doubt == "selection" || doubt == "other box" || doubt == "password" || doubt == "unreadable" || doubt == "other text, caret at its end") Check(take.CaretMoves == 0, name + "not even tried");
                            if (doubt != "select does nothing") continue;
                            // The user does something new: two new tries.
                            take.Select = null;
                            take.Click(FakeTarget, true);
                            SpeakAgain(take, more + " before dark");
                            for (int i = 0; i < 4; i++) take.Poll(400); // they spoke between the two clicks
                            take.Drain();
                            Check(take.Text == more + " before dark" && take.After == after, name + "a new click starts anew (" + take.Text + "|" + take.After + ")");
                        }
                    }
                }
            }
        }

        private static string Signs(AwayHarness take)
        {
            Murmur.App.Ui.OverlayWindow pill = Get<Murmur.App.Ui.OverlayWindow>(take.App, "_overlay");
            bool bars = (bool)typeof(Murmur.App.Ui.OverlayWindow).GetField("livePaused", Private).GetValue(pill);
            return (bars ? "bars " : "") + (pill.HasAlert(Murmur.App.Ui.PillAlert.LiveTypingWaiting) ? "click " : "") + (pill.HasAlert(Murmur.App.Ui.PillAlert.LiveTypingStopped) ? "stopped" : "");
        }

        // Bars for every pause, "Click back" only when a click helps, "Live typing stopped" once and only in the
        // middle of a text.
        private static void PillFollowsLiveTyping()
        {
            const string said = "we walked to the old harbour this morning", more = said + " and then home";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string what in new[] { "click at the end", "edit", "keys go on", "slow keys go on", "longer wait", "away", "stuck, then click", "stuck, then away", "stuck, then key", "stuck, take ends", "stuck, take is dropped", "stuck, other message", "stuck, box not known",
                    "nothing said", "key in an unreadable box", "stopped twice", "stop before words", "password", "stop at the end" })
                {
                    using (AwayHarness take = EditTake(tier, "", " Regards"))
                    using (Murmur.App.Ui.OverlayWindow pill = new Murmur.App.Ui.OverlayWindow())
                    {
                        string name = tier + ", " + what + ": ";
                        Set(take.App, "_overlay", pill);
                        List<string> notices = new List<string>();
                        take.App.TrayNoticeForTests = delegate(string title, string text) { notices.Add(text); };
                        pill.ShowMode(Murmur.App.Ui.OverlayMode.Recording, "");
                        if (what != "stop before words") Speak(take, said);
                        Check(Signs(take) == "", name + "a plain pill while typing");
                        if (what.StartsWith("stuck", StringComparison.Ordinal) || what == "nothing said")
                        {
                            take.Select = delegate { return false; };
                            take.Click(FakeTarget, true);
                            take.PlaceCaret(20);
                            Check(Signs(take) == "bars ", name + "paused");
                            take.Poll(30);
                            take.Poll(800);
                            if (what == "stuck, box not known")
                            {
                                Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Custom", null));
                                Set(take.App, "_liveTargetTier", LiveTargetTier.TierC_CommittedOnly);
                            }
                            if (what != "nothing said") take.Say(more, "");
                            take.Poll(400);
                            for (int i = 0; i < 7; i++) take.Poll(400);
                            Check(Signs(take) == "bars ", name + "no request before three seconds (" + Signs(take) + ")");
                            take.Poll(400);
                            take.Poll(400);
                            bool helps = what != "nothing said" && what != "stuck, box not known";
                            Check(Signs(take) == (helps ? "bars click " : "bars "), name + "then the pill asks for a click, if one helps (" + Signs(take) + ")");
                            for (int i = 0; i < 5; i++) take.Poll(400);
                            Check(Count(take.Log, "Alert LiveTypingWaiting") == (helps ? 1 : 0), name + "asked once");
                            if (what == "stuck, then click")
                            {
                                take.Click(FakeTarget, true);
                                take.PlaceCaret(said.Length);
                                take.Poll(30);
                                Check(Signs(take) == "bars ", name + "the click ends it");
                                take.Poll(150);
                                Check(!take.Paused && Signs(take) == "", name + "and typing goes on (" + Signs(take) + ")");
                            }
                            if (what == "stuck, then away")
                            {
                                take.Foreground = AwayHarness.Other;
                                take.Poll(400);
                                for (int i = 0; i < 10; i++) take.Poll(400);
                                Check(Signs(take) == "bars ", name + "in another window only the bars");
                                take.Foreground = FakeTarget;
                                take.Poll(400);
                                Check(Signs(take) == "bars ", name + "not at once after the return");
                                for (int i = 0; i < 8; i++) take.Poll(400);
                                Check(Signs(take) == "bars click ", name + "but after three seconds again");
                            }
                            if (what == "stuck, then key")
                            {
                                Set(take.App, "_liveTextAfterCaret", null);
                                take.Key(Back);
                                Check(Signs(take) == "stopped", name + "the end of live typing takes its place (" + Signs(take) + ")");
                            }
                            if (what == "stuck, take ends")
                            {
                                take.Finish(more);
                                Check(Signs(take) == "", name + "gone with the take");
                            }
                            if (what == "stuck, take is dropped")
                            {
                                Call(take.App, "ClearLiveTakeState");
                                Check(Signs(take) == "", name + "gone with the take");
                            }
                            if (what == "stuck, other message")
                            {
                                pill.ShowMode(Murmur.App.Ui.OverlayMode.Working, "");
                                Check(Signs(take) == "", name + "another message wipes them off");
                                Set(take.App, "_recordedAlertUtc", DateTime.UtcNow.AddSeconds(-5));
                                Call(take.App, "ShowRecordingPill");
                                Check(Signs(take) == "bars click " && Count(take.Log, "Alert LiveTypingWaiting") == 1, name + "and they come back, listed once (" + Signs(take) + ")");
                            }
                        }
                        else if (what == "click at the end")
                        {
                            take.Click(FakeTarget, true);
                            Check(Signs(take) == "bars ", name + "paused");
                            take.Poll(30);
                            take.Poll(150);
                            Check(!take.Paused && Signs(take) == "", name + "and on");
                        }
                        else if (what == "edit")
                        {
                            take.Key(Back);
                            take.Document.Length -= 8;
                            Check(Signs(take) == "bars ", name + "paused");
                            SpeakAgain(take, more);
                            Check(!take.Paused && Signs(take) == "", name + "and on (" + Signs(take) + ")");
                        }
                        else if (what.EndsWith("keys go on", StringComparison.Ordinal))
                        {
                            // The user edits in the middle and speaks: the words wait on purpose.
                            take.Click(FakeTarget, true);
                            take.PlaceCaret(20);
                            int polls = what == "keys go on" ? 2 : 7;
                            string speech = said;
                            for (int key = 0; key < 8; key++)
                            {
                                take.Key(0x41);
                                take.Document.Append('a');
                                for (int i = 0; i < polls; i++)
                                {
                                    take.Say(speech += " on", "");
                                    take.Poll(400);
                                    Check(Signs(take) == "bars ", name + "no request while keys come (" + Signs(take) + ")");
                                }
                            }
                        }
                        else if (what == "longer wait")
                        {
                            Set(take.App, "_liveEditDisturbed", true);
                            take.Key(Back);
                            take.Document.Length -= 8;
                            take.Poll(30);
                            for (int i = 0; i < 39; i++) { take.Poll(100); if (i == 6) take.Say(more, ""); Check(Signs(take) == "bars ", name + "nobody is asked while Murmur waits on purpose (" + i + ")"); }
                            take.Poll(400);
                            Check(!take.Paused && Signs(take) == "", name + "and on");
                        }
                        else if (what == "away")
                        {
                            take.Leave();
                            Check(Signs(take) == "bars ", name + "paused");
                            take.Say(more, "");
                            for (int i = 0; i < 12; i++) take.Poll(400);
                            Check(Signs(take) == "bars ", name + "only the bars, however long");
                            take.Return();
                            Check(!take.Paused && Signs(take) == "", name + "and on");
                        }
                        else
                        {
                            Set(take.App, "_liveTextAfterCaret", null);
                            if (what == "stop at the end") Set(take.App, "_stopping", true);
                            if (what == "password") Call(take.App, "StopLiveTypingForPassword");
                            else take.Key(Back);
                            bool shown = what == "key in an unreadable box" || what == "stopped twice";
                            Check(Signs(take) == (shown ? "stopped" : ""), name + "said only while there is more to come (" + Signs(take) + ")");
                            if (what == "stopped twice")
                            {
                                Set(take.App, "_recordedAlertUtc", DateTime.UtcNow.AddSeconds(-5));
                                pill.ShowMode(Murmur.App.Ui.OverlayMode.Starting, "");
                                Call(take.App, "NoteLiveTypingStopped", "Key", "again");
                                Check(Count(take.Log, "Alert LiveTypingStopped") == 1, name + "once in a take");
                            }
                        }
                        Check(notices.Count == 0, name + "no tray notice beside the pill");
                    }
                }
            }
        }

        // One key of a slow typist, and what it does to the box.
        private static void Press(AwayHarness take, char letter)
        {
            take.Key(letter == '\b' ? Back : Char.ToUpperInvariant(letter));
            if (letter == '\b') take.Document.Length--;
            else take.Document.Append(letter);
        }

        private static string FirstWords(string text, int count)
        {
            return String.Join(" ", text.Split(' '), 0, Math.Min(count, text.Split(' ').Length));
        }

        // Time passes while the user goes on speaking, a word every 400 ms.
        private static void SpeakOn(AwayHarness take, string all, ref int words, int ms)
        {
            for (int at = 0; at < ms; at += 100)
            {
                take.Poll(100);
                if (at % 400 == 300) take.Say(FirstWords(all, ++words), "");
                if (!take.Paused) take.Drain();
            }
        }

        // Time passes and the recognizer hears nothing new.
        private static void StaySilent(AwayHarness take, int ms)
        {
            for (int at = 0; at < ms; at += 100)
            {
                take.Poll(100);
                if (at % 400 == 300) take.Quiet(0);
                if (!take.Paused) take.Drain();
            }
        }

        // Edits always win. Whoever corrects a word slowly while speaking goes on, is never pulled away and
        // never finds words between their own letters; the words follow when they speak again or stop the take.
        private static void EditsWinOverSpeech()
        {
            const string all = "please share the big report to Mark before lunch today and call Anna about the invoice because our customer waits for it and then go home to have some dinner with the whole family in the new place near the old bridge where we met last year";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (int between in new[] { 400, 1000, 1400, 2000 })
                {
                    foreach (string how in new[] { "stop later", "stop at once", "speak again" })
                    {
                        using (AwayHarness take = EditTake(tier, "", " Regards"))
                        {
                            string name = tier + ", a key every " + between + " ms, " + how + ": ";
                            int words = 7;
                            Speak(take, FirstWords(all, words));
                            SpeakOn(take, all, ref words, 800);
                            string typed = take.Text;
                            take.Click(FakeTarget, true);
                            take.PlaceCaret("please share the big".Length);
                            foreach (char letter in "\b\b\bnew")
                            {
                                SpeakOn(take, all, ref words, between);
                                Press(take, letter);
                            }
                            Check(take.CaretMoves == 0 && take.CtrlEnds == 0 && take.Text == "please share the new" && take.Text + take.After == typed.Replace("big", "new") + " Regards", name + "only the edit changed the box (" + take.Text + "|" + take.After + ")");
                            string final = FirstWords(all, words) + ".", rest = final.Substring(typed.Length);
                            if (how == "speak again")
                            {
                                take.Poll(300);
                                take.Quiet(1300);
                                take.Poll(400);
                                Check(take.CaretMoves == 0 && take.Paused, name + "a pause alone moves nothing");
                                words += 2;
                                take.Say(FirstWords(all, words), "");
                                for (int i = 0; i < 4; i++) take.Poll(400);
                                take.Drain();
                                Check(take.CaretMoves == 1 && take.Text == FirstWords(all, words).Replace("big", "new") && take.After == " Regards", name + "speaking again brings the words (" + take.Text + "|" + take.After + ")");
                                continue;
                            }
                            if (how == "stop later") take.Poll(1600);
                            string end = Final(take, final);
                            Check(how == "stop later" ? end == final.Replace("big", "new") && take.After == " Regards" : end == "please share the new>>" + rest.TrimStart() && take.CaretMoves == 0, name + "the end [" + end + "|" + take.After + "]");
                        }
                    }
                }
                // Corrected by hand at the end of the text: nothing is typed between the letters.
                foreach (int between in new[] { 600, 800, 1000, 1200, 2000, 2400 })
                foreach (bool pause in new[] { false, true })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", at the end, a key every " + between + " ms" + (pause ? ", silent after the third: " : ": ");
                        int letters = 0;
                        int words = 7;
                        Speak(take, FirstWords(all, words));
                        Check(take.Text.EndsWith("Mark", StringComparison.Ordinal), name + take.Text);
                        foreach (char letter in "\b\b\b\bAnna")
                        {
                            Press(take, letter);
                            if (pause && ++letters > 3) StaySilent(take, between); else SpeakOn(take, all, ref words, between);
                        }
                        Check(take.Text == "please share the big report to Anna", name + "only the user's letters (" + take.Text + ")");
                        take.Poll(2500);
                        take.Drain();
                        Check(take.Text == "please share the big report to Anna" + FirstWords(all, words).Substring("please share the big report to Mark".Length), name + "then the words follow (" + take.Text + ")");
                    }
                }
                // After a pause, or after Enter, it goes on as soon as before.
                foreach (string how in new[] { "pause", "Enter", "neither" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        Speak(take, "we went to the big ship");
                        if (how == "pause") take.Quiet(1300);
                        take.Key(Back);
                        take.Edit("we went to the big ");
                        if (how == "Enter") { take.Key(Enter); take.Document.Append("\n"); }
                        take.Poll(30);
                        take.Poll(720);
                        Check(take.Paused == (how == "neither"), tier + ", " + how + ": 0.7 s are enough unless speech went on");
                    }
                }
                // Silent while editing: 1.5 times the longest time between two keys, also when a check found the caret in its place
                // between them, but at least as long as before and at most 4 s. After 4 s, or once words were typed, it is another edit.
                foreach (string how in new[] { "end", "middle", "words between" })
                foreach (int between in new[] { 300, 800, 1200, 2000, 2400, 3500, 4500 })
                {
                    bool middle = how == "middle", typed = how == "words between";
                    if (typed && (between < 800 || between > 3200)) continue;
                    using (AwayHarness take = EditTake(tier, "", middle ? " Regards" : ""))
                    {
                        string name = tier + ", " + how + ", silent, a key every " + between + " ms: ";
                        Speak(take, "we went to the big ship");
                        take.Quiet(1300);
                        if (middle) take.PlaceCaret("we went to the big".Length);
                        Press(take, '\b');
                        StaySilent(take, between);
                        if (typed)
                        {
                            Speak(take, "we went to the big ship and then");
                            Check(!take.Paused && take.Text.EndsWith(" and then", StringComparison.Ordinal), name + "typed on (" + take.Text + ")");
                            take.Now += 3200 - between; // not at once, so the edit was finished
                            take.Quiet(1300);
                        }
                        Press(take, '\b');
                        string text = take.Text;
                        int wait = Math.Max(middle ? 1200 : 700, typed || between > 4000 ? 0 : Math.Min(4000, between * 3 / 2));
                        take.Poll(100);
                        take.Say(middle ? "we went to the big ship and then" : "we went to the big ship and then home again", "");
                        for (int at = 200; at < wait; at += 100) take.Poll(100);
                        Check(take.Paused && take.CaretMoves == 0 && take.Text == text, name + "not before " + wait + " ms (" + take.Text + ")");
                        for (int i = 0; i < 4; i++) take.Poll(100);
                        Check(middle ? take.CaretMoves == 1 : !take.Paused, name + "then at once");
                    }
                }
                using (AwayHarness take = EditTake(tier, "", " Regards"))
                {
                    Speak(take, "we went to the big ship");
                    take.Quiet(1300);
                    for (int i = 0; i < 2; i++) { take.Key(LeftKey); take.PlaceCaret(15 - 5 * i); if (i == 0) StaySilent(take, 2000); }
                    take.Poll(100);
                    take.Say("we went to the big ship and then", "");
                    for (int at = 200; at < 3000; at += 100) take.Poll(100);
                    Check(take.CaretMoves == 0, tier + ", slow arrow keys: not yet");
                    for (int i = 0; i < 5; i++) take.Poll(100);
                    Check(take.CaretMoves == 1, tier + ", slow arrow keys: then the caret goes back");
                }
                // Who starts to speak before a slow edit is finished finds no words between their letters.
                foreach (int between in new[] { 800, 1200, 2000, 2400 })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", silent, a key every " + between + " ms, speaks before the last: ";
                        int words = 7;
                        Speak(take, FirstWords(all, words));
                        take.Quiet(1300);
                        foreach (char letter in "\b\b\b\bAnn") { Press(take, letter); if (letter != 'n' || !take.Text.EndsWith("Ann", StringComparison.Ordinal)) StaySilent(take, between); }
                        SpeakOn(take, all, ref words, between);
                        Press(take, 'a');
                        Check(take.Text == "please share the big report to Anna", name + "only the user's letters (" + take.Text + ")");
                        for (int i = 0; i < 10; i++) take.Poll(400);
                        take.Drain();
                        Check(take.Text == "please share the big report to Anna" + FirstWords(all, words).Substring("please share the big report to Mark".Length), name + "then the words follow (" + take.Text + ")");
                    }
                }
                // The same in the middle: a pause while the user still types does not call the caret.
                foreach (int between in new[] { 800, 1400, 2000 })
                {
                    using (AwayHarness take = EditTake(tier, "", " Regards"))
                    {
                        string name = tier + ", in the middle, a key every " + between + " ms, speaking, silent, speaking: ";
                        int words = 7, letters = 0;
                        Speak(take, FirstWords(all, words));
                        take.Click(FakeTarget, true);
                        take.PlaceCaret("please share the big".Length);
                        foreach (char letter in "\b\b\bsmaller")
                        {
                            Press(take, letter);
                            if (++letters < 3 || letters == 10) SpeakOn(take, all, ref words, between); else StaySilent(take, between);
                        }
                        Check(take.CaretMoves == 0 && take.Text == "please share the smaller", name + "only the user's letters (" + take.Text + ")");
                        // Then an arrow key, silence again and new words: only 2.5 s after that key.
                        take.Key(LeftKey);
                        StaySilent(take, 1400);
                        words += 2;
                        take.Say(FirstWords(all, words), "");
                        for (int i = 0; i < 2; i++) take.Poll(400);
                        Check(take.CaretMoves == 0, name + "not yet");
                        for (int i = 0; i < 3; i++) take.Poll(400);
                        Check(take.CaretMoves == 1, name + "now the caret goes back");
                    }
                }
                // Typed on too early: the user goes on editing at once, so longer quiet is needed from then on.
                foreach (string how in new[] { "letter", "arrow", "click", "Ctrl+C", "Enter", "letter later", "letter before any word" })
                {
                    using (AwayHarness take = EditTake(tier))
                    {
                        string name = tier + ", " + how + " after typing went on: ", said = "we went to the big ship";
                        Speak(take, said);
                        take.Quiet(1300);
                        Press(take, '\b');
                        take.Poll(30);
                        take.Poll(720);
                        Check(!take.Paused, name + "0.7 s after the edit");
                        if (how != "letter before any word") Speak(take, said + " and then");
                        take.Poll(how == "letter later" ? 3000 : 1000);
                        if (how == "click") take.Click(FakeTarget, true);
                        else if (how == "arrow") take.Key(LeftKey);
                        else if (how == "Ctrl+C") take.Key(0x43, AwayHarness.Ctrl);
                        else if (how == "Enter") { take.Key(Enter); take.Document.Append("\n"); }
                        else Press(take, 'x');
                        take.Poll(30);
                        for (int i = 0; i < 4; i++) take.Poll(800);
                        Check(!take.Paused || how == "letter", name + "on again");
                        for (int i = 0; i < 2; i++) take.Poll(800);
                        take.Drain();
                        Check(!take.Paused, name + "also after the longer wait");
                        take.Now += 5000;
                        take.Quiet(1300);
                        Press(take, '\b');
                        take.Poll(30);
                        take.Poll(3900);
                        bool longer = how == "letter" || how == "arrow" || how == "click";
                        Check(take.Paused == longer, name + (longer ? "four seconds from now on" : "no longer wait"));
                        take.Poll(200);
                        take.Poll(400);
                        Check(!take.Paused, name + "then it goes on");
                        Check((take.Log.IndexOf("reason=InputAfterResume", StringComparison.Ordinal) > 0) == longer, name + "logged");
                    }
                }
            }
        }

        // What counts as speaking again.
        private static void CaretWaitsForTheUser()
        {
            const string said = "we walked to the old harbour this morning";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string how in new[] { "last words late, then thinking", "one uncertain word", "one settled word", "two uncertain words", "last word drops out and returns", "short breath", "word right after the key", "key after speaking again", "slow PC", "busy PC", "silence known", "Ctrl+C" })
                {
                    using (AwayHarness take = EditTake(tier, "", " Regards"))
                    {
                        string name = tier + ", " + how + ": ";
                        Speak(take, said);
                        take.Key(LeftKey);
                        take.PlaceCaret(20);
                        take.Poll(30);
                        bool moves = false;
                        if (how == "last words late, then thinking")
                        {
                            take.Poll(270);
                            take.Say(said + " and then", "");
                            take.Poll(600);
                            take.Say(said + " and then we", "");
                            for (int i = 0; i < 6; i++) { take.Quiet(200); take.Poll(150); }
                            Check(take.CaretMoves == 0, name + "nothing calls the caret");
                            take.Say(said + " and then we went", "");
                            moves = true;
                        }
                        else if (how == "slow PC" || how == "busy PC")
                        {
                            // Two seconds without a result, and all of the audio in it had words.
                            take.Poll(1200);
                            take.Poll(1200);
                            take.Say(said + " and then we went", "");
                        }
                        else if (how == "last word drops out and returns")
                        {
                            take.Quiet(700);
                            take.Say(said.Substring(0, said.LastIndexOf(' ')), "");
                            take.Quiet(800);
                            take.Say(said, "");
                            for (int i = 0; i < 4; i++) take.Poll(400);
                            Check(take.CaretMoves == 0, name + "nobody spoke");
                            take.Say(said + " and then", "");
                            moves = true;
                        }
                        else if (how == "short breath")
                        {
                            take.Poll(600);
                            take.Say(said + " and", "");
                            take.Quiet(900);
                            take.Say(said + " and then we", "");
                        }
                        else if (how == "silence known")
                        {
                            take.Poll(1200);
                            Call(take.App, "NoteLiveWords", take.Now + 100);
                            take.Poll(400);
                            take.Say(said + " and then", "");
                            moves = true;
                        }
                        else if (how == "word right after the key")
                        {
                            take.Quiet(1300);
                            take.Key(Back);
                            take.Document.Length--;
                            take.Poll(300);
                            take.Say(said, "and");
                            take.Poll(400);
                            take.Say(said, "and then");
                            take.Poll(350);
                            take.Say(said, "and then we");
                            Check(take.CaretMoves == 0, name + "not yet");
                            moves = true;
                        }
                        else if (how == "key after speaking again")
                        {
                            take.Quiet(1300);
                            take.Say(said + " and", "");
                            take.Key(Back);
                            take.Document.Length--;
                            for (int i = 0; i < 4; i++) { take.Poll(500); take.Say(said + " and then we went home early".Substring(0, 9 + 5 * i), ""); }
                        }
                        else
                        {
                            take.Quiet(1300);
                            if (how == "one uncertain word") take.Say(said, "and");
                            if (how == "one settled word") take.Say(said + " and", "");
                            if (how == "two uncertain words") take.Say(said, "and then");
                            if (how == "Ctrl+C") take.Key(0x43, AwayHarness.Ctrl);
                            moves = how == "one settled word" || how == "two uncertain words";
                        }
                        for (int i = 0; i < 3; i++) take.Poll(400);
                        Check(take.CaretMoves == (moves ? 1 : 0), name + (moves ? "the caret goes back" : "the caret stays") + " (" + take.CaretMoves + ")");
                    }
                }
                // A slow box or a key held at the wrong moment uses up no try.
                foreach (string how in new[] { "timeout", "modifier", "modifier before Ctrl+End" })
                {
                    using (AwayHarness take = EditTake(tier, "", how == "modifier before Ctrl+End" ? "" : " Regards"))
                    {
                        string name = tier + ", three times " + how + ": ";
                        Func<string, Func<string, string, bool>, Func<bool>, CaretMove> real = UiaPasswordCheck.CaretMoveOverride;
                        int timeouts = how == "timeout" ? 3 : 0;
                        UiaPasswordCheck.CaretMoveOverride = delegate(string after, Func<string, string, bool> isPlace, Func<bool> mayMove)
                        {
                            return timeouts-- > 0 ? CaretMove.Timeout : real(after, isPlace, mayMove);
                        };
                        if (how != "timeout") take.BeforeMove = delegate { take.Modifier = take.CaretMoves <= 3; };
                        Speak(take, said);
                        take.Click(FakeTarget, true);
                        take.PlaceCaret(20);
                        SpeakAgain(take, said + " and then");
                        for (int i = 0; i < 8; i++) { take.Modifier = false; take.Poll(400); }
                        if (!take.Paused) { take.Drain(); take.TypeQueued(); }
                        Check(take.Text == said + " and then", name + "then it goes back (" + take.Text + "|" + take.After + ")");
                    }
                }
                // Going back into the text right after a return: never again in this take.
                foreach (string back in new[] { "click", "arrow", "Home", "Backspace", "letter", "Enter", "Ctrl+C", "letter later" })
                {
                    using (AwayHarness take = EditTake(tier, "", " Regards"))
                    {
                        string name = tier + ", " + back + " after the return: ";
                        Speak(take, said);
                        take.Click(FakeTarget, true);
                        take.PlaceCaret(20);
                        SpeakAgain(take, said + " and then");
                        take.Poll(400);
                        take.Drain();
                        Check(take.CaretMoves == 1 && !take.Paused, name + "returned");
                        take.Now += back == "letter later" ? 3100 : 1000;
                        if (back == "click") take.Click(FakeTarget, true);
                        else if (back == "Ctrl+C") take.Key(0x43, AwayHarness.Ctrl);
                        else take.Key(back == "arrow" ? LeftKey : back == "Home" ? HomeKey : back == "Backspace" ? Back : back == "Enter" ? Enter : 0x41);
                        take.PlaceCaret(10);
                        SpeakAgain(take, said + " and then we went");
                        take.Poll(400);
                        bool again = back == "Enter" || back == "Ctrl+C" || back == "letter later";
                        Check(take.CaretMoves == (again ? 2 : 1), name + (again ? "that is no going back" : "the caret is left alone") + " (" + take.CaretMoves + ")");
                        take.Poll(1600);
                        string end = Final(take, said + " and then we went home.");
                        Check(again == (end.IndexOf(">>", StringComparison.Ordinal) < 0), name + "also at the end [" + end + "]");
                    }
                }
                // The caret stands in its place: nothing to move.
                using (AwayHarness take = EditTake(tier, "", " Regards"))
                {
                    Speak(take, said);
                    take.Click(FakeTarget, true);
                    SpeakAgain(take, said + " and then");
                    take.Drain();
                    take.TypeQueued();
                    Check(!take.Paused && take.CaretMoves == 0 && take.Text == said + " and then", tier + ": a caret in its place is left alone");
                }
            }
        }

        // Stopped with the caret elsewhere: one try for the missing words, and any doubt leaves the box alone.
        private static void CaretGoesBackAtTheEnd()
        {
            const string said = "we walked to the old harbour this morning";
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string after in new[] { "", " Regards" })
                {
                    foreach (string how in new[] { "click", "edit", "edit before an older edit", "shortcut still held", "only a full stop", "nothing missing", "selection", "other box", "other window", "key just before", "key meanwhile", "key after it", "modifier stays", "select does nothing", "stopped live typing", "15 minutes" })
                    {
                        using (AwayHarness take = EditTake(tier, "", after))
                        {
                            string name = tier + ", " + how + ", '" + after + "': ", text = said;
                            Speak(take, said);
                            string spoken = said;
                            if (how == "edit before an older edit")
                            {
                                PressAndWait(take, Back);
                                take.Edit("we walked to the old harbour this ");
                                PressAndWait(take, Back);
                                spoken = said + " and then we went to the market";
                                Speak(take, spoken);
                                text = take.Text;
                                Check(!take.Paused && text == "we walked to the old harbour this and then we went to the market", name + "sealed (" + text + ")");
                                take.Quiet(3000);
                            }
                            take.Click(FakeTarget, true);
                            take.PlaceCaret(20);
                            if (how.StartsWith("edit", StringComparison.Ordinal))
                            {
                                take.Key(Back);
                                take.Document.Length -= 4;
                                text = text.Remove(16, 4);
                            }
                            take.Poll(how == "key just before" ? 1300 : 1600);
                            if (how == "selection") take.Selection = true;
                            if (how == "other box") take.EditorId = "42.9";
                            if (how == "other window") take.Foreground = AwayHarness.Other;
                            if (how == "key meanwhile") take.BeforeMove = delegate { InvokeHookKeyboardForWiring(take.Hook, Back); };
                            if (how == "key after it") take.Select = delegate { InvokeHookKeyboardForWiring(take.Hook, Back); return true; };
                            if (how == "select does nothing") take.Select = delegate { return false; };
                            if (how == "stopped live typing") Set(take.App, "_liveTypingDiverged", true);
                            if (how == "15 minutes") Set(take.App, "_queuedByCap", true);
                            int looks = 0;
                            if (how == "shortcut still held") UnicodeTextInjector.ModifierHeldOverride = delegate { return ++looks < 5; };
                            if (how == "modifier stays") take.Modifier = true;
                            string box = take.Text + take.After;
                            int caret = take.Text.Length, sent = take.Sent.Count;
                            string final = how == "nothing missing" ? spoken : how == "only a full stop" ? spoken + "." : spoken + " and then home.";
                            string end = Final(take, final);
                            if (how == "click" || how.StartsWith("edit", StringComparison.Ordinal) || how == "shortcut still held")
                            {
                                Check(take.CaretMoves == 1 && end == text + " and then home." && take.After == after, name + "the words are typed at the end [" + end + "|" + take.After + "]");
                                Check(take.Log.IndexOf(", at the end)", StringComparison.Ordinal) > 0, name + "and logged");
                                continue;
                            }
                            Check(take.Text + take.After == box && take.Sent.Count == sent, name + "nothing is typed [" + end + "]");
                            if (how != "key after it") Check(take.Text.Length == caret, name + "and the caret stays");
                            Check((end.IndexOf(">>", StringComparison.Ordinal) > 0) == (final.Length > said.Length + 1), name + "the missing words are offered [" + end + "]");
                            bool tried = how == "key meanwhile" || how == "key after it" || how == "modifier stays" || how == "select does nothing";
                            Check(take.CaretMoves == (tried ? 1 : 0), name + "tries (" + take.CaretMoves + ")");
                        }
                    }
                }
            }
        }

        private static void BoxThatHidesItsText()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string box in new[] { "hidden", "slow to show", "good" })
                {
                    using (AwayHarness take = EditTake(tier, box == "hidden" ? "T" : "", box == "hidden" ? "he editor" : ""))
                    {
                        string name = tier + ", " + box + ": ";
                        Set(take.App, "_liveWordsSeen", false);
                        Set(take.App, "_liveTextAfterReadsLeft", 3);
                        Speak(take, "hello big");
                        string typed = take.Text;
                        for (int read = 1; read <= 3; read++)
                        {
                            take.Edit(box == "hidden" ? "T" : box == "slow to show" && read < 3 ? "hel" : typed);
                            take.Poll(2000);
                            take.Poll(400);
                            if (box == "good" && read > 1) break;
                            WaitForTailReads(take, read);
                            Check(box != "hidden" || read == 3 || Get<string>(take.App, "_liveTextAfterCaret") != null, name + "only the last look decides");
                        }
                        Check(Get<string>(take.App, "_liveTextAfterCaret") == (box == "hidden" ? null : ""), name + "trusted only with the typed words in sight");
                        Check(take.Flag("_liveWordsSeen") == (box != "hidden"), name + "and remembered");
                        Check((take.Log.IndexOf("reason=WordsNotReadable", StringComparison.Ordinal) > 0) == (box == "hidden"), name + "and logged");
                        if (box != "hidden")
                        {
                            Call(take.App, "ClearLiveTakeState");
                            Check(!take.Flag("_liveWordsSeen"), name + "but only for this take");
                            continue;
                        }
                        take.Key(Back);
                        Check(take.Flag("_liveTypingDiverged"), name + "a key ends live typing as in any box that cannot be read");
                    }
                }
                // A key before that look: the read after the edit must show the typed words itself.
                foreach (string box in new[] { "T", "We went to the big " })
                {
                    using (AwayHarness take = EditTake(tier, box == "T" ? "T" : "", box == "T" ? "he editor" : ""))
                    {
                        Set(take.App, "_liveWordsSeen", false);
                        Speak(take, "We went to the big ship");
                        take.Edit(box);
                        PressAndWait(take, Back);
                        Speak(take, "We went to the big ship and then");
                        Check(take.Text == (box == "T" ? "T" : "We went to the big and then"), tier + ": an early key in a box that reads \"" + box + "\" (" + take.Text + ")");
                        if (box == "T") continue;
                        take.Edit("We went to the big and ");
                        PressAndWait(take, Back);
                        Speak(take, "We went to the big ship and then home");
                        Check(take.Text == "We went to the big and home", tier + ": and a second edit soon after (" + take.Text + ")");
                    }
                }
                // A word or two that stand in the middle of the text could be anybody's.
                using (AwayHarness take = EditTake(tier))
                {
                    Set(take.App, "_liveWordsSeen", false);
                    Set(take.App, "_liveTextAfterReadsLeft", 1);
                    Speak(take, "go");
                    take.Edit("they go there");
                    take.Poll(30);
                    take.Poll(400);
                    WaitForTailReads(take, 1);
                    Check(!take.Flag("_liveWordsSeen"), tier + ": a short word elsewhere proves nothing");
                }
                // Started empty, with the label showing: that is not an emptied box either.
                using (AwayHarness take = EditTake(tier, "", "The editor"))
                {
                    Set(take.App, "_liveWordsSeen", false);
                    Set(take.App, "_liveEmptyTextAfter", "The editor");
                    Speak(take, "We went to the big ship");
                    take.Edit("", "The editor");
                    PressAndWait(take, Enter);
                    Check(take.Paused, tier + ": a label alone proves no sent message");
                }
            }
        }

        private static void WaitForTailReads(AwayHarness take, int reads)
        {
            for (int i = 0; i < 400 && take.TailReads < reads; i++) Thread.Sleep(5);
            Check(take.TailReads == reads, "the background read came (" + take.TailReads + ")");
            for (int i = 0; i < 10; i++) { Thread.Sleep(5); Application.DoEvents(); }
        }

        // Typing without edits reads nothing new, and nothing about an edit reaches the log.
        private static void EditFollowingCostsAndPrivacy()
        {
            using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
            {
                take.After = "secretafter";
                Set(take.App, "_liveTextAfterCaret", "secretafter");
                Set(take.App, "_liveTextAfterReadsLeft", 3); // as at a real take start
                for (int i = 1; i <= 8; i++)
                {
                    Speak(take, String.Join(" ", "alpha bravo charlie delta echo foxtrot golf hotel".Split(' '), 0, i));
                    take.Poll(400);
                    if (i == 2) WaitForTailReads(take, 1);
                }
                Check(take.TailReads == 1, "typing without edits reads the box once, in the background (got " + take.TailReads + ")");
                Speak(take, "alpha bravo charlie delta echo foxtrot golf", "hotels");
                take.Edit("alpha bravo charlie delta echo foxtrot ");
                PressAndWait(take, Back);
                Check(!take.Paused, "the edit is followed");
                string log = take.Log;
                foreach (string secret in new[] { "alpha", "foxtrot", "secretafter", "421.7" })
                    Check(log.IndexOf(secret, StringComparison.Ordinal) < 0, "the log holds no text, context or id");
                Check(UiaPasswordCheck.TryReadTailBeforeCaret(FakeTarget, FakeFocus, 32, 60, false).TextAfter == null, "ordinary reads do not ask for the text after the caret");
                Check(UiaPasswordCheck.TryReadTailBeforeCaret(FakeTarget, FakeFocus, 32, 60, false, true).TextAfter == "secretafter", "a read for an edit does");
                take.PasswordTail = true;
                Check(UiaPasswordCheck.TryReadTailBeforeCaret(FakeTarget, FakeFocus, 32, 60, false, true).TextAfter == null, "never from a password box");
                Call(take.App, "ClearLiveTakeState");
                Check(Get<string>(take.App, "_liveSealedRaw") == "" && Get<string>(take.App, "_liveTextAfterCaret") == null
                    && Get<string>(take.App, "_liveLastRawCommitted") == "" && Get<string>(take.App, "_liveTypedRaw") == "", "the take's text is forgotten at its end");
            }
        }

        // The whole take stays in Recent and the statistics; "Paste last" gives only what came after the edit.
        private static void EditedTakeKeepsWholeTranscript()
        {
            string historyPath = Path.Combine(Path.GetTempPath(), "murmur-edit-" + Guid.NewGuid().ToString("N") + ".dat");
            using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
            using (Murmur.App.Audio.MicLevelMeter mic = new Murmur.App.Audio.MicLevelMeter(new Murmur.App.Audio.TakeAudioBuffer()))
            {
                foreach (string state in new[] { "nothing since", "more since", "not found" })
                {
                    foreach (bool keepHistory in new[] { true, false })
                    {
                        using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified))
                        {
                            Set(take.App, "_overlay", overlay);
                            Set(take.App, "_mic", mic);
                            Set(take.App, "_takeAudio", new Murmur.App.Audio.TakeAudioBuffer());
                            Set(take.App, "_clipboardRestore", new ClipboardRestore());
                            Set(take.App, "_cachedChunkLock", new object());
                            Set(take.App, "_textRulesPath", historyPath + ".json");
                            Set(take.App, "_historyPath", historyPath);
                            Get<AppSettings>(take.App, "_settings").KeepHistory = keepHistory;
                            Get<AppSettings>(take.App, "_settings").AutoLearnCorrections = false;
                            Speak(take, "We went to the big ship");
                            take.Edit("We went to the big ");
                            PressAndWait(take, Back);
                            string whole = state == "nothing since" ? "We went to the big ship." : state == "more since" ? "We went to the big ship and then" : "Something else entirely was said here.";
                            if (state == "more since") Speak(take, "We went to the big ship and then");
                            string box = take.Text;
                            Set(take.App, "_stopping", true);
                            Call(take.App, "DeliverTake", 5, whole);
                            Check(take.Text == box && Get<int>(take.App, "_takeId") == 0, state + ": the take ends and the box stays");
                            string notice = Get<string>(take.App, "_lastResultNotice");
                            Check((notice == null) == (state != "not found"), state + ": notice (" + notice + ")");
                            string kept = keepHistory ? ((TranscriptHistory)Call(take.App, "EnsureHistory")).Items[0].Text : Get<string>(take.App, "_lastTranscript");
                            Check(kept == whole, state + ": the whole take is kept (" + kept + ")");
                            string paste = (string)Call(take.App, "PasteLastText");
                            Check(paste == (state == "more since" ? "and then" : whole), state + ": Paste last gives the rest, or the whole take when there is none (" + paste + ")");
                            Set(take.App, "_lastTakeWhole", null); // the next ordinary take
                            Check((string)Call(take.App, "PasteLastText") == whole, "an ordinary take is pasted whole");
                        }
                    }
                }
            }
            foreach (string file in new[] { historyPath, historyPath + ".json" }) try { File.Delete(file); } catch (IOException) { }
        }

        private static readonly string LongTake = "We begin with "
            + String.Join(" ", Array.ConvertAll(new int[20], delegate { return "alpha and bravo and charlie and delta"; })) + " so this is the end";

        // Ends the take through the real delivery. Clipboard, SendInput and windows are replaced; automatic
        // paste is off, so everything that is not typed ends up in Copied.
        private static void Deliver(AwayHarness take, Murmur.App.Ui.OverlayWindow overlay, Murmur.App.Audio.MicLevelMeter mic, string raw,
            int partialPatch, bool keyDuringPatch)
        {
            Set(take.App, "_overlay", overlay);
            Set(take.App, "_mic", mic);
            Set(take.App, "_takeAudio", new Murmur.App.Audio.TakeAudioBuffer());
            Set(take.App, "_clipboardRestore", new ClipboardRestore());
            Set(take.App, "_cachedChunkLock", new object());
            Set(take.App, "_textRulesPath", Path.Combine(Path.GetTempPath(), "murmur-no-rules.json"));
            AppSettings settings = Get<AppSettings>(take.App, "_settings");
            settings.KeepHistory = settings.AutoLearnCorrections = settings.AutoPaste = false;
            UiaPasswordCheck.ProbeOverride = delegate { return PasswordCheckResult.NotPassword; };
            UnicodeTextInjector.SendInputOverride = delegate(int count)
            {
                object pending = Get<object>(take.App, "_pendingLivePatch");
                ReconcilePlan plan = (ReconcilePlan)pending.GetType().GetField("Plan").GetValue(pending);
                int sent = partialPatch >= 0 ? Math.Min(partialPatch, count) : count;
                take.Land(plan.Backspaces, plan.TypeText, sent);
                return (uint)sent;
            };
            try
            {
                Copied.Clear();
                take.Modifier = keyDuringPatch;
                Call(take.App, "DeliverTake", 5, raw);
                if (keyDuringPatch) InvokeHookKeyboardForWiring(take.Hook, 0x41);
                for (int i = 0; i < 400 && Get<Timer>(take.App, "_livePatchTimer") != null; i++) { Application.DoEvents(); Thread.Sleep(5); }
                Check(Get<Timer>(take.App, "_livePatchTimer") == null && Get<int>(take.App, "_takeId") == 0, "the take has ended");
            }
            finally
            {
                UiaPasswordCheck.ProbeOverride = null;
                UnicodeTextInjector.SendInputOverride = null;
            }
        }

        // Whatever ends a take: what is in the box plus what the clipboard holds is the dictation, with no
        // word twice and none lost, and nothing is copied when nothing is missing.
        private static void EveryEndingKeepsTheTextOnce()
        {
            const string said = "I walked to the old harbour this morning and watched the boats come in while the sun was still low over the water";
            const string rest = " and then we had breakfast near the market.";
            string longRest = " " + LongRest + ".";
            // name | typed live | final transcript | what is missing
            string[][] texts = {
                new[] { "plain", said, said + rest, rest },
                new[] { "long rest", said, said + longRest, longRest },
                new[] { "early words differ", said, said.Replace("harbour", "harbor").Replace("watched", "saw") + rest, rest },
                new[] { "a word near the end differs", said, said.Replace("low over", "low above") + longRest, longRest },
                new[] { "the last word grows", said + " and then we had break", said + rest, "fast near the market." },
                new[] { "long take", LongTake, LongTake.Replace("We begin with", "He begins by") + rest, rest },
                new[] { "a word more", said, said.Replace("this morning", "early in the morning") + rest, rest },
                new[] { "nothing missing", said, said + ".", "." },
                new[] { "stop held back", said, said + ".", "." },
                new[] { "stop held back, more said", said, said + "." + " Then we had breakfast.", ". Then we had breakfast." },
                new[] { "nothing missing, early words differ", said, said.Replace("harbour", "harbor") + ".", "." },
            };
            string[] endings = { "clean", "caret moved", "away", "away and back elsewhere", "words lost while leaving", "another box", "click elsewhere after key-up", "arrow after key-up",
                "key after key-up, caret at the end", "slow box", "silent box", "unreadable box", "unreadable box, click elsewhere after key-up", "key in an unreadable box", "click in an unreadable box", "partial insert", "partial final patch", "key during the final patch" };
            using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
            using (Murmur.App.Audio.MicLevelMeter mic = new Murmur.App.Audio.MicLevelMeter(new Murmur.App.Audio.TakeAudioBuffer()))
            {
                foreach (LiveTargetTier tier in Tiers)
                {
                    foreach (string ending in endings)
                    {
                        foreach (string[] text in texts)
                        {
                            string typed = text[1], final = text[2], missing = text[3], name = tier + ", " + ending + ", " + text[0] + ": ";
                            bool unreadable = ending.IndexOf("unreadable", StringComparison.Ordinal) >= 0;
                            if (tier == LiveTargetTier.TierA_Verified && unreadable) continue;
                            using (AwayHarness take = EditTake(tier))
                            {
                                if (unreadable)
                                {
                                    Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Custom", null));
                                    Set(take.App, "_liveTextAfterCaret", null);
                                    UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(false, false, "", false); };
                                }
                                Speak(take, typed + (text[0].StartsWith("stop held back", StringComparison.Ordinal) ? "." : ""));
                                Check(take.Text == typed, name + "typed live (" + take.Text + ")");
                                if (ending == "partial insert")
                                {
                                    take.PartialInputs = 5; // " an"
                                    Speak(take, typed + " and more");
                                    Check(take.Text == typed + " an" && take.Recorded == take.Text, name + "the record holds what landed");
                                    if (!missing.StartsWith(" and", StringComparison.Ordinal)) continue;
                                }
                                if (ending == "caret moved") { take.Click(FakeTarget, true); Split(take); }
                                if (ending.StartsWith("away", StringComparison.Ordinal)) take.Leave();
                                if (ending == "words lost while leaving")
                                {
                                    take.Leave();
                                    take.Edit(typed.Substring(0, typed.Length - 10));
                                    take.Foreground = FakeTarget;
                                }
                                if (ending == "away and back elsewhere") { take.Foreground = FakeTarget; Split(take); }
                                if (ending == "another box") { take.Leave(); take.Foreground = FakeTarget; take.EditorId = "42.9"; }
                                Set(take.App, "_stopping", true);
                                typeof(TrayApp).GetMethod("StopLocalLivePreviewForFinal", Private, null, Type.EmptyTypes, null).Invoke(take.App, null);
                                if (ending.EndsWith("click elsewhere after key-up", StringComparison.Ordinal)) take.Click(AwayHarness.Other, false);
                                if (ending == "arrow after key-up") { take.Key(LeftKey); Split(take); }
                                if (ending == "key after key-up, caret at the end") { take.Key(LeftKey); take.Key(0x27); }
                                if (ending == "slow box") take.SlowReads = 1;
                                if (ending == "silent box") take.TailTimesOut = true;
                                if (ending == "key in an unreadable box") take.Key(LeftKey);
                                if (ending == "click in an unreadable box") take.Click(FakeTarget, true);
                                bool edited = ending == "arrow after key-up" || ending == "key in an unreadable box";
                                // After an edit half a word is rather dropped than brought back.
                                if (edited && text[0] == "the last word grows") missing = " near the market.";
                                // And the stop before it belongs to the text the user has edited, or perhaps has.
                                if ((edited || ending == "click in an unreadable box" || ending == "unreadable box, click elsewhere after key-up") && text[0] == "stop held back, more said") missing = " Then we had breakfast.";
                                string box = take.Text + take.After;

                                Deliver(take, overlay, mic, final, ending == "partial final patch" ? 5 : -1, ending == "key during the final patch");
                                string copied = Copied.Count == 0 ? "" : Copied[Copied.Count - 1];
                                string all = take.Text + take.After + copied;
                                string whole = typed + missing;
                                if (copied == "" && missing == ".") all = all.TrimEnd('.') + ".";
                                if (ending == "words lost while leaving")
                                {
                                    // They are typed again in the final wording, and with them perhaps what is near them.
                                    if (text[0] == "a word near the end differs") whole = typed.Substring(0, typed.Length - 10) + " above the water" + missing;
                                    if (all == final) { whole = all; box = ""; }
                                }
                                Check(all == whole, name + "box and clipboard hold it once (" + take.Text + take.After + ">>" + copied + ")");
                                Check((take.Text + take.After).StartsWith(box, StringComparison.Ordinal), name + "what was typed stays");
                                Check(Copied.Count <= 1 && (missing != "." || Copied.Count == 0), name + "nothing is copied when nothing is missing");
                                string notice = Get<string>(take.App, "_lastResultNotice");
                                // The paste of a long rest goes as far as the real clipboard's guard, and no further.
                                bool pasted = copied.Length > 160 && notice == LiveTypingMessages.ClipboardChanged;
                                Check(pasted || notice == (copied == "" ? null : MissingCopied), name + "and the message fits (" + notice + ")");
                                bool untouched = ending == "clean" || ending == "slow box" || ending == "key after key-up, caret at the end" || ending == "click elsewhere after key-up" || ending == "unreadable box" || ending == "partial insert";
                                Check(!untouched || copied.Length == 0 || pasted, name + "a caret behind the text needs no clipboard");
                                string paste = (string)Call(take.App, "PasteLastText");
                                Check(paste == (copied != "" ? copied : Get<string>(take.App, "_lastTranscript")), name + "Paste last (" + paste + ")");
                                Check(Get<string>(take.App, "_lastTranscript") == final, name + "the whole take is kept");
                                string log = take.Log;
                                Check(log.IndexOf("harbo", StringComparison.Ordinal) < 0 && log.IndexOf("market", StringComparison.Ordinal) < 0, name + "no text in the log");
                                Check(copied == "" || log.IndexOf("Live typing fallback (reason=", StringComparison.Ordinal) > 0 || log.IndexOf("remainder", StringComparison.Ordinal) > 0, name + "the log says why");
                            }
                        }
                    }
                }
                // A box that cannot be read gets no backspaces: another last word stays beside the typed one, a
                // respelled one ("hour", "our") as it was typed.
                foreach (string typed in new[] { said + " long", said + " hour", said + "." })
                {
                    using (AwayHarness take = EditTake(LiveTargetTier.TierB_Guarded))
                    {
                        UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(false, false, "", false); };
                        Speak(take, typed);
                        Deliver(take, overlay, mic, said + " our walk.", -1, false);
                        Check(take.Text == typed.TrimEnd('.') + (typed.EndsWith("hour", StringComparison.Ordinal) ? " walk." : " our walk.") && Copied.Count == 0, "the rest is added without a backspace (" + take.Text + ">>" + String.Join("|", Copied.ToArray()) + ")");
                    }
                }
                // Only when the words cannot be found: everything, and the message says so.
                using (AwayHarness take = EditTake(LiveTargetTier.TierB_Guarded))
                {
                    Speak(take, "six quite different words were said in this take");
                    take.Click(FakeTarget, true);
                    Split(take);
                    Deliver(take, overlay, mic, "Nothing of the kind is in the final text at all.", -1, false);
                    Check(Copied.Count == 1 && Copied[0] == "Nothing of the kind is in the final text at all."
                        && Get<string>(take.App, "_lastResultNotice") == LiveTypingMessages.WholeTextCopied, "an unfound cut copies everything and says so");
                    Check(take.Log.IndexOf("cut=NotFound", StringComparison.Ordinal) > 0, "and logs it");
                }
                // The log says "Confirmed" only for a caret that was really read there.
                foreach (string how in new[] { "away", "focus lost", "other place" })
                {
                    using (AwayHarness take = EditTake(LiveTargetTier.TierA_Verified, "", " The end."))
                    {
                        Speak(take, "We went to the big ship");
                        if (how == "away") { take.Leave(); Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Edit", null)); Set(take.App, "_liveTargetTier", LiveTargetTier.TierC_CommittedOnly); }
                        if (how == "focus lost") Set(take.App, "_liveTypingFocusLost", true);
                        if (how == "other place") { take.Click(FakeTarget, true); take.Edit("We went ", "to the big ship The end."); }
                        Final(take, "We went to the big ship and then home.");
                        string caret = Get<string>(take.App, "_liveCaretProblem");
                        Check(caret == (how == "other place" ? "OtherText" : "NotChecked"), how + ": the log does not claim a confirmed caret (" + caret + ")");
                    }
                }
            }
        }

        // The caret has moved into the middle of what stands before it.
        private static void Split(AwayHarness take)
        {
            string text = take.Text;
            take.Edit(text.Substring(0, text.Length - 9), text.Substring(text.Length - 9) + take.After);
        }

        private static AwayHarness RulesTake(LiveTargetTier tier, bool speculative, bool voiceCommands = false)
        {
            AwayHarness take = new AwayHarness(tier, speculative, true);
            TextRules rules = new TextRules { UseVoiceCommands = voiceCommands };
            Set(take.App, "_liveCommandGuard", new LiveTypingCommandGuard(rules));
            Set(take.App, "_textPipeline", new TextPipeline(rules));
            return take;
        }

        // The three ways live typing writes: verified, guarded, and committed words only.
        private static readonly LiveTargetTier[] Tiers = { LiveTargetTier.TierA_Verified, LiveTargetTier.TierB_Guarded, LiveTargetTier.TierC_CommittedOnly };

        // Words of commands and corrections inside ordinary speech never end live typing.
        private static void CommandWordsInSpeechKeepTyping()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string said in new[] { "Please send the file to Ann today", "We need a new line of products here", "I am sorry, I was late again",
                    "I mean, it works for me now", "It is this, actually, that one there", "Send the report to Bob at noon" })
                {
                    using (AwayHarness take = RulesTake(tier, tier != LiveTargetTier.TierC_CommittedOnly, true))
                    {
                        string[] words = said.Split(' ');
                        // One word at a time, each first tentative and then committed.
                        for (int i = 0; i <= words.Length; i++)
                        {
                            take.Say(String.Join(" ", words, 0, i), i < words.Length ? words[i] : "");
                            take.TypeQueued();
                        }
                        Check(!take.Flag("_liveTypingPausedForCommand") && take.Flag("_liveTypingEligible") && take.Text == said,
                            tier + ": ordinary speech goes on [" + said + "] got [" + take.Text + "]");
                    }
                }

                // A real command is never shown and waits for the final pass once it cannot change any more.
                using (AwayHarness take = RulesTake(tier, tier != LiveTargetTier.TierC_CommittedOnly, true))
                {
                    take.Say("Buy milk.", "");
                    take.TypeQueued();
                    take.Say("Buy milk. New", "");
                    take.Say("Buy milk. New", "line.");
                    take.TypeQueued();
                    Check(take.Text == "Buy milk" && !take.Flag("_liveTypingPausedForCommand"), tier + ": a possible command is held back (" + take.Text + ")");
                    take.Say("Buy milk. New line", "");
                    take.Say("Buy milk. New line", "of");
                    take.Say("Buy milk. New line of shoes", "");
                    take.TypeQueued();
                    Check(take.Text == "Buy milk. New line of shoes", tier + ": and typed when it was none (" + take.Text + ")");
                    take.Say("Buy milk. New line of shoes. New line.", "");
                    Check(take.Flag("_liveTypingPausedForCommand") && !take.Text.EndsWith("line.", StringComparison.Ordinal), tier + ": a certain command waits for the final pass");
                }
                // "Send" alone is a command only at the end of the take.
                using (AwayHarness take = RulesTake(tier, tier != LiveTargetTier.TierC_CommittedOnly, true))
                {
                    take.Say("It is ready.", "");
                    take.TypeQueued();
                    take.Say("It is ready. Send.", "");
                    take.TypeQueued();
                    Check(take.Text == "It is ready" && !take.Flag("_liveTypingPausedForCommand"), tier + ": a closing Send is held back");
                    take.Say("It is ready. Send. Then we go", "");
                    take.TypeQueued();
                    Check(take.Text.StartsWith("It is ready. Send", StringComparison.Ordinal) && take.Text.EndsWith("we go", StringComparison.Ordinal), tier + ": and typed when more follows (" + take.Text + ")");
                }
            }
        }

        // "Tuesday, sorry, Wednesday": typed corrected where committed words may be replaced, and left
        // to the final pass everywhere else, without a wrong word or a prefix break.
        private static void SpokenCorrectionsTypeCorrected()
        {
            foreach (bool seam in new[] { false, true })
            {
                using (AwayHarness take = RulesTake(LiveTargetTier.TierA_Verified, true, true))
                {
                    take.Say("Meet on Tuesday", "");
                    if (seam) take.Say("Meet on Tuesday", ", sorry, Wednesday");
                    take.Say("Meet on Tuesday, sorry, Wednesday", "");
                    take.Say("Meet on Tuesday, sorry, Wednesday at three", "o'clock");
                    Check(take.Text == "Meet on Wednesday at three o'clock" && take.Recorded == take.Text, "a verified editor gets the corrected word (" + take.Text + ")");
                }
            }
            using (AwayHarness take = RulesTake(LiveTargetTier.TierB_Guarded, true, true))
            {
                take.Say("Meet on", "Tuesday");
                take.Say("Meet on", "Tuesday, sorry, Wednesday");
                Check(take.Text == "Meet on Wednesday", "a guarded editor gets a tentative correction (" + take.Text + ")");
            }
            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierB_Guarded, LiveTargetTier.TierC_CommittedOnly })
            {
                using (AwayHarness take = RulesTake(tier, tier == LiveTargetTier.TierB_Guarded, true))
                {
                    take.Say("Meet on Tuesday", "");
                    take.TypeQueued();
                    take.Say("Meet on Tuesday", ", sorry, Wednesday");
                    Check(take.Text == "Meet on Tuesday" && !take.Flag("_liveTypingPausedForCommand"), tier + ": a correction of committed words is held back");
                    take.Say("Meet on Tuesday, sorry, Wednesday at three", "");
                    take.TypeQueued();
                    Check(take.Text == "Meet on Tuesday" && take.Flag("_liveTypingPausedForCommand") && take.Flag("_liveTypingEligible"),
                        tier + ": and left to the final pass (" + take.Text + ")");
                    ReconcilePlan plan = take.Finish("Meet on Wednesday at three.");
                    Check(plan.Action == ReconcileAction.TailPatch && plan.Backspaces == 7 && plan.TypeText == "Wednesday at three.", tier + ": which replaces the word");
                }
            }
        }

        // The switch is off by default: every command and cue is ordinary speech, live and at the end.
        private static void VoiceCommandsOffTypeEverything()
        {
            foreach (LiveTargetTier tier in Tiers)
            {
                foreach (string said in new[] { "Buy milk. New line. Buy bread.", "Buy milk. New paragraph. Buy bread.", "That was wrong. Scratch that.", "It is ready. Send.",
                    "It is ready. Press enter.", "Scratch that.", "Send.", "I am sorry, I was late.", "Meet on Tuesday, no, Wednesday.", "Meet on Tuesday, sorry, Wednesday at three.", "I mean, actually, it works." })
                {
                    using (AwayHarness take = RulesTake(tier, tier != LiveTargetTier.TierC_CommittedOnly))
                    {
                        string[] words = said.Split(' ');
                        for (int i = 0; i <= words.Length; i++)
                        {
                            take.Say(String.Join(" ", words, 0, i), i < words.Length ? words[i] : "");
                            take.TypeQueued();
                            // Nothing is held back either: a tentative word shows at once.
                            if (tier != LiveTargetTier.TierC_CommittedOnly && i < words.Length)
                                Check(take.Text.TrimEnd(',') == String.Join(" ", words, 0, i + 1).TrimEnd(',', '.'), tier + ": no word waits (" + take.Text + ")");
                        }
                        Check(take.Text + "." == said && !take.Flag("_liveTypingPausedForCommand") && take.Flag("_liveTypingEligible"), tier + ": typed as spoken (" + take.Text + ")");
                        bool enter, lineBreak;
                        string final = Get<TextPipeline>(take.App, "_textPipeline").Apply(said, out enter, out lineBreak);
                        Check(final == said && !enter && !lineBreak && take.Finish(final).TypeText == ".", tier + ": and the final text is the same (" + final + ")");
                    }
                }
            }
        }

        // 7: leaving before the first word. 8: finishing the take while away.
        private static void LeavingEarlyAndStoppingAway()
        {
            using (AwayHarness take = VerifiedTake())
            {
                take.Document.Append("Dear team");
                take.Key(0x09, AwayHarness.Alt);
                take.Leave();
                take.Say("Hello world", "");
                take.Return();
                take.Drain();
                Check(take.Text == "Dear team hello world", "the return recovers the caret context (got " + take.Text + ")");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Document.Append("Dear team");
                Set(take.App, "_takeTextBeforeCaret", "Dear team");
                take.Leave();
                take.Say("Hello world", "");
                take.Document.Append(" and others");
                take.Return();
                Check(take.Paused && take.Sent.Count == 0, "a caret that is not where the take began gets nothing");
                Set(take.App, "_stopping", true);
                Check(!(bool)Call(take.App, "TryDeliverLiveTypedTake", 5, "Hello world", null, false, false),
                    "nothing typed live: the normal delivery runs");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Key(0x41);
                Check(!take.Flag("_liveTypingEligible") && !take.Flag("_liveTypingDiverged"), "an edit before the first word only disables live typing");
            }

            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierA_Verified, LiveTargetTier.TierB_Guarded })
            {
                using (AwayHarness take = new AwayHarness(tier, true))
                {
                    take.Say("hello world", "");
                    take.Key(0x09, AwayHarness.Alt);
                    take.Leave();
                    take.Key(0x41);
                    take.Click(AwayHarness.Other, false);
                    ReconcilePlan plan = take.Finish("Hello world, again");
                    Check(plan.Action == ReconcileAction.FocusLostDeliverRemainder && plan.Backspaces == 0
                        && plan.PasteText.Trim(',', ' ') == "again", tier + ": finishing away delivers only the rest (got " + plan.Action + ")");
                }
            }
            // Leaving after key-up, while the final text is still being decoded.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                Set(take.App, "_stopping", true);
                take.Key(0x09, AwayHarness.Alt);
                take.Foreground = AwayHarness.Other;
                Check(take.Finish("hello world again").Action == ReconcileAction.FocusLostDeliverRemainder, "switching away after key-up is no edit");
            }
            // Back in front a moment before key-up: only a readable caret allows an in-place finish.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Foreground = FakeTarget;
                Check(take.Finish("hello word").Action == ReconcileAction.TailPatch, "a verified caret is patched in place");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Foreground = FakeTarget;
                take.TailTimesOut = true;
                Check(take.Finish("hello world again").Action == ReconcileAction.DivergedClipboardOnly, "an unread caret gets nothing, neither typed nor pasted");
            }
            // Key-up in the middle of a catch-up keeps an exact record.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("one", "");
                take.Leave();
                take.Say("one " + LongRest, "");
                take.Return();
                Check(take.Flag("_liveCatchUpFlushing"), "more than one run is waiting");
                ReconcilePlan plan = take.Finish("one " + LongRest);
                Check(!take.Flag("_liveCatchUpFlushing") && plan.Backspaces == 0 && take.Text + plan.TypeText + plan.PasteText == "one " + LongRest,
                    "key-up ends the catch-up and the final pass adds exactly the rest");
            }
        }

        // The take-start caret probe lands late: it must not undo what the return read already.
        private static void LateCaretProbeKeepsRecoveredContext()
        {
            UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
            {
                return new UiaTextTailResult(false, false, "", false);
            };
            UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { return "Program.cs - Editor"; };
            try
            {
                TrayApp app = NewContextProbeApp(typeof(TrayApp), Private);
                Call(app, "BeginTakeContextSnapshot", 9);
                Set(app, "_takeTextBeforeCaret", "Dear team");
                for (int i = 0; i < 100 && Get<string[]>(app, "_takeContextTerms") == null; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(20);
                }
                Check(Get<string[]>(app, "_takeContextTerms") != null, "the late probe has landed");
                Check(Get<string>(app, "_takeTextBeforeCaret") == "Dear team", "a late probe without a caret keeps the recovered one");
            }
            finally
            {
                UiaPasswordCheck.WindowTitleOverride = null;
                ResetLiveSeams();
            }
        }

        // 9: committed-only typing keeps its place inside a word.
        private static void CommittedOnlyResumesInsideAWord()
        {
            string longWord = new string('a', 40);
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierC_CommittedOnly, false, true))
            {
                take.Say(longWord + " two", "");
                Check(take.Text.Length == LiveTypingPace.MaxRunChars, "the first run ends inside the word");
                take.Leave();
                take.App.SendNextLiveTypeRun(take.Send); // a tick that was already queued
                Check(take.Paused && Get<int>(take.App, "_liveTypeOffset") == LiveTypingPace.MaxRunChars, "a late tick keeps the place in the word");
                take.Say(longWord + " two three, four", "");
                take.Say(longWord + " two three, four " + LongRest, "");
                take.Return();
                take.Drain();
                Check(take.Text == longWord + " two three, four " + LongRest, "no prefix is typed twice and nothing is lost (got " + take.Text + ")");
                Check(take.Sent.Count < 10, "the backlog goes out in long runs (got " + take.Sent.Count + ")");
            }
            // A send that meets the lost window first keeps the queue as well.
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierC_CommittedOnly, false, true))
            {
                take.Say(longWord + " two", "");
                take.FailNextSend = LiveSendResult.FocusLost;
                take.App.SendNextLiveTypeRun(take.Send);
                Check(take.Paused && !take.Flag("_liveTypingFocusLost") && Get<Queue<string>>(take.App, "_liveTypeQueue").Count == 2, "focus loss keeps the queue");
                take.Return(); // silent return: no new words
                take.Drain();
                Check(take.Text == longWord + " two", "a silent return finishes the queue");
            }
            // The combined hypothesis may shorten the committed part ("src" + "/app"); that is no rewrite.
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierC_CommittedOnly, false, true))
            {
                take.Say("open the src", "");
                take.Leave();
                Set(take.App, "_liveLastCleanCommitted", "open the");
                take.Return();
                take.Drain();
                Check(take.Flag("_liveTypingEligible") && take.Text == "open the src", "a split token does not end live typing on return (got " + take.Text + ")");
            }
        }

        // 10: a password field on return refuses everything for the rest of the take.
        private static void PasswordOnReturnRefuses()
        {
            foreach (bool readByTail in new[] { true, false })
            {
                using (AwayHarness take = VerifiedTake())
                {
                    take.Say("hello world", "");
                    take.Leave();
                    take.Say("hello world again", "");
                    bool cacheAllowed = false;
                    if (readByTail) take.PasswordTail = true;
                    else Set(take.App, "_liveCheckTargetOverride", new Func<LiveTypingTarget, bool, bool, LiveSendResult>(
                        delegate(LiveTypingTarget target, bool noModifiers, bool cache) { cacheAllowed |= cache; return LiveSendResult.PasswordField; }));
                    take.Return();
                    Check(!cacheAllowed, "the return check never trusts a cached password answer");
                    Check(take.Flag("_liveTypingPasswordDetected") && take.Flag("_liveTypingFocusLost"), "a password field ends live typing");
                    take.PasswordTail = false;
                    Set(take.App, "_liveCheckTargetOverride", null);
                    take.Return();
                    Check(take.Text == "hello world", "nothing is typed later either");
                    Check(take.Finish("hello world again").Action == ReconcileAction.RefusePassword, "the final text is refused");
                }
            }
        }

        // Remaining preflight rules: input during the check, IME, a closed window, a late rewording.
        private static void ResumePreflightEdges()
        {
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Say("hello world again", "");
                Set(take.App, "_liveCheckTargetOverride", new Func<LiveTypingTarget, bool, bool, LiveSendResult>(delegate
                {
                    InvokeHookKeyboardForWiring(take.Hook, 0x41); // typed while the check waits
                    return LiveSendResult.Sent;
                }));
                take.Return();
                Check(take.Paused && take.Text == "hello world", "input during the check cancels the resume");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Say("hello world again", "");
                ImeState.ProbeOverride = delegate(IntPtr hwnd) { return true; };
                take.Return();
                Check(take.Flag("_liveTypingDiverged") && take.Text == "hello world", "an open composition is never typed into");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                TakeTarget closed = new TakeTarget();
                closed.Window = new IntPtr(0x7FFF0001); // no such window
                Set(take.App, "_takeTarget", closed);
                take.Leave();
                take.Return();
                Check(take.Flag("_liveTypingFocusLost") && !take.Flag("_liveCatchUpFlushing"), "a closed window ends live typing");
            }
            // A reworded tail during the catch-up waits until the editor shows the last run.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("one", "");
                take.Leave();
                take.Say("one " + LongRest, "");
                take.Return();
                string typed = take.Text;
                string reworded = typed.Substring(0, typed.LastIndexOf(' ', typed.Length - 10)) + " different ending";
                take.Say(reworded, "");
                take.TailTimesOut = true;
                Call(take.App, "RunLiveCatchUpStep");
                Check(take.Text == typed && take.Flag("_liveCatchUpFlushing"), "nothing is removed before the caret is read again");
                take.TailTimesOut = false;
                take.Drain();
                Check(take.Text == reworded, "then the rewording is applied (got " + take.Text + ")");
            }
            // A rewording beyond the backspace budget must not strand the take on the clipboard.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("", "alpha beta gamma delta epsilon");
                take.Leave();
                take.Say(LongRest, "");
                Set(take.App, "_liveTargetTier", LiveTargetTier.TierB_Guarded); // smaller budget
                take.Return();
                take.Drain();
                Check(!take.Flag("_liveTypingDiverged") && take.Sent.Count == 1, "an impossible patch is left to the final pass");
            }
            // A stream that failed while away would restart from the middle of the take.
            using (AwayHarness take = VerifiedTake())
            {
                take.Leave();
                take.Say("hello world", "");
                object state = Activator.CreateInstance(typeof(TrayApp).GetNestedType("LiveStreamTakeState", BindingFlags.NonPublic),
                    BindingFlags.Instance | BindingFlags.Public, null, new object[] { 5 }, null);
                Set(take.App, "_liveStreamState", state);
                Call(take.App, "OnStreamPreviewResult", 5, state, 16000, null);
                take.Return();
                Check(!take.Flag("_liveTypingEligible") && take.Sent.Count == 0, "a failed stream leaves the whole take to the final pass");
            }
        }

        // The same window and control are no proof: tabs and panes share both. Without a readable
        // caret the take stays paused, whichever way it was left.
        private static void UnverifiableTargetNeverResumesBlind()
        {
            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierB_Guarded, LiveTargetTier.TierC_CommittedOnly })
            {
                foreach (bool altTab in new[] { true, false })
                {
                    using (AwayHarness take = new AwayHarness(tier, tier == LiveTargetTier.TierB_Guarded))
                    {
                        take.Say("hello world", "");
                        take.TypeQueued();
                        if (altTab) take.Key(0x09, AwayHarness.Alt);
                        take.Leave();
                        take.Say("hello world again and again", "");
                        for (int i = 0; i < 3; i++)
                        {
                            take.Return();
                            for (int tick = 0; tick < 20; tick++) take.Poll(400);
                            Check(take.Paused && take.Text == "hello world" && !take.Flag("_liveTypingDiverged") && !take.Flag("_liveTypingFocusLost"),
                                tier + ": a return that cannot be verified stays paused");
                            take.Leave();
                        }
                        Check(take.TailReads == 0, tier + ": nothing is read from an editor that was never identified");
                        take.Foreground = FakeTarget;
                        ReconcilePlan plan = take.Finish("hello world again and again");
                        Check(plan.Action == ReconcileAction.DivergedClipboardOnly && plan.ClipboardText == " again and again",
                            tier + ": finishing back in the window leaves the rest to copy (got " + plan.Action + ")");
                    }
                }
            }
        }

        // VS Code, Slack: committed-only typing, but the editor id allows the caret check on return.
        private static void CommittedEditorWithIdCatchesUp()
        {
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierC_CommittedOnly, false, true))
            {
                take.Say("hello world", "");
                take.TypeQueued();
                take.Leave();
                take.Say("hello world " + LongRest, "and maybe");
                take.EditorId = "42.9"; // another tab behind the same window handles
                take.Return();
                Check(take.Paused && take.Text == "hello world", "another tab gets nothing");
                take.EditorId = "421.7";
                take.Selection = true;
                take.Poll(400);
                Check(take.Paused && take.Text == "hello world", "a selection is not overwritten");
                take.Selection = false;
                take.Poll(400);
                take.Drain();
                Check(!take.Paused && take.Text == "hello world " + LongRest, "the verified return types the committed text (got " + take.Text + ")");
                foreach (string sent in take.Sent) Check(sent.StartsWith("0|", StringComparison.Ordinal), "committed-only typing never sends a backspace");
            }
            // A click into such an editor is checked as well instead of ending live typing.
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierC_CommittedOnly, false, true))
            {
                take.Say("hello world", "");
                take.TypeQueued();
                take.Click(FakeTarget, true);
                Check(take.Gate.State == LivePauseState.PendingTargetClickVerify && !take.Flag("_liveTypingDiverged"), "a click waits for the caret check");
                take.Say("hello world again", "");
                take.Return();
                take.Drain();
                Check(take.Text == "hello world again", "the unmoved caret resumes");
            }
        }

        // Back in the original window, the rest must never reach Deliver: it would paste at once.
        private static void UnconfirmedCaretGetsNoRemainder()
        {
            foreach (string fault in new[] { "timeout", "editor", "selection", "caret", "check", "check and box" })
            {
                foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierA_Verified, LiveTargetTier.TierC_CommittedOnly })
                {
                    using (AwayHarness take = new AwayHarness(tier, tier == LiveTargetTier.TierA_Verified, true))
                    {
                        take.Say("hello world", "");
                        take.TypeQueued();
                        take.Leave();
                        take.Foreground = FakeTarget;
                        if (fault == "timeout") take.TailTimesOut = true;
                        else if (fault == "editor") take.EditorId = "42.9";
                        else if (fault == "selection") take.Selection = true;
                        else if (fault == "caret") take.Document.Append(" moved");
                        else Set(take.App, "_liveCheckTargetOverride", new Func<LiveTypingTarget, bool, bool, LiveSendResult>(
                            delegate { return LiveSendResult.UiaTimeout; }));
                        if (fault == "check and box") take.TailTimesOut = true;
                        ReconcilePlan plan = take.Finish("hello world again");
                        if (fault == "check")
                        {
                            // The box has shown the typed text and that it takes no password; that is asked again before typing.
                            Check(plan.Action == ReconcileAction.TailPatch && plan.Backspaces == 0 && plan.TypeText == " again", tier + ": the rest is typed (got " + plan.Action + ")");
                            take.PasswordTail = true;
                            Check(take.Finish("hello world again").Action == ReconcileAction.RefusePassword, tier + ": never into a password box");
                            continue;
                        }
                        Check(plan.Action == ReconcileAction.DivergedClipboardOnly && plan.ClipboardText == " again",
                            tier + "/" + fault + ": the rest is left to copy (got " + plan.Action + ")");
                    }
                }
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Leave();
                take.Foreground = FakeTarget;
                take.TailTimesOut = true;
                Check(take.Finish("hello").Action == ReconcileAction.DeliverNormally, "with nothing typed live the normal delivery runs");
            }
        }

        // The remainder of a take finished elsewhere: after the switch back the caret is checked
        // before Ctrl+V. The fake window is never in front, so no paste can really be sent here.
        private static void RemainderPasteChecksTheCaret()
        {
            IntPtr window = FakeTarget;
            using (AwayHarness take = VerifiedTake())
            {
                take.Document.Append("Dear team hello world");
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello world", "421.7") == TrayApp.LiveRemainderCheck.Verified, "caret after the typed text");
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello word", "421.7") == TrayApp.LiveRemainderCheck.Mismatch, "caret after other text");
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello world", "42.9") == TrayApp.LiveRemainderCheck.Mismatch, "another editor");
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, null, "421.7") == TrayApp.LiveRemainderCheck.Unknown, "nothing to compare with");
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "", "421.7") == TrayApp.LiveRemainderCheck.Mismatch, "a box that should still be empty");
                take.Selection = true;
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello world", "421.7") == TrayApp.LiveRemainderCheck.Mismatch, "a selection");
                take.Selection = false;
                take.PasswordTail = true;
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello world", "421.7") == TrayApp.LiveRemainderCheck.Mismatch, "a password field");
                take.PasswordTail = false;
                take.EditorId = null;
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello world", "421.7") == TrayApp.LiveRemainderCheck.Unknown, "an editor without its id");
                take.TailTimesOut = true;
                Check(TrayApp.VerifyLiveRemainderTarget(window, FakeFocus, "hello world", "421.7") == TrayApp.LiveRemainderCheck.Unknown, "a read that timed out");
            }

            const string refused = MissingCopied;
            using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
            {
                foreach (string state in new[] { "verified", "late", "moved", "selection", "timeout", "unchecked", "words lost", "words lost, other editor" })
                {
                    using (AwayHarness take = VerifiedTake())
                    {
                        bool lost = state.StartsWith("words lost", StringComparison.Ordinal);
                        take.Document.Append(state == "moved" ? "hello world moved" : lost ? "hello wo" : "hello world");
                        if (state == "words lost, other editor") take.EditorId = "42.9";
                        take.Selection = state == "selection";
                        take.TailTimesOut = state == "timeout" || state == "late";
                        take.Modifier = state == "verified"; // the stop shortcut's keys are still down
                        Set(take.App, "_takeId", 0);
                        Set(take.App, "_overlay", overlay);
                        Set(take.App, "_clipboardRestore", new ClipboardRestore());
                        AppSettings settings = Get<AppSettings>(take.App, "_settings");
                        settings.AutoPaste = true;
                        settings.KeepHistory = true;
                        PasteDecision decision = new PasteDecision();
                        decision.Route = PasteRoute.Inject;
                        decision.Chord = PasteChord.CtrlV;
                        Call(take.App, "BeginAutoPaste", new AutoPasteTarget(window, 0, Guid.NewGuid()), decision, false, null, null, " again", 5, "421.7",
                            state == "unchecked" ? null : "hello world");
                        if (state == "verified")
                        {
                            Check(take.TailReads == 0 && Get<Timer>(take.App, "_pasteTimer") != null, "the caret is read when the keys are up, not before");
                            take.Modifier = false;
                        }
                        if (state == "late")
                        {
                            Check(take.TailReads == 1 && Get<Timer>(take.App, "_pasteTimer") != null, "an editor that does not answer yet is read again");
                            take.TailTimesOut = false;
                        }
                        int started = Environment.TickCount;
                        while (Get<Timer>(take.App, "_pasteTimer") != null && Environment.TickCount - started < 5000)
                        {
                            Application.DoEvents();
                            Thread.Sleep(5);
                        }
                        string notice = Get<string>(take.App, "_lastResultNotice");
                        bool goesOn = state == "verified" || state == "late" || state == "unchecked";
                        Check(notice != null && (notice == refused) == !goesOn,
                            state + ": the paste " + (goesOn ? "reaches its own guards" : "is refused") + " (got " + notice + ")");
                        Check(goesOn || Copied[Copied.Count - 1] == (state == "words lost" ? "rld again" : " again"), state + ": the missing part is left on the clipboard");
                        Check(Get<int>(take.App, "_pendingDeliveryTakeId") == 0, state + ": the delivery is settled");
                        Check(take.TailReads == (state == "timeout" ? 4 : state == "late" ? 2 : state == "unchecked" ? 0 : 1),
                            state + ": reads are bounded (got " + take.TailReads + ")");
                    }
                }
            }
        }

        private static ForeignInputInfo KeyInfo(long generation, IntPtr foreground)
        {
            return new ForeignInputInfo(ForeignInputKind.Keyboard, 0x41, false, false, false, false, 0, 0, generation, foreground);
        }

        private static void ForeignInputOrderAndGaps()
        {
            // The window recorded by the hook decides, not the one in front when the event is handled.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Foreground = AwayHarness.Other;
                take.Detail(KeyInfo(1, FakeTarget));
                Application.DoEvents();
                Check(take.Flag("_liveTypingDiverged"), "a key routed to the target is an edit although another window is in front now");
            }
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Detail(KeyInfo(1, AwayHarness.Other));
                Application.DoEvents();
                Check(!take.Flag("_liveTypingDiverged") && take.Paused, "a key routed elsewhere is no edit although the target is in front now");
            }
            // Events queued during an earlier take.
            using (AwayHarness take = VerifiedTake())
            {
                for (int i = 0; i < 3; i++) InvokeHookKeyboardForWiring(take.Hook, 0x41);
                Get<AppSettings>(take.App, "_settings").LivePreview = LivePreviewMode.Off; // only the bookkeeping runs
                LiveTypingTarget target = Get<LiveTypingTarget>(take.App, "_liveTarget");
                Call(take.App, "StartLocalLivePreview", 6);
                Check(Get<long>(take.App, "_liveTakeStartForeignGeneration") == 3 && Get<long>(take.App, "_liveLastClassifiedForeignGeneration") == 3,
                    "a take starts after the input seen so far");
                Set(take.App, "_liveTarget", target);
                Set(take.App, "_liveTargetTier", LiveTargetTier.TierA_Verified);
                Set(take.App, "_liveTypingEligible", true);
                Get<StringBuilder>(take.App, "_liveTypedBuilder").Append("hello");
                take.DeliverInput();
                Check(!take.Flag("_liveTypingDiverged") && !take.Paused && take.Flag("_liveTypingEligible"), "input of the previous take changes nothing");
                take.Key(0x41);
                Check(take.Flag("_liveTypingDiverged"), "input of this take still counts");
                Call(take.App, "ClearLiveTakeState");
                Check(Get<long>(take.App, "_liveTakeStartForeignGeneration") == 0 && Get<long>(take.App, "_liveLastClassifiedForeignGeneration") == 0, "reset with the take");
            }
            // More events than the hook's queue holds: the oldest ones are gone, maybe edits.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                for (int i = 0; i < 70; i++) InvokeHookKeyboardForWiring(take.Hook, 0x41);
                take.Foreground = AwayHarness.Other;
                take.DeliverInput();
                Check(take.Paused && take.Flag("_liveCaretUnverified") && !take.Flag("_liveTypingDiverged"), "lost input pauses until the caret is checked");
                take.Say("hello world again", "");
                take.Document.Append("x"); // one of the lost keys went into the target
                take.Return();
                Check(take.Paused && take.Text == "hello worldx", "a caret that moved gets nothing");
                take.Document.Length--;
                take.Poll(400);
                take.Drain();
                Check(take.Text == "hello world again" && Get<long>(take.App, "_liveLastClassifiedForeignGeneration") == take.Hook.ForeignInputGeneration,
                    "a confirmed caret settles the lost input");
                take.Key(0x41);
                Check(take.Flag("_liveTypingDiverged"), "an edit after the resume still ends live typing");
            }
            using (AwayHarness take = new AwayHarness(LiveTargetTier.TierB_Guarded, true))
            {
                take.Say("hello world", "");
                for (int i = 0; i < 70; i++) InvokeHookKeyboardForWiring(take.Hook, 0x41);
                take.Foreground = AwayHarness.Other;
                take.DeliverInput();
                Check(take.Flag("_liveTypingDiverged"), "lost input without a readable caret counts as an edit");
            }
            // An edit in the target still queued when the caret check passes: the document may not
            // have shown it yet, so it ends live typing once it is classified.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Foreground = FakeTarget;
                InvokeHookKeyboardForWiring(take.Hook, 0x41);
                take.Return();
                Check(!take.Paused, "the caret check passes");
                take.DeliverInput();
                Check(take.Flag("_liveTypingDiverged"), "the queued edit is not skipped");
            }
            // Complete input elsewhere is no gap, however much there is.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                for (int i = 0; i < 100; i++) take.Key(0x41);
                Check(!take.Flag("_liveCaretUnverified") && Get<long>(take.App, "_liveLastClassifiedForeignGeneration") == 100, "input while away is counted");
            }
        }

        // The first send loses the window before the caret was read: the caret context stays open, so
        // the read on return still provides the space after the text before the caret.
        private static void InterruptedFirstSendKeepsTheSeparator()
        {
            foreach (bool speculative in new[] { true, false })
            {
                LiveTargetTier tier = speculative ? LiveTargetTier.TierA_Verified : LiveTargetTier.TierC_CommittedOnly;
                using (AwayHarness take = new AwayHarness(tier, speculative, true))
                {
                    take.Document.Append("Dear team");
                    take.FailNextSend = LiveSendResult.FocusLost;
                    take.Say("Hello", "");
                    Check(take.Paused && !take.Flag("_liveCaretContextLocked"), tier + ": a send that typed nothing does not fix the context");
                    take.Return();
                    take.Drain();
                    Check(take.Text == "Dear team hello" && take.Recorded == " hello" && take.Flag("_liveCaretContextLocked"),
                        tier + ": the catch-up keeps the space (got " + take.Text + ")");
                    take.Say("Hello world", "");
                    take.TypeQueued();
                    Check(take.Text == "Dear team hello world" && take.Flag("_liveTypingEligible"), tier + ": later words continue it (got " + take.Text + ")");
                }
                // The take-start read lands between the failed send and the next one.
                foreach (bool newWords in new[] { true, false })
                {
                    if (speculative && !newWords) continue;
                    using (AwayHarness take = new AwayHarness(tier, speculative, true))
                    {
                        take.Document.Append("Dear team");
                        take.FailNextSend = LiveSendResult.ModifierHeld;
                        take.Say("Hello", "");
                        Check(!take.Flag("_liveCaretContextLocked"), tier + ": a held key does not fix the context");
                        Set(take.App, "_takeTextBeforeCaret", "Dear team");
                        if (newWords) take.Say("Hello world", "");
                        take.TypeQueued();
                        Check(take.Text == "Dear team hello" + (newWords ? " world" : "") && take.Flag("_liveTypingEligible"),
                            tier + ": the unsent words take the late context (got " + take.Text + ")");
                    }
                }
            }
        }

        // A resume that is called off at the last look leaves the target and the context as they were.
        private static void RejectedResumeChangesNothing()
        {
            foreach (bool focusMoves in new[] { true, false })
            {
                using (AwayHarness take = VerifiedTake())
                {
                    take.Document.Append("Dear team");
                    LiveTypingTarget unbound = new LiveTypingTarget(FakeTarget, IntPtr.Zero, null, "chrome.exe", "Chrome_WidgetWin_1");
                    Set(take.App, "_liveTarget", unbound);
                    take.Leave();
                    take.Say("Hello", "");
                    Set(take.App, "_liveCheckTargetOverride", new Func<LiveTypingTarget, bool, bool, LiveSendResult>(delegate
                    {
                        if (focusMoves) take.Focus = new IntPtr(333);
                        else InvokeHookKeyboardForWiring(take.Hook, 0x41);
                        return LiveSendResult.Sent;
                    }));
                    take.Return();
                    Check(take.Paused && take.Sent.Count == 0 && take.TailReads == 1, "the last look calls the resume off");
                    Check(Object.ReferenceEquals(Get<LiveTypingTarget>(take.App, "_liveTarget"), unbound) && unbound.FocusHandle == IntPtr.Zero,
                        "the target stays unbound");
                    Check(Get<string>(take.App, "_takeTextBeforeCaret") == null, "the caret context stays unread");
                    Set(take.App, "_liveCheckTargetOverride", null);
                    take.Focus = FakeFocus;
                    take.Poll(400);
                    take.Drain();
                    LiveTypingTarget bound = Get<LiveTypingTarget>(take.App, "_liveTarget");
                    Check(take.Text == "Dear team hello" && bound.FocusHandle == FakeFocus && bound.EditorRuntimeId == "421.7", "the next check binds the editor");
                }
            }
        }

        // UI Automation fails for a while: checking slows down but never ends.
        private static void SlowUiaRecoversWithoutLeaving()
        {
            foreach (LiveTargetTier tier in new[] { LiveTargetTier.TierA_Verified, LiveTargetTier.TierC_CommittedOnly })
            {
                using (AwayHarness take = new AwayHarness(tier, tier == LiveTargetTier.TierA_Verified, true))
                {
                    take.Say("hello world", "");
                    take.TypeQueued();
                    take.Leave();
                    take.Say("hello world again", "");
                    take.TailTimesOut = true;
                    take.TailReads = 0;
                    take.Return();
                    for (int i = 0; i < 100 && take.TailReads < 10; i++) take.Poll(250);
                    Check(take.TailReads == 10 && take.Gate.VerifyAttempts == 10 && take.Paused, tier + ": checks go on after the fast attempts");
                    take.TailTimesOut = false;
                    take.Poll(250);
                    Check(take.Paused && take.TailReads == 10, tier + ": but slowly");
                    take.Poll((int)LivePauseResumeGate.SlowVerifyRetryMs);
                    take.Drain();
                    Check(!take.Paused && take.Text == "hello world again", tier + ": the first answer resumes, without another focus change");
                }
            }
        }

        // The take's gate is gone once the take UI ends, while the hook keeps counting. A final patch
        // after foreign input earlier in the take must still be sent.
        private static void FinalPatchIgnoresSettledForeignInput()
        {
            using (AwayHarness take = VerifiedTake())
            using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
            using (Murmur.App.Audio.MicLevelMeter mic = new Murmur.App.Audio.MicLevelMeter(new Murmur.App.Audio.TakeAudioBuffer()))
            {
                take.Say("hello world", "");
                take.Leave();
                take.Key(0x41);
                take.Return();
                Check(!take.Paused && take.Hook.ForeignInputGeneration > 0, "the take resumed after input elsewhere");
                Set(take.App, "_overlay", overlay);
                Set(take.App, "_mic", mic);
                Set(take.App, "_clipboardRestore", new ClipboardRestore());
                Set(take.App, "_takeAudio", new Murmur.App.Audio.TakeAudioBuffer());
                Get<AppSettings>(take.App, "_settings").KeepHistory = false;
                int inputs = 0;
                UnicodeTextInjector.SendInputOverride = delegate(int count) { inputs += count; return (uint)count; };
                Set(take.App, "_stopping", true);
                Check((bool)Call(take.App, "TryDeliverLiveTypedTake", 5, "hello world again", null, false, false), "the final patch is handled");
                Check(inputs == " again".Length * 2, "the final patch is sent (got " + inputs + " inputs)");
            }
        }

        // A chunk worker from an older run may finish late, but changes nothing any more.
        private static void ChunkRunTokenAndPausePreference()
        {
            Type entryType = typeof(TrayApp).GetNestedType("CachedChunkEntry", BindingFlags.NonPublic);
            TrayApp app = NewBareTrayApp(typeof(TrayApp), Private);
            System.Collections.IList cache = NewCachedEntryList(entryType);
            Set(app, "_cachedChunks", cache);
            Set(app, "_cachedChunkLock", new object());
            object entry = NewCachedEntry(entryType, 5, 0, 1000, "one", false, false);

            int stale = (int)Call(app, "BeginCachedChunkRunLocked");
            Call(app, "ResetCachedChunkState");
            int current = (int)Call(app, "BeginCachedChunkRunLocked");
            Call(app, "SealCachedChunk", stale, entry);
            Call(app, "FailCachedChunkRun", stale);
            Call(app, "EndCachedChunkRun", stale);
            Check(cache.Count == 0, "a stale chunk worker cannot add its text to a newer take");
            Check(!Get<bool>(app, "_cachedChunkFailed") && Get<bool>(app, "_cachedChunkDecodeInFlight"), "a stale worker cannot fail or end the current run");
            Call(app, "SealCachedChunk", current, entry);
            Call(app, "EndCachedChunkRun", current);
            Check(cache.Count == 1 && Get<int>(app, "_cachedChunkNextCoreStart") == 1000 && !Get<bool>(app, "_cachedChunkDecodeInFlight"), "the current run seals its chunk");

            const int ready = 30 * 16000;
            Check(!TrayApp.ShouldStartChunkDecode(ready - 1, ready, true), "never before the chunk and its padding are captured");
            Check(TrayApp.ShouldStartChunkDecode(ready, ready, true), "a pause starts the chunk at once");
            Check(!TrayApp.ShouldStartChunkDecode(ready + 47999, ready, false), "mid-sentence it waits for a pause");
            Check(TrayApp.ShouldStartChunkDecode(ready + 48000, ready, false), "after 3 s it starts anyway");

            // The measured seam silence reaches TextJoin: a short gap is no sentence end.
            System.Collections.IList seam = NewCachedEntryList(entryType);
            seam.Add(Activator.CreateInstance(entryType, 5, 0, 1000, "we walked home.", "fake-model", "vulkan", Murmur.App.Local.AsrStyle.Clean, false, false, 100));
            seam.Add(NewCachedEntry(entryType, 5, 1000, 2000, "and then slept", false, false));
            string joined = (string)typeof(TrayApp).GetMethod("JoinCachedChunkTexts", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { seam });
            Check(joined == Murmur.App.Local.TextJoin.Join("we walked home.", "and then slept", 100) && joined == "we walked home and then slept",
                "the seam silence decides the join (got \"" + joined + "\")");
        }

        private static void CorrectionAlignmentFindsOnlyTheDelivery()
        {
            CorrectionAlignment.Region region = CorrectionAlignment.Align("Please use wasapi today", "some earlier document text Please use WASAPI today");
            Check(region.Edited == "Please use WASAPI today" && region.Delivered == "Please use wasapi today", "document text before the delivery is ignored");
            Check(CorrectionAlignment.Align("Please use wasapi today", "Earlier. Please use wasapi today").Edited == null, "unchanged text is no observation");
            Check(CorrectionAlignment.Align("Please use wasapi today", "Please use wasapi, today!").Edited == null, "punctuation is no word correction");
            Check(CorrectionAlignment.Align("Please use wasapi today", "Please use WASAPI today and then call me back").Edited == "Please use WASAPI today", "text typed afterwards is ignored");
            Check(CorrectionAlignment.Align("Please use wasapi today", "a completely different paragraph was written here").Edited == null, "unrelated text never matches");
            Check(CorrectionAlignment.Align("Please use wasapi today", null).Edited == null, "no tail, no observation");
            region = CorrectionAlignment.Align("we use wasapi", "Notes. we use WASAPI");
            Check(region.Edited == "we use WASAPI" && region.EndAnchored && !region.StartAnchored, "a corrected last word needs the delivery to end at the caret");
            region = CorrectionAlignment.Align("cooper netties is great", "Done. Kubernetes is great");
            Check(region.Edited == null, "an uncertain start is skipped rather than swallowing document text");
        }

        // Every delivery stays queued when another take follows; turning the setting off forgets all.
        private static void CorrectionQueueSurvivesNewTakes()
        {
            TrayApp app = NewBareTrayApp(typeof(TrayApp), Private);
            CorrectionLearner learner = new CorrectionLearner();
            AppSettings settings = new AppSettings();
            string settingsPath = Path.Combine(Path.GetTempPath(), "murmur-wiring-settings-" + Guid.NewGuid().ToString("N") + ".ini");
            Set(app, "_correctionLearner", learner);
            Set(app, "_settings", settings);
            Set(app, "_settingsPath", settingsPath);
            Set(app, "_takeAudio", new Murmur.App.Audio.TakeAudioBuffer());
            IntPtr window = new IntPtr(0x777), focus = new IntPtr(0x778);
            try
            {
                Call(app, "TrackCorrectionDelivery", window, focus, "I use wasapi for audio", "7.1");
                Set(app, "_takeId", 12); // the next take starts right away
                Call(app, "TrackCorrectionDelivery", window, focus, "Please use wasapi today", "7.1");
                List<PendingCorrectionCheck> checks = learner.PendingChecks;
                Check(checks.Count == 2 && checks[0].DeliveryId != checks[1].DeliveryId && !checks[0].Expired && !checks[1].Expired,
                    "a new take or delivery never drops an earlier check");
                Check(Get<Timer>(app, "_correctionTimer").Enabled, "the poll timer runs while checks are pending");

                // Not due yet, then due: the new take settles it only in the same window.
                Check(Call(app, "DueCorrectionFor", window, focus) == null, "a check is not due right after the delivery");
                Check(CorrectionPolls.IsDue(checks[0], DateTime.UtcNow.AddSeconds(8)) && !CorrectionPolls.IsDue(checks[0], DateTime.UtcNow), "due about 7 s after the delivery");
                Check(CorrectionPolls.IsStale(checks[0], DateTime.UtcNow.AddSeconds(200)), "a check that could never run is given up");

                Call(app, "OnCorrectionTailRead", checks[0], new UiaTextTailResult(true, false, "x I use WASAPI for audio", false, false, true, "9.9"));
                Check(learner.ReadySuggestionCount == 0 && learner.PendingSuggestions.Count == 0, "another editor's text is never learned from");
                Check(!CorrectionPolls.IsUsable(new UiaTextTailResult(true, false, "x I use WASAPI for audio",
                    false, false, true, "7.1"), null), "correction learning requires a captured editor identity");
                Call(app, "OnCorrectionTailRead", checks[0], new UiaTextTailResult(true, false, "x I use WASAPI for audio", false, false, true, "7.1"));
                Call(app, "OnCorrectionTailRead", checks[1], new UiaTextTailResult(true, false, "Please use WASAPI today", false, false, true, "7.1"));
                Check(Get<int>(app, "_readyCorrections") == 1 && Get<CorrectionSuggestion>(app, "_pendingLearnSuggestion") != null, "two deliveries make one suggestion");
                bool review = false, teach = false, recover = false, retry = false;
                foreach (Murmur.App.Ui.TrayItem item in (List<Murmur.App.Ui.TrayItem>)Call(app, "BuildMenu"))
                {
                    review |= item.Text == "Review suggested words (1)\u2026";
                    teach |= item.Text == "Teach a word\u2026";
                    recover |= item.Text == "Recover backups\u2026";
                    retry |= item.Text == "Retry last take";
                }
                Check(review && teach && recover && !retry, "the menu offers teaching, the review and recovery, and a retry only after a failure");

                settings.AutoLearnCorrections = false;
                settings.Save(settingsPath);
                Call(app, "OnSettingsFileChanged");
                Check(learner.PendingChecks.Count == 0 && learner.ReadySuggestionCount == 0 && Get<CorrectionSuggestion>(app, "_pendingLearnSuggestion") == null
                    && !Get<Timer>(app, "_correctionTimer").Enabled, "turning auto-learn off clears every pending check and candidate at once");
                Call(app, "TrackCorrectionDelivery", window, focus, "Please use wasapi today", "7.1");
                Check(learner.PendingChecks.Count == 0, "nothing is tracked while auto-learn is off");
            }
            finally
            {
                Timer timer = Get<Timer>(app, "_correctionTimer");
                if (timer != null) timer.Dispose();
                try { File.Delete(settingsPath); } catch (Exception) { }
            }
        }

        // One tray dialog at a time, and closing it must not end a pause that the settings window asked for.
        private static void TrayDialogsOpenOnce()
        {
            TrayApp app = NewBareTrayApp(typeof(TrayApp), Private);
            Set(app, "_settings", new AppSettings());
            Set(app, "_correctionLearner", new CorrectionLearner());
            Set(app, "_shortcutsSuspended", true); // also keeps this test from registering real hotkeys
            Form form = new Form();
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new System.Drawing.Point(-30000, -30000);
            form.ShowInTaskbar = false;
            try
            {
                Call(app, "ShowTrayDialog", "Test", (Func<Form>)delegate { return form; });
                Check(Get<Form>(app, "_trayDialog") == form && form.Visible && !form.Modal, "the dialog is open and not modal");
                Call(app, "ShowBackupRecoveryDialog");
                Check(Get<Form>(app, "_trayDialog") == form, "a second request brings the open dialog to the front");
                form.Close();
                Check(Get<Form>(app, "_trayDialog") == null, "closing it lets the next one open");
                Check(Get<bool>(app, "_shortcutsSuspended"), "the settings window's pause outlives the dialog");
                Call(app, "ShowTrayDialog", "Test", (Func<Form>)delegate { throw new InvalidOperationException(); });
                Check(Get<Form>(app, "_trayDialog") == null, "a dialog that cannot be created leaves nothing open");
            }
            finally { form.Dispose(); }
        }

        private static void PunctuationSettingReachesThePipeline()
        {
            TrayApp app = NewBareTrayApp(typeof(TrayApp), Private);
            AppSettings settings = new AppSettings();
            Set(app, "_settings", settings);
            FieldInfo mode = typeof(TextPipeline).GetField("punctuationMode", Private);
            foreach (PunctuationMode wanted in (PunctuationMode[])Enum.GetValues(typeof(PunctuationMode)))
            {
                settings.PunctuationMode = wanted;
                Check((PunctuationMode)mode.GetValue(Call(app, "NewTextPipeline", new TextRules())) == wanted, "punctuation mode " + wanted + " reaches the pipeline");
            }
        }


        // Caption pill / Both feed the caption card (committed + tentative); live typing only never
        // shows a caption; typing only ever queues committed words, never the tentative tail.
        private static void LivePreviewModesRouteCaptionAndTyping()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            Type overlayType = typeof(Murmur.App.Ui.OverlayWindow);
            MethodInfo apply = type.GetMethod("ApplyLivePreviewUpdate", fields);
            foreach (LivePreviewMode mode in new[] { LivePreviewMode.CaptionPill, LivePreviewMode.TypeLive, LivePreviewMode.Both })
            {
                TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
                using (Murmur.App.Ui.OverlayWindow overlay = new Murmur.App.Ui.OverlayWindow())
                using (Timer typeTimer = new Timer())
                {
                    ((Murmur.App.Ui.OverlayState)overlayType.GetField("state", fields).GetValue(overlay))
                        .Enter(Murmur.App.Ui.OverlayMode.Recording, DateTime.UtcNow);
                    overlayType.GetField("workArea", fields).SetValue(overlay, new System.Drawing.Rectangle(0, 0, 1200, 900));
                    type.GetField("_overlay", fields).SetValue(app, overlay);
                    type.GetField("_takeId", fields).SetValue(app, 0); // any stray type tick bails before SendInput
                    type.GetField("_liveActiveMode", fields).SetValue(app, mode);
                    type.GetField("_liveTypingEligible", fields).SetValue(app, true);
                    type.GetField("_liveScheduler", fields).SetValue(app, new Murmur.App.Local.LivePreviewScheduler(null, false));
                    Queue<string> queue = new Queue<string>();
                    type.GetField("_liveTypeQueue", fields).SetValue(app, queue);
                    type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                    Murmur.App.Local.LiveAgreementUpdate update = new Murmur.App.Local.LiveAgreementUpdate();
                    update.CommittedText = "hello world";
                    update.NewlyCommittedText = "hello world";
                    update.CommittedChanged = true;
                    update.TentativeText = "maybe later";
                    update.TentativeChanged = true;
                    apply.Invoke(app, new object[] { update });
                    typeTimer.Stop();

                    object block = overlayType.GetField("liveBlock", fields).GetValue(overlay);
                    bool shown = (bool)type.GetField("_liveShownCaption", fields).GetValue(app);
                    bool wantsCaption = mode != LivePreviewMode.TypeLive;
                    if ((block != null) != wantsCaption || shown != wantsCaption)
                        throw new Exception(mode + ": caption card must be shown only when the caption is enabled");
                    bool wantsTyping = mode != LivePreviewMode.CaptionPill;
                    string typed = String.Join(" ", queue.ToArray());
                    if (wantsTyping ? typed != "hello world" : queue.Count != 0)
                        throw new Exception(mode + ": live typing queues confirmed words only (got \"" + typed + "\")");
                    if (overlay.Visible) throw new Exception("overlay must stay hidden in wiring tests");
                }
            }
        }

        private static void FinishingMeetingBlocksDictation()
        {
            if (!MeetingDictationGate.BlocksDictation(true, true, false))
                throw new Exception("a new take must wait while a meeting is labelling speakers");
            if (MeetingDictationGate.BlocksDictation(true, true, true))
                throw new Exception("an active take can always be stopped");
            if (MeetingDictationGate.BlocksDictation(true, false, false) || MeetingDictationGate.BlocksDictation(false, true, false))
                throw new Exception("dictation stays available when no labelling pass is pending");
            if (MeetingDictationGate.FinishingMessage != "Finishing the meeting\u2026")
                throw new Exception("finishing overlay message");
        }

        // The stop of a meeting can be reported seconds later, during the next take.
        private static void LateMeetingStopLeavesTheTakeAlone()
        {
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Murmur.App.Meetings.MeetingSession meeting =
                    (Murmur.App.Meetings.MeetingSession)FormatterServices.GetUninitializedObject(typeof(Murmur.App.Meetings.MeetingSession));
                typeof(Murmur.App.Meetings.MeetingSession).GetField("stateLock", Private).SetValue(meeting, new object());
                typeof(Murmur.App.Meetings.MeetingSession).GetField("state", Private).SetValue(meeting, Murmur.App.Meetings.MeetingSessionState.Finishing);
                Set(take.App, "_meeting", meeting);
                take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Recording, "");
                Call(take.App, "OnMeetingFinishing", meeting);
                Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Recording, "the pill of a running take stays");
                Call(take.App, "EndTakeUi", true, false);
                Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Hidden, "and goes when that take ends");
                take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Meeting, "01:02");
                Call(take.App, "OnMeetingFinishing", meeting);
                Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Hidden, "without a take the meeting's pill goes");
                Set(take.App, "_meeting", null);
            }
        }

        // The small model that a take took for want of memory is not kept for later work.
        private static void ExtraWorkMayUseTheGoodModelAgain()
        {
            FieldInfo keep = typeof(LocalTranscriber).GetField("keepSmaller", Private);
            string folder = TempFolder();
            try
            {
                string meeting = Path.Combine(folder, "2026-12-20 1000");
                Directory.CreateDirectory(meeting);
                new Murmur.App.Meetings.MeetingManifest { Id = "x", StartUtc = DateTime.UtcNow }.Save(Path.Combine(meeting, Murmur.App.Meetings.MeetingPaths.ManifestName));
                foreach (bool dictating in new[] { true, false })
                {
                    using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                    {
                        Set(take.App, "_takeId", dictating ? 5 : 0);
                        keep.SetValue(take.Local, true);
                        bool ran = false;
                        Func<long, LocalOutcome> work = delegate { ran = true; return new LocalOutcome(); };
                        Call(take.App, "RunExtraTranscription", take.Local, work);
                        Check(ran == !dictating && (bool)keep.GetValue(take.Local) == dictating, "retry and teaching start a new job only without a take");

                        keep.SetValue(take.Local, true);
                        take.Settings.MeetingsDirectory = folder;
                        Call(take.App, "StartMeetingMaintenance");
                        for (int i = 0; i < 500 && !take.Log.Contains("local engine is not ready"); i++) Thread.Sleep(10);
                        Check(take.Log.Contains("local engine is not ready") && (bool)keep.GetValue(take.Local) == dictating, "so does the recovery of a meeting");
                    }
                }
            }
            finally
            {
                // The maintenance may still be reading the folder.
                try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static void MeetingsIgnoreVoiceCommands()
        {
            Murmur.App.Core.TextRules rules = new Murmur.App.Core.TextRules();
            rules.Snippets.Add(new Murmur.App.Core.SnippetRule { Trigger = "sig", Text = "Alex", Anywhere = true });
            string spoken = "We agreed. New line. Scratch that. Sig. Send.";
            if (MeetingTextRules.CreateSafePipeline(rules, Murmur.App.Core.PunctuationMode.FewerBreaks).Apply(spoken) != spoken)
                throw new Exception("meeting transcripts must not act on voice commands or custom phrases");
        }

        private static void RejectLateTranscript(int current, int delivered, string scenario)
        {
            // Deliberately leave every dependency but the log null. A stale callback must return
            // before touching the meter, history, clipboard, overlay, or engine.
            // No real app, audio device or clipboard is created here.
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            typeof(TrayApp).GetField("_takeId", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(app, current);
            Set(app, "_takeLocal", current != 0);
            Set(app, "_log", new AppLog(Path.Combine(Path.GetTempPath(), "murmur-late.log")));
            MethodInfo callback = typeof(TrayApp).GetMethod("OnLocalResult", BindingFlags.Instance | BindingFlags.NonPublic);
            try { callback.Invoke(app, new object[] { delivered, new LocalOutcome { Ok = true, Text = "late transcript" } }); }
            catch (TargetInvocationException error)
            {
                throw new Exception(scenario + " reached side effects", error.InnerException);
            }
            int remaining = (int)typeof(TrayApp).GetField("_takeId", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(app);
            if (remaining != current) throw new Exception(scenario + " changed the active take");
        }

        private static void PasteRules()
        {
            if (!DeliveryRules.ShouldPaste(false, true)) throw new Exception("paste-last must paste with auto paste off");
            if (!DeliveryRules.ShouldPaste(true, true)) throw new Exception("paste-last pastes with auto paste on");
            if (DeliveryRules.ShouldPaste(false, false)) throw new Exception("a take must not paste with auto paste off");
            if (!DeliveryRules.ShouldPaste(true, false)) throw new Exception("a take pastes with auto paste on");

            // Enter-after-paste rules: voice Enter works on explicit paste paths even with AutoPaste off,
            // auto-Enter setting requires AutoPaste on, and terminals NEVER get Enter.
            if (!DeliveryRules.ShouldSendEnter(false, true, false, true, false)) throw new Exception("voice press-enter must work on explicit PasteRemainder when AutoPaste is off");
            if (DeliveryRules.ShouldSendEnter(false, true, true, false, false)) throw new Exception("auto SendEnterAfterPaste must not fire when AutoPaste is off");
            if (!DeliveryRules.ShouldSendEnter(true, false, true, false, false)) throw new Exception("auto SendEnterAfterPaste fires when AutoPaste is on");
            if (!DeliveryRules.ShouldSendEnter(true, false, false, true, false)) throw new Exception("voice press-enter fires when AutoPaste is on");
            if (DeliveryRules.ShouldSendEnter(true, false, true, true, true)) throw new Exception("terminals must never receive Enter");
            if (DeliveryRules.ShouldSendEnter(false, true, false, true, true)) throw new Exception("terminals must never receive Enter even with explicit paste + voice Enter");
        }

        private static void BareLineBreakDelivery()
        {
            const string paragraph = "\r\n\r\n";
            if (!DeliveryRules.HasDeliverableText(paragraph, true))
                throw new Exception("a bare paragraph break must be delivered to a normal target");
            string flattened = Murmur.App.Core.AutoPaste.FlattenForTerminal(paragraph);
            if (flattened.Length != 0 || DeliveryRules.HasDeliverableText(flattened, true))
                throw new Exception("a terminal must treat a bare paragraph break as No text");
            if (DeliveryRules.HasDeliverableText("", false) || DeliveryRules.HasDeliverableText("  ", false))
                throw new Exception("whitespace without a line-break command stays No text");
            if (!DeliveryRules.HasDeliverableText("hello", false))
                throw new Exception("ordinary text stays deliverable");
        }

        private static void CancelDelayedPaste()
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            typeof(TrayApp).GetField("_clipboardRestore", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(app, new Murmur.App.Core.ClipboardRestore());
            Timer pending = new Timer();
            pending.Interval = 60000;
            pending.Start();
            Timer pendingReturn = new Timer();
            pendingReturn.Interval = 60000;
            pendingReturn.Start();
            Timer pendingPatch = new Timer();
            pendingPatch.Interval = 60000;
            pendingPatch.Start();
            if (!pending.Enabled || !pendingReturn.Enabled || !pendingPatch.Enabled)
                throw new Exception("delayed paste fixtures did not start");
            FieldInfo pasteField = typeof(TrayApp).GetField("_pasteTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo returnField = typeof(TrayApp).GetField("_returnTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo patchField = typeof(TrayApp).GetField("_livePatchTimer", BindingFlags.Instance | BindingFlags.NonPublic);
            pasteField.SetValue(app, pending);
            returnField.SetValue(app, pendingReturn);
            patchField.SetValue(app, pendingPatch);
            typeof(TrayApp).GetMethod("CancelPendingPaste", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(app, null);
            if (pasteField.GetValue(app) != null || pending.Enabled) throw new Exception("delayed paste was not cancelled");
            if (returnField.GetValue(app) != null || pendingReturn.Enabled) throw new Exception("return timer was not cancelled");
            if (patchField.GetValue(app) != null || pendingPatch.Enabled) throw new Exception("live tail-patch timer was not cancelled");
            // Repeated cancellation is safe and must not need a real window or clipboard.
            typeof(TrayApp).GetMethod("CancelPendingPaste", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(app, null);
        }

        private static void StaleLivePreviewResultPreservesInFlight()
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            typeof(TrayApp).GetField("_takeId", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(app, 2);
            typeof(TrayApp).GetField("_livePreviewTakeId", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(app, 2);
            typeof(TrayApp).GetField("_takeLocal", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(app, true);
            FieldInfo inFlightField = typeof(TrayApp).GetField("_liveInFlight", BindingFlags.Instance | BindingFlags.NonPublic);
            inFlightField.SetValue(app, true);

            MethodInfo callback = typeof(TrayApp).GetMethod("OnLivePreviewResult", BindingFlags.Instance | BindingFlags.NonPublic);
            callback.Invoke(app, new object[] { 1, 0L, 1000L, null });
            if (!(bool)inFlightField.GetValue(app))
                throw new Exception("stale OnLivePreviewResult must not clear active take's _liveInFlight");

            // Matching take ID clears _liveInFlight even when scheduler is null.
            callback.Invoke(app, new object[] { 2, 0L, 1000L, null });
            if ((bool)inFlightField.GetValue(app))
                throw new Exception("active take's OnLivePreviewResult should clear _liveInFlight");
        }

        private static void PacedLiveTypingStopsAtKeyUp()
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            type.GetField("_takeId", fields).SetValue(app, 1);
            type.GetField("_takeLocal", fields).SetValue(app, true);
            type.GetField("_livePreviewTakeId", fields).SetValue(app, 1);
            type.GetField("_liveTypingEligible", fields).SetValue(app, true);
            type.GetField("_liveActiveMode", fields).SetValue(app, LivePreviewMode.TypeLive);
            type.GetField("_liveTypeWordDelayMs", fields).SetValue(app, 100);
            string longWord = new string('a', 31) + "\U0001F600hi";
            Queue<string> words = new Queue<string>(new[] { longWord, "next", "leftover" });
            StringBuilder recorded = new StringBuilder();
            type.GetField("_liveTypeQueue", fields).SetValue(app, words);
            type.GetField("_liveTypedBuilder", fields).SetValue(app, recorded);
            List<string> input = new List<string>();
            TrayApp.LiveInputSender fake = delegate(LiveTypingTarget target, int backspaces, string text,
                bool allowPasswordCache, out bool partialInsert, out string error)
            {
                if (backspaces != 0 || !allowPasswordCache) throw new Exception("live runs must use the append-only input guard");
                input.Add(text);
                partialInsert = false;
                error = null;
                return LiveSendResult.Sent;
            };

            using (Timer timer = new Timer())
            {
                type.GetField("_liveTypeTimer", fields).SetValue(app, timer);
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 1 || input[0] != new string('a', 31) || words.Count != 3 || recorded.ToString() != input[0]
                    || timer.Interval != LiveTypingPace.RunDelayMs)
                    throw new Exception("the first run stops before a surrogate pair and records only sent text");
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 2 || input[1] != "\U0001F600hi" || words.Count != 2 || timer.Interval != 100)
                    throw new Exception("a completed word keeps its surrogate pair and switches to the word delay");
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 3 || input[2] != " next")
                    throw new Exception("the next word gets one separating space");
                // Queue draining: already-committed words keep typing while _stopping is true
                // (the final decode is running); TryDeliverLiveTypedTake stops the timer later.
                type.GetField("_stopping", fields).SetValue(app, true);
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 4 || input[3] != " leftover"
                    || recorded.ToString() != new string('a', 31) + "\U0001F600hi next leftover" || words.Count != 0)
                    throw new Exception("queued input drains during finalization and records only sent text");
            }
        }

        private static Murmur.App.Core.AppLog TestLog()
        {
            return new Murmur.App.Core.AppLog(Path.Combine(Path.GetTempPath(),
                "murmur-wiring-" + Guid.NewGuid().ToString("N") + ".log"));
        }

        private static TrayApp NewSpeculativeApp(List<string> captured)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            type.GetField("_takeId", fields).SetValue(app, 5);
            type.GetField("_takeLocal", fields).SetValue(app, true);
            type.GetField("_livePreviewTakeId", fields).SetValue(app, 5);
            type.GetField("_liveActiveMode", fields).SetValue(app, LivePreviewMode.TypeLive);
            type.GetField("_liveTypingEligible", fields).SetValue(app, true);
            type.GetField("_settings", fields).SetValue(app, new Murmur.App.Core.AppSettings());
            type.GetField("_liveTarget", fields).SetValue(app,
                new LiveTypingTarget(new IntPtr(111), new IntPtr(222), null, "notepad.exe", "Notepad"));
            type.GetField("_liveTargetTier", fields).SetValue(app, LiveTargetTier.TierA_Verified);
            type.GetField("_livePatcher", fields).SetValue(app, new LiveSpeculativePatcher());
            type.GetField("_liveUseSpeculative", fields).SetValue(app, true);
            type.GetField("_liveCommandGuard", fields).SetValue(app, new LiveTypingCommandGuard(new Murmur.App.Core.TextRules()));
            type.GetField("_liveTypeQueue", fields).SetValue(app, new Queue<string>());
            type.GetField("_liveTypedBuilder", fields).SetValue(app, new StringBuilder());
            type.GetField("_liveScheduler", fields).SetValue(app, new Murmur.App.Local.LivePreviewScheduler(null, false));
            TrayApp.LiveInputSender fake = delegate(LiveTypingTarget target, int backspaces, string text,
                bool allowPasswordCache, out bool partialInsert, out string error)
            {
                captured.Add(backspaces + "|" + text);
                partialInsert = false;
                error = null;
                return LiveSendResult.Sent;
            };
            type.GetField("_liveSenderOverride", fields).SetValue(app, fake);
            return app;
        }

        private static Murmur.App.Local.LiveAgreementUpdate LiveUpdate(string committed, string tentative, string newly, bool committedChanged)
        {
            Murmur.App.Local.LiveAgreementUpdate update = new Murmur.App.Local.LiveAgreementUpdate();
            update.CommittedText = committed;
            update.TentativeText = tentative;
            update.NewlyCommittedText = newly;
            update.CommittedChanged = committedChanged;
            return update;
        }

        private static void SpeculativePatchingAndForeignInput()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            MethodInfo apply = type.GetMethod("ApplyLivePreviewUpdate", fields);
            UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
            {
                // Verified tail for the typed "hello world xyz": the backspace patch below may
                // only send once VerifyUiaTail confirms the caret sits after that exact text.
                return new UiaTextTailResult(true, false, "hello world xyz", false, false, true);
            };
            try
            {
                List<string> captured = new List<string>();
                TrayApp app = NewSpeculativeApp(captured);
                using (Timer typeTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                    apply.Invoke(app, new object[] { LiveUpdate("hello world", "xyz", "hello world", true) });
                    if (captured.Count != 1 || captured[0] != "0|hello world xyz")
                        throw new Exception("speculative typing sends committed+tentative immediately");
                    object patcher = type.GetField("_livePatcher", fields).GetValue(app);
                    string typed = (string)patcher.GetType().GetField("TypedText").GetValue(patcher);
                    StringBuilder recorded = (StringBuilder)type.GetField("_liveTypedBuilder", fields).GetValue(app);
                    if (typed != "hello world xyz" || recorded.ToString() != typed)
                        throw new Exception("typed builder stays synchronized with the patcher after Sent");

                    captured.Clear();
                    apply.Invoke(app, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    if (captured.Count != 1 || captured[0] != "3|abc")
                        throw new Exception("speculative patch backspaces the wrong tentative tail in place");

                    Queue<string> queue = (Queue<string>)type.GetField("_liveTypeQueue", fields).GetValue(app);
                    queue.Enqueue("pending");
                    typeTimer.Interval = 60000;
                    typeTimer.Start();
                    type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, new object[] { "Key", false });
                    if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app) || queue.Count != 0 || typeTimer.Enabled)
                        throw new Exception("foreign input during a take diverges live typing and stops its timer");

                    // The hook-thread entry point only posts to the UI thread; pumping applies it.
                    type.GetField("_liveTypingDiverged", fields).SetValue(app, false);
                    queue.Enqueue("pending");
                    typeTimer.Start();
                    Control ui = new Control();
                    ui.CreateControl();
                    try
                    {
                        type.GetField("_ui", fields).SetValue(app, ui);
                        ForeignInputInfo key = new ForeignInputInfo(ForeignInputKind.Keyboard, 0x41, false, false, false, false, 0, 0, 1);
                        type.GetMethod("OnForeignInputDetailDuringTake", fields).Invoke(app, new object[] { key });
                        Application.DoEvents();
                        if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app) || queue.Count != 0)
                            throw new Exception("ForeignInputDetail event halts live typing on the UI thread");
                    }
                    finally { ui.Dispose(); }
                }

                // IME opened mid-take: a backspace patch must never be sent.
                List<string> imeCaptured = new List<string>();
                TrayApp imeApp = NewSpeculativeApp(imeCaptured);
                using (Timer imeTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(imeApp, imeTimer);
                    apply.Invoke(imeApp, new object[] { LiveUpdate("hello world", "xyz", "hello world", true) });
                    ImeState.ProbeOverride = delegate(IntPtr hwnd) { return true; };
                    try
                    {
                        imeCaptured.Clear();
                        apply.Invoke(imeApp, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    }
                    finally { ImeState.ProbeOverride = null; }
                    object tier = type.GetField("_liveTargetTier", fields).GetValue(imeApp);
                    if (imeCaptured.Count != 0 || (LiveTargetTier)tier != LiveTargetTier.TierC_CommittedOnly
                        || !(bool)type.GetField("_liveTypingDiverged", fields).GetValue(imeApp))
                        throw new Exception("IME composition downgrades the tier and skips destructive backspace");
                }
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                ImeState.ProbeOverride = null;
            }
        }

        private static void QueueDrainsDuringStopping()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            type.GetField("_takeId", fields).SetValue(app, 1);
            type.GetField("_takeLocal", fields).SetValue(app, true);
            type.GetField("_stopping", fields).SetValue(app, true);
            type.GetField("_livePreviewTakeId", fields).SetValue(app, 1);
            type.GetField("_liveTypingEligible", fields).SetValue(app, true);
            type.GetField("_liveActiveMode", fields).SetValue(app, LivePreviewMode.TypeLive);
            type.GetField("_liveTypeWordDelayMs", fields).SetValue(app, 100);
            type.GetField("_liveScheduler", fields).SetValue(app, new Murmur.App.Local.LivePreviewScheduler(null, false));
            type.GetField("_liveTypedBuilder", fields).SetValue(app, new StringBuilder());
            Queue<string> words = new Queue<string>(new[] { "one", "two" });
            type.GetField("_liveTypeQueue", fields).SetValue(app, words);
            List<string> input = new List<string>();
            TrayApp.LiveInputSender fake = delegate(LiveTypingTarget target, int backspaces, string text,
                bool allowPasswordCache, out bool partialInsert, out string error)
            {
                input.Add(text);
                partialInsert = false;
                error = null;
                return LiveSendResult.Sent;
            };
            using (Timer timer = new Timer())
            {
                type.GetField("_liveTypeTimer", fields).SetValue(app, timer);
                app.SendNextLiveTypeRun(fake);
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 2 || input[0] != "one" || input[1] != " two")
                    throw new Exception("queued words drain while stopping for the final decode");
                StringBuilder recorded = (StringBuilder)type.GetField("_liveTypedBuilder", fields).GetValue(app);
                if (recorded.ToString() != "one two" || words.Count != 0)
                    throw new Exception("drained runs record only sent text");
            }

            // StopLocalLivePreviewForFinal keeps the queue + type timer and freezes tentative words.
            TrayApp frozen = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(frozen, TestLog());
            Murmur.App.Local.LocalAgreementCommitter committer = new Murmur.App.Local.LocalAgreementCommitter();
            committer.Update(null, "hello world", 0, 4000, 10000);
            type.GetField("_liveCommitter", fields).SetValue(frozen, committer);
            type.GetField("_liveShownCaption", fields).SetValue(frozen, true);
            Queue<string> leftover = new Queue<string>(new[] { "left" });
            type.GetField("_liveTypeQueue", fields).SetValue(frozen, leftover);
            using (Timer typeTimer = new Timer())
            using (Timer previewTimer = new Timer())
            {
                typeTimer.Interval = 60000;
                typeTimer.Start();
                previewTimer.Interval = 60000;
                previewTimer.Start();
                type.GetField("_liveTypeTimer", fields).SetValue(frozen, typeTimer);
                type.GetField("_livePreviewTimer", fields).SetValue(frozen, previewTimer);
                MethodInfo stop = type.GetMethod("StopLocalLivePreviewForFinal", fields, null,
                    new Type[] { typeof(string).MakeByRefType(), typeof(string).MakeByRefType() }, null);
                object[] args = new object[] { null, null };
                stop.Invoke(frozen, args);
                if ((string)args[1] != "hello world")
                    throw new Exception("tentative words freeze with the caption during finalization");
                if (leftover.Count != 1 || !typeTimer.Enabled || previewTimer.Enabled)
                    throw new Exception("final stop aborts preview but keeps the type queue draining");
            }
        }

        // Speculative pause pre-final: immutable run claimed once per pause epoch (1.5-20 s),
        // cancelled when speech resumes, atomically taken at key-up, adopted while running
        // only when pure silence followed, and never reused after new speech. The unsafe
        // incremental tail-only final must stay removed.
        private static void SpeculativePauseAtomicAndSingleShot()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags pub = BindingFlags.Instance | BindingFlags.Public;
            Type type = typeof(TrayApp);
            if (type.GetMethod("TryPlanIncrementalTail", fields) != null)
                throw new Exception("unsafe incremental tail-only finalization must stay removed");
            if (type.GetMethod("TryReuseSpeculativeFinal", fields) != null)
                throw new Exception("the old unlocked speculative reuse must stay removed");

            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_speculativeLock", fields).SetValue(app, new object());
            type.GetField("_speculativePauseEpoch", fields).SetValue(app, 5);
            type.GetField("_speculativeAttemptedEpoch", fields).SetValue(app, -1);
            MethodInfo claim = type.GetMethod("ClaimSpeculativeFinal", fields);
            MethodInfo resume = type.GetMethod("NoteSpeechResumedAfterPause", fields);
            MethodInfo take = type.GetMethod("TakeSpeculativeFinalRun", fields);
            MethodInfo eligible = type.GetMethod("IsSpeculativeRunEligible", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo adopt = type.GetMethod("TryAdoptSpeculativeFinal", BindingFlags.NonPublic | BindingFlags.Static);

            object run1 = claim.Invoke(app, new object[] { 7, 32000, 5 });
            if (run1 == null) throw new Exception("first speculative claim of a pause must succeed");
            Type runType = run1.GetType();
            if ((int)runType.GetField("TakeId", pub).GetValue(run1) != 7
                || (int)runType.GetField("SampleCount", pub).GetValue(run1) != 32000
                || (int)runType.GetField("PauseEpoch", pub).GetValue(run1) != 5)
                throw new Exception("speculative run snapshot must be immutable per-run state");
            if (!Object.ReferenceEquals(type.GetField("_speculativeFinal", fields).GetValue(app), run1))
                throw new Exception("claimed run must be published as the current speculative final");
            if (claim.Invoke(app, new object[] { 7, 40000, 5 }) != null)
                throw new Exception("only one speculative attempt per pause, even as silence samples tick forward");

            object cancelled = resume.Invoke(app, null);
            if (!Object.ReferenceEquals(cancelled, run1)
                || !(bool)runType.GetField("Cancelled", pub).GetValue(run1)
                || type.GetField("_speculativeFinal", fields).GetValue(app) != null
                || (int)type.GetField("_speculativePauseEpoch", fields).GetValue(app) != 6)
                throw new Exception("resumed speech cancels the paused run and advances the epoch");

            if (claim.Invoke(app, new object[] { 7, 1000, 6 }) != null)
                throw new Exception("speculative claims below 1.5 s must be rejected");
            object run2 = claim.Invoke(app, new object[] { 7, 32000, 6 });
            if (run2 == null) throw new Exception("a rejected short claim must not consume the new pause epoch");

            resume.Invoke(app, null);
            if (claim.Invoke(app, new object[] { 7, 21 * Murmur.App.Local.TranscribeRequest.SampleRate, 7 }) != null)
                throw new Exception("speculative claims over 20 s must be rejected");
            object run3 = claim.Invoke(app, new object[] { 7, 20 * Murmur.App.Local.TranscribeRequest.SampleRate, 7 });
            if (run3 == null) throw new Exception("a 20 s speculative claim is the inclusive cap");

            resume.Invoke(app, null);
            object run4 = claim.Invoke(app, new object[] { 7, 32000, 8 });
            if (run4 == null) throw new Exception("speculative claim for eligibility checks");
            Type run4Type = run4.GetType();
            object silent = eligible.Invoke(app, new object[] { run4, 7, new float[40000] });
            if (!(bool)silent) throw new Exception("a silent tail keeps the speculative run eligible");
            float[] loud = new float[40000];
            for (int i = 32000; i < loud.Length; i++) loud[i] = 0.5f;
            if ((bool)eligible.Invoke(app, new object[] { run4, 7, loud }))
                throw new Exception("new speech after the pause makes the run ineligible (no stale reuse)");
            if ((bool)eligible.Invoke(app, new object[] { run4, 8, new float[40000] }))
                throw new Exception("speculative decode never crosses takes");
            run4Type.GetField("Cancelled", pub).SetValue(run4, true);
            if ((bool)eligible.Invoke(app, new object[] { run4, 7, new float[40000] }))
                throw new Exception("a cancelled run is never eligible");
            run4Type.GetField("Cancelled", pub).SetValue(run4, false);

            // Completed decode: atomic take clears the field, adoption returns it immediately.
            Murmur.App.Local.LocalOutcome cached = new Murmur.App.Local.LocalOutcome();
            cached.Ok = true;
            cached.Text = "cached words";
            run4Type.GetField("Outcome", pub).SetValue(run4, cached);
            run4Type.GetField("Completed", pub).SetValue(run4, true);
            ((System.Threading.ManualResetEventSlim)run4Type.GetField("Done", pub).GetValue(run4)).Set();
            object taken = take.Invoke(app, null);
            if (!Object.ReferenceEquals(taken, run4)
                || type.GetField("_speculativeFinal", fields).GetValue(app) != null)
                throw new Exception("key-up take must atomically snapshot and clear the run");
            object[] adoptArgs = new object[] { run4, null };
            if (!(bool)adopt.Invoke(app, adoptArgs)
                || ((Murmur.App.Local.LocalOutcome)adoptArgs[1]).Text != "cached words")
                throw new Exception("a completed speculative decode is adopted at key-up");

            // Still-running decode with only silence after it: adoption waits for Done on this
            // (pool) thread instead of cancelling and re-decoding the same audio.
            object run5 = claim.Invoke(app, new object[] { 7, 32000, 9 });
            if (run5 == null) throw new Exception("speculative claim for in-flight adoption");
            Type run5Type = run5.GetType();
            System.Threading.ManualResetEventSlim done5 = (System.Threading.ManualResetEventSlim)run5Type.GetField("Done", pub).GetValue(run5);
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                System.Threading.Thread.Sleep(50);
                Murmur.App.Local.LocalOutcome late = new Murmur.App.Local.LocalOutcome();
                late.Ok = true;
                late.Text = "adopted words";
                run5Type.GetField("Outcome", pub).SetValue(run5, late);
                run5Type.GetField("Completed", pub).SetValue(run5, true);
                done5.Set();
            });
            object[] inflightArgs = new object[] { run5, null };
            if (!(bool)adopt.Invoke(app, inflightArgs)
                || ((Murmur.App.Local.LocalOutcome)inflightArgs[1]).Text != "adopted words")
                throw new Exception("an in-flight speculative decode is adopted when silence follows");

            // Failed or cancelled outcomes are never adopted (caller falls back to Transcribe).
            Murmur.App.Local.LocalOutcome failed = new Murmur.App.Local.LocalOutcome();
            failed.Ok = false;
            run5Type.GetField("Outcome", pub).SetValue(run5, failed);
            object[] failedArgs = new object[] { run5, null };
            if ((bool)adopt.Invoke(app, failedArgs))
                throw new Exception("a failed speculative decode is never adopted");
            Murmur.App.Local.LocalOutcome okAgain = new Murmur.App.Local.LocalOutcome();
            okAgain.Ok = true;
            run5Type.GetField("Outcome", pub).SetValue(run5, okAgain);
            run5Type.GetField("Cancelled", pub).SetValue(run5, true);
            object[] cancelledArgs = new object[] { run5, null };
            if ((bool)adopt.Invoke(app, cancelledArgs))
                throw new Exception("a cancelled speculative decode is never adopted");
        }

        // Finding #7: a click/key before anything was typed live disables live typing without
        // marking divergence, so final delivery (Deliver/AutoPaste) still runs normally.
        private static void ForeignInputBeforeAnyTypedPreservesAutoPaste()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            type.GetField("_takeId", fields).SetValue(app, 5);
            type.GetField("_takeLocal", fields).SetValue(app, true);
            type.GetField("_livePreviewTakeId", fields).SetValue(app, 5);
            type.GetField("_liveTypingEligible", fields).SetValue(app, true);
            type.GetField("_liveTypingDiverged", fields).SetValue(app, false);
            type.GetField("_liveTypedBuilder", fields).SetValue(app, new StringBuilder());
            type.GetField("_livePatcher", fields).SetValue(app, new LiveSpeculativePatcher());
            Queue<string> queue = new Queue<string>(new[] { "pending" });
            type.GetField("_liveTypeQueue", fields).SetValue(app, queue);
            using (Timer typeTimer = new Timer())
            {
                type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                typeTimer.Interval = 60000;
                typeTimer.Start();
                type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, new object[] { "Key", false });
                if ((bool)type.GetField("_liveTypingEligible", fields).GetValue(app))
                    throw new Exception("early foreign input must disable live typing");
                if ((bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                    throw new Exception("early foreign input must not mark divergence (AutoPaste preserved)");
                if (queue.Count != 0 || typeTimer.Enabled)
                    throw new Exception("early foreign input stops queued live typing");
                MethodInfo deliver = type.GetMethod("TryDeliverLiveTypedTake", fields);
                object handled = deliver.Invoke(app, new object[] { 5, "final words", null, false, false });
                if ((bool)handled)
                    throw new Exception("with nothing typed live, final delivery must run normally");

                // Once text was typed live, the same foreign input does diverge.
                StringBuilder typed = (StringBuilder)type.GetField("_liveTypedBuilder", fields).GetValue(app);
                typed.Append("hello");
                type.GetField("_liveTypingEligible", fields).SetValue(app, true);
                queue.Enqueue("pending");
                type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, new object[] { "Key", false });
                if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                    throw new Exception("foreign input after live text was typed must mark divergence");

                // Already diverged: a second foreign event is a silent no-op.
                type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, new object[] { "Key", false });
                if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                    throw new Exception("repeated foreign input keeps the diverged state");
            }
        }

        // Findings #4/#10: strict UIA tail verification gates every TierA backspace patch.
        // Mismatch and a 1-char tail diverge; unsupported/unverified skips without diverging
        // and a later verified read sends the same patch.
        // A busy app may show the last words later, so only a box that stays different ends live typing.
        private static void AgainAfterTheWait(TrayApp app, LiveAgreementUpdate update)
        {
            Check(!Get<bool>(app, "_liveTypingDiverged"), "one different read is no stop yet");
            long since = Get<long>(app, "_liveTailWrongSinceMs");
            Set(app, "_livePauseClockOverride", new Func<long>(delegate { return since + 3500; }));
            Call(app, "ApplyLivePreviewUpdate", update);
        }

        private static void UiaTailMismatchBlocksBackspaces()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            MethodInfo apply = type.GetMethod("ApplyLivePreviewUpdate", fields);
            try
            {
                List<string> captured = new List<string>();
                TrayApp app = NewSpeculativeApp(captured);
                using (Timer typeTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, "hello world xyz", false, false, true);
                    };
                    apply.Invoke(app, new object[] { LiveUpdate("hello world", "xyz", "hello world", true) });
                    if (captured.Count != 1 || captured[0] != "0|hello world xyz")
                        throw new Exception("append-only speculative patch sends without a tail read");

                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, "hello world qqq", false, false, true);
                    };
                    apply.Invoke(app, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    if (captured.Count != 1)
                        throw new Exception("UIA tail mismatch must block destructive backspaces");
                    AgainAfterTheWait(app, LiveUpdate("hello world", "abc", "", false));
                    if (captured.Count != 1)
                        throw new Exception("UIA tail mismatch must go on blocking them");
                    if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                        throw new Exception("UIA tail mismatch must mark live typing diverged");
                }

                List<string> shortCaptured = new List<string>();
                TrayApp shortApp = NewSpeculativeApp(shortCaptured);
                using (Timer shortTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(shortApp, shortTimer);
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, "hello world xyz", false, false, true);
                    };
                    apply.Invoke(shortApp, new object[] { LiveUpdate("hello world", "xyz", "hello world", true) });
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, "z", false, false, true);
                    };
                    apply.Invoke(shortApp, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    AgainAfterTheWait(shortApp, LiveUpdate("hello world", "abc", "", false));
                    if (shortCaptured.Count != 1
                        || !(bool)type.GetField("_liveTypingDiverged", fields).GetValue(shortApp))
                        throw new Exception("a 1-char UIA tail must block backspaces and diverge");
                }

                List<string> retryCaptured = new List<string>();
                TrayApp retryApp = NewSpeculativeApp(retryCaptured);
                using (Timer retryTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(retryApp, retryTimer);
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, "hello world xyz", false, false, true);
                    };
                    apply.Invoke(retryApp, new object[] { LiveUpdate("hello world", "xyz", "hello world", true) });
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(false, false, "", false);
                    };
                    apply.Invoke(retryApp, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    if (retryCaptured.Count != 1)
                        throw new Exception("an unverified UIA tail must skip (not send) backspaces");
                    if ((bool)type.GetField("_liveTypingDiverged", fields).GetValue(retryApp))
                        throw new Exception("an unverified UIA tail must not mark divergence");
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, "hello world xyz", false, false, true);
                    };
                    apply.Invoke(retryApp, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    if (retryCaptured.Count != 2 || retryCaptured[1] != "3|abc")
                        throw new Exception("a later verified tail sends the held backspace patch");
                }
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                ImeState.ProbeOverride = null;
            }
        }

        // Finding #17: the mapped facts must carry the chosen GPU's integrated flag so
        // unified-memory RAM gating works end-to-end. A fresh cached value also returns
        // without probing (the non-blocking HardwareFacts path).
        private static void HardwareFactsSetsIntegratedGpu()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Murmur.App.Hardware.HardwareProfile integrated = new Murmur.App.Hardware.HardwareProfile();
            integrated.Backends.VulkanUsable = true;
            Murmur.App.Hardware.GpuProfile igpu = new Murmur.App.Hardware.GpuProfile();
            igpu.Name = "Integrated GPU";
            igpu.VulkanUsable = true;
            igpu.Integrated = true;
            igpu.DedicatedVideoMiB = 0;
            igpu.VendorId = 0x8086;
            igpu.DeviceId = 0x1234;
            integrated.Gpus.Add(igpu);
            Murmur.App.Local.LocalHardwareFacts facts = HardwareFactsMapping.From(integrated);
            if (!facts.IntegratedGpu) throw new Exception("integrated GPU must set facts.IntegratedGpu");
            if (!facts.Known || !facts.VulkanUsable) throw new Exception("integrated facts stay known and usable");

            Murmur.App.Hardware.HardwareProfile discrete = new Murmur.App.Hardware.HardwareProfile();
            discrete.Backends.VulkanUsable = true;
            Murmur.App.Hardware.GpuProfile dgpu = new Murmur.App.Hardware.GpuProfile();
            dgpu.Name = "Discrete GPU";
            dgpu.VulkanUsable = true;
            dgpu.Integrated = false;
            dgpu.DedicatedVideoMiB = 8192;
            dgpu.VendorId = 0x10DE;
            dgpu.DeviceId = 0x5678;
            discrete.Gpus.Add(dgpu);
            Murmur.App.Local.LocalHardwareFacts discreteFacts = HardwareFactsMapping.From(discrete);
            if (discreteFacts.IntegratedGpu) throw new Exception("discrete GPU must not set facts.IntegratedGpu");
            if (HardwareFactsMapping.From(null).IntegratedGpu)
                throw new Exception("no GPU must not set facts.IntegratedGpu");

            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            Type type = typeof(TrayApp);
            type.GetField("_factsLock", fields).SetValue(app, new object());
            type.GetField("_facts", fields).SetValue(app, facts);
            type.GetField("_factsAtUtc", fields).SetValue(app, DateTime.UtcNow);
            object cached = type.GetMethod("HardwareFacts", fields).Invoke(app, null);
            if (!Object.ReferenceEquals(cached, facts))
                throw new Exception("fresh cached hardware facts return without probing");
        }

        // Wave-2: BuildLocalConfig maps LocalModelMode onto LocalModelPreset for every mode.
        private static void BuildLocalConfigMapsPreset()
        {
            MethodInfo build = typeof(TrayApp).GetMethod("BuildLocalConfig",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (build == null) throw new Exception("BuildLocalConfig not found");
            LocalModelMode[] modes = new[] { LocalModelMode.Auto, LocalModelMode.Fastest, LocalModelMode.BestQuality, LocalModelMode.Specific };
            Murmur.App.Local.LocalModelPreset[] presets = new[] {
                Murmur.App.Local.LocalModelPreset.Auto, Murmur.App.Local.LocalModelPreset.Fastest,
                Murmur.App.Local.LocalModelPreset.BestQuality, Murmur.App.Local.LocalModelPreset.Specific };
            for (int i = 0; i < modes.Length; i++)
            {
                Murmur.App.Core.AppSettings settings = new Murmur.App.Core.AppSettings();
                settings.LocalModelMode = modes[i];
                settings.ModelsDirectory = Path.GetTempPath();
                object config = build.Invoke(null, new object[] { settings, new Murmur.App.Core.TextRules() });
                object preset = config.GetType().GetField("Preset").GetValue(config);
                if (!preset.Equals(presets[i]))
                    throw new Exception("BuildLocalConfig must map " + modes[i] + " to " + presets[i] + " (got " + preset + ")");
                if (!Murmur.App.Settings.EngineSetup.ToLocalModelPreset(modes[i]).Equals(presets[i]))
                    throw new Exception("preset mapping for " + modes[i]);
                Check(Murmur.App.Files.FileTranscriptionEngine.BuildConfig(settings, null, "unused.exe").Preset == presets[i], "files use the same choice: " + modes[i]);
            }
        }

        // Wave-2/Astra Q10+Q4: the first live-typed text and the final delivery text get the
        // identical caret formatting; a password tail discards all captured context.
        private static void CaretFormattingConsistencyAndPasswordSkip()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            try
            {
                // Live path: nothing typed yet, so the first speculative send is caret-formatted.
                List<string> captured = new List<string>();
                TrayApp app = NewSpeculativeApp(captured);
                type.GetField("_textRules", fields).SetValue(app, new Murmur.App.Core.TextRules());
                type.GetField("_takeTextBeforeCaret", fields).SetValue(app, "Dear team");
                using (Timer typeTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                    type.GetMethod("ApplyLivePreviewUpdate", fields)
                        .Invoke(app, new object[] { LiveUpdate("Hello world", "", "Hello world", true) });
                }
                if (captured.Count != 1 || captured[0] != "0| hello world")
                    throw new Exception("first live-typed text must be caret-formatted (got \"" + (captured.Count > 0 ? captured[0] : "") + "\")");
                string liveText = captured[0].Substring(2);
                // Final path: DeliverTake applies the same helper to the authoritative text.
                object finalText = type.GetMethod("FormatDeliveryTextForCaret", fields)
                    .Invoke(app, new object[] { "Hello world", false });
                if ((string)finalText != liveText)
                    throw new Exception("caret formatting must stay consistent between live and final text");

                // Probe path (positive): a verified non-password tail captures caret text and
                // title context terms for the take.
                TrayApp probeApp = NewContextProbeApp(type, fields);
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                {
                    return new UiaTextTailResult(true, false, "Dear team", false, false, true);
                };
                UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { return "Program.cs - Editor"; };
                type.GetMethod("BeginTakeContextSnapshot", fields).Invoke(probeApp, new object[] { 9 });
                string beforeCaret = null;
                for (int i = 0; i < 60 && beforeCaret == null; i++)
                {
                    // The context snapshot is published atomically via Post on the
                    // UI thread, so pump messages while polling for it.
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                    beforeCaret = (string)type.GetField("_takeTextBeforeCaret", fields).GetValue(probeApp);
                }
                if (beforeCaret != "Dear team")
                    throw new Exception("context probe must capture the verified caret tail");
                string[] contextTerms = (string[])type.GetField("_takeContextTerms", fields).GetValue(probeApp);
                if (contextTerms == null || Array.IndexOf(contextTerms, "Program.cs") < 0)
                    throw new Exception("context probe must extract title terms for the take");

                // Probe path (password): Astra Q4 discards ALL context, caret text included.
                TrayApp passwordApp = NewContextProbeApp(type, fields);
                UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                {
                    return new UiaTextTailResult(true, false, "secret tail", false, true, false);
                };
                type.GetMethod("BeginTakeContextSnapshot", fields).Invoke(passwordApp, new object[] { 9 });
                for (int i = 0; i < 35; i++)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(20);
                }
                if (type.GetField("_takeTextBeforeCaret", fields).GetValue(passwordApp) != null
                    || type.GetField("_takeContextTerms", fields).GetValue(passwordApp) != null)
                    throw new Exception("a password tail must discard all caret/context for the take");
                // With the context discarded, delivery formatting is a no-op.
                type.GetField("_textRules", fields).SetValue(passwordApp, new Murmur.App.Core.TextRules());
                object skipped = type.GetMethod("FormatDeliveryTextForCaret", fields)
                    .Invoke(passwordApp, new object[] { "Hello world", false });
                if ((string)skipped != "Hello world")
                    throw new Exception("caret formatting must skip password targets");
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                UiaPasswordCheck.WindowTitleOverride = null;
                ImeState.ProbeOverride = null;
            }
        }

        private static TrayApp NewContextProbeApp(Type type, BindingFlags fields)
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            Control ui = new Control();
            ui.CreateControl();
            type.GetField("_ui", fields).SetValue(app, ui);
            type.GetField("_settings", fields).SetValue(app, new Murmur.App.Core.AppSettings());
            type.GetField("_textRules", fields).SetValue(app, new Murmur.App.Core.TextRules());
            type.GetField("_textRulesPath", fields).SetValue(app,
                Path.Combine(Path.GetTempPath(), "murmur-wiring-missing-rules.json"));
            type.GetField("_takeId", fields).SetValue(app, 9);
            Murmur.App.Core.TakeTarget target = new Murmur.App.Core.TakeTarget();
            target.Window = new IntPtr(0x777);
            target.Focus = new IntPtr(0x778);
            type.GetField("_takeTarget", fields).SetValue(app, target);
            return app;
        }

        // Wave-2/Astra Q1-Q3: verified UIA chars cap backspaces (16 verified blocks 24+), and
        // a ForeignInputGeneration change aborts a delayed patch send before SendInput.
        private static void VerifiedTailCapAndForeignGenerationAbort()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            // Direct patcher cap: 16 verified chars must block a 21+ backspace patch.
            LiveSpeculativePatcher patcher = new LiveSpeculativePatcher();
            bool diverged;
            LivePatchPlan first = patcher.PlanUpdate("hello world", "abcdefghijklmnopqrstuvwx",
                LiveTargetTier.TierA_Verified, true, out diverged, -1);
            if (diverged) throw new Exception("initial speculative plan must not diverge");
            patcher.RecordApplied(first.Backspaces, first.InsertText);
            patcher.PlanUpdate("hello world", "abc", LiveTargetTier.TierA_Verified, true, out diverged, 16);
            if (!diverged) throw new Exception("16 verified UIA chars must cap backspaces below a 24-char rewrite");

            try
            {
                // Wiring cap: with only the last 16 typed chars UIA-verified, the destructive
                // patch is held (no send) instead of backspacing past the verified region.
                List<string> captured = new List<string>();
                TrayApp app = NewSpeculativeApp(captured);
                using (Timer typeTimer = new Timer())
                {
                    type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                    MethodInfo apply = type.GetMethod("ApplyLivePreviewUpdate", fields);
                    apply.Invoke(app, new object[] { LiveUpdate("hello world", "abcdefghijklmnopqrstuvwx", "hello world", true) });
                    if (captured.Count != 1) throw new Exception("append-only speculative patch must send");
                    string typedText = "hello world abcdefghijklmnopqrstuvwx";
                    string tail16 = typedText.Substring(typedText.Length - 16);
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        return new UiaTextTailResult(true, false, tail16, false, false, true);
                    };
                    apply.Invoke(app, new object[] { LiveUpdate("hello world", "abc", "", false) });
                    if (captured.Count != 1)
                        throw new Exception("16 verified UIA chars must block a 24-char backspace patch in wiring");
                    if ((bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                        throw new Exception("a verified-char cap holds the patch without marking divergence");
                }
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                ImeState.ProbeOverride = null;
            }

            // Foreign generation: the predicate BeginLiveTailPatch passes to SendPatch flips
            // when foreign input lands during the delivery watch, aborting before SendInput.
            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { });
            try
            {
                TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
                FieldInfo inputField = type.GetField("_input", fields);
                inputField.SetValue(app, hook);
                hook.SetDeliveryWatch(true);
                if (!hook.DeliveryWatchActive) throw new Exception("delivery watch must activate for the tail patch");
                long expectedGen = hook.ForeignInputGeneration;
                InvokeHookKeyboardForWiring(hook, 0x43);
                if (hook.ForeignInputGeneration == expectedGen)
                    throw new Exception("foreign input during the delivery watch must bump the generation");
                Func<bool> shouldAbort = delegate
                {
                    ShortcutHook input = (ShortcutHook)inputField.GetValue(app);
                    return input != null && input.ForeignInputGeneration != expectedGen;
                };
                if (!shouldAbort()) throw new Exception("delayed patch abort predicate must fire after foreign input");
                if (UnicodeTextInjector.SendPatch(0, "hello", shouldAbort))
                    throw new Exception("foreign generation change must abort the delayed patch before SendInput");
                type.GetMethod("CancelPendingLivePatch", fields).Invoke(app, null);
                if (hook.DeliveryWatchActive)
                    throw new Exception("cancelling the pending patch must clear the delivery watch");
            }
            finally
            {
                hook.SetDeliveryWatch(false);
                hook.Dispose();
            }
        }

        private static void InvokeHookKeyboardForWiring(ShortcutHook hook, int vk)
        {
            IntPtr memory = Marshal.AllocHGlobal(32);
            try
            {
                for (int i = 0; i < 32; i++) Marshal.WriteByte(memory, i, 0);
                Marshal.WriteInt32(memory, 0, vk);
                MethodInfo callback = typeof(ShortcutHook).GetMethod("KeyboardCallback", BindingFlags.Instance | BindingFlags.NonPublic);
                if (callback == null) throw new Exception("keyboard hook callback exists");
                callback.Invoke(hook, new object[] { 0, new IntPtr(0x100), memory });
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        // Wave-2: sealed background chunks tile contiguously and join with TextJoin; any gap,
        // suspect entry or tail failure falls back (null) to a full transcribe.
        private static void BackgroundChunkCacheTilingAndFallback()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            Type entryType = type.GetNestedType("CachedChunkEntry", BindingFlags.NonPublic);
            if (entryType == null) throw new Exception("CachedChunkEntry not found");
            MethodInfo validate = type.GetMethod("ValidatedCachedChunkEnd",
                BindingFlags.NonPublic | BindingFlags.Static, null,
                new Type[] { typeof(List<>).MakeGenericType(entryType), typeof(int), typeof(Murmur.App.Local.AsrStyle) }, null);
            MethodInfo join = type.GetMethod("JoinCachedChunkTexts", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo cachedFinal = type.GetMethod("TryTranscribeWithCachedChunks", fields);

            object first = NewCachedEntry(entryType, 7, 0, 480000, "hello world", false, false);
            object second = NewCachedEntry(entryType, 7, 480000, 960000, "world today", false, false);
            System.Collections.IList entries = NewCachedEntryList(entryType);
            entries.Add(first);
            entries.Add(second);
            int end = (int)validate.Invoke(null, new object[] { entries, 7, Murmur.App.Local.AsrStyle.Clean });
            if (end != 960000) throw new Exception("contiguous cached chunks must validate to the last core end");
            string joined = (string)join.Invoke(null, new object[] { entries });
            if (joined != "hello world today")
                throw new Exception("cached chunk texts must join with the TextJoin seam join (got \"" + joined + "\")");

            System.Collections.IList gap = NewCachedEntryList(entryType);
            gap.Add(NewCachedEntry(entryType, 7, 0, 480000, "hello world", false, false));
            gap.Add(NewCachedEntry(entryType, 7, 480001, 960000, "today", false, false));
            if ((int)validate.Invoke(null, new object[] { gap, 7, Murmur.App.Local.AsrStyle.Clean }) != -1)
                throw new Exception("a one-sample gap in cached chunks must invalidate the cache");

            System.Collections.IList suspect = NewCachedEntryList(entryType);
            suspect.Add(NewCachedEntry(entryType, 7, 0, 480000, "loop loop loop", true, false));
            if ((int)validate.Invoke(null, new object[] { suspect, 7, Murmur.App.Local.AsrStyle.Clean }) != -1)
                throw new Exception("a suspect cached chunk must invalidate the cache");
            if ((int)validate.Invoke(null, new object[] { entries, 8, Murmur.App.Local.AsrStyle.Clean }) != -1)
                throw new Exception("cached chunks must never cross takes");
            if ((int)validate.Invoke(null, new object[] { entries, 7, Murmur.App.Local.AsrStyle.Verbatim }) != -1)
                throw new Exception("cached chunks must match the current style");

            // Fallback: a gap (or a failing tail decode with no transcriber) yields null so
            // the caller runs the authoritative full Transcribe instead.
            float[] pcm = new float[1000000];
            object gapResult = cachedFinal.Invoke(NewBareTrayApp(type, fields),
                new object[] { 7, pcm, gap, null, new string[0], Murmur.App.Local.AsrStyle.Clean });
            if (gapResult != null) throw new Exception("a gapped chunk cache must fall back to a full decode");
            object errorResult = cachedFinal.Invoke(NewBareTrayApp(type, fields),
                new object[] { 7, pcm, entries, null, new string[0], Murmur.App.Local.AsrStyle.Clean });
            if (errorResult != null) throw new Exception("a failing cached tail decode must fall back to a full decode");
        }

        // A Cohere plan chunks sealed background audio at 34 s even before any load has
        // reported MaxAudioMs (still 0), matching AsrWorker.TranscribeCore; a non-Cohere
        // plan keeps the proven 30 s chunking in the same unloaded state.
        private static void CohereChunkSecondsWhenMaxAudioUnknown()
        {
            MethodInfo chunkSeconds = typeof(TrayApp).GetMethod("ChunkSecondsForLocal",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (chunkSeconds == null) throw new Exception("ChunkSecondsForLocal not found");
            string root = Path.Combine(Path.GetTempPath(), "murmur-wiring-chunk-" + Guid.NewGuid().ToString("N"));
            try
            {
                string cohereModels = WriteChunkTestModels(root, "cohere-transcribe-2.0-Q4_K_M.gguf");
                using (Murmur.App.Local.LocalTranscriber cohere = NewChunkTestLocal(cohereModels))
                {
                    if (cohere.MaxAudioMs != 0)
                        throw new Exception("unloaded Cohere transcriber must report MaxAudioMs == 0");
                    double seconds = (double)chunkSeconds.Invoke(null, new object[] { cohere });
                    if (seconds != 34.0)
                        throw new Exception("Cohere with MaxAudioMs == 0 must chunk at 34 s (got " + seconds + ")");
                }
                string parakeetModels = WriteChunkTestModels(root + "-para", "parakeet-unified-en-0.6b-Q8_0.gguf");
                using (Murmur.App.Local.LocalTranscriber parakeet = NewChunkTestLocal(parakeetModels))
                {
                    if (parakeet.MaxAudioMs != 0)
                        throw new Exception("unloaded Parakeet transcriber must report MaxAudioMs == 0");
                    double seconds = (double)chunkSeconds.Invoke(null, new object[] { parakeet });
                    if (seconds != 30.0)
                        throw new Exception("non-Cohere with MaxAudioMs == 0 must chunk at 30 s (got " + seconds + ")");
                }
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                try { Directory.Delete(root + "-para", true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static string WriteChunkTestModels(string root, string modelFileName)
        {
            string models = Path.Combine(root, "models");
            string modelDir = Path.Combine(models, "m");
            Directory.CreateDirectory(modelDir);
            File.WriteAllBytes(Path.Combine(modelDir, modelFileName), new byte[1024]);
            string runtimeDir = Path.Combine(models, "runtime", Murmur.App.Local.LocalRuntime.FolderName);
            Directory.CreateDirectory(runtimeDir);
            File.WriteAllBytes(Path.Combine(runtimeDir, Murmur.App.Local.LocalRuntime.LibraryName), new byte[1]);
            return models;
        }

        private static Murmur.App.Local.LocalTranscriber NewChunkTestLocal(string models)
        {
            Murmur.App.Local.LocalTranscriber local = new Murmur.App.Local.LocalTranscriber(
                delegate
                {
                    return new Murmur.App.Local.LocalHardwareFacts
                    {
                        Known = true,
                        VulkanUsable = true,
                        FreeVramMiB = 6000,
                        Key = "test"
                    };
                });
            Murmur.App.Local.LocalEngineConfig config = new Murmur.App.Local.LocalEngineConfig();
            config.WorkerPath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            config.WorkerArguments = new[] { "--asr-worker" };
            config.ModelsRoot = models;
            config.IdleMinutes = 1;
            local.Configure(config);
            return local;
        }

        private static TrayApp NewBareTrayApp(Type type, BindingFlags fields)
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            return app;
        }

        private static object NewCachedEntry(Type entryType, int takeId, int coreStart, int coreEnd,
            string text, bool suspect, bool truncated)
        {
            return Activator.CreateInstance(entryType, takeId, coreStart, coreEnd, text,
                "fake-model", "vulkan", Murmur.App.Local.AsrStyle.Clean, suspect, truncated);
        }

        private static System.Collections.IList NewCachedEntryList(Type entryType)
        {
            Type listType = typeof(List<>).MakeGenericType(entryType);
            return (System.Collections.IList)Activator.CreateInstance(listType);
        }

        // Wave-2: a twice-observed correction surfaces as the 1-click tray Learn item, and
        // accepting it saves a clean replacement rule (dismiss/accept silence the pair).
        private static void CorrectionLearnerTraySuggestionAndSave()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = typeof(TrayApp);
            Murmur.App.Core.CorrectionLearner learner = new Murmur.App.Core.CorrectionLearner();
            learner.ObserveEdit("I use wasapi for audio", "I use WASAPI for audio");
            List<Murmur.App.Core.CorrectionSuggestion> ready =
                learner.ObserveEdit("Please use wasapi today", "Please use WASAPI today");
            if (ready.Count != 1 || ready[0].Heard != "wasapi" || ready[0].Replacement != "WASAPI" || ready[0].Count < 2)
                throw new Exception("a twice-observed correction must suggest exactly once");



            string rulesPath = Path.Combine(Path.GetTempPath(), "murmur-wiring-rules-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                TextRules rules = new TextRules();
                rules.Replacements.Add(new ReplacementRule { From = "wasapi", To = "WASAPI", Enabled = false });
                rules.Save(rulesPath);
                TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
                type.GetField("_correctionLearner", fields).SetValue(app, learner);
                type.GetField("_pendingLearnSuggestion", fields).SetValue(app, ready[0]);
                type.GetField("_settings", fields).SetValue(app, new Murmur.App.Core.AppSettings());
                type.GetField("_log", fields).SetValue(app, TestLog());
                type.GetField("_textRulesPath", fields).SetValue(app, rulesPath);
                List<Murmur.App.Ui.TrayItem> menu = (List<Murmur.App.Ui.TrayItem>)
                    type.GetMethod("BuildMenu", fields).Invoke(app, null);
                Murmur.App.Ui.TrayItem learnItem = null;
                bool hasDismiss = false;
                foreach (Murmur.App.Ui.TrayItem item in menu)
                {
                    if (item.Text != null && item.Text.StartsWith("Learn:", StringComparison.Ordinal)) learnItem = item;
                    if (item.Text == "Dismiss suggestion") hasDismiss = true;
                }
                if (learnItem == null || !hasDismiss)
                    throw new Exception("a ready correction must appear at the top of the tray menu with a dismiss item");
                if (learnItem.Text != "Learn: \"wasapi\" \u2192 \"WASAPI\"")
                    throw new Exception("learn menu text must name the correction (got \"" + learnItem.Text + "\")");
                learnItem.OnClick();
                if (type.GetField("_pendingLearnSuggestion", fields).GetValue(app) != null)
                    throw new Exception("accepting a suggestion must clear the pending suggestion");
                if (learner.PendingSuggestions.Count != 0)
                    throw new Exception("accepting a suggestion must silence the pair in the learner");
                Murmur.App.Core.TextRules saved = Murmur.App.Core.TextRules.Load(rulesPath);
                bool found = false;
                foreach (Murmur.App.Core.ReplacementRule rule in saved.Replacements)
                    if (rule.From == "wasapi" && rule.To == "WASAPI" && rule.Enabled) found = true;
                Check(found && saved.Replacements.Count == 1, "tray Learn re-enables an existing disabled rule without duplicating it");

                learner.ObserveEdit("please say mama now", "please say Murmur now");
                ready = learner.ObserveEdit("please open mama today", "please open Murmur today");
                Check(ready.Count == 1 && ready[0].Heard == "mama", "a repeated common word is offered in the tray");
                Set(app, "_pendingLearnSuggestion", ready[0]);
                string beforeReview = File.ReadAllText(rulesPath);
                learnItem = ((List<Murmur.App.Ui.TrayItem>)Call(app, "BuildMenu")).Find(
                    delegate(Murmur.App.Ui.TrayItem item) { return item.Text != null && item.Text.StartsWith("Learn:", StringComparison.Ordinal); });
                Check(learnItem != null, "the common word appears in the Learn menu item");
                try
                {
                    learnItem.OnClick();
                    Check(Get<Form>(app, "_trayDialog") is Murmur.App.Settings.CorrectionReviewDialog,
                        "tray Learn opens review for a common word");
                    Check(File.ReadAllText(rulesPath) == beforeReview && learner.PendingSuggestions.Count == 1,
                        "opening review leaves the rules and the pending common word intact");
                }
                finally
                {
                    Form review = Get<Form>(app, "_trayDialog");
                    if (review != null) review.Close();
                }
            }
            finally
            {
                try { File.Delete(rulesPath); }
                catch (Exception) { }
            }
        }

        private static void ExtraTranscriptionsHonorCancelEpoch()
        {
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                Int16SegmentWriter source = delegate { throw new Exception("cancelled audio must not be read"); };
                object gate = typeof(LocalTranscriber).GetField("gate", Private).GetValue(local);
                long staleEpoch = local.CurrentCancelEpoch;
                local.Cancel();
                LocalOutcome staleFloat = null, staleInt16 = null;
                Thread stale = new Thread(delegate()
                {
                    staleFloat = local.Transcribe(new float[100], null, staleEpoch);
                    staleInt16 = local.TranscribeInt16(source, 100, null, staleEpoch);
                });
                lock (gate)
                {
                    stale.Start();
                    Check(stale.Join(3000), "stale supplemental transcription returns without waiting for the engine gate");
                }
                Check(staleFloat.Error == AsrError.Cancelled && staleInt16.Error == AsrError.Cancelled,
                    "both supplemental audio forms honor cancellation from before transcription");

                long queuedEpoch = local.CurrentCancelEpoch;
                LocalOutcome queued = null;
                Thread waiter = new Thread(delegate() { queued = local.TranscribeInt16(source, 100, null, queuedEpoch); });
                bool reachedGate;
                lock (gate)
                {
                    waiter.Start();
                    reachedGate = System.Threading.SpinWait.SpinUntil(delegate
                    {
                        return (waiter.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
                    }, 3000);
                    local.Cancel();
                }
                Check(waiter.Join(3000) && reachedGate && queued.Error == AsrError.Cancelled,
                    "supplemental transcription rechecks cancellation after waiting for the engine gate");
            }
        }

        private static void IdleTimerStopsWhenIdle()
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            typeof(TrayApp).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(app, new Murmur.App.Core.AppSettings());
            Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
            typeof(TrayApp).GetField("_takeAudio", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(app, audio);
            MethodInfo schedule = typeof(TrayApp).GetMethod("ScheduleIdleCheck", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo timerField = typeof(TrayApp).GetField("_idleTimer", BindingFlags.Instance | BindingFlags.NonPublic);

            // Completely idle (no rescue audio) -> no timer created/enabled.
            schedule.Invoke(app, null);
            Timer t = (Timer)timerField.GetValue(app);
            if (t != null && t.Enabled) throw new Exception("idle timer must stay stopped when nothing needs expiry");

            // Retained rescue audio -> arms one-shot timer.
            audio.Begin(1);
            audio.Append(new short[] { 1000, -1000 }, 0, 2);
            audio.End();
            audio.KeepForRescue(1);
            schedule.Invoke(app, null);
            t = (Timer)timerField.GetValue(app);
            if (t == null || !t.Enabled) throw new Exception("idle timer should arm when rescue audio is retained");

            // Discarding rescue audio -> stops idle timer again (0 idle wakeups).
            audio.Discard();
            schedule.Invoke(app, null);
            if (t.Enabled) throw new Exception("idle timer must stop once rescue audio is discarded");
            t.Dispose();
        }

        private static Murmur.App.Local.LocalOutcome Wave3Outcome(string text, bool ok, bool suspect, bool truncated)
        {
            Murmur.App.Local.LocalOutcome outcome = new Murmur.App.Local.LocalOutcome();
            outcome.Ok = ok;
            outcome.Text = text;
            outcome.Suspect = suspect;
            outcome.Truncated = truncated;
            return outcome;
        }

        // Wave-3 #2/#4 + Int16 sound check: long-stream recovery is evidence-based (0 ms on
        // healthy streams), the speculative adopt deadline clamps to [1500, 4500], and
        // HasSoundInt16 mirrors the float32 HasSound windows without a copy.
        private static void Wave3LongStreamRecoveryAndAdoptDeadline()
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            Type type = typeof(TrayApp);
            MethodInfo recover = type.GetMethod("ShouldRecoverLongStreamFinal", flags);
            if (recover == null) throw new Exception("ShouldRecoverLongStreamFinal not found");
            MethodInfo adoptWait = type.GetMethod("ComputeSpeculativeAdoptWaitMs", flags);
            if (adoptWait == null) throw new Exception("ComputeSpeculativeAdoptWaitMs not found");
            MethodInfo hasSound = type.GetMethod("HasSoundInt16", flags);
            if (hasSound == null) throw new Exception("HasSoundInt16 not found");

            StringBuilder many = new StringBuilder();
            for (int i = 0; i < 40; i++) many.Append("word ");
            string healthy = many.ToString().Trim();
            // Healthy long stream: 40 words over 20 s voiced (1000 speech frames) -> no recovery.
            if ((bool)recover.Invoke(null, new object[] { Wave3Outcome(healthy, true, false, false), 320000, 1000 }))
                throw new Exception("a healthy long stream must not trigger offline recovery");
            if (!(bool)recover.Invoke(null, new object[] { Wave3Outcome(healthy, true, false, true), 320000, 1000 }))
                throw new Exception("a truncated long stream must trigger offline recovery");
            if (!(bool)recover.Invoke(null, new object[] { Wave3Outcome(healthy, true, true, false), 320000, 1000 }))
                throw new Exception("a suspect long stream must trigger offline recovery");
            if (!(bool)recover.Invoke(null, new object[] { Wave3Outcome("", true, false, false), 320000, 1000 }))
                throw new Exception("an empty long stream must trigger offline recovery");
            if (!(bool)recover.Invoke(null, new object[] { null, 320000, 1000 }))
                throw new Exception("a null long stream must trigger offline recovery");
            if (!(bool)recover.Invoke(null, new object[] { Wave3Outcome(healthy, false, false, false), 320000, 1000 }))
                throw new Exception("a failed long stream must trigger offline recovery");
            // Sparse output: 2 words over 10 s voiced (500 speech frames) -> recovery.
            if (!(bool)recover.Invoke(null, new object[] { Wave3Outcome("yes okay", true, false, false), 160000, 500 }))
                throw new Exception("sparse long-stream output must trigger offline recovery");
            // Quiet dictation: zero measured speech frames means sparsity alone is
            // not evidence of a bad stream, so no redundant offline decode.
            if ((bool)recover.Invoke(null, new object[] { Wave3Outcome("yes okay", true, false, false), 160000, 0 }))
                throw new Exception("quiet dictation (speechFrames == 0) must not trigger recovery for sparsity alone");
            // Unknown evidence (speechFrames < 0): fall back to total duration.
            if (!(bool)recover.Invoke(null, new object[] { Wave3Outcome("yes okay", true, false, false), 160000, -1 }))
                throw new Exception("unknown speech evidence (speechFrames < 0) must fall back to duration for recovery");
            // Short speech: 2 words over 4 s voiced is below the 6 s evidence threshold.
            if ((bool)recover.Invoke(null, new object[] { Wave3Outcome("yes okay", true, false, false), 64000, 200 }))
                throw new Exception("short sparse speech must not trigger long-stream recovery");

            // Adopt deadline: last-decode scaling (x3) and length scaling, both clamped.
            CheckAdoptWait(adoptWait, 0, 0.0, 1500);
            CheckAdoptWait(adoptWait, 16000, 100.0, 1500);
            CheckAdoptWait(adoptWait, 16000, 1000.0, 3000);
            CheckAdoptWait(adoptWait, 16000, 10000.0, 4500);
            CheckAdoptWait(adoptWait, 320000, 0.0, 2000);
            CheckAdoptWait(adoptWait, 1600000, 0.0, 4500);
            CheckAdoptWait(adoptWait, -5, -1.0, 1500);
            int[] lengths = new int[] { 0, 16000, 160000, 320000, 1600000, 14400000 };
            double[] decodes = new double[] { 0.0, 10.0, 250.0, 1000.0, 5000.0, 60000.0 };
            for (int i = 0; i < lengths.Length; i++)
                for (int j = 0; j < decodes.Length; j++)
                {
                    int wait = (int)adoptWait.Invoke(null, new object[] { lengths[i], decodes[j] });
                    if (wait < 1500 || wait > 4500)
                        throw new Exception("speculative adopt wait must clamp to [1500, 4500] (got " + wait + ")");
                }

            if ((bool)hasSound.Invoke(null, new object[] { null })) throw new Exception("null Int16 audio has no sound");
            if ((bool)hasSound.Invoke(null, new object[] { new short[0] })) throw new Exception("empty Int16 audio has no sound");
            if ((bool)hasSound.Invoke(null, new object[] { new short[16000] })) throw new Exception("silent Int16 audio has no sound");
            short[] quiet = new short[16000];
            for (int i = 0; i < quiet.Length; i++) quiet[i] = 100;
            if ((bool)hasSound.Invoke(null, new object[] { quiet })) throw new Exception("sub-threshold Int16 noise has no sound");
            short[] loud = new short[16000];
            for (int i = 0; i < loud.Length; i++) loud[i] = 12000;
            if (!(bool)hasSound.Invoke(null, new object[] { loud })) throw new Exception("loud Int16 audio must report sound");
            short[] tailLoud = new short[32000];
            for (int i = 16000; i < tailLoud.Length; i++) tailLoud[i] = 12000;
            if (!(bool)hasSound.Invoke(null, new object[] { tailLoud })) throw new Exception("a loud second window must report sound");
        }

        private static void CheckAdoptWait(MethodInfo adoptWait, int sampleCount, double lastDecodeMs, int expected)
        {
            int wait = (int)adoptWait.Invoke(null, new object[] { sampleCount, lastDecodeMs });
            if (wait != expected)
                throw new Exception("ComputeSpeculativeAdoptWaitMs(" + sampleCount + ", " + lastDecodeMs + ") must be " + expected + " (got " + wait + ")");
        }

        private static short[] MakeWave3Tone(int count)
        {
            short[] samples = new short[count];
            for (int i = 0; i < count; i++)
            {
                double value = 0.2 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 16000.0);
                samples[i] = (short)Math.Round(value * 32768.0);
            }
            return samples;
        }

        private static TrayApp NewWave3ActivityApp(Type type, BindingFlags fields, Murmur.App.Audio.TakeAudioBuffer buffer)
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            type.GetField("_takeAudio", fields).SetValue(app, buffer);
            type.GetField("_takeId", fields).SetValue(app, 7);
            type.GetField("_takeLocal", fields).SetValue(app, true);
            type.GetField("_livePreviewTakeId", fields).SetValue(app, 7);
            type.GetField("_speculativeLock", fields).SetValue(app, new object());
            type.GetField("_cachedChunkLock", fields).SetValue(app, new object());
            type.GetField("_speculativePauseEpoch", fields).SetValue(app, 0);
            type.GetField("_speculativeAttemptedEpoch", fields).SetValue(app, -1);
            type.GetField("_livePreviewCancellation", fields).SetValue(app, new System.Threading.CancellationTokenSource());
            return app;
        }

        // Wave-3 #2 (activity): a >= 400 ms pause on the O(1) snapshot sets the speculative
        // flags and claims a run from the tick path; speech resume cancels that run and
        // advances the epoch at once, unless the latest Silero verdict says silence.
        private static void Wave3ActivityPauseTriggersSpeculativeAndResumeCancels()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags pub = BindingFlags.Instance | BindingFlags.Public;
            Type type = typeof(TrayApp);
            MethodInfo apply = type.GetMethod("ApplyActivitySnapshot", fields);
            if (apply == null) throw new Exception("ApplyActivitySnapshot not found");
            MethodInfo maybeStart = type.GetMethod("MaybeStartSpeculativeFinal", fields);
            if (maybeStart == null) throw new Exception("MaybeStartSpeculativeFinal not found");
            MethodInfo claim = type.GetMethod("ClaimSpeculativeFinal", fields);

            // Part A: pause flags from the snapshot trigger a speculative claim via the tick path.
            Murmur.App.Audio.TakeAudioBuffer buffer = new Murmur.App.Audio.TakeAudioBuffer();
            buffer.Begin(7);
            short[] tone = MakeWave3Tone(32000);
            buffer.Append(tone, 0, tone.Length);
            buffer.Append(new short[8000], 0, 8000);
            Murmur.App.Audio.TakeActivitySnapshot snapshot = buffer.GetActivitySnapshot();
            if (!snapshot.SpeculativePauseDetected || !snapshot.PreviewPauseDetected)
                throw new Exception("500 ms of silence after speech must be a speculative pause");
            TrayApp app = NewWave3ActivityApp(type, fields, buffer);
            apply.Invoke(app, new object[] { snapshot, null });
            if (!(bool)type.GetField("_liveSpeculativePause", fields).GetValue(app)
                || !(bool)type.GetField("_livePauseDetected", fields).GetValue(app))
                throw new Exception("the activity snapshot must set preview/speculative pause on the tick");
            if ((int)type.GetField("_lastSpeechFrames", fields).GetValue(app) != snapshot.SpeechFrames)
                throw new Exception("the tick must remember the last speech-frame count");
            maybeStart.Invoke(app, new object[] { 7, snapshot.TotalSamples, true, new string[0], null });
            object runA = type.GetField("_speculativeFinal", fields).GetValue(app);
            if (runA == null) throw new Exception("a speculative pause on the tick must claim a speculative final");
            System.Threading.ManualResetEventSlim doneA =
                (System.Threading.ManualResetEventSlim)runA.GetType().GetField("Done", pub).GetValue(runA);
            if (!doneA.Wait(5000) || !(bool)runA.GetType().GetField("Completed", pub).GetValue(runA))
                throw new Exception("the tick-claimed speculative worker must complete and signal Done");

            // Part B: speech resume cancels an in-flight speculative run and advances the epoch.
            Murmur.App.Audio.TakeAudioBuffer buffer2 = new Murmur.App.Audio.TakeAudioBuffer();
            buffer2.Begin(7);
            buffer2.Append(tone, 0, tone.Length);
            buffer2.Append(new short[8000], 0, 8000);
            TrayApp app2 = NewWave3ActivityApp(type, fields, buffer2);
            apply.Invoke(app2, new object[] { buffer2.GetActivitySnapshot(), null });
            object runB = claim.Invoke(app2, new object[] { 7, 40000, 0 });
            if (runB == null) throw new Exception("speculative claim for the resume check");
            short[] resumedTone = MakeWave3Tone(1600);
            buffer2.Append(resumedTone, 0, resumedTone.Length);
            Murmur.App.Audio.TakeActivitySnapshot resumed = buffer2.GetActivitySnapshot();
            if (resumed.PauseEpoch != 1 || resumed.SpeculativePauseDetected)
                throw new Exception("resumed speech must bump the buffer pause epoch and clear the pause");
            apply.Invoke(app2, new object[] { resumed, null });
            if (!(bool)runB.GetType().GetField("Cancelled", pub).GetValue(runB))
                throw new Exception("speech resume must cancel the in-flight speculative run");
            if (type.GetField("_speculativeFinal", fields).GetValue(app2) != null
                || (int)type.GetField("_speculativePauseEpoch", fields).GetValue(app2) != 1
                || (int)type.GetField("_lastActivityPauseEpoch", fields).GetValue(app2) != 1
                || (bool)type.GetField("_liveSpeculativePause", fields).GetValue(app2))
                throw new Exception("speech resume must drop the run, advance the epoch and clear the pause flags");

            // Part C: a latest Silero silence verdict wins over activity; once VAD reports
            // speech again, the next activity snapshot cancels the run as usual.
            buffer2.Append(new short[8000], 0, 8000);
            type.GetField("_livePauseDetected", fields).SetValue(app2, true);
            type.GetField("_liveSpeculativePause", fields).SetValue(app2, true);
            type.GetField("_liveVadUsed", fields).SetValue(app2, true);
            type.GetField("_liveVadHasSpeech", fields).SetValue(app2, false);
            type.GetField("_liveVadSilenceUpToSamples", fields).SetValue(app2, buffer2.SampleCount);
            object runC = claim.Invoke(app2, new object[] { 7, buffer2.SampleCount, 1 });
            if (runC == null) throw new Exception("speculative claim for the VAD check");
            buffer2.Append(resumedTone, 0, resumedTone.Length);
            apply.Invoke(app2, new object[] { buffer2.GetActivitySnapshot(), null });
            if ((bool)runC.GetType().GetField("Cancelled", pub).GetValue(runC)
                || !Object.ReferenceEquals(type.GetField("_speculativeFinal", fields).GetValue(app2), runC)
                || !(bool)type.GetField("_liveSpeculativePause", fields).GetValue(app2))
                throw new Exception("Silero VadUsed with no speech must preserve the pause and its speculative run");
            type.GetField("_liveVadHasSpeech", fields).SetValue(app2, true);
            buffer2.Append(resumedTone, 0, resumedTone.Length);
            apply.Invoke(app2, new object[] { buffer2.GetActivitySnapshot(), null });
            if (!(bool)runC.GetType().GetField("Cancelled", pub).GetValue(runC)
                || type.GetField("_speculativeFinal", fields).GetValue(app2) != null
                || (bool)type.GetField("_liveSpeculativePause", fields).GetValue(app2))
                throw new Exception("with VAD speech, resumed activity must cancel the speculative run");
        }

        private static TrayApp NewCommittedOnlyApp(Type type, BindingFlags fields, Queue<string> queue)
        {
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(app, TestLog());
            type.GetField("_liveTypingEligible", fields).SetValue(app, true);
            type.GetField("_liveQueuedCommittedText", fields).SetValue(app, "send the file");
            type.GetField("_liveTypeQueue", fields).SetValue(app, queue);
            type.GetField("_liveTypedBuilder", fields).SetValue(app, new StringBuilder());
            return app;
        }

        // GPT-6.2 P0/P1 leftovers: committed-only prefix break stops live typing,
        // chunk-cache model/backend fingerprint, Silero watermark expiry,
        // long-stream recovery evidence rules, and cancelled-take final abort.
        private static void StreamOwnershipAndRecoveryGuards()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags pub = BindingFlags.Instance | BindingFlags.Public;
            Type type = typeof(TrayApp);

            // Committed-only prefix break: "send the file" -> "send the files today"
            // is a textual prefix but not a word-boundary extension, so live typing
            // must stop with an empty queue instead of appending "s today".
            MethodInfo enqueue = type.GetMethod("EnqueueCleanCommittedForTyping", fields);
            if (enqueue == null) throw new Exception("EnqueueCleanCommittedForTyping not found");
            Queue<string> breakQueue = new Queue<string>(new[] { "pending" });
            TrayApp breakApp = NewCommittedOnlyApp(type, fields, breakQueue);
            enqueue.Invoke(breakApp, new object[] { "send the files today", "" });
            if ((bool)type.GetField("_liveTypingEligible", fields).GetValue(breakApp) || breakQueue.Count != 0)
                throw new Exception("a committed prefix break must disable live typing and clear the queue");

            // A clean word-boundary extension still queues only the new words.
            Queue<string> okQueue = new Queue<string>();
            TrayApp okApp = NewCommittedOnlyApp(type, fields, okQueue);
            enqueue.Invoke(okApp, new object[] { "send the file today", "" });
            if (!(bool)type.GetField("_liveTypingEligible", fields).GetValue(okApp) || okQueue.Count != 1 || okQueue.Peek() != "today")
                throw new Exception("a word-boundary committed extension must queue only the new words");

            // Chunk cache fingerprint: a changed model or backend rejects the cache.
            Type entryType = type.GetNestedType("CachedChunkEntry", BindingFlags.NonPublic);
            Type listType = typeof(List<>).MakeGenericType(entryType);
            MethodInfo validate = type.GetMethod("ValidatedCachedChunkEnd",
                BindingFlags.NonPublic | BindingFlags.Static, null,
                new Type[] { listType, typeof(int), typeof(Murmur.App.Local.AsrStyle), typeof(string), typeof(string) }, null);
            if (validate == null) throw new Exception("plan-aware ValidatedCachedChunkEnd not found");
            System.Collections.IList entries = NewCachedEntryList(entryType);
            entries.Add(NewCachedEntry(entryType, 7, 0, 480000, "hello", false, false));
            entries.Add(NewCachedEntry(entryType, 7, 480000, 960000, "today", false, false));
            if ((int)validate.Invoke(null, new object[] { entries, 7, Murmur.App.Local.AsrStyle.Clean, "other-model", "vulkan" }) != -1)
                throw new Exception("chunk cache must reject entries from a different model");
            if ((int)validate.Invoke(null, new object[] { entries, 7, Murmur.App.Local.AsrStyle.Clean, "fake-model", "cpu" }) != -1)
                throw new Exception("chunk cache must reject entries from a different backend");
            if ((int)validate.Invoke(null, new object[] { entries, 7, Murmur.App.Local.AsrStyle.Clean, "fake-model", "vulkan" }) != 960000)
                throw new Exception("chunk cache must accept entries matching the planned model and backend");
            System.Collections.IList mixed = NewCachedEntryList(entryType);
            mixed.Add(NewCachedEntry(entryType, 7, 0, 480000, "hello", false, false));
            mixed.Add(Activator.CreateInstance(entryType, 7, 480000, 960000, "today",
                "other-model", "vulkan", Murmur.App.Local.AsrStyle.Clean, false, false));
            if ((int)validate.Invoke(null, new object[] { mixed, 7, Murmur.App.Local.AsrStyle.Clean, null, null }) != -1)
                throw new Exception("chunk cache entries must all share the first entry's model/backend");

            // Silero negative-VAD watermark: suppression holds within the classified
            // window + 100 ms grace, then expires so fresh speech cancels the run.
            TrayApp vadApp = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(vadApp, TestLog());
            type.GetField("_speculativeLock", fields).SetValue(vadApp, new object());
            type.GetField("_speculativePauseEpoch", fields).SetValue(vadApp, 0);
            type.GetField("_speculativeAttemptedEpoch", fields).SetValue(vadApp, -1);
            type.GetField("_liveVadUsed", fields).SetValue(vadApp, true);
            type.GetField("_liveVadHasSpeech", fields).SetValue(vadApp, false);
            type.GetField("_liveVadSilenceUpToSamples", fields).SetValue(vadApp, 10000);
            type.GetField("_livePauseDetected", fields).SetValue(vadApp, true);
            type.GetField("_liveSpeculativePause", fields).SetValue(vadApp, true);
            object vadRun = type.GetMethod("ClaimSpeculativeFinal", fields).Invoke(vadApp, new object[] { 7, 32000, 0 });
            if (vadRun == null) throw new Exception("speculative claim for the watermark check");
            MethodInfo applyActivity = type.GetMethod("ApplyActivitySnapshot", fields);
            Murmur.App.Audio.TakeActivitySnapshot within = new Murmur.App.Audio.TakeActivitySnapshot();
            within.TotalSamples = 11600;
            within.SpeechFrames = 500;
            within.TrailingSilenceMs = 0;
            applyActivity.Invoke(vadApp, new object[] { within, null });
            if ((bool)vadRun.GetType().GetField("Cancelled", pub).GetValue(vadRun))
                throw new Exception("a negative VAD verdict must suppress activity inside its watermark window");
            Murmur.App.Audio.TakeActivitySnapshot past = new Murmur.App.Audio.TakeActivitySnapshot();
            past.TotalSamples = 11601;
            past.SpeechFrames = 501;
            past.TrailingSilenceMs = 0;
            applyActivity.Invoke(vadApp, new object[] { past, null });
            if (!(bool)vadRun.GetType().GetField("Cancelled", pub).GetValue(vadRun)
                || type.GetField("_speculativeFinal", fields).GetValue(vadApp) != null
                || (bool)type.GetField("_liveVadUsed", fields).GetValue(vadApp))
                throw new Exception("the negative VAD verdict must expire past watermark + 100 ms so fresh speech cancels the run");

            // Cancelled/superseded take: the authoritative final aborts with a
            // Cancelled outcome before touching stream state or the transcriber.
            TrayApp finalApp = (TrayApp)FormatterServices.GetUninitializedObject(type);
            type.GetField("_log", fields).SetValue(finalApp, TestLog());
            type.GetField("_takeId", fields).SetValue(finalApp, 99);
            Type stateType = type.GetNestedType("LiveStreamTakeState", BindingFlags.NonPublic);
            object currentState = Activator.CreateInstance(stateType, 99);
            object capturedState = Activator.CreateInstance(stateType, 7);
            type.GetField("_liveStreamState", fields).SetValue(finalApp, currentState);
            MethodInfo core = type.GetMethod("RunAuthoritativeFinalCore", fields);
            if (core == null) throw new Exception("RunAuthoritativeFinalCore not found");
            object aborted = core.Invoke(finalApp, new object[] { 7, capturedState, new float[16000], null, new string[0], null, -1 });
            Murmur.App.Local.LocalOutcome abortedOutcome = (Murmur.App.Local.LocalOutcome)aborted;
            if (abortedOutcome == null || abortedOutcome.Ok || abortedOutcome.Error != Murmur.App.Local.AsrError.Cancelled)
                throw new Exception("a superseded take must abort the authoritative final with a Cancelled outcome");
            if (!Object.ReferenceEquals(type.GetField("_liveStreamState", fields).GetValue(finalApp), currentState)
                || (bool)stateType.GetField("Abandoned", pub).GetValue(capturedState))
                throw new Exception("a superseded take must not touch stream state");
        }

        // ---- Session lock, sleep, the next take in the queue, the 15-minute cap, worker errors ----

        // A local take in a TrayApp that has a pill, a microphone that is never started, and no
        // speech model: a new take gets as far as "no model" and never opens the microphone.
        private sealed class TakeHarness : IDisposable
        {
            public readonly TrayApp App;
            public readonly Murmur.App.Ui.OverlayWindow Overlay = new Murmur.App.Ui.OverlayWindow();
            public readonly Murmur.App.Audio.TakeAudioBuffer Audio = new Murmur.App.Audio.TakeAudioBuffer();
            public readonly ShortcutHook Hook = new ShortcutHook(delegate(ShortcutAction action) { });
            public readonly AppSettings Settings = new AppSettings();
            public readonly LocalTranscriber Local = new LocalTranscriber(delegate { return LocalHardwareFacts.Unknown(); });
            private readonly Murmur.App.Audio.MicLevelMeter mic;
            private readonly Control ui = new Control();
            private Murmur.App.Ui.OverlayWindow indicator;
            private LocalTranscriber ready;
            private readonly string root = Path.Combine(Path.GetTempPath(), "murmur-take-" + Guid.NewGuid().ToString("N"));

            public TakeHarness(ShortcutMode mode)
            {
                Directory.CreateDirectory(root);
                Settings.ShortcutMode = mode;
                Settings.KeepHistory = false;
                Settings.ModelsDirectory = root;
                mic = new Murmur.App.Audio.MicLevelMeter(Audio);
                ui.CreateControl();
                App = NewSpeculativeApp(new List<string>());
                Set(App, "_log", new AppLog(Path.Combine(root, "log.txt")));
                Set(App, "_settings", Settings);
                Set(App, "_textRules", new TextRules());
                Set(App, "_textRulesPath", Path.Combine(root, "missing-rules.json"));
                Set(App, "_overlay", Overlay);
                Set(App, "_takeAudio", Audio);
                Set(App, "_mic", mic);
                Set(App, "_ui", ui);
                Set(App, "_input", Hook);
                Set(App, "_dedup", new ShortcutDeduper());
                Set(App, "_clipboardRestore", new ClipboardRestore());
                Set(App, "_localLock", new object());
                Set(App, "_cachedChunkLock", new object());
                Set(App, "_local", Local);
                Audio.Begin(5);
                Hook.SetTakeActive(true);
            }

            public bool Flag(string name) { return Get<bool>(App, name); }
            public string Note { get { return Get<string>(App, "_resultNote") ?? ""; } }
            public string Log
            {
                get
                {
                    string path = Path.Combine(root, "log.txt");
                    return File.Exists(path) ? File.ReadAllText(path) : "";
                }
            }
            public bool HookSeesTake { get { return (bool)typeof(ShortcutHook).GetField("_takeActiveRequested", Private).GetValue(Hook); } }

            public void Speak(int seconds)
            {
                short[] tone = MakeWave3Tone(seconds * 16000);
                Audio.Append(tone, 0, tone.Length);
            }

            public void Silence(int seconds) { Audio.Append(new short[seconds * 16000], 0, seconds * 16000); }

            public void Shortcut(ShortcutAction action) { Call(App, "OnShortcut", action); }

            // The take is over and its text is being pasted.
            public Timer PendingPaste()
            {
                Set(App, "_takeId", 0);
                Set(App, "_stopping", false);
                Hook.SetTakeActive(false);
                Timer paste = new Timer();
                Set(App, "_pasteTimer", paste);
                return paste;
            }

            // Whether a new take was tried: it ends at the missing speech model.
            public bool StartTried
            {
                get
                {
                    Application.DoEvents();
                    string why;
                    Check(!Local.IsReady(out why), "the test has no speech model");
                    return Overlay.Mode == Murmur.App.Ui.OverlayMode.Error && Overlay.AccessibleName == why;
                }
            }

            // From here on a new take gets past every check and then stops, because the voice
            // indicator fails: the target is chosen, but no worker and no microphone is started.
            public void LetTakesBegin()
            {
                string models = WriteChunkTestModels(root, "parakeet-unified-en-0.6b-Q8_0.gguf");
                ready = new LocalTranscriber(delegate { return LocalHardwareFacts.Unknown(); });
                ready.Configure(new LocalEngineConfig { WorkerPath = "unused.exe", WorkerArguments = new[] { "--fake-worker" }, ModelsRoot = models });
                string why;
                Check(ready.IsReady(out why), "the test now has a speech model");
                Set(App, "_local", ready);
                Set(App, "_localConfigured", true);
                indicator = new Murmur.App.Ui.OverlayWindow();
                indicator.VisibleChanged += delegate { Set(App, "_overlayFailed", true); };
                Set(App, "_overlay", indicator);
            }

            // The window the take that began after LetTakesBegin belongs to.
            public TakeTarget BegunTarget
            {
                get
                {
                    Application.DoEvents();
                    Check(Flag("_overlayFailed"), "a new take began");
                    return Get<TakeTarget>(App, "_takeTarget");
                }
            }

            public void WaitForTakeEnd()
            {
                for (int i = 0; i < 500 && Get<int>(App, "_takeId") != 0; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Check(Get<int>(App, "_takeId") == 0, "the take ends");
            }

            public void Dispose()
            {
                Set(App, "_disposed", true);
                Call(App, "CancelPendingPaste");
                Call(App, "StopSessionUnlockTimer");
                Timer idle = Get<Timer>(App, "_idleTimer");
                if (idle != null) idle.Dispose();
                Hook.Dispose();
                mic.Dispose();
                Local.Dispose();
                if (ready != null) ready.Dispose();
                Overlay.Dispose();
                if (indicator != null) indicator.Dispose();
                ui.Dispose();
                ResetLiveSeams();
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        // Locking or sleeping keeps what was said, ends the queue and waits for the real desktop.
        private static void SessionLockAndSleepFinishTheTake()
        {
            foreach (bool isLock in new[] { true, false })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    string expected = isLock ? " \u00B7 stopped on lock" : " \u00B7 stopped on sleep";
                    take.Speak(2);
                    if (isLock) Call(take.App, "OnSessionInterrupted", true);
                    else Call(take.App, "OnPowerSuspended");
                    Check(take.Flag("_stopping") && take.Flag("_sessionLocked"), "the take is finalized at once");
                    Check(take.Note == expected, "the result says why (got \"" + take.Note + "\")");
                    Check(((LivePauseResumeGate)typeof(TrayApp).GetProperty("PauseGate", Private).GetValue(take.App, null)).IsPaused, "live typing pauses");
                    Call(take.App, "OnSessionInterrupted", true);
                    Check(take.Note == expected, "sleeping and then locking is one notice");
                    Check(take.Flag("_takeStoppedByLock"), "the user still has to be told");
                    Call(take.App, "EndSessionLock");
                    Check(!take.Flag("_takeStoppedByLock"), "and is told once, when the session is back");
                    take.WaitForTakeEnd();
                    Check(take.Overlay.AccessibleName.StartsWith("Local transcription failed", StringComparison.Ordinal),
                        "the partial audio reached the transcriber (got " + take.Overlay.AccessibleName + ")");
                }
            }

            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Set(take.App, "_stopping", true);
                take.Shortcut(ShortcutAction.Stop);
                Check(take.Flag("_queuedStart"), "a press while the take finishes asks for the next one");
                Call(take.App, "OnSessionInterrupted", true);
                Check(!take.Flag("_queuedStart") && take.Note == "", "a lock drops the queued take and leaves a finishing one alone");
                Check(!take.Flag("_takeStoppedByLock"), "a lock that stopped nothing has nothing to tell");

                // Windows may report the unlock before the desktop is back.
                bool desktop = false;
                DesktopGuard.IsDefaultDesktopOverride = delegate { return desktop; };
                Call(take.App, "OnSessionReturned", true);
                Check(take.Flag("_sessionLocked") && Get<Timer>(take.App, "_sessionUnlockTimer") != null, "still locked: it is checked again soon");
                desktop = true;
                Call(take.App, "OnSessionReturned", true);
                Check(!take.Flag("_sessionLocked") && Get<Timer>(take.App, "_sessionUnlockTimer") == null, "the user's own desktop ends the lock");
            }

            // A UAC prompt has the keyboard while the target still looks focused.
            using (AwayHarness take = VerifiedTake())
            {
                take.Say("hello world", "");
                take.Leave();
                take.Say("hello world again", "");
                DesktopGuard.IsDefaultDesktopOverride = delegate { return false; };
                take.Return();
                take.Poll(400);
                Check(take.Paused && take.Text == "hello world", "nothing is typed while another desktop has the keyboard");
                DesktopGuard.IsDefaultDesktopOverride = delegate { return true; };
                take.Poll(400);
                take.Poll(400);
                take.Drain();
                Check(!take.Paused && take.Text == "hello world again", "the user's own desktop resumes and catches up");
            }
        }

        private static int Count(string text, string part)
        {
            int count = 0;
            for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + 1, StringComparison.Ordinal)) count++;
            return count;
        }

        private static void ResumeRecyclesTheWorkerOnce()
        {
            const string recycled = "Recycled local ASR worker after system resume.";
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Set(take.App, "_takeId", 0);
                Call(take.App, "OnPowerSuspended");
                Call(take.App, "HandlePowerResumed", 1000L);
                Call(take.App, "HandlePowerResumed", 2500L);
                Check(Count(take.Log, recycled) == 1 && !take.Flag("_sessionLocked"), "the two reports of one wake-up recycle once");
                Call(take.App, "HandlePowerResumed", 6100L);
                Check(Count(take.Log, recycled) == 2, "a later wake-up counts again");
                Call(take.App, "OnPowerSuspended");
                Call(take.App, "HandlePowerResumed", 7000L);
                Check(Count(take.Log, recycled) == 3, "sleeping again in between always counts");
                Call(take.App, "OnSessionInterrupted", true);
                Call(take.App, "OnSessionReturned", true);
                Check(Count(take.Log, recycled) == 3, "locking and unlocking recycles nothing");

                Set(take.App, "_takeId", 5);
                Set(take.App, "_stopping", true);
                Call(take.App, "HandlePowerResumed", 20000L);
                Check(Count(take.Log, recycled) == 3 && take.Flag("_recycleLocalAfterTake"), "a take that is still transcribing is not cut off");
                Call(take.App, "EndTakeUi", true, false);
                Check(Count(take.Log, recycled) == 4 && !take.Flag("_recycleLocalAfterTake"), "the worker is recycled when the take has ended");

                Set(take.App, "_local", null);
                Call(take.App, "HandlePowerResumed", 40000L);
                Check(Count(take.Log, recycled) == 4 && Get<LocalTranscriber>(take.App, "_local") == null, "an engine that was never used is not created");
            }
        }

        // A press while the last take finishes starts the next one after it, never instead of it.
        private static void NextTakeWaitsForThisOne()
        {
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Set(take.App, "_stopping", true);
                take.Shortcut(ShortcutAction.Stop);
                take.Shortcut(ShortcutAction.Stop);
                Check(take.Flag("_queuedStart") && !take.StartTried, "the press is queued while the take finishes");
                // As in DeliverTake: the take's UI ends first, and the paste begins after that.
                Call(take.App, "EndTakeUi", false, false);
                Timer paste = new Timer();
                Set(take.App, "_pasteTimer", paste);
                Check(!take.StartTried && take.Flag("_queuedStart"), "a paste that begins afterwards keeps the next take waiting");
                Set(take.App, "_returnTimer", new Timer());
                Set(take.App, "_pasteTimer", null);
                paste.Dispose();
                Call(take.App, "TryStartQueuedTake");
                Check(!take.StartTried && take.Flag("_queuedStart"), "so does the switch back to the user's window");
                Call(take.App, "CancelPendingPaste");
                Check(take.StartTried && !take.Flag("_queuedStart") && !take.HookSeesTake, "the next take starts by itself once everything has settled");
            }
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Timer paste = take.PendingPaste();
                take.Shortcut(ShortcutAction.Stop); // pressed while finishing, handled a moment later
                Check(take.Flag("_queuedStart") && Get<Timer>(take.App, "_pasteTimer") == paste, "a press during the paste neither cancels it nor gets lost");
                take.Shortcut(ShortcutAction.Cancel);
                Check(!take.Flag("_queuedStart") && Get<Timer>(take.App, "_pasteTimer") == paste, "Esc drops only the queued take");

                take.Shortcut(ShortcutAction.Start);
                Check(take.Flag("_queuedStart"), "a start during the paste is queued");
                Call(take.App, "OnSessionInterrupted", true);
                Check(!take.Flag("_queuedStart"), "locking drops it");
                Call(take.App, "EndSessionLock");

                // Settings has the microphone: neither a take nor a meeting starts, until it says it is done.
                Set(take.App, "_settingsRecording", 7);
                string pill = take.Overlay.AccessibleName;
                take.Shortcut(ShortcutAction.Start);
                Check(!take.Flag("_queuedStart") && Get<Timer>(take.App, "_pasteTimer") == paste, "a press while Settings records starts nothing and leaves the pending paste alone");
                Call(take.App, "StartMeeting");
                Check(take.Overlay.AccessibleName == pill && !take.Log.Contains("Meeting start blocked"), "a meeting is refused before anything is looked at");
                Call(take.App, "ResumeShortcutsFor", 6);
                Check(Get<int>(take.App, "_settingsRecording") == 7, "a late word about an older recording changes nothing");
                Call(take.App, "ResumeShortcutsFor", 7);
                Check(Get<int>(take.App, "_settingsRecording") == 0, "the end of the recording ends the block");
                Set(take.App, "_takeId", 5);
                Check((int)Call(take.App, "PrepareSpeechForSettings", 0, 8) == Murmur.App.Settings.SettingsIpc.SpeechBusy, "Settings may not record during a take");
                Set(take.App, "_takeId", 0);
                Check((int)Call(take.App, "PrepareSpeechForSettings", 0, 8) == Murmur.App.Settings.SettingsIpc.SpeechMissing && Get<int>(take.App, "_settingsRecording") == 0, "without a model nothing is blocked");

                Set(take.App, "_overlayFailed", true);
                take.Shortcut(ShortcutAction.Start);
                Check(!take.Flag("_queuedStart") && Get<Timer>(take.App, "_pasteTimer") == paste, "a refused press leaves the pending paste alone");
            }
            // In Hold and Hybrid a held key must end its take when it is let go, so only a press the hook tracks counts.
            foreach (ShortcutMode mode in new[] { ShortcutMode.Hold, ShortcutMode.Hybrid })
            {
                using (TakeHarness take = new TakeHarness(mode))
                {
                    Set(take.App, "_stopping", true);
                    take.Shortcut(ShortcutAction.Stop);
                    Check(!take.Flag("_queuedStart"), mode + ": a press whose release is not reported starts nothing");
                    take.PendingPaste();
                    take.Hook.SetTakeActive(true);
                    take.Shortcut(ShortcutAction.Start);
                    Check(take.Flag("_queuedStart") && take.HookSeesTake, mode + ": a press during the paste is queued and its release is watched");
                    take.Shortcut(ShortcutAction.Stop);
                    Check(!take.Flag("_queuedStart") && !take.HookSeesTake, mode + ": letting go before the take began drops it");
                    take.Shortcut(ShortcutAction.Stop);
                    Check(!take.Flag("_queuedStart"), mode + ": a late report queues nothing");
                }
            }
            using (TakeHarness take = new TakeHarness(ShortcutMode.Hybrid))
            {
                take.PendingPaste();
                take.Shortcut(ShortcutAction.Start);
                take.Shortcut(ShortcutAction.Lock);
                Check(take.Flag("_queuedStart"), "Hybrid: a tap during the paste stays queued");
                Call(take.App, "CancelPendingPaste");
                Check(take.StartTried, "Hybrid: and starts hands-free");
            }
        }

        // Settings of Murmur up to 0.4.1 that name another engine: a press uses the local engine, and
        // without a speech model it says so like on any other PC.
        private static void OldEngineSettingsRunLocally()
        {
            string folder = TempFolder();
            try
            {
                foreach (string choice in new[] { "Claude", "Auto" })
                {
                    string path = Path.Combine(folder, "settings.ini");
                    File.WriteAllText(path, "ShortcutMode=Toggle\r\nEngine=OnDemand\r\nTranscriber=" + choice + "\r\nClaudeOptIn=True\r\nKeepHistory=False\r\nModelsDirectory=" + folder + "\r\n");
                    foreach (bool model in new[] { false, true })
                    {
                        using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                        {
                            Set(take.App, "_settings", AppSettings.Load(path));
                            Set(take.App, "_takeId", 0);
                            Set(take.App, "_takeLocal", false);
                            take.Hook.SetTakeActive(false);
                            if (model) take.LetTakesBegin();
                            else Check((string)Call(take.App, "LaunchHint") == "No local model - open Settings", choice + ": the launch hint names the missing model");
                            take.Shortcut(ShortcutAction.Start);
                            if (model) Check(take.BegunTarget != null, choice + ": with a model the take begins");
                            else Check(take.StartTried && Murmur.App.Ui.PillAlerts.ForMessage(false, take.Overlay.AccessibleName) != null, choice + ": without a model the pill says what is missing");
                            Check(take.Log.IndexOf("ERROR", StringComparison.OrdinalIgnoreCase) < 0, choice + ": nothing fails");
                        }
                    }
                }
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void QueuedStartIsUsedOnce()
        {
            // The take that continues at the cap belongs to the first one's window; a press to the window in front.
            TakeTarget first = new TakeTarget();
            first.Window = new IntPtr(0x7777);
            foreach (bool byCap in new[] { true, false })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    take.Speak(1);
                    Set(take.App, "_takeTarget", first);
                    if (byCap) Call(take.App, "OnTakeReachedCap", 5);
                    else
                    {
                        Call(take.App, "StopTake");
                        take.Shortcut(ShortcutAction.Stop);
                    }
                    take.LetTakesBegin();
                    Call(take.App, "EndTakeUi", false, false);
                    Check((take.BegunTarget == first) == byCap, byCap ? "a continued take keeps its window" : "a queued press means the window in front");
                    Check(Get<TakeTarget>(take.App, "_continueTarget") == null && !take.Flag("_startingQueuedTake"), "nothing of it is left for a later take");
                }
            }
            // Dropped or refused, the kept window goes as well.
            foreach (bool dropped in new[] { true, false })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    take.Speak(1);
                    Set(take.App, "_takeTarget", first);
                    Call(take.App, "OnTakeReachedCap", 5);
                    Check(Get<TakeTarget>(take.App, "_continueTarget") == first, "the window is kept for the next take");
                    if (dropped) take.Shortcut(ShortcutAction.Cancel);
                    else take.WaitForTakeEnd();
                    Check(take.StartTried == !dropped && Get<TakeTarget>(take.App, "_continueTarget") == null, "a start that never came keeps no window");
                }
            }
            // A start by hand while Murmur switches back to the user's window replaces the queued one.
            foreach (bool byCap in new[] { true, false })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Hold))
                {
                    take.PendingPaste().Dispose();
                    Set(take.App, "_pasteTimer", null);
                    Set(take.App, "_returnTimer", new Timer());
                    Set(take.App, "_queuedStart", true);
                    Set(take.App, "_queuedByCap", byCap);
                    Set(take.App, "_continueTarget", byCap ? first : null);
                    take.LetTakesBegin();
                    take.Shortcut(ShortcutAction.Start);
                    // Before any message is handled: the waiting start would clear these itself.
                    Check(take.Flag("_overlayFailed") && !take.Flag("_queuedStart") && !take.Flag("_queuedByCap")
                        && Get<TakeTarget>(take.App, "_continueTarget") == null, "no second take stays queued behind it");
                    Check(take.BegunTarget != first, "the take started by hand belongs to the window in front");
                }
            }
        }

        // The app may not have handled the last paste yet when a queued take starts.
        private static void QueuedTakeReadsTheCaretLater()
        {
            UiaPasswordCheck.WindowTitleOverride = delegate(IntPtr hwnd) { return "Program.cs - Editor"; };
            try
            {
                foreach (bool queued in new[] { true, false })
                {
                    System.Diagnostics.Stopwatch clock = new System.Diagnostics.Stopwatch();
                    long readAt = -1;
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        readAt = clock.ElapsedMilliseconds;
                        return new UiaTextTailResult(true, false, "Dear team", false, false, true, "7.1");
                    };
                    TrayApp app = NewContextProbeApp(typeof(TrayApp), Private);
                    Set(app, "_startingQueuedTake", queued);
                    clock.Start();
                    Call(app, "BeginTakeContextSnapshot", 9);
                    Check(clock.ElapsedMilliseconds < 250 || !queued, "the start itself never waits");
                    Set(app, "_startingQueuedTake", false);
                    for (int i = 0; i < 150 && Get<string>(app, "_takeTextBeforeCaret") == null; i++)
                    {
                        Application.DoEvents();
                        Thread.Sleep(20);
                    }
                    Check(Get<string>(app, "_takeTextBeforeCaret") == "Dear team", "the caret is read");
                    Check(queued ? readAt >= 280 : readAt < 280, (queued ? "a queued take lets the paste land first (" : "any other take does not wait (") + readAt + " ms)");
                }
            }
            finally
            {
                UiaPasswordCheck.WindowTitleOverride = null;
                ResetLiveSeams();
            }
        }

        // The tray app with the real alert wiring; notices that would reach the tray are collected.
        private static List<string> AlertRig(TakeHarness take, string folder, bool on)
        {
            List<string> notices = new List<string>();
            take.Settings.PillAlerts = on;
            take.App.TrayNoticeForTests = delegate(string title, string text) { notices.Add(title + ": " + text); };
            Set(take.App, "_dataDir", folder);
            take.Overlay.Explain = (Func<Murmur.App.Ui.OverlayMode, string, bool, Murmur.App.Ui.PillAlertText>)Delegate.CreateDelegate(
                typeof(Func<Murmur.App.Ui.OverlayMode, string, bool, Murmur.App.Ui.PillAlertText>), take.App, typeof(TrayApp).GetMethod("ExplainResult", Private));
            return notices;
        }

        private static string TempFolder()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-alerts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }

        private static void PillAlertsReplaceTrayNotices()
        {
            string folder = TempFolder();
            try
            {
                const string secret = @"C:\Users\someone\private model";
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    List<string> notices = AlertRig(take, folder, true);
                    Set(take.App, "_lastAsrError", AsrError.WorkerCrashed);
                    Call(take.App, "FailLocalTake", 5, "Local transcription failed: " + secret);
                    Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Error && take.Overlay.AccessibleName == "Murmur: Transcription failed, try again", "the pill says why");
                    Check(notices.Count == 0, "and there is no tray notice for the same thing");
                    Check(Get<string>(take.App, "_lastResultNotice").EndsWith(secret, StringComparison.Ordinal), "the tray menu keeps the full reason");
                    List<Problem> problems = ProblemLog.Read(ProblemLog.PathIn(folder));
                    Check(problems.Count == 1 && problems[0].Text == "Transcription failed, try again (WorkerCrashed)", "the list has the fixed text and the code");
                    Check(take.Log.Contains("Alert TranscriptionFailed: Transcription failed, try again (WorkerCrashed)"), "so has the log");
                    ProblemLog.Clear(ProblemLog.PathIn(folder));
                }
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    List<string> notices = AlertRig(take, folder, true);
                    take.Speak(1);
                    take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Recording, "");
                    Call(take.App, "OnTakeApproachingCap", 5);
                    Check(take.Overlay.HasAlert(Murmur.App.Ui.PillAlert.OneMinuteLeft) && notices.Count == 0, "1 min left shows on the pill only");
                    Set(take.App, "_recordedAlertUtc", DateTime.UtcNow.AddSeconds(-5));
                    Call(take.App, "ShowRecordingPill");
                    Check(take.Overlay.HasAlert(Murmur.App.Ui.PillAlert.OneMinuteLeft) && ProblemLog.Read(ProblemLog.PathIn(folder)).Count == 1, "putting it back does not list it again");
                    Call(take.App, "NotifyUnlessOnPill", "Other", "something the pill does not say");
                    Check(notices.Count == 1, "an alert about something else does not swallow a tray notice");
                    notices.Clear();
                    Call(take.App, "OnNoMicSound", 4, false);
                    Check(!take.Overlay.HasAlert(Murmur.App.Ui.PillAlert.MicSilent), "another take's microphone is ignored");
                    Call(take.App, "OnNoMicSound", 5, false);
                    Check(take.Overlay.AccessibleName == "Murmur: No sound from your microphone, is it muted?" && !take.Flag("_stopping"), "a silent microphone is reported and the take goes on");
                    Call(take.App, "OnNoMicSound", 5, true);
                    Check(take.Overlay.AccessibleName == "Murmur: Microphone is muted, turn it on in Windows", "muted in Windows says so");
                    take.App.ShowAlert(Murmur.App.Ui.PillAlert.LiveTypingWaiting);
                    Check(take.Overlay.AccessibleName == "Murmur: Click back into your text to continue", "other code shows an alert with one call");
                    take.App.EndAlert(Murmur.App.Ui.PillAlert.LiveTypingWaiting);
                    Check(take.Overlay.AccessibleName == "Murmur: 1 min left", "and ends it");
                    Call(take.App, "OnMicError", 5, "Microphone stopped delivering audio.");
                    Check(take.Flag("_stopping") && take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Working
                        && take.Overlay.AccessibleName == "Murmur: Microphone stopped, check it's connected" && notices.Count == 0, "a stopped microphone is explained while the take finishes");
                    take.WaitForTakeEnd();
                    Check(take.Overlay.AccessibleName.StartsWith("Murmur: ", StringComparison.Ordinal) && notices.Count == 0, "the failure after it is on the pill as well (got " + take.Overlay.AccessibleName + ")");
                    Check(ProblemLog.Read(ProblemLog.PathIn(folder)).Count == 6, "each is listed once (" + ProblemLog.Read(ProblemLog.PathIn(folder)).Count + ")");
                    ProblemLog.Clear(ProblemLog.PathIn(folder));
                }
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    List<string> notices = AlertRig(take, folder, true);
                    Set(take.App, "_takeLocal", true);
                    Call(take.App, "OnMicError", 5, "Microphone could not be opened (error 2).");
                    Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Error && take.Overlay.AccessibleName == "Murmur: No microphone found, connect one" && notices.Count == 0,
                        "a missing microphone ends the take with its reason");
                    Check(ProblemLog.Read(ProblemLog.PathIn(folder)).Count == 1, "listed once");

                    PasteDecision decision = new PasteDecision();
                    decision.Route = PasteRoute.ClipboardOnlyUnknown;
                    decision.Chord = PasteChord.CtrlShiftV;
                    Call(take.App, "BeginAutoPaste", new AutoPasteTarget(FakeTarget, 0, Guid.NewGuid()), decision, false, null, null, null, 0, null, null);
                    Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Done && notices.Count == 0 && take.Overlay.HasAlert(Murmur.App.Ui.PillAlert.Copied), "copied but not pasted is explained");

                    // Nothing on screen to stretch: the tray notice comes instead.
                    take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Hidden, "");
                    take.App.ShowAlert(Murmur.App.Ui.PillAlert.LiveTypingStopped);
                    Check(notices.Count == 1 && notices[0] == "Murmur: Live typing stopped, keep talking", "a hidden pill falls back to the tray");
                    Set(take.App, "_overlayFailed", true);
                    Set(take.App, "_takeId", 5);
                    Call(take.App, "OnTakeApproachingCap", 5);
                    Check(take.Overlay.Mode == Murmur.App.Ui.OverlayMode.Hidden && !take.Overlay.AlertShowing, "a broken pill stays away");
                }
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    List<string> notices = AlertRig(take, folder, true);
                    Murmur.App.Meetings.MeetingSession meeting =
                        (Murmur.App.Meetings.MeetingSession)FormatterServices.GetUninitializedObject(typeof(Murmur.App.Meetings.MeetingSession));
                    typeof(Murmur.App.Meetings.MeetingSession).GetField("stateLock", Private).SetValue(meeting, new object());
                    typeof(Murmur.App.Meetings.MeetingSession).GetField("state", Private).SetValue(meeting, Murmur.App.Meetings.MeetingSessionState.Recording);
                    take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Meeting, "01:02");
                    Call(take.App, "OnOtherSideSilent", meeting);
                    Check(!take.Overlay.AlertShowing, "an old meeting is ignored");
                    Set(take.App, "_meeting", meeting);
                    Call(take.App, "OnOtherSideSilent", meeting);
                    take.Overlay.UpdateMeetingCaption("01:03");
                    Check(take.Overlay.AccessibleName == "Murmur: Can't hear the others, check your sound output" && notices.Count == 0, "a silent other side is shown beside the clock");
                    Set(take.App, "_meeting", null);
                }
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void PillAlertsOffIsTheOldWay()
        {
            string folder = TempFolder();
            try
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    List<string> notices = AlertRig(take, folder, false);
                    take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Recording, "");
                    Call(take.App, "OnTakeApproachingCap", 5);
                    Check(take.Overlay.AccessibleName == "Murmur: 1 min left" && !take.Overlay.AlertShowing, "the old warning on the pill");
                    Call(take.App, "OnNoMicSound", 5, true);
                    take.App.ShowAlert(Murmur.App.Ui.PillAlert.LiveTypingStopped);
                    Check(!take.Overlay.AlertShowing && notices.Count == 0, "what is new is only written down");
                    Call(take.App, "FailLocalTake", 5, "Local transcription failed: out of luck");
                    Check(take.Overlay.AccessibleName == "Local transcription failed: out of luck" && !take.Overlay.AlertShowing, "a plain red X");
                    Check(notices.Count == 1 && notices[0] == "Dictation failed: Local transcription failed: out of luck", "and the reason in a tray notice");
                    PasteDecision decision = new PasteDecision();
                    decision.Route = PasteRoute.ClipboardOnlyElevated;
                    Call(take.App, "BeginAutoPaste", new AutoPasteTarget(FakeTarget, 0, Guid.NewGuid()), decision, false, null, null, null, 0, null, null);
                    Check(notices.Count == 2 && notices[1].StartsWith("Transcript copied: Windows blocks automatic paste", StringComparison.Ordinal) && !take.Overlay.AlertShowing, "so is a skipped paste");
                    Check(ProblemLog.Read(ProblemLog.PathIn(folder)).Count == 5, "the list is kept either way");
                }
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    List<string> notices = AlertRig(take, folder, false);
                    Set(take.App, "_takeLocal", true);
                    Call(take.App, "OnMicError", 5, "Microphone could not be opened (error 2).");
                    Check(notices.Count == 1 && notices[0] == "Microphone problem: " + TrayNotices.Microphone("Microphone could not be opened (error 2).")
                        && take.Overlay.AccessibleName == "Microphone could not be opened (error 2).", "a missing microphone: the old text and one notice");
                }
            }
            finally { Directory.Delete(folder, true); }
        }

        // The sentences the app really uses must all reach an alert, also after someone rewords them.
        private static void PillAlertWordsMatchTheApp()
        {
            foreach (string failure in new[] { LiveTypingMessages.LeftInPlace, MeetingDictationGate.FinishingMessage, "Microphone disconnected or changed.", "Microphone stopped delivering audio.", "Microphone did not start (no audio received).",
                "No local model installed - see Settings > Advanced", "Meetings need a local model - see Settings > Advanced", "Could not start meeting recording", "Local engine runtime not found - see Settings > Advanced" })
                Check(Murmur.App.Ui.PillAlerts.ForMessage(false, failure) != null, "has an alert: " + failure);
            Check(Murmur.App.Ui.PillAlerts.ForMessage(false, "Microphone meter could not release its device; restart Murmur before trying again.").Alert == Murmur.App.Ui.PillAlert.MicStuck
                && Murmur.App.Ui.PillAlerts.ForMessage(false, "Microphone stopped delivering audio.").Alert == Murmur.App.Ui.PillAlert.MicStopped, "a stuck microphone needs a restart, not a cable");
            foreach (string part in new[] { LiveTypingMessages.ClipboardChanged, LiveTypingMessages.CopyFailed, LiveTypingMessages.PasswordField })
                Check(Murmur.App.Ui.PillAlerts.ForMessage(false, part).Text.IndexOf("use Paste last", StringComparison.Ordinal) > 0, "Recent holds the whole text, so a missing part comes from Paste last: " + part);
            foreach (string copied in new[] { LiveTypingMessages.MissingPartCopied, LiveTypingMessages.WholeTextCopied, "Copied - press Ctrl+V to paste",
                "Copied - this app runs as administrator; press Ctrl+V", "Copied - not pasted into a password field" })
                Check(Murmur.App.Ui.PillAlerts.ForMessage(true, copied) != null, "has an alert: " + copied);
            foreach (AsrError error in Enum.GetValues(typeof(AsrError)))
                Check(Murmur.App.Ui.PillAlerts.Get(TrayApp.AlertFor(error)).IsError, "every engine error has a red alert: " + error);
        }

        // Reads the app's source: a result message without an alert, or an alert for a message that
        // nothing shows any more, fails here. The build script runs the tests in the repository folder.
        private static void PillAlertWordsMatchTheSource()
        {
            string[] normal = { "Copied", "Pasted", "Typed", "Ctrl+V" }; // the last one is CopiedNotice's shortcut
            System.Text.RegularExpressions.Regex shown = new System.Text.RegularExpressions.Regex(
                @"(_overlay\.(ShowResult\((?<done>true|false)?|ShowMode\(OverlayMode\.Error)|OverlayMessage =|_lastResultNotice =|\bnotice =|const string \w+Message =|public const string (" + LiveMessageNames() + @") =|"
                + @"(FailLocalTake|FailTake|RaiseFailed|EndAllLiveTakesFailure|EndPipelineTakeFailure|FailStartup|RaiseErrorIfLive|FailWaveInStart)\(|(?<other>\breason =))(""(?:[^""\\]|\\.)*""|[^;{""])*;");
            System.Text.RegularExpressions.Regex literal = new System.Text.RegularExpressions.Regex("\"(?<text>[A-Z](?:[^\"\\\\]|\\\\.)*)\"(?<more>\\s*\\+)?");
            object[][] tables = { AlertTable("CopiedResults"), AlertTable("Failures") };
            List<string> used = new List<string>();
            string wrong = "";
            int messages = 0;
            string root = Path.Combine(Environment.CurrentDirectory, "src", "App");
            foreach (string folder in new[] { "", "Audio", "Core", "Local" })
                foreach (string file in Directory.GetFiles(Path.Combine(root, folder), "*.cs"))
                    foreach (System.Text.RegularExpressions.Match statement in shown.Matches(File.ReadAllText(file, Encoding.UTF8)))
                        foreach (System.Text.RegularExpressions.Match match in literal.Matches(statement.Value))
                        {
                            string text = System.Text.RegularExpressions.Regex.Unescape(match.Groups["text"].Value), done = statement.Groups["done"].Value;
                            bool mapped = Array.IndexOf(normal, text) >= 0;
                            for (int t = 0; t < 2; t++)
                            {
                                if (done == (t == 0 ? "false" : "true")) continue;
                                string first = null;
                                for (int i = 0; i < tables[t].Length; i += 2)
                                {
                                    string prefix = (string)tables[t][i];
                                    // "... (error " + code: the rest is only known at run time.
                                    if (match.Groups["more"].Success && prefix.StartsWith(text, StringComparison.Ordinal)) used.Add(prefix);
                                    if (first == null && text.StartsWith(prefix, StringComparison.Ordinal)) first = prefix;
                                }
                                if (first != null) { mapped = true; used.Add(first); }
                            }
                            if (statement.Groups["other"].Success) continue; // not always shown
                            messages++;
                            if (!mapped) wrong += "\n  no alert for, in " + Path.GetFileName(file) + ": " + text;
                        }
            Check(messages > 60, "the messages were found (" + messages + ")");
            foreach (object[] table in tables)
                for (int i = 0; i < table.Length; i += 2)
                    if (!used.Contains((string)table[i])) wrong += "\n  never shown: " + table[i];
            Check(wrong == "", "result messages and alerts differ:" + wrong);
        }

        private static string LiveMessageNames()
        {
            return String.Join("|", Array.ConvertAll(typeof(LiveTypingMessages).GetFields(), delegate(FieldInfo field) { return field.Name; }));
        }

        private static object[] AlertTable(string name)
        {
            return (object[])typeof(Murmur.App.Ui.PillAlerts).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        }

        private static void SecondMeetingIsRefused()
        {
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Set(take.App, "_takeId", 0);
                Murmur.App.Meetings.MeetingSession running =
                    (Murmur.App.Meetings.MeetingSession)FormatterServices.GetUninitializedObject(typeof(Murmur.App.Meetings.MeetingSession));
                typeof(Murmur.App.Meetings.MeetingSession).GetField("stateLock", Private).SetValue(running, new object());
                typeof(Murmur.App.Meetings.MeetingSession).GetField("state", Private).SetValue(running, Murmur.App.Meetings.MeetingSessionState.Recording);
                Set(take.App, "_meeting", running);
                Call(take.App, "StartMeeting");
                Check(Get<Murmur.App.Meetings.MeetingSession>(take.App, "_meeting") == running && !take.Log.Contains("Meeting start"),
                    "a second start leaves the running meeting alone");
                Set(take.App, "_meeting", null);
                Call(take.App, "StartMeeting");
                Check(take.Log.Contains("Meeting start blocked"), "without a meeting the start goes on");
            }
        }

        // Whatever interrupts a tail patch that still waits for keys, its text is not lost.
        // The final text replaces "typed" with "types" in a box that needs a while for the read before it.
        private static void SlowBoxGetsTheFinalCorrection()
        {
            LiveTypingTarget target = new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Editor", "421.7");
            foreach (int readMs in new[] { 0, 60, 300 })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    int inputs = 0, reads = 0;
                    UiaPasswordCheck.TailProbeOverride = delegate
                    {
                        reads++;
                        Thread.Sleep(readMs);
                        return new UiaTextTailResult(true, false, "he typed", false, false, true, "421.7");
                    };
                    UnicodeTextInjector.ModifierHeldOverride = delegate { return false; };
                    UnicodeTextInjector.SendInputOverride = delegate(int count) { inputs += count; return (uint)count; };
                    ReconcilePlan plan = AppendPlan("s");
                    plan.Backspaces = 1;
                    Stopwatch time = Stopwatch.StartNew();
                    Call(take.App, "EndTakeUi", false, true);
                    Call(take.App, "BeginLiveTailPatch", 5, target, plan, "he typed", "he types", null, "", false, false, null, take.Hook.ForeignInputGeneration);
                    for (int i = 0; i < 400 && Get<Timer>(take.App, "_livePatchTimer") != null; i++) Pump(5);
                    if (Environment.GetEnvironmentVariable("MURMUR_TEST_READ_MS") != null)
                        Console.WriteLine("  final correction, box answers in {0} ms: {1} after {2} ms, {3} reads", readMs, inputs == 4 ? "typed" : "NOT TYPED", time.ElapsedMilliseconds, reads);
                    else Check(inputs == 4 && reads == 1 && Count(take.Log, "aborted") == 0, "a box that answers in " + readMs + " ms gets the correction");
                }
            }
            // The stop shortcut is still held, there is no keyboard hook, and the user types meanwhile.
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                bool held = true;
                string box = "he typed";
                int inputs = 0;
                UiaPasswordCheck.TailProbeOverride = delegate { return new UiaTextTailResult(true, false, box, false, false, true, "421.7"); };
                UnicodeTextInjector.ModifierHeldOverride = delegate { return held; };
                UnicodeTextInjector.SendInputOverride = delegate(int count) { inputs += count; return (uint)count; };
                ReconcilePlan plan = AppendPlan("s");
                plan.Backspaces = 1;
                Call(take.App, "EndTakeUi", false, true);
                ShortcutHook hook = take.Hook;
                Set(take.App, "_input", null);
                try
                {
                    Call(take.App, "BeginLiveTailPatch", 5, target, plan, "he typed", "he types", null, "", false, false, null, 0L);
                    Check(Get<Timer>(take.App, "_livePatchTimer") != null, "the correction waits for the keys");
                    box = "he typed my own";
                    held = false;
                    for (int i = 0; i < 400 && Get<Timer>(take.App, "_livePatchTimer") != null; i++) Pump(5);
                    Check(inputs == 0, "without the hook the box is read before every try");
                }
                finally { Set(take.App, "_input", hook); }
            }
            UiaPasswordCheck.TailProbeOverride = null;
        }

        private static void InterruptedTailPatchKeepsTheText()
        {
            LiveTypingTarget target = new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Editor", "421.7");
            foreach (bool interrupted in new[] { true, false })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    bool held = true;
                    int inputs = 0;
                    UnicodeTextInjector.ModifierHeldOverride = delegate { return held; };
                    UnicodeTextInjector.SendInputOverride = delegate(int count) { inputs += count; return (uint)count; };
                    Call(take.App, "EndTakeUi", false, true);
                    Call(take.App, "BeginLiveTailPatch", 5, target, AppendPlan(" tail"), "typed", "typed tail", null, "", false, false, null,
                        take.Hook.ForeignInputGeneration);
                    Check(Get<Timer>(take.App, "_livePatchTimer") != null && Get<object>(take.App, "_pendingLivePatch") != null, "the patch waits for the keys");
                    take.Shortcut(ShortcutAction.Start);
                    Check(take.Flag("_queuedStart") && Get<Timer>(take.App, "_livePatchTimer") != null, "a new press waits for the patch");
                    if (interrupted)
                    {
                        Call(take.App, "CancelPendingPasteFromSettings");
                        string notice = Get<string>(take.App, "_lastResultNotice");
                        Check(inputs == 0 && notice == MissingCopied && Copied[Copied.Count - 1] == " tail",
                            "the interrupted patch leaves the missing part to the user (got " + notice + ")");
                        Check(Count(take.Log, "tail patch failed") == 1, "and settles only once");
                    }
                    else
                    {
                        held = false;
                        for (int i = 0; i < 200 && Get<Timer>(take.App, "_livePatchTimer") != null; i++)
                        {
                            Application.DoEvents();
                            Thread.Sleep(5);
                        }
                        Check(inputs == " tail".Length * 2 && Count(take.Log, "tail patch failed") == 0, "a patch that is sent needs no fallback");
                    }
                    Check(Get<object>(take.App, "_pendingLivePatch") == null && Get<Timer>(take.App, "_livePatchTimer") == null, "nothing is left pending");
                    Check(take.StartTried && !take.Flag("_queuedStart"), "then the next take starts");
                }
            }
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                UnicodeTextInjector.ModifierHeldOverride = delegate { return true; };
                Call(take.App, "EndTakeUi", false, true);
                Call(take.App, "BeginLiveTailPatch", 5, target, AppendPlan(" tail"), "typed", "typed tail", null, "", false, false, null,
                    take.Hook.ForeignInputGeneration);
                Set(take.App, "_disposed", true);
                Call(take.App, "CancelPendingPaste");
                Check(Get<string>(take.App, "_lastResultNotice") == null, "quitting shows nothing any more");
            }
        }

        private static void CapWarnsAndContinuesOnlyForASpeaker()
        {
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                take.Speak(1);
                take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Recording, "");
                Call(take.App, "OnTakeApproachingCap", 4);
                Check(!take.Flag("_takeApproachingCapWarning"), "another take's warning is ignored");
                Call(take.App, "OnTakeApproachingCap", 5);
                Check(take.Overlay.AccessibleName == "Murmur: 1 min left", "the pill warns at 14 minutes (got " + take.Overlay.AccessibleName + ")");
                Call(take.App, "OnMicCaptureStarted", 5);
                Check(take.Overlay.AccessibleName == "Murmur: 1 min left", "showing the pill again keeps the warning");

                Call(take.App, "OnTakeReachedCap", 5);
                Check(take.Flag("_stopping") && take.Flag("_queuedStart") && take.Note == " \u00B7 continued at 15 min", "a speaker goes on in a new take");
                take.WaitForTakeEnd();
                Check(take.StartTried && !take.Flag("_queuedByCap") && !take.Flag("_takeApproachingCapWarning"), "the new take follows by itself, without the warning");
            }
            // In the middle of an edit the next take must not type at that caret.
            foreach (string state in new[] { "", "_liveTargetEdited", "_liveCaretUnverified", "_liveTypingDiverged" })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    take.Speak(1);
                    TakeTarget target = new TakeTarget();
                    Set(take.App, "_takeTarget", target);
                    if (state != "") Set(take.App, state, true);
                    Call(take.App, "OnTakeReachedCap", 5);
                    Check(Get<TakeTarget>(take.App, "_continueTarget") == target && target.EditUnfinished == (state != ""), "the next take knows of an open edit (" + state + ")");
                    take.WaitForTakeEnd();
                }
            }
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                take.Speak(1);
                take.Silence(11);
                Call(take.App, "OnTakeReachedCap", 5);
                Check(!take.Flag("_queuedStart") && take.Note == " \u00B7 auto-finished at 15 min", "a forgotten microphone does not go on");
                take.WaitForTakeEnd();
                Check(!take.StartTried, "and no new take starts");
            }
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                take.Speak(1);
                DesktopGuard.IsDefaultDesktopOverride = delegate { return false; };
                Call(take.App, "OnTakeReachedCap", 5);
                Check(take.Flag("_stopping") && !take.Flag("_queuedStart"), "another desktop in front: no new take");
                take.WaitForTakeEnd();
            }
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                // Quiet speech that only the voice detector hears, then a verdict nobody renews any more.
                LivePreviewScheduler scheduler = StartedScheduler();
                Set(take.App, "_liveScheduler", scheduler);
                Set(take.App, "_liveVadUsed", true);
                Set(take.App, "_liveVadHasSpeech", true);
                Check((bool)Call(take.App, "IsSpeakingAtCap"), "quiet speech counts");
                Set(take.App, "_liveVadTrailingSilenceMs", 10000L);
                Check(!(bool)Call(take.App, "IsSpeakingAtCap"), "ten seconds of silence do not");
                Set(take.App, "_liveVadTrailingSilenceMs", 0L);
                Set(take.App, "_localConfigured", true);
                Call(take.App, "OnLivePreviewResult", 5, 0L, 1000L, AsrPreviewResult.Failure(1, 1, 0, AsrError.NotLoaded, "test"));
                Set(take.App, "_liveRunCount", 1);
                Call(take.App, "OnLivePreviewResult", 5, 0L, 1000L, AsrPreviewResult.Failure(1, 2, 0, AsrError.NotLoaded, "test"));
                Check(!(bool)Call(take.App, "IsSpeakingAtCap"), "nor does the last verdict of a preview that has lost its model");
            }
            foreach (ShortcutMode mode in new[] { ShortcutMode.Toggle, ShortcutMode.Hybrid }) // Hybrid: hands-free
            {
                using (TakeHarness take = new TakeHarness(mode))
                {
                    take.Speak(1);
                    Call(take.App, "OnTakeReachedCap", 5);
                    take.Shortcut(ShortcutAction.Stop);
                    Check(!take.Flag("_queuedStart"), mode + ": a press right after the cap means stop");
                    take.WaitForTakeEnd();
                    Check(!take.StartTried, mode + ": and is respected");
                }
            }
            foreach (ShortcutMode mode in new[] { ShortcutMode.Hold, ShortcutMode.Hybrid })
            foreach (bool released in new[] { true, false })
            {
                using (TakeHarness take = new TakeHarness(mode))
                {
                    take.Speak(1);
                    Set(take.App, "_triggerPressOpen", true);
                    Call(take.App, "OnTakeReachedCap", 5);
                    if (released) take.Shortcut(ShortcutAction.Stop);
                    Check(take.Flag("_queuedStart") == !released, mode + ": the next take depends on the key still being held");
                    Call(take.App, "EndTakeUi", false, false);
                    Check(take.HookSeesTake == !released, mode + ": a held key stays watched until the next take");
                }
            }
        }

        private static LivePreviewScheduler StartedScheduler()
        {
            LivePreviewScheduler scheduler = new LivePreviewScheduler(null, true);
            string reason;
            Check(scheduler.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 12000, false, out reason), "the preview scheduler starts: " + reason);
            return scheduler;
        }

        private static UiaTextTailResult Element(int controlType, bool textPattern, string id)
        {
            UiaTextTailResult tail = new UiaTextTailResult(false, false, "", false, false, true, id);
            tail.ControlTypeId = controlType;
            tail.TextPatternPresent = textPattern;
            return tail;
        }

        private static bool LiveTypingAllowed(string className, UiaTextTailResult initial, ref string editorId)
        {
            TrayApp app = NewSpeculativeApp(new List<string>());
            Set(app, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", className));
            object[] arguments = { 5, initial, editorId };
            Call(app, "CheckLiveTargetEditable", arguments);
            editorId = (string)arguments[2];
            return Get<bool>(app, "_liveTypingEligible");
        }

        private static void OnlyEditableElementsGetLiveTyping()
        {
            const int button = 50000, edit = 50004, listItem = 50007, document = 50030, pane = 50033;
            const string chromium = "Chrome_WidgetWin_1";
            string id = "";
            Check(!LiveTypingAllowed("Panel", Element(button, false, ""), ref id), "a button gets no live typing");
            Check(!LiveTypingAllowed("Panel", Element(listItem, false, ""), ref id), "a list item gets none");
            UiaTextTailResult readOnly = Element(edit, true, "");
            readOnly.ValuePatternPresent = true;
            readOnly.ValueIsReadOnly = true;
            Check(!LiveTypingAllowed("Panel", readOnly, ref id), "a read-only field gets none");
            Check(LiveTypingAllowed("Panel", Element(edit, false, ""), ref id) && LiveTypingAllowed("Panel", Element(document, false, ""), ref id)
                && LiveTypingAllowed("Panel", Element(pane, true, ""), ref id), "an edit, a document and anything with text do");
            Check(LiveTypingAllowed("Panel", new UiaTextTailResult(false, false, "", true), ref id)
                && LiveTypingAllowed("Panel", new UiaTextTailResult(false, false, "", false), ref id), "no answer does not block");

            int reads = 0;
            UiaTextTailResult answer = Element(document, true, "7.7");
            UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars) { reads++; return answer; };
            try
            {
                Check(!LiveTypingAllowed("Panel", Element(pane, false, ""), ref id) && reads == 0, "a pane elsewhere is not asked twice");
                Check(LiveTypingAllowed(chromium, Element(pane, false, ""), ref id) && reads == 1 && id == "7.7", "Chromium is asked once more and tells its editor");
                id = "1.1";
                Check(LiveTypingAllowed(chromium, Element(pane, false, ""), ref id) && id == "1.1", "a known editor id stays");
                answer = Element(pane, false, "");
                reads = 0;
                Check(!LiveTypingAllowed(chromium, Element(pane, false, ""), ref id) && reads == 1, "one retry only");

                // The caption goes on without live typing, and nothing typed means a normal delivery.
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    Set(take.App, "_liveActiveMode", LivePreviewMode.Both);
                    take.Overlay.ShowMode(Murmur.App.Ui.OverlayMode.Recording, "");
                    Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Panel"));
                    object[] arguments = { 5, Element(button, false, ""), "" };
                    Call(take.App, "CheckLiveTargetEditable", arguments);
                    Call(take.App, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "", "hello world", true));
                    Check(take.Flag("_liveShownCaption") && Get<StringBuilder>(take.App, "_liveTypedBuilder").Length == 0, "the caption still shows the words");
                    Check(!(bool)Call(take.App, "TryDeliverLiveTypedTake", 5, "hello world", null, false, false), "the final text is delivered normally");
                    Check(take.Log.IndexOf("Live typing skipped for take 5: focused element is not editable.", StringComparison.Ordinal) > 0
                        && take.Log.IndexOf("hello", StringComparison.Ordinal) < 0, "the log says why, without any text");
                }
            }
            finally { UiaPasswordCheck.TailProbeOverride = null; }

            // The control turned read-only before the final patch.
            foreach (bool turnedReadOnly in new[] { true, false })
            {
                using (AwayHarness take = VerifiedTake())
                {
                    take.Say("hello world", "");
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars)
                    {
                        UiaTextTailResult tail = new UiaTextTailResult(true, false, "hello world", false, false, true, "421.7");
                        tail.ValuePatternPresent = true;
                        tail.ValueIsReadOnly = turnedReadOnly;
                        return tail;
                    };
                    Check(take.Finish("hello world again").Action == (turnedReadOnly ? ReconcileAction.DivergedClipboardOnly : ReconcileAction.TailPatch),
                        "only a control that still takes text gets the final patch");
                }
            }
        }

        // The same check, reached through the real start of a take's preview.
        private static void TakeStartChecksTheFocusedElement()
        {
            string root = Path.Combine(Path.GetTempPath(), "murmur-wiring-start-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (string element in new[] { "edit", "button", "open edit" })
                {
                    bool editable = element != "button", types = element == "edit";
                    using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                    using (LocalTranscriber local = NewChunkTestLocal(WriteChunkTestModels(root, "cohere-transcribe-2.0-Q4_K_M.gguf")))
                    using (Control window = new Control())
                    {
                        window.CreateControl();
                        TakeTarget target = new TakeTarget();
                        target.Window = target.Focus = window.Handle;
                        target.EditUnfinished = element == "open edit";
                        Set(take.App, "_local", local);
                        Set(take.App, "_localConfigured", true);
                        Set(take.App, "_takeLocal", true);
                        Set(take.App, "_takeTarget", target);
                        take.Settings.LivePreview = LivePreviewMode.Both;
                        UiaPasswordCheck.TailProbeOverride = delegate(IntPtr hwnd, IntPtr focus, int maxChars)
                        {
                            return Element(editable ? 50004 : 50000, false, "3.3");
                        };
                        Call(take.App, "StartLocalLivePreview", 5);
                        Check(Get<LivePreviewScheduler>(take.App, "_liveScheduler") != null && Get<Timer>(take.App, "_livePreviewTimer").Enabled,
                            "the preview runs either way (" + take.Log + ")");
                        Check(Get<LiveTypingTarget>(take.App, "_liveTarget") != null && take.Flag("_liveTypingEligible") == types,
                            "live typing starts only in an element that takes text, and not in an open edit (" + take.Log + ")");
                        Call(take.App, "StopLocalLivePreviewTimers");
                    }
                }
            }
            finally
            {
                UiaPasswordCheck.TailProbeOverride = null;
                try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public uint Style;
            public IntPtr Procedure;
            public int ClassExtra, WindowExtra;
            public IntPtr Instance, Icon, Cursor, Background;
            public string Menu, Name;
        }
        [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WindowClass value);
        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint extended, string name, string title, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr value);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);

        // A heavy Electron app that nobody has read before shows its bare window first and its text a moment later.
        private static void SleepingChromiumAppIsAskedAgain()
        {
            foreach (string what in new[] { "wakes", "never wakes", "works at once", "other app" })
            {
                WindowClass form = new WindowClass();
                form.Name = what == "other app" ? "Murmur_Test_Window" : "Chrome_WidgetWin_7";
                form.Procedure = GetProcAddress(GetModuleHandle("user32.dll"), "DefWindowProcW");
                RegisterClass(ref form); // fails harmlessly the second time
                IntPtr window = CreateWindowEx(0, form.Name, "", 0x80000000, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Check(window != IntPtr.Zero, "a hidden window of that class");
                UiaPasswordCheck.WindowTitleOverride = delegate { return "Editor"; };
                try
                {
                    int reads = 0;
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr hwnd, IntPtr focus, int maxChars)
                    {
                        reads++;
                        if (what == "works at once" || (what == "wakes" && reads > 4)) return new UiaTextTailResult(true, false, "Dear team", false, false, true, "7.1");
                        return reads == 3 ? new UiaTextTailResult(false, false, "", true) : Element(50033, false, "1.1");
                    };
                    TrayApp app = NewContextProbeApp(typeof(TrayApp), Private);
                    Get<TakeTarget>(app, "_takeTarget").Window = window;
                    Call(app, "BeginTakeContextSnapshot", 9);
                    for (int i = 0; i < 130 && Get<string>(app, "_takeTextBeforeCaret") == null; i++) { Application.DoEvents(); Thread.Sleep(10); }
                    bool read = what == "wakes" || what == "works at once";
                    Check((Get<string>(app, "_takeTextBeforeCaret") == "Dear team") == read, what + ": the text before the caret");
                    Check(what == "never wakes" ? reads > 4 && reads <= 11 : reads == (what == "wakes" ? 5 : 1), what + ": reads (" + reads + ")");
                }
                finally
                {
                    DestroyWindow(window);
                    UiaPasswordCheck.WindowTitleOverride = null;
                    ResetLiveSeams();
                }
            }
            foreach (string what in new[] { "wakes", "key meanwhile", "away meanwhile", "stopped meanwhile", "a button" })
            {
                using (AwayHarness take = EditTake(LiveTargetTier.TierC_CommittedOnly, "We met on Monday and", " Regards"))
                {
                    Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Chrome_WidgetWin_1", null));
                    Set(take.App, "_livePreviewTakeId", 5);
                    Func<IntPtr, IntPtr, int, UiaTextTailResult> awake = UiaPasswordCheck.TailProbeOverride;
                    UiaPasswordCheck.TailProbeOverride = delegate { return Element(what == "a button" ? 50000 : 50033, false, "1.1"); };
                    Call(take.App, "ReadLiveTarget", 5);
                    Check(!take.Flag("_liveTypingEligible") && take.Flag("_liveTargetAsleep") == (what != "a button"), what + ": no live typing yet");
                    Speak(take, "Then we shared");
                    Check(take.Sent.Count == 0, what + ": and nothing typed");
                    UiaPasswordCheck.TailProbeOverride = awake;
                    if (what == "key meanwhile") take.Key(LeftKey);
                    if (what == "away meanwhile") take.Foreground = AwayHarness.Other;
                    if (what == "stopped meanwhile") Set(take.App, "_stopping", true);
                    if (what == "a button") continue;
                    Call(take.App, "WakeLiveTarget", 5);
                    Check(take.Flag("_liveTypingEligible") == (what == "wakes"), what + ": live typing starts after all, if nothing happened");
                    if (what != "wakes") continue;
                    Check(Get<LiveTypingTarget>(take.App, "_liveTarget").EditorRuntimeId == take.EditorId && Get<string>(take.App, "_liveTextAfterCaret") == " Regards", "the box is known like any other");
                    take.Say("Then we shared the report", "");
                    take.TypeQueued();
                    Check(take.Text == "We met on Monday and then we shared the report", "and all words are there, with space and case (" + take.Text + ")");
                }
            }
        }

        private static void PowerMessagesReachTheTray()
        {
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Set(take.App, "_stopping", true);
                Call(take.App, "StartSettingsMessages");
                Murmur.App.Settings.TrayMessageWindow messages = Get<Murmur.App.Settings.TrayMessageWindow>(take.App, "_messages");
                try
                {
                    messages.PowerSuspended();
                    Check(take.Flag("_sessionLocked"), "sleep reaches the tray before the broadcast returns");
                    messages.PowerResumed();
                    Check(!take.Flag("_sessionLocked") && take.Flag("_recycleLocalAfterTake"), "waking up does too");
                }
                finally { messages.Dispose(); }
            }
        }

        private static string LoadedKey(LocalTranscriber local)
        {
            return (string)typeof(LocalTranscriber).GetField("loadedKey", Private).GetValue(local);
        }

        private static void PreviewSurvivesWorkerHiccups()
        {
            // The model gets ready 12 s into the take: the box starts with the first word all the same.
            using (AwayHarness take = VerifiedTake())
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                LivePreviewScheduler scheduler = StartedScheduler();
                Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
                audio.Begin(5);
                audio.Append(new short[16000 * 13], 0, 16000 * 13);
                Set(take.App, "_takeAudio", audio);
                Set(take.App, "_localLock", new object());
                Set(take.App, "_local", local);
                Set(take.App, "_localConfigured", true);
                Set(take.App, "_takeLocal", true);
                Set(take.App, "_liveScheduler", scheduler);
                Set(take.App, "_liveCommitter", new LocalAgreementCommitter(scheduler.TailStabilityMarginMs));
                ulong revision = 0;
                for (int at = 600; at <= 12400; at += 400)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(at, 0, false, false);
                    if (!plan.ShouldRun) continue;
                    AsrPreviewResult result = AsrPreviewResult.Failure(1, ++revision, plan.WindowStartMs, at < 4000 ? AsrError.NotLoaded : AsrError.Cancelled, "Engine busy.");
                    result.Aborted = at >= 4000;
                    if (at >= 11800)
                    {
                        List<AsrWord> words = new List<AsrWord>();
                        for (int i = 0; i < 11; i++)
                            if (i * 1000 >= plan.WindowStartMs) words.Add(new AsrWord { Text = (i == 4 ? "Word" : "word") + (char)('a' + i) + (i == 3 ? "." : ""), StartMs = i * 1000, EndMs = i * 1000 + 700 });
                        result = new AsrPreviewResult { Id = 1, Revision = revision, WindowStartMs = plan.WindowStartMs, AudioMs = plan.WindowEndMs - plan.WindowStartMs, RunMs = 400, Text = "", Words = words.ToArray() };
                    }
                    Call(take.App, "OnLivePreviewResult", 5, plan.WindowStartMs, plan.WindowEndMs, result);
                }
                take.TypeQueued();
                Check(take.Text == "worda wordb wordc wordd. Worde wordf wordg wordh wordi wordj wordk", "a late model types the take from its start, full stops included (" + take.Text + ")");
            }
            FieldInfo loadedKey = typeof(LocalTranscriber).GetField("loadedKey", Private);
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                LivePreviewScheduler scheduler = StartedScheduler();
                Set(take.App, "_liveScheduler", scheduler);
                Set(take.App, "_localConfigured", true);
                ulong revision = 0;
                Action<AsrError> fail = delegate(AsrError error)
                {
                    Set(take.App, "_liveInFlight", true);
                    Call(take.App, "OnLivePreviewResult", 5, 0L, 1000L, AsrPreviewResult.Failure(1, ++revision, 0, error, "test"));
                    Check(!take.Flag("_liveInFlight") && Get<ulong>(take.App, "_liveLastAppliedRevision") == revision, "the failed preview is settled");
                };
                // A cold start: the model is loading for longer than three previews.
                for (int i = 0; i < 6; i++) fail(AsrError.NotLoaded);
                Check(!scheduler.DisabledForTake, "a model that is still loading does not end the preview");

                Set(take.App, "_liveRunCount", 1);
                Set(take.App, "_liveLastReloadKickTick", unchecked(Environment.TickCount - 6000));
                loadedKey.SetValue(take.Local, "model");
                fail(AsrError.MemoryLimit);
                Check(LoadedKey(take.Local) == null, "a lost model is reloaded");
                loadedKey.SetValue(take.Local, "model");
                fail(AsrError.WorkerCrashed);
                Check(LoadedKey(take.Local) == "model" && !scheduler.DisabledForTake, "at most one reload in five seconds, and two failures are tolerated");
                fail(AsrError.NotLoaded);
                for (int i = 0; i < 20; i++) fail(AsrError.NotLoaded);
                Check(!scheduler.DisabledForTake, "a model that stays away does not end the preview");
                Set(take.App, "_liveLastReloadKickTick", unchecked(Environment.TickCount - 16000));
                AsrPreviewResult tripped = AsrPreviewResult.Failure(1, ++revision, 0, AsrError.MemoryLimit, "test");
                tripped.Aborted = true;
                Call(take.App, "OnLivePreviewResult", 5, 0L, 1000L, tripped);
                Check(LoadedKey(take.Local) == null, "a decode stopped because memory ran out reloads the model at once");
                loadedKey.SetValue(take.Local, "model");
                Func<AsrError, int, bool> reloads = delegate(AsrError error, int secondsAfterLast)
                {
                    loadedKey.SetValue(take.Local, "model");
                    Set(take.App, "_liveLastReloadKickTick", unchecked(Environment.TickCount - secondsAfterLast * 1000 - 100));
                    fail(error);
                    return LoadedKey(take.Local) == null;
                };
                foreach (AsrError broken in new[] { AsrError.WorkerCrashed, AsrError.MemoryLimit })
                {
                    Set(take.App, "_liveCrashes", 0);
                    for (int i = 0; i < 4; i++) Check(reloads(AsrError.NotLoaded, 5), "while memory is short a load is tried every 5 s");
                    fail(broken);
                    fail(broken);
                    Check(!reloads(broken, 10) && !reloads(AsrError.NotLoaded, 10) && reloads(AsrError.NotLoaded, 15), "a worker that keeps failing is loaded less often: " + broken);
                }
                Call(take.App, "ClearLiveTakeState");
                Call(take.App, "KickLocalReloadAfterWorkerError", take.Local);
                Check(LoadedKey(take.Local) == null, "the next take may reload at once");
            }

            // Native streaming gives up as before, but asks for the reload first.
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                object state = Activator.CreateInstance(typeof(TrayApp).GetNestedType("LiveStreamTakeState", BindingFlags.NonPublic), 5);
                Set(take.App, "_liveStreamState", state);
                Set(take.App, "_liveStreamingWanted", true);
                Set(take.App, "_localConfigured", true);
                Set(take.App, "_liveLastReloadKickTick", unchecked(Environment.TickCount - 6000));
                loadedKey.SetValue(take.Local, "model");
                Call(take.App, "OnStreamPreviewResult", 5, state, 16000, StreamUpdateResult.Failure(1, AsrError.WorkerCrashed, "test"));
                Check(LoadedKey(take.Local) == null && take.Flag("_liveStreamingFailed") && !take.Flag("_liveStreamingWanted"), "a crashed stream reloads the model and falls back");
            }
        }

        // The model is late, and the voice detector hears no speech in a window that has words all the same.
        private static void QuietWordsAreNotSilence()
        {
            using (AwayHarness take = VerifiedTake())
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                LivePreviewScheduler scheduler = StartedScheduler();
                Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
                audio.Begin(5);
                audio.Append(new short[16000 * 15], 0, 16000 * 15);
                Set(take.App, "_takeAudio", audio);
                Set(take.App, "_localLock", new object());
                Set(take.App, "_local", local);
                Set(take.App, "_localConfigured", true);
                Set(take.App, "_takeLocal", true);
                Set(take.App, "_liveScheduler", scheduler);
                Set(take.App, "_liveCommitter", new LocalAgreementCommitter(scheduler.TailStabilityMarginMs));
                scheduler.PlanNext(600, 0, false, false); // no model yet
                ulong revision = 0;
                int decodes = 0;
                for (int at = 12000; at <= 14000; at += 200)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(at, Get<LocalAgreementCommitter>(take.App, "_liveCommitter").CommittedEndMs, false, false);
                    if (!plan.ShouldRun) continue;
                    List<AsrWord> words = new List<AsrWord>();
                    for (int i = 0; i * 1000 + 700 <= plan.WindowEndMs; i++)
                        if (i * 1000 >= plan.WindowStartMs) words.Add(new AsrWord { Text = "word" + (char)('a' + i), StartMs = i * 1000, EndMs = i * 1000 + 700 });
                    Call(take.App, "OnLivePreviewResult", 5, plan.WindowStartMs, plan.WindowEndMs, new AsrPreviewResult { Id = 1, Revision = ++revision, WindowStartMs = plan.WindowStartMs,
                        AudioMs = plan.WindowEndMs - plan.WindowStartMs, RunMs = 100, Text = "", Words = words.ToArray(), VadUsed = true, VadHasSpeech = decodes++ > 0 });
                    take.TypeQueued();
                }
                Check(decodes > 1 && take.Text.StartsWith("worda wordb wordc wordd worde wordf wordg wordh wordi wordj", StringComparison.Ordinal), "quiet words at the start of a late take are typed (" + take.Text + ")");
            }
        }

        // 2 s of speech, a pause of 5 s with a breath every 400 ms, speech again. The loudness rule sees no pause, the voice detector does.
        private static void BreathsInAPauseAreSilence()
        {
            foreach (bool quietWord in new[] { false, true })
                using (AwayHarness take = VerifiedTake())
                using (LocalTranscriber local = new LocalTranscriber(null))
                {
                    LivePreviewScheduler scheduler = StartedScheduler();
                    Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
                    audio.Begin(5);
                    short[] sound = MakeWave3Tone(16000 * 8);
                    for (int i = 16000 * 2; i < 16000 * 7; i++) sound[i] = (short)(i % 6400 < 3200 ? sound[i] / 50 : sound[i] / 400);
                    audio.Append(sound, 0, sound.Length);
                    Set(take.App, "_takeAudio", audio);
                    Set(take.App, "_localLock", new object());
                    Set(take.App, "_local", local);
                    Set(take.App, "_localConfigured", true);
                    Set(take.App, "_takeLocal", true);
                    Set(take.App, "_liveScheduler", scheduler);
                    Set(take.App, "_liveCommitter", new LocalAgreementCommitter(scheduler.TailStabilityMarginMs));
                    int start, end, soundStart;
                    Check(!audio.FindPause(16000 * 8, out start, out end, out soundStart), "breaths are too loud for the loudness rule");
                    ulong revision = 0;
                    for (int at = 1800; at <= 7200; at += 360)
                    {
                        List<AsrWord> words = new List<AsrWord> { new AsrWord { Text = "before", StartMs = 1500, EndMs = 2000 } };
                        if (quietWord && at > 4300) words.Add(new AsrWord { Text = "quiet", StartMs = 3900, EndMs = 4200 }); // the detector misses it
                        Call(take.App, "OnLivePreviewResult", 5, 1000L, (long)at, new AsrPreviewResult { Id = 1, Revision = ++revision, WindowStartMs = 1000,
                            AudioMs = at - 1000, RunMs = 100, Text = "", Words = words.ToArray(), VadUsed = true, VadHasSpeech = true, VadTrailingSilenceMs = at < 7000 ? Math.Max(0, at - 2000) : 100 });
                    }
                    Check(scheduler.HasDetector && scheduler.LastPause(out start, out end, out soundStart)
                        && start == (quietWord ? 4200 : 2000) * 16 && end == 6840 * 16, "the detector hears the pause, up to the last silent window, and never over a word (" + start / 16 + "-" + end / 16 + ")");
                }
        }

        // A slow decode, then the engine is busy: the attempts go on at the normal pace, with a window of the normal length.
        private static void RefusedDecodesAreNotLate()
        {
            using (AwayHarness take = VerifiedTake())
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                LivePreviewScheduler scheduler = StartedScheduler();
                Set(take.App, "_localLock", new object());
                Set(take.App, "_local", local);
                Set(take.App, "_localConfigured", true);
                Set(take.App, "_takeLocal", true);
                Set(take.App, "_liveScheduler", scheduler);
                Set(take.App, "_liveCommitter", new LocalAgreementCommitter(scheduler.TailStabilityMarginMs));
                ulong revision = 0;
                long last = 0;
                List<string> refused = new List<string>();
                for (long at = 9000; at < 16000; at += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(at, 4000, false, false);
                    if (!plan.ShouldRun) continue;
                    bool busy = ++revision > 4;
                    if (busy) refused.Add((at - last) + " ms later, " + plan.SampleCount / 16 + " ms long");
                    if (revision > 5) Check(at - last < 2 * scheduler.CurrentStrideMs && plan.SampleCount <= scheduler.MaxWindowMs * 16,
                        "a refused decode makes the next one neither late nor long (" + String.Join("; ", refused.ToArray()) + ")");
                    last = at;
                    Call(take.App, "OnLivePreviewResult", 5, plan.WindowStartMs, plan.WindowEndMs, new AsrPreviewResult { Id = revision, Revision = revision, WindowStartMs = plan.WindowStartMs,
                        AudioMs = busy ? 0 : 3500, RunMs = busy ? 0 : revision == 4 ? 660 : 140, Text = "", Words = new AsrWord[0], Aborted = busy, Error = busy ? AsrError.Cancelled : AsrError.Ok });
                }
                Check(refused.Count > 8 && !scheduler.DisabledForTake, "the attempts go on (" + refused.Count + ")");
            }
        }

        // The PC is slow and the engine is busy for 20 s: what was said meanwhile comes in parts, each typed after one decode.
        private static void PartsOfALongGapAreTypedAtOnce()
        {
            using (AwayHarness take = VerifiedTake())
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                LivePreviewScheduler scheduler = StartedScheduler();
                Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
                audio.Begin(5);
                audio.Append(new short[16000 * 40], 0, 16000 * 40);
                LocalAgreementCommitter committer = new LocalAgreementCommitter(scheduler.TailStabilityMarginMs);
                Set(take.App, "_takeAudio", audio);
                Set(take.App, "_localLock", new object());
                Set(take.App, "_local", local);
                Set(take.App, "_localConfigured", true);
                Set(take.App, "_takeLocal", true);
                Set(take.App, "_liveScheduler", scheduler);
                Set(take.App, "_liveCommitter", committer);
                ulong revision = 0;
                int parts = 0;
                for (int at = 600; at <= 38000; at += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(at, committer.CommittedEndMs, false, false);
                    if (!plan.ShouldRun) continue;
                    bool busy = at > 8000 && at < 28000;
                    List<AsrWord> words = new List<AsrWord>();
                    for (int i = 0; i * 1000 + 700 <= plan.WindowEndMs; i++)
                        if (i * 1000 >= plan.WindowStartMs) words.Add(new AsrWord { Text = "word" + (char)('a' + i / 26) + (char)('a' + i % 26), StartMs = i * 1000, EndMs = i * 1000 + 700 });
                    double length = plan.WindowEndMs - plan.WindowStartMs;
                    bool part = !busy && scheduler.HeardPart;
                    string before = take.Text;
                    Call(take.App, "OnLivePreviewResult", 5, plan.WindowStartMs, plan.WindowEndMs, new AsrPreviewResult { Id = 1, Revision = ++revision, WindowStartMs = plan.WindowStartMs,
                        AudioMs = length, RunMs = busy ? 0 : length * 0.4, Text = "", Words = words.ToArray(), Aborted = busy, Error = busy ? AsrError.Cancelled : AsrError.Ok });
                    take.TypeQueued();
                    if (!part) continue;
                    parts++;
                    Check(committer.CommittedEndMs > plan.WindowEndMs - 2000 && take.Text.Length > before.Length, "a part is typed after one decode (" + committer.CommittedEndMs + " of " + plan.WindowEndMs + ")");
                }
                Check(parts >= 1, "a slow PC takes the gap in parts");
                string[] typed = take.Text.Split(' ');
                for (int i = 0; i < typed.Length; i++) Check(typed[i] == "word" + (char)('a' + i / 26) + (char)('a' + i % 26), "no word is missing or doubled: " + i + " is " + typed[i]);
                Check(typed.Length > 20, "and it goes on (" + typed.Length + ")");
            }
        }

        private static void SlowPcPutsOffTheChunkDecode()
        {
            foreach (string pc in new[] { "fast", "slow", "slow for too long" })
            {
                TrayApp app = NewBareTrayApp(typeof(TrayApp), Private);
                Set(app, "_livePreviewTakeId", 5);
                Set(app, "_takeId", 6);   // the decode itself ends at once
                Set(app, "_cachedChunks", NewCachedEntryList(typeof(TrayApp).GetNestedType("CachedChunkEntry", BindingFlags.NonPublic)));
                Set(app, "_cachedChunkLock", new object());
                Set(app, "_takeVocabulary", new string[0]);
                Set(app, "_livePauseDetected", true);
                LivePreviewScheduler scheduler = StartedScheduler();
                scheduler.RecordObservation(pc == "fast" ? 200 : 900, 3500, true, false);
                Set(app, "_liveScheduler", scheduler);
                using (LocalTranscriber local = new LocalTranscriber(null))
                    Check((bool)Call(app, "MaybeStartBackgroundChunkDecode", 5, (pc == "slow for too long" ? 51 : 40) * 16000, local) == (pc != "slow"), pc + ": when the chunk is decoded");
            }
        }

        // No caption, and live typing is not possible in this box.
        private static void UnseenWordsAreDecodedSeldom()
        {
            LivePreviewScheduler scheduler = StartedScheduler();
            foreach (bool unseen in new[] { false, true })
            {
                string reason;
                scheduler.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 12000, false, out reason);
                Check(!scheduler.Unseen, "a take starts with words that are seen");
                scheduler.Unseen = unseen;
                int decodes = 0;
                for (int at = 30; at < 60000; at += 30)
                {
                    PreviewWindowPlan plan = scheduler.PlanNext(at, Math.Max(0, at - 1500), false, false, at % 5000 > 4000);
                    if (!plan.ShouldRun) continue;
                    decodes++;
                    scheduler.RecordObservation(150, plan.WindowEndMs - plan.WindowStartMs, true, false);
                }
                Check(unseen ? decodes <= 30 : decodes > 140, "decodes in a minute: " + decodes + (unseen ? ", unseen" : ""));
            }
        }

        // The decode of the whole take that starts in a pause: the live decodes are refused while it holds the engine.
        private static void SlowPauseDecodesDoNotCostLiveWords()
        {
            FieldInfo gate = typeof(LocalTranscriber).GetField("gate", Private);
            foreach (string how in new[] { "quick", "slow", "slow, speech goes on", "still running", "late engine" })
            {
                using (AwayHarness take = VerifiedTake())
                using (LocalTranscriber local = new LocalTranscriber(null))
                {
                    LivePreviewScheduler scheduler = StartedScheduler();
                    Murmur.App.Audio.TakeAudioBuffer audio = new Murmur.App.Audio.TakeAudioBuffer();
                    audio.Begin(5);
                    short[] tone = MakeWave3Tone(16000 * 5);
                    audio.Append(tone, 0, tone.Length);
                    Set(take.App, "_takeAudio", audio);
                    Set(take.App, "_localLock", new object());
                    Set(take.App, "_local", local);
                    Set(take.App, "_localConfigured", true);
                    Set(take.App, "_takeLocal", true);
                    Set(take.App, "_livePreviewCancellation", new System.Threading.CancellationTokenSource());
                    Set(take.App, "_speculativeLock", new object());
                    Set(take.App, "_speculativeAttemptedEpoch", -1);
                    Set(take.App, "_cachedChunkLock", new object());
                    Set(take.App, "_liveScheduler", scheduler);
                    Set(take.App, "_liveCommitter", new LocalAgreementCommitter(scheduler.TailStabilityMarginMs));
                    ulong revision = 0;
                    Action<int, int> hear = delegate(int at, int count)
                    {
                        PreviewWindowPlan plan = scheduler.PlanNext(at, 0, false, false);
                        Check(plan.ShouldRun, how + ": a live decode is planned at " + at);
                        List<AsrWord> words = new List<AsrWord>();
                        for (int i = 0; i < count; i++) words.Add(new AsrWord { Text = "word" + (char)('a' + i), StartMs = i * 400, EndMs = i * 400 + 300 });
                        Call(take.App, "OnLivePreviewResult", 5, plan.WindowStartMs, plan.WindowEndMs, new AsrPreviewResult { Id = 1, Revision = ++revision,
                            WindowStartMs = plan.WindowStartMs, AudioMs = at, RunMs = 100, Text = "", Words = words.ToArray() });
                        take.TypeQueued();
                    };
                    Func<object> pause = delegate
                    {
                        Call(take.App, "MaybeStartSpeculativeFinal", 5, 16000 * 5, true, new string[0], local);
                        return Get<object>(take.App, "_speculativeFinal");
                    };
                    Action<object> finished = delegate(object run) { Check(((System.Threading.ManualResetEventSlim)run.GetType().GetField("Done").GetValue(run)).Wait(5000), how + ": the pause decode ends"); };

                    if (how == "late engine")
                    {
                        scheduler.PlanNext(600, 0, false, false);
                        scheduler.PlanNext(6000, 0, false, false);
                        Check(scheduler.StartedLate && pause() == null, "no pause decode while the live text catches up");
                        for (int i = 0; i < 8; i++) scheduler.RecordObservation(100, 3000, true, false);
                        scheduler.PlanNext(12000, 11000, false, false);
                        Check(pause() == null && Call(take.App, "TakeSpeculativeFinalRun") == null, "nor later in that take, and key-up waits for nothing");
                        Check(scheduler.StartedLate, "the take stays a late one");
                        string reason;
                        scheduler.BeginTake(LocalModelTier.Cohere2B, AsrBackend.Vulkan, 12000, false, out reason);
                        Check(!scheduler.StartedLate && pause() != null, "the next take has them again");
                        finished(pause());
                        continue;
                    }

                    hear(1200, 3);
                    object held = gate.GetValue(local), first, second;
                    System.Threading.Monitor.Enter(held);   // the engine is busy for as long as this is held
                    try
                    {
                        first = pause();
                        Check(first != null, how + ": the first pause starts a decode");
                        if (how != "quick") System.Threading.Thread.Sleep(700); // it has begun by now
                        if (how == "slow, speech goes on" || how == "still running") Call(take.App, "NoteSpeechResumedAfterPause");
                        if (how == "still running") Check(pause() == null, "no second decode waits behind the one that still runs");
                        else if (how != "quick") Thread.Sleep(800);
                    }
                    finally { System.Threading.Monitor.Exit(held); }
                    finished(first);
                    if (how == "slow")
                    {
                        // Key-up in this very pause: what a slow decode found is still used.
                        first.GetType().GetField("Outcome").SetValue(first, new LocalOutcome { Ok = true, Text = "all of it" });
                        object[] adopt = { first, null };
                        Check(Object.ReferenceEquals(Get<object>(take.App, "_speculativeFinal"), first)
                            && (bool)typeof(TrayApp).GetMethod("TryAdoptSpeculativeFinal", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, adopt), "a slow decode is still adopted");
                    }
                    if (how == "quick" || how == "slow") Call(take.App, "NoteSpeechResumedAfterPause");
                    second = pause();
                    bool quick = how == "quick" || how == "still running";
                    Check((second != null) == quick, how + ": the next pause starts " + (quick ? "one again" : "none"));
                    if (second != null) finished(second);
                    hear(2600, 6);
                    hear(4000, 9);
                    Check(take.Text.StartsWith("worda wordb wordc wordd worde wordf", StringComparison.Ordinal), how + ": the live text goes on [" + take.Text + "]");
                    if (!quick) Check(Call(take.App, "TakeSpeculativeFinalRun") == null, how + ": key-up waits for nothing");
                    Check(Final(take, "worda wordb wordc wordd worde wordf wordg wordh wordi wordj") == "worda wordb wordc wordd worde wordf wordg wordh wordi wordj", how + ": the final text is complete");
                    if (quick) continue;
                    Call(take.App, "ClearLiveTakeState");
                    Check(Get<object>(take.App, "_lastPauseDecode") == null, how + ": the next take starts fresh");
                }
            }
        }

        private static void ChunkCacheRetriesAfterAWhile()
        {
            TrayApp app = NewBareTrayApp(typeof(TrayApp), Private);
            Set(app, "_cachedChunks", NewCachedEntryList(typeof(TrayApp).GetNestedType("CachedChunkEntry", BindingFlags.NonPublic)));
            Set(app, "_cachedChunkLock", new object());
            Set(app, "_takeVocabulary", new string[0]);
            Set(app, "_livePauseDetected", true);
            using (LocalTranscriber local = new LocalTranscriber(null))
            {
                Func<bool> decode = delegate { return (bool)Call(app, "MaybeStartBackgroundChunkDecode", 5, 45 * 16000, local); };
                for (int failures = 1; failures <= 5; failures++)
                {
                    int run = (int)Call(app, "BeginCachedChunkRunLocked");
                    Call(app, "FailCachedChunkRun", run);
                    Call(app, "EndCachedChunkRun", run);
                    Check(Get<int>(app, "_cachedChunkFailCount") == failures && !decode(), "a failed chunk is not retried at once");
                    Set(app, "_cachedChunkFailedAtTick", unchecked(Environment.TickCount - 10001));
                    if (failures == 5) break;
                    Check(decode() && !Get<bool>(app, "_cachedChunkFailed"), "ten seconds later it is");
                    for (int i = 0; i < 200 && Get<bool>(app, "_cachedChunkDecodeInFlight"); i++) Thread.Sleep(5);
                    Check(!Get<bool>(app, "_cachedChunkDecodeInFlight"), "the retry ends");
                }
                Check(!decode(), "after five failures the take gives up on the cache");
                Call(app, "ResetCachedChunkState");
                Check(Get<int>(app, "_cachedChunkFailCount") == 0 && decode(), "the next take starts fresh");
            }
        }

        // Keeps the clipboard busy, so a test can take the copy path without changing the user's clipboard.
        private static void WithBusyClipboard(Action run)
        {
            using (System.Threading.ManualResetEvent opened = new System.Threading.ManualResetEvent(false))
            using (System.Threading.ManualResetEvent done = new System.Threading.ManualResetEvent(false))
            {
                bool busy = false;
                Thread holder = new Thread(delegate()
                {
                    using (Control window = new Control())
                    {
                        window.CreateControl();
                        for (int i = 0; i < 100 && !busy; i++)
                        {
                            busy = ClipboardWriter.OpenClipboard(window.Handle);
                            if (!busy) Thread.Sleep(20);
                        }
                        opened.Set();
                        done.WaitOne();
                        if (busy) ClipboardWriter.CloseClipboard();
                    }
                });
                holder.IsBackground = true;
                holder.SetApartmentState(System.Threading.ApartmentState.STA);
                holder.Start();
                try
                {
                    opened.WaitOne();
                    Check(busy, "the clipboard can be reserved for the test");
                    run();
                }
                finally
                {
                    done.Set();
                    holder.Join();
                }
            }
        }

        private sealed class FakeFront : IWindowApi
        {
            public IntPtr Front = new IntPtr(0x600); // the taskbar
            public int Activations;
            public IntPtr Foreground() { return Front; }
            public bool Exists(IntPtr window) { return true; }
            public uint ProcessOf(IntPtr window) { return 10; }
            public long ProcessStart(uint processId) { return 1000; }
            public IntPtr FocusOf(IntPtr window) { return new IntPtr(0x501); }
            public bool IsHung(IntPtr window) { return false; }
            public bool IsMinimized(IntPtr window) { return false; }
            public void Unminimize(IntPtr window) { }
            public void Activate(IntPtr window, IntPtr focus) { Activations++; Front = window; }
            public void Wait(int milliseconds) { }
        }

        private static void PasteLastInTheTrayMenu()
        {
            using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
            {
                Set(take.App, "_takeId", 0);
                take.Settings.KeepHistory = false;
                Func<Murmur.App.Ui.TrayItem> item = delegate
                {
                    List<Murmur.App.Ui.TrayItem> menu = (List<Murmur.App.Ui.TrayItem>)Call(take.App, "BuildMenu");
                    int recent = menu.FindIndex(delegate(Murmur.App.Ui.TrayItem i) { return i.Text == "Recent"; });
                    return menu[recent + 1];
                };
                Check(item().Text == "Paste last dictation   " + take.Settings.PasteLastShortcut.Label, "Paste last is right under Recent, with its shortcut");
                Check(!item().Enabled, "greyed out while there is nothing to paste");
                Set(take.App, "_lastTranscript", "the last words");
                Check(item().Enabled, "available once there is a transcript");
                Set(take.App, "_takeId", 5);
                Check(!item().Enabled, "greyed out during a take");
                Set(take.App, "_takeId", 0);
                take.Settings.PasteLastShortcut = ShortcutBinding.None;
                Check(item().Text == "Paste last dictation", "no shortcut, no shortcut text");

                Func<bool> micLine = delegate
                {
                    return ((List<Murmur.App.Ui.TrayItem>)Call(take.App, "BuildMenu")).Exists(
                        delegate(Murmur.App.Ui.TrayItem i) { return i.IsHeader && i.Text == "Microphone: Headset (WH-1000XM5)"; });
                };
                Check(!micLine() && TrayApp.MicHeader(null) == null && TrayApp.MicHeader(" ") == null, "no microphone line without a name");
                Set(take.App, "_micName", "Headset (WH-1000XM5)");
                Check(micLine(), "the menu names the microphone");
                string shortened = TrayApp.MicHeader("Microphone Array (Intel\u00ae Smart Sound Technology for Digital Microphones)");
                Check(shortened == "Microphone: Microphone Array (Intel\u00ae Smar\u2026", "a long name is shortened (got \"" + shortened + "\")");

                // "Start dictation" goes back to the user's window first; "Stop dictation" moves nothing.
                FakeFront windows = new FakeFront();
                FrontWindow front = new FrontWindow(windows, delegate { return "AppWindow"; }, 99, null);
                front.Note(new IntPtr(0x500));
                Set(take.App, "_front", front);
                Set(take.App, "_overlayFailed", true); // so no take really starts
                Func<string, bool> offers = delegate(string text)
                {
                    return ((List<Murmur.App.Ui.TrayItem>)Call(take.App, "BuildMenu")).Exists(delegate(Murmur.App.Ui.TrayItem i) { return i.Text == text; });
                };
                Check(offers("Start dictation") && !offers("Stop dictation"), "the menu offers to start");
                Call(take.App, "StartFromMenu");
                Check(windows.Activations == 1 && windows.Front == new IntPtr(0x500), "a start from the menu brings the user's window back");
                windows.Front = new IntPtr(0x600);
                Set(take.App, "_takeId", 5);
                Check(offers("Stop dictation") && !offers("Start dictation"), "the menu offers to stop");
                Call(take.App, "StartFromMenu"); // a take began while the menu was open
                Check(windows.Activations == 1 && windows.Front == new IntPtr(0x600), "stopping moves no window");
                Set(take.App, "_takeId", 0);
                Set(take.App, "_overlayFailed", false);
                Set(take.App, "_front", null);

                // No window was in front: the text is copied, never pasted somewhere else.
                WithBusyClipboard(delegate { Call(take.App, "PasteLastFromMenu"); });
                Check(Get<string>(take.App, "_lastResultNotice") == "Couldn't copy - open Recent to try again", "a failed copy says so");
                Check(Get<Timer>(take.App, "_pasteTimer") == null && take.Log.IndexOf("the last words", StringComparison.Ordinal) < 0, "nothing is pasted or logged");
            }
        }

        private static void DivergedTakeIsStillLearnedFrom()
        {
            foreach (string editorId in new[] { "421.7", null })
            {
                using (TakeHarness take = new TakeHarness(ShortcutMode.Toggle))
                {
                    CorrectionLearner learner = new CorrectionLearner();
                    Set(take.App, "_correctionLearner", learner);
                    Set(take.App, "_liveTarget", new LiveTypingTarget(FakeTarget, FakeFocus, null, "app.exe", "Editor", editorId));
                    Get<StringBuilder>(take.App, "_liveTypedBuilder").Append("we use wasapi");
                    Set(take.App, "_liveTypingDiverged", true);
                    Set(take.App, "_stopping", true);
                    Check((bool)Call(take.App, "TryDeliverLiveTypedTake", 5, "Today we use WASAPI here", null, false, false), "the diverged take is handled");
                    Timer poll = Get<Timer>(take.App, "_correctionTimer");
                    if (poll != null) poll.Dispose();
                    if (editorId == null) Check(learner.PendingChecks.Count == 0, "an unknown editor is not watched");
                    else Check(learner.PendingChecks.Count == 1 && learner.PendingChecks[0].DeliveredSuffix == "we use wasapi here"
                        && learner.PendingChecks[0].EditorRuntimeId == editorId, "what the box will hold is watched for corrections, not the final wording");
                    Check(take.Log.IndexOf("wasapi", StringComparison.OrdinalIgnoreCase) < 0, "and never logged");
                }
            }
        }
    }
}
