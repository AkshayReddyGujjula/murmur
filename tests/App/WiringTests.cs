using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Windows.Forms;
using Murmur.App;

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
