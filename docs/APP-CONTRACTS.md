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
    public ShortcutBinding MeetingShortcut = Ctrl+Alt+M;    // Phase 7 stub: logs only
    public MouseTrigger MouseTrigger = MouseTrigger.None;   // None | XButton1 | XButton2
    public void NormalizeShortcuts();           // invalid/duplicate bindings -> defaults (see Input)
    public EngineMode Engine = EngineMode.UnloadWhenIdle;
    public int IdleUnloadMinutes = 60;          // clamp 1..240
    public OverlayPlacement Placement = OverlayPlacement.BottomCenter;
    public bool KeepHistory = true;
    public int HistoryLimit = 25;               // clamp 1..200
    public bool AutoPaste = false;
    public bool EscapeCancels = true;
    public bool PrivateClipboard = true;        // tray: Keep transcripts out of clipboard history
    public bool SendEnterAfterPaste = false;    // tray: Options > Press Enter after pasting
    public static AppSettings Load(string path);   // missing file uses new defaults; existing files use legacy fallbacks
    public void Save(string path);                 // key=value lines, atomic (temp + replace)
}
public sealed class TextRules {
    public bool Verbatim = false;
    public bool RemoveFillers = true;
    public bool FixSelfCorrections = true;
    public bool FuzzyVocabulary = true;
    public static TextRules Load(string path, AppLog log = null); // missing or corrupt file uses defaults
    public void Save(string path);                // bounded JSON, atomic replacement
}
public sealed class TextPipeline {
    public TextPipeline(TextRules rules);         // snapshots replacements, vocabulary, and snippets
    public string Apply(string transcript);       // pure, thread-safe
}
public sealed class HistoryEntry { public DateTime TimeUtc; public string Text; }
public sealed class TranscriptHistory {
    public TranscriptHistory(string path, int limit);
    public IList<HistoryEntry> Items { get; }     // newest first, read-only copy
    public int Limit { get; set; }                // trims
    public void Add(string text);                 // ignores empty; persists
    public void Clear();                          // deletes file
    // File is DPAPI (ProtectedData, CurrentUser, fixed entropy) encrypted. Corrupt -> empty, no throw.
}
public sealed class AppLog {
    public AppLog(string path);                   // roll to <name>.old.log beyond 512 KiB
    public void Info(string message); public void Error(string message, Exception error);
    // thread-safe, never throws, timestamp + level per line, single-line messages
}
public static class ClipboardWriter {                  // STA caller, retries (10 x 60 ms)
    public static readonly string[] PrivacyFormats;   // ExcludeClipboardContentFromMonitorProcessing, CanIncludeInClipboardHistory, CanUploadToCloudClipboard
    public static bool TrySetText(string text, out string error);                        // private
    public static bool TrySetText(string text, bool privateClipboard, out string error);
    public static DataObject BuildDataObject(string text, bool privateClipboard);       // pure: Unicode text (+ DWORD 0 privacy formats)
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
public enum PasteChord { CtrlV, CtrlShiftV, ShiftInsert }
public enum PasteRoute { Inject, ClipboardOnlyElevated, RefusePassword }
public static class AutoPaste {                    // SendInput, only when user enabled
    public const int InjectedTag = 0x4D524D52;     // dwExtraInfo on every injected key ('MRMR')
    public static PasteTargetInfo Inspect(IntPtr window);       // read-only Win32, never throws, unknowns stay null/-1
    public static PasteDecision Decide(PasteTargetInfo info);   // pure: password > elevated > inject; chord; IsTerminal
    public static PasteChord ChordFor(string process, string windowClass);   // pure
    public static string FlattenForTerminal(string text);       // pure: each run of line breaks -> one space
    public static bool TargetIsMoreTrusted(int target, int own);// pure: false when either level is unknown
    public static bool IsPasswordEdit(string windowClass, long style);       // pure: ES_PASSWORD on edit classes only
    public static ushort[] PlanModifierRelease(Func<int, bool> isKeyDown);   // pure: sided Shift/Ctrl/Alt/Win
    public static KeyStroke[] BuildPasteStrokes(ushort[] release, PasteChord chord); // pure
    public static bool TrySendPaste(AutoPasteTarget target, PasteChord chord, bool releaseHeldModifiers, out string error);
    public static bool TrySendEnter(AutoPasteTarget target, out string error);
    public static bool TrySendToTarget(AutoPasteTarget target, out string error);    // Ctrl+V, waits for keys
    public static void SendCtrlV();
}
```

### Transcript delivery

Test file: `tests/App/DeliveryTests.cs` (group `Delivery`, compiles `src/App/Core`). It renders the
clipboard data object in-process and never writes the real clipboard or sends input.

- **Clipboard privacy.** `ClipboardWriter` keeps the WinForms `Clipboard.SetDataObject(..., copy: true,
  10, 60)` path. With `PrivateClipboard` it adds the three registered formats as `MemoryStream`s holding a
  DWORD 0; WinForms renders them as GMEM_MOVEABLE HGLOBALs when the clipboard is flushed. Windows then
  keeps the transcript out of Win+V history, cloud clipboard sync and clipboard monitors. Recent-menu
  copies use the same setting.
- **Destination checks before copying (auto paste on).** Murmur picks the target window
  (`PasteInto`), inspects it, and refuses a focused classic password edit (`ES_PASSWORD` on Edit,
  RichEdit or WinForms edit classes) before writing the clipboard: "Not pasted into a password field".
  The take still goes to Recent. UI Automation `IsPassword` (browsers, WPF, UWP) is not queried: it needs
  extra assemblies and cross-process UIA calls. The check is repeated just before injection. With auto
  paste off the destination is unknown and the transcript is always copied.
- **Elevated targets.** The target's token integrity (`PROCESS_QUERY_LIMITED_INFORMATION`, `TOKEN_QUERY`,
  `TokenIntegrityLevel`) is compared with Murmur's. A higher target is clipboard-only: "Copied - this app
  runs as administrator; press Ctrl+V". If either query fails, delivery proceeds as before.
- **Terminals.** Windows Terminal (`CASCADIA_HOSTING_WINDOW_CLASS`, `WindowsTerminal.exe`,
  `OpenConsole.exe`), Alacritty and WezTerm get Ctrl+Shift+V. Classic conhost (`ConsoleWindowClass`)
  keeps Ctrl+V because its Ctrl+Shift+V option is off by default; mintty gets its default Shift+Insert.
  VS Code is not detected. For all of these the clipboard text is flattened to one line. History keeps
  the original.
- **Held modifiers.** Delivery waits for Shift, Ctrl, Alt and Win (left and right, including AltGr) to be
  released. If any are still held at 600 ms, it sends synthetic key-ups for the logically down keys, then
  the chord, in one `SendInput` batch. Keys are never re-pressed. Alt and Win releases are preceded by
  the unassigned key 0xE8 so the release opens no menu bar or Start menu. After 1 s the paste is
  skipped. All target guards (window, clipboard sequence) still apply.
- **Enter after paste** (`SendEnterAfterPaste`, off by default) is sent 150 ms after a successful
  injection. It needs the same foreground window and no held modifier. Terminals are included because
  the user opted in.
- **Reporting.** "Pasted" only after injection succeeded. Otherwise the overlay and tray show the
  clipboard-only state with the chord to press, or the password or clipboard-changed state.

Existing INI files use Always ready and 15 minutes when those engine settings are absent or invalid.
Murmur reloads `text-rules.json` by modification time and processes completed takes before clipboard
delivery and history. The installed default is `%LOCALAPPDATA%\Murmur\text-rules.json`.
Portable copies and installs with a configured data location use their resolved data root.

Fuzzy vocabulary matches require at least five ASCII letters in the term, equal Soundex codes
and Levenshtein distance at most 20% of the longer letter count. The embedded list of 2,500
frequent English words protects whole candidates after joining their words. In longer phrases,
a listed component must also keep its spelling. If two terms qualify for the same span, the
best normalized distance must lead by at least 0.05. Each transcript gets up to three fuzzy
rewrites. Explicit sounds-like entries and exact vocabulary casing work with short terms.

Vocabulary uses the configured display form even at sentence start. Exact matches retain a
possessive apostrophe and suffix, and regular plurals formed with a simple trailing `s` keep that
suffix. URLs, email addresses, paths, flags, code identifiers, hashes, numbers, dates, times, and
quoted or backticked text are preserved during casing, fuzzy matching, and explicit phrase rewrites.

With `RemoveFillers` enabled, cleanup can collapse repeated words, two- or three-word phrases, and
hyphenated stutters with a matching prefix. `FixSelfCorrections` also requires both cue commas and
two short items of the same kind. It accepts weekdays, months, capitalized words, and short
numbers. Standalone integers are eligible for that correction while structured numeric text and
quoted or code spans remain protected.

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
  when history is off) through the same password, elevation, terminal and auto-paste rules as a take;
  with auto paste off it copies. `MeetingShortcut` logs "Meeting shortcut pressed (Phase 7)." Extras need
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
- **Known limits.** A non-elevated low-level hook receives no input while an elevated window is in the
  foreground (UIPI), so shortcuts do nothing there; RegisterHotKey did. A modifier-only start begins the
  take immediately, so a Ctrl+C with a Right Ctrl binding briefly starts and discards a take.

## Audio (`src/App/Audio/`, namespace `Murmur.App.Audio`)

Test file: `tests/App/AudioTests.cs`.

```csharp
public static class LevelMath {
    public static float Rms16(byte[] pcm, int byteCount);      // little-endian 16-bit mono, 0..1
    public static float ToMeter(float rms);                    // dBFS -60..0 mapped to 0..1, clamped
}
public sealed class MicLevelMeter : IDisposable {
    public event Action<float> Level;     // 0..1 meter value ~30/s, raised on a background thread
    public event Action<string> Error;    // device open failure etc.; never throws from Start
    public bool IsRunning { get; }
    public void Start();                  // waveIn (winmm) WAVE_MAPPER 16 kHz mono 16-bit, ~32 ms buffers,
    public void Stop();                   // CALLBACK_EVENT + one worker thread; idempotent; frees buffers
    public void Dispose();
}
```
Audio is only for the on-screen waveform. Nothing is stored or sent anywhere. The meter must
not run when not recording.

## UI (`src/App/Ui/`, namespace `Murmur.App.Ui`)

Test file: `tests/App/UiTests.cs`. Look: pure black (#000) surfaces, white foreground,
subtle #1F1F1F/#2A2A2A lines, sleek and minimal, no other colours except a muted red
(#FF453A) for errors and the small recording dot.

```csharp
public static class Logo {
    public static void Draw(Graphics g, RectangleF bounds, bool recording); // black rounded square, 5 white
                                                                            // waveform bars (symmetric, tallest centre)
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
}
public sealed class TrayItem {                    // menu model, built by Program.cs
    public string Text; public bool Checked; public bool Enabled = true; public bool IsSeparator; public bool IsHeader;
    public Action OnClick; public List<TrayItem> Children = new List<TrayItem>();
}
public sealed class TrayIcon : IDisposable {
    public TrayIcon(Func<List<TrayItem>> buildMenu);  // menu rebuilt on every open
    public void SetState(bool recording, string tooltip);
    public void Notify(string title, string text);    // silent balloon (NIIF_NOSOUND)
    // Left and right click both open the menu (dark renderer: black bg, #1A1A1A hover, white text,
    // #2A2A2A separators, 13px Segoe UI). Headers render dimmed and non-clickable.
}
```

## Model store (`src/App/Models/`)

`ModelStore` takes a caller-selected root. `ModelCatalog.Load` uses the embedded
catalog or a complete replacement at `<root>\models.json`. The embedded entry
is a placeholder pending Spike 1b. Model and runtime entries pin HTTPS URLs,
file sizes and SHA-256 hashes.

`ModelDownloader.Download` runs on the caller's thread and reports per-file
progress. It retries interrupted downloads from the original URL and retains
`.partial` files on cancellation or a stall. Files are published after SHA-256
verification, and `<root>\<id>\.complete` appears after every file verifies.
`ListInstalled` checks the marker and file sizes, with optional full re-hashing.

Imports work offline. GGUF import reads little-endian v2 or v3 metadata and
copies the file by default. An opted-in hardlink shares changes with the
source when the filesystem supports it. Folder import copies the expected files
from a known layout. Deletion takes a model ID and refuses reparse points.
