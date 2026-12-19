<p align="center">
  <img src="assets/murmur.png" width="88" alt="Murmur waveform icon">
</p>

<h1 align="center">Murmur</h1>
<p align="center"><strong>A tiny dictation companion for Windows and macOS.</strong><br>Press Ctrl+Space on Windows, or hold Fn on a Mac. Speak. Your words, wherever you're working.</p>
<p align="center">
  <a href="https://github.com/AkshayReddyGujjula/murmur/releases"><img alt="Windows x64 beta" src="https://img.shields.io/badge/Windows-x64-0078D4?style=flat-square"></a>
  <a href="#macos"><img alt="macOS 13+ beta" src="https://img.shields.io/badge/macOS-13%2B-000000?style=flat-square"></a>
  <a href="https://github.com/AkshayReddyGujjula/murmur/actions/workflows/checks.yml"><img alt="Build and checks" src="https://github.com/AkshayReddyGujjula/murmur/actions/workflows/checks.yml/badge.svg"></a>
</p>

<h2 align="center">
  <a href="https://github.com/AkshayReddyGujjula/murmur/releases/latest/download/Murmur-Setup.exe">⬇ Download Murmur for Windows</a>
</h2>
<p align="center"><sub>Murmur-Setup.exe · free · Windows 10 and 11 · beta</sub></p>
<p align="center"><sub>On a Mac? See <a href="#macos">Murmur for macOS</a> (beta, build from source).</sub></p>

<p align="center">
  <a href="#install">Install</a> · <a href="#how-to-use">How to use</a> · <a href="#macos">macOS</a> · <a href="#troubleshooting">Troubleshooting</a> · <a href="#for-the-curious">How it works</a>
</p>

<p align="center"><img src="assets/demo.gif" width="620" alt="Murmur opens into a recording waveform, shows loading dots, then collapses into a green tick"></p>
<p align="center"><sub>Native renderer preview with simulated audio. The app follows your microphone level.</sub></p>

Murmur lets you talk instead of type, in any app. Press a shortcut, speak, and your words are ready to paste. It sits quietly next to the clock (or in the menu bar on a Mac) until you need it.

## What you need

- A Windows 10 or Windows 11 computer (64-bit), or a Mac with macOS 13 or later (see [macOS](#macos)).
- A microphone.
- An internet connection once, to download the offline speech model during setup.

Murmur turns your speech into text **on your own PC** with an offline speech model. Your voice never leaves your computer. No account is needed.

> **Claude transcription is opt-in.** Older versions of Murmur used Claude Code's voice dictation with your Claude.ai account by default. Murmur drives Claude Code in a hidden window for this and never sends a prompt, and Anthropic's terms may not allow that kind of automated use: your Claude account could be limited or suspended. So since version 0.3.0 Murmur uses the offline model unless you turn Claude on yourself in **Settings → Engine** and accept the warning. If you updated from an older version, Murmur switched you to the offline model and told you once.

## Install

1. **[Download Murmur-Setup.exe](https://github.com/AkshayReddyGujjula/murmur/releases/latest/download/Murmur-Setup.exe).**

   This is a private repository: sign in to GitHub with an account that has been given access, or the link shows a "404" page.

   Your browser may say the file "isn't commonly downloaded". Choose **Keep** (in Edge, click the **…** menu next to the download first).

2. **Double-click Murmur-Setup.exe.**

   Windows will probably show a blue box that says **"Windows protected your PC"**. This is normal for small apps from independent makers. Click **More info**, then **Run anyway**.

   Murmur installs itself just for you. You don't need an administrator password. It adds **Murmur** to your Start menu.

3. **Follow the setup window.**

   - Keep **Local only** selected on "How should Murmur transcribe?". It's the default.
   - Check your microphone, then download the offline speech model when setup offers it. Setup picks a model that suits your PC.
   - Choose your shortcut and try a short test take.

That's it. Everything after setup works offline.

## How to use

1. Click into any text box: an email, a document, a chat.
2. Press and release **Ctrl+Space**.
3. Wait for the little black pill with moving bars to appear, then speak.
4. Press **Ctrl+Space** again when you're done.
5. Press **Ctrl+V** to paste your words.

Want it to paste for you? Click the Murmur icon next to the clock and turn on **Auto paste**.

| Action | Result |
| --- | --- |
| **Ctrl+Space** | Start a take. Speak once the bars appear. |
| **Ctrl+Space** again | Finish, finalize and copy the transcript. |
| Hold **Ctrl+Space** | Speak while you hold it. Letting go finishes. |
| **Esc** while recording | Cancel and discard the take. With a right-click menu open, the first press only closes the menu. |
| **Green tick** | The transcript was copied; automatic paste is also attempted when enabled. |
| **A message on the pill** | Something went wrong. It says what happened and what to do. |
| **Recent** in the tray menu | Copy a previous transcript again. |
| **Paste last dictation** in the tray menu, or **Ctrl+Alt+V** | Paste your last dictation into the window you were in. |
| **Quit Murmur** | Close Murmur (and its owned Claude child, if you turned Claude on). |

Murmur is silent. It plays no sounds; the pill shows you what's happening.

### Good to know

- **See your words as you speak.** They appear on the pill. To have them typed straight into the app, choose that during setup or in **Settings → Engine → Live preview**. A PC that is too slow for it shows the words when you finish.
- **Edit while you dictate.** When your words are typed live, you can fix something anywhere in your dictation and keep talking. Murmur puts the cursor back at the end and leaves your edit alone. In an app whose text box Murmur can't read, live typing stops at your first key press. If Murmur can't add the rest by itself, it copies it for you to paste.
- **Voice commands are off at first.** Turn on **Use voice commands and spoken corrections** in **Settings → Text** to say "new line", "new paragraph", "scratch that" or "press enter", and to correct yourself out loud.
- **Something went wrong?** **Settings → General** lists the recent problems. The list never holds your words.
- **Which microphone?** The Murmur menu shows its name. Murmur follows the one chosen in Windows.

## macOS

A native Swift build for macOS 13+ lives in [`macos/`](macos/README.md). Unlike the Windows app, it transcribes only with Claude Code, through a separate Murmur-owned Claude sign-in. It shows a silent pill, uses the clipboard and offers optional auto paste. It runs from the menu bar. The default shortcut is **hold Fn (🌐)**: hold to speak, release to finish. Toggle shortcuts such as ⌥ Space are in the menu.

It's built from source on your Mac: free, and no Apple warning. Install Apple's Command Line Tools once with `xcode-select --install`, then:

```sh
git clone https://github.com/AkshayReddyGujjula/murmur
cd murmur
macos/scripts/install.sh
```

The macOS build has no offline engine yet: it still transcribes with Claude Code's voice dictation, so the Claude caveat in [What you need](#what-you-need) applies to it.

To update later, run `git pull && macos/scripts/install.sh` in the same folder. Murmur needs **Microphone** and **Accessibility** permission (for Fn hold and auto paste). See [macos/README.md](macos/README.md) for first-run steps and limits.

## Troubleshooting

These answers are for Windows. On a Mac, see [first run](macos/README.md#first-run) and [uninstall](macos/README.md#uninstall) in the macOS guide.

<details>
<summary><strong>I can't find the Murmur icon</strong></summary>

Windows often hides small icons. Click the **^** arrow next to the clock, at the bottom right of your screen. The Murmur icon is in there. You can drag it onto the taskbar to keep it visible.

You can also open **Murmur** from the Start menu. If it is already running, this shows you its status.

</details>

<details>
<summary><strong>"No local model" or dictation stopped working after an update</strong></summary>

Since 0.3.0 Murmur transcribes on your PC by default, and it needs the offline speech model for that. Click the Murmur icon, choose **Run setup…**, and download the model on the **Offline model** step. You can also add one in **Settings → Models**.

</details>

<details>
<summary><strong>"Claude did not start" or "Claude needs one-time setup" (only if you turned Claude on)</strong></summary>

You only see this if you opted in to Claude transcription in **Settings → Engine**.

1. Click the Murmur icon (look under the **^** arrow next to the clock).
2. Choose **Account → Run Claude first-time setup...** (Murmur may open this window for you.)
3. Answer the questions in the window. When it asks whether you trust the folder, choose **"Yes, I trust this folder"**. The highlight starts on **"No, exit"**, so press the **↓** (down arrow) key once, then press **Enter**.
4. When the window shows an empty box to type in, setup is done. Just close that window.

If it asks you to sign in, use **Account → Sign in to Claude...** in the same menu.

</details>

<details>
<summary><strong>Nothing happens when I speak (microphone blocked)</strong></summary>

Open Windows **Settings › Privacy & security › Microphone**. Turn on **Microphone access** and **Let desktop apps access your microphone**. Then try again.

The Murmur menu shows which microphone is used. Choose another one in Windows **Settings › System › Sound**.

</details>

<details>
<summary><strong>Ctrl+Space doesn't work (shortcut in use)</strong></summary>

Another app may already use Ctrl+Space. Click the Murmur icon, open **Settings → Shortcuts**, and pick a different one, such as **Ctrl+Shift+Space**.

</details>

<details>
<summary><strong>How do I update Murmur?</strong></summary>

Click the Murmur icon and choose **Update Murmur**. Murmur downloads the newest release, replaces itself and restarts. Your settings and history are kept.

Murmur also looks for a new version once a day and shows one notice when there is one. It never installs without your click. You can turn this off in **Settings → About**.

This needs the [GitHub CLI](https://cli.github.com) on your PC, signed in once with `gh auth login` to an account that can see this private repository.

Without it, or when you come from version 0.3.0 or older, update by hand: download **Murmur-Setup.exe** from the [releases page](https://github.com/AkshayReddyGujjula/murmur/releases/latest), choose **Quit Murmur**, then double-click the file.

</details>

<details>
<summary><strong>How do I uninstall Murmur?</strong></summary>

1. Click the Murmur icon, open **Settings → General**, and turn off **Start Murmur when you sign in to Windows** if it is on.
2. Choose **Quit Murmur**.
3. Press **Windows key + R**, type `%LOCALAPPDATA%`, and press Enter. In the folder that opens, open the **Murmur** folder. If it has a file called `data-location.txt`, that file names the folder that holds your Murmur data. Delete that folder too, after checking that nothing else is in it. Then delete the **Murmur** folder. This removes Murmur's settings, history, dictation backups, offline models and sign-in.
4. Remove the Start menu shortcut: press **Windows key + R**, type `shell:programs`, press Enter, and delete **Murmur**.
5. Delete these yourself if you don't want to keep them: your meetings in **Documents\Murmur Meetings** (or the folder you chose in **Settings → Meetings**), and the models folder if you chose your own in **Settings → Models**.

If you turned Claude on, Claude Code is a separate program and stays installed.

</details>

---

## For the curious

Everything below is technical detail about the Windows app. You don't need it to use Murmur. The macOS equivalents (how it works, privacy, development) are in [macos/README.md](macos/README.md).

Murmur lives in the system tray and turns a global shortcut into dictation for the text field you're already using. A small black pill shows when it's listening. Finish your take and it collapses into a green tick; enable **Auto paste** to have the words pasted for you.

By default, transcription runs on your PC with an offline speech model ([transcribe.cpp](https://github.com/handy-computer/transcribe.cpp) and a model setup downloads for you). Murmur adds the desktop shortcut, visual feedback, clipboard handoff and optional automatic paste.

**Opt-in Claude mode** (Settings → Engine → Claude only, or Auto: Claude first with local fallback) uses the voice feature included in **Claude Code**, running in a separate Murmur-owned session. It never submits the transcript as a prompt. Anthropic's terms may not allow this automated use of Claude Code, so Murmur turns it on only after you accept a warning, and never starts Claude Code otherwise.

<details>
<summary><strong>Technical requirements and install details</strong></summary>

- Windows 10 1809 or later on x64, with .NET Framework 4.8 (included with Windows 10 version 1903 and later, and Windows 11).
- Opt-in Claude mode only: a native [Claude Code installation](https://code.claude.com/docs/en/setup) at `%USERPROFILE%\.local\bin\claude.exe`. If it is missing after you turn Claude on, Murmur offers to run Anthropic's official installer (`irm https://claude.ai/install.ps1 | iex`) in a visible window. Run `claude --version` to check your installation. Compatibility has been exercised with Claude Code **2.1.327**; CLI changes may require a Murmur update.
- `Murmur-Setup.exe` is the app itself. When started from anywhere other than `%LOCALAPPDATA%\Murmur`, it copies itself to `%LOCALAPPDATA%\Murmur\Murmur.exe`, creates a Start menu shortcut and starts the installed copy. No administrator access, PowerShell or Node.js is needed. Existing Murmur data is preserved during updates.
- Each release also has a ZIP containing the same `Murmur.exe`, an `Install.ps1` alternative installer (`.\Install.ps1 -Launch`), a readme and checksums. SHA-256 files are published beside each download.
- Murmur is unsigned beta software, which is why SmartScreen warns about it. Some development environments label build files as Low integrity, which blocks tray registration and automatic input; installing writes a fresh copy into your normal user app directory and does not change system security settings.
- Startup failures show a diagnostic file location. **Settings → General → Open logs folder** opens the folder with Murmur's logs.

</details>

<details>
<summary><strong>Automatic paste and destination</strong></summary>

Turn on **Auto paste** in the tray menu, or **Paste automatically** in **Settings → Paste**. It is off by default. Murmur pastes with **Ctrl+V** (or the terminal's own paste keys in a terminal) once the transcript is copied. It doesn't press Enter unless you turn that on. If shortcut modifiers are still held, it briefly waits for release.

In **Settings → Paste**, **If I switch windows** decides what happens when you change windows while Murmur is finishing:

- **Paste where I started**: Murmur switches back to the window where you started dictating, pastes, and returns you to the window you were in. The window must still be open and responding, and not minimized unless you allow that. This is the default.
- **Paste where I am now**: paste into the window you are in when the text is ready.
- **Just copy**: if you switched, the text is only copied.

If Murmur can't paste safely, or the clipboard changes first, it doesn't paste. If the clipboard still contains the transcript, you can paste manually. Otherwise, recover it from **Recent**. Windows may block injected input into elevated applications.

</details>

<details>
<summary><strong>Shortcuts, engine modes and other options</strong></summary>

All of these are in **Settings**.

| Setting | Choices |
| --- | --- |
| Dictation shortcut | Ctrl+Space (default), Ctrl+Shift+Space, Ctrl+Alt+Space, Alt+Shift+Space, Right Ctrl, Right Alt, or your own |
| Shortcut mode | Hybrid (default on a new install: tap to start and stop, or hold while you speak), Hold to talk, or Press to start and stop |
| Paste last dictation | Ctrl+Alt+V (default), your own, or none |
| Start or stop a meeting recording | Ctrl+Alt+M (default), your own, or none |
| Transcriber | Local only (default), or opt-in Claude only / Auto (Claude first, local fallback) |
| Claude engine (opt-in Claude mode) | Always ready, sleep after a set idle time (default, 60 minutes), or start on demand |
| Live preview (offline) | On the pill (default), typed live into the app, both, or off |
| Recording pill | Bottom or top of the screen; alerts on (default) or off |
| Voice commands and spoken corrections | Off (default) or on |
| Feedback | Silent visual indicators, Esc cancellation, Windows animation preference |
| History | Keep recent transcripts or disable history |
| Startup | Start Murmur when you sign in to Windows |

In opt-in Claude mode, **Always ready** keeps the Claude child resident for quicker starts. Sleeping or starting on demand reduces idle memory, with a startup delay on the next take. Preferences survive restarts.

Feedback is visual only. Murmur plays no start, stop or error chimes; its tray notifications request silent delivery, and diagnostic dialogs have no alert sound.

The recording pill is click-through and never takes keyboard focus. Its 27 separated bars respond to audio with smooth motion; strong peaks can reach close to the pill's edges. The visual meter does not change transcription accuracy.

</details>

### How it works

```mermaid
flowchart LR
    A[Global shortcut] --> L[Offline model on this PC]
    L --> D
    A -. opt-in only .-> B[Owned Claude Code session]
    B --> C[Finalized unsent transcript]
    C --> D[Validated file handoff]
    D --> E[Windows clipboard]
    E --> F[Optional Ctrl+V]
    D --> G[Encrypted recent history]
```

By default, Murmur records the take and transcribes it with the local engine in a separate worker process. In opt-in Claude mode, Murmur uses a Windows pseudoconsole to host its own Claude process. It holds the dictation key, waits for final text, and exports the unsent composer through Claude's external-editor handoff. Each take has an ID so late results from a cancelled take cannot be delivered.

The microphone meter is a visual aid. The overlay timer stops while hidden, rendering surfaces are reused, and only the owned child is managed. The completed transcript reaches the clipboard before history is encrypted and saved; completion polling is more frequent while the transcript settles and exports.

<details>
<summary><strong>Privacy and data</strong></summary>

- **Audio:** by default, audio is transcribed on your PC and never uploaded. Only in opt-in Claude mode does Claude Code send dictation audio to Anthropic for transcription; [Claude's documentation](https://code.claude.com/docs/en/voice-dictation) explains its requirements and data handling.
- **Dictation backups:** Murmur keeps a recording of each dictation for 3 days, in case something goes wrong. These are plain, unencrypted WAV files in a folder that only your Windows account and administrators can open. Pressing **Esc** deletes that take's recording. Change the days or turn backups off in **Settings → Engine → Backup recordings**.
- **Meetings:** recordings and transcripts are ordinary files in `Documents\Murmur Meetings`. Audio older than 7 days moves to the Recycle Bin; transcripts stay until you delete them. Change the days or the folder in **Settings → Meetings**.
- **Claude sessions (opt-in Claude mode only):** Murmur uses a separate profile. It does not read or copy your existing Claude credentials or operate your other Claude sessions.
- **Clipboard:** completed text is copied to the Windows clipboard. Optional auto paste puts it into the window chosen in **Settings → Paste**.
- **Recent history:** encrypted with Windows DPAPI for your Windows user. Clear it under **Recent** in the tray menu, or turn it off in **Settings → General**.
- **Logs and recent problems:** lifecycle events and errors, without transcript text.
- **Downloads:** release files contain the application, installer, readme and checksums. They contain no profile, sign-in, settings, history or logs.

Fresh installs store data in `%LOCALAPPDATA%\Murmur\data`. An existing installation may use a data folder recorded in `%LOCALAPPDATA%\Murmur\data-location.txt`. Use **Settings → General → Open logs folder** to find its active app-data folder.

</details>

<details>
<summary><strong>Build it yourself</strong></summary>

Windows x64, Node.js, and the in-box .NET Framework C# compiler are enough. There are no NuGet or npm application dependencies.

```powershell
git clone https://github.com/AkshayReddyGujjula/murmur.git
cd murmur
node scripts/build.mjs test            # offline component and lifecycle checks
node scripts/test-conpty.mjs           # native redirected-launcher regression
node scripts/build.mjs build           # creates build\Murmur.exe
node scripts/package.mjs               # creates Murmur-Setup.exe, the Windows ZIP and SHA-256 files
node scripts/install.mjs --launch      # installs your local build
```

The source installer preserves an existing `build\data` location through `data-location.txt`. Keep that folder in place after installation.

The native regression launches only its own test child. Offline checks do not start Claude, open a microphone or write the clipboard. GitHub Actions runs the checks and packages a downloadable artifact on Windows, and runs the Swift tests and builds `Murmur.app` on macOS. Pushing a `v*` tag that matches `VERSION` publishes a GitHub release with `Murmur-Setup.exe`, the ZIP and checksums. Releases are Windows-only for now; the macOS app is built from source (see [macos/README.md](macos/README.md#development)).

| Folder | Responsibility |
| --- | --- |
| `src/App/Engine` | Dictation lifecycle and terminal interpretation |
| `src/App/Ui` | Tray menu, waveform and layered overlay |
| `src/App/Core` | Settings, clipboard, history and shortcuts |
| `src/App/Audio` | Microphone level meter |
| `src/Transport` | Owned process, pseudoconsole and bounded I/O |
| `src/Handoff` | Validated transcript publication |
| `src/Probe` | Isolated feasibility and diagnostic harness |

For details, see [module contracts](docs/APP-CONTRACTS.md), [manual acceptance checks](docs/APP-CHECKS.md), and [completion-latency notes](docs/LATENCY-2026-11-03.md).

</details>

### Beta status

Every build runs offline checks of the engine, windows, audio, typing, pasting and updating. They are not an accuracy benchmark, and they use no real microphone or account. The macOS build has its own XCTest suite.

Short and 2+ minute live dictation and the desktop flow have been exercised. Recognition accuracy depends on the chosen engine and model and the recording environment. Continuous 5–7 minute capture, actual frame pacing and end-to-end latency improvements are not guaranteed. The integration depends on Claude's terminal behavior and may need updates when its CLI changes.

Murmur is an independent project and is not affiliated with Anthropic. To report an issue, include your Windows or macOS version, your Claude Code version, the affected step, and a sanitized error message. Keep transcripts and account data out of public issue reports.
