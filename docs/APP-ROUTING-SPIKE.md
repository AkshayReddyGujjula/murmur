# Phase 0 Spike 2: Per-App Capture Routing (`IAudioPolicyConfigFactory`)

- **Date:** 2026-12-10
- **Machine / OS:** Windows 11 Home, Build `26300` (x64)
- **Toolchain:** .NET Framework 4.8 `csc.exe` (`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`), `/platform:x64`, `/langversion:5`, zero third-party packages
- **Probe source:** `tools/spikes/AppRouting/AppRoutingProbe.cs` (build script: `tools/spikes/AppRouting/build.ps1`; built binary in `D:\murmur-dev\tmp\routing\AppRoutingProbe.exe`)

## Verdict: **YES (with one critical session-bootstrap requirement)**

1. **Primary question:** On Windows 11 Build 26300, setting a process's persisted default capture endpoint via `IAudioPolicyConfigFactory::SetPersistedDefaultAudioEndpoint` **DOES** change what `IMMDeviceEnumerator::GetDefaultAudioEndpoint(eCapture, eConsole)` returns inside that process (immediately on a fresh `MMDeviceEnumerator`) **and** in subsequent fresh launches of that executable path (even before the new process opens any audio session).
2. **Secondary question:** The preference is keyed strictly by the **NT image path** the process was launched from (`\Device\HarddiskVolume2\...`), **NOT** by NTFS file index / MFT entry or binary contents. A **zero-extra-disk-cost NTFS hardlink** (`mklink /H`) at a different path receives completely independent capture routing without affecting the original path or a plain copy.
3. **Critical catch discovered (and solved):** `SetPersistedDefaultAudioEndpoint(pid, ...)` and `GetPersistedDefaultAudioEndpoint(pid, ...)` both fail with `0x80070057` (`E_INVALIDARG`) if `pid` does not currently have a registered audio session in `audiosrv`. However:
   - Calling `IAudioClient::Initialize(AUDCLNT_SHAREMODE_SHARED, ...)` on the default **render** endpoint (without calling `Start()`, and without ever opening a microphone) is sufficient to register the process's audio session so `SetPersistedDefaultAudioEndpoint` succeeds for **`eCapture`**.
   - Once persisted, **replacing the binary at that exact path** (deleting a helper exe and placing an NTFS hardlink to another binary at the same path) preserves the persisted override for fresh launches with no audio session yet. This cleanly solves the cold-start chicken-and-egg problem for `claude.exe` in Phase 8.

---

## Verified API Details (Windows 11 Build 26300)

Cross-checked against `File-New-Project/EarTrumpet` (`IAudioPolicyConfigFactoryVariantFor21H2.cs`, `AudioPolicyConfigService.cs`) and `Belphemur/SoundSwitch` (`AudioPolicyConfig.cs`), and verified live on Build 26300 via `IInspectable::GetIids`:

- **COM / WinRT initialization:** `RoInitialize(RO_INIT_MULTITHREADED = 1)` from `combase.dll` (returned `0x00000001` `S_FALSE` in .NET MTA `Main`).
- **Runtime class name (HSTRING):** `"Windows.Media.Internal.AudioPolicyConfig"` via `RoGetActivationFactory`.
- **Factory IIDs reported by `IInspectable::GetIids` on Build 26300:**
  - `IID[0]`: `00000035-0000-0000-c000-000000000046` (`IActivationFactory`)
  - `IID[1]`: `ab3d4648-e242-459f-b02f-541c70306324` (`IAudioPolicyConfigFactoryVariantFor21H2`) — **QI succeeded (`0x00000000`)**
  - Downlevel IID `2a59116d-6c4f-45e0-a74f-707e3fef9258` — **QI returned `0x80004002` (`E_NOINTERFACE`)** (fallback only needed for pre-21H2 Windows 10).
- **Vtable slots on `ab3d4648-e242-459f-b02f-541c70306324`** (including `IUnknown` [0..2], `IInspectable` [3..5], and 19 preceding methods [6..24]):
  - **Slot 25:** `int SetPersistedDefaultAudioEndpoint(IntPtr thisPtr, uint processId, int flow, int role, IntPtr deviceIdHString)` (`StdCall`)
  - **Slot 26:** `int GetPersistedDefaultAudioEndpoint(IntPtr thisPtr, uint processId, int flow, int role, out IntPtr deviceIdHString)` (`StdCall`)
  - **Slot 27:** `ClearAllPersistedApplicationDefaultEndpoints` — **NOT bound and NEVER called.**
- **Enums:**
  - `EDataFlow`: `eRender = 0`, `eCapture = 1`, `eAll = 2`
  - `ERole`: `eConsole = 0`, `eMultimedia = 1`, `eCommunications = 2`
- **Packed device ID format:**
  - Capture (`eCapture = 1`): `\\?\SWD#MMDEVAPI#<endpoint-id>#{2eef81be-33fa-4800-9670-1cd474972c3f}`
  - Render (`eRender = 0`): `\\?\SWD#MMDEVAPI#<endpoint-id>#{e6327cad-dcec-4949-ae8a-991e976a79d2}`
- **Clearing a single app's preference:** Call `SetPersistedDefaultAudioEndpoint(pid, flow, role, IntPtr.Zero)` (null `HSTRING`). Never call slot 27 (`ClearAll`).
- **Role scoping verified:** Setting `eConsole` (0) alone overrides only `GetDefaultAudioEndpoint(eCapture, eConsole)`; `eMultimedia` (1) and `eCommunications` (2) stay on the system default. Setting both `eConsole` and `eMultimedia` (matching EarTrumpet) overrides both while leaving `eCommunications` untouched.

---

## Test Endpoints on This Machine

```text
Active capture endpoints (2):
  [0] {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro) [DEFAULT:eConsole, DEFAULT:eMultimedia, DEFAULT:eCommunications]
  [1] {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
```

All tests targeted endpoint `[1]` (`Microphone (High Definition Audio Device)`, non-default) while `[0]` (`Headset (CMF Headphone Pro)`) remained the untouched system default.

---

## Raw Output: Factory Inspection

```text
[AppRoutingProbe] PID=11100 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
RoGetActivationFactory(IInspectable): hr=0x00000000 ptr=0x1255F90
IInspectable.GetIids: hr=0x00000000 count=2
  IID[0]: 00000035-0000-0000-c000-000000000046
  IID[1]: ab3d4648-e242-459f-b02f-541c70306324
IInspectable.GetRuntimeClassName: hr=0x8000000E name='<null>'
QI(21H2 ab3d4648-e242-459f-b02f-541c70306324): hr=0x00000000 ptr=0x1255F98
QI(Downlevel 2a59116d-6c4f-45e0-a74f-707e3fef9258): hr=0x80004002 ptr=0x0
```

---

## Experiment A: Same-Process & Fresh Relaunch Override

### A1 — Without an audio session (fails with `E_INVALIDARG`)

```text
=== A1: set-self (no session, roles=console) ===
[AppRoutingProbe] PID=19980 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
AudioPolicyConfigFactory IID=ab3d4648-e242-459f-b02f-541c70306324
Packed capture deviceId='\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}'
SetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x80070057
--- After set-self (same process, fresh enumerator) ---
GetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x80070057 raw='<null>' unpacked='<null>'
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)
```

`audiosrv` rejects `SetPersistedDefaultAudioEndpoint` and `GetPersistedDefaultAudioEndpoint` with `0x80070057` (`E_INVALIDARG`) when the target PID has no registered audio session.

### A2 — With a render `IAudioClient::Initialize` (no `Start()`, no mic opened)

```text
=== A2: set-self (--init-render, roles=console+multimedia) ===
[AppRoutingProbe] PID=3544 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
IAudioClient.Initialize(eRender, shared, NO Start): hr=0x00000000
AudioPolicyConfigFactory IID=ab3d4648-e242-459f-b02f-541c70306324
Packed capture deviceId='\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}'
SetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x00000000
SetPersistedDefaultAudioEndpoint(self, eCapture, eMultimedia): hr=0x00000000
--- After set-self (same process, fresh enumerator) ---
AudioPolicyConfigFactory IID=ab3d4648-e242-459f-b02f-541c70306324
GetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x00000000 raw='\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}' unpacked='{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}'
GetPersistedDefaultAudioEndpoint(self, eCapture, eMultimedia): hr=0x00000000 raw='\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}' unpacked='{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}'
GetPersistedDefaultAudioEndpoint(self, eCapture, eCommunications): hr=0x00000000 raw='<null>' unpacked='<null>'
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eMultimedia): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eCommunications): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)

=== A2: SECOND fresh process get-self (no session) ===
[AppRoutingProbe] PID=2952 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
GetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x80070057 raw='<null>' unpacked='<null>'

=== A2: SECOND fresh process get-self (--init-render) ===
[AppRoutingProbe] PID=14800 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
IAudioClient.Initialize(eRender, shared, NO Start): hr=0x00000000
GetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x00000000 raw='\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}' unpacked='{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}'
GetPersistedDefaultAudioEndpoint(self, eCapture, eMultimedia): hr=0x00000000 raw='\\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}' unpacked='{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}'
GetPersistedDefaultAudioEndpoint(self, eCapture, eCommunications): hr=0x00000000 raw='<null>' unpacked='<null>'

=== A2: SECOND fresh process get-default (NO session!) ===
[AppRoutingProbe] PID=22984 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eMultimedia): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eCommunications): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)

=== A2: CLEANUP clear-self (--init-render) ===
[AppRoutingProbe] PID=13088 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
IAudioClient.Initialize(eRender, shared, NO Start): hr=0x00000000
Clear SetPersistedDefaultAudioEndpoint(self, eCapture, eConsole, NULL): hr=0x00000000
Clear SetPersistedDefaultAudioEndpoint(self, eCapture, eMultimedia, NULL): hr=0x00000000
Clear SetPersistedDefaultAudioEndpoint(self, eCapture, eCommunications, NULL): hr=0x00000000
GetPersistedDefaultAudioEndpoint(self, eCapture, eConsole): hr=0x00000000 raw='<null>' unpacked='<null>'
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)
```

### A3 — Role isolation (`--roles console` only)

Setting only `ERole.eConsole` caused `GetDefaultAudioEndpoint(eCapture, eConsole)` to return `Microphone (High Definition Audio Device)` in both the same process and a fresh process (`PID=20524`, no session), while `eMultimedia` and `eCommunications` remained `Headset (CMF Headphone Pro)`. Clearing restored all roles to `Headset (CMF Headphone Pro)`.

---

## Experiment B: Hardlink vs Original Path vs Copy (and Path-Replacement Bootstrap)

### Setup verification (`fsutil hardlink list`)

```text
Hardlink created for D:\murmur-dev\tmp\routing\AppRoutingProbe_Hardlink.exe <<===>> D:\murmur-dev\tmp\routing\AppRoutingProbe.exe
=== Verify hardlink vs copy via fsutil ===
\murmur-dev\tmp\routing\AppRoutingProbe_Hardlink.exe
\murmur-dev\tmp\routing\AppRoutingProbe.exe
--- copy hardlinks ---
\murmur-dev\tmp\routing\AppRoutingProbe_Copy.exe
```

### Results after setting preference on `AppRoutingProbe_Hardlink.exe` ONLY

| Executable launched (fresh process, no audio session) | `GetDefaultAudioEndpoint(eCapture, eConsole)` | `GetPersistedDefaultAudioEndpoint` (with `--init-render`) |
|---|---|---|
| `AppRoutingProbe_Hardlink.exe` (`PID=6908`) | `Microphone (High Definition Audio Device)` (**OVERRIDDEN**) | `{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}` |
| `AppRoutingProbe.exe` (original path, same NTFS file, `PID=2340`) | `Headset (CMF Headphone Pro)` (**UNTOUCHED**) | `<null>` |
| `AppRoutingProbe_Copy.exe` (plain copy, `PID=24748`) | `Headset (CMF Headphone Pro)` (**UNTOUCHED**) | `<null>` |

### Raw output excerpt (Experiment B)

```text
=== B2: Fresh HARDLINK process get-default ===
[AppRoutingProbe] PID=6908 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe_Hardlink.exe RoInit=0x00000001
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eMultimedia): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eCommunications): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)

=== B3: Fresh ORIGINAL process get-default ===
[AppRoutingProbe] PID=2340 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe.exe RoInit=0x00000001
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)

=== B4: Fresh COPY process get-default ===
[AppRoutingProbe] PID=24748 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe_Copy.exe RoInit=0x00000001
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c} | Headset (CMF Headphone Pro)
```

### Bonus test: Path-replacement bootstrap

1. Placed a copy at `D:\murmur-dev\tmp\routing\AppRoutingProbe_BootstrapTest.exe`, initialized a render session, set `eCapture` (`eConsole` + `eMultimedia`) to `Microphone (High Definition Audio Device)`.
2. Deleted `AppRoutingProbe_BootstrapTest.exe` and replaced the **exact same path** with an NTFS hardlink to `AppRoutingProbe.exe` (different file / MFT entry).
3. Launched the replaced binary at `AppRoutingProbe_BootstrapTest.exe` (`PID=24024`, **no audio session**):

```text
[AppRoutingProbe] PID=24024 Exe=D:\murmur-dev\tmp\routing\AppRoutingProbe_BootstrapTest.exe RoInit=0x00000001
GetDefaultAudioEndpoint(eCapture, eConsole): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
GetDefaultAudioEndpoint(eCapture, eMultimedia): hr=0x00000000 | {0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e} | Microphone (High Definition Audio Device)
```

The replaced binary inherited the persisted capture route immediately on cold start.

---

## Registry Persistence Findings (Read-Only Inspection)

### 1. Per-app default endpoint store: `HKCU\Software\Microsoft\Multimedia\Audio\DefaultEndpoint`

When `AppRoutingProbe_Hardlink.exe` had an active override and `AppRoutingProbe.exe` was already cleared:

```text
KEY: HKEY_CURRENT_USER\Software\Microsoft\Multimedia\Audio\DefaultEndpoint\2dbab92a_0
  '' (String): \Device\HarddiskVolume2\murmur-dev\tmp\routing\AppRoutingProbe.exe

KEY: HKEY_CURRENT_USER\Software\Microsoft\Multimedia\Audio\DefaultEndpoint\31b28476_0
  '' (String): \Device\HarddiskVolume2\murmur-dev\tmp\routing\AppRoutingProbe_Hardlink.exe
  '000_001_p' (String): {5C366E5C-28C9-45EC-9479-0D699134438B}
  '000_001' (String): \\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}
  '001_001_p' (String): {5C366E5C-28C9-45EC-9479-0D699134438B}
  '001_001' (String): \\?\SWD#MMDEVAPI#{0.0.1.00000000}.{90c14574-18ee-43d8-843a-9e057d991a9e}#{2eef81be-33fa-4800-9670-1cd474972c3f}
```

- Subkey name is `<hash>_0` derived from the process's **NT device image path** stored in `(Default)` (`\Device\HarddiskVolume2\...`).
- Value names follow `<role:3 digits>_<flow:3 digits>`: `000_001` = `(eConsole, eCapture)`, `001_001` = `(eMultimedia, eCapture)`.
- Clearing via `SetPersistedDefaultAudioEndpoint(pid, flow, role, NULL)` removes the `000_001`, `000_001_p`, `001_001`, `001_001_p` values and leaves only the empty stub key with `(Default)`.

### 2. Per-app session store: `HKCU\Software\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore`

Each distinct launched path created its own session entry keyed by `<device-path>|<NT-image-path>%b<session-guid>`:
- `b28778f_0` → `...|\Device\HarddiskVolume2\murmur-dev\tmp\routing\AppRoutingProbe_Hardlink.exe%b{00000000-...}`
- `c18d2583_0` → `...|\Device\HarddiskVolume2\murmur-dev\tmp\routing\AppRoutingProbe.exe%b{00000000-...}`
- `e5251cdd_0` → `...|\Device\HarddiskVolume2\murmur-dev\tmp\routing\AppRoutingProbe_Copy.exe%b{00000000-...}`

---

## Will This Work for a `cpal 0.15.3` App Like `claude.exe`?

**Yes.** Rust `cpal 0.15.3`'s WASAPI backend (`default_input_device`) calls `IMMDeviceEnumerator::GetDefaultAudioEndpoint(eCapture, eConsole)` and activates the returned `IMMDevice` directly. Our probe proved that:

1. Calling `GetDefaultAudioEndpoint(eCapture, eConsole)` in a fresh process with no prior audio session immediately returns the persisted override.
2. Launching `claude.exe` from a dedicated Murmur-owned NTFS hardlink path (e.g. `<same-volume-dir>\murmur-claude-meeting.exe`) isolates routing completely from the user's normal `claude.exe` (0 extra bytes on disk when on the same NTFS volume; plain copy fallback if `%LOCALAPPDATA%` and `claude.exe` are on different volumes).
3. **Cold-start bootstrap for Phase 8:** Because `SetPersistedDefaultAudioEndpoint(pid, ...)` fails with `0x80070057` unless `pid` currently has an audio session in `audiosrv`, Murmur **cannot** simply spawn `murmur-claude-meeting.exe` and call `SetPersistedDefaultAudioEndpoint` on its PID before its first take. Instead, Murmur can use the proven **path-replacement bootstrap**:
   - Place a tiny Murmur helper exe (or temporary hardlink/copy of `Murmur.exe --route-bootstrap <endpoint-id>`) at the exact target path `P` before linking `claude.exe`.
   - Run it once: it calls `IAudioClient::Initialize(eRender, shared)` (no `Start()`, never opens a mic), sets `SetPersistedDefaultAudioEndpoint(selfPid, eCapture, eConsole)` and `(eMultimedia)` to `CABLE Output`, verifies with `GetPersistedDefaultAudioEndpoint`, and exits.
   - Delete the helper at `P` and create the NTFS hardlink `P -> claude.exe` (or copy if cross-volume).
   - Every subsequent launch of `P` (`claude.exe`) immediately receives `CABLE Output` from `GetDefaultAudioEndpoint(eCapture, eConsole)` on its very first take—without ever touching the real microphone or the user's primary `claude.exe` routing.

---

## Risks & Limitations

1. **Undocumented WinRT/COM API:** `Windows.Media.Internal.AudioPolicyConfig` (`ab3d4648-e242-459f-b02f-541c70306324`, slots 25–26) is undocumented. Microsoft changed the IID once (in Windows 10 21H2) and could change the IID or vtable layout in a future Windows build. Defensive mitigation: inspect `IInspectable::GetIids` at startup and fail closed (never guess vtable slots on an unknown IID).
2. **NTFS same-volume hardlink constraint:** `mklink /H` only works when the link path and target `claude.exe` reside on the same NTFS volume. If `claude.exe` is on `C:` and Murmur's data dir is on another volume, either put the link on `C:` (e.g. under `%LOCALAPPDATA%\Murmur\bin\`, typically same volume as `%USERPROFILE%\.local\bin\claude.exe`) or fall back to a full ~300 MB copy.
3. **Auto-updates of `claude.exe`:** If Claude Code replaces `claude.exe` via delete+rename, an existing NTFS hardlink keeps pointing to the old unlinked inode until Murmur detects a version/inode mismatch and recreates the hardlink (re-using the same link path automatically preserves the persisted audio route).
4. **Clearing requires an audio session:** Clearing a preference via `SetPersistedDefaultAudioEndpoint(..., NULL)` also requires a registered audio session for the target path (and leaves an empty stub key in `DefaultEndpoint\<hash>_0`). Never call slot 27 (`ClearAllPersistedApplicationDefaultEndpoints`).
5. **Policy/product risks (unchanged from `tasks/todo.md` Phase 8):** Requires a third-party virtual cable driver (e.g. VB-CABLE), sends third-party meeting audio to Anthropic (consent/privacy and ToS concerns), and Claude's STT is coding-tuned. Keep Phase 8 opt-in/Experimental behind local meetings as default.

---

## Cleanup Confirmation

- All persisted preferences set during Experiments A1, A2, A3, B, and B-Bonus were cleared via `SetPersistedDefaultAudioEndpoint(self, eCapture, eConsole/eMultimedia/eCommunications, NULL)` (`hr=0x00000000`) and verified with `GetPersistedDefaultAudioEndpoint` returning `<null>` and `GetDefaultAudioEndpoint` returning the original system default `{0.0.1.00000000}.{1a374d3a-01c9-4b8e-a6c6-ce1831b9575c}` (`Headset (CMF Headphone Pro)`).
- Read-only final audit of `HKCU\Software\Microsoft\Multimedia\Audio\DefaultEndpoint` confirmed zero active endpoint values (`000_001`, `001_001`, etc.) remain on any probe subkey (`16e786c4_0`, `2dbab92a_0`, `31b28476_0`, `e510be7_0`).
- Temporary hardlinks and copies (`AppRoutingProbe_Hardlink.exe`, `AppRoutingProbe_Copy.exe`, `AppRoutingProbe_BootstrapTest.exe`) were deleted from `D:\murmur-dev\tmp\routing\`.
- System default capture device was never modified; no other apps, `Murmur.exe`, or `claude.exe` processes were touched; no microphone stream was ever opened.
