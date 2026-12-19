# Murmur maintainer handoff

Current version: see `VERSION`. Murmur has visual-only feedback; old sound settings are ignored. Publication target: `AkshayReddyGujjula/murmur`, `main`.

The app is a Windows x64 tray dictation companion. Since 0.3.0 it transcribes with the
local engine by default. Claude Code dictation (Claude only / Auto) is opt-in: it needs
`ClaudeOptIn`, which only the user's yes to the terms warning in Settings > Engine or setup
sets. `AppSettings.Load` moves Claude/Auto without it to Local, and pre-0.3 files on Claude or
Auto (including the old Auto default) get a one-time `LocalSwitchNotice` from the tray. Keep
Claude opt-in: Anthropic's terms may not allow driving Claude Code this way. The macOS port
is still Claude-only and was deliberately left unchanged in 0.3.0. The current UI has 27 bars, a 132 × 41.58 logical-pixel pill, optional
paste, and compact success/failure results. Completion polling uses 50 ms while
finalizing/exporting a transcript; the 700 ms settling guard remains intact.

A native macOS port lives in `macos/` (Swift package: `MurmurCore` library, `Murmur`
menu-bar app, XCTest suite). It mirrors the Windows engine: `forkpty` instead of ConPTY,
the same isolated profile rules, screen parser (tested against copies of `tests/App/fixtures` in
`macos/Tests/MurmurCoreTests/Fixtures`; keep both folders identical), state
machine and `--export-prompt` handoff. On macOS, `node scripts/build.mjs build|test` runs
the Swift build; CI has a `macos-latest` job beside the Windows job. When ScreenParser
changes, port the change to `macos/Sources/MurmurCore/Engine/ScreenParser.swift` too.
Mac live checks are in docs/APP-CHECKS.md#macos.

Use README.md for setup, configuration, privacy and known limits. Component
contracts are in docs/APP-CONTRACTS.md. Earlier repair notes are historical evidence,
not current instructions to block approved releases or change user permissions.

## Working locally

- Preserve user data and all unrelated worktrees. The development folder may still
  be named STT App; the product and GitHub repository are named Murmur.
- An existing installation can point at the development `build/data` directory via
  `%LOCALAPPDATA%/Murmur/data-location.txt`. Renaming that directory requires planning
  for the active profile path and Claude's completed workspace setup.
- Never inspect or operate an unrelated Claude session. Native tests launch only
  their own test child. Real microphone, account and clipboard acceptance is separate
  from offline validation.
- Release packages must contain only Murmur.exe, Install.ps1, README.txt and
  SHA256SUMS.txt. A standalone `Murmur-Setup.exe` (the same Murmur.exe bytes) and
  its `.sha256` are published beside the ZIP. Never package data, profiles,
  history, logs or credentials.

## Releasing

`VERSION` is the only place the version is kept; the build embeds it. Pushing a tag `v<VERSION>` runs
`.github/workflows/release.yml`, which publishes the files and the release page. Write the "What's new"
part of its notes for each release. The updater (`src/App/Update`) needs a plain `vX.Y.Z` tag,
`Murmur-Setup.exe` and `Murmur-Setup.exe.sha256` on the release marked Latest. Versions up to 0.3.0
cannot update themselves to it.

## Verification

The release preparation reruns the complete offline suite, the native ConPTY smoke
regression, build and ZIP manifest/checksum checks. One existing reparse fixture may
be skipped when link creation is unavailable.

Claude Code 2.1.326 changed how a long prompt scrolls: the top border reads
"↑ N more" and the prompt glyph leaves the view. ScreenParser accepts both that
layout and the older one (fixtures `tests/App/fixtures/scrolled-*.txt`). The log
records the Claude Code version at startup and, when the composer is missing, the
screen's row structure only. Check those lines first after a CLI update.

The user has exercised the live desktop flow, including a 2+ minute take on 2.1.327. Offline checks do not establish
recognition accuracy, long continuous recording, real frame pacing, or a guaranteed
end-to-end latency improvement. Keep those limits visible in the public README.
