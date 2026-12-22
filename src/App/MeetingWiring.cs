using System;
using System.Collections.Generic;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Meetings;

namespace Murmur.App
{
    // Adapts the tray's shared LocalTranscriber (single worker process, serialized) to the
    // Meetings module without coupling Meetings directly to Local.
    internal sealed class LocalMeetingTranscriber : IMeetingTranscriber
    {
        private readonly LocalTranscriber local;
        private readonly Action ensureConfigured;
        private readonly AsrTimestamps timestamps;

        public LocalMeetingTranscriber(LocalTranscriber local, Action ensureConfigured, bool wordTimestamps = false)
        {
            if (local == null) throw new ArgumentNullException("local");
            this.local = local;
            this.ensureConfigured = ensureConfigured;
            timestamps = wordTimestamps ? AsrTimestamps.Word : AsrTimestamps.None;
        }

        public bool IsReady(out string reason)
        {
            if (ensureConfigured != null) ensureConfigured();
            return local.IsReady(out reason);
        }

        public void Prewarm()
        {
            if (ensureConfigured != null) ensureConfigured();
            local.Prewarm(timestamps);
        }

        public MeetingTranscribeOutcome Transcribe(float[] pcm16k, string[] vocabulary)
        {
            if (ensureConfigured != null) ensureConfigured();
            LocalOutcome result = MeetingRetry.Once<LocalOutcome>(
                delegate { return local.Transcribe(pcm16k, vocabulary, timestamps); },
                IsTransientFailure);
            MeetingTranscribeOutcome outcome = new MeetingTranscribeOutcome();
            outcome.Ok = result != null && result.Ok;
            outcome.Text = result == null ? "" : (result.Text ?? "");
            outcome.ModelId = result == null ? "" : (result.ModelId ?? "");
            outcome.MayWorkLater = MayWorkLater(result);
            outcome.ErrorMessage = result == null ? "Local transcription returned no result." : (result.Message ?? "");
            if (result != null && result.Words.Length > 0)
            {
                outcome.Words = new TranscriptWord[result.Words.Length];
                for (int i = 0; i < outcome.Words.Length; i++)
                {
                    AsrWord word = result.Words[i];
                    outcome.Words[i] = new TranscriptWord { StartMs = word.StartMs, EndMs = word.EndMs, Text = word.Text };
                }
            }
            return outcome;
        }

        // Worth another try after a wait. Short memory never counts against the GPU, so those tries are free;
        // after any other failure that the CPU could not fix either, a repeat could mark the GPU as bad.
        internal static bool MayWorkLater(LocalOutcome result)
        {
            if (result == null || result.Ok) return false;
            return result.Error == AsrError.MemoryLimit || result.Error == AsrError.InsufficientMemory
                || result.Error == AsrError.NotLoaded || IsTransientFailure(result);
        }

        // Cancel() is transcriber-wide: cancelling a dictation take also cancels a meeting chunk
        // that was running or queued, but only calls started before it. The other errors leave the
        // worker unloaded or gone, and the next call reloads or restarts it. They are not retried once
        // LocalTranscriber has retried on CPU: a second run could strike Vulkan twice for one chunk,
        // and two strikes bench it.
        internal static bool IsTransientFailure(LocalOutcome result)
        {
            if (result == null || result.Ok) return false;
            switch (result.Error)
            {
                case AsrError.Cancelled:
                    return true;
                case AsrError.MemoryLimit:
                case AsrError.NotLoaded:
                case AsrError.InsufficientMemory:
                case AsrError.WorkerCrashed:
                case AsrError.Timeout:
                    return !result.RetriedOnCpu;
                default:
                    return false;
            }
        }
    }

    // Builds a faithful TextPipeline for meetings: keeps user Replacements and Vocabulary
    // (and FormatTechnicalText/FuzzyVocabulary), while disabling Snippets, voice commands,
    // RemoveFillers and FixSelfCorrections so meeting transcripts stay faithful to what was spoken.
    internal static class MeetingTextRules
    {
        public static TextRules CreateSafeRules(TextRules source)
        {
            TextRules safe = new TextRules();
            safe.RemoveFillers = false;
            safe.FixSelfCorrections = false; // and UseVoiceCommands stays off: no "new line" or "scratch that" in meetings
            safe.Snippets = new List<SnippetRule>();
            foreach (VoiceCommandRule command in safe.VoiceCommands) command.Enabled = false;
            if (source == null) return safe;

            safe.Verbatim = source.Verbatim;
            safe.FuzzyVocabulary = source.FuzzyVocabulary;
            safe.FormatTechnicalText = source.FormatTechnicalText;
            safe.Replacements = source.Replacements != null
                ? new List<ReplacementRule>(source.Replacements)
                : new List<ReplacementRule>();
            safe.Vocabulary = source.Vocabulary != null
                ? new List<VocabularyRule>(source.Vocabulary)
                : new List<VocabularyRule>();
            return safe;
        }

        // The punctuation setting lives in the app settings, not in the rules.
        public static TextPipeline CreateSafePipeline(TextRules source, PunctuationMode punctuation)
        {
            TextPipeline pipeline = new TextPipeline(CreateSafeRules(source));
            pipeline.SetPunctuationMode(punctuation);
            return pipeline;
        }
    }

    // The post-meeting speaker-labelling pass shares the dictation worker (one model in RAM at a time)
    // and holds it for minutes, so dictation waits until that meeting has finished saving.
    internal static class MeetingDictationGate
    {
        internal const string FinishingMessage = "Finishing the meeting\u2026";

        internal static bool BlocksDictation(bool meetingFinishing, bool meetingLabelsSpeakers, bool takeActive)
        {
            return meetingFinishing && meetingLabelsSpeakers && !takeActive;
        }
    }
}
