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

        public LocalMeetingTranscriber(LocalTranscriber local, Action ensureConfigured)
        {
            if (local == null) throw new ArgumentNullException("local");
            this.local = local;
            this.ensureConfigured = ensureConfigured;
        }

        public bool IsReady(out string reason)
        {
            if (ensureConfigured != null) ensureConfigured();
            return local.IsReady(out reason);
        }

        public void Prewarm()
        {
            if (ensureConfigured != null) ensureConfigured();
            local.Prewarm();
        }

        public MeetingTranscribeOutcome Transcribe(float[] pcm16k, string[] vocabulary)
        {
            if (ensureConfigured != null) ensureConfigured();
            LocalOutcome result = local.Transcribe(pcm16k, vocabulary);
            // Cancel() is transcriber-wide: cancelling a dictation take also cancels a meeting chunk
            // that was running or queued. Cancel only affects calls started before it, so retry once.
            if (result != null && !result.Ok && result.Error == AsrError.Cancelled)
                result = local.Transcribe(pcm16k, vocabulary);
            MeetingTranscribeOutcome outcome = new MeetingTranscribeOutcome();
            outcome.Ok = result != null && result.Ok;
            outcome.Text = result == null ? "" : (result.Text ?? "");
            outcome.ModelId = result == null ? "" : (result.ModelId ?? "");
            outcome.ErrorMessage = result == null ? "Local transcription returned no result." : (result.Message ?? "");
            return outcome;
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
            safe.FixSelfCorrections = false;
            safe.Snippets = new List<SnippetRule>();
            foreach (VoiceCommandRule command in safe.VoiceCommands) command.Enabled = false; // no "new line" or "scratch that" in meetings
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

        public static TextPipeline CreateSafePipeline(TextRules source)
        {
            return new TextPipeline(CreateSafeRules(source));
        }
    }
}
