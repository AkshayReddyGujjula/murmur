using System;
using System.Collections.Generic;
using System.Text;

namespace Murmur.App.Local
{
    public struct PowerState
    {
        public bool? OnAc;              // true = AC, false = battery, null = unknown
        public int? BatteryPercent;     // 0..100, null = no battery / unknown
        public bool BatterySaver;       // Windows Battery Saver active
    }

    public interface IPowerStateProvider
    {
        PowerState Read();
    }

    // Kept for existing callers (LivePreviewWiring passes Instance to the scheduler), but the
    // scheduler no longer polls it: CheckPower always passes, so the GetSystemPowerStatus
    // P/Invoke and runtime power reads were dead work. Read() now returns the unknown state.
    public sealed class WindowsPowerStateProvider : IPowerStateProvider
    {
        public static readonly WindowsPowerStateProvider Instance = new WindowsPowerStateProvider();

        public PowerState Read()
        {
            return new PowerState();
        }
    }

    public sealed class LivePreviewProfile
    {
        public bool Allowed;
        public string DisabledReason = "";
        public int WindowMs;
        public int MaxWindowMs;
        public int StrideMs;
        public int FirstPreviewMs;
        public int OverlapMs;
        public int PollIntervalMs = 250;
        public int TailStabilityMarginMs = LocalAgreementCommitter.TailStabilityMarginMs;
    }

    public sealed class PreviewWindowPlan
    {
        public bool ShouldRun;
        public string SkipReason = "";
        public long WindowStartMs;
        public long WindowEndMs;
        public int StartSample;
        public int SampleCount;         // from the first to the last sample, with the part left out
        public int CutStart;            // the middle of a pause, which the model does not hear: first sample and length
        public int CutCount;

        // After a pause to think the model needs the words before it to tell whether the sentence goes on. A window
        // that has less than MemoryMs of them hears more, and only 800 ms of the pause: it gets no longer. 600 ms of them
        // at the end: a word that begins softly is heard only when it goes on.
        public const int MemoryMs = 1500;

        public void AddMemory(int pauseStart, int pauseEnd, int soundStart, int maxSamples)
        {
            const int ms = TranscribeRequest.SampleRate / 1000, keep = 200 * ms;
            int tail = Math.Min(600 * ms, pauseEnd - pauseStart - keep);
            int endSample = StartSample + SampleCount;
            int memory = Math.Min(MemoryMs * ms, Math.Max(SampleCount, maxSamples) - keep - tail - (endSample - pauseEnd));
            memory = Math.Min(memory, pauseStart - Math.Max(0, soundStart - keep));
            if (StartSample >= pauseEnd || pauseEnd > endSample || memory < 500 * ms || pauseStart - StartSample >= memory) return;
            StartSample = pauseStart - memory;
            SampleCount = endSample - StartSample;
            WindowStartMs = StartSample / ms;
            CutStart = pauseStart + keep;
            CutCount = pauseEnd - tail - CutStart;
        }

        // Puts the word times back to where the words are in the take. A word is on the side its middle is on, and a
        // word before the pause ends there, or it would be taken for a new one.
        public void ToTakeTime(AsrPreviewResult result)
        {
            if (CutCount == 0 || result == null) return;
            long cut = CutStart * 1000L / TranscribeRequest.SampleRate, leftOut = CutCount * 1000L / TranscribeRequest.SampleRate;
            result.LeftOutMs = leftOut;
            foreach (AsrWord w in result.Words ?? new AsrWord[0])
            {
                if ((w.StartMs + w.EndMs) / 2 < cut) { w.EndMs = Math.Min(w.EndMs, cut); continue; }
                w.StartMs = Math.Max(w.StartMs, cut) + leftOut;
                w.EndMs += leftOut;
            }
        }
    }

    // Decides whether live preview is allowed, picks tier-appropriate window/stride cadences,
    // enforces the duty guardrail, and plans each rolling audio window.
    public sealed class LivePreviewScheduler
    {
        public const int DefaultFirstPreviewMs = 2500;
        public const int DefaultOverlapMs = 1000;
        public const int MinBatteryPercent = 25;
        public const double MaxDuty = 0.45;
        public const int MaxErrorWaitMs = 2000;
        public const int UnseenStrideMs = 2000;
        private const int CatchUpDecodes = 4;
        internal const int UnsettledLeadMs = 300;
        private const int CatchUpRunMs = 4000;   // how long one catch-up decode may take; it is given up after 8 s
        private const int LongestPartRunMs = 6500;   // or this, for a part of two windows: shorter ones hear too much twice

        private LivePreviewProfile profile;
        private int currentWindowMs;
        private int currentStrideMs;
        private long dutyCooldownMs;
        private long lastTriggeredAudioMs;
        private long previousTriggeredAudioMs;
        private long silenceCooldownUntilAudioMs;
        private double costPerMs;   // what the last decode took per ms of audio
        private int decodeCount;
        private int consecutiveErrors;
        private bool disabledForTake;
        private string disabledReason = "";
        // Speech went by unheard (the engine was late, busy, slow or gone): catch up from where it was heard last.
        private bool catchingUp;             // the last window was one of those
        private int catchUpLeft;             // decodes without a new committed word until that is given up; 0: not behind
        private long catchUpFromMs, catchUpCommittedMs;
        private long heardMs;                // the end of the last window that was heard
        public bool Unseen;                  // nobody sees the words: only what the voice detector hears is still of use
        public long UnsettledFromMs = Int64.MaxValue;   // where the first word begins that was heard and is not committed
        public bool HeardPart { get; private set; }     // the last window ended before the newest speech: the next one starts where it has to
        public bool StartedLate { get; private set; }   // the engine was not ready when the take outgrew the window; stays on for the take
        private long lastWindowEndMs, lastWindowMs;
        private long silentUpToMs;   // while catching up: nothing was said before this
        private long silentFromMs, silentToMs;               // the silence the voice detector heard last
        private long pauseFromMs, pauseToMs, pauseAfterMs;   // the last one of more than 600 ms, and the end of the one before
        public bool HasDetector { get; private set; }        // the voice detector runs in this take

        // powerProvider/allowOnBattery stay in the signature for existing callers but are no
        // longer polled: CheckPower always passes, so runtime power reads (GetSystemPowerStatus)
        // were dead work on every PlanNext/BeginTake. Preview runs identically on any power state.
        public LivePreviewScheduler(IPowerStateProvider powerProvider, bool allowOnBattery)
        {
        }

        public bool DisabledForTake { get { return disabledForTake; } }
        public string DisabledReason { get { return disabledReason; } }
        public int CurrentWindowMs { get { return currentWindowMs; } }
        public int CurrentStrideMs { get { return currentStrideMs; } }
        public int PollIntervalMs { get { return profile.PollIntervalMs; } }
        public int TailStabilityMarginMs { get { return profile.TailStabilityMarginMs; } }
        // A catch-up window is not settled by force: two decodes agree on it like on any other, full stops included.
        public int MaxWindowMs { get { return profile == null ? 10000 : catchUpLeft > 0 ? PreviewRequest.MaxSamples / (TranscribeRequest.SampleRate / 1000)
            : profile.MaxWindowMs; } }
        // How long a decode of this much audio would take at the speed of the last one; 0: not known yet.
        public double ExpectedRunMs(double audioMs) { return costPerMs * audioMs; }
        public long SilenceCooldownUntilAudioMs { get { return silenceCooldownUntilAudioMs; } }

        // Pure tier selection (benchmarked on Lunar Lake / Arc 140V: short windows decode in
        // ~200 ms and native streaming removes most commit latency, so cadences stay fast):
        // - 2B on CPU: disabled (RTF ~0.33 makes preview impossible)
        // - 2B on fast Vulkan: 3.5 s window / 360 ms stride, first preview at 600 ms
        // - Nano/Parakeet on fast Vulkan (discrete GPU or fast unified-memory GPU: free VRAM
        //   unknown or >= MinSmallVramMiB): 4.5 s window / 350 ms stride, first at 650 ms
        // - Low-VRAM iGPU (0 <= free VRAM < MinSmallVramMiB): 4.5 s / 650 ms, first at 950 ms
        // - CPU with Nano/Parakeet/Other: 4.5 s / 450 ms, first at 750 ms; slower CPUs are held
        //   back by the measured duty cooldown, not by a fixed slow stride.
        public static LivePreviewProfile SelectProfile(LocalModelTier tier, AsrBackend backend, long freeVramMiB)
        {
            LivePreviewProfile p = new LivePreviewProfile();
            p.FirstPreviewMs = DefaultFirstPreviewMs;
            p.OverlapMs = DefaultOverlapMs;
            if (tier == LocalModelTier.Cohere2B && backend == AsrBackend.Cpu)
            {
                p.Allowed = false;
                p.DisabledReason = "Live preview is disabled for Cohere 2B on CPU.";
                return p;
            }
            p.Allowed = true;
            if (backend == AsrBackend.Vulkan)
            {
                bool fastVulkan = freeVramMiB < 0 || freeVramMiB >= LocalModelResolver.MinSmallVramMiB;
                if (fastVulkan && tier == LocalModelTier.Cohere2B)
                {
                    // 2B on fast Vulkan (e.g. Arc 140V): the benchmarked (3500, 360, 600) cadence
                    // strictly dominates (3800, 420, 700) on latency and committed WER while
                    // staying well below the 45% duty cap.
                    p.WindowMs = 3500;
                    p.MaxWindowMs = 4500;
                    p.StrideMs = 360;
                    p.FirstPreviewMs = 600;
                    p.OverlapMs = 1000;
                    p.PollIntervalMs = 30;
                    p.TailStabilityMarginMs = 320;
                }
                else if (fastVulkan)
                {
                    p.WindowMs = 4500;
                    p.MaxWindowMs = 5000;
                    p.StrideMs = 350;
                    p.FirstPreviewMs = 650;
                    p.OverlapMs = 1100;
                    p.PollIntervalMs = 30;
                    p.TailStabilityMarginMs = 150;
                }
                else
                {
                    p.WindowMs = 4500;
                    p.MaxWindowMs = 6000;
                    p.StrideMs = 650;
                    p.FirstPreviewMs = 950;
                    p.OverlapMs = 1100;
                    p.PollIntervalMs = 40;
                    p.TailStabilityMarginMs = 180;
                }
            }
            else
            {
                p.WindowMs = 4500;
                p.MaxWindowMs = 5000;
                p.StrideMs = 450;
                p.FirstPreviewMs = 750;
                p.OverlapMs = 1100;
                p.PollIntervalMs = 35;
                p.TailStabilityMarginMs = 150;
            }
            return p;
        }

        // Zero battery throttling by design: live preview runs identically on AC or battery,
        // at any charge level and with Battery Saver on or off. The power parameters stay in
        // the signature so existing callers keep compiling; the duty/RTF guardrails still
        // pace decodes so a slow machine backs off on cadence, never on power state.
        public static bool CheckPower(PowerState power, bool allowOnBattery, out string reason)
        {
            reason = "";
            return true;
        }

        public bool BeginTake(LocalModelTier tier, AsrBackend backend, long freeVramMiB, bool meetingActive, out string reason)
        {
            ResetState();
            if (meetingActive)
            {
                Disable("Live preview is disabled during meeting recordings.");
                reason = disabledReason;
                return false;
            }
            profile = SelectProfile(tier, backend, freeVramMiB);
            if (!profile.Allowed)
            {
                Disable(profile.DisabledReason);
                reason = disabledReason;
                return false;
            }
            currentWindowMs = profile.WindowMs;
            currentStrideMs = profile.StrideMs;
            reason = "";
            return true;
        }

        // What the voice detector heard at the end of a window: silence from fromMs on. A window without any sound counts too.
        // Where the model heard a word all the same, the silence begins behind it: the detector misses very quiet speech.
        // A window nobody listened to only continues a pause, it begins none: there may be a quiet voice in it.
        public void NoteSilence(long fromMs, long toMs, AsrPreviewResult result)
        {
            if (result != null) HasDetector = true;
            bool heard = result != null && (result.VadHasSpeech || (result.Words != null && result.Words.Length > 0));
            if (!heard && silentToMs - silentFromMs <= 600) return;
            if (fromMs > silentToMs) silentFromMs = fromMs;
            silentToMs = Math.Max(silentToMs, toMs);
            if (result != null && result.Words != null)
                foreach (AsrWord w in result.Words)
                {
                    if (w.StartMs <= silentFromMs + 200) continue;
                    silentFromMs = Math.Max(silentFromMs, w.EndMs);
                    pauseToMs = Math.Min(pauseToMs, w.StartMs);
                }
            if (silentToMs - silentFromMs <= 600) return;
            if (silentFromMs > pauseToMs) pauseAfterMs = pauseToMs;
            pauseFromMs = silentFromMs;
            pauseToMs = silentToMs;
        }

        // The last pause in samples, up to the last moment known to be silent: what was said since then is never in it.
        public bool LastPause(out int start, out int end, out int soundStart)
        {
            const int ms = TranscribeRequest.SampleRate / 1000;
            start = (int)pauseFromMs * ms;
            end = (int)pauseToMs * ms;
            soundStart = (int)pauseAfterMs * ms;
            return pauseToMs - pauseFromMs > 600;
        }

        // Reverts the last trigger so a silent window does not burn the stride: the next
        // PlanNext re-plans from the previous trigger point. No-op before the first trigger.
        // The no-arg form uses the last trigger point as the current audio position.
        public void CancelLastTrigger()
        {
            CancelLastTrigger(lastTriggeredAudioMs);
        }

        public void CancelLastTrigger(long totalAudioMs, bool heardWords = false)
        {
            // Brief silence backoff: re-checking every ~150 ms of audio instead of re-snapshotting
            // a whole window on every 30 ms poll while the take is silent.
            silenceCooldownUntilAudioMs = totalAudioMs + 150;
            lastTriggeredAudioMs = previousTriggeredAudioMs;
            previousTriggeredAudioMs = 0;
            heardMs = Math.Max(heardMs, lastWindowEndMs);
            if (catchUpLeft > 0 && !heardWords) silentUpToMs = lastWindowEndMs;
        }

        // Plans the next rolling audio window, or returns ShouldRun=false with a skip reason.
        public PreviewWindowPlan PlanNext(long totalAudioMs, long committedEndMs, bool inFlight, bool meetingActive)
        {
            return PlanNext(totalAudioMs, committedEndMs, inFlight, meetingActive, false);
        }

        // pauseDetected (e.g. from SpeechPauseDetector) runs the preview as soon as 120 ms and
        // the duty cooldown have elapsed since the last trigger, instead of waiting out the stride.
        public PreviewWindowPlan PlanNext(long totalAudioMs, long committedEndMs, bool inFlight, bool meetingActive, bool pauseDetected)
        {
            PreviewWindowPlan plan = new PreviewWindowPlan();
            if (disabledForTake) { plan.SkipReason = disabledReason; return plan; }
            if (profile == null || !profile.Allowed) { plan.SkipReason = "Not configured."; return plan; }
            if (meetingActive) { Disable("Meeting recording active."); plan.SkipReason = disabledReason; return plan; }
            if (inFlight) { plan.SkipReason = "Preview in flight."; return plan; }
            if (totalAudioMs < silenceCooldownUntilAudioMs) { plan.SkipReason = "Silence backoff."; return plan; }
            if (totalAudioMs < profile.FirstPreviewMs)
            {
                plan.SkipReason = "Waiting for initial audio.";
                return plan;
            }
            // First-commit accelerator: for the 2nd decode only (decodeCount == 1), trigger
            // after max(200 ms, dutyCooldown) instead of the full stride so first words commit fast.
            long requiredStrideMs;
            if (pauseDetected && lastTriggeredAudioMs > 0)
                requiredStrideMs = Math.Max(120, dutyCooldownMs);
            else if (decodeCount == 1 && lastTriggeredAudioMs > 0)
                requiredStrideMs = Math.Max(200, dutyCooldownMs);
            else
                requiredStrideMs = Math.Max(currentStrideMs, dutyCooldownMs);
            if (Unseen) requiredStrideMs = Math.Max(requiredStrideMs, UnseenStrideMs);
            if (lastTriggeredAudioMs > 0 && totalAudioMs - lastTriggeredAudioMs < requiredStrideMs)
            {
                plan.SkipReason = "Waiting for stride.";
                return plan;
            }

            // After a late decode (a CPU spike) look further back once: a normal window would slide past
            // speech that was never committed and leave a hole in the typed text.
            bool late = lastTriggeredAudioMs > 0 && totalAudioMs - lastTriggeredAudioMs > 2 * profile.StrideMs;
            // When more went by unheard, or decodes were refused meanwhile, that is not enough.
            // Until what is not committed fits the normal window again, no window slides past it. It is given up after a few
            // decodes without a new word, or silence would make every window longer.
            if (decodeCount == 0 && lastTriggeredAudioMs > 0 && totalAudioMs > currentWindowMs) StartedLate = true;
            if (catchingUp)
            {
                if (committedEndMs > catchUpCommittedMs) catchUpLeft = CatchUpDecodes;
                // The words of the last part began too close to its end: the next one starts with them, not at the same place.
                else if (HeardPart && UnsettledFromMs != Int64.MaxValue) catchUpFromMs = Math.Max(catchUpFromMs, UnsettledFromMs - UnsettledLeadMs);
                if (totalAudioMs - committedEndMs <= currentWindowMs) catchUpLeft = 0;
            }
            if (catchUpLeft == 0 && lastTriggeredAudioMs > 0 && (totalAudioMs - heardMs > currentWindowMs - profile.OverlapMs
                || (!late && totalAudioMs - heardMs > 2 * profile.StrideMs && totalAudioMs - committedEndMs > profile.MaxWindowMs)))
            {
                catchUpLeft = CatchUpDecodes;
                catchUpFromMs = Math.Max(0, Math.Min(heardMs - currentWindowMs, UnsettledFromMs - UnsettledLeadMs));
            }
            catchUpCommittedMs = committedEndMs;
            catchingUp = catchUpLeft > 0;

            long startMs = committedEndMs > profile.OverlapMs ? committedEndMs - profile.OverlapMs : 0;
            int windowMs = late ? 2 * currentWindowMs : currentWindowMs;
            long uncommittedMs = totalAudioMs - committedEndMs;
            if (uncommittedMs > currentWindowMs)
                windowMs = Math.Max(windowMs, (int)Math.Min(MaxWindowMs, totalAudioMs - startMs));
            if (totalAudioMs - startMs > windowMs && !catchingUp)
                startMs = Math.Max(0, totalAudioMs - windowMs);
            // The first scheduled decode at the force-commit threshold can overshoot it by a
            // stride. Keep the frontier in that decode even if it costs some extra lookback.
            if (lastTriggeredAudioMs > 0 && !late && uncommittedMs >= MaxWindowMs
                && lastTriggeredAudioMs - committedEndMs < MaxWindowMs)
                startMs = Math.Min(startMs, Math.Max(0, committedEndMs));
            // Or the same silent 30 seconds would be planned for ever.
            if (catchingUp) startMs = Math.Max(startMs, Math.Max(catchUpFromMs, silentUpToMs - profile.OverlapMs));
            if (startMs >= totalAudioMs)
            {
                plan.SkipReason = "Empty window.";
                return plan;
            }

            int startSample = (int)(startMs * TranscribeRequest.SampleRate / 1000L);
            int endSample = (int)(totalAudioMs * TranscribeRequest.SampleRate / 1000L);
            int count = endSample - startSample;
            if (count <= 0) { plan.SkipReason = "Empty sample range."; return plan; }
            int most = PreviewRequest.MaxSamples;
            if (catchingUp && costPerMs > 0)   // a slow PC takes it in parts
                most = (int)Math.Min(most, Math.Max(Math.Max(currentWindowMs, CatchUpRunMs / costPerMs), Math.Min(2 * currentWindowMs, LongestPartRunMs / costPerMs)) * TranscribeRequest.SampleRate / 1000);
            HeardPart = catchingUp && count > most;
            if (count > most)
            {
                count = most;
                if (catchingUp) endSample = startSample + count;   // the next window takes the rest
                else startSample = endSample - count;
                startMs = startSample * 1000L / TranscribeRequest.SampleRate;
            }

            previousTriggeredAudioMs = lastTriggeredAudioMs;
            lastTriggeredAudioMs = totalAudioMs;
            plan.ShouldRun = true;
            plan.WindowStartMs = startMs;
            plan.WindowEndMs = lastWindowEndMs = catchingUp ? endSample * 1000L / TranscribeRequest.SampleRate : totalAudioMs;
            plan.StartSample = startSample;
            plan.SampleCount = count;
            lastWindowMs = count * 1000L / TranscribeRequest.SampleRate;
            return plan;
        }

        // Records a completed preview timing and enforces the <= 45% duty. However slow the PC is or however often a decode
        // fails, the preview never ends for that: it goes on at the pace the last decode allows, so it is back at once.
        public void RecordObservation(double runMs, double audioMs, bool ok, bool aborted)
        {
            if (disabledForTake || profile == null) return;
            if (aborted)
            {
                // Refused, or stopped for speech: the decode before it has been paid for by now. Otherwise one slow decode
                // makes every attempt late while the engine is busy, and the first that gets through hears the longest window.
                dutyCooldownMs = Math.Min(dutyCooldownMs, profile.StrideMs);
                currentStrideMs = profile.StrideMs;
                return;
            }
            if (!ok)
            {
                // Usually a short RAM or worker problem, or the model is being loaded again: try less and less often.
                consecutiveErrors = Math.Min(consecutiveErrors + 1, 8);
                dutyCooldownMs = Math.Max((long)Math.Ceiling(runMs / MaxDuty), Math.Min(MaxErrorWaitMs, profile.StrideMs << (consecutiveErrors - 1)));
                currentStrideMs = (int)Math.Max(profile.StrideMs, dutyCooldownMs);
                // After a timeout the next one is half as long.
                if (runMs > 0 && lastWindowMs > 0) costPerMs = Math.Max(costPerMs, runMs / lastWindowMs);
                return;
            }
            consecutiveErrors = 0;
            heardMs = Math.Max(heardMs, lastWindowEndMs);
            if (audioMs <= 0 || runMs <= 0) return;
            if (runMs > audioMs / 100) costPerMs = runMs / audioMs;   // less: only the voice detector ran
            if (catchUpLeft > 0) catchUpLeft--;
            // The long decodes after a late start say nothing about the pace: count what a normal window would have cost.
            if (StartedLate && decodeCount < CatchUpDecodes && audioMs > currentWindowMs) runMs *= currentWindowMs / audioMs;
            decodeCount++;

            // Reserve enough audio time to pay for this decode. The next cheap one returns to the normal cadence.
            dutyCooldownMs = (long)Math.Ceiling(runMs / MaxDuty);
            currentStrideMs = (int)Math.Max(profile.StrideMs, dutyCooldownMs);
        }

        private void ResetState()
        {
            profile = null;
            currentWindowMs = 0;
            currentStrideMs = 0;
            dutyCooldownMs = 0;
            lastTriggeredAudioMs = 0;
            previousTriggeredAudioMs = 0;
            silenceCooldownUntilAudioMs = 0;
            costPerMs = 0;
            decodeCount = 0;
            consecutiveErrors = 0;
            disabledForTake = false;
            disabledReason = "";
            StartedLate = HeardPart = catchingUp = false;
            catchUpLeft = 0;
            catchUpFromMs = catchUpCommittedMs = heardMs = 0;
            UnsettledFromMs = Int64.MaxValue;
            Unseen = false;
            lastWindowEndMs = lastWindowMs = silentUpToMs = 0;
            silentFromMs = silentToMs = pauseFromMs = pauseToMs = pauseAfterMs = 0;
            HasDetector = false;
        }

        private void Disable(string reason)
        {
            disabledForTake = true;
            disabledReason = reason ?? "Live preview disabled.";
        }
    }

    public sealed class LiveAgreementUpdate
    {
        public string CommittedText = "";
        public string TentativeText = "";
        public string LatestHypothesisText = "";
        public string NewlyCommittedText = "";
        public long CommittedEndMs;
        public long HeardMs;              // how much of the take's audio the recognizer has looked at; 0: unknown
        public bool CommittedChanged;
        public bool TentativeChanged;
        public bool ForcedCommit;
        public int OpenFrom = -1;         // where the committed text may still change; -1: nowhere
    }

    // LocalAgreement-2 over word timestamps (whisper_streaming style).
    // Committed text is append-only, except for a stop settled in a pause: until the second word after it is committed it
    // and the capital behind it may change, without CommittedChanged. Tentative text is everything after the commit frontier.
    public sealed class LocalAgreementCommitter
    {
        public const int TailStabilityMarginMs = 300;
        public const long SeamToleranceMs = 50;
        private const int PartMarginMs = 1000;

        private readonly List<AsrWord> committed = new List<AsrWord>();
        private readonly StringBuilder committedBuilder = new StringBuilder();
        private readonly int tailStabilityMarginMs;
        private List<AsrWord> previousUncommitted = new List<AsrWord>();
        private List<AsrWord> currentTentative = new List<AsrWord>();
        private long committedEndMs;
        private string lastCommittedNormalized = "";
        private string lastTentativeText = "";
        private long pendingPunctWordStartMs;
        private long pendingPunctWordEndMs;
        private bool pendingPunctWordHasRealTimestamps;
        private string pendingPunctWordNorm = "";
        private string pendingTerminalPunct = "";
        private int pauseStopAt = -1;   // where the stop begins that was settled in a pause, before the next word
        // The same when the next word is committed: one more word decides about the stop and the capital after it.
        private int openStopAt = -1;
        private int openRestAt;         // behind the next word
        private int openCount;
        private string openBoundaryNorm = "";
        private AsrWord openWord;
        // In a pause every decode heard a full stop behind the last word, and nothing else: then a comma after the pause is
        // one too. At the end of a sentence the model hears that, in a pause to think often "..." or a comma in between.
        // A breath at a comma is too short for that: the model hears a full stop there as well.
        private const int SureStopMs = 1500;
        private string lastWordNorm = "";
        private bool onlyStops, stopIsSure;
        private bool pauseStopIsSure, openStopIsSure;   // of the stops at pauseStopAt and openStopAt
        private bool startsSentence;                    // the word after the pause, whatever its case

        public LocalAgreementCommitter(int tailStabilityMarginMs = TailStabilityMarginMs)
        {
            this.tailStabilityMarginMs = tailStabilityMarginMs;
        }

        public string CommittedText { get { return committedBuilder.ToString(); } }
        public string TentativeText { get { return lastTentativeText; } }
        public long TentativeStartMs { get { return currentTentative.Count > 0 ? currentTentative[0].StartMs : Int64.MaxValue; } }

        // Committed + tentative joined with the same spacing rules as commits (a leading
        // punctuation token in the tentative span still attaches to the last committed word).
        public string LatestHypothesisText
        {
            get
            {
                StringBuilder sb = new StringBuilder(committedBuilder.ToString());
                if (lastTentativeText.Length > 0) AppendWord(sb, lastTentativeText);
                return sb.ToString();
            }
        }
        public long CommittedEndMs { get { return committedEndMs; } }
        public int CommittedWordCount { get { return committed.Count; } }

        public void Reset()
        {
            committed.Clear();
            committedBuilder.Length = 0;
            openStopAt = -1;
            lastWordNorm = "";
            onlyStops = stopIsSure = false;
            previousUncommitted = new List<AsrWord>();
            currentTentative = new List<AsrWord>();
            committedEndMs = 0;
            lastCommittedNormalized = "";
            lastTentativeText = "";
            ClearPendingPunctuation();
        }

        public LiveAgreementUpdate Update(AsrWord[] rawWords, string fallbackText, long windowStartMs, long windowEndMs, int maxWindowMs)
        {
            return Update(rawWords, fallbackText, windowStartMs, windowEndMs, maxWindowMs, false,
                rawWords != null && rawWords.Length > 0);
        }

        // A window that ends before the newest speech: a second decode of the same audio would say the same, so it counts
        // twice at once. It may end within a word, and the next part hears its last second again: words there wait.
        public LiveAgreementUpdate UpdatePart(AsrWord[] rawWords, string fallbackText, long windowStartMs,
            long windowEndMs, int maxWindowMs, bool pauseDetected, bool hasRealWordTimestamps)
        {
            string before = CommittedText;
            Update(rawWords, fallbackText, windowStartMs, windowEndMs, maxWindowMs, pauseDetected, hasRealWordTimestamps, PartMarginMs);
            LiveAgreementUpdate update = Update(rawWords, fallbackText, windowStartMs, windowEndMs, maxWindowMs, pauseDetected, hasRealWordTimestamps, PartMarginMs);
            // Nothing is settled and the next part could not start later: rather a cut word than the same part again.
            if (update.CommittedText == before && TentativeStartMs - LivePreviewScheduler.UnsettledLeadMs <= windowStartMs)
                update = Update(rawWords, fallbackText, windowStartMs, windowEndMs, maxWindowMs, pauseDetected, hasRealWordTimestamps);
            if (update.CommittedText != before)
            {
                update.CommittedChanged = true;
                update.NewlyCommittedText = update.CommittedText;   // only looked at for being empty
            }
            return update;
        }

        public LiveAgreementUpdate Update(AsrWord[] rawWords, string fallbackText, long windowStartMs,
            long windowEndMs, int maxWindowMs, bool pauseDetected, bool hasRealWordTimestamps, int marginMs = 0)
        {
            bool usedRawWords;
            List<AsrWord> hypothesis = PrepareWords(rawWords, fallbackText, windowStartMs, windowEndMs, out usedRawWords);
            hasRealWordTimestamps &= usedRawWords;
            bool realPause = pauseDetected && hasRealWordTimestamps;
            List<AsrWord> uncommitted = FilterAfterCommitted(hypothesis);
            int known = CountCommittedByText(hypothesis, hypothesis.Count - uncommitted.Count, windowStartMs, windowEndMs);
            if (known != hypothesis.Count - uncommitted.Count) uncommitted = hypothesis.GetRange(known, hypothesis.Count - known);

            // Exclude trailing words that end within the stability margin of the live audio edge
            // from being committed yet; they remain visible in the tentative span.
            int committableCount = uncommitted.Count;
            long stableCutoffMs = windowEndMs - Math.Max(marginMs, tailStabilityMarginMs);
            while (committableCount > 0 && uncommitted[committableCount - 1].EndMs > stableCutoffMs)
                committableCount--;

            // LocalAgreement-2: longest common normalised word prefix of previous and current hypotheses.
            int common = 0;
            int limit = Math.Min(previousUncommitted.Count, committableCount);
            while (common < limit)
            {
                if (!TokensAgree(previousUncommitted[common].Text, uncommitted[common].Text))
                    break;
                common++;
            }

            // A number changes while it is being said ("six", "six hundred and", "680"): it waits for the word after it,
            // or for 1 s of silence.
            int agreed = common;
            bool ended = realPause && common > 0 && common == uncommitted.Count
                && windowEndMs - uncommitted[common - 1].EndMs >= 1000;
            while (!ended && common > 0 && IsPartOfNumber(uncommitted, common - 1)) common--;

            bool forced = false;
            if (common == 0 && maxWindowMs > 0 && windowEndMs - committedEndMs >= maxWindowMs && committableCount > 0)
            {
                // Window hit W_max with no 2-step agreement: force-commit the stable prefix so the window slides.
                common = agreed > 0 ? agreed : committableCount;
                forced = true;
            }

            StringBuilder newlyCommitted = new StringBuilder();
            if (realPause) NoteStopInPause(hypothesis, windowEndMs);
            DecideOpenStop(hypothesis);
            ConfirmPendingPunctuation(hypothesis, uncommitted, realPause, hasRealWordTimestamps, newlyCommitted);
            for (int i = 0; i < common; i++)
            {
                AsrWord w = uncommitted[i];
                string baseWord, terminal;
                ExtractTrailingTerminalPunct(w.Text, out baseWord, out terminal);
                if (baseWord.Length == 0 && terminal.Length > 0) continue;

                bool afterPause = pauseStopAt >= 0;
                if (afterPause)
                {
                    openStopAt = pauseStopAt;
                    openStopIsSure = pauseStopIsSure;
                    if (startsSentence) w = new AsrWord { Text = Capitalized(w.Text), StartMs = w.StartMs, EndMs = w.EndMs };
                    openBoundaryNorm = pendingPunctWordNorm;
                }
                ClearPendingPunctuation();
                string previousTerminal = "";
                if (i < previousUncommitted.Count && TokensAgree(previousUncommitted[i].Text, w.Text))
                {
                    string previousBase;
                    ExtractTrailingTerminalPunct(previousUncommitted[i].Text, out previousBase, out previousTerminal);
                }
                AsrWord next = i + 1 < uncommitted.Count ? uncommitted[i + 1] : null;
                bool firstSingleWord = committed.Count == 0 && common == 1;
                bool lockPunctuation = terminal.Length > 0 && terminal == previousTerminal
                    && (!firstSingleWord || realPause)
                    && CanAttachTerminalPunctuation(terminal, w.EndMs, next, realPause);
                bool lockInPause = lockPunctuation && next == null;
                if (lockInPause || (!lockPunctuation && (terminal.Length > 0 || previousTerminal.Length > 0)))
                {
                    w = new AsrWord { Text = baseWord, StartMs = w.StartMs, EndMs = w.EndMs };
                    pendingPunctWordStartMs = w.StartMs;
                    pendingPunctWordEndMs = w.EndMs;
                    pendingPunctWordHasRealTimestamps = hasRealWordTimestamps;
                    pendingPunctWordNorm = NormalizeWord(baseWord);
                    // Use the current observation for agreement with the next decode.
                    pendingTerminalPunct = terminal;
                }
                committed.Add(w);
                AppendWord(committedBuilder, w.Text);
                AppendWord(newlyCommitted, w.Text);
                if (afterPause)
                {
                    openWord = w;
                    openRestAt = committedBuilder.Length;
                    openCount = committed.Count;
                }
                if (lockInPause)
                {
                    pauseStopAt = committedBuilder.Length;
                    pauseStopIsSure = stopIsSure;
                    committedBuilder.Append(terminal);
                    newlyCommitted.Append(terminal);
                }
                if (w.EndMs > committedEndMs) committedEndMs = w.EndMs;
                string norm = NormalizeWord(w.Text);
                if (norm.Length > 0) lastCommittedNormalized = norm;
            }

            if (openStopAt >= 0 && committed.Count > openCount) openStopAt = -1;

            List<AsrWord> remaining = new List<AsrWord>(Math.Max(0, uncommitted.Count - common));
            for (int i = common; i < uncommitted.Count; i++) remaining.Add(uncommitted[i]);

            previousUncommitted = remaining;
            currentTentative = remaining;
            string tentativeText = JoinWords(remaining);
            bool tentativeChanged = !String.Equals(tentativeText, lastTentativeText, StringComparison.Ordinal);
            lastTentativeText = tentativeText;

            LiveAgreementUpdate update = new LiveAgreementUpdate();
            update.CommittedText = committedBuilder.ToString();
            update.TentativeText = tentativeText;
            update.LatestHypothesisText = LatestHypothesisText;
            update.NewlyCommittedText = newlyCommitted.ToString();
            update.CommittedEndMs = committedEndMs;
            update.CommittedChanged = newlyCommitted.Length > 0;
            update.TentativeChanged = tentativeChanged;
            update.ForcedCommit = forced;
            update.OpenFrom = openStopAt;
            return update;
        }

        private void ConfirmPendingPunctuation(List<AsrWord> hypothesis, List<AsrWord> uncommitted,
            bool realPause, bool hasRealWordTimestamps, StringBuilder newlyCommitted)
        {
            if (pendingPunctWordNorm.Length == 0) return;

            AsrWord next = uncommitted.Count > 0 ? uncommitted[0] : null;
            AsrWord boundary = null;
            // Search before filtering overlap. Require temporal overlap as well as the same
            // lexical token so a repeated word in new speech cannot punctuate the old one.
            for (int i = hypothesis.Count - 1; i >= 0; i--)
            {
                AsrWord word = hypothesis[i];
                if (word == next || word.StartMs >= pendingPunctWordEndMs || word.EndMs <= pendingPunctWordStartMs)
                    continue;
                if (NormalizeWord(word.Text) == pendingPunctWordNorm)
                {
                    boundary = word;
                    break;
                }
            }

            string observed = "";
            if (boundary != null)
            {
                string baseWord;
                ExtractTrailingTerminalPunct(boundary.Text, out baseWord, out observed);
            }
            if (pauseStopAt >= 0)
            {
                // Settled without the words after it: until the next word is committed, the newest decode that has both decides.
                if (next == null && boundary != null) pauseStopIsSure = stopIsSure;
                if (next == null || boundary == null) return;
                committedBuilder.Length = pauseStopAt;
                committedBuilder.Append(StopAfterPause(boundary.Text, pauseStopIsSure, out startsSentence));
                return;
            }
            long boundaryEnd = boundary == null ? pendingPunctWordEndMs : boundary.EndMs;
            bool capitalizedAfterPause = hasRealWordTimestamps && (boundary != null || pendingPunctWordHasRealTimestamps)
                && next != null
                && Char.IsUpper(next.Text[0]) && next.StartMs - boundaryEnd >= SpeechPauseDetector.PauseMsForPreview;
            string terminal = boundary == null ? pendingTerminalPunct : observed;
            if (terminal.Length > 0
                && ((boundary != null && terminal == pendingTerminalPunct
                        && CanAttachTerminalPunctuation(terminal, boundaryEnd, next, realPause))
                    || capitalizedAfterPause))
            {
                int stopAt = committedBuilder.Length;
                committedBuilder.Append(terminal);
                newlyCommitted.Append(terminal);
                if (next == null)
                {
                    pauseStopAt = stopAt;
                    pauseStopIsSure = stopIsSure;
                }
                else ClearPendingPunctuation();
            }
            else if (boundary != null)
            {
                pendingTerminalPunct = observed;
            }
        }

        // The first decode after a pause often hears too little to tell whether the sentence goes on.
        private void DecideOpenStop(List<AsrWord> words)
        {
            if (openStopAt < 0) return;
            string next = NormalizeWord(openWord.Text);
            for (int i = 0; i < words.Count - 1; i++)
            {
                AsrWord w = words[i + 1];
                if (NormalizeWord(words[i].Text) != openBoundaryNorm || NormalizeWord(w.Text) != next
                    || w.StartMs > openWord.EndMs + 300 || w.EndMs < openWord.StartMs - 300) continue;
                int from = FirstLetter(w.Text), to = FirstLetter(openWord.Text);
                if (from >= 0 && to >= 0) openWord.Text = openWord.Text.Substring(0, to) + w.Text[from] + openWord.Text.Substring(to + 1);
                string rest = committedBuilder.ToString(openRestAt, committedBuilder.Length - openRestAt);
                int length = committedBuilder.Length;
                committedBuilder.Length = openStopAt;
                bool starts;
                committedBuilder.Append(StopAfterPause(words[i].Text, openStopIsSure, out starts));
                if (starts) openWord.Text = Capitalized(openWord.Text);
                AppendWord(committedBuilder, openWord.Text);
                openRestAt = committedBuilder.Length;
                committedBuilder.Append(rest);
                if (pauseStopAt > openStopAt) pauseStopAt += committedBuilder.Length - length;
                return;
            }
        }

        // The stop or comma that a decode with both sides of the pause has behind this word.
        private static string StopAfterPause(string word, bool isSure, out bool startsSentence)
        {
            string ignored, stop;
            ExtractTrailingTerminalPunct(word, out ignored, out stop);
            if (stop.Length == 0 && word.EndsWith(",", StringComparison.Ordinal)) stop = ",";
            startsSentence = isSure && stop == ",";
            return startsSentence ? "." : stop;
        }

        private void NoteStopInPause(List<AsrWord> words, long windowEndMs)
        {
            if (words.Count == 0) return;
            string word, stop;
            ExtractTrailingTerminalPunct(words[words.Count - 1].Text, out word, out stop);
            word = NormalizeWord(word);
            onlyStops = stop == "." && (onlyStops || word != lastWordNorm);
            stopIsSure = onlyStops && windowEndMs - words[words.Count - 1].EndMs >= SureStopMs;
            lastWordNorm = word;
        }

        private static string Capitalized(string word)
        {
            int at = FirstLetter(word);
            for (int i = at + 1; i < word.Length; i++)
                if (Char.IsUpper(word[i])) return word;   // iPhone
            return at < 0 ? word : word.Substring(0, at) + Char.ToUpperInvariant(word[at]) + word.Substring(at + 1);
        }

        private static int FirstLetter(string text)
        {
            for (int i = 0; i < text.Length; i++)
                if (Char.IsLetterOrDigit(text[i])) return i;
            return -1;
        }

        private void ClearPendingPunctuation()
        {
            pendingPunctWordStartMs = 0;
            pendingPunctWordEndMs = 0;
            pendingPunctWordHasRealTimestamps = false;
            pendingPunctWordNorm = "";
            pendingTerminalPunct = "";
            pauseStopAt = -1;
            pauseStopIsSure = startsSentence = false;
        }

        private static bool CanAttachTerminalPunctuation(string terminal, long endMs, AsrWord next, bool realPause)
        {
            if (next == null) return realPause;
            if ((terminal[0] == '.' || terminal[0] == '\u2026') && Char.IsLower(next.Text[0])) return false;
            return realPause || (next.StartMs >= endMs && NormalizeWord(next.Text).Length > 0);
        }

        private static void ExtractTrailingTerminalPunct(string text, out string baseWord, out string terminal)
        {
            baseWord = text;
            terminal = "";
            int end = text.Length;
            while (end > 0 && "!?;\u2026".IndexOf(text[end - 1]) >= 0) end--;
            int word = end;
            while (word > 0 && text[word - 1] == '.') word--;
            if (word < end && !TextJoin.IsAbbreviation(text.Substring(0, word + 1))) end = word;
            if (end == text.Length) return;
            baseWord = text.Substring(0, end);
            terminal = text.Substring(end);
        }

        // The number of words at the start of the hypothesis that are already committed. Word times are wrong
        // next to a pause: the last old word can move into the silence (and would be typed twice), the first
        // new ones can move before it (and would never be typed). So where the word times show a pause at the
        // split, the split that fits the text of the committed words best wins over the one by time.
        private int CountCommittedByText(List<AsrWord> words, int byTime, long windowStartMs, long windowEndMs)
        {
            // The committed words in this window, by the times they were committed with.
            int first = committed.Count;
            while (first > 0 && committed[first - 1].EndMs > windowStartMs + 150) first--;
            if (first == committed.Count) return byTime;

            // Edit distance between those words and each start of the hypothesis, 10 per word. Committed times
            // can be too early as well, so up to 12 words before them may take part, at 1 per word: enough
            // to leave words really said twice to the nearest match.
            int start = Math.Max(0, first - 12);
            int[] cost = new int[words.Count + 1];
            for (int n = 0; n <= words.Count; n++) cost[n] = first - start + 10 * n;
            for (int c = start; c < committed.Count; c++)
            {
                int diagonal = cost[0];
                cost[0] = c < first ? first - c - 1 : 10 * (c + 1 - first);
                for (int n = 1; n <= words.Count; n++)
                {
                    int change = diagonal + (TokensAgree(committed[c].Text, words[n - 1].Text) ? 0 : 10);
                    diagonal = cost[n];
                    cost[n] = Math.Min(change, Math.Min(cost[n], cost[n - 1]) + 10);
                }
            }
            int best = byTime;
            for (int n = 0; n <= words.Count; n++)
                if (cost[n] < cost[best] || (cost[n] == cost[best] && Math.Abs(n - byTime) < Math.Abs(best - byTime))) best = n;
            if (best == byTime) return byTime;

            for (int n = Math.Max(0, Math.Min(best, byTime) - 1); n <= Math.Min(words.Count, Math.Max(best, byTime) + 1); n++)
            {
                long from = n == 0 ? windowStartMs : words[n - 1].EndMs;
                long to = n == words.Count ? windowEndMs : words[n].StartMs;
                if (to - from < SpeechPauseDetector.PauseMsForPreview) continue;
                // New words that stand before the pause were said after it.
                for (int i = best; i < n; i++) words[i].StartMs = words[i].EndMs = to;
                return best;
            }
            return byTime;
        }

        private List<AsrWord> FilterAfterCommitted(List<AsrWord> words)
        {
            List<AsrWord> result = new List<AsrWord>(words.Count);
            if (committedEndMs <= 0)
            {
                result.AddRange(words);
                return result;
            }
            bool skippedSeamDup = false;
            for (int i = 0; i < words.Count; i++)
            {
                AsrWord w = words[i];
                long mid = (w.StartMs + w.EndMs) / 2;
                if (mid <= committedEndMs - SeamToleranceMs) continue;
                if (w.EndMs <= committedEndMs + 20) continue;
                // Exact seam duplicates only: a dot-extension ("Next." -> "Next.js") is kept intact,
                // since dropping it would lose the ".js" suffix. After the committed word itself it is
                // a word really said twice ("very very").
                if (!skippedSeamDup && result.Count == 0 && lastCommittedNormalized.Length > 0
                    && w.StartMs <= committedEndMs + 150
                    && (i == 0 || NormalizeWord(words[i - 1].Text) != lastCommittedNormalized)
                    && String.Equals(NormalizeWord(w.Text), lastCommittedNormalized, StringComparison.Ordinal))
                {
                    skippedSeamDup = true;
                    continue;
                }
                result.Add(w);
            }
            return result;
        }

        private static List<AsrWord> PrepareWords(AsrWord[] rawWords, string fallbackText, long windowStartMs,
            long windowEndMs, out bool usedRawWords)
        {
            usedRawWords = false;
            List<AsrWord> list = new List<AsrWord>();
            if (rawWords != null && rawWords.Length > 0)
            {
                for (int i = 0; i < rawWords.Length; i++)
                {
                    AsrWord w = rawWords[i];
                    if (w == null) continue;
                    string t = (w.Text ?? "").Trim();
                    if (t.Length == 0) continue;
                    AsrWord copy = new AsrWord();
                    copy.StartMs = w.StartMs;
                    copy.EndMs = w.EndMs;
                    copy.Text = t;
                    if (list.Count > 0 && IsStandaloneLeftAttachingPunctuation(t))
                    {
                        AsrWord prev = list[list.Count - 1];
                        prev.Text = prev.Text + t;
                        if (w.EndMs > prev.EndMs) prev.EndMs = w.EndMs;
                    }
                    else
                    {
                        list.Add(copy);
                    }
                }
                if (list.Count > 0)
                {
                    usedRawWords = true;
                    return list;
                }
            }
            // Fallback when a model omits word timestamps: distribute words across the window.
            if (!String.IsNullOrWhiteSpace(fallbackText))
            {
                string[] parts = fallbackText.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                long span = Math.Max(1, windowEndMs - windowStartMs);
                for (int i = 0; i < parts.Length; i++)
                {
                    long startMs = windowStartMs + span * i / parts.Length;
                    long endMs = windowStartMs + span * (i + 1) / parts.Length;
                    if (list.Count > 0 && IsStandaloneLeftAttachingPunctuation(parts[i]))
                    {
                        AsrWord prev = list[list.Count - 1];
                        prev.Text = prev.Text + parts[i];
                        if (endMs > prev.EndMs) prev.EndMs = endMs;
                    }
                    else
                    {
                        AsrWord synth = new AsrWord();
                        synth.StartMs = startMs;
                        synth.EndMs = endMs;
                        synth.Text = parts[i];
                        list.Add(synth);
                    }
                }
            }
            return list;
        }

        private static readonly HashSet<string> NumberWords = new HashSet<string>(("one two three four five six seven eight nine ten "
            + "eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen twenty thirty forty fifty sixty seventy "
            + "eighty ninety hundred thousand million billion point pounds pence dollars euros cents percent").Split(' '), StringComparer.Ordinal);

        private static bool IsPartOfNumber(List<AsrWord> words, int index)
        {
            string word = NormalizeWord(words[index].Text);
            if (word == "and") return index > 0 && IsPartOfNumber(words, index - 1);
            for (int i = 0; i < word.Length; i++)
                if (Char.IsDigit(word[i])) return true;
            return Array.TrueForAll(word.Split('-'), NumberWords.Contains);
        }

        private static bool TokensAgree(string prevText, string curText)
        {
            string prevNorm = NormalizeWord(prevText);
            string curNorm = NormalizeWord(curText);
            if (prevNorm.Length == 0 && curNorm.Length == 0)
                return !String.IsNullOrEmpty(prevText) && String.Equals(prevText, curText, StringComparison.Ordinal);
            if (prevNorm.Length == 0 || curNorm.Length == 0)
                return false;
            return String.Equals(prevNorm, curNorm, StringComparison.Ordinal);
        }

        private static bool IsStandaloneLeftAttachingPunctuation(string text)
        {
            if (String.IsNullOrEmpty(text) || !(AttachesLeft(text[0]) || text[0] == '\u2026')) return false;
            return NormalizeWord(text).Length == 0;
        }

        public static string NormalizeWord(string text)
        {
            if (String.IsNullOrEmpty(text)) return "";
            int start = 0;
            int end = text.Length;
            while (start < end && IsOuterPunctuation(text[start])) start++;
            while (end > start && IsOuterPunctuation(text[end - 1])) end--;
            if (start >= end) return "";
            StringBuilder sb = new StringBuilder(end - start);
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (c == '\u2019') c = '\'';
                sb.Append(Char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        private static bool IsOuterPunctuation(char c)
        {
            return Char.IsWhiteSpace(c) || c == '.' || c == ',' || c == '!' || c == '?'
                || c == ';' || c == ':' || c == '"' || c == '\'' || c == '\u2018' || c == '\u2019'
                || c == '\u201C' || c == '\u201D' || c == '(' || c == ')' || c == '[' || c == ']'
                || c == '-' || c == '\u2013' || c == '\u2014' || c == '\u2026';
        }

        internal static void AppendWord(StringBuilder sb, string word)
        {
            if (String.IsNullOrEmpty(word)) return;
            if (sb.Length > 0 && !AttachesLeft(word[0])) sb.Append(' ');
            sb.Append(word);
        }

        private static bool AttachesLeft(char c)
        {
            return c == ',' || c == '.' || c == '!' || c == '?' || c == ';' || c == ':';
        }

        private static string JoinWords(List<AsrWord> words)
        {
            if (words == null || words.Count == 0) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < words.Count; i++) AppendWord(sb, words[i].Text);
            return sb.ToString();
        }
    }
}
