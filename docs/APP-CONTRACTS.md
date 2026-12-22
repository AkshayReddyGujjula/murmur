# Murmur tray app: module contracts

The live gate proved the backend: an owned Claude Code CLI child in a ConPTY, hold
mode driven by repeated spaces every 50 ms, `listening…` on screen while recording,
finalized text left unsent in the composer, and Ctrl+G (`\x07`) handing the composer
to `VISUAL` = `Murmur.exe --export-prompt <file>`, which copies it to `handoff.txt`.

The tray app (`build\Murmur.exe`, WinForms `winexe`) wires four modules. Each module is
owned by one worker and lives in its own folder. **No module may reference another
App module's types** (Program.cs, written by the orchestrator, wires them together).
They may use the existing backend files listed per module.

All code: C# 5 (no `?.`, no `$""`, no `nameof`, no expression-bodied members, no
`out var`), .NET Framework 4.8, x64, no packages, compiled with `/warnaserror+`.
References available: System.Windows.Forms, System.Drawing, System.Security.
Tests are console programs `namespace Murmur.Tests.App`, `static class <Group>Tests`,
`public static int Main()` returning 0 on pass and 1 on fail, printing `PASS:`/`FAIL:`
like `tests/ControlTests.cs`. Run one group with `node scripts/build.mjs test-group <Group>`.
Tests must be offline: no Claude process, no microphone, no clipboard, no registry
writes, no global hotkey registration, no visible windows. Tests run with cwd = repo
root, and TEMP points to `.test-output/tmp`.

Never log or persist transcript text except in `TranscriptHistory` (encrypted).

## Engine (`src/App/Engine/`, namespace `Murmur.App.Engine`)

May use: `Murmur.Transport.OwnedTerminal`, `Murmur.Probe.TerminalScreen`,
`Murmur.Probe.IsolatedProfile`, `Murmur.Handoff.PromptHandoff` (all already exist; do
not modify them). Test file: `tests/App/EngineTests.cs`. Fixtures in `tests/App/fixtures/`
(`ready.txt`, `ready-plain.txt`, `listening.txt`, `finalized.txt`, real snapshots; blank
lines may appear anywhere, and lines may have trailing spaces).

```csharp
public enum ScreenKind { Unknown, Ready, Listening, NeedsSignIn, NeedsSetup }
public sealed class ScreenReading {
    public ScreenKind Kind;      // Listening if any line contains "listening…" (U+2026) or "listening...";
                                 // NeedsSignIn if text mentions "/login", "Not logged in", "Invalid API key" or "Please run";
                                 // NeedsSetup if a trust/theme/security choice prompt is shown (e.g. "Do you trust",
                                 //   "Yes, proceed", "Choose the text style", "Press Enter to continue");
                                 // Ready if a composer (line starting with U+276F "❯") sits between two rule lines
                                 //   made of U+2500 "─"; otherwise Unknown.
    public bool HasComposer;
    public string ComposerText;  // composer content: text after "❯" on the prompt line plus following
                                 // continuation lines up to the next rule line, each trimmed, joined by
                                 // single spaces, then trimmed. The recording cursor glyph "▁" (U+2581)
                                 // alone counts as empty. Never null ("" when empty).
}
public static class ScreenParser { public static ScreenReading Read(string snapshot); }

public interface ITerminalHost : IDisposable {   // adapter over OwnedTerminal; fakes in tests
    event Action<string> Output; event Action<string> Closed;
    void Start(string executable, string[] arguments, string workingDirectory, IDictionary<string,string> environment);
    bool TryWrite(string text);
}
public sealed class OwnedTerminalHost : ITerminalHost { /* wraps OwnedTerminal */ }

public interface IEngineSession : IDisposable {  // one owned profile session; fake in tests
    string Workspace { get; }  string ExportPath { get; }  string[] Arguments { get; }
    IDictionary<string,string> Environment { get; }  // must include MURMUR_CLEAR_PROMPT=1
}
public sealed class ProfileSession : IEngineSession { /* wraps new IsolatedProfile(); Dispose -> CleanupKnownFiles */ }

public enum EngineState { Stopped, Starting, Ready, Recording, Finalizing, Faulted }
public sealed class EngineOptions {
    public string ClaudePath;                         // absolute claude.exe
    public int ReadyTimeoutMs = 45000, ListenTimeoutMs = 8000, FinalizeTimeoutMs = 90000,
               ExportTimeoutMs = 15000, StableMs = 700, NoSpeechMs = 5000,
               PollMs = 100, CompletionPollMs = 50, HoldRepeatMs = 50;
}
public sealed class DictationEngine : IDisposable {
    public DictationEngine(EngineOptions options, Func<ITerminalHost> terminals, Func<IEngineSession> sessions);
    public EngineState State { get; }
    public event Action<EngineState> StateChanged;    // raised on the engine thread; UI marshals
    public event Action<string> TranscriptReady;      // final exported text, Trim()'d, non-empty
    public event Action<string> Failed;               // short user-facing message, never transcript text
    public event Action<string> Diagnostic;           // log lines, never transcript text
    public void Warm();         // start the child in the background if Stopped/Faulted
    public void BeginTake();    // start child if needed; once Ready begin hold -> Recording when "listening" seen
    public void EndTake();      // release hold, finalize, export, raise TranscriptReady, return to Ready
    public void CancelTake();   // stop hold, discard any finalized text (export + ignore), return to Ready
    public void Unload();       // dispose child/session, State = Stopped
    public void Dispose();
}
```

Behaviour (single engine thread + message inbox; public methods only post messages and
never block; all timers post into the inbox):

1. **Start:** create session and terminal, feed `Output` into a `TerminalScreen(OwnedTerminal.TerminalColumns, OwnedTerminal.TerminalRows)`
   (reply callback writes back to the terminal), poll `ScreenParser.Read(screen.Snapshot())`
   every `PollMs`. Ready when Kind==Ready. NeedsSignIn -> Failed("Sign in needed — open the
   tray menu and choose Account, then Sign in to Claude"), Faulted. NeedsSetup -> Failed("Claude needs one-time setup —
   choose Sign in from the tray menu"), Faulted. Timeout -> Failed("Claude did not start"), Faulted.
   Never send Enter or any other key during startup.
2. **BeginTake** while Ready: if ComposerText is non-empty, first discard it (export, ignore).
   Then write `" "` every `HoldRepeatMs` and wait for Kind==Listening -> Recording. If not seen
   in `ListenTimeoutMs`: stop spaces, Failed("Microphone did not start"), discard, back to Ready.
   BeginTake during Starting: remember the request and begin when Ready (raise Starting state).
3. **EndTake** while Recording: stop spaces -> Finalizing. Poll at `min(PollMs, CompletionPollMs)`: finalized when not Listening
   and ComposerText non-empty and unchanged for `StableMs`. A positively identified empty
   composer and not Listening for `NoSpeechMs` -> Failed("No speech detected"), Ready.
   Missing-composer redraws preserve text stability; continuous absence is bounded by
   `ScreenUnavailableTimeoutMs` (10 s), with a distinct failure and owned-session recycle.
   Overall `FinalizeTimeoutMs` remains the bound while the provider is still Listening.
   EndTake while Starting (take requested but not yet recording) == CancelTake.
4. **Export:** delete a stale `ExportPath`, write `"\x07"`, wait for `ExportPath` (poll every
   `min(PollMs, CompletionPollMs)` for transcripts, `PollMs` for discards, bounded by
   `ExportTimeoutMs`), read it strictly as UTF-8 (strip BOM, max 1 MiB, retry briefly
   if the file is still being written), delete it. Non-empty after Trim -> TranscriptReady.
   Then the composer should read empty (the export command clears the prompt file); if it is
   still non-empty after 3 s, recycle the child (dispose, restart via Warm) so the next take is clean.
5. **Closed** from the terminal at any time: dispose, State Faulted (or Stopped when Unload
   requested); an active take raises Failed("Claude closed unexpectedly"). Next Warm/BeginTake restarts.
6. Dispose/Unload: stop timers, dispose terminal then session. Never kill processes other than
   via disposing the owned terminal.

Tests must cover ScreenParser on all fixtures plus synthetic variants (sign-in, setup,
multiline composer, cursor glyph, blank lines), and the full state machine with fake
terminal/session using small timeouts (ready, listen confirm, finalize, export via a fake
that writes the export file when it receives `\x07`, no-speech, listen timeout, cancel, closed
mid-take, begin during Starting, recycle when composer not cleared).

## Core (`src/App/Core/`, namespace `Murmur.App.Core`)

Test file: `tests/App/CoreTests.cs`. Everything takes explicit directories/paths so
tests use `.test-output/tmp`.

```csharp
public enum HotkeyChoice { CtrlSpace, CtrlShiftSpace, CtrlAltSpace, AltShiftSpace }
public enum EngineMode { AlwaysReady, UnloadWhenIdle, OnDemand }
public enum OverlayPlacement { BottomCenter, TopCenter }
public sealed class AppSettings {
    public ShortcutBinding DictationShortcut = Ctrl+Space;   // INI: DictationShortcut=RCtrl
    public HotkeyChoice Hotkey { get; set; }    // legacy preset view of DictationShortcut (non-presets read CtrlSpace)
    public ShortcutMode ShortcutMode = ShortcutMode.Hybrid;  // existing INI without the key: Toggle
    public int HoldThresholdMs = 300;           // clamp 100..1000
    public ShortcutBinding PasteLastShortcut = Ctrl+Alt+V;  // "None" turns it off
    public ShortcutBinding MeetingShortcut = Ctrl+Alt+M;    // Phase 7: starts/stops local meeting recording
    public MouseTrigger MouseTrigger = MouseTrigger.None;   // None | XButton1 | XButton2
    public void NormalizeShortcuts();           // invalid/duplicate bindings -> defaults (see Input)
    public EngineMode Engine = EngineMode.UnloadWhenIdle;
    public int IdleUnloadMinutes = 60;          // clamp 1..240
    public OverlayPlacement Placement = OverlayPlacement.BottomCenter;
    public bool PillAlerts = true;              // Settings > General > Show alerts on the recording pill (read live)
    public bool KeepHistory = true;
    public int HistoryLimit = 25;               // clamp 1..200
    public bool AutoPaste = false;
    public PasteDestination PasteInto = OriginalWindow;  // OriginalWindow | CurrentWindow | CopyOnly; one-time PasteTargetChosen migration moves pre-0.2 CurrentWindow files to OriginalWindow (explicit ReturnToPreviousWindow preserved)
    public bool ReturnToPreviousWindow = true;  // Settings > Paste > Return me to the window I was in
    public bool RestoreMinimizedTarget = false; // Settings > Paste > Also switch back to a minimized window
    public bool EscapeCancels = true;
    public bool PrivateClipboard = true;        // tray: Keep transcripts out of clipboard history
    public bool SendEnterAfterPaste = false;    // Settings > Paste > Press Enter after pasting
    public string ModelsDirectory = null;       // absolute folder; null = <data>\models (Settings > Models)
    public TranscriberMode Transcriber = Local; // Local | Claude | Auto; Claude and Auto take effect only with ClaudeOptIn (Load moves them to Local otherwise)
    public bool ClaudeOptIn = false;            // the user accepted the Claude terms warning (Settings > Engine or setup); never set by default
    public bool LocalSwitchNotice = false;      // a pre-0.3 file on Claude/Auto (incl. the old Auto default) was moved to Local; the tray shows a one-time notice and clears it
    public string LocalModelId = null;          // .gguf file name without extension; Specific preset only (pre-preset files with an id load as Specific)
    public LocalModelMode LocalModelMode = Auto; // Auto | Fastest | BestQuality | Specific
    public LocalBackendMode LocalBackend = Auto;// Auto | Vulkan | Cpu
    public int LocalIdleMinutes = 5;            // clamp 1..240; the local worker exits after this long idle
    public LocalStyleMode LocalStyle = Clean;   // Clean | Verbatim; TextRules.Verbatim forces Verbatim
    public bool AdaptiveMicDsp = true;          // whisper-lift HPF/AGC/limiter + SNR multi-channel downmix
    public bool CaretAwareInsertion = true;     // caret-aware spacing/capitalization from the take-start UIA tail
    public bool ContextVocabulary = true;       // ephemeral title/caret terms merged into the take vocabulary
    public bool AutoLearnCorrections = true;    // offer saving repeated post-dictation word corrections
    public PunctuationMode PunctuationMode = FewerBreaks; // Balanced | FewerBreaks | Minimal
    public TakeBackupPolicy TakeBackupPolicy = ArchiveAll; // Off | FailuresOnly | ArchiveAll
    public int TakeBackupRetentionDays = 3;     // clamp 1..30; rolling archive of local dictation backups
    public LivePreviewMode LivePreview = CaptionPill; // Off | CaptionPill | TypeLive | Both (offline mode only)
    public bool AllowLivePreviewOnBattery = false; // legacy INI-only key; parsed/saved, no runtime throttling
    public bool LiveSpeculativeTyping = true;   // type tentative words live and refine in place (TypeLive/Both)
    public string RuntimeDirectory = null;      // absolute folder; null = <models root>\runtime\transcribe-cpp-0.6.0
    public string MeetingsDirectory = null;     // absolute folder; null = %USERPROFILE%\Documents\Murmur Meetings
    public int MeetingAudioRetentionDays = 7;   // clamp 0..3650; 0 = keep forever; deletes WAVs only
    public bool MeetingEchoDedup = true;        // text-level speaker bleed filter for You vs Them
    public bool MeetingSpeakerLabels = false;  // optional post-meeting labels for Them
    public bool MeetingConsentAcknowledged = false; // one-time consent dialog before first recording
    public bool SetupCompleted = false;         // first-run setup finished; existing INI without the key: true
    public int SetupPrompts = 0;                // automatic setup offers so far; clamp 0..9
    public static AppSettings Load(string path);   // missing file uses new defaults; existing files use legacy fallbacks
    public void Save(string path);                 // key=value lines, atomic (temp + replace)
}
public sealed class TextRules {
    public bool Verbatim = false;
    public bool RemoveFillers = true;
    public bool UseVoiceCommands = false;      // the one switch for VoiceCommands and FixSelfCorrections; missing in JSON = off
    public bool FixSelfCorrections = true;     // counts only with UseVoiceCommands
    public bool FuzzyVocabulary = true;
    public bool FormatTechnicalText = true;
    public PunctuationMode PunctuationMode = Balanced; // missing in JSON defaults to Balanced
    public static bool IsCommonEnglishWord(string word);
    public List<VoiceCommandRule> VoiceCommands;  // always the four built-ins (missing ones = defaults)
    public static TextRules Load(string path, AppLog log = null); // missing or corrupt file uses defaults
    public void Save(string path);                // bounded JSON, atomic replacement
}
public sealed class SnippetRule { public string Trigger, Text; public bool Enabled = true; public bool Anywhere; }
public enum VoiceCommand { NewLine, NewParagraph, ScratchThat, PressEnter }
public sealed class VoiceCommandRule {             // JSON: {"Command":"NewLine","Phrases":["new line","newline"],"Enabled":true}
    public VoiceCommand Command; public string[] Phrases; public bool Enabled = true;
    public static string[] DefaultPhrases(VoiceCommand c); // new line|newline · new paragraph · scratch that · press enter|send
    public static List<VoiceCommandRule> CreateDefaults();
}
public static class VocabularyTeaching {           // Teach a word, Add word, History > Add to vocabulary
    public static string NormalizeHeard(string heard);     // lowercase, one space, no outer punctuation, , ; -> space
    public static bool SameAsTerm(string term, string heard); // equal apart from case and punctuation
    public static List<string> Variants(string term, IEnumerable<string> heard); // normalised, de-duplicated, minus the term
    public static string AddSoundsLike(TextRules rules, string term, IEnumerable<string> heard); // error or null; merges by term
    public static VocabularyMergeResult MergeVocabularyAliases(TextRules rules, string term, IEnumerable<string> aliases); // case-insensitive dedupe, AtCap flag, spelling-only create
    public static string AddToFile(string path, string term, IEnumerable<string> heard);         // never overwrites an unreadable file
}
public enum TextRulesReadStatus { Loaded, Missing, Invalid, Busy }
public static class TextRulesReader {              // the tray's reload path
    // FileShare.ReadWrite|Delete read. Missing -> defaults; invalid JSON -> defaults + log;
    // IO/sharing failure, or half-written JSON while another process holds the file for
    // writing -> Busy (rules = null): keep the last good pipeline and retry next take.
    public static TextRulesReadStatus Read(string path, AppLog log, out TextRules rules);
}
public sealed class TextPipeline {
    public TextPipeline(TextRules rules);         // snapshots replacements, vocabulary, snippets and voice commands
    public void SetPunctuationMode(PunctuationMode mode);
    public static string ApplyPunctuation(string text, PunctuationMode mode); // protected-span-aware
    public static bool IsCommonEnglishWord(string word);
    public string Apply(string transcript);       // pure, thread-safe
    public string Apply(string transcript, out bool pressEnter); // pressEnter: the take ended with a press-Enter command
    public string Apply(string transcript, out bool pressEnter, out bool hasLineBreakCommand);
                                                  // hasLineBreakCommand: the take held a new-line/new-paragraph command
}
public sealed class HistoryEntry { public DateTime TimeUtc; public string Text; }
public sealed class TranscriptHistory {
    public TranscriptHistory(string path, int limit);
    public IList<HistoryEntry> Items { get; }     // newest first, read-only copy
    public int Limit { get; set; }                // trims
    public void Add(string text);                 // ignores empty; persists
    public void Clear();                          // deletes file and its ".tmp" sibling; delete retried 5 x 40 ms, then truncated empty if still held
    public bool Remove(long ticks);               // entries at exactly this UTC time; persists
    // File is DPAPI (ProtectedData, CurrentUser, fixed entropy) encrypted. Corrupt -> empty, no throw.
}
public sealed class AppLog {
    public AppLog(string path);                   // roll to <name>.old.log beyond 512 KiB
    public void Info(string message); public void Error(string message, Exception error);
    // thread-safe, never throws, timestamp + level per line, single-line messages
}
public static class ClipboardWriter {                  // STA caller, retries (10 x 60 ms)
    public static readonly ReadOnlyCollection<string> PrivacyFormats; // ExcludeClipboardContentFromMonitorProcessing, CanIncludeInClipboardHistory, CanUploadToCloudClipboard
    public const string MarkerFormat = "Murmur.TranscriptId";        // 16-byte GUID per write
    public static bool TrySetText(string text, out string error);                        // private
    public static bool TrySetText(string text, bool privateClipboard, out string error);
    public static bool TrySetText(string text, bool privateClipboard, out Guid marker, out string error);
    public static DataObject BuildDataObject(string text, bool privateClipboard);       // pure: Unicode text (+ DWORD 0 privacy formats)
    public static DataObject BuildDataObject(string text, bool privateClipboard, Guid marker); // + marker unless Guid.Empty
    public static bool HasMarker(Guid marker);    // clipboard still holds that write; unopenable clipboard = false
}
public static class DesktopGuard {                 // src/App/Core/DesktopGuard.cs
    public static bool IsDefaultInputDesktop();   // input desktop is the "Default" desktop; false when unconfirmable (lock screen/UAC secure desktop, disconnected session)
}
public sealed class GlobalHotkeys : IDisposable {  // message-only NativeWindow; fallback when the hook fails
    public event Action Pressed; public event Action CancelPressed; public event Action PasteLastPressed;
    public bool Register(HotkeyChoice choice);     // RegisterHotKey + MOD_NOREPEAT; false if taken
    public bool Register(ShortcutBinding binding);         // false for modifier-only bindings
    public bool RegisterPasteLast(ShortcutBinding binding);
    public bool SetCancelActive(bool active);      // registers/unregisters plain Escape; false on failure
    public static void Describe(HotkeyChoice choice, out uint modifiers, out uint key); // pure, testable
    public static string Label(HotkeyChoice choice);   // "Ctrl+Space"
}
public static class Autostart {                    // HKCU\Software\Microsoft\Windows\CurrentVersion\Run, value "Murmur"
    public static bool IsEnabled(); public static void Set(bool enabled, string exePath);
    public static string CommandFor(string exePath); // pure: quoted path plus --background
}
public sealed class TakeTarget { IntPtr Window; uint ProcessId; long ProcessStart; IntPtr Focus; } // remembered at take start
public enum TargetChoice { Paste, Restore, CopyOnly }
public interface IWindowApi { Foreground, Exists, ProcessOf, ProcessStart, FocusOf, IsHung, IsMinimized, Unminimize, Activate, Wait }
public static class TargetRestore {                // src/App/Core/TargetRestore.cs
    public static readonly IWindowApi Native;      // Win32; tests inject a fake desktop
    public static TakeTarget Capture(IWindowApi api, IntPtr window);   // never throws, unknowns stay 0
    public static TargetChoice Choose(PasteDestination d, TakeTarget origin, IntPtr foreground, out IntPtr window); // pure; origin null = Paste last
    public static TargetChoice Choose(PasteDestination d, TakeTarget origin, IntPtr foreground, IntPtr currentFocus, out IntPtr window); // pure; same window + different focused control is a switch
    public static bool Validate(IWindowApi api, TakeTarget t, bool allowMinimized, out string error);   // read-only
    public static bool TryActivate(IWindowApi api, TakeTarget t, bool allowMinimized, out string error); // Validate + bounded activation
    public static bool TrySwitchBack(IWindowApi api, TakeTarget t, bool allowMinimized, PasteChord chord,
        Func<IntPtr, PasteDecision> decide, out bool password, out string error);  // TryActivate + guards again
    public static bool TryReturn(IWindowApi api, TakeTarget previous, IntPtr restored, out string error);
}
public static class PasteDestinations { Labels; At(int); IndexOf(PasteDestination); } // Settings/setup choice order
public enum PasteChord { CtrlV, CtrlShiftV, ShiftInsert }
public enum PasteRoute { Inject, ClipboardOnlyElevated, ClipboardOnlyUnknown, RefusePassword }
public static class AutoPaste {                    // SendInput, only when user enabled
    public const int InjectedTag = 0x4D524D52;     // dwExtraInfo on every injected key ('MRMR')
    public static PasteTargetInfo Inspect(IntPtr window);       // read-only Win32, never throws, unknowns stay null/-1
    public static PasteDecision Decide(PasteTargetInfo info);   // pure: password > elevated > unknown integrity (HasWindow) > inject; chord; IsTerminal
    public static PasteChord ChordFor(string process, string windowClass);   // pure
    public static string FlattenForTerminal(string text);       // pure: each run of line breaks plus adjacent spaces/tabs -> one space
    public static bool TargetIsMoreTrusted(int target, int own);// pure: false when either level is unknown
    public static bool IsPasswordEdit(string windowClass, long style);       // pure: ES_PASSWORD on edit classes only
    public static ushort[] PlanModifierRelease(Func<int, bool> isKeyDown);   // pure: sided Shift/Ctrl/Alt/Win
    public static KeyStroke[] BuildPasteStrokes(ushort[] release, PasteChord chord); // pure
    public static bool TrySendPaste(AutoPasteTarget target, PasteChord chord, bool releaseHeldModifiers, out string error);
    public static bool TrySendEnter(AutoPasteTarget target, IntPtr pastedFocus, out string error);
    public static bool EnterAllowed(IntPtr pastedFocus, IntPtr currentFocus, bool password, out string error); // pure
    public static IntPtr FocusOf(IntPtr window);                // focused control of the window's GUI thread, or zero
    public static bool TrySendToTarget(AutoPasteTarget target, out string error);    // Ctrl+V, waits for keys
    public static bool TrySendCtrlV(out string error);          // guarded Ctrl+V into the current foreground window
    public static void SendCtrlV();
}
```

Atomic temp-plus-replace writes in Core (`AppSettings.Save`, `TextRules.Save`, `TranscriptHistory`
persistence, `UsageStats`, self-install) swap the file with `AtomicFile.ReplaceWithRetry`: ten attempts
over about 800 ms on `IOException`/`UnauthorizedAccessException` (antivirus briefly locks just-written
files), rechecking whether the destination exists on every attempt. Audio backup sidecars, Meetings
(`JsonUtil.WriteAtomicUtf8`), the model store/bench store and Files outputs duplicate the same delays.

### Transcript delivery

Test file: `tests/App/DeliveryTests.cs` (group `Delivery`, compiles `src/App/Core`). The default tests
render the clipboard data object in-process. Set `MURMUR_TEST_LIVE_CLIPBOARD=1` and run the group
in a disposable Windows test session to exercise the real clipboard on an STA thread. Those fixtures
replace that session's clipboard. Neither test mode sends input.

- **Clipboard privacy.** `ClipboardWriter` uses the flushed WinForms data object for ordinary copies
  and a native clipboard write for capture-and-paste. With `PrivateClipboard`, both publish the three
  registered formats as GMEM_MOVEABLE HGLOBALs holding a DWORD 0. Windows then keeps the transcript
  out of Win+V history, cloud clipboard sync and clipboard monitors. Recent-menu copies use the same setting.
- **Destination checks before copying (auto paste on).** Murmur picks the target window
  (`PasteInto`), inspects it, and refuses a focused password field before writing the clipboard:
  "Not pasted into a password field". Detection checks classic `ES_PASSWORD` edits (Edit, RichEdit,
  WinForms edit classes) and, when the target is the foreground window, COM UI Automation
  (`CUIAutomation.GetFocusedElement` → `CurrentIsPassword` via direct `UIAutomationCore` interop on a
  lazy background MTA worker bounded by a 150 ms timeout, covering browsers, Electron, WPF and UWP
  without loading managed `System.Windows.Automation` assemblies). Tail/caret reads use a separate
  identity-verified UIA text-pattern MTA worker (60 ms bound, 512-char cap; password controls surface no
  text). The take still goes to Recent.
  The check is repeated just before injection (and before Enter-after-paste); when paste is skipped
  because of a password field, tray notices never tell the user to press Ctrl+V. With auto paste off
  the destination is unknown and the transcript is always copied.
- **If I switch windows while Murmur is finishing** (`PasteInto`, Settings > Paste and setup). At take
  start Murmur remembers the foreground window, its process ID and process start time, and the focused
  control (`GetGUIThreadInfo`); the caret is not recorded. At delivery, if the foreground is still that
  window and the focused control is unchanged (or was unknown at start), delivery is unchanged. Moving
  to another window OR to another focused control inside the same window counts as a switch: *Paste
  where I started* (`OriginalWindow`, the default for new installs and files without the key) switches
  back (restoring `origin.Focus`, or falling back to copy-only); *Paste where I am now* (`CurrentWindow`)
  pastes into the current window/control; *Just copy* (`CopyOnly`) copies with "Copied - press Ctrl+V to
  paste". A one-time `PasteTargetChosen=True` migration moves pre-0.2 files that had `PasteInto=CurrentWindow`
  without `PasteTargetChosen` to `OriginalWindow`, while preserving any explicit `ReturnToPreviousWindow`
  value in the file; once saved with `PasteTargetChosen=True`, explicit choices (including `CurrentWindow`)
  are kept. Paste last always targets the current window. "Paste last dictation" in the tray menu first
  brings back the window the user was in before the menu (`FrontWindow`: a foreground event hook that
  skips Murmur, the taskbar and other shell windows) and then runs the same Paste last. If that window
  is gone, hidden, does not come back or ends up with nothing focused, or the desktop was in front, the text is only copied.
  "Start dictation" in the tray menu brings the window back the same way; without one it starts anyway.
- **Switching back.** Before copying, the start window must still exist (`IsWindow`), belong to the same
  process instance (PID and `GetProcessTimes` creation time, so a reused HWND or restarted app fails),
  answer `SendMessageTimeout(WM_NULL)` within 250 ms, and not be minimized unless
  `RestoreMinimizedTarget` is on (then `ShowWindow(SW_RESTORE)`). The pre-copy password, integrity and
  terminal decisions are made for the start window. After copying, Murmur attaches its thread's input to
  the current foreground thread (skipped when that thread is hung) and to the start window's thread, calls
  `SetForegroundWindow`, `BringWindowToTop` and `SetFocus` on the remembered control, detaches, and checks
  that the window is in front with that control focused. Up to 3 attempts, 20 ms apart. Then `Inspect`
  and `Decide` run again: a password focus, a non-Inject route or a different chord means no paste. The
  usual guarded paste follows (same foreground, clipboard sequence and marker, password re-check, held
  keys, terminal chord, no Enter in terminals). Any failure, including Windows' foreground lock, leaves
  the transcript copied with the existing "Copied - press <chord> to paste" (or password) message and
  never pastes into another window. Elevated and unknown-integrity start windows stay copy-only and are
  not switched to.
- **Return me to the window I was in** (`ReturnToPreviousWindow`, on by default). After a switch back,
  whether or not the paste was sent, Murmur waits 500 ms (when Enter-after-paste is armed, the return
  timer is scheduled only after Enter has fired or been skipped) and activates the previous foreground
  window and its focused control. The return timer is tracked and cancelled on `CancelPendingPaste`,
  new take / `OnHotkey`, `PasteLast` and `Dispose`, and re-checks `ReturnToPreviousWindow` when it fires;
  it runs only while no take or paste is pending, the start window is still in front, and the previous
  window exists, is not hung and is not minimized.
- **Elevated targets.** The target's token integrity (`PROCESS_QUERY_LIMITED_INFORMATION`, `TOKEN_QUERY`,
  `TokenIntegrityLevel`) is compared with Murmur's. A higher target is clipboard-only: "Copied - this app
  runs as administrator; press Ctrl+V". If the target window is known but either level cannot be read
  (often an elevated or protected process), delivery is also clipboard-only (`ClipboardOnlyUnknown`):
  "Copied - press Ctrl+V to paste", never "Pasted". With no window at all the paste guard decides.
- **Terminals.** Windows Terminal (`CASCADIA_HOSTING_WINDOW_CLASS`, `WindowsTerminal.exe`,
  `OpenConsole.exe`), Alacritty, WezTerm and Tabby (`Tabby.exe`) get Ctrl+Shift+V. Classic conhost
  (`ConsoleWindowClass`, `conhost.exe`) keeps Ctrl+V because its Ctrl+Shift+V option is off by default;
  mintty, PuTTY (`putty.exe`, class `PuTTY`), KiTTY (`kitty.exe`, `kitty_portable.exe`, class `KiTTY`)
  and ConEmu (`ConEmu.exe`, `ConEmu64.exe`, class `VirtualConsoleClass`) get Shift+Insert. VS Code is
  not detected. For all of these the clipboard text is flattened to one line (spaces and tabs around each
  break collapse into the single space). History keeps the original.
- **Held modifiers.** Delivery waits for Shift, Ctrl, Alt and Win (left and right, including AltGr) to be
  released. If any are still held at 600 ms, it sends synthetic key-ups for the logically down keys, then
  the chord, in one `SendInput` batch. Keys are never re-pressed. Alt and Win releases are preceded by
  the unassigned key 0xE8 so the release opens no menu bar or Start menu. After 1 s the paste is
  skipped. All target guards (window, clipboard sequence, marker) still apply. The first attempt runs
  synchronously when the clipboard is written; after that the 600 ms / 1 s budget is counted in attempt
  time, where each gap between timer ticks counts for at most 100 ms. UI-thread work after the copy
  (encrypted history write, GC) therefore delays the next tick but cannot use up the wait. A delivery
  whose first attempt is already past 1 s never pastes.
- **Clipboard ownership.** Every write carries the private `Murmur.TranscriptId` format holding a fresh
  GUID. The sequence number is baselined after the write (cheap per-tick check), and right before the
  chord is injected Murmur reopens the clipboard and requires its GUID. If another app replaced the
  clipboard between Murmur's write and the baseline, nothing is pasted ("Clipboard changed").
- **Restore my clipboard after pasting.** `RestoreClipboardAfterPaste` defaults on, including in older
  settings files. Before an eligible automatic or Paste last delivery, Murmur clones the previous data
  under the same clipboard lock it uses for the transcript write. The snapshot keeps flat HGLOBAL
  formats (including text, RTF, HTML, file drops, DIB/DIBV5 and registered binary formats) and bitmap
  data. It skips unavailable delayed formats, hung clipboard owners, heavy OLE container formats
  (`Embed Source`, `Embedded Object`, `Object Descriptor`, `Link Source`, etc.), owner-specific handles
  and other GDI objects, and aborts cleanly if snapshotting exceeds 250 ms or 64 MiB (logged). Formats
  present but none capturable (OLE-only or undeliverable delayed data) also abort cleanly as uncapturable
  (logged, restore skipped); an empty clipboard snapshots as empty and restores as empty.
- **Restore timing.** After Windows accepts the paste chord, a tray timer allows 1800 ms for the target
  to read the clipboard, with up to another 500 ms (25 ms polls) if a reader still holds the clipboard
  open. Windows
  can request delayed rendering on behalf of any clipboard reader, so its render message cannot confirm
  the paste target consumed the transcript. The timed approach can still be early for an unusually slow
  target. Murmur checks the original write's sequence and marker with the clipboard open before
  restoring and excludes the restored item from history and sync to avoid duplicating it. Adjacent
  successful pastes carry forward the original snapshot while the temporary write is still current.
  Copy-only routes and failed or skipped injections keep the transcript available for a manual paste.
- **Enter after paste** (`SendEnterAfterPaste`, off by default, or a take that ended with the "press Enter"
  voice command) is sent 150 ms after a successful injection when `DeliveryRules.ShouldSendEnter` allows it
  (auto-paste Enter setting with `AutoPaste` on, or a voice `pressEnter` command including explicit paste
  paths such as `PasteRemainder`). It needs the same foreground window, the same focused control as right
  after the paste (an unknown focus gets no Enter), a focus that is not a password field, and no held
  modifier. Terminals never get Enter: it would run the pasted text as a command.
- **Empty result.** A transcript that text rules reduce to nothing or whitespace (only fillers, an empty
  snippet) ends the take quietly with "No text": nothing is copied, no tray alert, no rescue. A take
  that is only a new-line/new-paragraph command is not empty: the bare break is delivered through the
  normal paste path outside terminals. Terminals flatten newlines, so there the same take is "No text"
  and never an Enter.
- **Reporting.** "Pasted" only after injection succeeded. Otherwise the overlay and tray show the
  clipboard-only state with the chord to press, or the password or clipboard-changed state. The
  pre-copy password refusal also raises a tray notification when the overlay is unavailable. With
  `PillAlerts` on, the pill says it instead and no tray notice is raised (see "Pill alerts").

Existing INI files use Always ready and 15 minutes when those engine settings are absent or invalid.
Murmur reloads `text-rules.json` by modification time (through `TextRulesReader`) and processes completed
takes before clipboard delivery and history. A busy file keeps the last good rules and the modification
time is not cached, so the next take retries. The installed default is `%LOCALAPPDATA%\Murmur\text-rules.json`.
Portable copies and installs with a configured data location use their resolved data root.

Fuzzy vocabulary matches require at least five ASCII letters in the term, equal Soundex codes
and Levenshtein distance at most 20% of the longer letter count; a conservative consonant-skeleton
secondary key allows distance 2 only for longer non-common terms sharing the first three letters and
a related skeleton prefix (still subject to the ambiguity margin). The embedded list of 2,500
frequent English words protects whole candidates after joining their words. In longer phrases,
a listed component must also keep its spelling. If two terms qualify for the same span, the
best normalized distance must lead by at least 0.05. Each transcript gets up to three fuzzy
rewrites. Explicit sounds-like entries and exact vocabulary casing work with short terms.

The name Claude is often misheard as "Cloud". When Claude, or a term that begins with it, is enabled in
the vocabulary, a capital "Cloud" inside a sentence becomes "Claude" unless the words beside it name a
product or a person ("Google Cloud", "Cloud Storage"); "claud" and "cloud" before Opus, Sonnet or Haiku
always do. Entries of the user with the word go first. Live typing holds a last "cloud" back until the
next word. Without the name in the vocabulary, and in Verbatim, nothing changes.

Vocabulary uses the configured display form even at sentence start. Exact matches retain a
possessive apostrophe and suffix, and regular plurals formed with a simple trailing `s` keep that
suffix. URLs, email addresses, paths, bare filenames such as `config.cs`, single- and double-dash
flags such as `-Force` and `--force`, dotted identifiers such as `os.path.join`, other code
identifiers, hashes, numbers, dates, and times are protected from casing, fuzzy matching, and partial
rewrites. An explicit `SoundsLike` or `Replacement` entry can match a whole unquoted protected
token, including its extension. Quoted text and code delimited by matching runs of one to eight
backticks stay protected.
Regex-based passes have a 250 ms match timeout and keep their input if a match times out.

`RemoveFillers` removes standalone `um`, `uh`, `erm` and `uhm`. Lowercase `er`, `ah` and `hmm`
are removed away from adjacent numbers and units. `mm` is retained. A filler at the start of a
sentence leaves the next word capitalized. For example, `So, um. Let's go.` becomes `So. Let's go.`. After
`...` it does so only when the filler itself has a capital: `the... um shop` becomes `the shop`.
Punctuation cleanup collapses consecutive commas and drops commas before sentence-ending marks
or at the end of the take. Protected text keeps its punctuation. Cleanup can also collapse
repeated words and two- or three-word phrases across whitespace or a comma, and hyphenated stutters
with a matching prefix. Allowlisted doubles such as `that, that` keep both words. One `...` or `…` between a
repeated single word counts as a gap too when the second one is lower case or "I" (`the... the shop`); `John...
John said` stays.

**`UseVoiceCommands`** (off by default, also for rules files without the key) is the one switch for New line,
New paragraph, Scratch that, Press Enter and spoken self-corrections. While it is off those words are ordinary
text, live and final. The saved `VoiceCommands` and `FixSelfCorrections` keep their values; the pipeline and the
live guard read them only through `TextRules.ActiveVoiceCommands` / `ActiveSelfCorrections`. Snippets (also
`Anywhere`), replacements, vocabulary, fillers and punctuation do not depend on it.

With it on, `FixSelfCorrections` runs independently of `RemoveFillers`. It requires two items of the same kind
(weekdays, months, capitalized names of up to three words, or numbers) and accepts cues between
commas. The `sorry` cue preserves ordinary apologies after openers such as `well` and `thanks`
and after sentence-initial names. A period or exclamation before `Sorry,`, `No,` or `I mean,`, or
the compound cue `, no wait, actually`, requires a replacement of at most three words that ends the
reply. A standalone weekday such as `Tuesday. Sorry, Wednesday.` can be corrected across the
sentence break. Standalone integers are eligible for correction. Structured numeric text and
quoted or code spans stay protected.

**Voice commands** (with `UseVoiceCommands` on) run first, on the raw take (after the Verbatim check and the whole-take snippet
check). A trigger phrase counts only as a whole clause: bounded by the start or end of the take, a line
break, or `. ! ? ; ,` followed by whitespace. Matching ignores case, outer punctuation and hyphens; with
`RemoveFillers` it also ignores standalone fillers (um, uh, erm, uhm, er, ah, hmm) around the phrase. A
clause holding quotes, symbols or code never matches, so `I need a new line of code` and `"new line"` are
typed. New line inserts CRLF, new paragraph CRLF CRLF; a comma or semicolon left dangling before the command
is dropped, sentence punctuation is kept. Scratch that removes the previous item of this take: a line break
or inserted phrase, else the last sentence (back to `. ! ?` + whitespace or a line break; a filler-only
sentence does not count), or the words of the current sentence before it; when the removed sentence started
with a capital, a plain lowercase next word is capitalised. Press Enter counts only when nothing but
punctuation or fillers follows; elsewhere it is ordinary text. Enabled snippets with `Anywhere` act as custom
phrases with the same clause rule and insert their text as is. Built-in phrases win over snippet triggers.
A take without commands takes exactly the old path. With commands, each stretch of text between them is
cleaned up on its own (fillers, corrections, vocabulary, Tidy, technical formatting) and joined: breaks
join tightly, other neighbours get one space. Leading and trailing breaks are kept. A take that is only
new-line/new-paragraph commands delivers the bare break outside terminals; terminals flatten it like any
newline and show "No text" rather than an Enter. After a new paragraph the first letter of the next word
is capitalised. After a new line the engine's casing is kept. A token containing `/`, `\`, `.`, `_` or
`=` (paths, filenames, code and commands such as `src/app`, `config.cs`, `npm_run`, `KEY=value`) is never
capitalised. Meetings disable every command (`MeetingTextRules`). Old files without `VoiceCommands` load
the defaults, and their snippets have `Anywhere = false`. Each command can be turned off or given up to
16 phrases (empty = never triggers). "send" remains a default Press Enter trigger; clearing the Say cell
or unticking On in Text > Voice commands removes it.

An enabled snippet expands on a case-insensitive whole-utterance match, either on the original
take or after speech cleanup. Leading and trailing whitespace and trailing punctuation are ignored.
Snippet output is returned as configured, except that line endings are normalised to CRLF (snippets
are stored with LF). Voice commands already insert CRLF, so delivered text uses CRLF consistently in
non-terminal targets; terminals flatten every break. Entries with empty or whitespace-only output are
dropped.

`FormatTechnicalText` defaults to `true` in `text-rules.json`. It joins `localhost` and a standalone
digit sequence with a colon. It joins a single lowercase email name containing letters, digits,
dots, underscores, or hyphens to a dotted domain after `at`. The name must start a sentence or
line, or follow `to`, `email`, `mail`, or `at`. The domain must end in `com`, `org`, `net`, `io`,
`dev`, `ai`, `co`, `uk`, `edu`, or `gov`. This keeps `the team at example.com` as prose. Spoken
`dot` forms a domain with the same suffixes when it follows a single lowercase domain label.
`slash` and `underscore` stay as spoken. `Verbatim` bypasses all text rules.
A protected-span-aware punctuation stage (`PunctuationMode`: `Balanced`, `FewerBreaks`, `Minimal`)
runs over the finished text without touching dots inside or directly after code, paths, domains,
versions or other literal spans. `Balanced` only repairs seam periods before lowercase words. All three modes run
live as well as on the final pass, so what is typed live already has the chosen punctuation; what they decide about
a stop depends on nothing behind the next word. An ellipsis (`…` or two and more dots) is a pause, in every mode:
it goes where the sentence goes on in lower case or with a number, beside other punctuation and at the beginning, and
is one full stop elsewhere, which the mode may then soften. It stays in Verbatim, in quotes and code, in
replacements, and in `1...10`, `...args` and `f(...)`.

Murmur emits no feedback audio. Legacy `Sounds` settings are ignored. Tray balloons
request NIIF_NOSOUND; startup/error dialogs do not use native alert sounds.

### Input: shortcut engine (Phase 3)

Files: `ShortcutBinding.cs`, `ShortcutMachine.cs`, `ShortcutHook.cs` in `src/App/Core`. Test file:
`tests/App/InputTests.cs` (group `Input`). The tests feed synthetic events to the pure machine; they never
install a hook, register a hotkey or send input.

```csharp
public enum ShortcutMode { Toggle, Hold, Hybrid }
public enum MouseTrigger { None, XButton1, XButton2 }
public enum ModifierSide { None, Either, Left, Right }
public sealed class ShortcutBinding {            // immutable; modifiers per family + optional main key
    public static bool TryParse(string text, out ShortcutBinding b); // "RCtrl", "Ctrl+Space", "Ctrl+Alt+V", "LWin+F9", "Ctrl+VKBA", "None"
    public override string ToString();          // canonical settings form (Ctrl, Alt, Shift, Win order)
    public string Label { get; }                 // "Right Ctrl", "Ctrl+Space"
    public bool IsModifierOnly { get; } public bool IsEmpty { get; }
    public bool IsValidFor(bool allowModifierOnly); // Esc, modifiers and mouse buttons are never main keys
    public static bool Conflicts(ShortcutBinding a, ShortcutBinding b); // same key; per family equal, or Either vs any side
    public bool TryDescribeHotKey(out uint modifiers, out uint key);    // RegisterHotKey form; sides become either side
}
public enum ShortcutAction { None, Start, Stop, Lock, Discard, Cancel, PasteLast, Meeting }
public struct InputEvent { int Vk; int ScanCode; bool Down; long TimeMs; bool Injected; long ExtraInfo; }
public struct InputResult { ShortcutAction Action; bool Swallow; bool Mask; }
public sealed class ShortcutMachine {            // pure, single-threaded (the hook thread)
    public void Configure(ShortcutConfig config); public void SetTakeActive(bool active);
    public InputResult Feed(InputEvent e);
    public void Reconcile(Func<int, bool> isDown, int exceptVk); // drop held keys whose key-up was missed
    public InputResult ForceReleaseAll(Func<int, bool> isDown, long nowMs); // lock/unlock/resume only: finish releases lost on the secure desktop
}
public enum ForeignInputKind { Keyboard = 0, MouseButton = 1 }
public enum ForeignInputDisposition { IgnoreAway = 0, PauseAway = 1, VerifyOnTargetClick = 2, DivergeTargetEdit = 3 }
public struct ForeignInputInfo { ForeignInputKind Kind; int Vk; bool Ctrl, Alt, Shift, Win; int MouseX, MouseY; long Generation; IntPtr ForegroundWindow; }
public sealed class ShortcutHook : IDisposable { // WH_KEYBOARD_LL (+ WH_MOUSE_LL) on its own thread
    public ShortcutHook(Action<ShortcutAction> sink);  // sink runs on the hook thread and must only post
    public bool Start(ShortcutConfig config, int timeoutMs); // false: SetWindowsHookEx failed
    public void Configure(ShortcutConfig config); public void SetTakeActive(bool active);
    public void SetDeliveryWatch(bool active);       // keep foreign-input + mouse monitoring after take end
    public void SetSessionLocked(bool locked);       // any thread; unlock also reinstalls the hooks at once
    public void ResetHeldKeys();                     // any thread; posted to the hook thread (see ForceReleaseAll)
    public event Action<string> Diagnostic;     // from the hook thread's loop, never from the callback
    public event Action ForeignInput;           // posted to the hook thread queue, never from the callback
    public event Action<ForeignInputInfo> ForeignInputDetail; // bounded 64-item queue with hook-time foreground HWND
    public bool HasForeignInput { get; }        // reset when a take starts
    public long ForeignInputGeneration { get; } // incremented on every foreign input event
    public void ResetForeignInput();
    public static bool IsWindowSwitchKeystroke(int vk, bool ctrl, bool alt, bool shift, bool win);
    public static ForeignInputDisposition ClassifyForeignInput(ForeignInputInfo info, IntPtr targetWindow, IntPtr foregroundWindow, IntPtr clickRootWindow, bool clickInTargetClientRect, bool isTierA);
    public static void InspectClickPoint(int screenX, int screenY, IntPtr targetWindow, out IntPtr rootWindow, out bool inTargetClientRect);
}
```

- **Modes.** Toggle: press starts, press again stops. Hold: press starts, release stops. Hybrid (new
  installs): press starts; a release within `HoldThresholdMs` locks the take on and the next press stops
  it; a longer hold stops on release. A press during an active take stops it. While that take is finishing
  (`_stopping`) or its delivery is still pending (paste or live tail-patch timer, then any
  return-to-previous timer), a Toggle press queues the next take (`QueueNextTake`); it starts as soon as
  the take and delivery have settled (no take, not stopping, no pending paste/patch or return timer, and
  the session is not locked). A Start press with no active take but delivery still pending queues in any
  mode (`OnHotkey`); Hold and Hybrid ignore a press while the take itself is still finishing (the hook
  never reports that press's release, so a queued take would run on after the key is let go).
  Esc/`Cancel`/`Discard` clears a queued take (Esc still cancels a take that is finishing). Program
  reports the real take state with `SetTakeActive` (tray start, delivery, failure, a refused start), and
  ignores Start/Stop that no longer fit.
- **Matching.** Key bindings fire on the main key's press when the modifier families match exactly
  (Ctrl+Space does not fire with Shift held). The main key's press, repeats and release are swallowed.
  Modifier-only bindings (Right Ctrl, Right Alt) fire when one of their modifiers goes down with exactly
  that modifier set and no other key held. Auto-repeat is ignored.
- **Chords.** While a modifier-only press that started the take is held, any other key (or a modifier
  outside the binding) within 300 ms emits `Discard`: Program cancels the take through the normal quiet
  cancel path (no error UI) and the key passes through, so Ctrl+C still copies. After 300 ms extra keys
  are ignored and recording continues.
- **Menu mask instead of swallowing modifiers.** Murmur never swallows a modifier, so no modifier can get
  stuck down. When an action fires while any modifier is held, the hook thread injects VK 0xE8 down/up
  (tagged MRMR) right after the callback returns, i.e. before the user's release, so a lone Alt or Win
  release opens no menu bar or Start menu. Swallowing the release was rejected: the matching key-down
  already reached the foreground app, which would then see the key stuck.
- **Ignored input.** Events tagged `AutoPaste.InjectedTag` (Murmur's paste chord and mask key). AltGr's
  synthetic Left Ctrl: scan code with bit 0x200 (0x21D), or a Left Ctrl down with the same timestamp as
  the following Right Alt down. Other apps' injected input is processed normally.
- **Esc** cancels (and is swallowed) only while a take is active and `EscapeCancels` is on, except
  recognized Escape window-switch chords (`Ctrl+Shift+Esc` Task Manager, `Ctrl+Esc` Start menu,
  `Alt+Esc`, `Win+Esc`) which pass through to Windows. An open menu gets it first: when the last key or click of the
  take was a right click, the menu key or Shift+F10 (arrow keys may follow), in whatever window, one press of Esc
  reaches the app and only the next one cancels (`ShortcutMachine.MenuOpen`). The hook thread notes this itself from the input it queues,
  as Esc can come before the tray has handled the click. The `RegisterHotKey` fallback sees no clicks, so there Esc always cancels.
- **Extras.** `PasteLastShortcut` re-delivers the newest Recent entry (or the in-memory last transcript
  when history is off) through the same password, elevation, terminal and clipboard rules as a take, and
  **always pastes**, even with auto paste off (`DeliveryRules.ShouldPaste(autoPaste, explicitPaste)`);
  Enter-after-paste still needs auto paste on. A refused or blocked paste falls back to copy-only with the
  usual message. `MeetingShortcut` logs "Meeting shortcut pressed (Phase 7)." Extras need
  a main key. Load and `NormalizeShortcuts` reject invalid or conflicting bindings: dictation falls back
  to Ctrl+Space; an extra falls back to its default, or turns off if the default also collides.
- **Mouse.** `WH_MOUSE_LL` is installed while `MouseTrigger` is set, during an active take, or while
  `DeliveryWatch` is on for a pending final tail patch. The chosen side button acts as the dictation
  trigger with the same mode rules, and its press and release are swallowed.
- **Threading and watchdog.** The callback copies the event, feeds the machine and calls the sink (which
  does `Control.BeginInvoke`). Config and take-state changes are posted to the hook thread. Windows
  silently drops a low-level hook whose callback exceeds `LowLevelHooksTimeout`; once a second the thread
  checks whether a modifier is physically down (`GetAsyncKeyState`) while no keyboard callback arrived for
  1.5 s (a held key auto-repeats, so silence means the hook is gone) and reinstalls. It also reinstalls
  every 5 minutes, unless a trigger is held and keys still arrive. Each reinstall sets the new hook before removing the old one.
  Before each key-down the machine forgets held keys that `GetAsyncKeyState` reports up (missed key-ups
  after Win+L or a dead hook); swallowed keys are skipped because Windows never recorded them. While the
  session is locked the watchdog rests (no keys can arrive); unlocking reinstalls the hooks at once.
  `ResetHeldKeys` (after a lock, unlock or resume) forgets every held/swallowed key no longer physically
  down and finishes a lost trigger release through `ForceReleaseAll` (Hold and a long Hybrid press stop
  the take); it must not run during ordinary input, where swallowed keys always read as up.
- **Lock, sleep and resume.** `SystemEvents.SessionSwitch` (`SessionLock`/`SessionUnlock`) and
  `WM_POWERBROADCAST` on the tray message window (`RegisterSuspendResumeNotification`;
  `PBT_APMSUSPEND`, then the automatic and user resumes, debounced 5 s as one wake-up) post to Program.
  On lock/suspend the hook is told `SetSessionLocked(true)` + `ResetHeldKeys`, any queued take is cleared,
  and an active take that is not already finishing ends with the audio heard so far (`StopTake`; backup
  marked uncertain, result note "· stopped on lock"/"· stopped on sleep", live typing suspended and
  paused away). On return Program requires `DesktopGuard.IsDefaultInputDesktop()`, polling every 500 ms
  for up to 10 tries (an unlock event ends the lock on give-up; a bare resume keeps waiting for the unlock
  event); ending the lock clears the stopped-by-lock flag before sending one tray notice ("Dictation
  stopped … Check Recent for your text"), then `SetSessionLocked(false)` + `ResetHeldKeys`. A resume
  recycles a warm local worker once (deferred until the current take ends if one is running; never
  creates one) — see the local engine Threading bullet.
- **Foreign input.** While a take is active (or the delivery watch is on for a pending live tail patch), a
  non-injected keyboard down or mouse button down that is neither swallowed nor a shortcut action sets
  `HasForeignInput`, increments `ForeignInputGeneration`, captures `GetForegroundWindow()` and signed
  click coordinates in a bounded 64-entry queue (`ForeignInputInfo`), and posts `ForeignInput` /
  `ForeignInputDetail` on the hook thread. Modifier keys, AltGr's synthetic Left Ctrl (scan bit 0x200 or
  same-timestamp Left Ctrl down), volume and media keys, and events tagged
  `Injected`/`AutoPaste.InjectedTag` are ignored.
  `ClassifyForeignInput` separates input in other apps (`IgnoreAway`) and window-switch chords/external
  clicks (`PauseAway`) from in-target edits (`DivergeTargetEdit`) and verifiable clicks in a UIA target
  (`VerifyOnTargetClick`), using per-monitor-DPI non-blocking `InspectClickPoint` on the UI thread.
  `SetTakeActive(true)` clears the legacy flag for a new take.
- **Fallback.** If `SetWindowsHookEx` fails, `GlobalHotkeys` registers the dictation binding (Toggle only;
  modifier-only bindings use Ctrl+Space) and paste-last when representable, Esc as before, and the tray
  Shortcut menu shows "Hold-to-talk unavailable; using toggle".
- **Tray.** Shortcut: Ctrl+Space, Ctrl+Shift+Space, Ctrl+Alt+Space, Alt+Shift+Space, Right Ctrl, Right Alt;
  Mode (Hybrid - tap to lock, hold to talk / Hold to talk / Press to start and stop); Mouse side button
  (Off / X1 / X2); a line naming the paste-last shortcut.
- **RegisterHotKey beside the hook.** With the hook installed, Program also registers the dictation
  binding (when it has a main key) and paste-last with `RegisterHotKey`, so they still work while an
  elevated window is focused (UIPI hides input from a non-elevated hook). There the dictation key acts as
  Toggle only, and Esc does not cancel. When the hook sees the key it swallows it, so WM_HOTKEY should not
  fire as well; `ShortcutDeduper` (pure, in `ShortcutMachine.cs`) drops a report of the same action group
  (dictation Start/Stop/Lock/Discard, or paste-last) from the other source within 300 ms. Settings'
  shortcut recording unregisters these too.
- **Known limits.** Modifier-only bindings (Right Ctrl) cannot be registered with RegisterHotKey, so they
  do nothing while an elevated window is focused. A modifier-only start begins the
  take immediately, so a Ctrl+C with a Right Ctrl binding briefly starts and discards a take.

## Audio (`src/App/Audio/`, namespace `Murmur.App.Audio`)

Test file: `tests/App/AudioTests.cs`.

```csharp
public static class LevelMath {
    public static float Rms16(byte[] pcm, int byteCount);      // little-endian 16-bit mono, 0..1
    public static float RmsFloat(float[] samples, int count);  // normalized float32 mono, 0..1
    public static float ToMeter(float rms);                    // dBFS -60..0 mapped to 0..1, clamped
}
public sealed class AudioFormat {
    public static bool TryParse(byte[] blob, out AudioFormat format, out string error);
    public static bool TryParse(IntPtr waveFormatPtr, out AudioFormat format, out string error);
}
public static class PcmConverter {
    public static int DecodeAndDownmixToMono(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames);
}
public sealed class PcmResampler {       // stateful streaming anti-aliasing Kaiser-sinc polyphase resampler -> 16 kHz s16
    public PcmResampler(int inputRate, int outputRate = 16000);
    public int Process(float[] input, int inputOffset, int inputCount, short[] output, int outputOffset);
    public int Flush(short[] output, int outputOffset);
}
public sealed class TakeActivitySnapshot {   // O(1) snapshot of incremental 20 ms frame activity
    public int TotalSamples, TotalFrames, SpeechFrames, FirstSpeechFrame, LastSpeechFrame;
    public int TrailingSilenceMs, LeadingSilenceMs;
    public bool HasSpeechLevelSound;          // >= 10 speech frames (200 ms) or a >= 0.5 peak frame
    public bool PreviewPauseDetected;         // trailing silence >= 250 ms with speech-level sound
    public bool SpeculativePauseDetected;     // trailing silence >= 400 ms with speech-level sound
    public int PauseEpoch;                    // increments when speech resumes after a >= 250 ms pause
}
public sealed class TakeAudioSnapshot {
    public readonly int TakeId, SampleRate, SampleCount; public readonly bool Truncated;
    public short[] ToInt16(); public float[] ToFloat32(); public void Clear();
}
public sealed class TakeAudioBuffer {    // in-memory 16 kHz mono s16, 64 KB segments, 15 min (28.8 MB) cap
    public const int WarningDurationSeconds = 14 * 60;
    public event Action<string> Diagnostic;
    public event Action ApproachingCap;   // raised once at 14 min
    public event Action ReachedCap;       // raised once at 15 min (finish, or continue in a fresh take)
    public bool IsApproachingCap { get; }
    public bool IsAtCap { get; }
    public void Begin(int takeId); public void Append(short[] samples, int offset, int count);
    public void End(); public void MarkUnavailable(string reason);
    public void KeepForRescue(int takeId); public bool ExpireRescue(); public void Discard();
    public TakeAudioSnapshot Snapshot(); public short[] SnapshotInt16(); public float[] SnapshotFloat32();
    public short[] SnapshotInt16(int startSample, int maxSamples); // ranged copies without cloning the take
    public float[] SnapshotFloat32(int startSample, int count);
    public int CopyInt16Range(int startSample, short[] destination, int destOffset, int maxSamples);
    public int ForEachInt16Segment(int startSample, int maxSamples, Action<short[], int, int> visitor);
    public int ForEachInt16Segment(int expectedTakeId, int startSample, int maxSamples, Action<short[], int, int> visitor);
    public TakeActivitySnapshot GetActivitySnapshot();
    public bool FindPause(int endSample, out int start, out int end, out int soundStart); // loudness rule, see "Offline live preview"
    public bool HasSoundInRange(int startSample, int sampleCount, float minRms = 0.004f);
    public bool HasSpeechAtMargins(int marginMs = 450, int minSpeechFrames = 4);
    public bool TryGetRescueAudio(out TakeAudioSnapshot snapshot);
}
public sealed class MicAudioProcessor {   // stateful whisper-only DSP: 75 Hz HPF -> speech-gated AGC -> limiter
    public MicAudioProcessor(int sampleRate);
    public event Action ClippingWarning;       // raw >= 0.99, raised at most once per take
    public bool Enabled { get; set; } public bool ClippingDetected { get; }
    public int ClippingSampleCount { get; } public int SampleRate { get; }
    public float Gain { get; } public float NoiseFloorRms { get; }
    public float LastPreGainRms { get; } public float PeakPreGainRms { get; }
    public void Reset();                       // clears filter, AGC and clipping latch
    public void ResetSignalState();            // clears filter/AGC tail, keeps clipping latch
    public void NotifyPreGainClipping(int sampleCount);
    public void ProcessInPlace(float[] mono, int frames);  // zero allocations once warm
}
public sealed class MultiChannelDownmixer { // SNR-weighted float32 stereo/quad downmix, per-session state
    public MultiChannelDownmixer();
    public int Process(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames);
    public int Process(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames, out double sumSquares);
    public void Reset(); public float GetSmoothedWeight(int channel); public float GetNoiseFloor(int channel);
    public int ReferenceChannel { get; } public int LastRejectedClippedSamples { get; }
}
public sealed class CrashSafeWavWriter : IDisposable { // promoted to Audio: 16 kHz mono s16, periodic header rewrite
    public const int DefaultHeaderRewriteMs = 30000, DefaultDurableFlushMs = 30000;
    public const int BackupHeaderRewriteMs = 5000, BackupDurableFlushMs = 15000;
    // Also provides static RepairHeader for crash recovery.
}
public sealed class TakeBackupRecorder {  // async bounded queue (DefaultMaxQueuedBlocks = 64), private-DACL folder
    public event Action<string> BackupWarning;
    public TakeBackupRecord BeginTake(int takeId, string backupRoot);
    public void EnqueueSamples(int takeId, short[] pcm16, int offset, int sampleCount); // copies synchronously; no disk I/O on caller thread
    public TakeBackupRecord EndTakeAndSeal(int takeId, int timeoutMs);
    public bool CancelAndDelete(int takeId); // permanent File.Delete (bypasses Recycle Bin)
    public bool MarkOutcome(string backupId, TakeBackupState finalState, bool deleteFileNow);
    public bool MarkOutcome(string backupId, string backupRoot, TakeBackupState finalState, bool deleteFileNow);
    public List<TakeBackupRecord> RecoverInterrupted(string backupRoot); // validated header repair
    public TakeBackupPruneResult PruneExpired(string backupRoot, int retentionDays, DateTime utcNow, string activeBackupId);
    public List<TakeBackupRecord> ListBackups(string backupRoot);
}
public sealed class MicLevelMeter : IDisposable {
    public const int FirstPacketDeadlineMs = 3000, PacketFlowWatchdogMs = 3000;
    public MicLevelMeter(); public MicLevelMeter(TakeAudioBuffer takeBuffer);
    public event Action<float> Level;     // 0..1 meter value ~25-30/s, raised on a background thread
    public event Action<string> Error;    // device open failure / invalidation; never throws from Start
    public event Action<string> Diagnostic;
    public event Action ClippingDetected;
    public event Action<bool> NoSound;    // once per take: every raw sample of its first 3 s was exactly zero
                                          // (SilentStartDetector); true = muted in Windows. Capture goes on
    public event Action CaptureStarted;   // first published packet/buffer, not device open
    public bool IsRunning { get; }
    public bool EnableDsp { get; set; }   // default true: smart downmix + MicAudioProcessor before resampling
    public Action<short[], int> BackupSink { get; set; } // synchronous packet copy sink (incl. flush tail); never does disk I/O
    public void SetBackupSink(Action<short[], int> sink);
    public void Start();                  // WASAPI shared-mode event-driven capture (eCapture/eConsole, ~20 ms)
    public void Stop();                   // on dedicated MTA thread; falls back to waveIn (winmm) if WASAPI init fails
    public void Dispose();                // idempotent; non-blocking Start/Stop; suppresses callbacks & appends after Stop
}
```
The capture stream feeds the on-screen waveform meter, the in-memory `TakeAudioBuffer` (16 kHz mono s16 PCM, 64 KB segments, warning at 14 min, hard-capped at 15 min / 28.8 MB), and an optional `BackupSink`. Capture runs only during active takes. The in-memory `TakeAudioBuffer` itself still never writes to disk and overwrites segments with zeros on `Discard()`. `Program.cs` discards the buffer immediately on successful transcript delivery or cancel and retains the last failed take in memory for up to 10 minutes or until the next take starts (for Phase 5 local rescue via `TryGetRescueAudio`). The first packet must arrive within `FirstPacketDeadlineMs` (3000 ms) and packets must keep flowing (`PacketFlowWatchdogMs`, 3000 ms stall watchdog, checked after each drain); either fault flushes the resampler tail, raises `Error` and fails the capture session without wiping audio already buffered. `CaptureStarted` fires on the first published packet/buffer, not at device open. If WASAPI init fails, the `waveIn` fallback records the same 16 kHz mono s16 take audio into the buffer and backup sink (with `MicAudioProcessor` DSP when enabled), so the buffer stays usable; it is marked unavailable only when no backend can start or a start fails before any audio. A mic `Error` for the current take notifies the tray, then finishes the take when audio exists (backup marked uncertain, "· microphone stopped" note) or, for a local take with no audio, aborts it with the error shown; a Claude take with no Murmur-mic audio is left running (Claude uses its own microphone).

**Dictation audio backups (`TakeBackupRecorder`, controlled by `TakeBackupPolicy`).** Local dictation backups are governed by `TakeBackupPolicy`: `ArchiveAll` (default, 3-day rolling archive), `FailuresOnly`, or `Off` (in-memory only). When enabled, `TakeBackupRecorder` streams 16 kHz mono s16 WAVs asynchronously (via a bounded queue with no disk I/O on the capture thread, `FileMode.CreateNew`, 5 s header rewrite / 15 s durable flush) into a private-DACL folder (`<AppData>\backups`, restricted to the current user, SYSTEM, and Administrators; reparse points are refused). Sidecar `.meta` files store metadata only (zero transcript text). Pressing Esc/Cancel and retention expiry permanently delete backups via `File.Delete` (bypassing the Recycle Bin). Crash recovery (`RecoverInterrupted`) repairs headers from validated file lengths, and recovery works only via manual review and copy in `BackupRecoveryDialog` (never auto-paste or voice commands).

**Adaptive mic DSP (`AdaptiveMicDsp`, default on).** Each WASAPI packet (unless driver-marked silent) runs `MultiChannelDownmixer` then `MicAudioProcessor` before `PcmResampler` converts to 16 kHz s16; non-float/stereo/quad formats fall back to `PcmConverter.DecodeAndDownmixToMono`. `MultiChannelDownmixer` (float32 stereo/quad only) tracks a per-channel noise floor (50 ms fall / 5 s rise, with a cold-start floor cap and faster 40 ms cold rise so opening speech is not muted), rejects DC-stuck or clipped channels (forwards rejected clipped sample counts to `NotifyPreGainClipping`), weights channels by RMS excess above their floor (excess > 1e-4 and RMS > 1.25× floor; 80 ms weight smoothing; fallback to energy weights ignoring < 1% channels), keeps a sticky reference channel (1.5× hysteresis) and polarity-aligns channels (0.35 smoothing, ±0.30 flip, confidence-gated at 0.45 with 120 ms fallback). `MicAudioProcessor` runs a 75 Hz 2nd-order Butterworth high-pass in 10 ms blocks, then a speech-gated AGC that lifts only whisper-quiet speech (gate: RMS ≥ -44 dBFS, > 2.5× tracked floor, and ≥ 2 zero crossings per block; target -30 dBFS RMS clamped to 1.0–2.5× / +8 dB; 150 ms attack, 600 ms release; normal speech stays at unity gain), and finally a soft-knee limiter above 0.88 toward the 0.975 ceiling. Raw pre-AGC clipping (|sample| ≥ 0.99) latches and raises `ClippingWarning` once per take. A silent WASAPI packet clears filter/AGC signal state (keeping the clipping latch); disabling `AdaptiveMicDsp` bypasses the downmixer/DSP for generic decode. The `waveIn` fallback runs the same `MicAudioProcessor` (no downmixer; already mono 16 kHz) before appending.

**Graceful stop.** `MicLevelMeter.Stop()` signals the worker, waits at most 50 ms (`CaptureDrainTimeoutMs = 50`) for it to stop the capture client for the drain, drain already-queued packets (at most 8), and flush the resampler tail into the take buffer, then seals the session so late driver packets cannot reach a newer take, and suppresses callbacks/appends before returning. Device stop/close continues asynchronously on the worker. The `waveIn` loop likewise drains filled buffers oldest-first on graceful stop and resets the device once to hand back the partly filled buffer, then drains again.

`TakeAudioBuffer` records incremental 20 ms frame RMS/activity while appending (incremental counts only; no PCM copies), exposed as an O(1) `TakeActivitySnapshot` (`GetActivitySnapshot`, `HasSoundInRange`, `HasSpeechAtMargins`) for live preview, speculative finalization, and clipping/speech checks. `ForEachInt16Segment` exposes borrowed read-only segment slices (validated against the expected take id; zeroing is deferred while a reader is active) for zero-copy Int16 streaming.

## UI (`src/App/Ui/`, namespace `Murmur.App.Ui`)

Test file: `tests/App/UiTests.cs`. Look: the shared dark theme (see Theme below),
soft-white foreground, no other colours except the semantic error/saved/warning
colours and the small recording dot. The logo and overlay pill stay near-black
by design; the pill's border, text and state colours are theme tokens.

```csharp
public static class Logo {
    public static void Draw(Graphics g, RectangleF bounds, bool recording); // Theme.Window rounded square (merges with the
                                                                            // dark caption at 16-32px), 5 white waveform bars
    public static Icon CreateIcon(int size, bool recording);  // recording adds a small red dot
    public static void SaveIco(string path);                  // multi-size 16/24/32/48/64/256 PNG-in-ICO
}
public enum OverlayMode { Hidden, Starting, Recording, Working, Done, Error }
public static class OverlayLayout {
    public static Rectangle Place(Rectangle workingArea, Size size, bool top, int margin); // centred, pure
}
public sealed class WaveHistory {                // pure, testable
    public WaveHistory(int bars);
    public void Push(float level);               // smoothing: rise fast, fall slowly
    public float[] Snapshot();                   // oldest..newest, 0..1
}
public sealed class OverlayWindow : Form {
    // Layered (UpdateLayeredWindow, per-pixel alpha, anti-aliased pill), WS_EX_NOACTIVATE |
    // WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_TRANSPARENT, ShowWithoutActivation = true.
    // Never takes focus or appears in Alt+Tab/taskbar. Animation timer (~30 fps) runs only while visible.
    public bool PlaceAtTop { get; set; }
    public void PushLevel(float level);           // thread-safe
    public void ShowMode(OverlayMode mode, string text); // UI thread. Recording: red dot + ~24 live bars,
                                                  // ~132x36. Starting: three pulsing dots. Working: shimmer
                                                  // dots. Done: check + text (e.g. "Copied"), hides after 1.1 s.
                                                  // Error: red text, width fits text (max the work area), hides
                                                  // after 3.5 s.
    public void ShowResult(bool copied, string description, string finalCaption = null); // Done/Error; a Done with
                                                  // finalCaption keeps the caption card showing the final text
    public void SetRecordingWarning(string warning); // Recording only, UI thread: short warning right of the
                                                  // waveform (e.g. "1 min left"); ""/null removes it; pill widens;
                                                  // the next ShowMode/ShowResult clears it (PillAlerts off only)
    public Func<OverlayMode, string, bool, PillAlertText> Explain { get; set; } // asked by ShowResult and
                                                  // ShowMode(Error); null = the plain result
    public bool ShowAlert(PillAlertText alert);   // UI thread. False: the pill is not on screen, use the tray
    public void EndAlert(PillAlert alert);        // ends one that stays, e.g. LiveTypingWaiting
    public void SetLiveTypingPaused(bool paused); // Recording only, UI thread: two amber bars right of the waveform
                                                  // after 0.4 s (132 -> 150 px); the end of the recording clears it
    public void SetLiveCaption(string committed, string tentative, int previewStrideMs); // Recording only: offline
                                                  // live caption card under the stock pill ("" + "" drops it)
    public void FreezeLiveCaptionForFinal(string committed); // key-up: Working dots; committed text stays in the
                                                  // card, tentative tail dropped (null/empty: plain Working)
    internal RectangleF PillRect(int width, double seconds); // surface-relative pill (stock geometry + glide)
    internal RectangleF CardRect(RectangleF pill, int width); // caption card 8 px under the pill
}
public sealed class TrayItem {                    // menu model, built by Program.cs
    public string Text; public bool Checked; public bool Enabled = true; public bool IsSeparator; public bool IsHeader;
    public Action OnClick; public List<TrayItem> Children = new List<TrayItem>();
}
public sealed class TrayIcon : IDisposable {
    public TrayIcon(Func<List<TrayItem>> buildMenu);  // menu rebuilt on every open
    public void SetState(bool recording, string tooltip);
    public void Notify(string title, string text);    // silent balloon (NIIF_NOSOUND)
    // Left and right click both open the menu (dark renderer from Theme: Card bg —
    // the same surface as the in-app context menus — Raised hover, Text/Muted
    // lettering drawn unblended so headers stay >= 4.5:1, Line separators,
    // 10.75pt Segoe UI). Headers render dimmed (Muted) and non-clickable.
}
```

### Pill alerts (`src/App/Ui/PillAlerts.cs`, `PillAlertLayer.cs`, `src/App/AlertWiring.cs`)

The pill stretches sideways to say what went wrong and what to do, and springs back. Motion and pixels:
`docs/OVERLAY-MOTION-2026-11-03.md`.

- **Use it.** `TrayApp.ShowAlert(PillAlert.X)` and `EndAlert(PillAlert.X)` (UI thread). `ShowAlert` writes the
  alert down, shows it on the pill, and falls back to a tray notice when the pill is not on screen. A caller
  with its own tray notice uses `AlertOnPill`: false means "show yours". Never both for one event.
- **Texts.** Every text is in `PillAlerts.Get`: what happened, then what to do. Amber needs the user, red has
  failed. `PillAlerts.ForMessage` maps the sentences that already go to `ShowResult` / `ShowMode(Error)`, so
  those callers need no change; a failed take whose sentence is unknown gets `DictationFailed`. Launch hints
  that carry the shortcut ("... not found - ...") keep their own text.
- **One at a time.** A newer alert replaces the old one, but a warning waits behind an error. An alert lasts
  4-7 s by length. `OneMinuteLeft` and `LiveTypingWaiting` stay until they are no longer true, and come back
  after a newer alert has been read. The end of a recording drops both. A result waits for the alert on it.
- **Live typing on the pill** (`NoteLiveTypingPaused`, `NoteLiveTypingResumed`, `NoteLiveTypingStopped` in
  `LivePreviewWiring.cs`, the only places where it pauses, goes on and ends for a take). The bars
  (`SetLiveTypingPaused`) show for every pause. `LiveTypingWaiting` shows only when a click helps: the window is
  in front, new words wait, the box is one whose caret can be confirmed, and for 3 s the caret was neither
  found nor put back; it ends with any of these, so in another window only the bars are left. `LiveTypingStopped`
  shows once per take when live typing ends while the user goes on speaking, never before the first live
  word, for a password box or after the take was stopped. `ShowRecordingPill` puts bars and request back.
- **Switch off** (`PillAlerts=false`): a plain result, "1 min left" through `SetRecordingWarning`, and the tray
  notices. Alerts that have no such notice are only written down.
- **Recent problems** (`Core/ProblemLog.cs`). Every alert goes to the log and to `problems.txt` in the app data
  folder: UTC time, tab, the fixed text with an `AsrError` name at most. Never a transcript, window title, file
  content, vocabulary or the original message. Settings > General > Troubleshooting shows the last 20 with Copy
  and Clear. Both processes write it, so a line is appended and readers skip what they cannot parse.
- **Screen readers.** `AccessibleName` is "Murmur: <alert>", or "Murmur recording, live typing paused".

### Theme (`src/App/Ui/Theme.cs`, namespace `Murmur.App.Ui`)

Every Murmur window is very dark; there is no light theme and no `SystemColors`
fallback. Palette: Window `#0B0B0D`, Sidebar `#111114`, Card `#16161A` (inputs,
secondary buttons), Raised `#1F1F26` (hover), Line `#26262B`, LineStrong `#5C5C68`,
Text `#F4F4F5`, Muted `#93939E`, Link `#84B8FF`, Error `#FF6A5E`, Saved `#4ADE80`,
Warning `#FFB224`, Recording `#FF453A`. Checkable controls use CheckBlue `#2B88D8`
(white tick, 5.26:1 against Window) with a `#A1A1AA` unchecked outline; the disabled
checked fill is the dimmer CheckBlueDisabled `#246A9F` with the same white tick
(5.8:1 on the fill). One hierarchy on every channel: enabled borders are LineStrong
(~3:1 on Window), disabled borders the weaker DisabledBorder `#3F3F48`; enabled text
is Text, secondary/hint text is Muted, and DisabledText `#80808B` (>= 4.5:1 on
Window/Sidebar/Card) sits below Muted on every surface, so a disabled control is
never more prominent than an enabled one. Text pairings on Window/Card meet WCAG AA;
Muted also meets AA on Selection.
The accent is soft white: primary fills are Text with near-black lettering.
`SettingsForm`'s Ink/Muted/Surface/Line/Link/... members point here, and the
setup wizard and every pane read them, so one retoken restyles all windows.

```csharp
public static class Theme {
    // colour tokens above; CreateFont = system message font +1 pt, DPI-scaled
    public static Font CreateFont(float dpiScale, float relative, FontStyle style);
    public static void StyleForm(Form form);      // dark title bar + styles the tree,
                                                  // including controls added later
    public static void StyleTree(Control root);   // flat dark buttons, dark inputs,
                                                  // owner-drawn combo/listbox/tab text,
                                                  // dark grids/listviews, dark links,
                                                  // owner-drawn buttons/checks/radios (blue
                                                  // checks) and disabled-state painters
    public static void ApplyDarkTitleBar(IntPtr window); // DWMWA 20 (fallback 19) + Win11 34/35/36 (text/caption/border)
    public static void EnableProcessDarkMode();   // uxtheme preferred app mode (guarded)
    public static ToolStripProfessionalRenderer MenuRenderer { get; }
    public static bool ShowConfirm(IWin32Window owner, string text, string yes, string no); // themed MessageBox replacement
    public static void ShowAlert(IWin32Window owner, string text);                          // themed single-OK dialog
}
```

Body text is the system message font **one point larger** (9 pt -> 10 pt typical),
scaled by the window DPI ratio; headings/sections scale proportionally (`HeadingScale`,
`SectionScale` in SettingsForm). Layouts are AutoSize/scroll-based, so nothing clips
at 100% or 150% DPI. Stock buttons are restyled flat-dark with the LineStrong enabled
border; the wizard's already-flat pair keeps its (token-identical) colours — Ink fill
for the one footer primary, Card fill + LineStrong edge for every in-page secondary —
and Theme's button painter still owns its disabled/focus painting. Scrollable controls get
`SetWindowTheme(hwnd, "DarkMode_Explorer", null)` once they have a handle, and stock
`ProgressBar`s are repainted smooth in theme colours (Raised track, CheckBlue fill,
LineStrong border) because the native chunky fill and light track ignore control colours.
Inputs share one border system: enabled TextBox/RichTextBox/NumericUpDown/ComboBox/
ListView/ListBox/DataGridView borders are painted over the native frame in LineStrong
(DisabledBorder while disabled; borderless controls keep their caller's framing instead),
combo dropdown faces and EDIT/pane scrollbars are owner-painted in theme colours, and
focus rings are solid LineStrong rectangles rather than the dotted native rectangle. CheckBoxes, RadioButtons
and Buttons are owner-drawn by Theme (blue checked fill with white tick, light unchecked
outline, blue radio ring/dot; disabled states in DisabledText/DisabledBorder) because
FlatStyle cannot paint a blue check and WinForms paints disabled text in a system grey
that is illegible on this palette; the same disabled repainting covers Labels, LinkLabels
(`DisabledLinkColor`), TextBoxes/RichTextBoxes, NumericUpDowns (including its edit and
spinner child windows), editable ComboBoxes and TrackBars, and DataGridView checkbox
cells use the same blue scheme. Sizes, AutoSize and DPI scaling are unchanged (glyphs
scale with the control's DPI). The title bar sets the Windows 11 caption/text/border
colours (34/35/36) to Text/Window/Line, and the logo tile fills with Theme.Window so the
small icon frames merge with the caption. Controls added after a
pane or dialog is built are styled as they arrive (`ControlAdded` hook), so Reload-time
rows and dynamic sections need no extra call.
Windows `MessageBox` renders light even with the process dark mode, so Settings and
Setup no longer use it: confirmations and alerts go through Theme's measured
`ShowConfirm`/`ShowAlert` dialogs (button widths and label height are measured from the
text, so nothing clips). The settings/setup processes and the tray still enable the
guarded process dark mode for menus and common controls. The OS file/folder pickers are
the system's own dialogs and follow the Windows theme.
`StartupFailure`'s own dialogs mirror this palette with local literals because the
Files test group compiles that file without the Ui sources; its two-button `Ask` sizes
its buttons and label the same measured way.

## Model store (`src/App/Models/`)

`ModelStore` takes a caller-selected root. `ModelCatalog.Load` uses the embedded
catalogue or a replacement at `<root>\models.json` that keeps the embedded speaker labeling
and Silero VAD pins (the reserved `diarization` and `vad` entries are replaced with the
built-in pins). The embedded catalogue includes seven ASR GGUFs (Cohere Transcribe 2B
Q8_0/Q4_K_M, Cohere Nano Q8_0/Q4_K_M, Nemotron Speech Streaming Q8_0, Parakeet Unified Q8_0,
Parakeet TDT 0.6B v2 Q8_0), an optional diarization GGUF, the pinned Silero VAD v6.2 GGUF, and
the Windows x64 transcribe.cpp 0.6.0 CPU/Vulkan bundle. All entries pin
HTTPS URLs, file sizes and SHA-256 hashes. Embedded ASR GGUF IDs match their
filenames without the extension, as used by the local resolver.

`Nemotron-3-Diarization-Q8_0.gguf` (108,664,384 bytes) comes from the
[Nemotron-3-Diarization GGUF repository](https://huggingface.co/handy-computer/Nemotron-3-Diarization-gguf)
under [OpenMDW-1.1](https://openmdw.ai/license/1-1/).
Its SHA-256 is `8bb6dbb3de10c94f2b413e83e0219f6a7c4a86e3a9be3074e2b46e17b9770028`.
`silero-vad-v6.2-F32.gguf` (1,241,056 bytes) comes from the
[silero-vad-v6.2 GGUF repository](https://huggingface.co/handy-computer/silero-vad-v6.2-gguf)
under [MIT](https://opensource.org/licenses/MIT); its SHA-256 is
`0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6`. It is an optional
model entry (not part of recommendation) downloaded through the normal verified pipeline
("Downloading Silero VAD…"); the local worker's optional VAD path is
`<root>\silero-vad-v6.2-F32\silero-vad-v6.2-F32.gguf`.
The Models and Meetings panes share the resumable downloader. The downloader creates a private
Windows DACL for the model folder and publishes the verified payload with the standard completion
marker. The speaker labeling model has no ASR recommendation or activation.

`ModelDownloader.Download` runs on the caller's thread and reports per-file
progress. It retries interrupted downloads from the original URL and retains
`.partial` files on cancellation or a stall. Files are published after SHA-256
verification, and `<root>\<id>\.complete` appears after every file verifies.
`ListInstalled` checks the marker and file sizes, with optional full re-hashing.

Download actions in Settings run on a background thread. The recommended
action checks Vulkan and VRAM in the hardware facts child. It ranks the eligible
models against current system memory and prefers Cohere 2B on Vulkan with at
least 4 GiB of VRAM budget, then Nano Q8, then Nano Q4 on memory-constrained
machines. Selecting **Use this model** saves the GGUF ID and notifies the tray.

Settings verifies an existing runtime before reusing it. For a new install, it
uses `%LOCALAPPDATA%\Murmur\runtime\transcribe-cpp-0.6.0` by default or
`<configured models root>\runtime\transcribe-cpp-0.6.0` when a Models folder
is explicitly set. The resolver still checks an explicit runtime path first,
then the resolved models root, then LocalAppData. If an older runtime path
shadows the new install, **Use this model** also selects the verified runtime.

The installer always uses the embedded runtime pin. The runtime and staging
folders are created with protected Windows DACLs granting full control to the
current user, SYSTEM, and Administrators. The bounded ustar/PAX reader rejects
links, special files, and unsafe paths. The installer verifies the archive and
checks all DLLs and the contract against `RuntimeSecurity` pins, then renames
the staged version directory into place on the same volume. Cancelled runtime
downloads can resume from their cached partial archive. A runtime folder that fails verification on
install (damaged, e.g. a library removed) is moved aside to a `<destination>.broken-<guid>` sibling and
reinstalled; if it cannot be moved (files in use), the verification error is reported instead.

Imports work offline. GGUF import reads little-endian v2 or v3 metadata and
copies the file by default. An opted-in hardlink shares changes with the
source when the filesystem supports it. Folder import copies the expected files
from a known layout. Deletion takes a model ID and refuses reparse points. It first renames the
model folder to a `.deleting-<guid>` sibling. NTFS refuses that while a file inside is open, for example
while a worker reads the GGUF during a load or another program has it open. The model then stays
installed and the error says it is in use. After the rename, the tree is deleted. Leftover
`.deleting-*` and `.import-*` folders are never listed and the next delete or import removes them (under
the store lock). A loaded model does not keep
its GGUF open: transcribe.cpp 0.6.0 reads it into memory.

A runtime that is otherwise verified is still not reused when other users can write to it (see the
worker's runtime ACL rule). In that case **Download recommended model** installs a private copy and
**Use this model** selects it. The Engine pane shows the same problem under the runtime folder.

## Settings window (`src/App/Settings/`, namespace `Murmur.App.Settings`)

Test file: `tests/App/SettingsTests.cs` (group `Settings`). Like Program.cs, this folder
composes other modules (Core, Models, Hardware, Ui); no other module references it.

**Processes.** `Murmur.exe --settings` (exact, case-sensitive, alone) opens the window in its
own process, which exits when the window closes, so the resident tray never loads the
settings UI. Main branches to it before the tray's argument check: no tray mutex, no
self-install, no desktop-integrity gate, no Claude. It is single-instance per session through
`Local\Murmur.Settings.<user SID>`; a second launch finds the visible "Murmur Settings" window
owned by a process with the same image name, restores and focuses it, and exits. Only this
process opts into per-monitor v2 DPI (`SetProcessDpiAwarenessContext(-4)`, falling back to
`SetProcessDpiAwareness(2)`); the tray keeps its system-aware setup. The form handles
`WM_DPICHANGED` itself: fonts are the system message font scaled by window DPI / system DPI,
pixel sizes go through `Px`, and built panes are rebuilt from disk. `Murmur.exe --hardware-summary`
prints `ModelsPane.Describe(HardwareProbe.Run())` to stdout and exits; the Models pane runs it as a
child so WMI and GPU driver libraries never stay loaded (in-process they added about 50 MB).

**Saving.** Every control saves as it changes (no OK/Apply); a "✓ Saved" label shows briefly.
`UpdateSettings` re-reads settings.ini, applies the one change, saves atomically
(`AppSettings.Save`) and posts `Murmur.SettingsChanged`. Shortcut changes are validated first
(`ShortcutValidation.Check`: dictation required, paste-last and meeting need a main key, no
conflicts) because `NormalizeShortcuts` would silently repair them. The Text pane saves the
whole `TextRules` (atomic) only when every non-blank row is within the TextPipeline limits
(phrase ≤ 200, replacement and snippet text ≤ 4000, ≤ 16 sounds-like per term, ≤ 2000 entries
per list); bad rows get a row error and nothing is written. Flags the pane does not show are
carried over from the loaded file. If text-rules.json cannot be read, the pane never writes it.
Autostart is written directly (`Autostart.Set` with this exe path, which is the tray's path).
On activation the window compares settings.ini, text-rules.json and history.dat write times and
reloads what changed, so tray-menu changes appear when the window is re-activated.

**IPC.** Registered window messages sent to the tray's message-only window
(`HWND_MESSAGE`, title `Murmur.TrayMessages.v1`, class `TrayMessageWindow`):

| Message | Sent with | Tray action |
|---|---|---|
| `Murmur.SettingsChanged` | PostMessage | reload settings.ini and text rules; re-apply `SettingsDiff.Compare(old, new)` |
| `Murmur.SuspendShortcuts` | PostMessage, wParam = settings PID | configure the hook with no bindings (or unregister the RegisterHotKey fallback). Resumes on `ResumeShortcuts`, when that process exits, or after 60 s. Ignored unless the PID is another process (never the tray itself) whose full image path equals the tray's (`IpcPeer.IsSiblingProcess`) |
| `Murmur.ResumeShortcuts` | PostMessage | re-apply the current shortcuts |
| `Murmur.HistoryDelete` | SendMessageTimeout (3 s), lParam = entry UTC ticks | `TranscriptHistory.Remove(ticks)`; result 1 when removed |
| `Murmur.HistoryClear` | SendMessageTimeout (3 s) | `TranscriptHistory.Clear()`; result 1 |
| `Murmur.UpdateNow` | PostMessage | the same as clicking Update Murmur in the tray menu (see Updates); the tray shows the result |
| `Murmur.SetupRequest` | PostMessage, wParam = action, lParam = setup window | see First-run setup; ignored unless the window is a top-level window titled `SetupProgram.WindowTitle` ("Murmur Setup") owned by another process whose full image path equals the tray's (`IpcPeer.IsSetupWindow`), so the tray's own message window and look-alike exes are refused |
| `Murmur.OpenTeachWord` | PostMessage | opens the tray-hosted Teach a word dialog, reusing the single warm local worker |
| `Murmur.OpenCorrectionReview` | PostMessage | opens the tray-hosted `CorrectionReviewDialog` for target-grouped Auto-Learn suggestions |
| `Murmur.OpenBackupRecovery` | PostMessage | opens the tray-hosted `BackupRecoveryDialog` for manual backup recovery/copy |

**Teach a word prefill (`WM_COPYDATA`).** History's Teach-from-transcript sends the selected preview text
(one line, at most `TextRules.MaxPhraseLength` characters) to the tray message window as `WM_COPYDATA`
(`dwData` magic `MRW1` = `0x4D525731`, UTF-16 payload, 3 s timeout via `SettingsIpc.SendTeachPrefill`).
The tray copies and re-sanitizes it (controls to spaces, trimmed, capped, never ending in half a surrogate
pair), posts `ShowTeachWordDialog(term)` to the UI thread (the sender blocks on the reply, so no dialog
opens inside `WndProc`), and replies 1 for a well-formed term; any other outcome falls back to
the plain `Murmur.OpenTeachWord` dialog, then the settings-process dialog. The term is never logged or
written to disk by the IPC code.

`SettingsDiff` flags: `Shortcuts` (dictation, mode, hold threshold, paste-last, meeting, mouse,
Esc) → hook `Configure` or fallback re-registration; `Engine` (mode only) → warm or unload as the
old menu did; `Overlay` → `PlaceAtTop`; `KeepHistory` off → clear and delete history.dat;
`HistoryLimit` → `TranscriptHistory.Limit`; `Paste` (auto paste, destination) → cancel a pending
paste; `Models` and `Local` (transcriber, local model mode/id, backend, style, local idle minutes, runtime
folder, live preview mode, speculative typing) → reconfigure the local engine; a transcriber change also unloads
Claude (Local only) or warms it as at startup (Auto/Claude only), and Claude only stops the local worker.
`Backups` (512) flags changes to `TakeBackupPolicy` or `TakeBackupRetentionDays`.
Idle minutes, private clipboard, Enter-after-paste, adaptive mic DSP, caret/context/learn toggles,
punctuation mode and live-preview settings are read live.

**History ownership.** The tray keeps history in memory and rewrites history.dat on every take,
so a write from the settings process would be lost on the next take (TranscriptHistory's lock is
in-process only). The window therefore reads history.dat read-only (DPAPI, same user) and asks
the tray to delete or clear. Only when no tray window exists does it edit the file itself.

**Panes.** General (autostart, Run setup again…, recording pill position, alerts on the pill, keep history +
limit, clear history, recent problems with Copy and Clear, logs folder) · Shortcuts (`RecorderBox` recorder + presets, mode with explanation, hold threshold
100–1000 ms, mouse side button, Esc cancels, paste-last and meeting recorders, inline conflict
error) · Paste (auto paste, destination, Enter after paste, private clipboard) · Engine (Transcriber
Auto / Claude only / Local only with a one-line explanation; Claude lifetime with idle minutes 1–240;
local engine: model preset Auto / Fastest / Best quality / Specific model (with resolved-model note), backend Auto / GPU
(Vulkan) / CPU, style Clean / Verbatim, adaptive microphone cleanup toggle, live preview Off / Caption pill / Type
live into the app / Both, speculative typing toggle, keep loaded 1–240 minutes, runtime folder with Change… and Use
default, and "Test local engine", which probes the GPU in a child, then loads the model in a worker child of the
settings process and transcribes a generated 1 s tone, reporting model, backend, load and run time; no microphone
audio) ·
Text (five clean-up toggles, `PunctuationMode` selector `FewerBreaks` / `Balanced` / `Minimal`, plus caret-aware
spacing/capitalization, context vocabulary and auto-learn correction suggestions with "Review suggested words…"
opening `CorrectionReviewDialog` via tray IPC; Replacements, Vocabulary and Snippets grids, Snippets with a Mid-dictation
column (`Anywhere`); vocabulary CSV import/export as `Term,SoundsLike1|SoundsLike2` with RFC 4180 quoting,
merged by term; Add word… and Teach a word…; a live Test tab that also notes "then presses Enter"; open the
rules file; a "Use voice commands and spoken corrections" checkbox, off by default, with the self-corrections toggle and the
Voice commands grid greyed out under it while it is off; the grid has phrases separated by `;`, on/off, Reset to defaults and a link to
Snippets for custom phrases) · Models (`ModelsDirectory` with folder picker, installed list
with size and delete, .gguf import with progress and cancel, disabled download button,
hardware summary) · History (search, list, preview, copy, delete, clear all; Add to vocabulary… from the button or the
right-click menu, with the text selected in the preview as the sounds-like spelling) · Stats (keep usage stats, words today/this week/all time,
average speaking speed, time saved at an editable typing WPM, dictation count, Claude/Local share, 30-day GDI bar chart, reset) · About (version
from the embedded `VERSION` resource, links, licenses note). Ctrl+Tab cycles sections. A row caption, inline
suffix or note belonging to a disabled control dims with it (`Theme.DisabledText`); General's **Clear history…**
is disabled while history is off; Engine's runtime folder shows the resolved path in Ink on its own line with any
problem (not found / unsafe ACL) on a separate red line below, wrapping at the pane width; the Stats bar chart
draws the last 29 days in Muted, today in Link blue with a "today" caption under the axis; the Shortcuts preset
combo has its own row below the shortcut, and an idle `RecorderBox` shows a muted "— click to record" hint after
its binding and is as wide as that text needs; Text's Remove selected buttons enable only when a real (non-new) row is selected, the tab control
is tall enough for the Vocabulary button bar to wrap its fifth button onto a second row, and the read-only Test
output is drawn in Muted on Sidebar so it cannot be mistaken for the editable input; History's preview shows a
scrollbar only when a transcript is selected, and the empty search cue banner is repainted in Muted (the native
cue colour cannot be set).

**Vocabulary edits from dialogs.** Add word, Teach a word and History's Add to vocabulary go through
`SettingsForm.AddVocabulary`: when the Text pane is built it merges into its grid and saves (so its next
save cannot drop the addition; a row with an error blocks it with a message), else
`VocabularyTeaching.AddToFile` writes text-rules.json and the tray is notified.

**Engine pane backup controls.** `Settings > Engine` (`SettingsPanes.cs`) adds a **Backup recordings** section
with the `TakeBackupPolicy` picker (`ArchiveAll` default / `FailuresOnly` / `Off`), retention days (1–30,
disabled when `Off`), and **Recover backups…**, which posts `Murmur.OpenBackupRecovery` to the tray (or
opens `<data>\backups` if no tray answers). `CorrectionReviewDialog` (`CorrectionReviewDialog.cs`) shows
target-grouped Auto-Learn suggestions (common words never pre-checked) and saves only on explicit **Save
selected**; `BackupRecoveryDialog` (`BackupRecoveryDialog.cs`) lists metadata only (no transcript text),
transcribes through the active local engine, and shows recovered text for manual review/copy only (never
auto-pastes or runs voice commands).

**Teach a word** (`TeachWord.cs`). The user types the word or phrase and records it up to five times
(`MaxAttempts = 5`; phrase mode uses `TestMaxMs = 5000` / `TestQuietMs = 900` and `RunRaw`). Text > **Teach a word…**
prefers `Murmur.OpenTeachWord` so the tray hosts the dialog and reuses the already-warm local worker; a local
fallback runs only when no tray answers. History's Teach-from-transcript reaches the same dialog through the
`WM_COPYDATA` prefill above, with the selected text as the starting word. Capture uses
`MicLevelMeter` + `TakeAudioBuffer` on the default microphone (no picker); `RecordingStopPolicy` stops at
3 s (5 s in test/phrase mode), or after 0.7 s (0.9 s in test/phrase mode) below about -45 dBFS once speech above about -39 dBFS was heard; a live `LevelBar` (Card
track, centred in its button row; all dialog buttons share one 30 px height) shows the level. Each recording is snapshotted, the buffer is discarded, and the samples are transcribed by a
`LocalTranscriber` owned by the dialog (a worker child of the settings process, configured from settings.ini
exactly like Test local engine, with the user's local style and no vocabulary boost), then zeroed
(`WordTeacher`). Silent recordings never reach the engine. Nothing is written to disk. The dialog prewarms
the model when it opens and disposes the worker when it closes. The settings process is used rather than
the tray because it already hosts this worker for Test local engine, needs no new IPC carrying audio, and
leaves the tray's engine and takes untouched. Without a usable runtime or model the dialog shows why and an
Open Models button. Attempts equal to the word (apart from case and punctuation) are shown as "already right"
and not added.

`ShortcutRecorder` (pure): modifier key-downs are tracked by side (extended flag for Ctrl/Alt,
scan code 0x36 for right Shift). A bindable main key completes a chord with side-agnostic
modifiers (`Ctrl+Space`). Releasing modifiers pressed alone records them with sides (`RCtrl`;
both sides → `Ctrl`). Esc cancels. Backspace alone clears (to `None` where allowed). The
recorder box takes keys through `WndProc` while recording (no dialog navigation), cancels on
focus loss or after 30 s. It cannot stop Windows acting on the Win key itself.

`AppSettings.ModelsDirectory`: an absolute folder (drive-rooted or UNC), or empty for
`ModelPaths.DefaultRoot(AppDataLocation.Root)` = `<data>\models`. Relative or multi-line values
load as the default.

The tray menu keeps only: status headers (one names the microphone Murmur records from, read in the
background and shown from the last answer), Start/Stop/Cancel dictation, Auto paste, Recent, Paste last dictation,
Settings…, Update Murmur (Update to X once a check found X), Run setup…, Install Claude Code
(when missing), Account (sign in, first-time setup, restart Claude engine), Quit.

## First-run setup (`src/App/Setup/`, namespace `Murmur.App.Setup`)

Test file: `tests/App/SetupTests.cs` (group `Setup`). Like Settings, this folder composes other modules
(Core, Audio, Models, Local, Meetings, Settings); no other module references it except Program's tray,
whose setup half lives in `Setup/TraySetup.cs` (`partial class TrayApp`).

**Process.** `Murmur.exe --setup` (exact, case-sensitive, alone) opens the "Murmur Setup" window in its
own short-lived process, branched in Main beside `--settings`: no tray mutex, self-install or Claude.
Single instance per session (`Local\Murmur.Setup.<user SID>`; a second launch focuses the window).
Per-monitor v2 DPI and `WM_DPICHANGED` handling as in Settings; every page rebuilds from the form's
state. The window is clamped to the monitor's work area and pages scroll. Colours and fonts come only
from `SettingsForm` members (`Ink`, `Muted`, `ErrorRed`, `SavedGreen`, `Surface`, `SurfaceAlt`, `Line`,
`Link`, `Warning`, `OnInk`, `CreateFont`), set on every control; buttons, check boxes and combos are
flat, and the step strip, level meter and progress bar are owner-drawn, so a theme change is one place.

**When it opens.** The tray reads two facts in its constructor, before it writes anything: whether
settings.ini existed and whether `murmur.log` existed in the data folder. `FirstRun.Decide`:
- settings say `SetupCompleted` → nothing. `AppSettings.Load` of a file without the key gives `True`
  (also for an unreadable file), so existing users are never sent through setup; the next save writes it.
- no settings.ini but a log → `MarkCompleted` (someone used Murmur on defaults): the tray saves
  `SetupCompleted=True`.
- otherwise, while `SetupPrompts < 2` → `Offer`: the tray increments and saves `SetupPrompts`, then starts
  `--setup`. A new install therefore gets setup on its first start and, if closed early, once more on the
  next start; after that only the tray menu ("Run setup…") and Settings > General ("Run setup again…").
- While an offered wizard is open the tray skips its own first-run dialogs (Install Claude Code
  question, sign-in welcome, launch balloon and pill); `GuideAccountStep` only notifies.
Background (autostart) starts follow the same rule. Closing the wizard early leaves the tray on defaults.

**Pages** (Back/Next; every page can be skipped; Next is disabled only on Meetings while recording is
switched on without the consent tick):
1. Welcome: what Murmur does, and privacy (audio goes to Claude only when Claude transcribes; local mode
   and meetings stay on the PC).
2. Transcriber: Auto (default) / Claude only / Local only, with the Engine pane's notes. Claude Code
   installed (✓ when `%USERPROFILE%\.local\bin\claude.exe` exists) and signed in (✓ only when the tray's
   `claude auth status` reports `"loggedIn": true` with exit 0). Install, Sign in, first-time setup and
   Check again ask the tray. When Claude is not ready, Auto/Claude only show advice and "Use Local only".
   Without a running tray the page says so and offers "Start Murmur" (it starts the tray exe).
3. Microphone: the Windows default capture endpoint's name (read on an MTA thread, no stream). A
   Bluetooth hands-free endpoint (enumerator `BTHHFENUM`, or a Hands-Free/HFP/AG Audio name) gets a
   quality warning. A `MicLevelMeter` runs only while this page is shown; nothing is recorded or kept.
   ✓ when `SpeechDetector` sees meter level ≥ 0.35 (about -39 dBFS) for 300 ms in total (ticks count at
   most 100 ms). Links to `ms-settings:sound` and `ms-settings:privacy-microphone`.
4. Offline model: `ModelsPane.Recommend` with the `--hardware-facts` child, plus the download size
   (model, and the runtime when no verified private runtime exists). Models folder with Change… and free
   space; when its drive has < 10 GB free, `DriveAdvice` suggests `<roomiest fixed drive>\Murmur\models`
   if that drive has ≥ 10 GB and more room. "Download now" runs `ModelsPane.InstallModel` (the same
   pipeline as Settings > Models: verified runtime, then the model, SHA-256 checked) with progress and
   Cancel (resumable). Success selects the model like **Use this model** and saves at once. ✓ when the
   store lists an installed model (marker and sizes) and `ModelsPane.RuntimeFailure` passes for the
   resolved runtime.
5. Shortcuts: dictation (`RecorderBox`), mode (Hybrid default), paste last; `ShortcutValidation.Check`
   against the meeting shortcut. "Press it now": a focusable box feeds its key messages (sided with
   `KeyTranslate`) to a `ShortcutMachine` with the chosen config; ✓ on `Start` (dictation) and
   `PasteLast`. While this page is shown and the window has focus the wizard posts `SuspendShortcuts`
   (renewed every 30 s and right after a recorder box resumes them) and `ResumeShortcuts` otherwise.
6. Meetings (optional): switch, folder (default `Documents\Murmur Meetings`) with Change… and Use
   default, free space, `SyncFolders.Detect` warning (env `OneDrive`, `OneDriveConsumer`,
   `OneDriveCommercial`; `%USERPROFILE%\OneDrive*`, `\Dropbox`, `\Google Drive`, `\iCloudDrive`; Dropbox
   `info.json` paths; a drive whose top folder is `My Drive` or `Shared drives`). `FolderCheck.TryWritable`
   creates and deletes a test file, and removes folders it created. The tray's consent text with a
   required tick (sets `MeetingConsentAcknowledged`), and the meeting shortcut.
7. Try it: saves the choices first so the tray uses them; a multi-line box; ✓ when text arrives in one
   change of at least two characters (auto paste or Ctrl+V; typing adds one at a time) or is typed live
   (`Keys.Packet`). Auto paste and Paste into are saved as they change, and so is "Show my words" while
   you speak (`LivePreview`; hidden for Claude only, which sends no words before the end).
8. Finish: Start with Windows (default on for a first run, else the current state), a ✓/✗ summary with
   Fix links to the page, Open Settings, Done.

**Saving.** `SetupChoices` holds the wizard's fields and a baseline; `ApplyTo` writes only fields that
differ from the baseline over a freshly loaded settings.ini (so tray menu or Settings changes made
meanwhile survive), `AppSettings.Save` writes atomically, the baseline moves, and `Murmur.SettingsChanged`
is posted. Saves happen on entering Try it, for its options, after a model download, and on Done
(which also sets `SetupCompleted=True` and calls `Autostart.Set`). Skipping meetings never withdraws an
earlier consent. `SetupCompleted`/`SetupPrompts` need no tray action (`SettingsDiff` ignores them).

**Tray requests.** `Murmur.SetupRequest` (wParam: 1 check Claude, 2 install Claude Code, 3 sign in,
4 first-time setup; lParam: the wizard's top-level window). The tray answers checks by posting
`Murmur.SetupClaudeStatus` (wParam `ClaudeStatus`: 0 Unknown, 1 NotInstalled, 2 SignedOut, 3 SignedIn,
4 Busy (account window open), 5 Installing) to that window after `claude auth status` on a pool thread
(the same `QueryClaudeAuth` that `CheckSignIn` uses; signed out also blocks Claude in `ClaudeHealth`).
Install starts the existing installer without the tray's question (the click is the consent); sign-in
and first-time setup use `RequestAccount` (`SetupIpc.Route`): install, sign-in and first-time setup are
refused while settings say Local only (reply Unknown), and sign-in/first-time setup reply Busy instead of
cancelling a take in progress or opening a second account window. Because of that, before asking for
install, sign-in or first-time setup the wizard saves a Claude-capable Transcriber choice over a saved
Local only (`SaveClaudeChoice`, then `SettingsChanged`, posted before the request so the tray reloads
first); its other choices still wait for Finish. The wizard re-checks when it is activated again (at most every
5 s) and polls for `claude.exe` while the installer runs. `MURMUR_SETUP_ISOLATED=1` makes the wizard act
as if no tray runs (layout checks beside a real tray).

## Usage stats (`src/App/Core/UsageStats.cs`, `src/App/Settings/StatsPane.cs`)

Local aggregates only; no transcript text is ever written. `UsageStats.Record` runs on the
delivery thread and only updates in-memory counters (microseconds) plus a debounced timer that
writes `stats.dat` next to `settings.ini` after about 1.5 s; `Dispose`/`Flush` save immediately.
The file is `MurmurStats 1`, an `A` all-time line and one `D yyyy-MM-dd` line per local day,
written with a temp sibling and atomic replace. The newest 365 local days are kept; older daily
buckets are trimmed on load/record, while all-time totals survive.

`AppSettings.KeepStats` (default true) stops recording when off; `StatsTypingWpm` (default 40,
clamp 10..200) drives the estimate. Settings > Stats is placed after History and reads the file
read-only, tolerating a missing, busy or corrupt file. It shows words today/this week/all time,
average words per minute, time saved versus typing (`words ÷ WPM − speaking time`), take count,
Claude/Local share and a GDI 30-day bar chart using the shared colours and fonts. Reset asks the
tray (`Murmur.StatsReset`) to clear and delete the file; without a tray it deletes the file
itself. Turning the toggle off stops recording and offers to delete the saved stats.

## Local engine (`src/App/Local/`, namespace `Murmur.App.Local`)

Offline speech recognition on transcribe.cpp **0.6.0** (pinned: `contract.json` version
`0.6.0`, header hash `bbf5386cbd965136`), always in a child process. References no other
App module; the caller passes paths, a hardware key and settings in. Test group `Local`
(`tests/App/LocalTests.cs`); the test exe is also the worker host (`--asr-worker` runs the
real worker, `--fake-worker <mode>` runs the real worker loop with a scripted engine).
`MURMUR_LIVE_ASR=1` adds a live run against `D:\murmur-dev` (override with
`MURMUR_ASR_RUNTIME`, `MURMUR_ASR_MODELS`, `MURMUR_ASR_WAV`; `MURMUR_LIVE_VALIDATE=1` also
runs the Vulkan validation). The real-time preview benchmark uses Nano on Vulkan, or on the CPU with
`MURMUR_LIVE_PREVIEW_CPU=1`; it also prints how much live typing would have to repair after key-up.
Set `MURMUR_LIVE_PREVIEW_ONLY=1` to limit the live run to that benchmark or
`MURMUR_LIVE_PREVIEW_2B=1` to benchmark Cohere 2B. The default runtime is
`D:\murmur-dev\runtime-private\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan`.
`RuntimeInstaller` installed it with a private DACL, because the worker refuses a runtime that
other users can write.

### Process and transport
- `Murmur.exe --asr-worker <pipe-name>` calls `AsrWorkerMain.Run(args)` (pipe name = last
  argument, `[A-Za-z0-9._-]{1,100}`). `StartupArguments.IsAsrWorker` (exactly `--asr-worker <name>`,
  case-sensitive) is the first check in `Main`: no tray, mutex, self-install, DPI, window or COM UI.
  The worker opts out of Windows 11 EcoQoS execution-speed throttling (`SetProcessInformation`
  ProcessPowerThrottling, best-effort) so it is never parked on efficiency cores on battery or
  Battery Saver.
- `Murmur.exe --hardware-facts` (exact, alone) runs `HardwareProbe` and prints `LocalHardwareFacts`
  (`vulkan=0|1`, `integrated=0|1`, `freeVramMiB`, `key=<GPU name>|<vendor:device>` or `cpu|<CPU name>`).
  The tray runs it
  as a child on the first local use and caches it for 30 minutes, so WMI and GPU driver libraries never
  load in the tray. `IntegratedGpu` marks unified-memory GPUs (e.g. Intel Arc 140V) whose Vulkan
  weights count fully against system RAM; integrated GPUs report less than the 2B threshold.
- The **client** (`AsrClient`) creates a named pipe `murmur-asr-<guid>` (one instance, ACL =
  current user only), starts the worker, and waits for it to connect. Both ends use
  overlapped handles (a synchronous handle serialises the reader thread and the writer).
- Parent death: the kernel closes the pipe, the worker's reader thread sees EOF and calls
  `TerminateProcess` on itself (exit 3) without waiting for native code.
- Worker exit codes: 0 shutdown, 2 bad arguments or no connection in 10 s, 3 parent gone,
  4 corrupt framing, 5 idle exit, 86 memory guard.

### Framing
`u32 LE length` (type byte + payload, 1..64 MiB) `| u8 type | payload`. Payload fields are
little-endian; strings are `u32 byte length + UTF-8` (invalid UTF-8 is rejected); bools are
0/1; enums are range-checked; trailing bytes are an error except documented trailing
legacy-compatible extensions. A bad length prefix cannot be
resynchronised: the worker sends `ErrorReply` and exits 4. A bad payload gets an `ErrorReply`
and the worker keeps serving. PCM travels as Int16 by default (`format=1`); direct Int16
sources (`short[]` slices or `Int16SegmentWriter` borrowed segments) stream with no float[] or
combined short[] allocation, and large frames stream through one pooled per-thread 64 KiB
scratch buffer (`WireScratch`, below the 85 KB LOH threshold).

| Type | Request | Reply |
|---|---|---|
| 0x01 Hello | `u32 protocol(=1), str runtimeDir (absolute), u32 idleExitSeconds` | 0x81 `i32 error, str msg, u32 protocol, str runtimeVersion, str commit, i32 pid` |
| 0x02 Load | `str modelPath, u8 backend(0 cpu, 1 vulkan), i32 threads(0 auto), u8 style(0 clean, 1 verbatim), u8 timestamps(0 none, 1 word), u32 memoryLimitMB(0 default), u8 maxSystemRamPercent(0 = 90), bool allowCpuFallback, bool integratedGpu, str vadModelPath` | 0x82 `i32 error, str msg, str backendUsed, bool fellBackToCpu, str arch, f64 loadMs, bool vocab, bool style, u64 privateBytes, bool supportsStreaming, i64 maxAudioMs` |
| 0x03 Transcribe | `u64 id, u8 format(0 f32, 1 s16), u32 rate(=16000), u32 samples(<= 10 min), bytes pcm, str[] vocabulary(<= 1024), bool hasOverrides, u8 style(0 clean, 1 verbatim), u8 timestamps(0 none, 1 word)` | 0x83 `u64 id, i32 error, str msg, str text, bool suspect, bool truncated, i32 chunks, f64 runMs, f64 audioMs, str backend, u64 peakPrivate, u32 n, (i64 t0Ms, i64 t1Ms, str word) x n` |
| 0x04 Cancel | `u64 id` (reader thread; no reply; aborts a matching active Transcribe/Preview/StreamFeed/StreamFinalize, and answers a matching queued coalesced Preview with `Cancelled`) | none |
| 0x05 Unload | empty | 0x85 `i32 error, str msg` |
| 0x06 Status | empty (answered on the reader thread, even while busy) | 0x86 `i32 error, str msg, u8 state(0 empty, 1 loaded, 2 busy), str model, str backend, u64 private, u64 workingSet, u64 peakPrivate, i64 idleMs, i32 pid` |
| 0x07 Shutdown | empty | 0x87 `i32 error, str msg`, then exit 0 |
| 0x08 Diarize | `u64 id, str modelPath, str systemWavPath, u8 maxSystemRamPercent` | 0x88 `u64 id, i32 error, str msg, i64 audioMs, f64 runMs, u32 n, (i64 startMs, i64 endMs, i32 speakerId) x n` |
| 0x09 Preview | `u64 id, u64 revision, i64 windowStartMs, u8 format(0 f32, 1 s16), u32 rate(=16000), u32 samples(<= 30 s), bytes pcm, str[] vocabulary(<= 1024), bool bypassVad, u8 styleOverride(0 loaded, 1 clean, 2 verbatim)` | 0x89 `u64 id, u64 revision, i64 windowStartMs, i32 error, str msg, str text, bool aborted, f64 runMs, f64 encodeMs, f64 audioMs, u32 n, (i64 t0Ms, i64 t1Ms, str word) x n, f64 melMs, f64 decodeMs, bool vadUsed, bool vadHasSpeech, i64 vadTrailingSilenceMs` |
| 0x0A StreamBegin | `u64 id, bool hasOverrides, u8 style, u8 timestamps, str[] vocabulary(<= 1024), i32 attContextRight(=6), i32 bufferedLeftMs(=5600), i32 bufferedChunkMs(=320), i32 bufferedRightMs(=320), i32 moonshineMinDecodeIntervalMs(=120)` | 0x8A StreamUpdate: `u64 id, i32 error, str msg, str committedText, str tentativeText, str fullText, i32 revision, f64 runMs, bool isFinal, bool isDelta, i32 committedBaseLength, str committedDelta` |
| 0x0B StreamFeed | `u64 id, u8 format(0 f32, 1 s16), u32 rate(=16000), u32 samples(<= 10 min), bytes pcm` | 0x8B StreamUpdate (same layout; `isDelta` replies carry only the extension past `committedBaseLength`) |
| 0x0C StreamFinalize | `u64 id` (empty legacy payload = id 0) | 0x8C StreamUpdate (`isFinal=true`, always full snapshot) |
| 0x0D StreamReset | empty | 0x8D StreamUpdate (`Ok`, empty snapshot) |
| — | any request before Hello, unknown type, bad payload | 0x8F `i32 error, str msg` |

Trailing legacy-compatible fields default as documented on decode: `Load` `integratedGpu`
(false) and `vadModelPath` (none); `Preview` `bypassVad` (false) and `styleOverride` (0);
`PreviewReply` VAD fields (false/false/0). `Transcribe`'s `hasOverrides`/`style`/`timestamps`
apply style and word timestamps to that run only without reloading; `Load` style/timestamps are
the defaults when no override is present. Stream extension values must be ≥ -1.

Error codes (`AsrError`): 0 Ok, 1 Protocol, 2 NotLoaded, 3 ModelNotFound, 4 RuntimeMissing,
5 AbiMismatch, 6 VersionMismatch, 7 LoadFailed, 8 InsufficientMemory, 9 BackendUnavailable,
10 BackendLocked, 11 RunFailed, 12 Cancelled, 13 MemoryLimit, 14 BadAudio,
15 RuntimeVerificationFailed; client only: 16 Timeout, 17 WorkerCrashed, 18 WorkerStartFailed;
19 NotInitialized.

### Worker rules
- **Native loading & runtime pinning:** every native file in the transcribe.cpp 0.6.0 Windows
  x86_64 cpu+vulkan package (`transcribe.dll`, `ggml.dll`, `ggml-base.dll`, `ggml-vulkan.dll`,
  all 9 `ggml-cpu-*.dll` ISA variants, and `contract.json`) has its SHA-256 pinned in code
  (`RuntimeSecurity`). Before loading, the worker rejects non-local/UNC/device/reparse-point
  paths, clears `GGML_BACKEND_PATH`, rejects unexpected `*.dll` files in the runtime folder,
  opens every pinned file with `FileShare.Read` only (no write/delete sharing) to mitigate
  TOCTOU, verifies handle attributes and SHA-256 hashes, restricts the DLL search path via
  `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_USER_DIRS)` +
  `AddDllDirectory(verified dir)`, and loads `ggml-base.dll`, `ggml.dll`, and `transcribe.dll`
  by absolute path via `LoadLibraryExW` while keeping the read-only handles open (backend DLL
  handles remain open until `transcribe_init_backends_ex` completes). Loaded module paths are
  re-checked with `GetModuleFileNameW`, followed by `contract.json`, `transcribe_version()`,
  and `transcribe_abi_struct_size` checks. The worker records the runtime as loaded only after
  every check passes. On a failure it frees the handles it loaded, so a later Hello runs every
  check again. Any verification mismatch returns `RuntimeVerificationFailed` ("Local engine
  runtime failed verification"), and Auto mode treats local as unavailable.
- **Runtime ACL (fails closed):** after the hashes match and before any DLL loads, the worker
  checks the owner and DACL of the runtime folder and of every pinned file. It refuses the runtime
  with `RuntimeVerificationFailed` when any principal other than the current user, SYSTEM,
  Administrators or TrustedInstaller owns it or has write, append, delete, change-permissions or
  take-ownership rights. It also refuses when the ACL cannot be read. The reason: the pinned DLLs
  import MSVCP140/VCRUNTIME140 (and vulkan-1) through the search path, which checks this folder
  before System32, and ggml enumerates `ggml-cpu-*.dll` here. The unexpected-DLL check is only a
  snapshot, so another local user could plant a DLL after it runs. The message names those
  principals and says to use **Download recommended model** in Settings > Models, which installs
  into a private-DACL folder, or to remove write access for other users. The log callback
  delegate is pinned for the process.
- **Backends:** `transcribe_init_backends_ex` runs once, at the first Load: CPU-only mask for a
  CPU load (the Vulkan driver never loads), CPU+Vulkan for a Vulkan load. Backend verification
  locks stay held until init succeeds. A later Load that needs a backend outside the mask returns
  `BackendLocked`; the client restarts the worker. `backendUsed` comes from
  `transcribe_device_get_info(model device).kind`. A Vulkan load prefers a discrete Vulkan device
  (`TRANSCRIBE_DEVICE_TYPE_GPU`) before falling back to the first Vulkan device, so an iGPU never
  wins by registry order. A Vulkan load failure, or a backend error mid-run, reloads on CPU when
  `allowCpuFallback`.
- **RAM gate before Load:** projected system RAM (used + `MemoryGate.EstimateLoadBytes(size,
  backend, integratedGpu)`: CPU = file size + 384 MiB; Vulkan = file size / 8 + 384 MiB; unified
  memory iGPU Vulkan = file size + 384 MiB because shared VRAM counts against RAM) must be ≤
  `maxSystemRamPercent` (default 90), else `InsufficientMemory`. One model per worker.
- **Chunking & recovery:** every native call is ≤ 35 s (hard cap; the engine refuses more).
  Cohere models (`arch` starts with `cohere`) and models reporting `maxAudioMs ≥ 34 s` chunk at
  34 s; everything else keeps 30 s. Cuts are at a quiet split (`AudioChunker.FindQuietSplitWithSilence`,
  preferring the middle of a ≥ 200 ms quiet run, else the lowest-energy 100 ms window in the last 5 s)
  before the limit (the same rule as Cohere's internal chunker); each chunk records `SeamSilenceMs` and is
  fed with 0.25 s of padding on both sides. Text is joined dropping up to 3 leading words of the next chunk
  that repeat the previous tail (`TextJoin.Join(prev, next, seamSilenceMs)` repairs premature seam periods
  when measured silence < 350 ms, while preserving abbreviations, internal dots, digits and calendar words);
  word timestamps are kept by midpoint inside each chunk's own core range. `LocalTranscriber.PlanRequestChunk`
  applies the same quiet-split + evidence-based seam join for >10 min direct Int16 requests. A truncated or suspect chunk triggers one bounded recovery: split it at the quietest
  point in its middle 40% and decode both halves; accept only when both halves are clean,
  neither empty side contains speech-level sound, the joined word count is at least the chopped
  count and ≤ 6 words/s + 12, and no more than the halves' combined words. A `BackendUnavailable`
  chunk error on a fallback-allowed Vulkan load reloads on CPU once and retries that chunk.
- **Serialised runs:** one work thread runs Hello/Load/Transcribe/Diarize/Preview/Stream* and
  Unload in order. `Status` and `Cancel` are answered on the reader thread even while busy. A
  queued `Preview` is coalesced: only the newest pending window is kept and the dropped frame
  gets a `Cancelled` reply. `Transcribe`/`Diarize`/`Load`/`Unload`/`Shutdown`/`Stream*` preempt
  queued previews, and in-flight previews are aborted by `Cancel(previewId)`, those requests, or
  the client's key-up preview cancellation.
- **Offline preview:** reuses the loaded model and its main `transcribe_session` (no second
  preview session or headroom; `MemoryGate.PreviewSessionHeadroomMB` is kept only for API
  compatibility) and resets any active native stream first. `styleOverride` applies 0 loaded /
  1 Clean / 2 Verbatim to that preview only. With the pinned Silero VAD loaded and `bypassVad`
  false, the worker runs Silero first and skips the decode only when VAD succeeded, reported no
  speech, and the audio has no speech-level sound; VAD failure never counts as silence, and
  `bypassVad` (Vulkan shader warm-up) forces a real decode. Words are offset by
  `windowStartMs` and trimmed to guarded text.
- **Silero VAD:** optional pinned `silero-vad-v6.2-F32.gguf` (`VadModelPin`/`LocalModels` path
  `<models root>\silero-vad-v6.2-F32\silero-vad-v6.2-F32.gguf`, 1,241,056 bytes, SHA-256
  `0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6`, MIT). `EnsureVadLoaded`
  validates the folder and size+SHA-256 under a read lock, then loads on CPU with 2 threads on
  ≥ 4-core machines (1 otherwise); VAD success never gates the ASR load. Defaults: threshold
  0.5, MinSpeechMs 120, MinSilenceMs 100, SpeechPadMs 30. The abort callback is wired into
  native VAD runs; a result-read failure is a VAD failure (`Ok=false`), never success-shaped
  silence. Final `Transcribe` decodes only `[first speech − 250 ms, last speech + 250 ms]`
  (clamped); no speech with peak below -44 dBFS returns empty `Ok` without a decode, loud audio
  the VAD missed still decodes, and failed VAD falls back to the full untrimmed clip. Margin
  fast-skip: a tight single-chunk take (2..34 s) whose first AND last 450 ms each hold ≥ 4
  speech-level (-36 dBFS) 20 ms frames with > 1.35 max/min RMS modulation (hum/fan guard) skips
  the VAD pass because the trim span would already be the whole clip. Preview reports
  `vadUsed`, `vadHasSpeech` and `vadTrailingSilenceMs` (returning `Ok` empty text for silent
  windows), and Silero silence overrides activity pause state in live preview, where it also tells which pause
  the window shortens.
- **Native streaming:** `StreamBegin` lazily creates a dedicated `streamSession` on the same
  loaded model and applies the optimal family extension accepted on the STREAM slot: Parakeet
  Streaming `att_context_right=6`, Parakeet Unified buffered stream 4000/240/240 ms on Vulkan
  (default 5600/320/320 on CPU or when explicit values differ), Moonshine Streaming min decode
  interval 120 ms; `CommitPolicy = TRANSCRIBE_STREAM_COMMIT_AUTO`. `StreamFeed` returns native
  committed/tentative/full text. The worker emits incremental replies (`isDelta=true`,
  `committedText`/`fullText` empty, `committedDelta` = extension past `committedBaseLength`)
  when committed text extends a non-empty previous snapshot, resetting the base on
  Begin/Reset/Unload/errors; `StreamFinalize` returns a full snapshot (`isFinal=true`).
  `StreamReset` clears stream state. Any offline `Run`/`RunPreview` resets an abandoned active
  stream first. Stream errors map to `BackendUnavailable`, `BadAudio`, `Cancelled`,
  `InsufficientMemory` or `RunFailed`.
- **Speaker labeling:** Hello checks for the pinned DLL's DIARIZE exports. Diarize unloads any
  ASR model and VAD, and uses CPU with the existing RAM gate (90% maximum projected physical
  use) and private
  memory watchdog. It verifies the built-in model size and SHA-256 under a read lock before native
  load, checks the file and folder for untrusted write access, and rejects links. The worker reads the
  canonical finalized s16 `system.wav` in 30 s blocks into one native session using the default
  offline preset (30.4 s lookahead). It frees the model and session before replying. Cancel uses the
  request ID and the native abort callback. The client timeout is the load budget plus three times
  the WAV duration. The next speech transcription reloads its ASR model.
- **Repetition guard:** a 3+-word n-gram repeated ≥ 4 times in a row marks the reply `suspect`
  and cuts the chunk text after the first copy; word timestamps are trimmed to the guarded text
  so live commit never emits words the guard already stripped.
- **Private-commit memory guard:** private bytes are sampled every 200 ms. The default cap is
  `memoryLimitMB` when set, else `MemoryGate.MaxPrivateBytes(modelBytes, backend,
  integratedGpu)`: 3584 MiB for model files > 1 GiB, else 1536 MiB, with Vulkan WDDM mirror
  headroom `file size + 1024 MiB` because WDDM mirrors VRAM allocations into private commit
  (Cohere 2B Vulkan peaked at 3.6 GB private with ~0.2 GB resident). Models up to 1.6 GiB
  (`CompactModelMaxBytes = 1717986918`, e.g. Cohere 2B Q4_K_M) cap instead at 2304 MiB on CPU
  and 3328 MiB on Vulkan (measured Arc 140V peak ~2780 MiB private / 2092 MiB working set);
  `integratedGpu` does not lower the cap. Over the cap, `memoryTripped` stops the native run via
  the abort callback between decode steps, unloads model and VAD, and replies `MemoryLimit`;
  if still over after 5 s continuous (`GuardGraceMs = 5000`, e.g. stuck in the encoder) the
  worker kills itself (exit 86, which the client reports as `MemoryLimit`).
- **System RAM watchdog:** the guard thread also reads `GlobalMemoryStatusEx` every 200 ms while
  a model is loaded. At continuous ≥ 93% system RAM (`CriticalSystemMemoryPercent = 93`), an
  idle loaded model is queued for immediate unload so RAM returns to Windows; a busy run trips
  the abort flag at once and escalates to exit 86 only after 5 continuous seconds at ≥ 93%. A
  transient external spike recovers: once below 90% while idle and private bytes are under the
  cap the trip flag clears without poisoning later runs; Load/Unload reset it too.
- **Idle exit:** no request for `idleExitSeconds` (worker default 1800; client sends
  idle-unload + 60 s) → unloads model/VAD and exits 5.
- Cohere models get `language = "en"`; style is set only when the model supports it;
  vocabulary goes only to models that support it, minus terms with `: @ / \` (they break
  Parakeet's boosting), at most 256.
- Transcript text is never logged; native WARN/ERROR lines go to the worker's stderr, which
  the client drains and discards.

### Client (`AsrClient`, never throws to the caller)
- `Load(request)`, `Prewarm(request)` (background start + load; call when a take starts),
  `Transcribe(float[] / short[] slice / Int16SegmentWriter, vocabulary, style, timestamps)`,
  `Preview` (float / Int16 / Int16SegmentWriter; `bypassVad`, `styleOverride`), `StreamBegin`,
  `StreamFeed` (float / Int16 / Int16SegmentWriter), `StreamFinalize`, `StreamReset`,
  `CancelPreview()`, `Cancel()` (any thread), `Status()`, `Unload()`, `Stop()` (Shutdown, then
  kill), `Dispose()`.
- Timeouts: connect + Hello 15 s, Load 180 s, Transcribe `max(10 s, 3 × audio length)`;
  StreamBegin ≥ 30 s, StreamFeed `max(10 s, 3 × chunk audio)`, StreamFinalize 15 s, control 5 s.
  No reply in time → the worker is killed and `Timeout` returned. On Timeout, WorkerCrashed or a
  client-detected Protocol error for a non-streaming request, the client restarts the worker
  once, reloads the last model and retries; `Restarted` is set. A request the worker rejected
  with an `ErrorReply` is returned as is: the worker is still serving, so it is not restarted.
  A Transcribe that answers `NotLoaded` (the worker dropped its model, e.g. under RAM pressure) reloads
  the last load and retries once in place. `MemoryLimit` and `Cancelled` are not retried by the client
  (`LocalTranscriber` may retry a `MemoryLimit` once on CPU; see Vulkan validation). A slow Preview does
  not kill the worker: at its timeout (default 8 s at callers) it cancels the preview, waits 2 s for the
  aborted reply, returns `Timeout`, and kills only on a hang. Stream rounds are not auto-retried; a delta-base
  mismatch or a segment writer that breaks framing invalidates/kills the stream
  (`streamInvalidated` rejects further feeds with `Protocol` until `StreamBegin`/`StreamReset`).
- Delta reconstruction: the client keeps `lastClientStreamCommitted` and applies
  `committed = base + committedDelta`, `full = join(committed, tentative)`, verifying
  `committedBaseLength == lastClientStreamCommitted.Length`; any mismatch fails safe rather than
  splicing wrong text. `StreamBegin` mints a fresh request id so caller revision counters never
  collide with request ids.
- NaN and infinite samples are replaced with 0 before sending (the worker rejects them); the
  caller's buffer is not changed. Direct Int16 paths never materialize a float array.
- Idle policy (`AsrIdlePolicy`): after `IdleUnload` (default 5 min) without a request the
  worker is stopped, so all its memory returns to the OS; the next Transcribe restarts it and
  reloads the last model. The idle timer is armed only while a worker runs (30 s check).

### Backend validation (`BackendValidator`, `BenchStore`)
`Validate(client, modelPath, wavPath, expectedText, hardwareKey, modelsRoot, threads)` runs
the first 5 s of a caller-provided WAV (16 kHz mono s16; no user audio in the repo) on Vulkan
with fallback disabled, twice (the second, warm run is timed). Empty output, normalised WER
> 0.5 against `expectedText` (or against the CPU transcript when none is given), a crash or a
load on the wrong backend marks Vulkan `bad`, and the recommendation is CPU. Results go to
`<modelsRoot>\bench.json`: `hardwareKey → model id (file name) → "cpu"|"vulkan" →
{Status, LatencyMs, LoadMs, Wer, Reason, CheckedUtc}`. A corrupt file is ignored. At any level,
a `null` or non-object value counts as absent. A `bad` Vulkan record stops applying after
`BenchStore.BadRecordTtl` = 7 days (`IsBadExpired`/`IsBadUnexpired`); a missing or unparseable
`CheckedUtc` is treated as unexpired so records from older builds stay in force.

### Tray integration (Phase 5b)

Pure pieces live in `LocalSelection.cs` (tested in group `Local`); `LocalTranscriber` is the tray-side
controller; Program wires them.

- **Models without the store marker.** `LocalModels.Scan(root)`: every non-link, non-dot-named folder directly
  under the models root that holds exactly one `.gguf` is a model; pinned diarization and Silero VAD files are
  skipped. Dot-named folders are the store's work
  folders (`.import-*`, `.deleting-*`); its id is the file name without extension (the
  bench.json key). Tier by name: `cohere-transcribe` + `nano` → Nano, `cohere-transcribe` → 2B,
  `parakeet` or `nemotron` → Parakeet, else Other. `LocalModels.FindVadModelPath(root)` returns the
  optional pinned VAD path. Pointing `ModelsDirectory` at `D:\murmur-dev\models` works.
- **Runtime.** `LocalRuntime.Resolve(setting, modelsRoot)`: the configured folder only, else
  `<models root>\runtime\transcribe-cpp-0.6.0`, else `%LOCALAPPDATA%\Murmur\runtime\transcribe-cpp-0.6.0`
  (no parent-directory fallback). Relative, UNC/network, device, and reparse-point paths are rejected.
  A candidate counts when it, or exactly one of its non-reparse-point subfolders (the release zip's
  platform folder), holds a non-reparse-point `transcribe.dll`. Future runtime downloads (Phase 6c)
  must verify the pinned tarball SHA-256 and satisfy the same per-DLL pins.
- **Model presets** (`LocalModelPreset`, setting `LocalModelMode`). `Auto` / `Fastest` /
  `BestQuality` / `Specific`, wired from Settings > Engine; selection never depends on battery/AC
  state. Only `Specific` pins `LocalModelId` (case-insensitive; a stale id falls back to Auto with
  a "chosen model not found" reason; the legacy 5-arg `Resolve` maps non-empty modelId to
  Specific and empty to Auto; a pre-preset settings file with an explicit model id loads as
  Specific). `Auto` picks compact Cohere 2B (Q4_K_M preferred, any ≤ 1.6 GiB 2B otherwise) on
  Vulkan when usable, not bad, and projected RAM stays within 85%; else CohereNano → Parakeet →
  Other → compact Cohere 2B. `Fastest` prefers streaming-native models first
  (`parakeet-unified-en-0.6b`, then `nemotron-speech-streaming-en-0.6b`), then the same order.
  `BestQuality` allows a > 1.6 GiB Cohere 2B only on a discrete GPU with free VRAM ≥ 4096 MiB and
  a Vulkan-not-bad model within 85% projected RAM; else compact Cohere 2B, then Nano → Parakeet →
  Other. In Auto/Fastest a > 1.6 GiB 2B is eligible only when it is the sole installed model (and
  BestQuality also falls back to a sole installed 2B). Projected RAM uses
  `MemoryGate.EstimateLoadBytes` with `IntegratedGpu` (shared VRAM counts fully) and discounts a
  model already resident in the worker to zero. Backend per chosen model: forced backend wins
  (even over a bad mark), else Vulkan when usable, not bad, and (2B or free VRAM unknown or ≥
  1536 MiB), else CPU. Within a tier the largest file wins (Q8_0 before Q4_K_M).
- **Policy** (`TranscriberPolicy`). Auto = Claude allowed + local allowed; Claude only = Claude;
  Local only = local. `RouteAtStart`: Claude when allowed and usable; else local when allowed and ready;
  else Claude if allowed (it reports its own problem); else None ("No local model installed"). Local only
  never starts Claude. `ShouldRescue` needs local allowed and ready, no user cancel, ≥ 0.3 s of audio and
  sound (some 100 ms window above about -45 dBFS), so silence never reaches a model.
- **Claude usable at take start** (Program): `claude.exe` exists, no account window open,
  `NetworkInterface.GetIsNetworkAvailable()`, and `ClaudeHealth`: sign-in/setup needed (from the
  `auth status` check or an engine failure) blocks Claude until the account window closes, Claude is
  installed, or a Claude take returns text; a Claude take failure while the local engine is ready, or a start that never
  reached listening while the engine was Stopped/Faulted, blocks it for a 3-minute cooldown.
- **Capture from the press.** Murmur's mic capture now starts when the take starts, in every mode, so the
  rescue copy holds the whole take; it stops at stop/cancel/end, not when Claude leaves Recording.
- **Local take.** Overlay shows Recording at once; ids start at 1,000,000,000 so they never match an
  engine id; `LocalTranscriber.Prewarm` loads the model + VAD in the background and warms Vulkan
  shaders once per model/backend/worker generation with a silent preview (`bypassVad=true`; only
  `!vadUsed` counts as warmed). Stop → one isolated `TakeAudioBuffer.SnapshotInt16()` (no float32 copy
  in the tray) → `TranscribeInt16` (direct Int16 wire, no float[] on either hop) on a pool thread →
  posted back → the same `DeliverTake` path as Claude (text rules, clipboard, auto paste, history,
  buffer discard). Long takes can reuse the background chunk cache or a speculative pause decode (see
  Offline live preview). Takes over 2 minutes set the tray tooltip to "Transcribing locally..." while
  the overlay shows Working. Failures keep the audio for rescue (10 min) and show "Local transcription
  failed: …" or "No speech heard". Cancel cancels the run in flight (cancel epoch; Esc never cancels a
  diarizing pass).
- **15-minute cap.** At 14 min the recording pill shows the alert `OneMinuteLeft`. With pill alerts off it shows
  `SetRecordingWarning("1 min left")` (both re-applied after any `ShowMode(Recording)`) and only then the tray notes to pause at 15 min until recording shows again. At
  15 min, if speech is still present (take activity: a speech frame with under 10 s of trailing silence,
  or the latest running-preview Silero verdict hears speech with under 10 s of trailing silence) and the
  session is unlocked on the default-input desktop, the take finishes with a "· continued at 15 min" note
  and a fresh take is queued reusing the capped take's target window/focus; the mic stops with the old
  take, so speech between the two takes (final transcription, delivery and return) is not recorded. When the
  user was in the middle of an edit at that moment (`TakeTarget.EditUnfinished`), the caret is not put back
  and the fresh take types nothing live, as its caret stands in the edit; its text comes at its end.
  Otherwise it auto-finishes with a "· auto-finished at 15 min" note and does not continue (a forgotten microphone
  stays off; no silence auto-stop). A shortcut/tray stop press while a cap continuation is queued clears
  it instead of starting another take; in Hold/Hybrid the still-held trigger's release ends the
  continuation (or clears it if it has not started yet).
- **Auto fallback.** At the press, if Claude is not usable and local is ready, the whole take runs locally.
  A Claude take that fails while the user is still speaking continues on the local engine (mic keeps
  running). After the stop, a failed, discarded ("no speech") or empty Claude take is rescued: 
  `KeepForRescue` + `TryGetRescueAudio` → local transcription. Stopping while Claude never started
  listening also transcribes Murmur's copy. A transcript that only text rules emptied is not rescued.
  Rescued results show "Copied · transcribed locally" / "Pasted · transcribed locally"; the first rescue in
  a session also shows a tray note with Claude's reason. Auto never keeps a model loaded "just in case":
  the worker starts only for a take that runs locally.
- **Lifetime.** The worker exits after `LocalIdleMinutes` (AsrClient idle policy) or on quit; changing the
  runtime folder or idle minutes replaces the client.
- **Threading.** `LocalTranscriber.Configure` publishes the new config without
  waiting for the engine lock, which a load or run can hold for up to 180 s. It drops an idle stale worker
  only when that lock is free. Each `Transcribe`/`TranscribeInt16` and `Prewarm` reads the config once when it
  starts; the next call replaces the worker when the process settings changed. `Prewarm` also runs
  `WarmVulkanShaders` once (`WarmedKeyFor(loadedKey, workerGeneration)`); a restarted worker has a new
  generation and warms again. The load key is model path + backend + VAD path; style/timestamps are per-run
  overrides and never reload. `EnsureLoaded` passes `IntegratedGpu` and the optional `VadModelPath`.
  `Cancel()` increments the cancel epoch and cancels every call that started before it, whether running or
  waiting (except a `Diarize` pass); a call that starts later never clears that cancel. `CancelPreview()`
  aborts an in-flight preview. `Stop()` disposes the client and drops load state. Local only unloads Claude and
  never warms it. `RecycleAfterResume()` (single-flight, on the thread pool) replaces a running worker
  after sleep/resume, clears load/warmed state, sets the one-take Vulkan strike exemption below, disposes
  the stale worker outside the gate and prewarms a fresh one; a stopped or idle-unloaded engine is left
  alone. `NoteWorkerModelUnloaded()` drops cached load/warmed state without blocking (no-op while a load
  or run holds the gate) and prewarms in the background when a client exists, so the next request reloads.
- **Vulkan validation (simplified).** No separate validation clip and no user audio is persisted. Vulkan is
  trusted until it misbehaves on a real take; `vulkanVerifiedWorking` remembers per-hardware-key+model whether
  Vulkan produced text this session. Hard failures (`RunFailed`, `BackendUnavailable`, `LoadFailed`,
  `WorkerCrashed`, `Timeout`) and a Vulkan load that fell back to CPU are strikes (in memory, per hardware key
  and model) and retry on CPU immediately (when output is not already CPU). `InsufficientMemory`
  (system RAM pressure) and `MemoryLimit` (the worker's own cap) are not GPU instability: each retries
  once on CPU below but never strikes Vulkan and writes no bench `bad` mark. The first Vulkan verdict
  after a resume recycle is strike-exempt, whatever its outcome (a cancelled attempt does not consume it;
  a CPU-fallback verdict there also drops the cached load, so the next take tries Vulkan afresh). Empty
  Vulkan text is cross-checked only on speech-level audio (≥ 200 ms above -36 dBFS; ≥ 1500 ms once the model
  is verified working this session): CPU runs the same audio; if CPU finds text Vulkan missed, that is a
  strike and the CPU result becomes the outcome; if CPU finds no text (empty or failed) it returns that
  outcome without a strike. A very short empty take (under 200 ms of speech-level sound; a whispered word
  can be under that) is trusted as non-speech with no CPU cross-check and ends as "No speech heard". The second strike writes `vulkan: {Status: "bad"}` to `<models root>\bench.json` (7-day TTL in
  `BenchStore`), and the resolver then plans CPU for that model; the first good Vulkan take clears strikes
  and writes an `ok` record unless one exists (stale `bad` is overwritten with `ok`).
  `BackendValidator` stays available for an explicit check.
- **Transcript text** is never logged; the tray logs model, backend, load/run ms and audio seconds.

### Offline live preview (`LivePreview.cs`, `LiveTyping.cs`, `OverlayLivePreview.cs`, `LivePreviewWiring.cs`)

Offline mode only (Claude mode has no interim text; Settings > Engine states this explicitly under
**Live preview (offline)** with choices `Off` / `Caption pill` (default) / `Type live into the app` / `Both`;
`LiveSpeculativeTyping` defaults on and applies only to typing modes with the hook present).

- **Rolling-window preview (`0x09 Preview` / `0x89 PreviewReply`).** Reuses the loaded model and its main
  `transcribe_session` shared with offline finals (no second preview session and no 256 MiB preview headroom;
  `PreviewSessionHeadroomMB` remains API-compatible dead code; a dedicated session exists only for native
  streaming). Previews carry zero-copy Int16 `Int16SegmentWriter` segments, the take
  vocabulary, a loaded/per-run style override and `bypassVad=false`; `RunPreview` resets any active stream
  first and falls back `TRANSCRIBE_TIMESTAMPS_WORD` → `TRANSCRIBE_TIMESTAMPS_NONE` on unsupported models.
  The worker coalesces pending `Preview` frames (newest window only; the dropped frame gets `Cancelled`),
  prioritizes `Transcribe`/`Diarize`/`Load`/`Unload`/`Shutdown`/stream requests, and aborts an in-flight
  preview on `Cancel(previewId)`, those requests, or key-up cancellation. Previews call Silero VAD first when
  loaded: VAD silence (`!vadHasSpeech` and no speech-level sound) returns an empty `Ok` without a decode and
  reports `vadUsed`/`vadHasSpeech`/`vadTrailingSilenceMs`; VAD failure never counts as silence. Silent windows
  are also short-circuited on the UI tick via `TakeAudioBuffer.HasSoundInRange` with `CancelLastTrigger`
  (150 ms silence backoff). The engine's `RunPreview` is the same native call, with word timestamps re-based
  and trimmed to guarded text.
- **Native streaming (`0x0A–0x0D`).** When the loaded model reports `SupportsStreaming` (Parakeet Unified,
  Nemotron Streaming, Moonshine Streaming), the take switches lazily to a dedicated stream session before any
  rolling preview or committed text: one `StreamBegin` (style, word timestamps, vocabulary), then
  `StreamFeedInt16` of only the new samples since the cursor (batches of ≥ 120 ms after the stream starts,
  zero-copy segment writer).
  Native `CommittedText`/`TentativeText` deltas (`IsDelta` reconstructed in the client) commit immediately
  without the rolling committer. Any stream error abandons streaming for the take (rolling preview takes over);
  if words were already live-typed, live typing is suspended so the final pass reconciles without duplicating
  the prefix. Key-up seals the stream, waits bounded on the stream worker's completion signal (1.5 s plus
  callback grace), feeds the trailing delta and calls `StreamFinalize`.
- **Cadence & guardrails (`LivePreviewScheduler`).** Battery/AC state is never polled or throttled:
  `CheckPower` always allows preview (legacy `AllowLivePreviewOnBattery` and `IPowerStateProvider` arguments
  are accepted but unused; `WindowsPowerStateProvider` returns unknown), so preview runs identically on
  AC/battery/Battery Saver/any charge; only meeting recordings disable it for the take. `SelectProfile`:
  Cohere 2B on CPU is disabled; Cohere 2B on fast Vulkan (free VRAM unknown or ≥ 1536 MiB) = 3500 ms window
  (4500 max), 360 ms stride, first at 600 ms, 1000 ms overlap, 30 ms poll, 320 ms tail margin; Nano/Parakeet/Other on fast Vulkan = 4500 ms (5000 max), 350 ms stride, first at 650 ms, 1100 ms
  overlap, 30 ms poll, 150 ms margin; low-VRAM integrated Vulkan (0 ≤ VRAM < 1536 MiB) =
  4500 ms (6000 max), 650 ms stride, first at 950 ms, 1100 ms overlap, 40 ms poll, 180 ms margin; CPU (Nano/Parakeet/Other) = 4500 ms (5000 max), 450 ms stride, first at 750 ms, 1100 ms overlap,
  35 ms poll, 150 ms margin. Window start is committed end − overlap (or total − window);
  when uncommitted audio exceeds `currentWindowMs` the window expands up to `MaxWindowMs` (keeping the
  frontier at the force-commit threshold), and a decode that starts > 2 strides late doubles the window so
  no uncommitted speech is skipped. `MaxDuty =
  0.45`: cooldown = ceil(runMs / 0.45), next trigger needs `max(stride, cooldown)`; pause detection triggers
  at `max(120 ms, cooldown)`; the second decode gets a first-commit accelerator at `max(200 ms, cooldown)`. A refused or
  aborted decode ends the wait of the one before it: the next attempt comes at the normal stride, so it is not late.
  A slow PC makes the preview slower, it never ends it: the wait depends on the last decode only, so the first cheap one
  brings the normal pace back. After errors it waits 1, 2, 4 strides, at most `MaxErrorWaitMs` (2 s); a decode that
  timed out (8 s) is paid for like any other.
  When nobody sees the words (`Unseen`: `Type live` without the caption, and live typing never began in this box) a decode
  comes every 2 s only (`UnseenStrideMs`), for the voice detector's verdict.
  **Catching up.** `heardMs` is the end of the last window that was heard. When more than the window less the overlap
  went by since then (engine late, busy, slow or gone), or decodes were refused and a normal window would begin behind
  the committed text, windows begin at the first word that is not committed, at most one window before `heardMs`, and no
  word is settled by force. That ends when the rest fits a normal window, or after four decodes without a new word. A
  part is as long as a decode of about 4 s allows at the last speed (two windows if they take at most 6.5 s, at least one
  window, at most 30 s). A part that ends before the newest speech (`HeardPart`) counts as heard twice, because a second
  decode of the same audio would say the same (`UpdatePart`). It may end within a word, so words that end in its last
  second wait for the next part, which begins with them. Only when that would be the same part again are they settled at once.
  Lost-model errors
  (`NotLoaded`/`MemoryLimit`/`WorkerCrashed`) on a preview or stream result kick a rate-limited reload
  (`NoteWorkerModelUnloaded()`, at most one per 5 s, per 10 and 15 s after the second and third crash in a row), also when the memory
  limit stopped the decode; on the preview path they count as worker errors,
  except a `NotLoaded` before the first preview of a take (the model may still be loading).
- **The words before a pause (`PreviewWindowPlan.AddMemory`).** After a pause to think the model needs the words
  before it to tell whether the sentence goes on. Once something is committed and sound follows a pause of more than
  600 ms, a window that reaches back less than that takes up to 1.5 s (`MemoryMs`, at least 0.5 s) from before the
  pause, but nothing from before the pause before it. Of the pause it keeps 200 ms at its start and up to 600 ms at its
  end, as a word that begins softly lies there, and leaves out the rest (`CutStart`/`CutCount`, sent as two segments).
  The audio sent gets no longer than the window was or the current window length, so a decode costs no more.
  `ToTakeTime` maps the word times back to the take: a word is on the side of the cut its middle is on, and one before
  it ends there at the latest.
  `MaxWindowMs` for the forced commit grows by the part left out (`LeftOutMs`).
  Where the pause is comes from the voice detector when it runs in this take (`HasDetector`): `NoteSilence` keeps the
  silence at the end of each window, `LastPause` gives the last one of more than 600 ms, up to the last moment known to
  be silent, and a word that the model heard in it all the same ends it. A window nobody listened to (no sound, or
  skipped by the worker) only continues a pause already heard, it never begins one: there may be a quiet voice in it.
  During a pause nothing is added. Only a take
  without the detector uses the loudness rule, `TakeAudioBuffer.FindPause`: frames as quiet as the quietest tenth
  of the last 29 s and 20 dB below their loud part. With a noisy background it finds none, and the window stays as it is.
- **Commit logic (`LocalAgreementCommitter`).** LocalAgreement-2 over word timestamps with seam
  deduplication. The live-edge stability margin comes from the profile: 320 ms (Cohere 2B fast Vulkan),
  150 ms (Nano/Parakeet fast Vulkan and CPU), 180 ms (low-VRAM iGPU). Words ending within the margin of the
  live edge remain tentative. Seam tolerance 50 ms drops exact duplicates of the last committed word within
  150 ms while preserving dot-extensions (`Next.` → `Next.js`). Standalone left-attaching punctuation tokens
  attach to the preceding word in `PrepareWords`; remaining punctuation-only tokens compare raw text so
  standalone punctuation never stalls agreement. Terminal punctuation at a committed boundary is held as
  pending until confirmed by a real pause (with real word timestamps) or an agreeing next word
  (`Update(..., pauseDetected, hasRealWordTimestamps)`). An ellipsis counts as such punctuation. Tentative text is
  everything after the commit frontier. Committed text is append-only, with one exception: a stop that was settled in a
  pause, before the word after it was heard. The newest decode with both sides of the pause decides about it, until the
  second word after it is committed, as the first decode after a pause often hears too little: the stop may go or
  become a comma, and the next word may change its capital (`DecideOpenStop`, without `CommittedChanged`).
  `LiveAgreementUpdate.OpenFrom` says from where the committed text is still open (-1: nowhere). Where typed words are
  never taken back (no speculative typing: Tier C, or the setting off) that part counts as tentative and waits for the second word.
  The model often writes a comma where a sentence was over. After a pause it becomes a full stop, and the next word gets a
  capital, only when every decode in the pause heard "." behind the last word and the pause was at least 1.5 s long
  (`SureStopMs`, `NoteStopInPause`, `StopAfterPause`). With "..." or a comma in between it stays a comma, and where no
  mark is heard none is added. If no agreement occurs before `MaxWindowMs`, the stable prefix is
  force-committed so the window slides. Models without word timestamps distribute words across the window.
  What is new in a window is decided by word time, except next to a pause: there Cohere 2B gives wrong times
  (the last old word moves into the silence, the first new ones move before it). When the times show a gap of
  250 ms or more at the split, `CountCommittedByText` takes the split that fits the text of the last committed
  words best; new words that stood before the gap get its end as their time. A number stays tentative until
  the word after it is agreed ("six hundred and" becomes "680") or 1 s of silence follows.
  Native streaming commits from the worker and bypasses this committer.
- **Activity, VAD & pause state.** `TakeAudioBuffer` tracks incremental 20 ms frame RMS while appending;
  every tick reads an O(1) `TakeActivitySnapshot` even while a decode is in flight (speech frames, trailing
  silence, `PreviewPauseDetected` ≥ 250 ms, `SpeculativePauseDetected` ≥ 400 ms, `PauseEpoch`). Latest Silero
  verdict (`VadUsed && !VadHasSpeech`) wins over activity for silence; a silent VAD window backs off the
  scheduler trigger. Speech resuming after a pause cancels any speculative pause decode and advances its
  epoch. The committer's pause (`pauseDetected`) is this state; the pause a window shortens is the one described under
  "The words before a pause".
- **Speculative pause pre-finalization.** On a ≥ 400 ms trailing-silence pause of a 1.5–20 s take (not
  streaming), one speculative full `TranscribeInt16` per pause epoch runs on a pool thread (single-flight;
  never alongside background chunk decode). It must not cost live words, whose decodes are refused while it runs: none
  starts while the last one, cancelled or not, still holds the engine, after one that took longer than 1.2 s
  (`SlowPauseDecodeMs`) there is none for the rest of the take, and none in a take whose model was not ready when the
  take outgrew the live window (`StartedLate`). At key-up a completed successful run is adopted (0 ms); an
  in-flight run is awaited up to `ComputeSpeculativeAdoptWaitMs` (clamp 1500–4500 ms of 3 × lastDecodeMs,
  else 1000 + 50 ms/s) only when no sound follows the speculative sample count; otherwise it is cancelled and
  the authoritative final runs.
- **Background chunk cache (long rolling takes > 34.5 s / 552,000 samples).** At most one background chunk
  decode runs between previews, single-flight and never contending with stream/preview/speculative work.
  Live words stop while a chunk is decoded, so while it would take over 5 s at the speed of the last preview
  (`SlowChunkMs`) it waits, at most 15 s.
  Chunks are planned like the worker (34 s for Cohere/≥ 34 s max audio, else 30 s; 0.25 s pad; quiet-split
  search over the last 5 s materialized only for the small search window), streamed as Int16 segments, and
  sealed as contiguous core ranges with guarded text (no PCM) only when neither suspect nor truncated. At
  key-up entries must tile contiguously from 0 for the same take/style; only the tail after the last sealed
  core (− 0.25 s pad) is decoded, joined with the worker's `TextJoin` seam join; any gap, failure, or
  suspect/truncated tail falls back to a full decode. A failed chunk decode does not disable the cache
  for the take: it retries after 10 s, at most five failures per take. Key-up cancels an in-flight chunk decode.
- **Authoritative final.** If native streaming is active: takes ≤ 15 s reset the stream and run a full offline
  `TranscribeInt16` (bidirectional context/vocabulary); longer takes keep the fast `StreamFinalize` result
  unless `ShouldRecoverLongStreamFinal` triggers (null/failed/empty, truncated/suspect, or voiced duration
  ≥ 6 s with word density < 0.45 words/s), which resets the stream and decodes the full audio offline (logged).
  Non-streaming finals use cached-chunk tail recovery when valid, else a full `TranscribeInt16` (30/34 s
  chunking per model). Key-up logs decode/stride/commit/lag timings, aborts preview and chunk decode, freezes
  the caption with committed + tentative text, and lets queued type words keep draining until final
  reconciliation stops the type timer.
- **Voice pill.** In every live-preview mode (caption only, type live only, both) the pill is exactly
  the Claude-mode recording pill: same `OverlayVisual` / `OverlayWindow` / `OverlayFramePresenter` /
  `WaveHistory` code, same 132x~42 rect and pixels. Type live only never shows a caption.
- **Caption card (`OverlayLivePreview.cs`, setting `Caption pill` or `Both`).** A separate rounded
  dark card (pill colours, 12 px radius, 13/9 px padding, Segoe UI 14 px on 21 px lines) centred 8 px
  under the pill, drawn on the same layered surface. Committed words in `Theme.Text`, the not-yet-
  confirmed tentative tail in `Theme.Muted` after them. Width hugs the text from 144 px up to 360 px
  (clamped to the work area), then wraps; at most 2 lines with the newest words visible (older
  lines/words drop; one oversized token keeps its grapheme-safe tail). Width/height ease (~60 ms
  exponential), the card fades in/out over 120 ms. Word reveal: the first new word appears immediately;
  each update is fully revealed within `min(180 ms, stride / 3)` with word spacing up to 55 ms across
  the new words; each word fades in over 200 ms with a 3 px slide; existing and promoted words keep
  their original appear time, up to 48 words are retained. All sizes scale with the overlay HWND's
  per-monitor DPI.
- **Placement.** The surface grows to reserve the 2-line card slot under the pill
  (`LiveCaptionLayout.StackSize`) and keeps it until the overlay hides, so the pill never drops back
  mid-take. Pill position "top": the pill stays put and the card hangs below. "Bottom": the surface
  grows upward so the card stays inside the work area, and the pill glides up (220 ms) instead of
  jumping. Horizontal position matches the Claude-mode pill pixel-for-pixel on any monitor (negative
  coordinates included). Click-through, no-activate and topmost styles are unchanged.
- **Key-up and result.** At key-up `FreezeLiveCaptionForFinal(committed, tentative)` shows Working dots and
  freezes both committed and tentative text in the card (tentative stays muted) so it does not vanish during
  final decoding. A successful delivery shows the Done notice in the pill (e.g. compact check) with the final
  transcript in the card, then both fade out together and the render timer stops (zero idle cost). Notices
  without a caption (e.g. "Copied - press Ctrl+V to paste") and errors replace the card, which fades out.
- **Type live into the app (`LiveTyping.cs`).** Types only committed words via `SendInput`
  `KEYEVENTF_UNICODE` tagged with `AutoPaste.InjectedTag` (`0x4D524D52`), never sending Enter or Tab.
  Windows 11 Notepad (focused class `RichEditD2DPT`) garbles such bursts, so after the same checks it gets the edit
  as `EM_SETSEL`/`EM_REPLACESEL` messages (`NotepadTyping.cs`). After no answer within 200 ms the caret
  tells whether the text landed; if it cannot, nothing is typed again and the text counts as missing. Input that
  did not go in at all is tried again with the next words, for 5 s of tries in a row (`AppMayStillAnswer`).
  A selection left over from a failed edit is never replaced by added text.
  Reuses every `AutoPaste` guard including COM UIA password detection (fresh at take start and final
  reconciliation). Live sends use an answer of the last 5 s for the same window and control; `RenewTakeCache` asks
  again in the background when it is half as old, so words do not wait for it. No caller waits longer than 150 ms,
  and an answer that comes later is kept, as old as its question, but never into the next take (`ForgetTakeAnswers`). An app that was too slow at take start gets
  live typing when it has answered, if nothing was pressed since (`CheckLiveTargetAgain`; asked again once a second). Refuses terminals, password fields, elevated targets
  and unknown-integrity targets; search/omnibox boxes are allowed. Types only into the start `TakeTarget`
  window and focused control. At take start, `LiveTypingGuard.EvaluateEditable` on the classifier's UIA tail
  read must not be known-not-editable: verified classes (Edit/RichEdit*/Notepad) pass as editable even when
  read-only or disabled (password checks still apply separately); otherwise an identity-verified tail that
  is a password, known-disabled, read-only (`ValuePattern`), or a known control type with no text/value
  pattern (button/list/pane/link, including the bare `Chrome_WidgetWin_*` pane) is `NotEditable` and live
  typing is skipped for the take (caption and final delivery unaffected), while a timeout, unverified
  element or unknown type is `Unknown` and does not block. Chromium gets one retry at once in the pane case
  (a second 60 ms tail read, which can also supply the editor id). A heavy app needs up to half a second to build
  its text after the first look: while it answers with the bare pane (or not in time), the background read of
  the take's context asks again every 100 ms for up to 1 s, and when the text is there live typing is set up once
  more (`WakeLiveTarget`), unless a key, a click, another window or the end of the take came first. Type pacing (`LiveTypingPace`): the first
  run sends synchronously when the queue is idle; later runs use a 10 ms timer and per-word spacing
  `clamp(10..15 ms, min(360 ms, stride/2) /
  (wordCount - 1))` for the batch. Long words go in runs of up to 32 UTF-16 code units (never splitting a
  surrogate pair; complete surrogate pairs atomic; unpaired surrogates/control characters stripped). Held
  modifiers retry at most 1 s then pause typing; `SendInput` failure or partial insert (`partialInsert = sentInputs > 0`,
  never retried) stops live typing and marks the take diverged (when text was already typed) so partial words are never
  duplicated. Any focus change, password field, or UIA timeout stops live typing and hands the remainder to `Deliver(..., origin,
  ..., hasLineBreakCommand)` where `TargetRestore.Choose` checks both window and focused control.
- **A stop waits for the next word (`TrayApp.HoldBackEnd`).** In a pause nobody knows yet whether the sentence is over. A
  stop at the end of the live text (`.` `!` `?` `;` `…`) is therefore not typed (the caption does show it). It goes out in
  one piece with the next word, if the clean-up still keeps it there, or with the final pass when the dictation
  stops. Fillers the clean-up drops are held back with the stop or comma before them. A guess cut short at a stop waits
  the same way (`LiveSpeculativePatcher.HoldBackSentenceEnd`). When the next word is only a guess and is taken back,
  its stop goes with it. "..." is never typed (except as above in Verbatim and code).
- **Three-tier speculative typing (`LiveTargetClassifier`, `LiveSpeculativePatcher`).** With
  `LiveSpeculativeTyping` on and the hook present, targets are classified: `TierA_Verified` (Edit/RichEdit*/
  Notepad edit classes or a UIA TextPattern is available, not IME composing, not a heuristic-denied app),
  `TierB_Guarded` (injectable non-terminal target without verified edit/UIA behavior), `TierC_CommittedOnly`
  (terminals, non-Inject routes, IME composing, denied apps `code`/`code - insiders`/`cursor`/`windsurf`/
  `slack`/`discord`/`discordptb`/`discordcanary`, or RegisterHotKey fallback with no hook). `LiveTypingTarget`
  carries `EditorRuntimeId`, checked by `UiaPasswordCheck.EditorIdentityMatches` so element replacement
  triggers divergence instead of editing the wrong control. The patcher keeps
  a monotonic committed boundary, typed text and a deterministic locked prefix (`TryMapLockedPrefix` rebases
  through `AlignWordTokens` across punctuation/compound edits), and plans minimal backspace/insert patches
  with reason-coded stops (`LivePatchStopReason`: `None`, `NoOp`, `ForbiddenChars`, `UnsafeUnicode`,
  `ExceedsBudget`, `MissingVerification`, `DocumentDiverged`). Tentative overhang is bounded at a word boundary
  (`VerifiedMaxTentativeChars = 36`, `GuardedMaxTentativeChars = 14`). Tier A may
  backspace up to 48 chars within (provisional tail + last 24 committed chars), capped further to the exact
  `verifiedTailChars` UIA verified; Tier B may backspace only into the provisional tail up to 16 chars and
  holds back tentative tokens starting with anti-trigger chars `([{"'@#:`. Tier A verifies the UIA tail
  before planning via a separate MTA tail reader (`UiaPasswordCheck.TryReadTailBeforeCaret`, 40 ms live
  bound; priority tail reads; single-selection range expands start endpoint only; strict `VerifyUiaTail`:
  `IdentityVerified`, matching `ElementRuntimeId`, no selection, non-empty tail ending with the typed
  suffix; top-level window fallback is never identity-verified; password controls surface no text) and skips
  the patch without backspacing when verification fails or times out. A read that needs longer than 40 ms is not
  asked again: its answer comes through the message loop within 2.5 s (`ReadTailOrLater`), is used only if nothing
  was typed, pressed or clicked since the question and it came at most 500 ms ago, and lets the waiting patch out at once. A box that does not end
  with the typed text may only lag behind, so that ends live typing after 3 s of it; another editor or a selection
  does at once. A mid-take IME composition downgrades
  to Tier C and stops live typing. Every live send re-checks foreground window/focus immediately before
  `SendInput` (pre-`SendInput` focus recheck) and aborts on change. **Pause while away & instant catch-up
  on return (`LivePauseResumeGate`):** when the user switches to another window (including elevated apps
  such as Task Manager, `Alt+Tab`, `Ctrl+Shift+Esc`, `Win+*`, taskbar/external clicks) or another pane/tab
  inside the same window, live typing pauses without discarding queued/partial word state while audio
  capture and preview keep running. Keys/clicks in other apps are ignored (`IgnoreAway`), whereas
  non-switch keystrokes in the target window (`DivergeTargetEdit`) are an edit (next item). On returning to the target window,
  a resume attempt first requires `DesktopGuard.IsDefaultInputDesktop()` (the lock screen/UAC secure
  desktop holds the keyboard even when the target still looks focused) and otherwise stays paused.
  `LivePauseResumeGate` waits until modifiers and mouse buttons are released plus a 100 ms focus-settle
  delay, then runs a non-cached password check (when that is too slow, the password state in the read below decides), IME check, lightweight window liveness check, and UIA
  editor/caret verification (`EditorRuntimeId` — captured for heuristic-denied Electron/Chromium apps too
  while keeping them `TierC_CommittedOnly` — plus `!HasSelection` and `TailText` match; fast 200 ms retries
  up to 8 attempts then 1500 ms slow backoff for waking accessibility trees; 350 ms re-poll while on another
  tab/selection). Unverifiable targets without UIA continuity stay safely paused rather than
  blind-resuming. Once verified (and post-probe generation unchanged), live typing catches up in
  UTF-16-safe 96-char runs every 10 ms via `SendInput` (zero clipboard touch;
  `LiveSpeculativePatcher.PlanUpdate` chunked `maxInsertChars` / committed-only coalesced queue). Caret
  context locks only after the first send actually succeeds. At take stop, paused takes returning to the
  original window with an unverified caret fall back to clipboard instead of blind-pasting a remainder, and
  `FocusLostDeliverRemainder` auto-paste into the original window re-verifies the UIA caret tail right
  after `SwitchBack` before sending `Ctrl+V`. `SetDeliveryWatch` keeps keyboard/mouse foreign-input
  detection live continuously through a pending final tail patch after take-end clears `takeActive`.
- **Editing the dictation while still dictating (`LiveSeal`).** A key in the target pauses live typing when
  the box was really read at take start (`TextAfter`: up to 64 characters after the caret, taken with the
  classifier's read) and has an `EditorRuntimeId`; in any other box the first key still ends live typing, and
  a key before the first live word leaves the take to the normal delivery. After 700 ms without input
  (`EditSettleMs`; longer after the last key that edits, so that nothing is typed between the user's letters,
  but not after Enter: `LiveEditGoesOn`) the box is read once per check, 512 characters before the caret and the text after it:
  still ending with the typed text (at least 16 characters, or the end of the dictation) resumes as after a
  click; otherwise the caret must be at the end of the dictation, which is where the text after it is what it
  was at take start, and the text before it must share a run with the dictation. An emptied box (a sent
  message) counts only when nothing but typing, editing or caret keys happened in it
  (`ShortcutHook.StaysInDocument`), since a chord or click may have opened another text in the same box; or when
  the last key that can empty it was Enter, pressed in the dictation (`_liveSentByEnter`; Backspace, Delete and
  another Enter change nothing in an empty box), or it was empty when
  live typing last stood in it: then a click, chord or another window in between does not matter, as long as everything
  said before is on screen (`AllSaidBeforeIsTyped`): the recognizer has listened beyond that Enter or edit (`LiveAudioMs`) and
  found silence, and all words until then are typed. Otherwise the box may belong to the next conversation, and the late end of
  the message just sent must not get there: nothing is typed, and at take end, also from another window or after a click that came after the stop, it is only copied. A message
  sent with the mouse after a click stays paused. What an empty box shows behind the caret is its label and is
  not remembered.
  A click in the target allows the same proof as a key, as cutting, deleting and dragging need no key; a click
  that changed nothing is no edit. The same sentence can stand in a box twice, so after any key or click in the
  target (`LiveCaretMayHaveMoved`) the typed text alone proves nothing: the text after the caret must be the
  same too (`FollowsSameText`), here and in the read at take end, unless the box never told it. A placeholder that
  an editor reports as text may be gone, but only until a read has shown the typed words: what followed them
  then is real text, and the end of a box whose last words were deleted is not the end of the dictation. When
  the user has changed what follows, the caret counts only right behind the last typed words, with everything
  before it as live typing left it (`StandsRightAfterTypedText`), and never in the middle of a word: then the words go on there.
  Anything else stays paused, and the caret may be put back (below). Confirmed, the take is **sealed**: the raw transcript up to the last word on
  screen is finished with, and what follows is typed like a new take at the caret, so no backspace can reach
  the edit. The sealed part is found again in every later hypothesis and in the final transcript by its words
  (`LiveSeal.FindEnd`, see "The missing part"); when it cannot be found nothing is typed. At take end the caret is checked once more
  if an edit is still pending, and only the part after the seal goes through the text rules and delivery. Its
  first word keeps its capital, live and final, unless the transcript before the cut ends a sentence
  (`LiveSeal.IsInSentence`, `FormatForCaret(keepCapital)`).
  A stop that was held back when the user edited is typed before the first word after the edit (`HeldStop`), but only
  behind the sentence it belongs to: the box must end like the text Murmur last typed (`LiveSeal.EndsAlike`: at most
  the last word is another one, and two of the last three words are there), with a letter, digit, closing quote or
  bracket right before the caret, and the clean-up of the box text with the next word must keep the stop. In doubt there is
  none: behind the user's own punctuation, a space, a new line or other text. Once a read found the box empty, or Enter
  was pressed, it is gone for good, unless Enter only broke a line further up: every word is as it was, the blanks are
  not, and the caret is not on a new line (`HasOnlyNewLineBreaks`). When nothing more is said, the missing stop is left
  out. None of this reads the box again.
  An empty paragraph after Enter can read as if the caret
  were still on the line above (ProseMirror): when Enter was the last key and a new line break follows the
  caret, the words get no space (`IsOnUnreportedLine`). At the end,
  nothing said since leaves the box and the clipboard alone; with nothing on screen since, the paste first
  checks that the caret still follows the text the edit left (or that the box is still empty); a caret
  elsewhere gets nothing and only the new words are offered; with an unfound seal the whole text is (both as
  under "The missing part" below). Recent and the statistics keep the whole transcript; correction learning
  compares only the part after the last edit. Keys in a box that cannot be read end live typing, and the
  take is cut the same way at its end. Text around the caret stays in memory for the take, is never logged and
  never read from a password box; reads made while typing do not ask for the text after the caret.
  Reads that do ask for it keep both sides inside the box (`TextPattern.DocumentRange`), since in Chrome a
  range grown from the caret runs on into the page. An empty box is not an empty string there
  (`LiveSeal.TrimBox`, `IsEmptyBox`): it reads as a line break, an object mark or the first letter of its label.
  What follows the caret is therefore read again once per take, in the background, 300 ms after the first
  words (`ReadTextAfterFirstWords`, at most three tries, used only when the box shows those words and nothing
  was pressed meanwhile). A box that still does not show them at the last try (VS Code without accessibility
  support reads as the first letter of its "The editor is not accessible" label) counts as one that cannot be
  read for the rest of the take (`WordsNotReadable`); before any such read the check after an edit must show at
  least 12 typed characters itself. The read also supplies the editor id when a freshly started browser gave none at take
  start. A read that times out means "try again": the next check while speaking, up to 600 ms at take end.
  Non-breaking spaces and curly quotes count as the plain ones wherever text of the box is compared
  (`LiveSeal.PlainChars`), as Chrome changes a space next to the caret. A modifier
  key held for over 1 s pauses the same way instead of ending live typing.
  Words sent just before the user switches away may never reach the box (`AfterLostWords`). When nothing was
  pressed in the target, at most one click brought the window back (any click counts as an edit when only
  windows of the target's own process were in front or clicked: Undo can be chosen in its menu) and the text after the caret is unchanged, a
  box that shows exactly the typed text without its last part is believed: the record is cut to what is there
  (`DropLostWords`, `LiveSeal.ShownChars`) and the missing part is typed again by the usual catch-up, or by the
  last patch at take end. The box must show the same in two reads at least 300 ms apart, as words can land late
  (at take end, where nobody comes back to look, it is watched for 900 ms),
  and the match must be at least 16 characters or the whole box, and possible in one place only. Keys, further
  clicks, unclassified input or a stopped live typing rule it out: then the user may have deleted the words.
  When the take ends in another window and the check after the switch back finds words missing, they are copied
  together with the rest (`WithLostWords`).
  **An open menu** takes letters as choices. After a right click in the target, the menu key or Shift+F10
  (`ShortcutHook.OpensMenu`, `_liveMenuOpen`) live typing stays paused, and the box is not read, until the next key or click other than
  an arrow key, or until the target loses the focus. A choice with the mouse is then treated like a key (700 ms, and
  no words count as lost). When the take ends with the menu still open, the words are only offered.
  **The longer wait after an edit** is 2.5 s when the user did not pause before the edit was over, or when a new word came between
  its first and last key or click (a pause in that speech proves nothing). Nothing extra for who stops, edits quickly and
  goes on. For slow keys it is at least 1.5 times the longest time between two keys or clicks of this edit, at most
  4 s (`LiveEditWaitMs`, also for the caret return). A longer gap, or words typed by Murmur, begin another edit; a resume without words does not. When an editing key, caret key or click comes within 3 s after Murmur typed on after an edit or put the
  caret back, the user was not finished (`InputAfterResume`): for the rest of the take it waits 4 s and leaves the
  caret alone. A resume after which nothing was typed disturbed nobody and does not count.
  **The caret goes back by itself (`ReturnLiveCaret`), but edits always win.** Words alone never prove that an
  edit is over. The user must have paused and speak again (`LiveUserSpeaksAgain`): the recognizer looked at 1.2 s
  of audio after the last new word without another one (`NoteLiveWords`, measured in `LiveAgreementUpdate.HeardMs`
  and not in time, so a slow or busy PC is no pause), and then two new words or a committed one came (more than
  ever before in the take, as a last word may drop out in the silence and return), counted
  from 700 ms after the last key or click. The pause may begin before or during the edit; a key or click after
  the first new word needs a new one. The last key or click must be 1.2 s old, or 2.5 s when words came
  during the edit, or longer for slow keys (`LiveEditWaitMs`). When a check then finds the
  caret elsewhere in the same followed box with nothing selected, `UiaPasswordCheck.TryMoveCaret` looks for the end of
  the dictation on the reader's worker, off the UI thread, for at most 150 ms: counted back from the end of the
  box when the text after the dictation ran to it (`LiveSeal.CharsFromEnd`: a line the user has begun at the
  end counts, so the words go there; other blanks behind the known text do not), otherwise where its 64 characters stand exactly once within
  4096 characters ahead and 2048 behind. The text after that place must be the known one and the text before it
  must share a run with the dictation. Right before the move the take, the foreground window, the input counter and
  held keys and buttons are checked again. `Select` on an empty range moves the caret; at the very end of the
  box, where text typed after a `Select` got lost in Lexical and ProseMirror, the UI thread sends Ctrl+End after
  the same checks. Neither proves anything: typing goes on only when a later ordinary check confirms the place.
  At most two tries until the next key or click in the box, then it stays paused; a timeout or a key held at the
  wrong moment counts as none, at most four times. When the take is stopped with words
  still missing, the same move is tried once before the cut (`ReturnLiveCaretAtEnd`), if the last key or click is
  1.5 s old and no edit was disturbed before; it waits up to 1 s for the stop shortcut to be released. Any input or
  doubt: the words are offered as before. No text is ever changed, and boxes without
  a UIA text pattern (Win32 Edit, WinForms TextBox) never get here.
- **Voice commands & self-corrections during live typing (`LiveTypingCommandGuard`).** With
  `UseVoiceCommands` off (the default) no command or cue is looked for, so none can hold or stop live typing;
  only `Anywhere` snippets and trailing fillers are. With it on: voice commands
  and `Anywhere` snippets are carried out only by the final `TextPipeline` pass, and live typing finds them in
  the raw text with the same rule (`VoiceCommandSet.FindFirst`: a whole clause, so "please send the file" and
  "a new line of products" are ordinary words). Text from a command on is held back; only a command whose
  closing punctuation is in the committed text ends live typing until the final pass ("send" never does, it
  counts only at the very end of a take). Spoken corrections use the final pass's own rule
  (`TextPipeline.ApplyCorrections`): a Tier A editor gets the corrected words live; elsewhere a correction of
  words already committed is held back and then left to the final pass, and every other "sorry", "I mean" or
  "actually" is typed as spoken. The caption shows everything as spoken. Live typing also holds back trailing
  tokens matching any proper prefix of a multi-word trigger (e.g. `"scratch"` before `"that"`, `"my sign"`
  before `"my sign off"`) and trailing standalone fillers (`um/uh/erm/uhm/er/ah/hmm` when fillers are
  removed) until resolved; final passes reconcile cleanly.
- **Reconciliation (`LiveTypingReconciler`).** Compares `typedText` vs post-pipeline `finalText`
  (never splitting a UTF-16 surrogate pair in `CommonPrefixLength`): exact match leaves the clipboard
  untouched; single-line divergence with a safe tail patch uses `TailPatch` (`VK_BACK` +
  `KEYEVENTF_UNICODE`), default limits 24 backspaces / 64 appended chars, widened to 80 / 160 only when
  strict UIA tail verification succeeded and never more backspaces than `verifiedTailChars`; no surrogates,
  combining marks or ZWJ in the deleted suffix. The final tail read also re-evaluates editability; a
  `NotEditable` control at that read counts as diverged. Patches retry on a bounded 25 ms timer via
  `TailPatchDelivery` (1 s deadline, 100 ms max step) while stop-shortcut modifiers are held; every attempt
  re-checks foreign input and destructive patches re-verify the UIA tail, with one read that may take 2.5 s (a new one for each try without the keyboard hook); a password
  check that is too slow is asked again within the same second; pure appends fall back to `Deliver`
  on failure; any other failed patch, also one superseded before it settles (the next take or a cancel takes
  over), leaves the missing part to the user. Pure append > 64 chars or
  containing line breaks, or a focus change with no divergence (`FocusLostDeliverRemainder`, including
  word-aligned zero-backspace remainders when earlier wording/punctuation matches), hands the remainder to
  `Deliver(..., origin, ..., hasLineBreakCommand)`, which re-verifies the UIA caret tail before
  auto-pasting a live remainder back into the original window. Divergence > tail limit is compared word by
  word ignoring case and outer punctuation (`AlignWords` / `AlignWordTokens`, with conservative compound
  equivalence for `alright`/`anymore`/`everyday`/`sometime` and hyphenated non-negated letter compounds):
  when typed words agree with final ones, typed punctuation stays, `PreservedEarlierWording` is set if the
  prefixes differ, and only the tail is finished. If prefix alignment fails, `TryAlignSuffixAnchor` can
  still anchor on the last typed words (at least 3 consecutively matching words ending at the typed end or
  up to 2 words before it, bounded drift, tail within limits; the longest match wins) and finish from
  there, keeping the earlier wording. Otherwise (too many or unsafe backspaces, or no confirmed read, without
  which none is ever sent) `PlanAppend` adds only the missing part behind what was typed. When text rules reduce a live-typed take
  to empty text, reconciliation runs against `""`: ≤ tail limit safe chars with unchanged focus erases with
  backspaces; otherwise `EmptyLeftInPlace` shows `"Typed text left in place - press Ctrl+Z to undo"` without
  touching the clipboard (`Plan` never produces `DivergedClipboardOnly` with `""`). Pure live-typed takes
  (`ExactMatch`/`TailPatch`) never send Enter automatically (trailing `pressEnter` is skipped with a log
  line). Every non-empty live-typed take is recorded in `UsageStats` and `TranscriptHistory` /
  `_lastTranscript`.
- **The missing part.** However a live-typed take ends, what was typed stays, and only what the document does
  not hold is typed, pasted or copied. `LiveTypingReconciler.MissingPart(typed, final)` finds it by words
  (`LiveSeal.FindEnd`): all typed words are aligned with the beginning of the final text, and the end with the
  fewest added, missing and other words wins, rather one where the last typed word is the same; of a long text
  only the last 32 words after the common beginning are compared. Earlier wording that differs stays as typed, a
  respelled last word ("hour", "our") is not repeated, and half a word is continued inside the whole one. The
  place is unsure, and not used, when more than four typed words at the end have no partner, when about half of
  the words would have changed, or when more than four added words (a quarter of a longer rest) would be
  skipped. When it may be a word off, text the user edited rather loses that word and any other text rather
  repeats it. The caret is read once more at the end, also after live typing had stopped or a key or
  click came late (a match of at least 16 characters, or of the whole box): confirmed, the part goes in
  there; else `LeaveTextToUser`, the one place for all such endings, copies it ("Copied the missing part.
  Click at the end, then Ctrl+V", `LiveTypingMessages.MissingPartCopied`), whatever `RestoreClipboardAfterPaste` says. A
  lone full stop counts as nothing missing and leaves the clipboard alone. What was said after an edit is copied, and given by
  "Paste last", without the stop before it (`ForClipboard`), also when it is pasted into another window, and so is the
  rest for a box that cannot be read. Only when the place cannot be
  found the whole text is copied ("Couldn't tell what is missing - copied the whole text",
  `LiveTypingMessages.WholeTextCopied`). The same happens when the typed text
  has a hole (a live decode stalled and a line never arrived): the final text has at least six more words
  (`LiveSeal.HoleWords`) than the typed one between two places where three words in a row are the same, or before
  the first such place (`LeavesHole`), or six more of the typed words only come behind the place where the typed
  text seems to end (that place is wrong then, and words would be typed twice). Other wording of about the same length is no hole, numbers and addresses count as the words they may
  be said in, and the raw transcripts must show the hole too (`LiveSpeechHasHole`), so a snippet is none. In front
  of an edit only the raw transcripts are compared. A password field or a failed copy points to "Paste last", never to
  Recent, which holds the whole text. "Paste last" (`PasteLastText`) gives the part that is not in the document yet,
  else what was said since the last edit, else the whole take; Recent always keeps the whole take. After a
  partial `SendInput` the record holds exactly the characters that went in (`AfterPartialSend`), never half an
  emoji. Input
  after key-up is settled by that last read, so a click in another window is no edit; a box that cannot be read
  then gets nothing, as the user may have been in another tab. A password check that times out during live
  typing pauses and looks again when the caret can be checked; elsewhere the words wait for its answer, for 5 s at most.
- **Log.** Every pause, stop, resume, failed caret check and fallback logs a fixed reason code and character
  counts, never text: `Live typing paused|stopped (reason=…, typed=N)`, `Live typing caret not confirmed
  (reason=…)` once per reason (`CaretProblem`: `Timeout`, `Unreadable`, `NoIdentity`, `OtherBox`, `Selection`,
  `EmptyBox`, `OtherText`, `OtherPlace`, …; in the fallback line also `NotChecked` when the box was not read and
  `Confirmed`), `Live typing resumed (reason=AfterTypedText|AfterEditedText|AfterLostWords)`, `Live
  typing caret return (result=Selected|CtrlEnd|NotFound|Interrupted|…, try=N)`, `Live typing stays paused: the
  caret did not go back (tries=2)`, `Live typing: the last N of M characters never arrived.` and `Live typing
  fallback (reason=…, caret=…, cut=Found|NotFound, typed=N, missing=M)`.
- **Caret, context vocabulary & correction learning.** `CaretInsertionFormatter.FormatForCaret` (setting
  `CaretAwareInsertion`, default on) adjusts spacing and a lowered first letter from the take-start UIA tail
  only when it is verified, non-password and the delivery target is still the start window/focus; code,
  acronyms, weekdays/months, "I" and vocabulary terms are never re-cased; live typing formats only its first
  text through the same helper so prefix and final stay aligned. A queued take's context probe sleeps
  300 ms before its password/tail/title reads (abandoned if the take changed), so the previous take's paste
  has landed; an ordinary take reads at once. `ContextVocabularyExtractor.Extract` (setting
  `ContextVocabulary`, default on) pulls up to 48 high-signal technical terms (versions, filenames, camel/
  snake/kebab/tag tokens, acronyms; rejects URLs/emails/secrets/hashes) from the window title and the
  non-password UIA tail (read once at take start in the background, with 1 s each for the password check and the read; discarded on password fields; never
  logged/persisted) and merges them ahead of global vocabulary (1024 cap). `CorrectionLearner` v2 (setting
  `AutoLearnCorrections`, default on) maintains a bounded delivery-keyed `PendingCorrectionCheck` queue (max 8
  checks, 512-char suffix, `EditorRuntimeId`; polled at +7 s, +25 s and +90 s plus next-take start; repeated polls of
  one delivery never count as independent observations), aligns the identity-verified UIA tail via
  `ObserveDelivery` (when a missing part is left to the user, with the typed text plus that part, if an editor
  id is present, so a manual paste of it is learned from as well; never with the final wording), and groups ready suggestions by target
  term (`GroupedSuggestions`, `CorrectionAliasCandidate` with `IsCommonWord` and `SelectedByDefault`).
  After ≥ 2 matching isolated 1–2 word
  substitutions (bounded 64 candidates, ≤ 40-char replacements, sensitive/secret/domain/hex rejected,
  accepted/dismissed silent for the session), suggestions wait in `CorrectionReviewDialog` (common words never
  pre-checked) and reach `text-rules.json` only when the user explicitly selects **Save selected**;
  transcript text is never logged or persisted except that saved user rule.
- **Both.** Types committed words live while the caption card shows the full committed + tentative preview,
  exactly as in `Caption pill` mode.

## Meetings (Phase 7, `src/App/Meetings/`, namespace `Murmur.App.Meetings`)

Test file: `tests/App/MeetingsTests.cs` (group `Meetings`). Uses `Murmur.App.Audio` (`LoopbackCapture.cs`,
`MeetingAudioStream`, `TrackTimelineAligner`) and adapts the tray's shared `LocalTranscriber` via
`IMeetingTranscriber` (`src/App/MeetingWiring.cs`). Zero resident cost when no meeting is active.

- **Capture.** Two independent streams on dedicated MTA threads sharing one wall-clock/QPC anchor:
  default capture endpoint (`eConsole`) = `You`; default render endpoint in shared-mode WASAPI loopback
  (`AUDCLNT_STREAMFLAGS_LOOPBACK`, polled every 15 ms) = `Them`. Both resample to 16 kHz mono s16 via
  `PcmResampler`. Loopback silence (no packets) and device outages are zero-filled against the shared
  anchor (`TrackTimelineAligner`, 80 ms jitter tolerance). On `AUDCLNT_E_DEVICE_INVALIDATED` or open/read
  failure, the affected track reopens the current default with exponential backoff (250 ms..4 s), records
  a gap marker in `manifest.json`, and never stops the sibling track.
- **Storage.** Folder `<MeetingsDirectory>\yyyy-MM-dd HHmm\` (with ` (2)`.. suffix on collision).
  `mic.wav` and `system.wav` (16 kHz mono s16) rewrite their 44-byte RIFF/data headers every 30 s and on
  close (`CrashSafeWavWriter`); a failed header rewrite at stop (disk full, drive removed) is logged per
  file and does not stop the meeting finishing. `manifest.json` (atomic write) stores version, id, title, start/end UTC,
  duration_ms, status (`recording`|`finished`|`interrupted`), devices, gaps, model, retention_days,
  audio_deleted. `transcript.jsonl` appends one JSON segment per line (`track`, `start_ms`, `end_ms`,
  `text`). On finish, `MeetingExporter` writes `meeting.md` (`**You** · HH:MM:SS — text`),
  `transcript.srt` (`HH:MM:SS,mmm --> HH:MM:SS,mmm`, `You: …`), and `transcript.vtt`
  (`WEBVTT`, `HH:MM:SS.mmm --> HH:MM:SS.mmm`, `<v You>…`).
- **Speaker labels.** With the optional model installed and `MeetingSpeakerLabels` enabled at recording
  start, the post-pass labels only the `Them` track after the original transcript and exports are
  saved. It chooses the retained turn with greatest overlap and numbers speakers by total speech
  time, dropping speakers with less than 10 s. Numbered labels are anonymous within a meeting.
  Alignable ASR word timestamps are stored as `word_spans` tuples of absolute start and end milliseconds
  and the UTF-16 text offset, allowing a segment to split when the assigned speaker changes. Without
  aligned word spans, each segment receives one assignment. Unmatched rows keep the channel label.
  Labeled JSONL rows retain `track: "Them"` and gain `speaker: "Them 1"` (up to `Them 8`).
  Markdown, SRT and VTT display the label, and the prior echo filter runs against the unsplit segments.
  Each output is staged beside a flushed backup and then atomically replaced. A per-meeting mutex
  serializes writers. A failed replacement rolls back the set, and startup recovers interrupted
  replacements using the pending marker. External readers may see files from different generations
  briefly during publication. Repeating a successful label action preserves the saved labels.
  The post-meeting pass runs on the shared dictation worker (one model in RAM at a time, so the ASR and
  diarization models are never loaded together). While a meeting that will label speakers is Finishing,
  the dictation shortcut does not start a take and the overlay shows "Finishing the meeting…"; a take
  already running can still be stopped. A take's Esc (`LocalTranscriber.Cancel`) never cancels a running
  labelling pass; only shutdown does. Labelling reads `transcript.jsonl` strictly but tolerates exactly
  one invalid LAST line (a crash mid-append, including a torn UTF-8 sequence): it is skipped and logged.
  Any other invalid row fails the action.
- **Chunking, queue & local ASR.** Per-track `MeetingChunker` tracks 100 ms frame RMS only (no PCM held
  in RAM), cutting at natural pauses (~6–12 s) and hard-capped at 30 s at the lowest-energy window in the
  last 5 s with 0.25 s read padding; a chunker resumed at a sample offset keeps its frame boundaries
  aligned to the original track by the sub-frame remainder. `DiskBackedChunkQueue` keeps at most 128
  lightweight offset descriptors in memory and spills overflow to `pending-chunks.jsonl` on disk; the single serialized
  worker reads PCM directly back from the WAV by sample offset and calls the shared `LocalTranscriber`
  (never Claude, regardless of `Transcriber`). A chunk transcription repeats once in place on a transient
  failure (`MeetingRetry.Once` in the adapter): always after `Cancelled` (a dictation cancel is
  transcriber-wide), and after `MemoryLimit`/`NotLoaded`/`InsufficientMemory`/`WorkerCrashed`/`Timeout`
  only when `LocalTranscriber` has not already retried that chunk on CPU (`RetriedOnCpu`), so one chunk
  cannot earn two Vulkan strikes. Text post-processing applies a faithful `TextPipeline`
  copy (replacements + vocabulary enabled; snippets, filler removal, and self-corrections disabled).
- **Echo/bleed dedup.** Before rendering outputs, `EchoDeduplicator` (when `MeetingEchoDedup` is on)
  drops any `You` segment with ≥ 3 normalized words whose ordered LCS containment in overlapping `Them`
  segment(s) within ±2 s is ≥ 80%; 1- and 2-word backchannels are always kept.
- **UX & dictation interaction.** `MeetingShortcut` (default `Ctrl+Alt+M`, registered in hook and
  `GlobalHotkeys`) or tray menu toggles recording. First start shows a one-time consent dialog
  (`MeetingConsentAcknowledged`). While recording, `OverlayWindow` shows `OverlayMode.Meeting` (click-through
  red-accented pill with elapsed time and You/Them level dots) and the tray icon shows its red recording
  dot. MVP dictation interaction: dictation is blocked with a clear tray notification while a meeting is
  recording (and starting a meeting while a dictation take is active is refused) so the shared local
  worker and overlay pill never conflict.
- **Warnings.** Bluetooth Hands-Free endpoints (`Hands-Free`/`HFP`/`AG Audio`) show a one-line warning in
  the pill and tray note at start (`Bluetooth headset in call mode: audio quality limited`). If loopback
  opens cleanly but stays silent for > 60 s while the mic hears speech, a hint is logged and
  `OtherSideSilent` is raised once (pill alert `MeetingOtherSideSilent`). A failed WAV
  write during capture (disk full) is caught per block, warned once per meeting ("Meeting audio could not
  be saved. Check free disk space.", pill alert `MeetingAudioNotSaved`), and that block is dropped from
  chunking; capture continues.
- **Record only one app** (test group `AppLoopback`, `tests/App/AppLoopbackTests.cs`). Settings
  `MeetingCaptureAppOnly` (default false = all system audio) and `MeetingCaptureApp` (bare exe file name,
  remembered even while off). When on, `TrayApp.ConfigureMeetingCapture` (`src/App/MeetingCaptureWiring.cs`)
  runs `AppCapturePlanner.Plan` (Windows build from `RtlGetVersion`: < 19041 `BuildTooOld`, 19041..20347
  experimental, >= 20348 supported; `AppNotRunning` when no process has that exe). `BuildTooOld` and
  `AppNotRunning` ask "Record all system audio" / "Cancel"; otherwise `MeetingOptions.LoopbackBackendFactory`
  = `AppCaptureController.CreateBackend`, which returns `ProcessLoopbackBackend` (`src/App/Audio/
  ProcessLoopbackCapture.cs`): `ActivateAudioInterfaceAsync("VAD\Process_Loopback", IID_IAudioClient)` with a
  `VT_BLOB` `PROPVARIANT` (24 bytes x64; blob size at 8, pointer at 16) over `AUDIOCLIENT_ACTIVATION_PARAMS`
  (12 bytes; type 1, `PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE`), an agile (`IAgileObject`)
  completion handler kept alive (parked forever on a 5 s timeout), activation and capture on the stream's
  MTA thread; fixed 44.1 kHz/16-bit/stereo PCM with `LOOPBACK | EVENTCALLBACK | AUTOCONVERTPCM |
  SRC_DEFAULT_QUALITY`, 1 s buffer, its own event handle, drained by the normal 15 ms loopback poll and fed
  through the same aligner, resampler, WAV writer, chunker and echo dedup. Every open re-resolves the target
  by exe (`ProcessTree.FindRootForExe`: topmost same-exe ancestor; prefers the tree owning an audio session,
  then the largest tree), so a restarted app is re-attached and a bare PID is never trusted. The backend
  waits on a `SYNCHRONIZE` process handle; on exit it fails the read so the track records a gap and retries
  (4 s backoff) with "<App> is not running" and one tray notice. It never widens to system audio by itself:
  only `SwitchToSystem()` after the user accepts a prompt does, and the live backend then invalidates so the
  stream reopens on the default render endpoint. The prompt is offered once when activation fails 3 times in
  a row, or when `SilentCaptureWatchdog` sees >= 20 s of all-zero packets while the target tree's render
  session meter (`IAudioMeterInformation` peak >= 0.001) was audible on >= 2 probes (probes every 3 s, only
  during a zero streak). New Teams (`ms-teams.exe`) is labelled experimental. Browsers capture all tabs.
  `manifest.json` gains `"capture_source": {"mode": "system"|"app", "app": "<exe>", "name": "<display>",
  "switched_to_system_ms": null|<ms>}` (missing = system). The Meetings pane section "Record audio from"
  (`MeetingsPane.Capture.cs`) lists `AudioSessionApps.ListChoices`: apps with render sessions on every
  active output endpoint mapped to their root exe (WebView2 children attributed to their host; Murmur's
  own tree, `claude.exe`, `audiodg`/`svchost`/system sounds excluded), then Zoom, Teams, Teams classic,
  Webex, Slack, Discord, Chrome, Edge, Firefox, then the saved exe. No icons. Below build 19041 the choice
  is disabled with a note.
- **Crash recovery & retention.** On startup, `MeetingRecovery` scans for `status="recording"` manifests,
  repairs WAV headers from file length (`CrashSafeWavWriter.RepairHeader`), transcribes any remaining tail
  in 1 s streaming reads, renders md/srt/vtt, and marks `status="interrupted"`. `MeetingRetention` deletes
  only `mic.wav`/`system.wav` older than `MeetingAudioRetentionDays` (0 = keep forever) via
  `SHFileOperationW` (`FOF_ALLOWUNDO`, Recycle Bin); transcripts are kept forever.
- **Settings pane.** `Settings > Meetings` (`MeetingsPane.cs`) configures `MeetingsDirectory`, meeting
  shortcut (`RecorderBox`), retention days, echo dedup toggle, consent note, meeting detection (on/off + apps), and lists past meetings
  (Open transcript for `meeting.md`, open folder, delete to Recycle Bin). **Speaker labels** offers the extra model
  download, progress and a toggle available after installation. **Label speakers** applies the same
  post-pass to a finished or recovered meeting that still has its system WAV and transcript.

The live diarization test uses `MURMUR_LIVE_ASR=1` with `MURMUR_DIARIZE_WAV` pointing to a
two-speaker 16 kHz mono PCM fixture named `system.wav`. Set `MURMUR_DIARIZE_MODEL` to override the
private test model path. Use public-domain speech clips with more than 10 s of speech per speaker.

### Meeting detection prompt (`src/App/Meetings/Detection/`, namespace `Murmur.App.Meetings`)

Test file: `tests/App/DetectionTests.cs` (group `Detection`; `MURMUR_LIVE_DETECT=1` adds a live check). Asks
"Record this meeting?" when a meeting app starts using the microphone. **It never records by itself.**

- **Setting.** `MeetingDetection` (default **off**) = Settings > Meetings "Ask to record when a meeting starts".
  `MeetingDetectionOffApps` = comma list of app keys the user turned off (default empty: every known app counts,
  and apps added later start on). Keys: `zoom`, `teams`, `webex`, `slack`, `discord`, `browser`. Both are in
  `SettingsChange.Meetings`; the tray starts/stops `MeetingDetector` on change and reads app choices live.
- **Signals (event-driven, no polling).** One dedicated MTA thread (`MeetingDetector`) blocks in `WaitAny` on
  the sources' handles. Primary: `AudioSessionWatcher` — `IAudioSessionManager2.RegisterSessionNotification` on
  every active capture endpoint (enumerated once after registering), `IAudioSessionEvents` per session
  (`OnStateChanged` Active/Inactive/Expired, `OnSessionDisconnected`), `IMMNotificationClient` to re-sync
  endpoints. Session owner PID from `IAudioSessionControl2`; system-sounds and PID 0 sessions are skipped.
  COM callbacks only enqueue + signal; COM work runs on the detector thread. Secondary: `ConsentStoreWatcher`
  — `RegNotifyChangeKeyValue` (subtree, name + last-set, re-armed per change) on HKCU `...ConsentStore\microphone`,
  `LastUsedTimeStop == 0` entries of known apps (read-only; entries already in use at start are a baseline,
  not a trigger; unreliable on Windows 11 26200+, so never the only trigger). The microphone is never opened.
- **Classification (`MeetingClassifier`).** Strict allowlist (`MeetingApps.Known`): `zoom.exe`; `ms-teams.exe`,
  `teams.exe`; Webex exes; `slack.exe`; `discord.exe`; browsers `chrome.exe`, `msedge.exe`, `firefox.exe`. The
  owner PID's ancestry (Toolhelp snapshot taken only on a candidate, cycle- and PID-reuse-guarded by creation
  time) resolves helpers (e.g. `msedgewebview2.exe` under `ms-teams.exe`). Ignored: Murmur's own PID and all
  descendants (ASR worker, `claude.exe` child), `claude.exe` anywhere, `svchost.exe`, `audiodg.exe`, exited
  processes. Browsers count only when one of the browser's visible top-level window titles shows a call
  (`Meet - …`, `… Meeting … | Microsoft Teams`, `Zoom Meeting`, `Webex Meeting`, Slack `Huddle`); landing pages
  and chats do not. Titles are matched in memory only: never logged, stored or shown.
- **State machine (`DetectionCoordinator`, no timer of its own).** Active → debounce 2 s → classify → prompt
  if the app is on, Murmur is not recording a meeting or dictation, the app has no prompted session still
  active, and the app's 2-minute cooldown (starts when its last prompted session ends) has passed. One prompt
  per active spell of a session; a second session or a ConsentStore duplicate of the same app does not prompt.
  Suppressed spells (busy/cooldown) are not prompted later. Browser without a call title: re-check every 3 s
  while that session stays active, for at most 60 s. `NextDueMs()` is `Infinite` whenever nothing is pending,
  so an idle detector has zero wakeups (measured: 0.0 ms CPU over 30 s).
- **Prompt (`MeetingPromptWindow`).** Small black toast above the tray (bottom-right of the work area):
  "Zoom is using your microphone. / Record this meeting?" `[Record] [Not now] [Never for Zoom]`. Never takes
  focus (`WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST`, `MA_NOACTIVATE`, `ShowWithoutActivation`),
  auto-dismisses after 15 s (its one-shot timer exists only while visible). Record runs the normal
  `StartMeeting` flow (local-model check and the one-time consent dialog still apply). Never adds the app to
  `MeetingDetectionOffApps`. Starting a meeting closes an open prompt.
- **Lifecycle.** `Start()` spawns the thread; `Dispose()` stops it (bounded join) and every source unregisters
  its COM/registry callbacks and releases its objects on the detector thread (`LiveRegistrations` → 0).

## Updates (`src/App/Update/`, namespace `Murmur.App.Update`)

Test file: `tests/App/UpdateTests.cs` (group `Update`). `TrayUpdates.cs` (namespace `Murmur.App`) is the
wiring: the tray's half (`partial class TrayApp`), `UpdateBusy` and `UpdateRestart`. The other files use only
`Core.AtomicFile` and `StartupArguments` from outside the module.

**gh.** The repository is private, so Murmur asks the GitHub CLI already signed in on the PC (`GhCli`). Murmur
never reads, passes, stores or logs a token, and makes no network call of its own for updates. `gh.exe` comes
from PATH, then `Program Files\GitHub CLI`, `%LOCALAPPDATA%\Programs\GitHub CLI` and the WinGet links folder.
It runs hidden without input, with prompts, its update notifier and its telemetry off, and is ended on timeout
(lookup 30 s, download 5 min) or when the tray quits. Two commands only:
- `gh api --hostname github.com repos/AkshayReddyGujjula/murmur/releases/latest --jq .tag_name`
- `gh release download v<X> -R github.com/AkshayReddyGujjula/murmur -p Murmur-Setup.exe -p Murmur-Setup.exe.sha256 -D <install>\updates --clobber`

Exit code 4 or HTTP 401 = signed out, HTTP 404 = no access, connection errors = offline, anything else = failed
check; a failed check never counts as up to date. Only codes are logged, not gh's text.

**One click.** **Update Murmur** in the tray menu (**Update to X** once a newer X is known), or `Murmur.UpdateNow`
from Settings > About: look up, compare (`ReleaseVersion`, numeric; only a plain `vX.Y.Z` newer than the embedded
VERSION, never a downgrade), download, check the SHA-256 file and the file's embedded `Murmur.VERSION`
(reflection-only, nothing runs), close the Settings window, swap, restart. No further question. These checks
catch broken downloads; they are not a signature. Every outcome is one tray notice; a missing or signed-out gh or
no access also opens the releases page. A second click while one runs starts nothing. Only
`%LOCALAPPDATA%\Murmur\Murmur.exe` updates itself; other copies open the releases page.

**Busy.** Checked at the click, after the download and right before the swap: a dictation or its delivery, a
re-transcription, a meeting or its transcript, Claude install or sign-in, an open tray dialog, and work in
Murmur's other processes. Those hold a named object (`Local\Murmur.Busy.Models|Files|Labels.<user SID>`,
`UpdateBusy.Hold`) while they run; setup is recognised by its own mutex. New long-running work must do the same.
From that last check until the tray has quit (`UpdateService.Installing`) the tray refuses new dictations and
meetings. An error while closing Settings counts as still open.

**Swap.** Windows allows a running exe to be replaced, so there is no helper process. `UpdateInstaller.Install`
(background thread; locked files are retried for up to 9 s) writes `Murmur.next.exe`, then one `File.Replace` makes it
`Murmur.exe` and the old file `Murmur.previous.exe` (the one backup, kept until the next update). No step of
Murmur's own leaves `Murmur.exe` missing, but inside that call it is, for about 1 ms: a start in that moment fails, and a second click works. Windows documents one halfway error inside that call (1177); the backup is
then put back. After a failure the tray just stays. The tray then quits as usual, which ends the speech worker and frees the mutex, and `Main` (`UpdateRestart.Finish`) starts
`Murmur.exe --updated`. The new tray sets the event `Local\Murmur.Updated.<user SID>` as the last step of its
start and says "Updated to Murmur X". If it exits with an error or isn't up in 60 s, it is ended, the backup is put
back (from a copy: the old tray is still running from the backup) and started with `--update-failed`, which says so. Later versions must keep both switches and the event. The
data folder and `data-location.txt` are not touched.

**Once a day.** `UpdateService.Tick` runs 3 minutes after start and then hourly, and asks GitHub at most once in 24
hours, only to look. Offline is skipped until the next tick; other failures are only logged. One notice per new version.

**`<data>\app\update.ini`**: `AutoCheck` (default 1; Settings > About > "Check for a new version once a day") and
`AvailableVersion` (the newer version the user was already told about). Keys of older versions are dropped at the next save.

**Publishing.** Push a tag `v<VERSION>`: `.github/workflows/release.yml` tests, runs `scripts/package.mjs` and
creates the GitHub release with `Murmur-Setup.exe`, the ZIP and their SHA-256 files.

### Claude Code skill (`src/App/Meetings/ClaudeSkill.cs`)

Opt-in, off by default, meetings transcripts only (never dictation history). There is **no
AppSettings key**: access state is derived from the skill file itself, so the pane, the tray and
tests cannot disagree.

- **File.** `%USERPROFILE%\.claude\skills\murmur-meetings\SKILL.md` (personal skills load in every
  project on this machine). `ClaudeSkill.SkillPathForUserProfile` / `DefaultSkillPath` resolve it;
  tests inject a temp profile and never touch the real `.claude` folder.
- **Marker.** The first body line is an exact `<!-- Managed by Murmur: ... -->` HTML comment
  (`ClaudeSkill.MarkerLine`, after the frontmatter so `---` stays on line 1). `Write` refuses to
  overwrite a file without it; `Remove` deletes the file (and the folder, when empty) only with
  it; `SyncIfInstalled` rewrites only with it.
- **Grant/remove.** Settings > Meetings: "Allow Claude to access meetings" writes the file
  atomically (`JsonUtil.WriteAtomicUtf8`) with the resolved meetings root; a failure shows
  "Couldn't write the skill file: …". Once the marker file exists the pane shows
  "✓ Claude Code can read your meetings", the skill path, and "Remove access", which deletes it.
- **Folder changes.** Changing or resetting `MeetingsDirectory` in the pane rewrites the file
  in that process; the tray does the same on startup and whenever a settings reload carries the
  `Meetings` diff (`Program.SyncClaudeSkillFile`, failures logged, never transcript text).
- **Content.** Frontmatter `name: murmur-meetings`, a `description` naming meetings/calls/what
  was said or decided/action items/"the meeting on <date>", and `allowed-tools` scoped to the
  meetings root: `allowed-tools: "Read(//d/meetings/**)"` for `D:\meetings` (Claude Code's Windows
  rule form: drive letter lowercased, `/` separators, `//` absolute). Grep and Glob cannot be
  path-scoped (a `Grep(path)` rule is ignored), so they are not pre-approved and Claude asks. A root
  whose rule could be misread (spaces, non-ASCII, gitignore specials such as `* ? [ ] ! # ( )`, a bare
  drive, UNC) gets no `allowed-tools` line at all, so every read prompts instead of a wider grant
  (`ClaudeSkill.ScopedReadRule`). The body gives the absolute root, the `yyyy-MM-dd HHmm` folder naming, which files to
  use (`meeting.md` to read, `transcript.jsonl` (`track`/`start_ms`/`end_ms`/`text`) to grep
  with timestamps, `manifest.json` for date/duration/`status`), date and topic search, You/Them
  quotes with `mm:ss` timestamps, and read-only limits (never modify anything, never open `.wav`,
  `recording`/`interrupted` may be incomplete). Under 100 lines. The root is written plainly (no
  YAML escaping needed outside frontmatter); spaces and backslashes are preserved exactly, a
  trailing separator is dropped, and a multi-line root is rejected.

What the current Claude Code docs say (checked 2026-12-10):

- Personal skills live at `~/.claude/skills/<skill-name>/SKILL.md` and load in all projects on
  the machine; the frontmatter must start on line 1, `name` defaults to the folder name, and
  `description` (recommended, truncated with `when_to_use` at 1,536 chars in the listing) is
  what Claude uses to decide when to load a skill automatically:
  <https://code.claude.com/docs/en/skills>
- `allowed-tools` pre-approves the listed tools without prompting once the skill is invoked;
  the grant clears on the next user message after that turn, unlisted tools still follow normal
  permission settings, and managed settings can ignore it:
  <https://code.claude.com/docs/en/skills#pre-approve-tools-for-a-skill>
- Bare tool names in allow rules (as opposed to `Tool(*)`) pre-approve outside the working
  directories too, except protected and network paths; someone who sets
  `permissions.blockReadsOutsideWorkingDirectories` can still refuse outside reads:
  <https://code.claude.com/docs/en/permissions>
  A bare `Read Grep Glob` would therefore pre-approve reads anywhere on disk while the skill is
  active, which is why Murmur writes only the path-scoped `Read(//<drive>/<path>/**)`. On Windows
  "paths are normalized to POSIX form before matching. `C:\Users\alice` becomes `/c/Users/alice`",
  and `Grep(docs/**)` rules don't constrain Grep (checked 2026-12-10). Deny/ask rules, managed
  settings and the block-reads setting still override it. Read-only tools inside the working
  directories need no approval anyway.

Test file: `tests/App/MeetingsTests.cs` (`CheckClaudeSkill`, group `Meetings`): content and
frontmatter, path handling, write/sync/remove, foreign-file protection, and the
`MeetingsDirectory` settings round-trip the skill is built from.

## File transcription (`src/App/Files/`, namespace `Murmur.App.Files`)

Test file: `tests/App/FilesTests.cs` (group `Files`). Offline only: the configured local model
through `LocalTranscriber`/`AsrClient`; this feature never uses Claude. No ffmpeg is bundled -
decoding is Windows Media Foundation, built into Windows 10/11.

- **Decoder (`MediaFoundationDecoder`).** `IMFSourceReader` via manual COM vtable calls on a
  dedicated MTA thread (no RCW interfaces). It first asks the reader's converters for float32
  mono 16 kHz (`SetCurrentMediaType` with `MFAudioFormat_Float`); when that is refused it reads
  the native decoded PCM type (PCM 8/16/24/32 or float32, any channel count) and downmixes +
  resamples with `PcmResampler`. Samples stream to the caller in small blocks - a long file is
  never loaded whole. `Probe` reports duration (`MF_PD_DURATION`, 100 ns units) and native format
  without decoding. Unsupported/damaged/DRM files raise `MediaDecodeException` with a user-facing
  message (no-audio-stream and unsupported-format HRESULTs are named; the raw HRESULT is appended).
  Verified formats: wav, mp3, m4a/AAC, flac, mp4 audio (video ignored); mkv/webm/wma decode
  wherever Windows has the codecs.
- **Job (`FileTranscriptionJob`).** Streams the decode into a scratch 16 kHz WAV
  (`CrashSafeWavWriter`, under `FileTranscriptionEngine.ResolveScratchDirectory(output)` =
  `MURMUR_FILES_SCRATCH` or a hidden `.murmur-tmp` folder in the output folder, so it is on the output
  drive rather than `%TEMP%` on C:; the WAV and the emptied folder are deleted when the run ends). Each
  run first sweeps `murmur-file-*.wav` older than 1 hour from its scratch folder and from the legacy
  `%TEMP%\murmur-files`; tray startup sweeps the legacy folder too (crash/kill leftovers) while feeding
  `MeetingChunker` (quiet-point cuts, 30 s hard cap, 0.25 s read padding). If the VAD hears no
  speech at all, the file is tiled at 25 s chunks so an explicit request still reaches the engine.
  Each chunk is read back from the WAV by sample offset and transcribed one at a time through
  `IFileTranscriber` (`LocalFileTranscriber` adapts `LocalTranscriber`); chunk text gets the
  faithful meeting rules (`MeetingTextRules.CreateSafePipeline`: replacements + vocabulary on,
  snippets/fillers/self-corrections off) via the caller's post-processor, and contiguous chunks
  drop up to 3 repeated leading words (`MeetingExporter.TrimOverlapPrefix`). Progress is reported
  as `FileTranscriptionProgress` (stage, overall fraction with decode weighted 25%, ETA, chunk
  counts) on the job thread. `Cancel()` is thread-safe: it stops the decode, cancels the engine
  run in flight, and abandons the job before any output is written.
- **Memory.** At most one file transcription runs at a time. Before loading a model, the CLI and
  the pane call `FileTranscriptionEngine.CheckMemory`: it resolves the same plan as
  `LocalTranscriber` (`LocalModelResolver` + bench.json), estimates the load with
  `MemoryGate.EstimateLoadBytes`, and refuses with a clear message when the projected system RAM
  exceeds 90% (`LocalMemory.CheckSystem`) - the same ceiling the worker enforces at Load, so the
  tray worker and a file worker cannot both load a 2B model on a tight machine. No model/runtime
  is the same refusal, pointed at Settings > Models/Engine. The pane also stops its worker
  (`LocalTranscriber.Stop`) when its queue finishes.
- **Output (`FileExporter`).** `.txt` (`[HH:MM:SS] text` lines), `.md`, `.srt` and `.vtt` with
  cue timestamps, written next to the source file or into a chosen folder. The default outputs are
  `.txt` and `.md`; `.srt` and `.vtt` remain options (`--format all` writes all four). Existing
  transcripts are never overwritten: the stem gains ` (2)`, ` (3)`, ... shared across formats.
  Writing is atomic (temp sibling + replace, swap retried as in Core). Time formatting/escaping reuse
  `MeetingExporter`; file transcripts carry no You/Them speaker labels.
- **CLI.** `Murmur.exe --transcribe <file> [--out <folder>] [--format txt|md|srt|vtt|all]`
  (also `--format=txt,srt`, comma lists). Omitting `--format` writes `.txt` and `.md`. Prints
  progress to stdout; Ctrl+C cancels. Exit codes:
  0 ok/help, 1 usage, 2 input not found, 3 decode failed, 4 engine not ready (incl. the RAM
  pre-check), 5 transcription failed, 6 cancelled, 7 output write failed. `StartupArguments`
  gains `TranscribeSwitch`/`IsTranscribe` (bare `--transcribe` is a usage error, never the tray).
  Murmur.exe is a GUI (`/target:winexe`) app: `CliConsole.Connect` keeps any stdout/stderr the
  parent redirected (pipe, file, console handle) and reopens a missing one on the parent console
  (`AttachConsole(ATTACH_PARENT_PROCESS)` + `CONOUT$`), re-enabling Ctrl+C (`SetConsoleCtrlHandler(NULL,
  FALSE)`, since `start /b` ignores it) so `Console.CancelKeyPress` cancels the job. A console prompt does
  not wait for a GUI app, so run it as `start "" /wait /b Murmur.exe --transcribe <file>` in cmd
  (`%ERRORLEVEL%` is then the exit code) or `Murmur.exe --transcribe <file> | Out-Host` in PowerShell
  (`$LASTEXITCODE`); run bare, the prompt returns at once and output interleaves with it. The usage text
  says the same. Scripts that capture output (pipes) need no wrapper.
- **Settings pane & tray.** `Settings > Files` (`FilesPane.cs`): drag & drop or Browse (multi-
  select), a queue processed one file at a time, output-format checkboxes (text and Markdown on by
  default), next-to-source or a chosen folder, progress bar with ETA, Cancel, and Open result
  (opens the `.md`, falling back to `.txt`). During a run the format checkboxes disable (the job snapshots
  the formats at start) and the progress bar is visible; while idle the bar is hidden. **Transcribe** is the
  white primary button and stays disabled until files are queued and a model and runtime are ready
  (Browse… stays enabled so files can be queued while a model installs). The output-folder label reads
  "Saved next to each source file." under its checkbox, "Choose an output folder with the button below."
  until one is picked, then the chosen path. With no model/runtime it shows
  why and a **Go to Models…** button. The tray menu item "Transcribe a file…" launches
  `Murmur.exe --settings-files`, which opens Settings directly on the Files pane
  (`SettingsProgram.RunPane("Files")`). Pane colours/fonts come only from the shared
  `SettingsForm` statics.
- **Live test.** Gates on `MURMUR_LIVE_ASR=1` like `LocalTests`: private runtime + models under
  `D:\murmur-dev` by default (`MURMUR_ASR_RUNTIME`, `MURMUR_ASR_MODELS`, `MURMUR_ASR_WAV`
  overrides; the default wav is a LibriSpeech test asset, never a user recording), run through
  the real job + `LocalTranscriber`, asserting segments, all four outputs and a sane RTF.
