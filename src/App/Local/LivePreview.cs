using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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

    public sealed class WindowsPowerStateProvider : IPowerStateProvider
    {
        public static readonly WindowsPowerStateProvider Instance = new WindowsPowerStateProvider();

        public PowerState Read()
        {
            PowerState state = new PowerState();
            try
            {
                SystemPowerStatus native;
                if (!GetSystemPowerStatus(out native)) return state;
                if (native.AcLineStatus <= 1) state.OnAc = native.AcLineStatus == 1;
                if ((native.BatteryFlags & 128) == 0 && native.BatteryPercent <= 100)
                    state.BatteryPercent = native.BatteryPercent;
                state.BatterySaver = (native.SystemStatusFlag & 1) != 0;
            }
            catch (Exception)
            {
            }
            return state;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte AcLineStatus;
            public byte BatteryFlags;
            public byte BatteryPercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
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
        public const double MaxDuty = 0.30;
        public const int MinWindowMs = 3500;
        public const int MaxStrideMs = 5000;

        private readonly IPowerStateProvider powerProvider;
        private readonly bool allowOnBattery;
        private LivePreviewProfile profile;
        private int currentWindowMs;
        private int currentStrideMs;
        private int minimumStrideMs;
        private long dutyCooldownMs;
        private long lastTriggeredAudioMs;
        private double calibratedRtf;
        private int calibrationCount;
        private int mildDriftStreak;
        private int severeDriftStreak;
        private bool disabledForTake;
        private string disabledReason = "";
        private int backoffSteps;

        public LivePreviewScheduler(IPowerStateProvider powerProvider, bool allowOnBattery)
        {
            this.powerProvider = powerProvider ?? WindowsPowerStateProvider.Instance;
            this.allowOnBattery = allowOnBattery;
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

        // Pure tier selection:
        // - 2B on CPU: disabled (RTF ~0.33 makes preview impossible)
        // - Discrete GPU (Vulkan + >= 4 GiB VRAM or 2B on Vulkan): 5 s window / 550 ms stride
        // - iGPU (Vulkan + < 4 GiB VRAM with Nano/Parakeet/Other): 6 s window / 1.5 s stride
        // - CPU with Nano/Parakeet/Other: 5 s window / 700 ms stride
        // Discrete GPU and CPU start at 1.1 s and retain more context to stabilize shorter updates.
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
                bool discrete = tier == LocalModelTier.Cohere2B || freeVramMiB < 0 || freeVramMiB >= LocalModelResolver.Min2BVramMiB;
                if (discrete)
                {
                    p.WindowMs = 5000;
                    p.MaxWindowMs = 5000;
                    p.StrideMs = 550;
                    p.FirstPreviewMs = 1100;
                    p.OverlapMs = 1300;
                    p.PollIntervalMs = 50;
                    p.TailStabilityMarginMs = 180;
                    p.NominalRtf = tier == LocalModelTier.Cohere2B ? 0.028 : 0.015;
                }
                else
                {
                    p.WindowMs = 6000;
                    p.MaxWindowMs = 8000;
                    p.StrideMs = 1500;
                    p.NominalRtf = 0.035;
                }
            }
            else
            {
                // Nano decodes these short windows in ~0.2 s on a laptop CPU. Slower CPUs are held
                // back by the measured duty cooldown, not by a fixed slow stride.
                p.WindowMs = 5000;
                p.MaxWindowMs = 5000;
                p.StrideMs = 700;
                p.FirstPreviewMs = 1100;
                p.OverlapMs = 1300;
                p.PollIntervalMs = 50;
                p.TailStabilityMarginMs = 180;
                p.NominalRtf = 0.077;
            }
            return p;
        }

        public static bool CheckPower(PowerState power, bool allowOnBattery, out string reason)
        {
            if (power.BatterySaver)
            {
                reason = "Live preview paused: Windows Battery Saver is on.";
                return false;
            }
            if (power.BatteryPercent.HasValue && power.BatteryPercent.Value < MinBatteryPercent)
            {
                reason = "Live preview paused: battery is below 25%.";
                return false;
            }
            if (!allowOnBattery && power.OnAc.HasValue && !power.OnAc.Value)
            {
                reason = "Live preview paused while on battery.";
                return false;
            }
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
            string powerReason;
            if (!CheckPower(powerProvider.Read(), allowOnBattery, out powerReason))
            {
                Disable(powerReason);
                reason = disabledReason;
                return false;
            }
            currentWindowMs = profile.WindowMs;
            minimumStrideMs = currentStrideMs = profile.StrideMs;
            calibratedRtf = profile.NominalRtf;
            reason = "";
            return true;
        }

        // Plans the next rolling audio window, or returns ShouldRun=false with a skip reason.
        public PreviewWindowPlan PlanNext(long totalAudioMs, long committedEndMs, bool inFlight, bool meetingActive)
        {
            PreviewWindowPlan plan = new PreviewWindowPlan();
            if (disabledForTake) { plan.SkipReason = disabledReason; return plan; }
            if (profile == null || !profile.Allowed) { plan.SkipReason = "Not configured."; return plan; }
            if (meetingActive) { Disable("Meeting recording active."); plan.SkipReason = disabledReason; return plan; }
            if (inFlight) { plan.SkipReason = "Preview in flight."; return plan; }
            string powerReason;
            if (!CheckPower(powerProvider.Read(), allowOnBattery, out powerReason))
            {
                Disable(powerReason);
                plan.SkipReason = disabledReason;
                return plan;
            }
            if (totalAudioMs < profile.FirstPreviewMs)
            {
                plan.SkipReason = "Waiting for initial audio.";
                return plan;
            }
            if (lastTriggeredAudioMs > 0 && totalAudioMs - lastTriggeredAudioMs < Math.Max(currentStrideMs, dutyCooldownMs))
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

            lastTriggeredAudioMs = totalAudioMs;
            plan.ShouldRun = true;
            plan.WindowStartMs = startMs;
            plan.WindowEndMs = totalAudioMs;
            plan.StartSample = startSample;
            plan.SampleCount = count;
            return plan;
        }

        // Records a completed preview timing and enforces the <= 30% duty and RTF drift guardrails.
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
            Disable("Live preview paused: exceeded 30% duty budget.");
        }

        private void ResetState()
        {
            profile = null;
            currentWindowMs = 0;
            currentStrideMs = 0;
            minimumStrideMs = 0;
            dutyCooldownMs = 0;
            lastTriggeredAudioMs = 0;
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
