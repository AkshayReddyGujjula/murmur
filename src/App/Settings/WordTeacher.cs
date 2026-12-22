using System;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.SettingsUi;

namespace Murmur.App.Settings
{
    // When a teach-a-word recording stops: after 3 s, or once the speaker has been quiet for
    // 0.7 s after speaking. A test sentence may run up to 5 s with 0.9 s of quiet.
    // Levels are MicLevelMeter meter values (-60..0 dBFS mapped to 0..1).
    internal sealed class RecordingStopPolicy
    {
        internal const int MaxMs = 3000;
        internal const int QuietMs = 700;
        internal const int TestMaxMs = 5000;
        internal const int TestQuietMs = 900;
        internal const float SpeechLevel = 0.35f;  // about -39 dBFS
        internal const float QuietLevel = 0.25f;   // about -45 dBFS
        private readonly int maxMs;
        private readonly int quietMs;
        private bool heard;
        private long lastLoudMs;

        internal RecordingStopPolicy() : this(MaxMs, QuietMs) { }

        internal RecordingStopPolicy(int maxMs, int quietMs)
        {
            this.maxMs = maxMs > 0 ? maxMs : MaxMs;
            this.quietMs = quietMs > 0 ? quietMs : QuietMs;
        }

        internal bool HeardSpeech { get { return heard; } }

        internal bool ShouldStop(long elapsedMs, float level)
        {
            if (level >= SpeechLevel) { heard = true; lastLoudMs = elapsedMs; }
            else if (heard && level >= QuietLevel) lastLoudMs = elapsedMs;
            if (elapsedMs >= maxMs) return true;
            return heard && elapsedMs - lastLoudMs >= quietMs;
        }
    }

    // Transcribes one teach-a-word recording and forgets the audio. The transcriber is
    // injected so tests can use a fake; the dialog uses the offline local engine.
    internal sealed class WordTeacher
    {
        private readonly Func<float[], LocalOutcome> transcribe;

        internal WordTeacher(Func<float[], LocalOutcome> transcribe) { this.transcribe = transcribe; }

        // Returns what was heard, or null with an error. The samples are zeroed afterwards.
        internal string Run(float[] pcm16k, out string error)
        {
            try
            {
                error = null;
                if (pcm16k == null || pcm16k.Length == 0) { error = UiText.Say("teach.errors.micUnavailable"); return null; }
                if (!TranscriberPolicy.HasSound(pcm16k)) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                LocalOutcome outcome = transcribe(pcm16k);
                if (outcome == null || !outcome.Ok)
                {
                    error = outcome == null || String.IsNullOrEmpty(outcome.Message) ? UiText.Say("teach.errors.transcriptionFailed") : outcome.Message.TrimEnd('.') + ".";
                    return null;
                }
                string heard = VocabularyTeaching.NormalizeHeard(outcome.Text);
                if (heard.Length == 0) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                return heard;
            }
            finally { if (pcm16k != null) Array.Clear(pcm16k, 0, pcm16k.Length); }
        }

        // Like Run, but keeps the engine's raw (un-normalised) text for the in-dialog test.
        internal string RunRaw(float[] pcm16k, out string error)
        {
            try
            {
                error = null;
                if (pcm16k == null || pcm16k.Length == 0) { error = UiText.Say("teach.errors.micUnavailable"); return null; }
                if (!TranscriberPolicy.HasSound(pcm16k)) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                LocalOutcome outcome = transcribe(pcm16k);
                if (outcome == null || !outcome.Ok)
                {
                    error = outcome == null || String.IsNullOrEmpty(outcome.Message) ? UiText.Say("teach.errors.transcriptionFailed") : outcome.Message.TrimEnd('.') + ".";
                    return null;
                }
                string raw = outcome.Text == null ? "" : outcome.Text.Trim();
                if (raw.Length == 0) { error = UiText.Say("teach.errors.nothingHeard"); return null; }
                return raw;
            }
            finally { if (pcm16k != null) Array.Clear(pcm16k, 0, pcm16k.Length); }
        }

        // Common single-word mishearings start unticked: saving one replaces that word everywhere.
        internal static bool CheckedByDefault(string alias)
        {
            return !VocabularyTeaching.IsCommonWordWarningNeeded(alias);
        }

        // The variant a hearing contributes. Null when it already matches the term (alone) or
        // the whole prompted phrase (phrase mode). Phrase mode extracts the misheard span via
        // the anchor alignment; an ambiguous hearing is returned whole so the caller can show
        // it unticked for the user to edit — never a blind save of the heard phrase.
        internal static string VariantForHeard(bool phraseMode, string promptPhrase, string term, string heard)
        {
            if (String.IsNullOrEmpty(heard)) return null;
            if (!phraseMode) return VocabularyTeaching.SameAsTerm(term, heard) ? null : VocabularyTeaching.NormalizeHeard(heard);
            string prompt = promptPhrase == null ? "" : promptPhrase.Trim();
            if (prompt.Length == 0) return VocabularyTeaching.SameAsTerm(term, heard) ? null : VocabularyTeaching.NormalizeHeard(heard);
            if (VocabularyTeaching.SameAsTerm(prompt, heard)) return null;
            string extracted = VocabularyTeaching.ExtractMisheardVariantFromPhrase(prompt, term, heard);
            return extracted != null ? extracted : VocabularyTeaching.NormalizeHeard(heard);
        }
    }
}
