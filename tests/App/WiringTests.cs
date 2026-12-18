using System;
using System.Collections.Generic;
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
                TrayDialogsOpenOnceAndPauseShortcuts();
                Console.WriteLine("PASS: cancelled, superseded and invalid transcript callbacks have no side effects; paste-last always pastes; speculative patching, queue draining, atomic speculative pause, foreign-input and UIA tail guards wired; Wave-3 Int16, activity, long-stream recovery and adopt-deadline checks passed.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
            }
        }

        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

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
                    // Punctuation confirmed one preview later attaches to the word that is typed already.
                    Call(committed, "ApplyLivePreviewUpdate", LiveUpdate("Hello world.", "", ".", true));
                    for (int i = 0; i < 20 && Get<Queue<string>>(committed, "_liveTypeQueue").Count > 0; i++) committed.SendNextLiveTypeRun(sender);
                }
                Check(Get<StringBuilder>(committed, "_liveTypedBuilder").ToString() == " hello world.",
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
            Set(app, "_liveTarget", new LiveTypingTarget(new IntPtr(111), new IntPtr(222), null, "chrome.exe", "Chrome_WidgetWin_1", "42.1"));
            try
            {
                using (Timer typeTimer = new Timer())
                {
                    Set(app, "_liveTypeTimer", typeTimer);
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "xyz", "hello world", true));
                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars) { return new UiaTextTailResult(false, false, "", true); };
                    Call(app, "ApplyLivePreviewUpdate", LiveUpdate("hello world", "abc", "", false));
                    Check(captured.Count == 1 && !Get<bool>(app, "_liveTypingDiverged"), "a timed-out read carries no editor id and is not a different editor");

                    UiaPasswordCheck.TailProbeOverride = delegate(IntPtr window, IntPtr focus, int maxChars) { return new UiaTextTailResult(true, false, "hello world xyz", false, false, true, "42.1"); };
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
                    settings.RestoreClipboardAfterPaste = true; // the fallback then only shows a notice
                    Set(app, "_settings", settings);
                    Set(app, "_input", hook);
                    Set(app, "_mic", mic);
                    Set(app, "_overlay", overlay);
                    Set(app, "_clipboardRestore", new ClipboardRestore());
                    Set(app, "_cachedChunkLock", new object());

                    hook.SetTakeActive(true);
                    hook.SetDeliveryWatch(true);
                    long generation = hook.ForeignInputGeneration;
                    Call(app, "EndTakeUi", false, true);
                    Check(hook.DeliveryWatchActive, "ending the take UI keeps the delivery watch on for the tail patch");
                    InvokeHookKeyboardForWiring(hook, 0x43); // the user types exactly in between
                    Check(hook.ForeignInputGeneration != generation, "input between the take end and the tail patch is still seen");

                    Call(app, "BeginLiveTailPatch", 5, null, AppendPlan(" tail"), "typed", "typed tail", null, "", false, false, null, generation);
                    Check(Get<string>(app, "_lastResultNotice") == "Couldn't finish typing - copy final text from Recent",
                        "the aborted patch leaves the text in Recent instead of pasting it");
                    Check(!hook.DeliveryWatchActive, "the watch ends with the patch");

                    foreach (LiveSendResult result in new[] { LiveSendResult.InputFailed, LiveSendResult.TargetChanged })
                    {
                        Set(app, "_lastResultNotice", null);
                        Call(app, "HandleTailPatchFailure", 5, AppendPlan(" tail"), "typed tail", null, "", false, false, result, "test", true, null);
                        string notice = Get<string>(app, "_lastResultNotice");
                        Check(notice != null && notice.EndsWith("copy final text from Recent", StringComparison.Ordinal), result + ": a partial insert only shows the notice");
                    }

                    hook.SetDeliveryWatch(true);
                    Call(app, "EndTakeUi", false, false);
                    Check(!hook.DeliveryWatchActive, "any other take end turns the watch off");
                }
                finally { hook.Dispose(); }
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

        // One tray dialog at a time; teaching pauses the shortcuts, and closing it must not end a
        // pause that the settings window asked for.
        private static void TrayDialogsOpenOnceAndPauseShortcuts()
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
                Call(app, "ShowTrayDialog", "Test", true, (Func<Form>)delegate { return form; });
                Check(Get<Form>(app, "_trayDialog") == form && form.Visible && !form.Modal, "the dialog is open and not modal");
                Check(Get<bool>(app, "_dialogPausesShortcuts"), "teaching pauses the shortcuts");
                Call(app, "ShowTeachWordDialog");
                Call(app, "ShowBackupRecoveryDialog");
                Check(Get<Form>(app, "_trayDialog") == form, "a second request brings the open dialog to the front");
                form.Close();
                Check(Get<Form>(app, "_trayDialog") == null && !Get<bool>(app, "_dialogPausesShortcuts"), "closing ends the dialog's own pause");
                Check(Get<bool>(app, "_shortcutsSuspended"), "the settings window's pause outlives the dialog");
                Call(app, "ShowTrayDialog", "Test", false, (Func<Form>)delegate { throw new InvalidOperationException(); });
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
                    type.GetField("_liveHeldPrefixWords", fields).SetValue(app, new List<string>());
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

        private static void MeetingsIgnoreVoiceCommands()
        {
            Murmur.App.Core.TextRules rules = new Murmur.App.Core.TextRules();
            rules.Snippets.Add(new Murmur.App.Core.SnippetRule { Trigger = "sig", Text = "Alex", Anywhere = true });
            string spoken = "We agreed. New line. Scratch that. Sig. Send.";
            if (MeetingTextRules.CreateSafePipeline(rules).Apply(spoken) != spoken)
                throw new Exception("meeting transcripts must not act on voice commands or custom phrases");
        }

        private static void RejectLateTranscript(int current, int delivered, string scenario)
        {
            // Deliberately leave every dependency null. A stale callback must return
            // before touching the meter, history, clipboard, overlay, or engine.
            // No real app, audio device, clipboard, or provider is created here.
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            typeof(TrayApp).GetField("_takeId", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(app, current);
            MethodInfo callback = typeof(TrayApp).GetMethod("OnTakeTranscript", BindingFlags.Instance | BindingFlags.NonPublic);
            try { callback.Invoke(app, new object[] { delivered, "late transcript" }); }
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
            type.GetField("_liveHeldPrefixWords", fields).SetValue(app, new List<string>());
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
                    List<string> held = (List<string>)type.GetField("_liveHeldPrefixWords", fields).GetValue(app);
                    held.Add("held");
                    typeTimer.Interval = 60000;
                    typeTimer.Start();
                    type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, null);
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
                        type.GetMethod("OnForeignInputDuringTake", fields).Invoke(app, null);
                        Application.DoEvents();
                        if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app) || queue.Count != 0)
                            throw new Exception("ForeignInput event halts live typing on the UI thread");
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
            type.GetField("_liveHeldPrefixWords", fields).SetValue(app, new List<string>());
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
            type.GetField("_liveHeldPrefixWords", fields).SetValue(frozen, new List<string>());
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
            List<string> held = new List<string>(new[] { "held" });
            type.GetField("_liveTypeQueue", fields).SetValue(app, queue);
            type.GetField("_liveHeldPrefixWords", fields).SetValue(app, held);
            using (Timer typeTimer = new Timer())
            {
                type.GetField("_liveTypeTimer", fields).SetValue(app, typeTimer);
                typeTimer.Interval = 60000;
                typeTimer.Start();
                type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, null);
                if ((bool)type.GetField("_liveTypingEligible", fields).GetValue(app))
                    throw new Exception("early foreign input must disable live typing");
                if ((bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                    throw new Exception("early foreign input must not mark divergence (AutoPaste preserved)");
                if (queue.Count != 0 || held.Count != 0 || typeTimer.Enabled)
                    throw new Exception("early foreign input stops queued live typing");
                MethodInfo deliver = type.GetMethod("TryDeliverLiveTypedTake", fields);
                object handled = deliver.Invoke(app, new object[] { 5, "final words", null, false, false, false });
                if ((bool)handled)
                    throw new Exception("with nothing typed live, final delivery must run normally");

                // Once text was typed live, the same foreign input does diverge.
                StringBuilder typed = (StringBuilder)type.GetField("_liveTypedBuilder", fields).GetValue(app);
                typed.Append("hello");
                type.GetField("_liveTypingEligible", fields).SetValue(app, true);
                queue.Enqueue("pending");
                type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, null);
                if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                    throw new Exception("foreign input after live text was typed must mark divergence");

                // Already diverged: a second foreign event is a silent no-op.
                type.GetMethod("HandleForeignInputDuringTakeOnUi", fields).Invoke(app, null);
                if (!(bool)type.GetField("_liveTypingDiverged", fields).GetValue(app))
                    throw new Exception("repeated foreign input keeps the diverged state");
            }
        }

        // Findings #4/#10: strict UIA tail verification gates every TierA backspace patch.
        // Mismatch and a 1-char tail diverge; unsupported/unverified skips without diverging
        // and a later verified read sends the same patch.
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
                if (!Murmur.App.Settings.EnginePane.ToLocalModelPreset(modes[i]).Equals(presets[i]))
                    throw new Exception("EnginePane preset mapping for " + modes[i]);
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

            // Completely idle (no Claude engine Ready, no rescue audio) -> no timer created/enabled.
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
            type.GetField("_liveHeldPrefixWords", fields).SetValue(app, new List<string>());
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
    }
}
