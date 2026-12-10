# Murmur 0.2 plan: local engine, hold-to-talk, settings UI, meetings

Status: **APPROVED 2026-12-10**: Phases 0 to 7, plus the Phase 8 spike only; Phase 9 to be discussed later. Work happens on branch `murmur-0.2`.

### User decisions (2026-12-10)
- Default transcriber: **Auto** (Claude first, local fallback).
- Claude lifetime default: **sleep after 60 min idle** (existing `UnloadWhenIdle` mode; `IdleUnloadMinutes` defaults to 60 for new installs).
- Default shortcut mode for new installs: **Hybrid**.
- Meetings: **local first**. Claude-for-meetings is the Phase 0 spike only; it gets built later, only after local meetings work perfectly.
- Contract changes approved (on-demand native sherpa-onnx DLLs; local ASR).
- English only. Pick the best English model for fast speech, disfluency clean-up and custom vocabulary; add a hardware-aware model recommender. Voice-learned vocabulary is to be discussed.
- All downloads go to `D:\murmur-dev\` (C: is nearly full), and the app's model store must be configurable. Keep RAM below 93%.
- Git: local checkpoint commits and branches are allowed; never push.
- Eval: `take1.wav` is the user's **normal-pace** read. A fast take will be recorded later.
- Shortcuts:
  - Paste-last stays **Ctrl+Alt+V**; Ctrl+Shift+V was rejected (plain-text paste in browsers and Office, and the terminal paste chord).
  - Meeting stays **Ctrl+Alt+M**, reserved until Phase 7.
  - **Paste-last always pastes**, even when auto paste is off, under the same delivery safety rules.
- Microphone: always follow the current Windows default capture device (resolved per take); no separate picker.
- After each stage: one Gemini 4 Neon (high) efficiency pass, with tests green before and after.
- **Queued Phase 3b** (after Phase 2 lands, because both touch Program.cs):
  - Paste-last always pastes.
  - Keep `RegisterHotKey` registered alongside the low-level hook for non-modifier-only bindings, so shortcuts still work while an elevated window is focused (the hook swallows the key when it sees it, so it can't double-fire; verify live).

### Baseline (measured 2026-12-10, desktop i5-10400F / 16 GB / GTX 1660 Ti, Win11 26300)
| Process | Working set | Private bytes |
|---|---|---|
| Murmur.exe (0.1.0-beta.4, idle tray) | 55.0 MB | 33.8 MB |
| Murmur-owned claude.exe child (warm, idle) | 162.5 MB | 183.7 MB |

## Decisions already made

- Stay in **C# 5 / .NET Framework 4.8 / csc** (no Rust rewrite). Windows first, macOS after.
- Claude Code dictation stays and remains the default. A local offline engine is added alongside it.
- Murmur stays ultra-light: no WebView, no resident UI toolkit, nothing heavy loaded while idle.

## Research basis (summary)

| Topic | Conclusion |
|---|---|
| Local engine | **sherpa-onnx** C API (Apache-2.0, prebuilt Windows DLLs, ~22 MB) + **NVIDIA Parakeet TDT 0.6B v2 int8** (~660 MB, about 14x faster than real time on a laptop CPU, English, punctuation). Silero VAD is built in. Whisper `small` is slower than real time on a CPU, so it is a poor default. |
| Memory | The Claude child costs 200 MiB working set / 382 MiB private bytes, and Parakeet costs 0.8 to 1.2 GB while loaded. **The model or provider lifetime matters far more than the UI toolkit.** Run the local engine in a **separate worker process** and kill it when idle, so memory really returns (Hex still idles at 386 MiB after unloading its model). |
| UI | The settings window is a **separate short-lived process** (`Murmur.exe --settings`, WinForms) that exits on close. The resident tray app gains no UI cost. |
| Hold-to-talk | `RegisterHotKey` cannot report key-up, so hold-to-talk needs a `WH_KEYBOARD_LL` hook on a dedicated thread. Copy Hex's rules: a chord cancels a modifier-only hold; a hold older than 300 ms survives extra keys; swallow the modifier release (no Start menu or menu bar); ignore our own injected keys (`LLKHF_INJECTED`); drop AltGr's synthetic Ctrl. Copy Handy's Toggle / Hold / Hybrid (a short tap locks recording on) state machine. |
| Delivery | There is no general way to paste into an unfocused window without changing focus (`SendInput` only reaches the foreground window). What works: remember the window and its focused control at shortcut press, briefly refocus, paste, then restore. Current gaps: transcripts reach Win+V history and the cloud clipboard; held modifiers are not released before Ctrl+V; UIPI silently blocks pastes into elevated apps; terminals need Ctrl+Shift+V; password fields must be refused. |
| Meetings | Mic and default-output loopback are captured as **two tracks** (You / Them), stored as 16 kHz mono WAV with crash-safe headers, split by VAD into 6 to 14 s chunks, transcribed incrementally, written as JSONL and rendered to MD, SRT and VTT. Per-app loopback, echo de-duplication and diarization come later. |
| Meetings via Claude | Possible, but needs a virtual audio device. See the Phase 8 design. |

### Research round 2 findings (2026-12-10)
- **Models (English):**
  1. Cohere Transcribe 2.0 (2B, Apache-2.0, has a `clean` mode that removes disfluencies; no vocabulary biasing; 2.35 GB).
  2. Parakeet Unified EN 0.6B (731 MB, fast, streaming, transcribe.cpp vocabulary biasing).
  3. Cohere 2.0 Nano (335–528 MB; needs a repetition-loop guard).
  - sherpa-onnx can't run models 1 to 3, so **transcribe.cpp v0.6.0** (MIT, Windows CPU + Vulkan prebuilt, C API) is now the runtime candidate. To be decided by a measured A/B on the user's own voice ([tools/spikes/eval/take1.md](../tools/spikes/eval/take1.md)).
- **Spike 2 (per-app mic routing): YES.** `GetDefaultAudioEndpoint` honours the per-app preference, and a hardlink at a different path gets independent routing. See `docs/APP-ROUTING-SPIKE.md`.
- **Vocabulary and clean-up design (apply in a Phase 1 follow-up and Phase 5):**
  - Fuzzy matching must require edit distance AND phonetic match, term length ≥ 5 (or an explicit sounds-like entry), a 2–5K common-word stoplist, a best-vs-second margin, protected spans (URLs, emails, paths, flags, snake_case/camelCase, numbers, code), and a per-utterance cap. Handy's Soundex-only boost made 2,170 false replacements.
  - Lowercase display forms (kubectl, npm, iOS) are never capitalised at sentence start; handle plurals and possessives.
  - Clean-up tiers: T1 rules (fillers, repeats, cue-based self-corrections "X, no/sorry/I mean Y" with guards) → optional T2 deletion-only ONNX tagger (Sumi 7 ms / stillerman) → optional T3 0.6B LLM (projection guard). Plus C# inverse text normalisation for numbers, dates and money; code symbols only in a code mode.
  - Voice learning: "add to vocabulary" plus spelling (letters/NATO), with the ASR's own output stored as the sounds-like form; a correction hotkey on selected text; auto-learn off by default (immediate only if the term has a capital, digit or dot, otherwise on the second identical fix).

- **Hardware fit:**
  - Default backend is **transcribe.cpp Vulkan** (a 17 MB runtime) with a CPU fallback. Skip CUDA: about 1.9 GB of extra DLLs, and slower on TU116, which has no tensor cores. Skip DirectML (no int8 support).
  - Prefer GGUF Q8_0 over sherpa-onnx's per-tensor int8 Parakeet export (that export loses accuracy).
  - Intel Arc Vulkan works but has had regressions, so validate output with a 5 s clip and fall back to CPU.
  - NPU: Whisper-turbo through OpenVINO only, as an optional low-power path (first compile takes about 2.5 min).
  - Recommender: probe hardware (DXGI VRAM, never WMI AdapterRAM; NVML; the Vulkan instance; CPU features; RAM; AC power), predict latency from measured anchors, score speed/accuracy/fit/stability, then calibrate with an on-device 5 s micro-benchmark.
- **Spike 1 incident:** whole-clip decoding of a 5 min file grew to 4.5 GB and pushed RAM to 97%. The process was killed and the watchdog re-armed at a 91% threshold. **Production rule: always segment long audio.**

### DECISION: local engine (2026-12-10, from Spike 1b, `docs/TRANSCRIBE-CPP-SPIKE.md`)
- **Runtime: transcribe.cpp v0.6.0** (MIT, CPU + Vulkan, C API) in a `--asr-worker` process. sherpa-onnx is dropped; its harness stays only as a reference.
- **Default model for this desktop: `cohere-transcribe-2.0-Q8_0` on Vulkan, `clean` style.** On take1 it scored 14.6% clean WER raw (before TextPipeline) and 18/22 terms. A 10 s clip takes 328 ms warm, with 253 MiB working set and 2.3 GB VRAM.
- **CPU / low-VRAM / battery tier: `cohere-transcribe-2.0-nano-Q8_0`.** 16.2% clean WER, 17/22 terms; 10 s clip in 857 ms on CPU (144 ms on Vulkan).
- **Optional: `parakeet-unified-en-0.6b`** for streaming and native vocabulary biasing.
- Recommender tiers:
  - dGPU with ≥ 4 GB free VRAM → 2B on Vulkan.
  - 1.5–3.9 GB VRAM → Nano on Vulkan.
  - CPU-only → Nano on CPU.
  - Low-end machines → Nano Q4_K_M.
  - Every GPU backend is validated with a 5 s clip in a child process first.
- Remaining errors on take1 are for the vocabulary and clean-up layer: "Wasapi" → WASAPI, "miclevermeter.cs" → MicLevelMeter.cs, "Sherpa Onyx", "localhost 3000" → localhost:3000, "Tuesday. Sorry, Wednesday." (self-correction across a sentence break), "which is, which is".

### Phase 1 review findings to fix (Phase 1e: queued after Efficiency pass 1 and Phase 5b land)
- **TextPipeline:**
  - P1: self-corrections delete only the last word of multi-word names ("New York, actually, Boston" → "New Boston"), and "Well, sorry, John." → "John.". Capture full capitalised spans (2–3 words), add an opener stoplist for "sorry", and add tests.
  - P1: filler removal leaves ",." / ",," and drops sentence punctuation around protected spans ("fine, uh." → "fine,."). Add a punctuation-normalisation pass, consume the preceding comma, and fix capitalisation after sentence boundaries.
  - P2: drop "mm" and make "er/ah/hmm" filler removal lowercase-only and not adjacent to numbers ("5 mm", "HMM", "ER", "5 Ah").
  - P2/P3: snippets should also match after cleanup ("um, my signature").
  - P2/P3: the backtick protected-span regex is quadratic. Bound it and add a Regex timeout.
  - P3: decouple FixSelfCorrections from RemoveFillers, or document the dependency.
  - Empty snippet text should be rejected.
- **Rules reload (Program):** a transient read failure (editor lock) silently disables all rules until the file changes. Keep the last good pipeline, don't cache a failed mtime, and open with FileShare.ReadWrite|Delete.
- **Delivery:**
  - P2: when the target integrity is unknown, don't report "Pasted"; go clipboard-only.
  - P3: auto-paste deadline: write history before Deliver, or tolerate UI stalls.
  - P3: baseline the clipboard sequence before our write, or add a GUID marker format.
  - P3: Enter-after-paste into terminals: exclude terminals or wait longer, and re-check the focused control.
  - Make PrivacyFormats read-only; remove or guard TrySendCtrlV; FlattenForTerminal should collapse spaces.
- **Contracts:** document the System.Web.Extensions reference in APP-CONTRACTS.md (framework assembly; approved). Keep test output limited to the synthetic eval script (take1.md is a script written by the orchestrator, not a user transcript).

### Security (2026-12-10)
- HIGH: the transcribe.cpp runtime DLL was loaded from a folder derived from the user-chosen models root, with a parent-dir fallback. D: folders are writable by Authenticated Users by default, so this allowed DLL planting. Fix in progress: per-DLL SHA-256 pinning verified under a no-write-share handle before LoadLibraryEx, SetDefaultDllDirectories, no parent fallback, reparse/UNC rejection, an ACL warning. The Phase 6c downloader must apply the same pins.

## Phase 0: Spikes. Throwaway code under `tools/spikes/`, results recorded in `docs/`

1. **Local ASR from .NET 4.8:** P/Invoke `sherpa-onnx-c-api.dll` with Parakeet v2 int8. Measure load time, RTF on 10 s, 60 s and 5 min clips, peak private bytes, and private bytes after the worker exits.
   → verify: a 10 s clip transcribes in < 1.5 s warm; the numbers are recorded in `docs/LOCAL-ASR-SPIKE.md`.
2. **Per-app capture routing:** a tiny probe exe calls `GetDefaultAudioEndpoint(eCapture, eConsole)` (the same call as Claude's bundled cpal 0.15.3), after `IAudioPolicyConfigFactory::SetPersistedDefaultAudioEndpoint` points that probe's PID at another capture device. Also test whether a **hardlinked copy** of the exe at another path gets its own routing.
   → verify: the probe reports the overridden device, which proves or kills Phase 8.
3. **Baseline:** measure today's Murmur idle and active private bytes and working set, with and without the warm Claude child.
   → verify: the numbers are recorded and become the regression budget for every later phase.

## Phase 1: Text pipeline and delivery hardening (small, immediate value, both engines)

- `TextPipeline`: ordered, engine-agnostic post-processing:
  - **Word replacements:** a phrase-to-output table with whole-word, case-aware matching and longest match first.
  - **Vocabulary:** each entry is a term plus optional "sounds like" spellings. A deterministic fuzzy post-pass (Levenshtein + Soundex, ASCII only) applies them.
  - **Snippets:** a spoken trigger, when it is the whole utterance, expands to saved text.
  - Optional rule-based **filler removal** (um, uh, "you know").
  - A **verbatim** toggle bypasses the whole pipeline.
- **Delivery fixes:**
  - Add the clipboard-history and cloud-sync exclusion formats.
  - Release held modifiers before the chord.
  - Pre-check integrity level for elevated targets and fall back to clipboard-only.
  - Use the terminal chord (Ctrl+Shift+V) for WT, conhost and the VS Code terminal.
  - Refuse password fields (`ES_PASSWORD`, UIA `IsPassword`).
  - Tag injected events.
- **Paste-last** hotkey (Ctrl+Alt+V) and an optional **press Enter after paste** (off by default).
- Storage: `%LOCALAPPDATA%\Murmur\text-rules.json` (plain JSON, edited later by the settings UI).
→ verify: new `TextPipelineTests` (replacement precedence, fuzzy vocabulary, snippet whole-utterance rule, verbatim); existing groups stay green; live check pasting into Notepad, Chrome, Windows Terminal and an elevated app.

## Phase 2: Settings window (separate process)

- `Murmur.exe --settings` is a WinForms window with a sidebar: **General** (shortcuts, paste options, overlay, startup), **Engine**, **Text** (replacements, vocabulary, snippets), **History**, then **Models** and **Meetings** as later phases land. It exits on close.
- Single-instance handoff: the tray menu "Settings…" starts the process or focuses the existing one. On save, the settings process writes the file atomically and posts a registered window message, and the tray app reloads.
- The tray menu shrinks to the essentials: recent items, auto paste, settings, quit.
→ verify: open, edit and close the settings window, then confirm tray private bytes are unchanged and no settings process remains; settings round-trip tests.

## Phase 3: Shortcut engine (hold-to-talk)

- A `WH_KEYBOARD_LL` hook on a dedicated thread. The callback only posts and never does I/O. A watchdog re-installs the hook if Windows silently removes it.
- Modes: **Toggle** (today), **Hold**, and **Hybrid** (the default for new installs: a tap locks recording on, a hold records while held).
- Modifier-only shortcuts are allowed (for example, hold Right Ctrl). Esc cancels.
- Separate bindable actions: dictate, paste-last, meeting start/stop, cancel. Optional mouse-button trigger (XButton1 or XButton2 via `WH_MOUSE_LL`).
- If installing the hook fails, fall back to `RegisterHotKey` Toggle mode, and show that in the UI.
→ verify: unit tests for the state machine (tap, hold, chord-cancel, 300 ms survival, injected-key ignore, AltGr); a live check that Alt+Tab, Ctrl+C and Win+V are unaffected.

## Phase 4: Murmur-owned audio capture

- Replace the waveIn meter with a WASAPI shared-mode capture of the default mic, converted to 16 kHz mono s16. The meter is fed from the same stream. The mic stays open only during takes.
- Every take is buffered (a 7 min take is about 13 MB) and spills to an encrypted temp file for long takes. It is **deleted after delivery succeeds**, which fixes the "lost my 5-minute dictation" failure class.
- Claude still captures the mic itself. Murmur's copy is the backup and the input for the local engine.
→ verify: the meter behaves as before; the captured WAV matches the speech; no file remains after success; idle CPU and memory are unchanged.

## Phase 5: Local engine and Claude fallback

- `Murmur.exe --asr-worker` is a child process that loads sherpa-onnx with the selected model and speaks a tiny length-prefixed protocol over anonymous pipes (load, transcribe PCM, status). It is killed after N idle minutes (default 5); no memory remains after it exits.
- Long takes are split by VAD into 15 to 20 s segments (whole-clip decoding of long audio hurts both accuracy and memory).
- **Engine setting:** `Claude` / `Local` / `Auto` (the recommended default: Claude first, local when Claude is not installed, not signed in, offline or fails).
- **Take rescue:** if a Claude take fails or times out, transcribe the Phase 4 buffer locally and still deliver, then tell the user which engine produced it.
- Optional number formatting (Parakeet writes "twenty three"): a small deterministic pass, behind a setting.
→ verify: `LocalEngineTests` against a fixture WAV (the worker protocol, VAD split, idle kill); live checks offline (Wi-Fi off), with Claude signed out, and with the Claude child killed mid-take.

## Phase 6: Model manager

- `models.json` catalogue: id, family, languages, licence, per-file URL, size and SHA-256, capabilities. It covers the engine runtime (sherpa-onnx DLLs, pinned version) and models: Parakeet v2 int8 (default), Parakeet v3 int8 (25 European languages), Moonshine (tiny and fast), Silero VAD.
- Downloads: per-file over HTTPS with Range resume, one open file handle (avoids a Defender rescan per chunk), a 60 s stall timeout, SHA-256 verification, atomic rename. Stored in `%LOCALAPPDATA%\Murmur\models\<id>\`.
- **Import pre-downloaded models:** point at a folder; Murmur validates the sherpa-onnx layout (`encoder`, `decoder`, `joiner`, `tokens`) and registers it. Whisper GGUF and ggml import via whisper.cpp is a later backend (Phase 9).
- Models pane: installed models, disk use, set active, delete. The first-run choice is offered, never forced.
→ verify: resume after a killed download; a corrupted file is rejected; a model import works offline.

## Phase 7: Meetings (local engine)

- A separate shortcut (default Ctrl+Alt+M) starts and stops. A distinct red meeting pill shows elapsed time and You and Them levels. A consent reminder appears on first use. Murmur never records silently.
- Capture: mic (You) and WASAPI loopback of the default output (Them) on MTA threads, written to two 16 kHz mono WAVs with the header rewritten every 30 s. Gaps are zero-filled and logged.
- VAD chunker (target 6 s, max 14 s, 2 s overlap) feeds the ASR worker. A queue spills to disk if ASR falls behind, so recording never waits on transcription.
- Output folder `Documents\Murmur Meetings\<date-time>\`:
  - `manifest.json`
  - `mic.wav`, `system.wav`
  - `transcript.jsonl` (the source of truth)
  - `meeting.md`, `.srt`, `.vtt`
- Crash recovery runs on next launch: repair the WAV headers, then finish transcription.
- Retention: audio defaults to 7 days, transcripts are kept forever, and deleted items go to the Recycle Bin.
- A meetings pane lists meetings with search, open, export and delete.
- Warnings: a Bluetooth hands-free endpoint, an exclusive-mode output, or a silent loopback while audio is playing.
→ verify: a 1-hour meeting test (CPU < 30% average, RAM < 1.5 GB, live lag < 10 s); kill the process mid-meeting and confirm it recovers; Markdown, SRT and VTT validate.

## Phase 8: Meetings and file transcription via Claude: DROPPED (user decision 2026-12-10, not to be built)

How it works ("tape player into a virtual mic"):
1. The user installs a virtual cable once (VB-CABLE: donationware, signed driver, admin and UAC). Murmur detects it; it does not bundle it.
2. Murmur runs its Claude child from **its own hardlinked or copied `claude.exe` path**. Windows keys per-app routing by exe path, so this never reroutes the user's own Claude Code. Murmur sets that child's default capture device to `CABLE Output` with `SetPersistedDefaultAudioEndpoint` (an undocumented API with two known interface IDs, used by EarTrumpet and SoundSwitch; Murmur never calls `ClearAll`).
3. Phase 7 records You and Them locally. The VAD chunker queues speech chunks with exact timestamps and track labels.
4. For each chunk: start a Claude hold take, render the chunk into `CABLE Input` at 1x speed, release, wait for the final text, and record it against the chunk's timestamp and label.
   - Result: no audio is lost between takes, timestamps are exact, You and Them labels are kept, and silence is skipped. The transcript lags during busy talk and catches up in pauses, with a finishing pass after stop.
   - The same feeder gives **Claude-powered transcription of audio files**.

Costs and risks:
- A third-party driver install.
- An undocumented Windows API.
- A copy of the 300 MB `claude.exe` if hardlinks do not get separate routing.
- Hours of audio, including other people's voices, sent to Anthropic. This raises consent and privacy law issues, and Anthropic's terms forbid automated or non-human access to the service.
- The engine is tuned for coding vocabulary.

Recommendation: build only after the spike passes, label it Experimental, and require explicit opt-in. Local stays the meetings default.

Rejected: DLL injection or hooking of `claude.exe`, replacing `audio-capture.node`, and calling the `voice_stream` websocket directly with the user's token. Each is fragile, likely to trip antivirus, and breaks Anthropic's terms.

## Phase 9: Later or optional (pick after Phase 7)

Each item can be done independently, roughly in order of value.

- **Paste into the original window:** refocus via `AttachThreadInput` and `SetForegroundWindow`, `SetFocus` the remembered control, paste, then restore the previous window. Plus a pointer mode (UIA `ElementFromPoint`).
- **Echo and bleed de-duplication** for speaker users; **per-app process loopback** ("record only Zoom").
- **Meeting detection prompt:** audio-session enumeration plus heuristics; prompt only, never auto-record.
- **`Murmur.exe mcp`:** a read-only stdio MCP server over meeting transcripts and history; plus `Murmur.exe transcribe <file>`.
- **Mute system audio while dictating**, and local stats (words per minute, time saved).
- **whisper.cpp backend** for GGUF and ggml Whisper imports (99 languages); diarization of Them (sherpa-onnx pyannote); optional summaries (local Ollama, or Claude with consent).
- **Delayed-render clipboard restore** (Handy's read-receipt technique) as an optional "restore my clipboard" mode.
- **macOS port** of Phases 1 to 7 (sherpa-onnx has a Swift API; Core Audio process taps for meetings).

## Contract changes needing approval

- `CONTRACTS.md` says "no third-party packages". The local engine needs native sherpa-onnx DLLs (Apache-2.0). Proposal: they are downloaded on demand with a pinned version and SHA-256, never compiled in. C# stays dependency-free.
- `PLAN.md` said "without local ASR". This plan intentionally reverses that.

## Open questions for the user

1. Default engine for new installs: `Auto` (Claude first, local fallback), or ask on first run?
2. Keep "Always ready" as the default Claude lifetime, or switch the default to sleep after idle (saves about 380 MB idle, but the first take is slower)?
3. Phase 8 (meetings via Claude): spike only, build it as Experimental, or drop it?
4. Default shortcut mode for new installs: Hybrid (tap = toggle, hold = push-to-talk), or keep Toggle?

## Review

### Status (2026-12-10): approved scope built; awaiting the user's manual checks

Branch `murmur-0.2`, 12 local commits on top of `main` (never pushed), ~36.6k lines across 99 files. Every offline test group passes, the live local-engine test passes, and `node scripts/build.mjs build` succeeds.

| Phase | State | Notes |
|---|---|---|
| 0 Spikes + model research | done | transcribe.cpp 0.6.0 chosen; Cohere 2.0 Q8 (Vulkan) default, Nano Q8 CPU/low VRAM, Nano Q4 low-end; per-app mic routing spike = works (Phase 8 parked) |
| 1 Text pipeline + delivery | done | clean WER 14.62% → 10.77% on take1 after rules; review fixes 1e |
| 2 Settings window | done | separate `--settings` process |
| 3 Shortcut engine | done | Toggle/Hold/Hybrid (default Hybrid), paste-last Ctrl+Alt+V (always pastes), RegisterHotKey kept for elevated windows |
| 4 Audio capture | done | WASAPI shared + waveIn fallback; always follows the Windows default mic |
| 5 Local engine + fallback | done | worker process, Auto = Claude first then local, take rescue, SHA-256-pinned runtime, fail-closed ACL |
| 6 Model manager | done | pinned catalogue, recommended download, resume/verify, private-DACL runtime install, safe delete |
| 7 Meetings (local) | done | Ctrl+Alt+M, You/Them tracks, crash-safe WAV, disk-backed queue, recovery, md/srt/vtt, retention |
| 8 Claude for meetings | spike only | parked until local meetings are proven (user decision) |

Measured: 2B Q8 Vulkan RTF 0.028 (81 s take in 2.3 s), Nano Q8 CPU RTF 0.077; tray startup ~37 ms of app work, 0 idle timer wakeups apart from the 1 s shortcut-hook watchdog (contract).

Final independent review (2 Opus reviewers) found and we fixed: meetings stopping ~0.5 s after start (critical; regression test fails on the old code), spill queue replay/loss when its file can't be deleted, recovered segment glued to a torn JSONL line, runtime-folder DLL planting race (now fail closed), UI freeze in `LocalTranscriber.Configure`, half-deleted in-use models, NaN restart loop, bench.json nulls, Hello re-check ordering, worker clean-shutdown exit-code race, meeting chunk lost to a dictation cancel.

Known, deliberately not changed: shortcut hook 1 s watchdog (contract; Raw Input alternative noted), `LocalTranscriber.Dispose` can wait for an in-progress model load at quit, `models.json` in the store root may override URLs+hashes (documented).

Open for the user: default meetings folder is Documents (uploads if OneDrive syncs it); fast take still to record; Phase 8/9 discussion.

### After install (2026-12-10)
- Installed the 0.2 build over the beta with the user's approval; settings backed up to `D:\murmur-dev\tmp\backup\settings.ini.before-0.2`.
- `MeetingsDirectory=D:\meetings`, `ModelsDirectory=D:\Murmur\models` (runtime installs to `D:\Murmur\models\runtime`).
- Next: auto-update (signed releases, version 0.2.0, Claude may publish releases after asking each time) and a first-run setup wizard.

### Round 2 decisions (user, 2026-12-10)
- Auto-update: signed releases (RSA key on D:), version 0.2.0, Claude may publish releases after asking each time (gh is signed in).
- First-run setup wizard (in progress).
- Whole app very dark theme, slightly larger text, modest UI polish.
- Phase 9 APPROVED: paste into original window; record only one app in meetings; meeting detection prompt (never auto-record); offline audio/video file transcription; Claude Code access to **meeting transcripts only** (not dictation history), delivered as a Claude Code SKILL file (`~/.claude/skills/murmur-meetings/SKILL.md`, read-only tools) instead of an MCP server (user preference); usage stats; speaker labels for Them (extra model download, clearly shown in Settings); restore clipboard after paste.
- New ideas APPROVED: live preview (offline mode); voice commands with customisable phrases in Settings (built-in: new line / new paragraph, scratch that, press Enter / send (never in terminals); a command counts only when said on its own, i.e. its own sentence/phrase); add vocabulary words (incl. "Teach a word": type the word, say it 2-3 times, the offline model's transcriptions become sounds-like matches; audio discarded); remove SmartScreen warning ONLY if free.
- REJECTED: duck/mute other audio, meeting summaries, macOS port (later), other languages (later), per-app styles, event-driven shortcut watchdog, rewrite by voice. Phase 8 dropped.
- Orchestration now: Muse Ember 1.1 Free + DeepSeek V4.1 Flash for easy/medium; Opus 5.5 medium (up to 3) and GPT 6.2 Sol for medium/hard; Gemini 4 Neon for the hardest, after 16:30.
- Live preview UI (user choice after mockups `D:\murmur-dev\mockups\live-preview.html`): option **A caption pill** and option **C type live into the app**; a Settings choice: A, C, or both. Pill should feel more reactive/animated, in Murmur's style.
- User does the manual checklist at the very end; the offline model download comes later.

### Round 2 progress (2026-12-10 evening)
- Merged into murmur-0.2: signed auto-update (real RSA-3072 public key embedded; private key `D:\Murmur\release-key\murmur-release-private.pem`, user-only ACL; BACK IT UP), Claude Code meetings skill (button), clipboard restore, first-run setup wizard, voice commands + Teach a word + vocabulary from History, usage stats, offline file transcription (RTF 0.013 warm on take1, nano Vulkan).
- Research results: Claude mode has NO interim text (live preview is offline-only); speaker labels use transcribe.dll's built-in DIARIZE role + Nemotron-3 Diarization GGUF (104 MB, OpenMDW-1.1); process loopback needs build 20348+, browsers only whole-browser, new Teams may give zeros; meeting detection via WASAPI capture-session events; code signing: no free route (SignPath needs an OSI licence + reputation, others cost money) -> skipped per user rule.
- User answers: bare "new line"/"new paragraph" inserts the break; capitalise after new paragraph only; keep "send" as a press-Enter trigger; file transcription defaults to .txt + .md.
- Merged later: paste into original window (+ one-time move of existing users to "paste where I started", user decision), record only one app (process loopback, live-verified on 26300), meeting detection prompt (off by default; mic alone is enough for desktop apps; browsers one entry; no background-tab scan; fallback to system audio applies to that meeting only — all user decisions).
- Updater security review (Gemini): 3 high (verify/execute TOCTOU, --apply-update trusting caller hash, rollback bricking), 4 medium (prerelease promotion, unauthenticated IPC install, release-key ACL order, publish stale builds), 2 low. Fixes in progress (Opus); regenerate the release key afterwards (never used or published).
- Merged: speaker labels, voice/file follow-ups, very dark theme, live preview (integrated by its agent: Preview opcode 0x09/0x89, live typing uses TakeTarget + Deliver for handoffs), updater security fixes (all 9). Release key REGENERATED with the hardened script (folder + file locked to the user and SYSTEM); new public key embedded (ff06ed7). Back up D:\Murmur\release-key\.
- Merged: dark-theme sweep (26afb8a); final review A fixes (dbd7d44: 14 findings + 2 plausible, delivery/live typing/UIA password check); final reviews B+C fixes (e6070a9: 10 findings: PROPVARIANT size, dictation blocked while a speaker-labelled meeting finishes, CLI console output, skill Read scope, scratch WAVs beside the output, torn transcript line, IPC peer checks for setup/suspend, separate install cooldown, updater wait/retry, package/publish state checks). Full build + test pass; take1 WER 10.77 %.
- Installed e6070a9 build on the user's PC (17:53). Next: ask the user before pushing the branch and publishing v0.2.0.
- Known trade-off (review B #4): the Claude skill pre-approves Read only for simple meetings paths (no spaces etc.); D:\meetings qualifies. Grep/Glob now ask.
- (older) In progress: live preview (Gemini), speaker labels (Sol), record-one-app, meeting detection, paste-into-original-window (Opus), dark theme (Muse), follow-ups (DeepSeek), updater security review (Gemini).

### Manual checklist (needs the user)

Setup
- [ ] Settings → Meetings: set the meetings folder to D:\ before the first meeting.
- [ ] Settings → Models: "Download recommended model" (desktop: Cohere 2.0 Q8 on Vulkan) completes, "Use this model" works; Test passes.

Shortcuts
- [ ] Ctrl+Space tap = toggle, hold = push-to-talk (Hybrid); release under 300 ms keeps recording.
- [ ] Right Ctrl (modifier-only) binding; Alt alone still opens app menus.
- [ ] Ctrl+Alt+V pastes the last transcript; a mouse side-button binding works.
- [ ] Shortcuts work while an elevated window (admin Notepad) is focused.

Delivery
- [ ] Notepad, Chrome text box, Windows Terminal (no Enter sent, newlines flattened).
- [ ] Elevated Notepad: copy-only with a notice; password box: refused.
- [ ] Holding Shift/Ctrl while the take finishes does not corrupt the paste.

Engines
- [ ] Auto: normal take via Claude; Wi-Fi off → local fallback; Claude signed out → local.
- [ ] Local only: Claude child unloads; take is local.
- [ ] Kill the Claude child mid-take → rescue transcribes locally and says so.
- [ ] Claude sleeps after 1 h idle and the next take still works.

Meetings (no other people recorded without consent)
- [ ] YouTube playing + you speaking: You/Them both transcribed; quiet start keeps recording.
- [ ] Speakers vs headphones (echo dedup), unplug the headset mid-meeting.
- [ ] Kill Murmur mid-meeting, restart → recovered and finished.
- [ ] meeting.md / .srt / .vtt open correctly.

Settings window
- [ ] Opens fast, edits apply live to the tray, history pane, text rules pane.

Round 2
- [ ] Paste where I started: start a take in Notepad, switch to Chrome before it finishes → text lands in Notepad, focus returns to Chrome.
- [ ] Clipboard restore: copy something, dictate, paste with Ctrl+V afterwards → your original clipboard is back.
- [ ] Voice commands: "new line", "new paragraph", "scratch that", "send" (said alone); customise a phrase in Settings → Text.
- [ ] Teach a word: record a name you say often, then dictate it.
- [ ] Live preview (Local engine): caption pill, live typing into Notepad, and both together; Esc cancels cleanly.
- [ ] Meetings: record one app (pick an app), detection prompt when a call app opens the mic, speaker labels after downloading the extra model (Settings → Meetings).
- [ ] Files: Settings → Files, transcribe an audio/video file → .txt + .md next to it; `Murmur.exe --transcribe <file> | Out-Host` in PowerShell.
- [ ] Settings → Meetings: "Allow Claude to access meetings" creates the skill; ask Claude Code about a meeting.
- [ ] Stats pane shows takes/words; reset works.
- [ ] Setup wizard (`Murmur.exe --setup`): folder picking and checks look right, dark theme throughout.
- [ ] Update Murmur (tray + Settings → About): says up to date now; after v0.2.0 is published, an older build offers Install/Later/Skip.

## UI screenshot harness (branch `feat/ui-screenshot-harness`, 2026-12-10)

Goal: repeatable off-screen PNG capture of every Murmur screen for visual audit, without ever activating a window, sending input, using the microphone, or touching real user data.

1. [x] `tools/ui-shots/UiShots.cs` (C# 5, same-assembly compile of `src/App` + backend, `/main:Murmur.UiShots.UiShotProgram`): delegates child switches (`--hardware-summary`/`--hardware-facts`/`--asr-worker`/`--settings`/`--setup`...) to `Program.Main`; shows every form off-screen (`x=-32000`, `WS_EX_NOACTIVATE`, `SW_SHOWNOACTIVATE`); captures with `PrintWindow(PW_RENDERFULLCONTENT)` (whole window incl. title bar), numbered scroll positions for long panes at normal size (enlarging fights the virtual-screen clamp); seeds fake history/stats in the isolated scratch data dir; drives dependent-control states programmatically (no input); modal dialogs via owner-off-screen + timer capture/close; overlay via injected `OverlayFramePresenter` + reflective `RenderFrame` (never shown on screen); tray/history menus via `DrawToBitmap`. `[STAThread]` main plus `ThreadException`/`UnhandledException` handlers that log to file and exit non-zero (never a dialog; FilesPane `AllowDrop` needs STA).
   → verified: harness exits 0, writes `index.md`, foreground window unchanged across the whole run, no mic opened (Microphone setup page built without `OnEnter`; Teach-a-word shown in not-ready state only).
2. [x] `scripts/ui-shots.mjs`: compiles the harness into `D:\murmur-dev\tmp\ui-shots\` (TEMP/TMP pinned there, never C:), runs it into `D:\murmur-dev\ui-audit\before\` (arg `--out` overridable), refuses above 93% RAM, fails on missing output. Nothing under `tools/` is copied by `scripts/package.mjs` (verified: `--unsigned` zip holds only `Murmur.exe`, `Install.ps1`, `README.txt`, `SHA256SUMS.txt`).
   → verified: one command `node scripts/ui-shots.mjs` reproduces 122 PNGs + `index.md` + `harness.log`.
3. [x] Capture list: Settings all 11 panes (whole content, numbered parts) + dependent states (Paste auto on/off, Meetings detection on/off, General history-limit disabled via seeded second form, Shortcuts Toggle vs Hybrid, Files next-to-source on/off + queued/running progress, History selected/not/off, Text tabs incl. Test + voice commands); Settings title bar crop (inactive frame; active frame is OS DWM); Setup all 8 pages (+ Meetings on/no-consent/consented); Theme confirm/alert, UpdatePrompt offer/confirm, meeting prompt, Teach-a-word, Add-to-vocabulary, snippet editor; overlay Starting/Recording/Working/Done/Error/Meeting/live-caption/typing-live/live-final; tray menu + History right-click menu. Not captured (documented in `index.md`): StartupFailure dialogs (modal, primary-screen centred, no owner), OS pickers, active title-bar frame, Teach-a-word ready state, Setup mic live level.
4. [x] `node scripts/build.mjs build` + `node scripts/build.mjs test` pass; commit locally on `feat/ui-screenshot-harness` only, never push.
   → verified: build/test green (all groups PASS, 0 failed).

### Review (UI screenshot harness)
- Branch `feat/ui-screenshot-harness`, local commit only (never pushed). New files: `tools/ui-shots/UiShots.cs`, `scripts/ui-shots.mjs`; no app behaviour or styling changed (captured through the real constructors/state only; the Setup Microphone step is built without `OnEnter` so no capture device opens, and the overlay is driven through reflection on its state fields because `ShowMode` positions the pill on the cursor's screen).
- How to run: `node scripts/ui-shots.mjs` (optional `--out <folder>`, `--scratch <folder>` on D:). Output: `D:\murmur-dev\ui-audit\before\` (`index.md` lists every file and state; `harness.log` records foreground checks).
- Audit-relevant observations while capturing (for the visual audit, not fixed here): selected ListView row text in History renders dark on the selection colour; the Files pane scrollbar paints light in PrintWindow captures while other panes are dark; the Text tab strip keeps a light top border in captures; disabled buttons (Teach-a-word Record/Save) are very low contrast; Setup Transcriber under `MURMUR_SETUP_ISOLATED=1` shows "Murmur isn't running" beside a real tray.

### v0.2.1 (2026-12-10 evening)
- Live preview (offline): smaller, faster chunks (median commit lag 1.38 s → 0.67 s Nano / 1.46 s → 0.78 s 2B on the 1660 Ti; ≤ 2 words per update; typing ≤ 8 UTF-16 units per run). Voice pill is now the stock Claude-mode pill in every live mode; caption is a separate card under it (user picked Option 1, with dim tentative words).
- Full UI audit: off-screen screenshot harness (`node scripts/ui-shots.mjs`), 4 Muse audits (62 findings), 3 fix agents. Blue checkboxes, one border system, enabled > muted > disabled hierarchy, themed combo/tab/grid/list/scrollbars, tray menu contrast, clipped labels fixed. Not changed: native TextBox selection blue (C-10, by design); Teach-a-word empty level meter box (minor).
- Manual check: Settings and Setup look right on your screen (active title bar text colour could only be verified by you), live caption card, and the auto-update from 0.2.0 → 0.2.1.
