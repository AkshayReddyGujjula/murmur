<p align="center"><img src="../assets/murmur.png" width="88" alt="Murmur waveform icon"></p>

<h1 align="center">Murmur for macOS</h1>
<p align="center"><strong>A tiny menu-bar dictation companion.</strong><br>Hold Fn (🌐). Speak. Let go. Your words, wherever you're working.</p>

This is the native macOS build of Murmur, written in Swift and AppKit. It follows the Windows app's product contract and engine design (see the [main README](../README.md) and [docs/APP-CONTRACTS.md](../docs/APP-CONTRACTS.md)). Version and icon are shared with the Windows build.

Murmur lives in the menu bar and turns a global shortcut into dictation for the text field you're already in. A small black pill shows while it's listening. Finish the take and it collapses into a green tick, with the transcript on your clipboard. Turn on **Auto paste** and it pastes for you.

Transcription comes from **Claude Code's voice dictation**, running in a separate Murmur-owned session. Murmur adds the shortcut, the overlay, clipboard handoff and optional auto paste. It never submits the transcript as a prompt.

## Requirements

- macOS 13 or later. Built and live-tested on Apple Silicon.
- A native [Claude Code install](https://code.claude.com/docs/en/setup) at `~/.local/bin/claude`. Homebrew and `/usr/local/bin` also work. Run `claude update` if you're on a version older than 2.1.326.
- A Claude.ai account. Voice dictation needs one; an API key alone isn't enough. See [voice requirements](https://code.claude.com/docs/en/voice-dictation).
- Xcode or the Command Line Tools, to build.

## Install

Murmur for macOS is built from source on your own Mac. It's free, and a build made on your own Mac opens without Apple's "unidentified developer" warning.

1. Install Apple's Command Line Tools (once; skip if you already have Xcode):

   ```sh
   xcode-select --install
   ```

2. Download, build and install Murmur:

   ```sh
   git clone https://github.com/AkshayReddyGujjula/murmur
   cd murmur
   macos/scripts/install.sh
   ```

   This builds `Murmur.app` for your Mac (Apple Silicon or Intel), copies it to `~/Applications` and opens it. Node.js is not needed. If something is missing (Command Line Tools, Claude Code, or a Claude Code older than 2.1.326), the script says exactly what to run.

**Update:** from the same `murmur` folder, run `git pull && macos/scripts/install.sh`. After an update, macOS may ask for Accessibility again (see below).

### First run

Murmur opens the Claude sign-in window by itself the first time, and its menu-bar menu shows a **Finish setting up Murmur** checklist (✅/⚠️) until everything below is done. Click any ⚠️ item to fix it.

1. Allow **Microphone** when macOS asks. Claude Code runs as Murmur's child process, so macOS attributes its microphone use to Murmur.
2. Allow **Accessibility** (*System Settings › Privacy & Security › Accessibility*). Fn hold and auto paste both need it. Murmur arms the Fn key as soon as the permission is granted.
3. Set *System Settings › Keyboard › "Press 🌐 key to"* to **Do Nothing**. Otherwise macOS opens the emoji picker or Apple Dictation when you press Fn.
4. Open the menu-bar icon → **Account → Sign in to Claude…**. A Terminal window opens Claude against *Murmur's own* profile. Sign in, then type `/exit`. Your normal Claude login is untouched. Murmur pre-answers the theme and folder-trust questions for its own empty workspace, so sign-in is usually the only step. If Claude still asks, use **Account → Set up Claude (first run)…**.
5. Click into any text field, hold **Fn**, wait for the bars, speak, and let go. Paste with **⌘V**.

The build is ad-hoc signed, so macOS may ask for Accessibility (and the history Keychain item) again after each rebuild or update. If Fn or auto paste stops working, or Murmur keeps saying auto paste needs Accessibility, remove every Murmur entry from the Accessibility list with **−**, add `~/Applications/Murmur.app` with **+**, then quit and reopen Murmur. Removing an entry closes Murmur immediately; that's macOS, not a crash.

## Using Murmur

| Action | Result |
| --- | --- |
| **Hold Fn / 🌐** | Record while held. Speak once the bars appear. |
| **Release Fn** | Finish, finalize and copy the transcript. Taps under 0.3 s are ignored. |
| **⌥ Space** etc. (if chosen) | Toggle style: press to start, press again to finish. |
| **Esc** while recording | Cancel and discard the take. |
| **Green tick** | Copied, and pasted too if Auto paste is on. |
| **Red message** | The take failed; the menu keeps the explanation. |
| **Recent** in the menu | Copy a previous transcript again. |
| **Quit Murmur** | Close Murmur and its owned Claude child. |

Feedback is visual only, with no sounds. The overlay is click-through and never takes focus.

### Shortcuts

Shortcut choices: **Hold Fn / 🌐** (default), ⌥ Space, ⌃ Space, ⌃⌥ Space or ⇧⌘ Space. The toggle shortcuts don't need Accessibility. ⌃ Space is macOS's default "switch input source" shortcut, so it may already be taken.

### Auto paste

Off by default. When it's on, Murmur sends **⌘V** (never Return) once the transcript is copied, waiting briefly for your shortcut keys to be released. It needs **Accessibility**. Under *Options › Paste destination*:

- **App focused when transcription finishes** (default)
- **App where dictation started**: pastes only if that app is still frontmost

If the clipboard changes or the focus moves before delivery, auto paste is skipped. The text stays in **Recent**.

### Other options

| Setting | Choices |
| --- | --- |
| Claude engine | Always ready (default, instant start), sleep after 15 min idle, or start on demand |
| Overlay | Bottom or top of the screen |
| History | Keep recent transcripts (encrypted) or turn history off |
| Startup | Open at login |

## How it works

```mermaid
flowchart LR
    A[Global shortcut] --> B[Owned Claude Code session in a PTY]
    B --> C[Finalized unsent prompt]
    C --> D["Ctrl+G → VISUAL = Murmur --export-prompt"]
    D --> E[Validated handoff file]
    E --> F[Clipboard]
    F --> G[Optional ⌘V]
    E --> H[Encrypted recent history]
```

Murmur starts its own Claude Code process in a hidden pseudoterminal (`forkpty`), the macOS counterpart of the Windows ConPTY host. It is configured with `voice.mode: hold` and `autoSubmit: false`. Murmur holds dictation by sending a space every 50 ms and watches an in-memory VT screen for `listening…`. When you stop, it waits for the composer text to settle. That includes the "↑ N more" labels Claude Code 2.1.326+ shows when a long prompt scrolls. Then it presses Ctrl+G. Claude opens the prompt in `$VISUAL`, which is Murmur itself in `--export-prompt` mode. That copies the text into a validated handoff file and empties the prompt. Each take has an id, so a late result from a cancelled take is never delivered.

The Claude session uses its own `CLAUDE_CONFIG_DIR` under `~/Library/Application Support/Murmur/claude`, with `--safe-mode`, no tools, no MCP and no setting sources. Inherited `CLAUDE*`/`ANTHROPIC*` variables are removed from the child. Murmur never reads your existing Claude profile or credentials.

### Privacy and data

- **Audio:** Claude Code sends dictation audio to Anthropic for transcription. This isn't offline speech recognition. Murmur's own microphone tap only drives the waveform and runs only while listening.
- **Clipboard:** completed text is copied. Auto paste sends ⌘V to the frontmost app.
- **History:** AES-GCM encrypted, with the key in your login Keychain (the Windows build uses DPAPI). You can turn history off or clear it from the menu.
- **Logs:** lifecycle events, Claude Code's version and, if the composer goes missing, the screen's row structure. Never transcript text. Find them via *Open logs folder*.

### Uninstall

Quit Murmur, turn off **Open at login** first if it's on, then delete `~/Applications/Murmur.app` and `~/Library/Application Support/Murmur`. That removes settings, history and Murmur's Claude sign-in. Delete the `io.github.akshayreddygujjula.murmur` item in Keychain Access to remove the history key. Claude Code itself stays installed.

## Development

```sh
node scripts/build.mjs test                           # from the repo root: runs the Swift suite on macOS
node scripts/build.mjs build                          # from the repo root: macos/build/Murmur.app, ad-hoc signed
cd macos
swift test                                            # offline suite (no Claude, mic or clipboard)
MURMUR_LIVE_CLAUDE=~/.local/bin/claude swift test --filter LiveStartupTests
                                                      # real CLI first-screen check (throwaway profile, no mic, no keys)
```

| Path | Responsibility | Windows counterpart |
| --- | --- | --- |
| `Sources/MurmurCore/Terminal` | `forkpty` child ownership, VT screen emulator | `src/Transport`, `src/Probe/TerminalScreen.cs` |
| `Sources/MurmurCore/Engine` | Screen parser, dictation state machine, isolated Claude profile | `src/App/Engine`, `src/Probe/IsolatedProfile.cs` |
| `Sources/MurmurCore/Handoff` | Validated transcript publication (`--export-prompt`) | `src/Handoff` |
| `Sources/MurmurCore/Core` | Settings, encrypted history, log | `src/App/Core` |
| `Sources/MurmurCore/Ui` | Waveform maths and animation curves | `src/App/Ui` |
| `Sources/Murmur` | AppKit app: menu bar, overlay, hotkeys, Fn monitor, mic meter, paste, sign-in | `src/App` |

The parser tests use copies of the real Claude screen captures from `tests/App/fixtures`, bundled in `Tests/MurmurCoreTests/Fixtures`. The two sets are not linked, so keep them identical. When Claude Code's terminal UI changes, update both fixture folders and both parsers together.

## Status and limits

Beta, unsigned (ad-hoc), not notarized. Gatekeeper will warn about a downloaded zip from CI; building locally avoids that. Live dictation depends on Claude Code's terminal UI and may need updates when the CLI changes. Offline checks don't establish recognition accuracy, long continuous recording or end-to-end latency. See [docs/APP-CHECKS.md](../docs/APP-CHECKS.md#macos) for the live checklist.
