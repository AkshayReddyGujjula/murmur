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
        public double NominalRtf;
    }

    public sealed class PreviewWindowPlan
    {
        public bool ShouldRun;
        public string SkipReason = "";
        public long WindowStartMs;
        public long WindowEndMs;
        public int StartSample;
        public int SampleCount;
    }

    // Decides whether live preview is allowed, picks tier-appropriate window/stride cadences,
    // enforces power/battery/duty/RTF guardrails, and plans each rolling audio window.
    public sealed class LivePreviewScheduler
    {
        public const int DefaultFirstPreviewMs = 2500;
        public const int DefaultOverlapMs = 1000;
        public const int MinBatteryPercent = 25;
        public const double MaxDuty = 0.45;
        public const int MinWindowMs = 3500;
        public const int MaxStrideMs = 5000;

        private LivePreviewProfile profile;
        private int currentWindowMs;
        private int currentStrideMs;
        private int minimumStrideMs;
        private long dutyCooldownMs;
        private long lastTriggeredAudioMs;
        private long previousTriggeredAudioMs;
        private long silenceCooldownUntilAudioMs;
        private double calibratedRtf;
        private int calibrationCount;
        private int mildDriftStreak;
        private int severeDriftStreak;
        private bool disabledForTake;
        private string disabledReason = "";
        private int backoffSteps;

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
        public int MaxWindowMs { get { return profile == null ? 10000 : profile.MaxWindowMs - (profile.WindowMs - currentWindowMs); } }
        public double CalibratedRtf { get { return calibratedRtf; } }
        public int BackoffSteps { get { return backoffSteps; } }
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
                    p.TailStabilityMarginMs = 160;
                    p.NominalRtf = 0.045;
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
                    p.NominalRtf = 0.015;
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
                    p.NominalRtf = 0.035;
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
                p.NominalRtf = 0.077;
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
            minimumStrideMs = currentStrideMs = profile.StrideMs;
            calibratedRtf = profile.NominalRtf;
            reason = "";
            return true;
        }

        // Reverts the last trigger so a silent window does not burn the stride: the next
        // PlanNext re-plans from the previous trigger point. No-op before the first trigger.
        // The no-arg form uses the last trigger point as the current audio position.
        public void CancelLastTrigger()
        {
            CancelLastTrigger(lastTriggeredAudioMs);
        }

        public void CancelLastTrigger(long totalAudioMs)
        {
            // Brief silence backoff: re-checking every ~150 ms of audio instead of re-snapshotting
            // a whole window on every 30 ms poll while the take is silent.
            silenceCooldownUntilAudioMs = totalAudioMs + 150;
            lastTriggeredAudioMs = previousTriggeredAudioMs;
            previousTriggeredAudioMs = 0;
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
            // First-commit accelerator: for the 2nd decode only (calibrationCount == 1), trigger
            // after max(200 ms, dutyCooldown) instead of the full stride so first words commit fast.
            long requiredStrideMs;
            if (pauseDetected && lastTriggeredAudioMs > 0)
                requiredStrideMs = Math.Max(120, dutyCooldownMs);
            else if (calibrationCount == 1 && lastTriggeredAudioMs > 0)
                requiredStrideMs = Math.Max(200, dutyCooldownMs);
            else
                requiredStrideMs = Math.Max(currentStrideMs, dutyCooldownMs);
            if (lastTriggeredAudioMs > 0 && totalAudioMs - lastTriggeredAudioMs < requiredStrideMs)
            {
                plan.SkipReason = "Waiting for stride.";
                return plan;
            }

            long startMs = committedEndMs > profile.OverlapMs ? committedEndMs - profile.OverlapMs : 0;
            // After a late decode (a CPU spike) look further back once: a normal window would slide past
            // speech that was never committed and leave a hole in the typed text.
            bool late = lastTriggeredAudioMs > 0 && totalAudioMs - lastTriggeredAudioMs > 2 * profile.StrideMs;
            int windowMs = late ? 2 * currentWindowMs : currentWindowMs;
            if (totalAudioMs - startMs > windowMs)
                startMs = Math.Max(0, totalAudioMs - windowMs);
            if (startMs >= totalAudioMs)
            {
                plan.SkipReason = "Empty window.";
                return plan;
            }

            int startSample = (int)(startMs * TranscribeRequest.SampleRate / 1000L);
            int endSample = (int)(totalAudioMs * TranscribeRequest.SampleRate / 1000L);
            int count = endSample - startSample;
            if (count <= 0) { plan.SkipReason = "Empty sample range."; return plan; }
            if (count > PreviewRequest.MaxSamples)
            {
                count = PreviewRequest.MaxSamples;
                startSample = endSample - count;
                startMs = startSample * 1000L / TranscribeRequest.SampleRate;
            }

            previousTriggeredAudioMs = lastTriggeredAudioMs;
            lastTriggeredAudioMs = totalAudioMs;
            plan.ShouldRun = true;
            plan.WindowStartMs = startMs;
            plan.WindowEndMs = totalAudioMs;
            plan.StartSample = startSample;
            plan.SampleCount = count;
            return plan;
        }

        // Records a completed preview timing and enforces the <= 45% duty and RTF drift guardrails.
        public void RecordObservation(double runMs, double audioMs, bool ok, bool aborted)
        {
            if (disabledForTake || aborted || profile == null) return;
            if (!ok)
            {
                Disable("Live preview paused after a worker error.");
                return;
            }
            if (audioMs <= 0 || runMs <= 0) return;

            // Floor the denominator at 5 s to account for fixed overhead on short windows.
            double rtf = runMs / Math.Max(audioMs, 5000.0);
            dutyCooldownMs = (long)Math.Ceiling(runMs / MaxDuty);

            // Calibrate baseline RTF from the first two healthy updates (first call may include
            // session warm-up).
            calibrationCount++;
            if (calibrationCount == 1)
            {
                calibratedRtf = rtf;
            }
            else if (calibrationCount == 2)
            {
                calibratedRtf = Math.Min(calibratedRtf, rtf);
            }
            else
            {
                // The first windows are short, so they can look far cheaper than a normal full window.
                // Never treat a speed the profile already expects as drift (the duty cap still applies).
                double baselineRtf = Math.Max(calibratedRtf, profile.NominalRtf);

                // Severe drift (> 2.5x calibrated baseline) disables for the take after 2 consecutive updates.
                if (rtf > baselineRtf * 2.5 && runMs > 300.0)
                {
                    severeDriftStreak++;
                    if (severeDriftStreak >= 2)
                    {
                        Disable("Live preview paused: decode speed drifted > 2.5x.");
                        return;
                    }
                }
                else
                {
                    severeDriftStreak = 0;
                }

                // Mild drift (> 1.5x calibrated baseline) for 3 consecutive updates increases stride x1.5.
                if (rtf > baselineRtf * 1.5 && runMs > 180.0)
                {
                    mildDriftStreak++;
                    if (mildDriftStreak >= 3)
                    {
                        mildDriftStreak = 0;
                        minimumStrideMs = Math.Min(MaxStrideMs, (int)Math.Ceiling(currentStrideMs * 1.5));
                        if (currentStrideMs == MaxStrideMs && dutyCooldownMs <= MaxStrideMs) ShrinkWindowOrDisable();
                        currentStrideMs = minimumStrideMs;
                        backoffSteps++;
                    }
                }
                else
                {
                    mildDriftStreak = 0;
                }
            }

            // Reserve enough audio time to pay for the latest decode. One slow decode pays its own
            // cooldown only: the next cheap one returns to the normal cadence.
            if (disabledForTake) return;
            if (dutyCooldownMs > currentStrideMs)
            {
                currentStrideMs = (int)Math.Min(MaxStrideMs, dutyCooldownMs);
                if (dutyCooldownMs > MaxStrideMs) ShrinkWindowOrDisable();
                backoffSteps++;
            }
            else
            {
                currentStrideMs = (int)Math.Max(minimumStrideMs, dutyCooldownMs);
            }
        }

        private void ShrinkWindowOrDisable()
        {
            if (currentWindowMs > MinWindowMs)
            {
                currentWindowMs = Math.Max(MinWindowMs, (int)Math.Round(currentWindowMs * 0.75));
                return;
            }
            Disable("Live preview paused: exceeded 45% duty budget.");
        }

        private void ResetState()
        {
            profile = null;
            currentWindowMs = 0;
            currentStrideMs = 0;
            minimumStrideMs = 0;
            dutyCooldownMs = 0;
            lastTriggeredAudioMs = 0;
            previousTriggeredAudioMs = 0;
            silenceCooldownUntilAudioMs = 0;
            calibratedRtf = 0;
            calibrationCount = 0;
            mildDriftStreak = 0;
            severeDriftStreak = 0;
            disabledForTake = false;
            disabledReason = "";
            backoffSteps = 0;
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
        public bool CommittedChanged;
        public bool TentativeChanged;
        public bool ForcedCommit;
    }

    // LocalAgreement-2 over word timestamps (whisper_streaming style).
    // Committed text is strictly append-only; tentative text is everything after the commit frontier.
    public sealed class LocalAgreementCommitter
    {
        public const int TailStabilityMarginMs = 300;
        public const long SeamToleranceMs = 50;

        private readonly List<AsrWord> committed = new List<AsrWord>();
        private readonly StringBuilder committedBuilder = new StringBuilder();
        private readonly int tailStabilityMarginMs;
        private List<AsrWord> previousUncommitted = new List<AsrWord>();
        private List<AsrWord> currentTentative = new List<AsrWord>();
        private long committedEndMs;
        private string lastCommittedNormalized = "";
        private string lastTentativeText = "";

        public LocalAgreementCommitter(int tailStabilityMarginMs = TailStabilityMarginMs)
        {
            this.tailStabilityMarginMs = tailStabilityMarginMs;
        }

        public string CommittedText { get { return committedBuilder.ToString(); } }
        public string TentativeText { get { return lastTentativeText; } }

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
            previousUncommitted = new List<AsrWord>();
            currentTentative = new List<AsrWord>();
            committedEndMs = 0;
            lastCommittedNormalized = "";
            lastTentativeText = "";
        }

        public LiveAgreementUpdate Update(AsrWord[] rawWords, string fallbackText, long windowStartMs, long windowEndMs, int maxWindowMs)
        {
            List<AsrWord> hypothesis = PrepareWords(rawWords, fallbackText, windowStartMs, windowEndMs);
            List<AsrWord> uncommitted = FilterAfterCommitted(hypothesis);

            // Exclude trailing words that end within the stability margin of the live audio edge
            // from being committed yet; they remain visible in the tentative span.
            int committableCount = uncommitted.Count;
            long stableCutoffMs = windowEndMs - tailStabilityMarginMs;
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

            bool forced = false;
            if (common == 0 && maxWindowMs > 0 && windowEndMs - committedEndMs >= maxWindowMs && committableCount > 0)
            {
                // Window hit W_max with no 2-step agreement: force-commit the stable prefix so the window slides.
                common = committableCount;
                forced = true;
            }

            StringBuilder newlyCommitted = new StringBuilder();
            if (common > 0)
            {
                for (int i = 0; i < common; i++)
                {
                    AsrWord w = uncommitted[i];
                    committed.Add(w);
                    AppendWord(committedBuilder, w.Text);
                    AppendWord(newlyCommitted, w.Text);
                    if (w.EndMs > committedEndMs) committedEndMs = w.EndMs;
                    string norm = NormalizeWord(w.Text);
                    if (norm.Length > 0) lastCommittedNormalized = norm;
                }
            }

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
            update.CommittedChanged = common > 0;
            update.TentativeChanged = tentativeChanged;
            update.ForcedCommit = forced;
            return update;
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
                // since dropping it would lose the ".js" suffix.
                if (!skippedSeamDup && result.Count == 0 && lastCommittedNormalized.Length > 0
                    && w.StartMs <= committedEndMs + 150
                    && String.Equals(NormalizeWord(w.Text), lastCommittedNormalized, StringComparison.Ordinal))
                {
                    skippedSeamDup = true;
                    continue;
                }
                result.Add(w);
            }
            return result;
        }

        private static List<AsrWord> PrepareWords(AsrWord[] rawWords, string fallbackText, long windowStartMs, long windowEndMs)
        {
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
                if (list.Count > 0) return list;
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
            if (String.IsNullOrEmpty(text) || !AttachesLeft(text[0])) return false;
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
