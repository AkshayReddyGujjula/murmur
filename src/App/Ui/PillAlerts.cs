using System;

namespace Murmur.App.Ui
{
    // Everything the recording pill can warn about. TrayApp.ShowAlert(PillAlert.X) shows one.
    public enum PillAlert
    {
        // Amber: something needs the user.
        LiveTypingStopped, LiveTypingWaiting, OneMinuteLeft,
        Copied, CopiedAdminApp, CopiedPasswordBox, FullTextCopied, FullTextReplace, MissingPartCopied, RecoveredInRecent,
        MicSilent, MicMuted, MeetingOtherSideSilent,
        // Red: it failed.
        NoSpeech, NoText, NothingToPaste, PasswordBox, CouldntCopy, ClipboardChanged, TypedTextLeft,
        WindowChangedRecent, WindowChangedPasteLast, TypingUnfinishedRecent, TypingUnfinishedPasteLast,
        TranscriptionFailed, TranscriptionTimeout, TranscriptionMemory, TranscriptionModel, RetryFailed, DictationFailed,
        MicNotStarted, MicMissing, MicStopped, MicStuck,
        NoModel, EngineNotReady, ClaudeMissing, ClaudeSignIn, ClaudeSetup, ClaudeSignInOpen, ClaudeFailed,
        MeetingFinishing, MeetingNeedsModel, MeetingNotStarted, MeetingAudioNotSaved
    }

    internal sealed class PillAlertText
    {
        internal readonly PillAlert Alert;
        internal readonly string Text;
        internal readonly bool IsError;
        internal readonly bool Stays;   // shown until it is no longer true, instead of for Seconds

        internal PillAlertText(PillAlert alert, string text)
        {
            Alert = alert;
            Text = text;
            IsError = alert >= PillAlert.NoSpeech;
            Stays = alert == PillAlert.OneMinuteLeft || alert == PillAlert.LiveTypingWaiting;
        }

        internal double Seconds { get { return Math.Max(4.0, Math.Min(7.0, 2.2 + 0.06 * Text.Length)); } }
    }

    // The one list of alert texts: what happened, then what to do. They are also written to the log
    // and the list of recent problems, so they are fixed: nothing the user said, no window title,
    // path or vocabulary ever goes in.
    internal static class PillAlerts
    {
        private static readonly string[] KeyLabels = { "Ctrl+Shift+V", "Shift+Insert", "Ctrl+V" };

        internal static PillAlertText Get(PillAlert alert) { return Get(alert, null); }

        // keys: the paste shortcut of the app in front, for the texts that name one.
        internal static PillAlertText Get(PillAlert alert, string keys)
        {
            string text = TextOf(alert);
            if (text.Contains("{0}")) text = text.Replace("{0}", Array.IndexOf(KeyLabels, keys) >= 0 ? keys : "Ctrl+V");
            return new PillAlertText(alert, text);
        }

        private static string TextOf(PillAlert alert)
        {
            switch (alert)
            {
                case PillAlert.LiveTypingStopped: return "Live typing stopped, keep talking";
                case PillAlert.LiveTypingWaiting: return "Click back into your text to continue";
                case PillAlert.OneMinuteLeft: return "1 min left";
                case PillAlert.Copied: return "Copied, press {0}";
                case PillAlert.CopiedAdminApp: return "Copied, press {0} in this admin app";
                case PillAlert.CopiedPasswordBox: return "Copied, but not pasted into a password box";
                case PillAlert.FullTextCopied: return "Full text copied, press Ctrl+V";
                case PillAlert.FullTextReplace: return "Full text copied, paste it over the typed text";
                case PillAlert.MissingPartCopied: return "Missing part copied, paste it at the end";
                case PillAlert.RecoveredInRecent: return "Last take recovered, copy it from Recent";
                case PillAlert.MicSilent: return "No sound from your microphone, is it muted?";
                case PillAlert.MicMuted: return "Microphone is muted, turn it on in Windows";
                case PillAlert.MeetingOtherSideSilent: return "Can't hear the others, check your sound output";

                case PillAlert.NoSpeech: return "No speech heard";
                case PillAlert.NoText: return "No text to paste";
                case PillAlert.NothingToPaste: return "Nothing to paste yet";
                case PillAlert.PasswordBox: return "Password box, copy your text from Recent";
                case PillAlert.CouldntCopy: return "Couldn't copy, open Recent in the tray menu";
                case PillAlert.ClipboardChanged: return "Clipboard changed, copy your text from Recent";
                case PillAlert.TypedTextLeft: return "Typed text left in place, press Ctrl+Z to undo";
                case PillAlert.WindowChangedRecent: return "Window changed, copy your text from Recent";
                case PillAlert.WindowChangedPasteLast: return "Window changed, use Paste last";
                case PillAlert.TypingUnfinishedRecent: return "Couldn't finish typing, copy it from Recent";
                case PillAlert.TypingUnfinishedPasteLast: return "Couldn't finish typing, use Paste last";
                case PillAlert.TranscriptionFailed: return "Transcription failed, try again";
                case PillAlert.TranscriptionTimeout: return "Transcription took too long, try again";
                case PillAlert.TranscriptionMemory: return "Not enough memory, close some apps and retry";
                case PillAlert.TranscriptionModel: return "Speech model didn't load, see Settings > Models";
                case PillAlert.RetryFailed: return "Couldn't retry the last take";
                case PillAlert.MicNotStarted: return "Microphone didn't start, check it's connected";
                case PillAlert.MicMissing: return "No microphone found, connect one";
                case PillAlert.MicStopped: return "Microphone stopped, check it's connected";
                case PillAlert.MicStuck: return "Microphone is stuck, restart Murmur";
                case PillAlert.NoModel: return "No speech model yet, see Settings > Models";
                case PillAlert.EngineNotReady: return "Speech engine isn't ready, see Settings > Engine";
                case PillAlert.ClaudeMissing: return "Claude Code not found, open the tray menu";
                case PillAlert.ClaudeSignIn: return "Claude is signed out, see Account in the tray menu";
                case PillAlert.ClaudeSetup: return "Claude needs setup, see Account in the tray menu";
                case PillAlert.ClaudeSignInOpen: return "Finish the Claude sign-in window first";
                case PillAlert.ClaudeFailed: return "Claude couldn't finish, try again";
                case PillAlert.MeetingFinishing: return "Still finishing the meeting, try again soon";
                case PillAlert.MeetingNeedsModel: return "Meetings need a model, see Settings > Models";
                case PillAlert.MeetingNotStarted: return "Couldn't start the meeting recording, try again";
                case PillAlert.MeetingAudioNotSaved: return "Can't save the meeting audio, free up disk space";
                default: return "Dictation failed, the tray menu says why";
            }
        }

        // Results and refusals reach the overlay as the sentences the tray menu shows; these are their
        // pill versions. Matched by how they start (notes like " · microphone stopped" may follow).
        private static readonly object[] CopiedResults = {
            "Copied - this app runs as administrator", PillAlert.CopiedAdminApp,
            "Copied - not pasted into a password field", PillAlert.CopiedPasswordBox,
            "Copied - press ", PillAlert.Copied,
            "Focus changed - final text copied", PillAlert.FullTextCopied,
            "Final text copied", PillAlert.FullTextReplace,
            "Couldn't tell what is missing - copied the whole text", PillAlert.FullTextReplace,
            "Copied the missing part", PillAlert.MissingPartCopied,
            "Last take recovered", PillAlert.RecoveredInRecent };

        private static readonly object[] Failures = {
            "No speech ", PillAlert.NoSpeech,
            "No text", PillAlert.NoText,
            "Nothing to paste yet", PillAlert.NothingToPaste,
            "Not pasted into a password field", PillAlert.PasswordBox,
            "Couldn't copy", PillAlert.CouldntCopy,
            "Clipboard changed", PillAlert.ClipboardChanged,
            "Typed text left in place", PillAlert.TypedTextLeft,
            "Focus changed - use Paste last", PillAlert.WindowChangedPasteLast,
            "Focus changed", PillAlert.WindowChangedRecent,
            "Couldn't finish typing - use Paste last", PillAlert.TypingUnfinishedPasteLast,
            "Couldn't finish typing", PillAlert.TypingUnfinishedRecent,
            "Local transcription failed", PillAlert.TranscriptionFailed,
            "Couldn't retry the last take", PillAlert.RetryFailed,
            "No audio was captured", PillAlert.MicNotStarted,
            "Microphone could not be opened (error 2)", PillAlert.MicMissing, // MMSYSERR_BADDEVICEID: no input device
            "Microphone could not be opened", PillAlert.MicNotStarted,
            "Microphone did not start", PillAlert.MicNotStarted,
            "Microphone meter could not release its device", PillAlert.MicStuck,
            "Microphone ", PillAlert.MicStopped,
            "Sign in needed", PillAlert.ClaudeSignIn,
            "Claude needs one-time setup", PillAlert.ClaudeSetup,
            "Finish the Claude sign-in window first", PillAlert.ClaudeSignInOpen,
            "Claude Code not found - ", null, // the launch hint already names the next step
            "Claude Code not found", PillAlert.ClaudeMissing,
            "Claude ", PillAlert.ClaudeFailed,
            "Dictation did not finish", PillAlert.ClaudeFailed,
            "Murmur engine error", PillAlert.ClaudeFailed,
            "Could not export the transcript", PillAlert.ClaudeFailed,
            "No local model installed", PillAlert.NoModel,
            "Local engine ", PillAlert.EngineNotReady,
            "The local engine ", PillAlert.EngineNotReady,
            "Finishing the meeting", PillAlert.MeetingFinishing,
            "Meetings need a local model", PillAlert.MeetingNeedsModel,
            "Could not start meeting recording", PillAlert.MeetingNotStarted };

        // Null when the sentence needs no alert ("Copied", "Pasted", a launch hint).
        internal static PillAlertText ForMessage(bool copied, string message)
        {
            object[] table = copied ? CopiedResults : Failures;
            for (int i = 0; message != null && i < table.Length; i += 2)
            {
                if (!message.StartsWith((string)table[i], StringComparison.Ordinal)) continue;
                if (table[i + 1] == null) return null;
                string keys = null;
                foreach (string label in KeyLabels)
                    if (keys == null && message.IndexOf(label, StringComparison.Ordinal) >= 0) keys = label;
                return Get((PillAlert)table[i + 1], keys);
            }
            return null;
        }
    }
}
