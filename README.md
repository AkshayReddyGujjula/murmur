<p align="center">
  <img src="assets/murmur.png" width="88" alt="Murmur icon">
</p>

<h1 align="center">Murmur</h1>
<p align="center">Free, offline speech-to-text for Windows. Press Ctrl+Space, speak, and press again to copy or type your words.</p>

<h2 align="center">
  <a href="https://github.com/AkshayReddyGujjula/murmur/releases/latest/download/Murmur-Setup.exe">Download Murmur for Windows</a>
</h2>
<p align="center"><sub>Murmur-Setup.exe · free · Windows 10 and 11 (64-bit) · beta</sub></p>

<p align="center">
  <a href="#install">Install</a> · <a href="#how-to-use">How to use</a> · <a href="#meetings-and-files">Meetings and files</a> · <a href="#privacy">Privacy</a> · <a href="#problems-and-fixes">Problems and fixes</a> · <a href="#for-developers">For developers</a>
</p>

<p align="center">
  <img src="assets/demo.gif" width="620" alt="Murmur opens into a recording waveform, shows loading dots, then collapses into a green tick">
</p>
<p align="center"><sub>Preview with simulated audio. The real app follows your microphone level.</sub></p>

Murmur is a beta Windows app that sits quietly next to the clock until you need it. It turns your voice into text on your own PC, records and transcribes meetings, and transcribes audio and video files.

## Why people like it

- **Offline and private:** speech is turned into text on your own PC with a local speech model. Your voice never leaves your computer.
- **Live typing:** see your words on the recording pill as you speak, or have them typed straight into your app. In 0.4.2, live typing keeps going and catches up on a busy PC instead of stopping.
- **Works in any app:** click into an email, document, chat or terminal, press your shortcut, and speak.
- **Meetings and files:** record meetings locally or drop audio and video files to transcribe them offline. In 0.4.2, failed parts of meetings and files are tried again and never silently missing.
- **Free and open source:** no subscription, no ads, and released under the MIT licence.

## What you need

- A 64-bit Windows 10 (version 1809 or later) or Windows 11 PC.
- A microphone.
- An internet connection once during setup to download the offline speech model.

## Install

1. **[Download Murmur-Setup.exe](https://github.com/AkshayReddyGujjula/murmur/releases/latest/download/Murmur-Setup.exe).**
   Your browser may say the file is not commonly downloaded. Choose **Keep** (in Edge, click the **…** menu next to the download first).

2. **Double-click `Murmur-Setup.exe`.**
   Windows will probably show a blue box saying **"Windows protected your PC"**. This appears because Murmur is unsigned beta software. Click **More info**, then **Run anyway**.
   Murmur copies itself to `%LOCALAPPDATA%\Murmur`, adds **Murmur** to your Start menu, and starts. No administrator password is needed.

3. **Follow the setup window.**
   Check your microphone, download the offline speech model when offered (setup picks one that suits your PC), pick your shortcut, and try a short test take.

After setup, dictation works offline.

## How to use

Click into any text box, press **Ctrl+Space**, speak once the moving bars appear, and press **Ctrl+Space** again. Press **Ctrl+V** to paste, or click the Murmur icon next to the clock and turn on **Auto paste** (off by default).

| Action | What happens |
| --- | --- |
| **Ctrl+Space** | Start speaking once the bars appear. |
| **Ctrl+Space** again | Finish and copy your text (or paste it if **Auto paste** is on). |
| Hold **Ctrl+Space** | Speak while holding the keys, then let go to finish. |
| **Esc** while recording | Cancel and discard the recording. |
| **Green tick** | Your text was copied (and pasted when **Auto paste** is on). |
| **Message on the pill** | Something went wrong. It explains what happened and what to do. |
| **Recent** in the tray menu | Copy an earlier dictation again. |
| **Ctrl+Alt+V** | Paste your last dictation into the window you are in. |
| **Ctrl+Alt+M** | Start or stop a local meeting recording. |

Murmur is silent. It plays no sounds, and the small pill shows what is happening.

To have words typed straight into your app as you speak, choose that during setup or in **Settings → Dictation**. By default, live words appear on the pill.

## Teach it your words

Open **Settings → My words** to help Murmur spell names, brands and technical terms your way:

- **Teach a word** guides you through typing a word and saying it so Murmur learns how it mishears you.
- **Fix a word** lets you click the wrong word in a recent dictation and type the right one.
- **Vocabulary, Replacements and Snippets** let you list custom spellings, phrase swaps, and short triggers that expand into longer text.
- **Suggested words** notices when you fix the same dictated word by hand more than once and lets you review it under **Review suggested words…** before saving anything.
- **Voice commands** are off by default. Turn on **Use voice commands** in **Settings → My words** to say "new line", "new paragraph", "scratch that" or "press enter", and to correct yourself out loud.

## Meetings and files

**Meetings** stay on your PC. Press **Ctrl+Alt+M** (or use the tray menu) to record your microphone and computer sound (or one chosen app) and transcribe the meeting offline. Recordings and transcripts are saved in `Documents\Murmur Meetings`. In **Settings → Meetings**, you can also turn on a reminder when a call app starts using your microphone (Murmur always asks first and never records on its own), or download an optional offline speaker labels model (about 104 MB) to label different voices on the other side. If you use Claude Code, the optional **Allow Claude to access meetings** button in **Settings → Meetings** adds a read-only skill so your own Claude Code can read your saved meeting transcripts.

**Files** are transcribed offline too. Open **Settings → Files**, drop or browse for audio or video files, choose output formats (`.txt`, `.md`, `.srt` or `.vtt`), and click **Transcribe files**. Files are processed one at a time in short chunks, and any failed part is retried so nothing is silently skipped.

## Privacy

- **Audio:** dictation, meetings and files are transcribed on your PC. Audio is never uploaded.
- **Dictation backups:** Murmur keeps a recording of each dictation for 3 days so you can recover a failed take. These are plain, unencrypted WAV files in a folder only your Windows account and administrators can open. Pressing **Esc** deletes that take's backup. Change the number of days or turn backups off in **Settings → Advanced → Backup recordings**.
- **Recent history:** your last 25 dictations are encrypted with Windows DPAPI for your Windows user. Clear history from **Recent** in the tray menu, or turn it off in **Settings → History**.
- **Clipboard:** dictated text is marked private by default so Windows leaves it out of Win+V clipboard history and cloud sync. When **Auto paste** is on, Murmur restores your previous clipboard afterwards and refuses detected password fields.
- **Meetings:** saved as ordinary files in `Documents\Murmur Meetings`. Meeting audio older than 7 days moves to the Recycle Bin, while transcripts stay until you delete them. Change this in **Settings → Meetings**.
- **Logs and recent problems:** only record app events and errors, never what you said. Open the folder from **Settings → Advanced → Open logs folder**.
- **Where data lives:** fresh installs store app data in `%LOCALAPPDATA%\Murmur\data` (or the folder named in `%LOCALAPPDATA%\Murmur\data-location.txt`).

## Problems and fixes

<details>
<summary><strong>I cannot find the Murmur icon</strong></summary>

Windows often hides small tray icons. Click the **^** arrow next to the clock at the bottom right of your screen. You can drag the Murmur icon onto the taskbar to keep it visible, or open **Murmur** from the Start menu to check its status.

</details>

<details>
<summary><strong>"No local model" appears</strong></summary>

Murmur needs an offline speech model before it can transcribe. Click the Murmur icon, choose **Run setup…**, and download the recommended model, or open **Settings → Advanced**.

</details>

<details>
<summary><strong>Nothing happens when I speak</strong></summary>

Open Windows **Settings → Privacy & security → Microphone** and turn on **Microphone access** and **Let desktop apps access your microphone**. You can see which microphone Murmur is using in the tray menu, and change the default microphone in Windows **Settings → System → Sound**.

</details>

<details>
<summary><strong>Ctrl+Space does not work</strong></summary>

Another app may already use Ctrl+Space. Click the Murmur icon, open **Settings → Dictation**, and choose another shortcut such as **Ctrl+Shift+Space** or **Right Ctrl**.

</details>

<details>
<summary><strong>Auto paste copied my text instead of pasting</strong></summary>

Windows blocks automatic pasting into apps running as administrator, and Murmur refuses password fields on purpose. In both cases you can paste by hand with **Ctrl+V** (unless it was a password field). If you switch windows while Murmur finishes, check **If I switch windows** in **Settings → Dictation**.

</details>

<details>
<summary><strong>How do I update Murmur?</strong></summary>

Click the Murmur icon and choose **Update Murmur**. Murmur checks for a new version once a day and shows one notice when one is ready, but never installs without your click. You can turn off daily checks in **Settings → Advanced**.

One-click updates need the [GitHub CLI](https://cli.github.com) (`gh`) installed and signed in once with `gh auth login` to any GitHub account. Without `gh`, update by hand: download `Murmur-Setup.exe` from the [latest release](https://github.com/AkshayReddyGujjula/murmur/releases/latest), choose **Quit Murmur**, and double-click the file. Your settings and history are kept.

</details>

## Uninstall

1. Click the Murmur icon, open **Settings → Home**, and turn off **Start with Windows** if it is on.
2. Choose **Quit Murmur**.
3. Press **Windows key + R**, type `%LOCALAPPDATA%`, and press Enter. Open the **Murmur** folder. If it contains `data-location.txt`, delete the folder named inside it after checking nothing else is in there, then delete the **Murmur** folder.
4. Remove the Start menu shortcut: press **Windows key + R**, type `shell:programs`, press Enter, and delete **Murmur**.
5. Delete `Documents\Murmur Meetings` (or your chosen meetings folder) and any custom models folder from **Settings → Advanced** if you do not want to keep them.

## For developers

<details>
<summary><strong>How it works, building from source and project layout</strong></summary>

```mermaid
flowchart LR
    A[Global shortcut] --> B[Microphone capture]
    B --> C[Offline speech worker]
    C --> D[Text rules and formatting]
    D --> E[Clipboard and optional paste]
    D --> F[Encrypted history]
```

Murmur is a Windows x64 WinForms app written in C# 5 against .NET Framework 4.8, with no NuGet or npm dependencies. Audio is captured locally and transcribed by a separate worker process running [transcribe.cpp](https://github.com/handy-computer/transcribe.cpp) on CPU or Vulkan GPU. Completed text passes through the text rules pipeline before reaching the clipboard, optional paste target and DPAPI-encrypted history.

### Build and test

You need Windows x64, Node.js, and the built-in .NET Framework 4.8 C# compiler (`csc.exe`).

```powershell
git clone https://github.com/AkshayReddyGujjula/murmur.git
cd murmur
node scripts/build.mjs test        # offline component checks (no mic or clipboard)
node scripts/build.mjs build       # builds build\Murmur.exe
node scripts/package.mjs           # creates Murmur-Setup.exe, ZIP and SHA-256 files
node scripts/install.mjs --launch  # installs your local build
```

Releases are built on the maintainer's PC and uploaded to GitHub Releases with `Murmur-Setup.exe`, a Windows ZIP (`Murmur.exe`, `Install.ps1`, `README.txt`) and SHA-256 checksums.

### Folders

| Folder | Responsibility |
| --- | --- |
| `src/App/Audio` | Microphone capture, level meter and audio clean-up |
| `src/App/Core` | Settings, shortcuts, text rules, clipboard, paste and history |
| `src/App/Files` | Offline audio and video file transcription |
| `src/App/Hardware` | CPU, RAM and Vulkan GPU detection |
| `src/App/Local` | Offline speech worker and live preview |
| `src/App/Meetings` | Dual-track meeting capture, detection and speaker labels |
| `src/App/Models` | Model catalogue, downloads and checksum checks |
| `src/App/Settings` | What Settings, setup and the tray share, and the small dialogs |
| `src/App/SettingsUi` | The Settings window (WPF) |
| `src/App/Setup` | First-run setup guide |
| `src/App/Ui` | Tray menu, recording pill and theme |
| `src/App/Update` | Update checks, verification and self-replacement |

### Docs

- [Module contracts](docs/APP-CONTRACTS.md)
- [Manual acceptance checks](docs/APP-CHECKS.md)

</details>

## Licence and thanks

Murmur is released under the [MIT Licence](LICENSE).

The offline speech runtime and models downloaded during setup or in Settings keep their own licences:

- **[transcribe.cpp](https://github.com/handy-computer/transcribe.cpp)** (v0.6.0): MIT Licence
- **Cohere Transcribe 2B** and **Cohere Transcribe Nano**: Apache-2.0
- **Nemotron Speech Streaming EN 0.6B** and **Parakeet Unified EN 0.6B**: NVIDIA Open Model License
- **Parakeet TDT 0.6B v2**: CC-BY-4.0
- **Silero VAD v6.2**: MIT Licence
- **Nemotron-3 Diarization** (optional speaker labels): OpenMDW-1.1
