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
   tray menu and choose Sign in"), Faulted. NeedsSetup -> Failed("Claude needs one-time setup —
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
    public string LocalModelId = null;          // .gguf file name without extension; null = recommended
    public LocalBackendMode LocalBackend = Auto;// Auto | Vulkan | Cpu
    public int LocalIdleMinutes = 5;            // clamp 1..240; the local worker exits after this long idle
    public LocalStyleMode LocalStyle = Clean;   // Clean | Verbatim; TextRules.Verbatim forces Verbatim
    public LivePreviewMode LivePreview = CaptionPill; // Off | CaptionPill | TypeLive | Both (offline mode only)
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
    public bool FixSelfCorrections = true;
    public bool FuzzyVocabulary = true;
    public bool FormatTechnicalText = true;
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
    public void Clear();                          // deletes file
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
  without loading managed `System.Windows.Automation` assemblies). The take still goes to Recent.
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
  are kept. Paste last always targets the current window.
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
  and other GDI objects, and aborts cleanly if snapshotting exceeds 250 ms or 64 MiB (logged).
- **Restore timing.** After Windows accepts the paste chord, a tray timer allows 650 ms for the target
  to read the clipboard, with up to another 500 ms if a reader still holds the clipboard open. Windows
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
  pre-copy password refusal also raises a tray notification when the overlay is unavailable.

Existing INI files use Always ready and 15 minutes when those engine settings are absent or invalid.
Murmur reloads `text-rules.json` by modification time (through `TextRulesReader`) and processes completed
takes before clipboard delivery and history. A busy file keeps the last good rules and the modification
time is not cached, so the next take retries. The installed default is `%LOCALAPPDATA%\Murmur\text-rules.json`.
Portable copies and installs with a configured data location use their resolved data root.

Fuzzy vocabulary matches require at least five ASCII letters in the term, equal Soundex codes
and Levenshtein distance at most 20% of the longer letter count. The embedded list of 2,500
frequent English words protects whole candidates after joining their words. In longer phrases,
a listed component must also keep its spelling. If two terms qualify for the same span, the
best normalized distance must lead by at least 0.05. Each transcript gets up to three fuzzy
rewrites. Explicit sounds-like entries and exact vocabulary casing work with short terms.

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
sentence leaves the next word capitalized. For example, `So, um. Let's go.` becomes `So. Let's go.`.
Punctuation cleanup collapses consecutive commas and drops commas before sentence-ending marks
or at the end of the take. Protected text keeps its punctuation. Cleanup can also collapse
repeated words and two- or three-word phrases across whitespace or a comma, and hyphenated stutters
with a matching prefix. Allowlisted doubles such as `that, that` keep both words.

`FixSelfCorrections` runs independently of `RemoveFillers`. It requires two items of the same kind
(weekdays, months, capitalized names of up to three words, or numbers) and accepts cues between
commas. The `sorry` cue preserves ordinary apologies after openers such as `well` and `thanks`
and after sentence-initial names. A period or exclamation before `Sorry,`, `No,` or `I mean,`, or
the compound cue `, no wait, actually`, requires a replacement of at most three words that ends the
reply. A standalone weekday such as `Tuesday. Sorry, Wednesday.` can be corrected across the
sentence break. Standalone integers are eligible for correction. Structured numeric text and
quoted or code spans stay protected.

**Voice commands** run first, on the raw take (after the Verbatim check and the whole-take snippet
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
}
public sealed class ShortcutHook : IDisposable { // WH_KEYBOARD_LL (+ WH_MOUSE_LL) on its own thread
    public ShortcutHook(Action<ShortcutAction> sink);  // sink runs on the hook thread and must only post
    public bool Start(ShortcutConfig config, int timeoutMs); // false: SetWindowsHookEx failed
    public void Configure(ShortcutConfig config); public void SetTakeActive(bool active);
    public event Action<string> Diagnostic;     // from the hook thread's loop, never from the callback
}
```

- **Modes.** Toggle: press starts, press again stops. Hold: press starts, release stops. Hybrid (new
  installs): press starts; a release within `HoldThresholdMs` locks the take on and the next press stops
  it; a longer hold stops on release. A press during any take stops it. Program reports the real take
  state with `SetTakeActive` (tray start, delivery, failure, a refused start), and ignores Start/Stop that
  no longer fit.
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
- **Esc** cancels (and is swallowed) only while a take is active and `EscapeCancels` is on.
- **Extras.** `PasteLastShortcut` re-delivers the newest Recent entry (or the in-memory last transcript
  when history is off) through the same password, elevation, terminal and clipboard rules as a take, and
  **always pastes**, even with auto paste off (`DeliveryRules.ShouldPaste(autoPaste, explicitPaste)`);
  Enter-after-paste still needs auto paste on. A refused or blocked paste falls back to copy-only with the
  usual message. `MeetingShortcut` logs "Meeting shortcut pressed (Phase 7)." Extras need
  a main key. Load and `NormalizeShortcuts` reject invalid or conflicting bindings: dictation falls back
  to Ctrl+Space; an extra falls back to its default, or turns off if the default also collides.
- **Mouse.** `WH_MOUSE_LL` is installed only while `MouseTrigger` is set. The chosen side button acts as
  the dictation trigger with the same mode rules, and its press and release are swallowed.
- **Threading and watchdog.** The callback copies the event, feeds the machine and calls the sink (which
  does `Control.BeginInvoke`). Config and take-state changes are posted to the hook thread. Windows
  silently drops a low-level hook whose callback exceeds `LowLevelHooksTimeout`; once a second the thread
  checks whether a modifier is physically down (`GetAsyncKeyState`) while no keyboard callback arrived for
  1.5 s (a held key auto-repeats, so silence means the hook is gone) and reinstalls. It also reinstalls
  every 5 minutes while no trigger is held. Each reinstall sets the new hook before removing the old one.
  Before each key-down the machine forgets held keys that `GetAsyncKeyState` reports up (missed key-ups
  after Win+L or a dead hook); swallowed keys are skipped because Windows never recorded them.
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
public sealed class TakeAudioSnapshot {
    public readonly int TakeId, SampleRate, SampleCount; public readonly bool Truncated;
    public short[] ToInt16(); public float[] ToFloat32(); public void Clear();
}
public sealed class TakeAudioBuffer {    // in-memory 16 kHz mono s16, 64 KB segments, 15 min (28.8 MB) cap
    public event Action<string> Diagnostic;
    public void Begin(int takeId); public void Append(short[] samples, int offset, int count);
    public void End(); public void MarkUnavailable(string reason);
    public void KeepForRescue(int takeId); public bool ExpireRescue(); public void Discard();
    public TakeAudioSnapshot Snapshot(); public short[] SnapshotInt16(); public float[] SnapshotFloat32();
    public float[] SnapshotFloat32(int startSample, int count); // ranged copy without cloning the whole take
    public bool TryGetRescueAudio(out TakeAudioSnapshot snapshot);
}
public sealed class MicLevelMeter : IDisposable {
    public MicLevelMeter(); public MicLevelMeter(TakeAudioBuffer takeBuffer);
    public event Action<float> Level;     // 0..1 meter value ~25-30/s, raised on a background thread
    public event Action<string> Error;    // device open failure / invalidation; never throws from Start
    public event Action<string> Diagnostic;
    public bool IsRunning { get; }
    public void Start();                  // WASAPI shared-mode event-driven capture (eCapture/eConsole, ~20 ms)
    public void Stop();                   // on dedicated MTA thread; falls back to waveIn (winmm) if WASAPI init fails
    public void Dispose();                // idempotent; non-blocking Start/Stop; suppresses callbacks & appends after Stop
}
```
The capture stream feeds both the on-screen waveform meter and an in-memory `TakeAudioBuffer` (16 kHz mono s16 PCM, 64 KB segments, hard-capped at 15 min / 28.8 MB). Capture runs only during active takes; audio is never written to disk and buffers are overwritten with zeros on `Discard()`. `Program.cs` discards the buffer immediately on successful transcript delivery or cancel, retains the last failed take in memory for up to 10 minutes or until the next take starts (for Phase 5 local rescue via `TryGetRescueAudio`), and marks the buffer unavailable if WASAPI falls back to `waveIn`.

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
                                                  // Error: red text, width fits text (max 420), hides after 3.5 s.
    public void ShowResult(bool copied, string description, string finalCaption = null); // Done/Error; a Done with
                                                  // finalCaption keeps the caption card showing the final text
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
catalogue or a replacement at `<root>\models.json` that keeps the embedded speaker labeling pin.
The embedded catalogue includes five ASR GGUFs, an optional diarization GGUF,
and the Windows x64 transcribe.cpp 0.6.0 CPU/Vulkan bundle. All entries pin
HTTPS URLs, file sizes and SHA-256 hashes. Embedded ASR GGUF IDs match their
filenames without the extension, as used by the local resolver.

`Nemotron-3-Diarization-Q8_0.gguf` (108,664,384 bytes) comes from the
[Nemotron-3-Diarization GGUF repository](https://huggingface.co/handy-computer/Nemotron-3-Diarization-gguf)
under [OpenMDW-1.1](https://openmdw.ai/license/1-1/).
Its SHA-256 is `8bb6dbb3de10c94f2b413e83e0219f6a7c4a86e3a9be3074e2b46e17b9770028`.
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
downloads can resume from their cached partial archive.

Imports work offline. GGUF import reads little-endian v2 or v3 metadata and
copies the file by default. An opted-in hardlink shares changes with the
source when the filesystem supports it. Folder import copies the expected files
from a known layout. Deletion takes a model ID and refuses reparse points. It first renames the
model folder to a `.deleting-<guid>` sibling. NTFS refuses that while a file inside is open, for example
while a worker reads the GGUF during a load or another program has it open. The model then stays
installed and the error says it is in use. After the rename, the tree is deleted. Leftover
`.deleting-*` folders are never listed and the next delete removes them. A loaded model does not keep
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
| `Murmur.UpdateCheck` | PostMessage | manual update check (at most one per 30 s); the tray shows the result (see Updates) |
| `Murmur.UpdateInstall` | PostMessage | open the tray's own Install / Later / Skip dialog for the update the last check found, else check (as above). At most once per 30 s (its own cooldown, separate from `UpdateCheck`'s). Never installs by itself |
| `Murmur.SetupRequest` | PostMessage, wParam = action, lParam = setup window | see First-run setup; ignored unless the window is a top-level window titled `SetupProgram.WindowTitle` ("Murmur Setup") owned by another process whose full image path equals the tray's (`IpcPeer.IsSetupWindow`), so the tray's own message window and look-alike exes are refused |

`SettingsDiff` flags: `Shortcuts` (dictation, mode, hold threshold, paste-last, meeting, mouse,
Esc) → hook `Configure` or fallback re-registration; `Engine` (mode only) → warm or unload as the
old menu did; `Overlay` → `PlaceAtTop`; `KeepHistory` off → clear and delete history.dat;
`HistoryLimit` → `TranscriptHistory.Limit`; `Paste` (auto paste, destination) → cancel a pending
paste; `Models` and `Local` (transcriber, local model, backend, style, local idle minutes, runtime
folder) → reconfigure the local engine; a transcriber change also unloads Claude (Local only) or warms it
as at startup (Auto/Claude only), and Claude only stops the local worker. Idle minutes, private clipboard
and Enter-after-paste are read live.

**History ownership.** The tray keeps history in memory and rewrites history.dat on every take,
so a write from the settings process would be lost on the next take (TranscriptHistory's lock is
in-process only). The window therefore reads history.dat read-only (DPAPI, same user) and asks
the tray to delete or clear. Only when no tray window exists does it edit the file itself.

**Panes.** General (autostart, Run setup again…, overlay position, keep history + limit, clear history, logs
folder) · Shortcuts (`RecorderBox` recorder + presets, mode with explanation, hold threshold
100–1000 ms, mouse side button, Esc cancels, paste-last and meeting recorders, inline conflict
error) · Paste (auto paste, destination, Enter after paste, private clipboard) · Engine (Transcriber
Auto / Claude only / Local only with a one-line explanation; Claude lifetime with idle minutes 1–240;
local engine: model = "Recommended (auto)" or a scanned model, backend Auto / GPU (Vulkan) / CPU, style
Clean / Verbatim, keep loaded 1–240 minutes, runtime folder with Change… and Use default, and "Test local
engine", which probes the GPU in a child, then loads the model in a worker child of the settings process
and transcribes a generated 1 s tone, reporting model, backend, load and run time; no microphone audio) ·
Text (five clean-up toggles; Replacements, Vocabulary and Snippets grids, Snippets with a Mid-dictation
column (`Anywhere`); vocabulary CSV import/export as `Term,SoundsLike1|SoundsLike2` with RFC 4180 quoting,
merged by term; Add word… and Teach a word…; a live Test tab that also notes "then presses Enter"; open the
rules file; Voice commands grid with phrases separated by `;`, on/off, Reset to defaults and a link to
Snippets for custom phrases) · Models (`ModelsDirectory` with folder picker, installed list
with size and delete, .gguf import with progress and cancel, disabled download button,
hardware summary) · History (search, list, preview, copy, delete, clear all; Add to vocabulary… from the button or the
right-click menu, with the text selected in the preview as the sounds-like spelling) · Stats (keep usage stats, words today/this week/all time,
average speaking speed, time saved at an editable typing WPM, dictation count, Claude/Local share, 30-day GDI bar chart, reset) · About (version
from the embedded `VERSION` resource, links, licences note). Ctrl+Tab cycles sections. A row caption, inline
suffix or note belonging to a disabled control dims with it (`Theme.DisabledText`); General's **Clear history…**
is disabled while history is off; Engine's runtime folder shows the resolved path in Ink on its own line with any
problem (not found / unsafe ACL) on a separate red line below, wrapping at the pane width; the Stats bar chart
draws the last 29 days in Muted, today in Link blue with a "today" caption under the axis; the Shortcuts preset
combo carries an inline "preset" suffix and an idle `RecorderBox` shows a muted "— click to record" hint after
its binding; Text's Remove selected buttons enable only when a real (non-new) row is selected, the tab control
is tall enough for the Vocabulary button bar to wrap its fifth button onto a second row, and the read-only Test
output is drawn in Muted on Sidebar so it cannot be mistaken for the editable input; History's preview shows a
scrollbar only when a transcript is selected, and the empty search cue banner is repainted in Muted (the native
cue colour cannot be set).

**Vocabulary edits from dialogs.** Add word, Teach a word and History's Add to vocabulary go through
`SettingsForm.AddVocabulary`: when the Text pane is built it merges into its grid and saves (so its next
save cannot drop the addition; a row with an error blocks it with a message), else
`VocabularyTeaching.AddToFile` writes text-rules.json and the tray is notified.

**Teach a word** (`TeachWord.cs`). The user types the word and records it up to three times. Capture uses
`MicLevelMeter` + `TakeAudioBuffer` on the default microphone (no picker); `RecordingStopPolicy` stops at
3 s, or after 0.7 s below about -45 dBFS once speech above about -39 dBFS was heard; a live `LevelBar` (Card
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

The tray menu keeps only: status headers, Start/Stop/Cancel dictation, Auto paste, Recent,
Settings…, Run setup…, Update Murmur… (Install Murmur X… once a check found X), Install Claude Code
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
   change of at least two characters (auto paste or Ctrl+V; typing adds one at a time). Auto paste and
   Paste into are saved as they change.
8. Finish: Start with Windows (default on for a first run, else the current state), a ✓/✗ summary with
   Fix links to the page, Open Settings, Done.

**Saving.** `SetupChoices` holds the wizard's fields and a baseline; `ApplyTo` writes only fields that
differ from the baseline over a freshly loaded settings.ini (so tray menu or Settings changes made
meanwhile survive), `AppSettings.Save` writes atomically, the baseline moves, and `Murmur.SettingsChanged`
is posted. Saves happen on entering Try it, for its paste options, after a model download, and on Done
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
- `Murmur.exe --hardware-facts` (exact, alone) runs `HardwareProbe` and prints `LocalHardwareFacts`
  (`vulkan=0|1`, `freeVramMiB`, `key=<GPU name>|<vendor:device>` or `cpu|<CPU name>`). The tray runs it
  as a child on the first local use and caches it for 30 minutes, so WMI and GPU driver libraries never
  load in the tray. Integrated GPUs report less than the 2B threshold.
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
0/1; enums are range-checked; trailing bytes are an error. A bad length prefix cannot be
resynchronised: the worker sends `ErrorReply` and exits 4. A bad payload gets an `ErrorReply`
and the worker keeps serving.

| Type | Request | Reply |
|---|---|---|
| 0x01 Hello | `u32 protocol(=1), str runtimeDir (absolute), u32 idleExitSeconds` | 0x81 `i32 error, str msg, u32 protocol, str runtimeVersion, str commit, i32 pid` |
| 0x02 Load | `str modelPath, u8 backend(0 cpu, 1 vulkan), i32 threads(0 auto), u8 style(0 clean, 1 verbatim), u8 timestamps(0 none, 1 word), u32 memoryLimitMB(0 default), u8 maxSystemRamPercent(0 = 90), bool allowCpuFallback` | 0x82 `i32 error, str msg, str backendUsed, bool fellBackToCpu, str arch, f64 loadMs, bool vocab, bool style, u64 privateBytes` |
| 0x03 Transcribe | `u64 id, u8 format(0 f32, 1 s16), u32 rate(=16000), u32 samples(<= 10 min), bytes pcm, str[] vocabulary(<= 1024)` | 0x83 `u64 id, i32 error, str msg, str text, bool suspect, bool truncated, i32 chunks, f64 runMs, f64 audioMs, str backend, u64 peakPrivate, u32 n, (i64 t0Ms, i64 t1Ms, str word) x n` |
| 0x04 Cancel | `u64 id` (handled on the reader thread; no reply; the Transcribe returns `Cancelled`) | none |
| 0x05 Unload | empty | 0x85 `i32 error, str msg` |
| 0x06 Status | empty (answered on the reader thread, even while busy) | 0x86 `i32 error, str msg, u8 state(0 empty, 1 loaded, 2 busy), str model, str backend, u64 private, u64 workingSet, u64 peakPrivate, i64 idleMs, i32 pid` |
| 0x07 Shutdown | empty | 0x87 `i32 error, str msg`, then exit 0 |
| 0x08 Diarize | `u64 id, str modelPath, str systemWavPath, u8 maxSystemRamPercent` | 0x88 `u64 id, i32 error, str msg, i64 audioMs, f64 runMs, u32 n, (i64 startMs, i64 endMs, i32 speakerId) x n` |
| 0x09 Preview | `u64 id, u64 revision, i64 windowStartMs, u8 format(0 f32, 1 s16), u32 rate(=16000), u32 samples(<= 30 s), bytes pcm, str[] vocabulary(<= 1024)` | 0x89 `u64 id, u64 revision, i64 windowStartMs, i32 error, str msg, str text, bool aborted, f64 runMs, f64 encodeMs, f64 audioMs, u32 n, (i64 t0Ms, i64 t1Ms, str word) x n` |
| — | any request before Hello, unknown type, bad payload | 0x8F `i32 error, str msg` |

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
  CPU load (the Vulkan driver never loads), CPU+Vulkan for a Vulkan load. A later Load that
  needs a backend outside the mask returns `BackendLocked`; the client restarts the worker.
  `backendUsed` comes from `transcribe_device_get_info(model device).kind`. A Vulkan load
  failure, or a backend error mid-run, reloads on CPU when `allowCpuFallback`.
- **RAM gate before Load:** projected system RAM (used + estimate: CPU = file size + 384 MiB,
  Vulkan = file size / 8 + 384 MiB) must be ≤ `maxSystemRamPercent` (default 90), else
  `InsufficientMemory`. One model per worker.
- **Chunking:** every native call is ≤ 30 s (hard cap 35 s; the engine refuses more). Cuts are
  at the lowest-energy 100 ms window in the last 5 s before the limit (the same rule as
  Cohere's internal chunker); each chunk is fed with 0.25 s of padding on both sides. Text is
  joined dropping up to 3 leading words of the next chunk that repeat the previous tail;
  word timestamps are kept by midpoint inside each chunk's own core range.
- **Serialised runs:** one work thread runs Hello/Load/Transcribe/Diarize/Unload in order.
- **Speaker labeling:** Hello checks for the pinned DLL's DIARIZE exports. Diarize unloads any
  ASR model and uses CPU with the existing RAM gate (90% maximum projected physical use) and private
  memory watchdog. It verifies the built-in model size and SHA-256 under a read lock before native
  load, checks the file and folder for untrusted write access, and rejects links. The worker reads the
  canonical finalized s16 `system.wav` in 30 s blocks into one native session using the default
  offline preset (30.4 s lookahead). It frees the model and session before replying. Cancel uses the
  request ID and the native abort callback. The client timeout is the load budget plus three times
  the WAV duration. The next speech transcription reloads its ASR model.
- **Repetition guard:** a 3+-word n-gram repeated ≥ 4 times in a row marks the reply `suspect`
  and cuts the chunk text after the first copy.
- **Memory guard:** private bytes are sampled every 200 ms. Over the limit, the native abort
  callback stops the run between decode steps, the model is unloaded and the reply is
  `MemoryLimit`; if still over after 5 s (e.g. stuck in the encoder) the worker kills itself
  (exit 86, which the client reports as `MemoryLimit`). Default limit: 3584 MiB for model
  files > 1 GiB, else 1536 MiB; on Vulkan add the file size + 1024 MiB, because WDDM mirrors
  VRAM allocations into private commit (Cohere 2B on Vulkan peaked at 3.6 GB private with
  ~0.2 GB resident).
- **Idle exit:** no request for `idleExitSeconds` (client sends idle-unload + 60 s) → exit 5.
- Cohere models get `language = "en"`; style is set only when the model supports it;
  vocabulary goes only to models that support it, minus terms with `: @ / \` (they break
  Parakeet's boosting), at most 256.
- Transcript text is never logged; native WARN/ERROR lines go to the worker's stderr, which
  the client drains and discards.

### Client (`AsrClient`, never throws to the caller)
- `Load(request)`, `Prewarm(request)` (background start + load; call when a take starts),
  `Transcribe(float[] pcm16k, string[] vocabulary)`, `Cancel()` (any thread), `Status()`,
  `Unload()`, `Stop()` (Shutdown, then kill), `Dispose()`.
- Timeouts: connect + Hello 15 s, Load 180 s, Transcribe `max(10 s, 3 × audio length)`.
  No reply in time → the worker is killed. On Timeout, WorkerCrashed, or a Protocol error the
  client itself detected, the client restarts the worker once, reloads the last model and retries;
  `Restarted` is set. A request the worker rejected with an `ErrorReply` is returned as is: the
  worker is still serving, so it is not restarted. `MemoryLimit` and `Cancelled` are not retried.
- NaN and infinite samples are replaced with 0 before sending (the worker rejects them); the
  caller's buffer is not changed.
- Idle policy (`AsrIdlePolicy`): after `IdleUnload` (default 5 min) without a request the
  worker is stopped, so all its memory returns to the OS; the next Transcribe restarts it and
  reloads the last model.

### Backend validation (`BackendValidator`, `BenchStore`)
`Validate(client, modelPath, wavPath, expectedText, hardwareKey, modelsRoot, threads)` runs
the first 5 s of a caller-provided WAV (16 kHz mono s16; no user audio in the repo) on Vulkan
with fallback disabled, twice (the second, warm run is timed). Empty output, normalised WER
> 0.5 against `expectedText` (or against the CPU transcript when none is given), a crash or a
load on the wrong backend marks Vulkan `bad`, and the recommendation is CPU. Results go to
`<modelsRoot>\bench.json`: `hardwareKey → model id (file name) → "cpu"|"vulkan" →
{Status, LatencyMs, LoadMs, Wer, Reason, CheckedUtc}`. A corrupt file is ignored. At any level,
a `null` or non-object value counts as absent.

### Tray integration (Phase 5b)

Pure pieces live in `LocalSelection.cs` (tested in group `Local`); `LocalTranscriber` is the tray-side
controller; Program wires them.

- **Models without the store marker.** `LocalModels.Scan(root)`: every non-link, non-dot-named folder directly
  under the models root that holds exactly one `.gguf` is a model. Dot-named folders are the store's work
  folders (`.import-*`, `.deleting-*`); its id is the file name without extension (the
  bench.json key). Tier by name: `cohere-transcribe` + `nano` → Nano, `cohere-transcribe` → 2B,
  `parakeet` → Parakeet, else Other. Pointing `ModelsDirectory` at `D:\murmur-dev\models` works.
- **Runtime.** `LocalRuntime.Resolve(setting, modelsRoot)`: the configured folder only, else
  `<models root>\runtime\transcribe-cpp-0.6.0`, else `%LOCALAPPDATA%\Murmur\runtime\transcribe-cpp-0.6.0`
  (no parent-directory fallback). Relative, UNC/network, device, and reparse-point paths are rejected.
  A candidate counts when it, or exactly one of its non-reparse-point subfolders (the release zip's
  platform folder), holds a non-reparse-point `transcribe.dll`. Future runtime downloads (Phase 6c)
  must verify the pinned tarball SHA-256 and satisfy the same per-DLL pins.
- **Resolver** (`LocalModelResolver.Resolve`). A chosen model wins (backend: forced, else Vulkan when
  usable and not marked bad). Otherwise: 2B on Vulkan when Vulkan is usable, not bad for 2B and free VRAM
  ≥ 4096 MiB (forced CPU never picks 2B); else Nano, then Parakeet, then Other, then 2B, each on Vulkan
  when usable, not bad and free VRAM is unknown or ≥ 1536 MiB, else CPU. Within a tier the largest file
  wins (Q8_0 before Q4_K_M). A chosen id that is no longer installed falls back to the recommendation.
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
  engine id; `LocalTranscriber.Prewarm` loads the model in the background. Stop → `TakeAudioBuffer`
  snapshot → `Transcribe` on a pool thread → posted back → the same `DeliverTake` path as Claude (text
  rules, clipboard, auto paste, history, buffer discard). Takes over 2 minutes set the tray tooltip to
  "Transcribing locally..." while the overlay shows Working. Failures keep the audio for rescue (10 min)
  and show "Local transcription failed: …" or "No speech heard". Cancel cancels the run in flight.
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
- **Threading.** `LocalTranscriber.Configure` runs on the UI thread. It publishes the new config without
  waiting for the engine lock, which a load or run can hold for up to 180 s. It drops an idle stale worker
  only when that lock is free. Each `Transcribe` and `Prewarm` reads the config once when it starts. The
  next call replaces the worker when the process settings changed. `Cancel()` cancels every call that
  started before it, whether running or waiting. A call that starts later never clears that cancel. Local only unloads Claude and never warms it.
- **Vulkan validation (simplified).** No separate validation clip and no user audio is persisted. Vulkan is
  trusted until it misbehaves on a real take: a Vulkan load that fell back to CPU, a run that ended on CPU,
  a backend/load/run error or a crash, or empty text from audio with sound. Each is a strike (in memory,
  per hardware key and model); the take is retried on CPU right away when its output was not already from
  CPU. The second strike writes `vulkan: {Status: "bad"}` to `<models root>\bench.json`, and the resolver
  then plans CPU for that model. The first good Vulkan take writes an `ok` record if none exists.
  `BackendValidator` stays available for an explicit check.
- **Transcript text** is never logged; the tray logs model, backend, load/run ms and audio seconds.

### Offline live preview (`LivePreview.cs`, `LiveTyping.cs`, `OverlayLivePreview.cs`, `LivePreviewWiring.cs`)

Offline mode only (Claude mode has no interim text; Settings > Engine states this explicitly under
**Live preview (offline)** with choices `Off` / `Caption pill` (default) / `Type live into the app` / `Both`).

- **Rolling-window two-session decode (`0x09 Preview` / `0x89 PreviewReply`).** Uses the same loaded
  model instance with a lazily created second `transcribe_session` (`previewSession`) and its own abort
  callback (`RunPreview`, `TRANSCRIBE_TIMESTAMPS_WORD` with the shared `TRANSCRIBE_ERR_UNSUPPORTED_TIMESTAMPS`
  fallback to `TRANSCRIBE_TIMESTAMPS_NONE`, adding `MemoryGate.PreviewSessionHeadroomMB` = 256 MiB to
  the default private-byte cap when used). The worker coalesces pending `Preview` frames (keeping only
  the latest window) and always prioritizes `Transcribe`/`Diarize`/`Unload`/`Shutdown`. Sending
  `Cancel(previewId)`, a final `Transcribe`, or `Diarize` aborts any in-flight preview. At key-up,
  a take cancellation token also prevents queued preview requests from reaching the worker.
- **Cadence & guardrails (`LivePreviewScheduler`).** Discrete Vulkan GPUs start at 1.1 s with a
  5 s window, 550 ms stride, and 50 ms polling. CPU with Nano, Parakeet, or Other is the same with a
  700 ms stride. Integrated Vulkan GPUs use a 6 s window and 1.5 s stride, start at 2.5 s and poll
  every 250 ms. Cohere 2B on CPU has no live preview. Windowing keeps up to 1.3 s of committed audio
  for context on discrete Vulkan GPUs and CPU, and 1 s on integrated GPUs. When a decode starts more
  than two strides late, the window may be twice as long so no uncommitted speech is skipped.
  Auto-off on battery (default), Windows Battery Saver
  (`SYSTEM_POWER_STATUS.SystemStatusFlag`), battery < 25%, or during meeting recordings. The next
  decode waits long enough to keep the observed decode cost within 30% duty, and one cheap decode
  restores the normal cadence. Drift is measured against the slower of the calibrated and the
  profile's nominal RTF, so cheap short first windows don't make full windows look slow. RTF drift
  above 1.5× for three updates raises the minimum stride by 50%. A 5 s stride cap triggers window reduction when further backoff
  is needed. RTF drift above 2.5× for two updates or budget exhaustion disables preview for the
  rest of the take. Power state is injectable
  (`IPowerStateProvider`) for offline testing.
- **Commit logic (`LocalAgreementCommitter`).** LocalAgreement-2 over word timestamps with
  seam deduplication. The live-edge stability margin is 180 ms on discrete Vulkan GPUs
  and CPU, and 300 ms on integrated GPUs. Standalone left-attaching punctuation tokens attach
  to the preceding word in `PrepareWords`, and remaining punctuation-only tokens compare raw text so
  standalone punctuation never stalls agreement. Committed text is strictly append-only; tentative text
  is everything after the commit frontier. If no agreement occurs before `MaxWindowMs`, the stable
  prefix is force-committed so the window slides.
- **Voice pill.** In every live-preview mode (caption only, type live only, both) the pill is exactly
  the Claude-mode recording pill: same `OverlayVisual` / `OverlayWindow` / `OverlayFramePresenter` /
  `WaveHistory` code, same 132x~42 rect and pixels. Type live only never shows a caption.
- **Caption card (`OverlayLivePreview.cs`, setting `Caption pill` or `Both`).** A separate rounded
  dark card (pill colours, 12 px radius, 13/9 px padding, Segoe UI 14 px on 21 px lines) centred 8 px
  under the pill, drawn on the same layered surface. Committed words in `Theme.Text`, the not-yet-
  confirmed tentative tail in `Theme.Muted` after them. Width hugs the text from 144 px up to 360 px
  (clamped to the work area), then wraps; at most 2 lines with the newest words visible (older
  lines/words drop; one oversized token keeps its tail). Width/height ease (~60 ms exponential),
  the card fades in/out over 120 ms. Word reveal: the first new word fades in immediately, further
  words are spaced by up to 110 ms, each update fully revealed within half the decode stride or
  360 ms, whichever is shorter. All sizes scale with the overlay HWND's per-monitor DPI.
- **Placement.** The surface grows to reserve the 2-line card slot under the pill
  (`LiveCaptionLayout.StackSize`) and keeps it until the overlay hides, so the pill never drops back
  mid-take. Pill position "top": the pill stays put and the card hangs below. "Bottom": the surface
  grows upward so the card stays inside the work area, and the pill glides up (220 ms) instead of
  jumping. Horizontal position matches the Claude-mode pill pixel-for-pixel on any monitor (negative
  coordinates included). Click-through, no-activate and topmost styles are unchanged.
- **Key-up and result.** At key-up the pill shows Working dots and the card keeps the committed text
  (tentative tail dropped). A successful delivery shows the Done notice in the pill (e.g. compact
  check) with the final transcript in the card, then both fade out together and the render timer
  stops (zero idle cost). Notices without a caption (e.g. "Copied - press Ctrl+V to paste") and errors
  replace the card, which fades out.
- **Type live into the app (`LiveTyping.cs`).** Types only committed words via `SendInput`
  `KEYEVENTF_UNICODE` tagged with `AutoPaste.InjectedTag` (`0x4D524D52`), append-only, with a
  25–45 ms word delay shortened for larger updates. Long words use runs of up to eight UTF-16
  code units with a 25 ms delay between runs. It types complete surrogate pairs atomically (unpaired surrogates and control
  characters stripped), never sending Enter or Tab. Reuses every `AutoPaste` guard including COM UIA
  password detection (fresh at take start and final reconciliation, cached 250 ms during live bursts,
  bounded to 150 ms so a hung UIA provider stops live typing and delivers via normal paste with existing
  guards): refuses terminals, password fields, elevated targets, and unknown-integrity targets; search
  and omnibox boxes are allowed. Types only into the start `TakeTarget` window and focused control;
  distinguishes held modifiers (bounded 1 s retry) from `SendInput` failure or partial insert (stops
  live typing immediately and marks the take diverged so partial words are never duplicated). On any
  focus change, live typing stops immediately and hands any untyped remainder to `Deliver(..., origin,
  ..., hasLineBreakCommand)` where `TargetRestore.Choose` checks both foreground window and focused
  control.
- **Voice commands & self-corrections during live typing (`LiveTypingCommandGuard`).** Voice commands,
  `Anywhere` snippets, and self-corrections run only in the final `TextPipeline` pass. Live typing holds
  back trailing tokens matching any proper prefix of a multi-word trigger (e.g. `"scratch"` before
  `"that"`, or `"my sign"` before `"my sign off"`) until the next update resolves it, and pauses live
  typing for the rest of the take as soon as a command phrase or self-correction cue appears, letting
  the final pass reconcile cleanly.
- **Reconciliation (`LiveTypingReconciler`).** Compares `typedText` vs post-pipeline `finalText`
  (never splitting a UTF-16 surrogate pair in `CommonPrefixLength`): exact match leaves the clipboard
  untouched; single-line divergence with a tail ≤ 24 chars, replacement ≤ 64 chars, and no surrogates,
  combining marks or ZWJ in the deleted suffix uses `TailPatch` (`VK_BACK` + `KEYEVENTF_UNICODE`, retried
  on a bounded 1 s timer via `TailPatchDelivery` while stop-shortcut modifiers are held before any
  fallback, and fallbacks route pure appends through `Deliver` or leave the clipboard untouched with a
  clear notice when `RestoreClipboardAfterPaste` is on); pure append > 64 chars or containing line
  breaks, or a focus change with no divergence (`FocusLostDeliverRemainder`), hands the remainder to
  `Deliver(..., origin, ..., hasLineBreakCommand)`; divergence > 24 chars is first
  compared word by word ignoring case and outer punctuation (`AlignWords`): when the typed words agree
  with the final ones, the typed punctuation stays and only the tail is finished. Otherwise, remainder > 64 chars with
  backspaces, unsafe surrogate/combining-mark deletion, `SendInput` divergence, or diverged focus loss
  falls back to `DivergedClipboardOnly` (through `_clipboardRestore.TryWrite`). When text rules reduce a
  live-typed take to empty text, reconciliation runs against `""`: ≤ 24 safe chars with unchanged focus
  erases with backspaces; otherwise `EmptyLeftInPlace` shows `"Typed text left in place - press Ctrl+Z to
  undo"` without touching the clipboard (`Plan` never produces `DivergedClipboardOnly` with `""`). Pure
  live-typed takes (`ExactMatch`/`TailPatch`) never send Enter automatically (any trailing `pressEnter`
  command is skipped with a log line). Every non-empty live-typed take is recorded in `UsageStats` and
  `TranscriptHistory` / `_lastTranscript`.
- **Both.** Types committed words live (never the tentative tail) while the caption card shows the
  full committed + tentative preview, exactly as in `Caption pill` mode.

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
  close (`CrashSafeWavWriter`). `manifest.json` (atomic write) stores version, id, title, start/end UTC,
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
  last 5 s with 0.25 s read padding. `DiskBackedChunkQueue` keeps at most 128 lightweight offset
  descriptors in memory and spills overflow to `pending-chunks.jsonl` on disk; the single serialized
  worker reads PCM directly back from the WAV by sample offset and calls the shared `LocalTranscriber`
  (never Claude, regardless of `Transcriber`). Text post-processing applies a faithful `TextPipeline`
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
  opens cleanly but stays silent for > 60 s while the mic hears speech, a hint is logged.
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
  (open `meeting.md`, open folder, delete to Recycle Bin). **Speaker labels** offers the extra model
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

Test file: `tests/App/UpdateTests.cs` (group `Update`). `UpdateWiring` (namespace `Murmur.App`, in the
same folder) is the composition file Program.cs calls; `AboutPaneUpdates.cs` is the About pane's
Updates section (`partial class AboutPane`). The module itself references no other App module.

**Check.** `UpdateClient.Check` GETs `https://api.github.com/repos/AkshayReddyGujjula/murmur/releases/latest`
(stable only: drafts and prereleases are excluded by GitHub and ignored again here; GitHub's `prerelease`
flag is not signed, so a release whose version has a prerelease suffix is never offered either. A user
running a prerelease can move to a newer stable release). Requests carry only
`User-Agent: Murmur/<version>`, `Accept` and `X-GitHub-Api-Version`: no token, cookies or Windows
credentials. `StrictJson` parses the answer (RFC 8259, duplicate keys, trailing text, BOM, invalid UTF-8
and depth > 32 rejected); the tray never loads System.Web.Extensions. `SemanticVersion` orders SemVer 2.0
including prerelease identifiers; tags are `v<version>`. 404 (no stable release) is "up to date";
offline, HTTP errors, rate limits (429, or 403 with `x-ratelimit-remaining: 0`) and bad JSON are a quiet
`Failed` result that only goes to the log for automatic checks.

**Schedule.** `UpdateScheduler` arms one one-shot WinForms timer: about 2 minutes after the tray starts,
then 24 hours after the last check of any kind (manual checks push it back). Nothing polls while idle.
If the check time can't be saved, an in-memory guard still limits automatic checks to one per 24 h. A
check time in the future (clock moved back) is ignored. Automatic checks are off when update.ini says
`AutoCheck=0` (the timer re-arms daily and does nothing), for development builds without a `VERSION`
resource, for copies other than the installed one, and while the release key is the placeholder.

**State.** `<data>\app\update.ini` (`UpdateState`): `AutoCheck` (default 1), `SkipVersion`,
`LastCheckUtc`, `LastResult` ("Checking for updates…" while a check runs), `AvailableVersion`,
`PendingVersion`. The tray and the settings window each re-read, change their keys and replace the file
atomically. It is separate from settings.ini on purpose. Any same-user process can write it, so it is
untrusted UI text: a link or a file over 16 KB is ignored (and never written through), values lose
control and text-direction characters and are clamped to 300 characters, and the About pane shows
Install only for a stable `AvailableVersion` newer than the running one.

**Prompt.** An automatic check that finds a newer version shows one tray balloon per version per run
(none for the skipped version) and the menu item becomes "Install Murmur X…". A manual check (tray menu
"Update Murmur…" or Settings) shows "Murmur X is available (you have Y). Install now?" with Install /
Later / Skip this version and a Release notes link (`<releases page>/tag/<tag>`, built from the validated
tag; GitHub's `html_url` is not used). "You're up to date" and check failures are shown only for manual
checks. The tray's dialog is the single consent gate: nothing is installed without clicking Install
there. Settings' Install button (`Murmur.UpdateInstall`, which any same-user process can post) only opens
that dialog, at most once per 30 s; Settings asks nothing itself. Later is the dialog's focused, default (Enter) and cancel (Esc)
button, so a key pressed while typing elsewhere never installs; Install needs a click or Tab + Space.
The same applies to "Install after it finishes" / "Not now". One update dialog is open at a time
(requests meanwhile are dropped). Skip this version also forgets the offered update until the next check.
Modal dialogs are still activated when shown (a non-activating modal dialog isn't feasible in WinForms).

**Signed updates.** The release key is RSA-3072. `scripts/release-key.mjs` creates it once (default
`D:\Murmur\release-key\murmur-release-private.pem`, or `MURMUR_RELEASE_KEY`; refuses to overwrite and
refuses a linked folder). Before the key exists it locks the key's folder with `icacls /inheritance:r
/grant:r *<user SID>:(OI)(CI)F *S-1-5-18:(OI)(CI)F` and reads the ACL back; then it writes the key and
checks the file's ACL. On any failure it deletes the key and prints no public key. Optionally
(`MURMUR_RELEASE_KEY_PASSPHRASE`) the key is passphrase-encrypted PKCS#8 and package.mjs needs the same
variable: safer in backups, but a passphrase in an environment variable is readable by the user's own
processes and a lost passphrase is a lost key, so the default stays unencrypted. It prints the modulus
and exponent. They are pasted into
`ReleaseKey.cs`, the only place the key lives; while it is the empty placeholder, installs fail closed
("Updates are not configured in this build"). `scripts/package.mjs` writes `Murmur-update.json`
(`{"product":"Murmur","version":"<ver>","file":"Murmur-Setup.exe","size":N,"sha256":"<hex>"}`) and
`Murmur-update.json.sig` (base64 RSA PKCS#1 v1.5 SHA-256 over the exact manifest bytes), and fails without
the key unless `--unsigned`. `UpdateClient.Prepare` fails closed on any problem:
1. The release must list `Murmur-update.json`, `.sig` and `Murmur-Setup.exe`, each at exactly
   `https://github.com/AkshayReddyGujjula/murmur/releases/download/<tag>/<name>`.
2. Downloads are HTTPS only, without auto-redirect. Each redirect must go to HTTPS on the default port,
   without user info, to github.com, objects.githubusercontent.com or release-assets.githubusercontent.com
   (at most 5). Sizes are capped (manifest and signature 4 KB, the exe at its signed size, at most 32 MB).
3. The signature must verify (`RSACryptoServiceProvider`, ≥ 3072-bit key, exponent 65537).
4. product = `Murmur`; version = tag without `v`; version is not a prerelease; version > running
   version (no downgrade or replay); file = `Murmur-Setup.exe`; the listed asset size = the manifest size.
5. The exe's size and SHA-256 must match, and `PeResources` (a bounds-checked PE32+/ECMA-335 metadata
   reader; nothing is loaded or executed; RVA sums are 64-bit and a resource's length prefix and data
   must lie in one section) must find the `Murmur.VERSION` resource equal to the version.
6. Downloads also have a 5-minute deadline for the whole body, on top of the 30 s per-read timeout.
It is saved as `%LOCALAPPDATA%\Murmur\updates\<version>\Murmur-Setup.exe` via `.partial` (links refused
on `updates\`, `<version>\`, `.partial` and the final file; the delete-and-rename of `.partial` to the final
name is retried 5 times, 250 ms doubling, for antivirus locks), together with the signed
`Murmur-update.json` and `.sig`. It is then opened with `FileShare.Read` and verified from that handle
(length = signed size, SHA-256, embedded version; an earlier file of that name is read at most to the
signed size, else replaced). The handle (`PreparedUpdate`) stays open until `Process.Start` has
returned, so the file can't be changed, renamed or deleted, nor its folders renamed, between
verification and start; it is verified again from the handle just before starting (e.g. after waiting
for a dictation) and released on errors, after the start and when the service is disposed.

**Apply.** While a dictation take or a meeting recording is active, Install asks "Install Murmur X after it
finishes?" and then retries every 5 seconds only while that wait is pending. Otherwise the tray saves
`PendingVersion`, starts the verified exe with `--apply-update <trayPid> "<install>\Murmur.exe" <sha256>`
and quits through `Application.ExitThread` (so the Claude child and the worker shut down). Main handles
the switch first. `UpdateWiring.RunApply` refuses unless the target is exactly
`%LOCALAPPDATA%\Murmur\Murmur.exe` and it runs from `<install>\updates\`. Anyone can start it with any
arguments, so `UpdateApplier` trusts none of them. BEFORE waiting it refuses links on `<install>`,
`updates\`, `<version>\` and itself, reads its own bytes once through a `FileShare.Read` handle,
verifies `Murmur-update.json` + `.sig` beside it against `ReleaseKey`, and requires product, file name,
size, SHA-256 and embedded `Murmur.VERSION` to match the manifest, the folder name to equal the version,
the version to be stable and strictly newer than the `Murmur.VERSION` of the installed `Murmur.exe`,
and the `<sha256>` argument to equal the manifest's (an extra check only). Then it waits up to 60 s for
the old PID, logs and waits up to 60 s more (an exit then still updates); if it never exits it changes
nothing and starts the unchanged install with `--background` (a still-running tray's single-instance mutex
makes that copy exit quietly), and after a refusal it restarts the unchanged install. It
never re-reads the source: it hashes the current `Murmur.exe`, writes the verified in-memory bytes to
`Murmur.next.exe` and `File.Replace`s it over `Murmur.exe` keeping `Murmur.previous.exe` (retrying
briefly for scanners; if an attempt already renamed `Murmur.exe` to the backup and the backup has the
recorded hash, the retry `File.Move`s the update into place), re-hashes the result and starts the
installed copy with `--background`. On any failure it restores the backup only if its hash equals the
recorded one (`File.Replace` when `Murmur.exe` exists, `File.Move` when it is missing; an unverified
backup is never restored) and restarts the old version. It writes only those two files and logs to
the installed copy's `<data>\app\murmur.log`. The data folder is untouched, so installs by SelfInstall and by
`scripts/install.mjs` (with data-location.txt) both work.

**After an update.** At startup the tray compares `PendingVersion` with its own version: equal shows
"Updated to Murmur X" once; different logs and shows that the update didn't finish. Two minutes later it
deletes `updates\` (never following links) and, after a successful update, `Murmur.previous.exe`.

**Installed copies only.** Only `%LOCALAPPDATA%\Murmur\Murmur.exe` updates itself. Development and
portable copies (anywhere else, e.g. beside data-location.txt or a data folder) can check, but Install
says "Updates are only available for installed copies".

**Publishing.** `scripts/package.mjs` also writes `release/Murmur-build.json` (HEAD commit, whether the
tree was dirty, version, exe SHA-256; not uploaded). It reads HEAD and `git status --porcelain` before
and after the build and refuses to package when either changed (`buildStateChange`). `scripts/publish-release.mjs` prints a dry run;
`--yes` runs `gh release create v<VERSION> <six files> --target <HEAD> --generate-notes` (`--prerelease`
when VERSION has a suffix, else `--latest`). It refuses a dirty tree, an existing tag (local or origin), a
HEAD that is not on origin (after `git fetch --no-tags origin`, so stale remote-tracking refs can't pass it), and (`release-lib.mjs` `verifyRelease`) files that don't match VERSION or
each other: `Murmur.exe` in the zip must equal `Murmur-Setup.exe`; the build record must be a clean build
of HEAD for this exe; the exe's `Murmur.VERSION` resource must equal the VERSION file exactly and its
compiled `ReleaseKey` constants must equal `ReleaseKey.cs` (read with the CLR's reflection-only loader,
nothing runs); the exponent must be `AQAB`; and the signature must verify against that key. It never
pushes branches. `tests/scripts/release.test.mjs` (run by `build.mjs test`) covers release-key.mjs and
these checks with throwaway keys.
The orchestrator asks the user before running it with `--yes`.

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
  Writing is atomic (temp sibling + replace). Time formatting/escaping reuse `MeetingExporter`; file
  transcripts carry no You/Them speaker labels.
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
