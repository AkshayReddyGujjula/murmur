using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Windows.Forms;
using Murmur.App;
using Murmur.App.Core;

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
                LivePreviewModesRouteCaptionAndTyping();
                PasteRules();
                BareLineBreakDelivery();
                IdleTimerStopsWhenIdle();
                MeetingsIgnoreVoiceCommands();
                FinishingMeetingBlocksDictation();
                Console.WriteLine("PASS: cancelled, superseded and invalid transcript callbacks have no side effects; paste-last always pastes.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error);
                return 1;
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
            Queue<string> words = new Queue<string>(new[] { "abcdefg\U0001F600hi", "next", "leftover" });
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
                if (input.Count != 1 || input[0] != "abcdefg" || words.Count != 3 || recorded.ToString() != input[0]
                    || timer.Interval != LiveTypingPace.RunDelayMs)
                    throw new Exception("the first run stops before a surrogate pair and records only sent text");
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 2 || input[1] != "\U0001F600hi" || words.Count != 2 || timer.Interval != 100)
                    throw new Exception("a completed word keeps its surrogate pair and switches to the word delay");
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 3 || input[2] != " next")
                    throw new Exception("the next word gets one separating space");
                type.GetField("_stopping", fields).SetValue(app, true);
                app.SendNextLiveTypeRun(fake);
                if (input.Count != 3 || recorded.ToString() != "abcdefg\U0001F600hi next")
                    throw new Exception("key-up cancels queued input and preserves the prefix for final reconciliation");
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
    }
}
