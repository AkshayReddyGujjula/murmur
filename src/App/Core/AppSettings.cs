using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Murmur.App.Core
{
    // Puts a finished temp file in place of the real one. Antivirus scans briefly lock files that
    // were just written (ERROR_UNABLE_TO_REMOVE_REPLACED, sharing violations, access denied), so
    // the swap gets ten attempts over about 800 ms before the failure reaches the caller.
    internal static class AtomicFile
    {
        private static readonly int[] RetryDelaysMs = { 20, 30, 50, 75, 100, 100, 125, 150, 150 };

        internal static void ReplaceWithRetry(string temp, string dest)
        {
            ReplaceWithRetry(temp, dest, ReplaceOnce, System.Threading.Thread.Sleep);
        }

        // The swap and the wait are parameters so tests can simulate locks without real delays.
        internal static void ReplaceWithRetry(string temp, string dest, Action<string, string> replace, Action<int> sleep)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    replace(temp, dest);
                    return;
                }
                catch (IOException) { if (attempt >= RetryDelaysMs.Length) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= RetryDelaysMs.Length) throw; }
                sleep(RetryDelaysMs[attempt]);
            }
        }

        // Checks on every attempt: the destination can appear or vanish between attempts.
        internal static void ReplaceOnce(string temp, string dest)
        {
            if (File.Exists(dest)) File.Replace(temp, dest, null);
            else File.Move(temp, dest);
        }
    }

    public enum HotkeyChoice
    {
        CtrlSpace,
        CtrlShiftSpace,
        CtrlAltSpace,
        AltShiftSpace
    }

    public enum EngineMode
    {
        AlwaysReady,
        UnloadWhenIdle,
        OnDemand
    }

    public enum OverlayPlacement
    {
        BottomCenter,
        TopCenter
    }

    public enum PasteDestination
    {
        CurrentWindow,
        OriginalWindow,   // switch back to the start window when the user moved on (TargetRestore)
        CopyOnly          // the user moved on: copy only
    }

    // Local is the default. Claude and Auto (Claude first, local engine when Claude is unavailable
    // or a take fails) drive Claude Code's voice dictation with the user's Claude.ai account, which
    // Anthropic's terms may not allow, so they are opt-in only: AppSettings.ClaudeOptIn must be set
    // by an explicit confirmation before either takes effect.
    public enum TranscriberMode
    {
        Auto,
        Claude,
        Local
    }

    public enum LocalBackendMode
    {
        Auto,
        Vulkan,
        Cpu
    }

    public enum LocalStyleMode
    {
        Clean,
        Verbatim
    }

    // Offline-only live preview mode while dictating with the local engine.
    public enum LivePreviewMode
    {
        Off = 0,
        CaptionPill = 1,
        TypeLive = 2,
        Both = 3
    }

    public enum PunctuationMode
    {
        Balanced = 0,
        FewerBreaks = 1,
        Minimal = 2
    }

    public enum TakeBackupPolicy
    {
        Off = 0,
        FailuresOnly = 1,
        ArchiveAll = 2
    }

    // 3-mode local model preset (Auto picks from hardware; Fastest/BestQuality pick the tier;
    // Specific keeps the explicit LocalModelId).
    public enum LocalModelMode
    {
        Auto = 0,
        Fastest = 1,
        BestQuality = 2,
        Specific = 3
    }

    public sealed class AppSettings
    {
        public ShortcutBinding DictationShortcut = ShortcutBinding.Parse("Ctrl+Space");
        public ShortcutMode ShortcutMode = ShortcutMode.Hybrid;   // existing files without the key: Toggle
        public int HoldThresholdMs = 300;
        public ShortcutBinding PasteLastShortcut = DefaultPasteLast;
        public ShortcutBinding MeetingShortcut = DefaultMeeting;
        public MouseTrigger MouseTrigger = MouseTrigger.None;
        public EngineMode Engine = EngineMode.UnloadWhenIdle;
        public int IdleUnloadMinutes = 60;
        public OverlayPlacement Placement = OverlayPlacement.BottomCenter;
        public bool PillAlerts = true;          // the recording pill stretches to show warnings and errors
        public bool KeepHistory = true;
        public int HistoryLimit = 25;
        public bool AutoPaste = false;
        public PasteDestination PasteInto = PasteDestination.OriginalWindow;   // one-time migration moves pre-0.2 CurrentWindow files (without PasteTargetChosen=True) to OriginalWindow; saved choices kept once marked
        public bool ReturnToPreviousWindow = true;    // after pasting into a restored start window
        public bool RestoreMinimizedTarget = false;   // un-minimize a minimized start window
        public bool EscapeCancels = true;
        public bool PrivateClipboard = true;
        public bool RestoreClipboardAfterPaste = true;
        public bool SendEnterAfterPaste = false;
        public string ModelsDirectory = null;   // null = the default model store under the data folder
        public TranscriberMode Transcriber = TranscriberMode.Local;  // Claude/Auto need ClaudeOptIn (see Load)
        public bool ClaudeOptIn = false;        // the user accepted the Claude terms warning (0.3+); never set by default
        public bool LocalSwitchNotice = false;  // 0.3 moved this install off Claude: the tray owes a one-time notice
        public string LocalModelId = null;      // null = the recommended installed model
        public LocalModelMode LocalModelMode = LocalModelMode.Auto;
        public bool AdaptiveMicDsp = true;
        public bool CaretAwareInsertion = true;
        public bool ContextVocabulary = true;
        public bool AutoLearnCorrections = true;
        public LocalBackendMode LocalBackend = LocalBackendMode.Auto;
        public int LocalIdleMinutes = 5;        // the local worker exits after this long idle (1..240)
        public LocalStyleMode LocalStyle = LocalStyleMode.Clean;   // text-rules Verbatim forces Verbatim
        public LivePreviewMode LivePreview = LivePreviewMode.CaptionPill; // offline mode only
        public bool AllowLivePreviewOnBattery = false; // legacy INI-only key: parsed/saved for backwards compatibility, no runtime throttling effect (live preview runs identically on AC and battery)
        public bool LiveSpeculativeTyping = true;      // type tentative words live and refine in-place with safety guards
        public string RuntimeDirectory = null;  // null = <models root>\runtime\transcribe-cpp-0.6.0
        public string MeetingsDirectory = null; // null = %USERPROFILE%\Documents\Murmur Meetings
        public int MeetingAudioRetentionDays = 7; // 0 = keep forever; clamp 0..3650
        public bool MeetingEchoDedup = true;    // filter speaker bleed from mic when overlapping Them
        public bool MeetingSpeakerLabels;       // post-process Them when the optional model is installed
        public bool MeetingConsentAcknowledged = false; // one-time consent reminder before first recording
        public bool MeetingCaptureAppOnly = false; // false = all system audio for the Them track
        public string MeetingCaptureApp = "";      // exe file name, e.g. Zoom.exe; kept while AppOnly is off
        public bool MeetingDetection = false;   // ask "Record this meeting?" when a meeting app opens the mic (never records by itself)
        public string MeetingDetectionOffApps = ""; // comma list of meeting app keys the user turned off ("" = all known apps count)
        public bool SetupCompleted = false;     // first-run setup finished; existing files without the key: true
        public int SetupPrompts = 0;            // automatic setup offers so far (clamp 0..9; the tray offers twice)
        public bool KeepStats = true;           // local usage totals only; default on
        public int StatsTypingWpm = 40;         // clamp 10..200; estimate for time saved
        public PunctuationMode PunctuationMode = PunctuationMode.FewerBreaks;
        public TakeBackupPolicy TakeBackupPolicy = TakeBackupPolicy.ArchiveAll;
        public int TakeBackupRetentionDays = 3; // clamp 1..30; rolling archive of takes

        public static readonly ShortcutBinding DefaultDictation = ShortcutBinding.Parse("Ctrl+Space");
        public static readonly ShortcutBinding DefaultPasteLast = ShortcutBinding.Parse("Ctrl+Alt+V");
        public static readonly ShortcutBinding DefaultMeeting = ShortcutBinding.Parse("Ctrl+Alt+M");

        // Legacy preset view of DictationShortcut (the 0.1 "Hotkey" setting). Bindings
        // that are not one of the four presets read as CtrlSpace.
        public HotkeyChoice Hotkey
        {
            get
            {
                HotkeyChoice choice;
                ShortcutBinding.TryGetChoice(DictationShortcut, out choice);
                return choice;
            }
            set { DictationShortcut = ShortcutBinding.FromChoice(value); }
        }

        public static AppSettings Load(string path)
        {
            AppSettings result = new AppSettings();
            if (string.IsNullOrEmpty(path)) return result;
            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                // INI files from earlier releases can omit either engine setting.
                result.Engine = EngineMode.AlwaysReady;
                result.IdleUnloadMinutes = 15;
                result.ShortcutMode = ShortcutMode.Toggle;
                result.SetupCompleted = true;   // a settings file from before first-run setup existed
                result.Transcriber = TranscriberMode.Auto;   // the pre-0.3 default; moved to Local below
                bool claudeOptInSeen = false;   // files written by 0.3+ always carry ClaudeOptIn
                bool localModelModeSeen = false;
                ShortcutBinding dictation = null;
                bool pasteTargetChosen = false;   // files written by 0.2+ carry PasteTargetChosen=True
                bool returnToPreviousSet = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line == null)
                    {
                        continue;
                    }
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }
                    if (trimmed[0] == '#' || trimmed[0] == ';')
                    {
                        continue;
                    }
                    int equals = trimmed.IndexOf('=');
                    if (equals < 0)
                    {
                        continue;
                    }
                    string key = trimmed.Substring(0, equals).Trim();
                    string value = trimmed.Substring(equals + 1).Trim();
                    try
                    {
                        if (string.Equals(key, "Hotkey", StringComparison.OrdinalIgnoreCase))
                        {
                            HotkeyChoice parsed = (HotkeyChoice)Enum.Parse(typeof(HotkeyChoice), value, true);
                            if (Enum.IsDefined(typeof(HotkeyChoice), parsed))
                            {
                                result.Hotkey = parsed;
                            }
                        }
                        else if (string.Equals(key, "DictationShortcut", StringComparison.OrdinalIgnoreCase))
                        {
                            ShortcutBinding parsedBinding;
                            if (ShortcutBinding.TryParse(value, out parsedBinding)) dictation = parsedBinding;
                        }
                        else if (string.Equals(key, "PasteLastShortcut", StringComparison.OrdinalIgnoreCase))
                        {
                            ShortcutBinding parsedBinding;
                            if (ShortcutBinding.TryParse(value, out parsedBinding)) result.PasteLastShortcut = parsedBinding;
                        }
                        else if (string.Equals(key, "MeetingShortcut", StringComparison.OrdinalIgnoreCase))
                        {
                            ShortcutBinding parsedBinding;
                            if (ShortcutBinding.TryParse(value, out parsedBinding)) result.MeetingShortcut = parsedBinding;
                        }
                        else if (string.Equals(key, "ShortcutMode", StringComparison.OrdinalIgnoreCase))
                        {
                            ShortcutMode parsedMode = (ShortcutMode)Enum.Parse(typeof(ShortcutMode), value, true);
                            if (Enum.IsDefined(typeof(ShortcutMode), parsedMode)) result.ShortcutMode = parsedMode;
                        }
                        else if (string.Equals(key, "HoldThresholdMs", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedHold;
                            if (int.TryParse(value, out parsedHold)) result.HoldThresholdMs = parsedHold;
                        }
                        else if (string.Equals(key, "MouseTrigger", StringComparison.OrdinalIgnoreCase))
                        {
                            MouseTrigger parsedMouse = (MouseTrigger)Enum.Parse(typeof(MouseTrigger), value, true);
                            if (Enum.IsDefined(typeof(MouseTrigger), parsedMouse)) result.MouseTrigger = parsedMouse;
                        }
                        else if (string.Equals(key, "Engine", StringComparison.OrdinalIgnoreCase))
                        {
                            EngineMode parsedEngine = (EngineMode)Enum.Parse(typeof(EngineMode), value, true);
                            if (Enum.IsDefined(typeof(EngineMode), parsedEngine))
                            {
                                result.Engine = parsedEngine;
                            }
                        }
                        else if (string.Equals(key, "IdleUnloadMinutes", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedInt;
                            if (int.TryParse(value, out parsedInt))
                            {
                                result.IdleUnloadMinutes = parsedInt;
                            }
                        }
                        else if (string.Equals(key, "PillAlerts", StringComparison.OrdinalIgnoreCase))
                        {
                            bool pillAlerts;
                            if (TryParseBool(value, out pillAlerts)) result.PillAlerts = pillAlerts;
                        }
                        else if (string.Equals(key, "Placement", StringComparison.OrdinalIgnoreCase))
                        {
                            OverlayPlacement parsedPlacement = (OverlayPlacement)Enum.Parse(typeof(OverlayPlacement), value, true);
                            if (Enum.IsDefined(typeof(OverlayPlacement), parsedPlacement))
                            {
                                result.Placement = parsedPlacement;
                            }
                        }
                        else if (string.Equals(key, "KeepHistory", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedBool;
                            if (TryParseBool(value, out parsedBool))
                            {
                                result.KeepHistory = parsedBool;
                            }
                        }
                        else if (string.Equals(key, "HistoryLimit", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedLimit;
                            if (int.TryParse(value, out parsedLimit))
                            {
                                result.HistoryLimit = parsedLimit;
                            }
                        }
                        else if (string.Equals(key, "AutoPaste", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedAuto;
                            if (TryParseBool(value, out parsedAuto))
                            {
                                result.AutoPaste = parsedAuto;
                            }
                        }
                        else if (string.Equals(key, "PasteInto", StringComparison.OrdinalIgnoreCase))
                        {
                            PasteDestination parsed = (PasteDestination)Enum.Parse(typeof(PasteDestination), value, true);
                            if (Enum.IsDefined(typeof(PasteDestination), parsed)) result.PasteInto = parsed;
                        }
                        else if (string.Equals(key, "PasteTargetChosen", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedChosen;
                            if (TryParseBool(value, out parsedChosen)) pasteTargetChosen = parsedChosen;
                        }
                        else if (string.Equals(key, "ReturnToPreviousWindow", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedReturn;
                            if (TryParseBool(value, out parsedReturn))
                            {
                                result.ReturnToPreviousWindow = parsedReturn;
                                returnToPreviousSet = true;
                            }
                        }
                        else if (string.Equals(key, "RestoreMinimizedTarget", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedMinimized;
                            if (TryParseBool(value, out parsedMinimized)) result.RestoreMinimizedTarget = parsedMinimized;
                        }
                        else if (string.Equals(key, "EscapeCancels", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedEscape;
                            if (TryParseBool(value, out parsedEscape))
                            {
                                result.EscapeCancels = parsedEscape;
                            }
                        }
                        else if (string.Equals(key, "PrivateClipboard", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedPrivate;
                            if (TryParseBool(value, out parsedPrivate)) result.PrivateClipboard = parsedPrivate;
                        }
                        else if (string.Equals(key, "RestoreClipboardAfterPaste", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedRestore;
                            if (TryParseBool(value, out parsedRestore)) result.RestoreClipboardAfterPaste = parsedRestore;
                        }
                        else if (string.Equals(key, "SendEnterAfterPaste", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedEnter;
                            if (TryParseBool(value, out parsedEnter)) result.SendEnterAfterPaste = parsedEnter;
                        }
                        else if (string.Equals(key, "ModelsDirectory", StringComparison.OrdinalIgnoreCase))
                        {
                            result.ModelsDirectory = CleanDirectory(value);
                        }
                        else if (string.Equals(key, "Transcriber", StringComparison.OrdinalIgnoreCase))
                        {
                            TranscriberMode parsedTranscriber = (TranscriberMode)Enum.Parse(typeof(TranscriberMode), value, true);
                            if (Enum.IsDefined(typeof(TranscriberMode), parsedTranscriber)) result.Transcriber = parsedTranscriber;
                        }
                        else if (string.Equals(key, "LocalModelId", StringComparison.OrdinalIgnoreCase))
                        {
                            result.LocalModelId = CleanModelId(value);
                        }
                        else if (string.Equals(key, "LocalModelMode", StringComparison.OrdinalIgnoreCase))
                        {
                            localModelModeSeen = true;
                            LocalModelMode parsedMode = (LocalModelMode)Enum.Parse(typeof(LocalModelMode), value, true);
                            if (Enum.IsDefined(typeof(LocalModelMode), parsedMode)) result.LocalModelMode = parsedMode;
                        }
                        else if (string.Equals(key, "AdaptiveMicDsp", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedMicDsp;
                            if (TryParseBool(value, out parsedMicDsp)) result.AdaptiveMicDsp = parsedMicDsp;
                        }
                        else if (string.Equals(key, "CaretAwareInsertion", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedCaretAware;
                            if (TryParseBool(value, out parsedCaretAware)) result.CaretAwareInsertion = parsedCaretAware;
                        }
                        else if (string.Equals(key, "ContextVocabulary", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedContextVocabulary;
                            if (TryParseBool(value, out parsedContextVocabulary)) result.ContextVocabulary = parsedContextVocabulary;
                        }
                        else if (string.Equals(key, "AutoLearnCorrections", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedAutoLearn;
                            if (TryParseBool(value, out parsedAutoLearn)) result.AutoLearnCorrections = parsedAutoLearn;
                        }
                        else if (string.Equals(key, "LocalBackend", StringComparison.OrdinalIgnoreCase))
                        {
                            LocalBackendMode parsedBackend = (LocalBackendMode)Enum.Parse(typeof(LocalBackendMode), value, true);
                            if (Enum.IsDefined(typeof(LocalBackendMode), parsedBackend)) result.LocalBackend = parsedBackend;
                        }
                        else if (string.Equals(key, "LocalIdleMinutes", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedLocalIdle;
                            if (int.TryParse(value, out parsedLocalIdle)) result.LocalIdleMinutes = parsedLocalIdle;
                        }
                        else if (string.Equals(key, "LocalStyle", StringComparison.OrdinalIgnoreCase))
                        {
                            LocalStyleMode parsedStyle = (LocalStyleMode)Enum.Parse(typeof(LocalStyleMode), value, true);
                            if (Enum.IsDefined(typeof(LocalStyleMode), parsedStyle)) result.LocalStyle = parsedStyle;
                        }
                        else if (string.Equals(key, "LivePreview", StringComparison.OrdinalIgnoreCase))
                        {
                            LivePreviewMode parsedPreview = (LivePreviewMode)Enum.Parse(typeof(LivePreviewMode), value, true);
                            if (Enum.IsDefined(typeof(LivePreviewMode), parsedPreview)) result.LivePreview = parsedPreview;
                        }
                        else if (string.Equals(key, "AllowLivePreviewOnBattery", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedBattery;
                            if (TryParseBool(value, out parsedBattery)) result.AllowLivePreviewOnBattery = parsedBattery;
                        }
                        else if (string.Equals(key, "LiveSpeculativeTyping", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedSpeculative;
                            if (TryParseBool(value, out parsedSpeculative)) result.LiveSpeculativeTyping = parsedSpeculative;
                        }
                        else if (string.Equals(key, "RuntimeDirectory", StringComparison.OrdinalIgnoreCase))
                        {
                            result.RuntimeDirectory = CleanDirectory(value);
                        }
                        else if (string.Equals(key, "MeetingsDirectory", StringComparison.OrdinalIgnoreCase))
                        {
                            result.MeetingsDirectory = CleanDirectory(value);
                        }
                        else if (string.Equals(key, "MeetingAudioRetentionDays", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedRetention;
                            if (int.TryParse(value, out parsedRetention)) result.MeetingAudioRetentionDays = parsedRetention;
                        }
                        else if (string.Equals(key, "MeetingSpeakerLabels", StringComparison.OrdinalIgnoreCase))
                        {
                            bool enabled;
                            if (TryParseBool(value, out enabled)) result.MeetingSpeakerLabels = enabled;
                        }
                        else if (string.Equals(key, "MeetingEchoDedup", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedDedup;
                            if (TryParseBool(value, out parsedDedup)) result.MeetingEchoDedup = parsedDedup;
                        }
                        else if (string.Equals(key, "MeetingConsentAcknowledged", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedConsent;
                            if (TryParseBool(value, out parsedConsent)) result.MeetingConsentAcknowledged = parsedConsent;
                        }
                        else if (string.Equals(key, "MeetingCaptureAppOnly", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedAppOnly;
                            if (TryParseBool(value, out parsedAppOnly)) result.MeetingCaptureAppOnly = parsedAppOnly;
                        }
                        else if (string.Equals(key, "MeetingCaptureApp", StringComparison.OrdinalIgnoreCase))
                        {
                            result.MeetingCaptureApp = CleanExeName(value);
                        }
                        else if (string.Equals(key, "MeetingDetection", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedDetection;
                            if (TryParseBool(value, out parsedDetection)) result.MeetingDetection = parsedDetection;
                        }
                        else if (string.Equals(key, "MeetingDetectionOffApps", StringComparison.OrdinalIgnoreCase))
                        {
                            result.MeetingDetectionOffApps = CleanKeyList(value);
                        }
                        else if (string.Equals(key, "SetupCompleted", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedSetup;
                            if (TryParseBool(value, out parsedSetup)) result.SetupCompleted = parsedSetup;
                        }
                        else if (string.Equals(key, "SetupPrompts", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedPrompts;
                            if (int.TryParse(value, out parsedPrompts)) result.SetupPrompts = parsedPrompts;
                        }
                        else if (string.Equals(key, "KeepStats", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedStats;
                            if (TryParseBool(value, out parsedStats)) result.KeepStats = parsedStats;
                        }
                        else if (string.Equals(key, "StatsTypingWpm", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedWpm;
                            if (int.TryParse(value, out parsedWpm)) result.StatsTypingWpm = parsedWpm;
                        }
                        else if (string.Equals(key, "PunctuationMode", StringComparison.OrdinalIgnoreCase))
                        {
                            PunctuationMode parsedPunctuation = (PunctuationMode)Enum.Parse(typeof(PunctuationMode), value, true);
                            if (Enum.IsDefined(typeof(PunctuationMode), parsedPunctuation)) result.PunctuationMode = parsedPunctuation;
                        }
                        else if (string.Equals(key, "TakeBackupPolicy", StringComparison.OrdinalIgnoreCase))
                        {
                            TakeBackupPolicy parsedBackup = (TakeBackupPolicy)Enum.Parse(typeof(TakeBackupPolicy), value, true);
                            if (Enum.IsDefined(typeof(TakeBackupPolicy), parsedBackup)) result.TakeBackupPolicy = parsedBackup;
                        }
                        else if (string.Equals(key, "TakeBackupRetentionDays", StringComparison.OrdinalIgnoreCase))
                        {
                            int parsedRetentionDays;
                            if (int.TryParse(value, out parsedRetentionDays)) result.TakeBackupRetentionDays = parsedRetentionDays;
                        }
                        else if (string.Equals(key, "ClaudeOptIn", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedOptIn;
                            claudeOptInSeen = true;
                            if (TryParseBool(value, out parsedOptIn)) result.ClaudeOptIn = parsedOptIn;
                        }
                        else if (string.Equals(key, "LocalSwitchNotice", StringComparison.OrdinalIgnoreCase))
                        {
                            bool parsedNotice;
                            if (TryParseBool(value, out parsedNotice)) result.LocalSwitchNotice = parsedNotice;
                        }
                    }
                    catch
                    {
                    }
                }
                // Claude is opt-in only. Claude or Auto without an explicit opt-in becomes Local. A file
                // from before 0.3 (no ClaudeOptIn key) that was on Claude or Auto, including by default,
                // also asks the tray for a one-time notice explaining the switch.
                if (result.Transcriber != TranscriberMode.Local && !result.ClaudeOptIn)
                {
                    if (!claudeOptInSeen) result.LocalSwitchNotice = true;
                    result.Transcriber = TranscriberMode.Local;
                }
                // One-time move to the 0.2 default: older Murmur always saved PasteInto=CurrentWindow, so a
                // file without the 0.2 marker moves to "paste where I started". Once saved with the marker,
                // the user's explicit choice (including CurrentWindow) is kept. An explicit
                // ReturnToPreviousWindow key in the file is always preserved.
                if (!pasteTargetChosen && result.PasteInto == PasteDestination.CurrentWindow)
                {
                    result.PasteInto = PasteDestination.OriginalWindow;
                    if (!returnToPreviousSet) result.ReturnToPreviousWindow = true;
                }
                // A pre-preset file with an explicit model pick keeps using that model.
                if (!localModelModeSeen && !string.IsNullOrEmpty(result.LocalModelId))
                    result.LocalModelMode = LocalModelMode.Specific;
                // DictationShortcut wins over the legacy Hotkey key wherever either appears.
                if (dictation != null) result.DictationShortcut = dictation;
                result.IdleUnloadMinutes = Clamp(result.IdleUnloadMinutes, 1, 240);
                result.HistoryLimit = Clamp(result.HistoryLimit, 1, 200);
                result.LocalIdleMinutes = Clamp(result.LocalIdleMinutes, 1, 240);
                result.MeetingAudioRetentionDays = Clamp(result.MeetingAudioRetentionDays, 0, 3650);
                result.SetupPrompts = Clamp(result.SetupPrompts, 0, 9);
                result.StatsTypingWpm = Clamp(result.StatsTypingWpm, 10, 200);
                result.TakeBackupRetentionDays = Clamp(result.TakeBackupRetentionDays, 1, 30);
                result.NormalizeShortcuts();
                return result;
            }
            catch (FileNotFoundException) { return result; }
            catch (DirectoryNotFoundException) { return result; }
            catch
            {
                return new AppSettings { Engine = EngineMode.AlwaysReady, IdleUnloadMinutes = 15, ShortcutMode = ShortcutMode.Toggle, SetupCompleted = true };
            }
        }

        public void Save(string path)
        {
            IdleUnloadMinutes = Clamp(IdleUnloadMinutes, 1, 240);
            HistoryLimit = Clamp(HistoryLimit, 1, 200);
            LocalIdleMinutes = Clamp(LocalIdleMinutes, 1, 240);
            MeetingAudioRetentionDays = Clamp(MeetingAudioRetentionDays, 0, 3650);
            SetupPrompts = Clamp(SetupPrompts, 0, 9);
            StatsTypingWpm = Clamp(StatsTypingWpm, 10, 200);
            TakeBackupRetentionDays = Clamp(TakeBackupRetentionDays, 1, 30);
            NormalizeShortcuts();
            List<string> lines = new List<string>();
            HotkeyChoice preset;
            // Older releases read only Hotkey; keep it for presets so a downgrade keeps the shortcut.
            if (ShortcutBinding.TryGetChoice(DictationShortcut, out preset)) lines.Add("Hotkey=" + preset.ToString());
            lines.Add("DictationShortcut=" + DictationShortcut.ToString());
            lines.Add("ShortcutMode=" + ShortcutMode.ToString());
            lines.Add("HoldThresholdMs=" + HoldThresholdMs.ToString());
            lines.Add("PasteLastShortcut=" + PasteLastShortcut.ToString());
            lines.Add("MeetingShortcut=" + MeetingShortcut.ToString());
            lines.Add("MouseTrigger=" + MouseTrigger.ToString());
            lines.Add("Engine=" + Engine.ToString());
            lines.Add("IdleUnloadMinutes=" + IdleUnloadMinutes.ToString());
            lines.Add("Placement=" + Placement.ToString());
            lines.Add("PillAlerts=" + PillAlerts.ToString());
            lines.Add("KeepHistory=" + KeepHistory.ToString());
            lines.Add("HistoryLimit=" + HistoryLimit.ToString());
            lines.Add("AutoPaste=" + AutoPaste.ToString());
            lines.Add("PasteInto=" + PasteInto.ToString());
            lines.Add("PasteTargetChosen=True");
            lines.Add("ReturnToPreviousWindow=" + ReturnToPreviousWindow.ToString());
            lines.Add("RestoreMinimizedTarget=" + RestoreMinimizedTarget.ToString());
            lines.Add("EscapeCancels=" + EscapeCancels.ToString());
            lines.Add("PrivateClipboard=" + PrivateClipboard.ToString());
            lines.Add("RestoreClipboardAfterPaste=" + RestoreClipboardAfterPaste.ToString());
            lines.Add("SendEnterAfterPaste=" + SendEnterAfterPaste.ToString());
            ModelsDirectory = CleanDirectory(ModelsDirectory);
            lines.Add("ModelsDirectory=" + (ModelsDirectory ?? ""));
            lines.Add("Transcriber=" + Transcriber.ToString());
            lines.Add("ClaudeOptIn=" + ClaudeOptIn.ToString());
            lines.Add("LocalSwitchNotice=" + LocalSwitchNotice.ToString());
            LocalModelId = CleanModelId(LocalModelId);
            lines.Add("LocalModelId=" + (LocalModelId ?? ""));
            lines.Add("LocalModelMode=" + LocalModelMode.ToString());
            lines.Add("AdaptiveMicDsp=" + AdaptiveMicDsp.ToString());
            lines.Add("CaretAwareInsertion=" + CaretAwareInsertion.ToString());
            lines.Add("ContextVocabulary=" + ContextVocabulary.ToString());
            lines.Add("AutoLearnCorrections=" + AutoLearnCorrections.ToString());
            lines.Add("LocalBackend=" + LocalBackend.ToString());
            lines.Add("LocalIdleMinutes=" + LocalIdleMinutes.ToString());
            lines.Add("LocalStyle=" + LocalStyle.ToString());
            lines.Add("LivePreview=" + LivePreview.ToString());
            lines.Add("AllowLivePreviewOnBattery=" + AllowLivePreviewOnBattery.ToString());
            lines.Add("LiveSpeculativeTyping=" + LiveSpeculativeTyping.ToString());
            RuntimeDirectory = CleanDirectory(RuntimeDirectory);
            lines.Add("RuntimeDirectory=" + (RuntimeDirectory ?? ""));
            MeetingsDirectory = CleanDirectory(MeetingsDirectory);
            lines.Add("MeetingsDirectory=" + (MeetingsDirectory ?? ""));
            lines.Add("MeetingAudioRetentionDays=" + MeetingAudioRetentionDays.ToString());
            lines.Add("MeetingEchoDedup=" + MeetingEchoDedup.ToString());
            lines.Add("MeetingSpeakerLabels=" + MeetingSpeakerLabels.ToString());
            lines.Add("MeetingConsentAcknowledged=" + MeetingConsentAcknowledged.ToString());
            MeetingCaptureApp = CleanExeName(MeetingCaptureApp);
            lines.Add("MeetingCaptureAppOnly=" + MeetingCaptureAppOnly.ToString());
            lines.Add("MeetingCaptureApp=" + MeetingCaptureApp);
            lines.Add("MeetingDetection=" + MeetingDetection.ToString());
            MeetingDetectionOffApps = CleanKeyList(MeetingDetectionOffApps);
            lines.Add("MeetingDetectionOffApps=" + MeetingDetectionOffApps);
            lines.Add("SetupCompleted=" + SetupCompleted.ToString());
            lines.Add("SetupPrompts=" + SetupPrompts.ToString());
            lines.Add("KeepStats=" + KeepStats.ToString());
            lines.Add("StatsTypingWpm=" + StatsTypingWpm.ToString());
            lines.Add("PunctuationMode=" + PunctuationMode.ToString());
            lines.Add("TakeBackupPolicy=" + TakeBackupPolicy.ToString());
            lines.Add("TakeBackupRetentionDays=" + TakeBackupRetentionDays.ToString());
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            string temp = path + ".tmp";
            File.WriteAllLines(temp, lines.ToArray(), new UTF8Encoding(false));
            try
            {
                AtomicFile.ReplaceWithRetry(temp, path);
            }
            catch
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        // Invalid or duplicate bindings fall back to their defaults; an extra action whose
        // default also collides is turned off. Dictation always wins a collision.
        public void NormalizeShortcuts()
        {
            HoldThresholdMs = Clamp(HoldThresholdMs, 100, 1000);
            if (DictationShortcut == null || !DictationShortcut.IsValidFor(true)) DictationShortcut = DefaultDictation;
            PasteLastShortcut = Resolve(PasteLastShortcut, DefaultPasteLast, DictationShortcut, null);
            MeetingShortcut = Resolve(MeetingShortcut, DefaultMeeting, DictationShortcut, PasteLastShortcut);
        }

        private static ShortcutBinding Resolve(ShortcutBinding wanted, ShortcutBinding fallback, ShortcutBinding taken1, ShortcutBinding taken2)
        {
            if (wanted != null && wanted.IsEmpty) return wanted; // "None" turns the action off
            if (Usable(wanted, taken1, taken2)) return wanted;
            if (Usable(fallback, taken1, taken2)) return fallback;
            return ShortcutBinding.None;
        }

        private static bool Usable(ShortcutBinding binding, ShortcutBinding taken1, ShortcutBinding taken2)
        {
            return binding != null && binding.IsValidFor(false)
                && !ShortcutBinding.Conflicts(binding, taken1) && !ShortcutBinding.Conflicts(binding, taken2);
        }

        // One absolute directory path, or null for the default. Relative or multi-line values are ignored.
        private static string CleanDirectory(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string trimmed = value.Trim();
            if (trimmed.IndexOf('\n') >= 0 || trimmed.IndexOf('\r') >= 0) return null;
            try
            {
                string root = Path.IsPathRooted(trimmed) ? Path.GetPathRoot(trimmed) : "";
                return root.Length > 1 && (root.EndsWith("\\") || root.StartsWith("\\\\")) ? trimmed : null;
            }
            catch (ArgumentException) { return null; }
        }

        // A bare executable file name (Zoom.exe), or "" when absent or invalid.
        private static string CleanExeName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string trimmed = value.Trim();
            if (trimmed.Length <= 4 || trimmed.Length > 260 || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "";
            return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed : "";
        }

        // A model id is a file name without extension; anything else means "recommended".
        private static string CleanModelId(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string trimmed = value.Trim();
            if (trimmed.Length > 128 || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed.StartsWith(".")) return null;
            return trimmed;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min)
            {
                return min;
            }
            if (value > max)
            {
                return max;
            }
            return value;
        }

        // Lower-case comma list of simple keys ([a-z0-9-]); anything else is dropped.
        private static string CleanKeyList(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            List<string> keys = new List<string>();
            foreach (string part in value.Split(new char[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string key = part.Trim().ToLowerInvariant();
                bool simple = key.Length > 0 && key.Length <= 32;
                for (int i = 0; simple && i < key.Length; i++)
                    simple = (key[i] >= 'a' && key[i] <= 'z') || (key[i] >= '0' && key[i] <= '9') || key[i] == '-';
                if (simple && !keys.Contains(key)) keys.Add(key);
            }
            return string.Join(",", keys.ToArray());
        }

        private static bool TryParseBool(string value, out bool result)
        {
            result = false;
            if (value == null)
            {
                return false;
            }
            string v = value.Trim().ToUpperInvariant();
            if (v == "TRUE" || v == "1" || v == "YES" || v == "ON")
            {
                result = true;
                return true;
            }
            if (v == "FALSE" || v == "0" || v == "NO" || v == "OFF")
            {
                result = false;
                return true;
            }
            return false;
        }
    }
}
