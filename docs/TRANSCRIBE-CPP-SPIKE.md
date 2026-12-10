# Phase 0 Spike 1b: transcribe.cpp v0.6.0 C# P/Invoke & English Model Benchmark

Date: 2026-12-10  
Hardware: Intel Core i5-10400F (6C/12T, 2.90 GHz), 16 GB RAM (15.87 GB usable), NVIDIA GeForce GTX 1660 Ti (6 GB VRAM, TU116), Windows 11 (build 26300)  
Compiler / Runtime: `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (C# 5, .NET Framework 4.8, `/platform:x64`, zero NuGet dependencies)  
Benchmark harness: [TranscribeBench.exe](../tools/spikes/TranscribeCpp/Program.cs), [TranscribeNative.cs](../tools/spikes/TranscribeCpp/TranscribeNative.cs), [Score.ps1](../tools/spikes/TranscribeCpp/Score.ps1), [Run-Matrix.ps1](../tools/spikes/TranscribeCpp/Run-Matrix.ps1)  
Audio fixture: `D:\murmur-dev\audio\user\take1.wav` (16 kHz, 16-bit mono PCM, 1,295,360 samples, **80.96 s** real user fast disfluent technical English; script and references in [tools/spikes/eval/take1.md](../tools/spikes/eval/take1.md))

---

## 1. Versions, URLs, Sizes, and SHA-256 Hashes

### Native Runtime (`transcribe.cpp` v0.6.0)

- **Version / Commit:** `0.6.0` (git commit `fcdf11c`, ABI `header_hash`: `bbf5386cbd965136`, lane: `cpu-vulkan`, backends: `["vulkan", "cpu"]`)
- **License:** MIT
- **Asset:** `transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz`
- **URL:** `https://github.com/handy-computer/transcribe.cpp/releases/download/v0.6.0/transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz`
- **Size:** `18,044,508` bytes (17.21 MiB)
- **SHA-256:** `d30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f`
- **Install path:** `D:\murmur-dev\runtime\transcribe-cpp-0.6.0\transcribe-native-windows-x86_64-cpu-vulkan\`
- **Contents:** `transcribe.dll`, `ggml.dll`, `ggml-base.dll`, `ggml-vulkan.dll`, 9 CPU ISA variants (`ggml-cpu-{x64,sse42,sandybridge,haswell,skylakex,cannonlake,cascadelake,icelake,alderlake}.dll`), `contract.json`, `licenses/`. (Headers are not bundled in the native tarball; fetched from tag `v0.6.0` at `https://raw.githubusercontent.com/handy-computer/transcribe.cpp/v0.6.0/include/transcribe.h`.)

### GGUF Models (all Q8_0, stored under `D:\murmur-dev\models\`)

| Model | License | File | Size (bytes) | SHA-256 | Download URL |
|---|---|---|---:|---|---|
| `parakeet-tdt-0.6b-v2` | CC-BY-4.0 | `parakeet-tdt-0.6b-v2-Q8_0.gguf` | `729,574,912` (695.8 MiB) | `f0d0e99cebb6d3b83f1f7069b82b5d3c2e39a54545b0da039cb4bafd9c4e5caa` | `https://huggingface.co/handy-computer/parakeet-tdt-0.6b-v2-gguf/resolve/main/parakeet-tdt-0.6b-v2-Q8_0.gguf` |
| `parakeet-unified-en-0.6b` | NVIDIA Open Model License | `parakeet-unified-en-0.6b-Q8_0.gguf` | `731,357,568` (697.5 MiB) | `4b50b6dd862bf6e346929aaf4f5eaacec003bfa3f56462d6c874b41ef2f38795` | `https://huggingface.co/handy-computer/parakeet-unified-en-0.6b-gguf/resolve/main/parakeet-unified-en-0.6b-Q8_0.gguf` |
| `cohere-transcribe-2.0-nano` | Apache-2.0 | `cohere-transcribe-2.0-nano-Q8_0.gguf` | `527,797,280` (503.3 MiB) | `2afb16bce03e75f2c25aefc3dbc0eaba8734a98a6ddb3bba50147d6b6fcbcd89` | `https://huggingface.co/handy-computer/cohere-transcribe-2.0-nano-gguf/resolve/main/cohere-transcribe-2.0-nano-Q8_0.gguf` |
| `cohere-transcribe-2.0` (2B) | Apache-2.0 | `cohere-transcribe-2.0-Q8_0.gguf` | `2,352,361,856` (2.19 GiB) | `5541edf296d1c2eac72aa299d653ad750dc1161c8986e1a3df560c3f1507d9ca` | `https://huggingface.co/handy-computer/cohere-transcribe-2.0-gguf/resolve/main/cohere-transcribe-2.0-Q8_0.gguf` |

---

## 2. C API & C# 5 / .NET Framework 4.8 P/Invoke Notes and Pitfalls

All bindings in [TranscribeNative.cs](../tools/spikes/TranscribeCpp/TranscribeNative.cs) compiled cleanly under C# 5 (`/platform:x64 /warn:4`, zero warnings) and passed live ABI size verification against `transcribe.dll`. Key pitfalls for Murmur's production `--asr-worker`:

1. **Size-aware structs & mandatory `*_init()` calls:**
   - Every caller-owned public struct starts with `uint64_t struct_size` at offset 0. Passing a zero-initialized struct (`struct_size == 0`) is rejected with `TRANSCRIBE_ERR_BAD_STRUCT_SIZE` (14). Always call `transcribe_*_init(ref s)` before mutating fields (or pass `IntPtr.Zero` where defaults are accepted).
   - **Pre-flight ABI guard:** Query `transcribe_abi_struct_size(transcribe_abi_struct)` for every bound struct at worker startup and assert `Marshal.SizeOf(typeof(T)) == nativeSize` *before* calling any `*_init` function (which otherwise writes into a mismatched buffer). Also validate `contract.json` (`version == "0.6.0"` and `header_hash == "bbf5386cbd965136"`) before `LoadLibrary`.
   - Verified x64 struct sizes in v0.6.0: `backend_init_params=24`, `device_info=72`, `model_load_params=32`, `session_params=24`, `run_params=112`, `capabilities=56`, `timings=24`, `word=48`, `session_limits=32`.

2. **C99 `bool` vs C# default `bool` marshaling (CRITICAL):**
   - C99 `bool` (`_Bool`) is **1 byte**; .NET P/Invoke defaults `bool` to Win32 `BOOL` (**4 bytes**).
   - In `transcribe_capabilities`, four consecutive `bool` fields (`supports_language_detect`, `supports_translate`, `supports_streaming`, `supports_spec_decode`) pack into offsets 28..31. Using C# `bool` bloats the struct by 12 bytes and corrupts `max_audio_ms`.
   - **Rule:** Declare every C `bool` struct field as `byte` (`0`/`1`) and decorate every C `bool` return value with `[return: MarshalAs(UnmanagedType.I1)]`.

3. **UTF-8 marshaling on .NET Framework 4.8:**
   - .NET 4.8 lacks `Marshal.PtrToStringUTF8` and `UnmanagedType.LPUTF8Str`. `Marshal.PtrToStringAnsi` uses the Windows-1252 ANSI code page and corrupts non-ASCII UTF-8 bytes.
   - **Rule:** Pass and return `IntPtr` for all `const char *` parameters/fields and convert manually via `Encoding.UTF8.GetBytes` (NUL-terminated in `Marshal.AllocHGlobal`, freed in `finally`) and NUL-scanning `Encoding.UTF8.GetString`.

4. **Dynamic backend loading (`GGML_BACKEND_DL`) & backend selection:**
   - The Windows `cpu-vulkan` bundle loads `ggml-cpu-*.dll` and `ggml-vulkan.dll` dynamically. Call `SetDllDirectory(runtimeDir)` before the first P/Invoke, then call `transcribe_init_backends_ex()` **once** at process startup before querying devices or loading models.
   - **Driver isolation:** Setting `allowed_backends = TRANSCRIBE_BACKEND_MASK_CPU` prevents `ggml-vulkan.dll` and the GPU Vulkan ICD from ever loading in CPU-only mode (saving driver memory and avoiding broken-driver crashes on startup). This mask is fixed once per process; changing it later returns `TRANSCRIBE_ERR_BACKEND`.
   - **Pitfall in `transcribe_model_backend(model)`:** Despite header comments mentioning `"vulkan"`, the runtime returns the ggml device name — **`"Vulkan0"`** (and `"CPU"`), NOT lowercase `"vulkan"`. Use `transcribe_device_get_info(transcribe_model_device(model)).kind` (which reliably returns `"vulkan"` / `"cpu"`) or case-insensitive prefix matching.

5. **Threading, compute lock, and GC-pinning of callbacks:**
   - `transcribe_model_*` queries are thread-safe, and `transcribe_session_*` is single-threaded per session.
   - **Known 0.x limitation (`transcribe.h` lines 11–20):** At most **one** compute (`transcribe_run` / `transcribe_run_batch` / active stream) may be in flight across **all** sessions of a loaded model at a time. Serialize all compute behind a model-wide lock (or keep one session per worker process, which fits Murmur's worker design).
   - `transcribe_log_set()` must be called **once** at startup before any model load or worker thread exists. The C# `TranscribeLogCallback` delegate **must** be pinned in a `static` field for the process lifetime so GC cannot collect it while ggml worker threads still emit logs.
   - All returned `const char *` pointers (`transcribe_full_text`, `transcribe_raw_text`, `transcribe_word.text`) are borrowed session-owned pointers invalidated by the next `transcribe_run` / `stream_*` / `session_free`. Copy to managed `string` immediately after each call.

6. **Error codes & truncation/repetition semantics:**
   - `TRANSCRIBE_ERR_OUTPUT_TRUNCATED` (18) and `TRANSCRIBE_ERR_OUTPUT_REPETITION` (19) are **result-bearing** non-OK statuses: partial text remains readable via `transcribe_full_text`, and `transcribe_was_truncated(session)` is `true`.
   - `TRANSCRIBE_ERR_BACKEND` (8) from `transcribe_run` is recoverable in-process (free session & model, reload with `TRANSCRIBE_BACKEND_CPU`, retry).
   - **Cohere v2 repetition guard:** Per `docs/models/cohere-v2.md`, `cohere_v2` intentionally has **no** built-in repetition stop — a looping chunk runs to the 512-token cap and returns `TRANSCRIBE_ERR_OUTPUT_TRUNCATED`. `TranscribeBench.exe` implements a host-side n-gram guard (`>= 3`-gram repeated `>= 4` times consecutively); Murmur's worker should keep this guard and re-split/retry or fall back if triggered.

7. **Model-specific API surfaces:**
   - **Cohere v2 (`cohere-transcribe-2.0`, `cohere-transcribe-2.0-nano`):**
     - Pass `language = "en"` explicitly (leaving `NULL` runs auto `<|unklang|>` mode and does not report detected language).
     - `transcript_style`: `TRANSCRIBE_TRANSCRIPT_STYLE_VERBATIM` (1) or `TRANSCRIBE_TRANSCRIPT_STYLE_CLEAN` (2). Probe via `transcribe_model_supports(model, TRANSCRIBE_FEATURE_TRANSCRIPT_STYLE)`.
     - Word timestamps (`TRANSCRIBE_TIMESTAMPS_AUTO` / `WORD`) run two extra encoder heads (CTC + 10 ms boundary head). Passing `TRANSCRIBE_TIMESTAMPS_NONE` skips both heads and cuts 10 s dictation latency by **8–11%** (`366 → 328 ms` on 2B, `144 → 133 ms` on nano).
     - Internal energy chunker splits audio `> 30 s` into `<= 35 s` pieces. In `TranscribeBench.exe`, we pre-chunk at `<= 35 s` (lowest-energy 100 ms window in the last 5 s) so no single call ever exceeds 35 s.
     - Does **not** support `VOCABULARY` or streaming (`supportsVocabulary=false`, `supportsStreaming=false`).
   - **Parakeet (`parakeet-tdt-0.6b-v2`, `parakeet-unified-en-0.6b`):**
     - Supports `TRANSCRIBE_FEATURE_VOCABULARY` via `run_params.vocabulary` (`const char * const *`) + `n_vocabulary`. Uses an Aho-Corasick token automaton (logit bonus `3.0` on non-blank tokens once a term starts). Matches with the first letter's case flipped; terms containing characters outside the SentencePiece vocabulary (observed: `team@example.com` because `@` is absent) are skipped with a `WARN` log. Offline/batch only (ignored in streaming).
     - **Streaming API (note only — not benchmarked here):** `parakeet-unified-en-0.6b` reports `supportsStreaming=true` (while `parakeet-tdt-0.6b-v2` is offline-only). Streaming uses `transcribe_stream_begin` / `transcribe_stream_feed` / `transcribe_stream_finalize` / `transcribe_stream_reset` on a session, with `transcribe_stream_get_text()` returning UI-stable `committed_text` + `tentative_text`, and `transcribe_parakeet_buffered_stream_ext` (`kind = 0x53424B50`, `'PKBS'`) configuring `(left_ms, chunk_ms, right_ms)` multiples of 80 ms (default `5600 / 1040 / 1040 ms`).

8. **Windows memory & `mmap` semantics:**
   - On **CPU** (default `no_mmap = false`), GGUF weights stay in clean file-backed mapped pages: `PrivateUsage` stays tiny (`55–376 MiB`), while `WorkingSet` holds the resident model (`784–2,546 MiB`). Windows prevents in-place writes/truncation to an mmapped GGUF until `transcribe_model_free()`.
   - On **Vulkan**, weights live in GPU VRAM (`vram_delta`: `531–2,369 MiB`), keeping host `WorkingSet` very small (`207–296 MiB`), while WDDM mirrors GPU allocations in Windows virtual commit (`PrivateUsage`: `851–2,870 MiB`).

---

## 3. Scoring Methodology

Implemented in [tools/spikes/TranscribeCpp/Score.ps1](../tools/spikes/TranscribeCpp/Score.ps1) against [tools/spikes/eval/take1.md](../tools/spikes/eval/take1.md):

1. **Raw normalization (as-is, no digit↔word conversion):**
   - Lowercase; strip thousands commas inside numbers (`16,000 → 16000`); replace separator punctuation (`- / . : @ _`) with spaces (so `sherpa-onnx → sherpa onnx`, `Next.js → next js`, `localhost:3000 → localhost 3000`, `I- I- I → i i i`); strip remaining punctuation except apostrophes (`i'll`); collapse whitespace.
   - Standard Levenshtein word error rate: `(S + D + I) / N_ref × 100%` against both the **Verbatim reference** (`N = 174` words raw) and **Clean reference** (`N = 130` words).
2. **Digit↔word mapped normalization (`NumMap`):**
   - Same rules as above, plus mapping only the 5 spoken numbers from the `take1.md` script to canonical digit form before tokenization:
     - `four thousand [and] ninety[- ]six → 4096`
     - `sixteen thousand → 16000`
     - `sixteen sixty → 1660`
     - `three thousand → 3000`
     - `three hundred → 300`
   - This separates genuine ASR word errors from ITN formatting differences (e.g., Cohere writing `4096` / `16,000` / `1660` / `300` / `3000` against the spelled-out verbatim reference, which drops `N_ref` from 174 to 166).
3. **Term checklist (`/22`):**
   - Exact case-sensitive substring match against the 22 terms in `take1.md`: `Murmur`, `GitHub Actions`, `Claude Code`, `WASAPI`, `MicLevelMeter.cs`, `Parakeet`, `transcribe.cpp`, `Vulkan`, `GTX 1660 Ti`, `Kubernetes`, `kubectl`, `OAuth`, `PostgreSQL`, `Next.js`, `localhost:3000`, `PyTorch`, `requirements.txt`, `4096`, `16,000`, `300 milliseconds`, `Wednesday`, `team@example.com`.

---

## 4. Full Benchmark Results Matrix

- **Chunking:** Parakeet models pre-chunked at `<= 30 s` (`0.00–28.61 s`, `28.61–56.66 s`, `56.66–80.96 s`); Cohere models pre-chunked at `<= 35 s` (`0.00–30.41 s`, `30.41–60.46 s`, `60.46–80.96 s`), split at the lowest-energy 100 ms window in the last 5 s.
- **Short clip:** `1.20–11.20 s` of `take1.wav` (**10.00 s**, complete first spoken sentence).
- **Timings:** Every config ran **1 warmup run** (reported separately) followed by **3 timed warm runs** (mean reported). CPU runs used `threads = 6` (matching 6 physical cores on i5-10400F).
- **Errors / Truncation / Repetition Guard:** `0` errors, `0` truncations, and `RepetitionGuard = False` across **every single run** in the matrix.

### Primary Results Table (`take1.wav`, 80.96 s full clip + 10.00 s short clip)

| Model (Q8_0) | Backend | Style | Vocab | Load ms (cold / warm-proc)¹ | Warmup 81s (ms) | Short 10s warm (ms) | Full 81s warm (ms) | RTF (81s) | Peak Priv / WS / VRAM (MiB)² | Verbatim WER raw / num% | Clean WER raw / num% | Term Hits (/22) |
|---|---|---|---:|---:|---:|---:|---:|---:|---|---:|---:|---:|
| **cohere-transcribe-2.0 (2B)** | **Vulkan** | **clean** | 0 | 2,706 – 3,688 | 2,670 | **366** (328 no-ts)³ | **2,605**⁴ | **0.0322** (31.1×) | 2,744 / 253 / 2,298 | 21.84 / 15.06 | **14.62 / 14.62** | **18/22** |
| cohere-transcribe-2.0 (2B) | Vulkan | verbatim | 0 | 16,266 / 2,861 | 3,778 | 404 | 2,749 | 0.0340 (29.5×) | 2,797 / 246 / 2,363 | **13.79 / 6.63** | 26.15 / 26.15 | **18/22** |
| cohere-transcribe-2.0 (2B) | CPU (6T) | clean | 0 | 309 | 26,044 | 3,147 | 26,872 | 0.3319 (3.0×) | 82 / 2,546 / 0 | 21.84 / 15.06 | **14.62 / 14.62** | **18/22** |
| cohere-transcribe-2.0 (2B) | CPU (6T) | verbatim | 0 | 286 | 27,709 | 3,215 | 27,524 | 0.3400 (2.9×) | 82 / 2,546 / 0 | **13.79 / 6.63** | 26.15 / 26.15 | **18/22** |
| **cohere-transcribe-2.0-nano** | **Vulkan** | **clean** | 0 | 805 / 768 | 1,075 | **144** (133 no-ts)³ | **1,010** | **0.0125** (80.1×) | 1,016 / 215 / 599 | 22.99 / 16.27 | **16.15 / 16.15** | **17/22** |
| cohere-transcribe-2.0-nano | Vulkan | verbatim | 0 | 3,409 / 5,105 | 8,513 | 162 | 1,043 | 0.0129 (77.6×) | 949 / 272 / 531 | 14.94 / 7.83 | 27.69 / 27.69 | 17/22 |
| cohere-transcribe-2.0-nano | CPU (6T) | clean | 0 | 98 | 7,089 | **857** | **6,996** | **0.0864** (11.6×) | 58 / 784 / 0 | 22.99 / 16.27 | **16.15 / 16.15** | 17/22 |
| cohere-transcribe-2.0-nano | CPU (6T) | verbatim | 0 | 99 | 11,148 | 881 | 7,976 | 0.0985 (10.2×) | 55 / 784 / 0 | 14.94 / 7.83 | 27.69 / 27.69 | 17/22 |
| parakeet-tdt-0.6b-v2 | Vulkan | default | 0 | 5,541 / 941 | 1,108⁵ | 181 | 1,031 | 0.0127 (78.5×) | 1,149 / 207 / 703 | 21.84 / 15.06 | 17.69 / 17.69 | 15/22 |
| parakeet-tdt-0.6b-v2 | Vulkan | default | **22** | 943 | 1,147 | unmeasured | 1,118 | 0.0138 (72.4×) | 1,151 / 209 / 703 | 17.82 / 14.46 | 20.77 / 16.92 | 15/22⁶ |
| parakeet-tdt-0.6b-v2 | CPU (6T) | default | 0 | 357 | 10,731 | 1,145 | 9,848 | 0.1216 (8.2×) | 375 / 1,246 / 0 | 18.97 / 15.06 | 21.54 / 17.69 | 14/22 |
| parakeet-unified-en-0.6b | Vulkan | default | 0 | 4,856 / 967 | 1,351 | 191 | 1,235 | 0.0152 (65.6×) | 1,189 / 207 / 748 | 16.09 / 11.45 | 25.38 / 22.31 | 13/22 |
| parakeet-unified-en-0.6b | Vulkan | default | **22** | 967 | 1,227 | unmeasured | 1,211 | 0.0150 (66.8×) | 1,221 / 214 / 773 | 17.24 / 11.45 | 23.85 / 22.31 | **15/22**⁶ |
| parakeet-unified-en-0.6b | CPU (6T) | default | 0 | 310 | 9,743 | 1,110 | 9,467 | 0.1169 (8.6×) | 376 / 1,198 / 0 | 16.09 / 11.45 | 25.38 / 22.31 | 13/22 |

**Footnotes:**
1. **Cold vs warm-process load:** First-ever Vulkan load compiles pipelines and reads uncached GGUF bytes from disk (`3.4–16.3 s`). Subsequent fresh-process spawns reuse the OS page cache and NVIDIA Vulkan shader cache (`0.77–0.97 s` for 0.5–0.7 GB models, `2.7–3.7 s` for 2.35 GB Cohere 2B).
2. **Memory columns:** `Peak Priv` = process `PrivateUsage` (includes WDDM GPU commit shadow on Vulkan); `WS` = `PeakWorkingSetSize` (resident host physical RAM); `VRAM` = `vram_free_before - vram_free_min` via `transcribe_device_get_info()`.
3. **`--timestamps none` bonus:** Measured on the 10.00 s clip on Vulkan (`clean` style): Cohere 2B dropped from **365.8 ms → 327.5 ms** (`-10.5%`), and Cohere Nano dropped from **144.2 ms → 132.5 ms** (`-8.1%`).
4. **Cohere 2B Vulkan transient WDDM stall:** On the first full `clean` run, 3 of 9 chunk encodes experienced ~5.2 s WDDM stalls (`warmMeanMs = 7,807.8 ms`, `min = 2,593.5 ms`, `max = 12,804.5 ms`). A clean recheck (`full_cohere-2b_vulkan_clean_recheck.json`) gave rock-solid **2,604.5 ms** (`min = 2,600.9 ms`, `max = 2,608.5 ms`, `RTF = 0.0322`). Both measurements are noted; watch for WDDM contention on 6 GB GPUs under heavy desktop load.
5. On the very first cold-shader Vulkan run of `parakeet-tdt-0.6b-v2`, warmup was `6,718.5 ms` (`5,982 ms` on chunk 0 for shader compilation); subsequent process warmups were `1,108 ms`.
6. **Parakeet `--vocab` effects (detail below):** `parakeet-unified` improved from **13/22 → 15/22** (`+GitHub Actions`, `+GTX 1660 Ti`; also partially fixed `claude code → claude Code`). `parakeet-v2` stayed **15/22** net (`+GTX 1660 Ti`, `-4096` written as words), while phonetically rescuing `clued code → claude Code` and `mic11meter.cs → micLevelMeter.cs` (both missed exact-case hit only because of lowercase first letter) and regressing `localhost 3000 → localhost:` (dropped `3000`).

---

## 5. Key Findings & Analysis

### 5.1 Accuracy Winner: Cohere Transcribe 2.0 (2B) & Nano Surprise
- **Cohere 2.0 (2B)** dominated every accuracy metric: **6.63%** num-mapped verbatim WER, **14.62%** clean WER, and **18/22** exact technical term hits out-of-the-box with zero custom vocabulary. It only missed 4 terms: `WASAPI` (cased as `Wasapi`), `MicLevelMeter.cs` (`miclevermeter.cs`), `localhost:3000` (`localhost 3000`), and `team@example.com` (`team at example.com`) — all 4 are trivial fixes for Murmur's Phase 1/5 `TextPipeline`!
- **Cohere 2.0 Nano** was the biggest surprise of the spike:
  - **Faster than both Parakeet 0.6B models on BOTH Vulkan (`144 ms` short / `80× RT` full) and CPU (`857 ms` short / `11.6× RT` full)!**
  - **More accurate than both Parakeet models** (`16.15%` clean WER, `7.83%` num-mapped verbatim WER, **17/22** term hits — trailing Cohere 2B by only 1 term, `Merma` vs `Murmur`, plus `Wasabi` vs `Wasapi`).
  - **Tiny footprint:** 528 MB file, ~550–600 MiB VRAM on Vulkan, ~784 MiB Working Set on CPU.
  - **Zero repetition loops** observed on `take1.wav` (both verbatim and clean, both CPU and Vulkan). Still keep the host repetition guard in production because `cohere_v2` has no internal loop breaker.

### 5.2 What Cohere `clean` Mode Actually Cleans (and What It Leaves)
Comparing Cohere 2B `verbatim` vs `clean` on `take1.wav` (`26.15% → 14.62%` clean WER, **-11.5 pp**):
- **Removed cleanly:** Fillers (`um`, `uh`, `you know`) and single-word stutters (`I, I`, `the, the, the`, `and, and, and`).
- **Left intact:** Discourse `like` (`asked it to like check`, `was like 300 milliseconds`), one two-word repeat (`which is, which is`), and explicit self-corrections (`through Sherpa Onyx, but no wait, actually it was transcribe.cpp`; `on Tuesday. Sorry, Wednesday.`).
- **Implication for Murmur:** Cohere `clean` replaces basic filler/stutter stripping, while Murmur's deterministic T1 cue-based self-correction rules and custom vocabulary/ITN pass remain valuable on top.

### 5.3 Parakeet Vocabulary Biasing (`--vocab`) Reality Check
- `parakeet-tdt-0.6b-v2` and `parakeet-unified-en-0.6b` both support `TRANSCRIBE_FEATURE_VOCABULARY` (Aho-Corasick token boosting, bonus `3.0`).
- **Where it helped:** Rescued `clued code → claude Code` and `mic11meter.cs → micLevelMeter.cs` (v2), and `GitHub actions → GitHub Actions`, `GTX sixteen sixty TI → GTX 1660 Ti`, `claude code → claude Code` (unified).
- **Three concrete pitfalls discovered:**
  1. **Flipped-first-letter rule:** `transcribe.cpp` intentionally matches terms with their first letter case-flipped, so if the model opens a word lowercase, the output becomes `claude Code` or `micLevelMeter.cs` — still requiring a post-pass to restore canonical casing.
  2. **Unsupported characters skipped:** `team@example.com` was skipped with `[WARN] parakeet: vocabulary term 'team@example.com' has characters the model cannot write; skipped` because Parakeet's tokenizer has no `@`.
  3. **Punctuation-ending boost trap:** On `parakeet-tdt-0.6b-v2`, boosting `localhost:3000` caused the model to emit `localhost:` and **drop `3000`** (`on localhost: let's ship it`). Murmur should avoid passing colon/punctuation-heavy multi-token strings (`localhost:3000`, emails, numbers) into Parakeet's Aho-Corasick vocab and handle those in the post-pass instead.

### 5.4 CPU vs Vulkan Exact Parity & Performance
- **Bit/text parity:** Cohere 2B and Cohere Nano produced **100% character-identical** transcripts between CPU and Vulkan in both `verbatim` and `clean` modes. `parakeet-unified` was also 100% identical between CPU and Vulkan. `parakeet-v2` differed on one number format (`four thousand and ninety six` on CPU vs `4096` on Vulkan).
- **Speedup on GTX 1660 Ti Vulkan vs i5-10400F 6T CPU (warm, 81 s):**
  - Cohere 2B: **10.3× faster** (`26.9 s → 2.60 s`; short 10 s: `3.15 s → 0.37 s`, `0.33 s` without timestamps)
  - Cohere Nano: **6.9× faster** (`7.00 s → 1.01 s`; short 10 s: `0.86 s → 0.14 s`)
  - Parakeet v2: **9.6× faster** (`9.85 s → 1.03 s`; short 10 s: `1.14 s → 0.18 s`)
  - Parakeet Unified: **7.7× faster** (`9.47 s → 1.23 s`; short 10 s: `1.11 s → 0.19 s`)

---

## 6. Raw Transcripts (`take1.wav`, 80.96 s)

### 6.1 `cohere-transcribe-2.0` (2B) Q8_0 — `clean` (Vulkan & CPU identical)
> Okay, so I was looking at the Murmur repo this morning and the build was failing on GitHub Actions. So I opened Claude Code and asked it to like check the Wasapi capture code in miclevermeter.cs. It turns out that the buffer size was wrong. It was set to 4096 instead of 16,000 samples. Then I tried running Parakeet through Sherpa Onyx, but no wait, actually it was transcribe.cpp with the Vulkan backend on my GTX 1660 Ti. The latency was like 300 milliseconds, which is, which is pretty good. Next we need to deploy the API to Kubernetes, so I'll run the kubectl apply, then hook up OAuth with PostgreSQL. And Next.js on localhost 3000. Let's ship it on Tuesday. Sorry, Wednesday. And send the changelog to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt.

### 6.2 `cohere-transcribe-2.0` (2B) Q8_0 — `verbatim` (Vulkan & CPU identical)
> Okay, so, um, I, I was looking at the Murmur repo this morning and, uh, the build was failing on GitHub Actions. So I opened Claude Code and asked it to like check the Wasapi capture code in miclevermeter.cs. It turns out that the, the, the buffer size was wrong. You know, it was set to 4096 instead of, uh, 16,000 samples. Then I, I tried running Parakeet through Sherpa Onyx, but no wait, actually it was transcribe.cpp with the Vulkan backend on my GTX 1660 Ti. Um, the latency was like 300 milliseconds, which is, which is pretty good. Next we need to, uh, deploy the API to Kubernetes, so I'll run the kubectl apply, then hook up OAuth with PostgreSQL. And, um, Next.js on localhost 3000. Let's ship it on Tuesday. Sorry, Wednesday. And, and, and send the changelog to the team at example.com. Oh, and, uh, remind me to update the PyTorch version in requirements.txt.

### 6.3 `cohere-transcribe-2.0-nano` Q8_0 — `clean` (Vulkan & CPU identical)
> Okay, so I was looking at the Merma repo this morning and the build was failing on GitHub Actions. So I opened Claude Code and asked it to like check the Wasabi capture code in miclevermeter.cs. It turns out that the buffer size was wrong. It was set to 4096 instead of 16,000 samples. Then I tried running Parakeet through Sherpa Onyx, but no wait, actually it was transcribe.cpp with the Vulkan backend on my GTX 1660 Ti. The latency was like 300 milliseconds, which is, which is pretty good. Next we need to deploy the API to Kubernetes, so I'll run the kubectl apply, then hook up OAuth with PostgreSQL. And Next.js on localhost 3000. Let's ship it on Tuesday. Sorry, Wednesday. And send the changelog to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt.

### 6.4 `cohere-transcribe-2.0-nano` Q8_0 — `verbatim` (Vulkan & CPU identical)
> Okay, so, um, I, I was looking at the Merma repo this morning and, uh, the build was failing on GitHub Actions. So I opened Claude Code and asked it to like check the Wasabi capture code in miclevermeter.cs. It turns out that the, the, the buffer size was wrong. You know, it was set to 4096 instead of, uh, 16,000 samples. Then I, I tried running Parakeet through Sherpa Onyx, but no wait, actually it was transcribe.cpp with the Vulkan backend on my GTX 1660 Ti. Um, the latency was like 300 milliseconds, which is, which is pretty good. Next we need to, uh, deploy the API to Kubernetes. So I'll run the kubectl apply, then hook up OAuth with PostgreSQL. And, um, Next.js on localhost 3000. Let's ship it on Tuesday. Sorry, Wednesday. And, and, and send the changelog to the team at example.com. Oh, and, uh, remind me to update the PyTorch version in requirements.txt.

### 6.5 `parakeet-tdt-0.6b-v2` Q8_0 — Vulkan (no vocab)
> Okay, so I was looking at the murmur repo this morning and the build was failing on GitHub Actions. So I opened clued code and asked it to like check the Wasapi capture code in mic11meter.cs. It turns out that the the the buffer size was wrong. You know, it was set to 4096 instead of uh 16,000 samples. Then I tried running Parakeet through Sherpa Onyx, but no way. Actually, it was transcribe.cpp with the Vulkan backend on my GTX 1660 TI. The latency was like 300 milliseconds, which is pretty good. Next, we need to deploy the API to Kubernetes. So I'll run the kubectl apply. Then hook up OAuth with PostgreSQL and Next.js on localhost 3000. Let's ship it on Tuesday, sorry, Wednesday, and send the changelog to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt.

### 6.6 `parakeet-tdt-0.6b-v2` Q8_0 — Vulkan (`--vocab vocab.txt`, 22 terms; `team@example.com` skipped)
> Okay, so I was looking at the murmur repo this morning and the build was failing on GitHub Actions. So I opened claude Code and asked it to like check the Wasapi capture code in micLevelMeter.cs. It turns out that the the the buffer size was wrong. You know, it was set to four thousand and ninety six instead of uh 16,000 samples. Then I tried running Parakeet through Sherpa Onyx, but no way. Actually, it was transcribe.cpp with the Vulkan backend on my GTX 1660 Ti. The latency was like 300 milliseconds, which is pretty good. Next. We need to deploy the API to Kubernetes. So I'll run the kubectl apply. Then hook up OAuth with PostgreSQL and Next.js on localhost: let's ship it on Tuesday, sorry, Wednesday, and send the changelog to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt.

### 6.7 `parakeet-tdt-0.6b-v2` Q8_0 — CPU (6 threads, no vocab)
> Okay, so I was looking at the murmur repo this morning and the build was failing on GitHub Actions. So I opened clued code and asked it to like check the Wasapi capture code in mic11meter.cs. It turns out that the the the buffer size was wrong. You know, it was set to four thousand and ninety six instead of uh 16,000 samples. Then I tried running Parakeet through Sherpa Onyx, but no way. Actually, it was transcribe.cpp with the Vulkan backend on my GTX 1660 TI. The latency was like 300 milliseconds, which is pretty good. Next, we need to deploy the API to Kubernetes. So I'll run the kubectl apply. Then hook up OAuth with PostgreSQL and Next.js on localhost 3000. Let's ship it on Tuesday, sorry, Wednesday, and send the changelog to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt.

### 6.8 `parakeet-unified-en-0.6b` Q8_0 — Vulkan & CPU (6 threads, no vocab; identical)
> Okay, so um I was looking at the Murmur repo this morning and uh the build was failing on GitHub actions. So I opened claude code and asked it to like check the Wasapi capture code in myclevimeter.cs. It turns out that the the buffer size was wrong. You know it was set to 4096 instead of uh sixteen thousand samples. Then I tried running parakeet through Sherpa Onyx but no wait actually it was transcribe.cpp with the Vulkan backend on my GTX sixteen sixty TI Um the latency was like 300 milliseconds which is which is pretty good next we need to uh deploy the API to Kubernetes so I'll run the kubectl apply Then hook up OAuth with PostgreSQL and Next.js on localhost 3000. Let's ship it on Tuesday, sorry, Wednesday, and send the change log to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt

### 6.9 `parakeet-unified-en-0.6b` Q8_0 — Vulkan (`--vocab vocab.txt`, 22 terms; `team@example.com` skipped)
> Okay, so um I was looking at the Murmur repo this morning and uh the build was failing on GitHub Actions. So I opened claude Code and asked it to like check the Wasapi capture code in myclevimeter.cs it turns out that the the buffer size was wrong. You know it was set to 4096 instead of uh sixteen thousand samples. Then I tried running parakeet through Sherpa Onyx but no wait actually it was transcribe.cpp with the Vulkan backend on my GTX 1660 Ti Um the latency was like 300 milliseconds which is which is pretty good next we need to uh deploy the API to Kubernetes so I'll run the kubectl apply Then hook up OAuth with PostgreSQL and Next.js on localhost 3000. Let's ship it on Tuesday, sorry, Wednesday, and send the change log to the team at example.com. Oh, and remind me to update the PyTorch version in requirements.txt

---

## 7. Recommendation

### 7.1 Runtime Decision: Adopt `transcribe.cpp` v0.6.0 (Vulkan default + CPU fallback)
`transcribe.cpp` v0.6.0 (17.2 MiB native Windows `cpu-vulkan` bundle, MIT license, clean C API with runtime ABI self-check) works seamlessly from C# 5 / .NET Framework 4.8 x64 and unlocks the Cohere Transcribe 2.0 family, which outperforms Parakeet on both accuracy and CPU/GPU speed on this machine.

### 7.2 Default Model & Backend for This Machine (i5-10400F / 16 GB RAM / GTX 1660 Ti 6 GB)
- **Default for dictation (and local fallback):** **`cohere-transcribe-2.0-Q8_0`** on **Vulkan**, `language = "en"`, `transcript_style = clean` (when verbatim toggle is off), `timestamps = none` for dictation (`word` for meetings).
  - **Why:** Best clean WER (`14.62%`), best verbatim WER (`6.63%` num-mapped), highest technical term accuracy (`18/22` before any vocabulary rules), **328 ms** warm latency on a 10 s dictation clip (366 ms with word timestamps), only **253 MiB** host Working Set, **2.30 GiB** VRAM (easily fits 6 GB card with > 3 GB headroom), Apache-2.0 license.
- **Fast / lightweight alternative (and CPU-only default):** **`cohere-transcribe-2.0-nano-Q8_0`** (`style = clean`).
  - **Why:** **133–144 ms** warm latency on 10 s Vulkan (`857 ms` on 6-core CPU!), **16.15%** clean WER, **17/22** term hits, only **528 MB** download, **~550 MiB** VRAM or **784 MiB** CPU Working Set. On machines without a discrete GPU (or when VRAM is busy, e.g., gaming/3D work), Nano beats both Parakeet 0.6B models on speed *and* accuracy while keeping host memory low.
- **Keep `parakeet-unified-en-0.6b-Q8_0` as an optional catalog model** specifically for users who want live incremental streaming dictation or native Aho-Corasick vocabulary boosting for domain jargon (paired with Murmur's post-pass to fix first-letter casing and skipping punctuation-heavy tokens).

### 7.3 Hardware-Aware Model Recommender Design (What to Probe & Store)
Store a per-machine recommendation profile (e.g., `%LOCALAPPDATA%\Murmur\hw-profile.json`) containing:
1. **Probed hardware facts:**
   - `gpuVendor`, `gpuName`, `dxgiDedicatedVramBytes` (from DXGI `IDXGIAdapter1`, never WMI `AdapterRAM`), `vulkanDeviceUuid`, `vulkanDeviceId`, `vulkanAvailable` (probed in a short-lived child process with `TRANSCRIBE_BACKENDS=cpu,vulkan` so a broken driver cannot crash the tray app), `vulkanValidated` (passed a 5 s clip sanity check — catches Intel Arc regressions).
   - `cpuName`, `physicalCores`, `avx2Supported`, `totalRamBytes`, `availableRamBytesAtProbe`, `onAcPower`.
2. **Stored calibration anchors (from a one-time 5 s on-device micro-benchmark):**
   - `calibratedModelId`, `calibratedBackend`, `shortClip5sWarmMs`, `loadMs`, `vramUsedMiB`, `workerWorkingSetMiB`, `fallbackReason` (if Vulkan failed or stalled > 3× expected), `driverVersion`, `probedAtUtc`.
3. **Selection tiers:**
   - **Discrete GPU with >= 4.0 GB free VRAM (Vulkan validated):** `cohere-transcribe-2.0-Q8_0` on **Vulkan** (`clean` style; `timestamps=none` for dictation). Fall back to `cohere-transcribe-2.0-nano-Q8_0` if VRAM headroom < 3.0 GB (e.g., GPU already loaded by a game/LLM) or if WDDM stalls recur.
   - **iGPU / Discrete GPU with 1.5–3.9 GB VRAM (Vulkan validated):** `cohere-transcribe-2.0-nano-Q8_0` on **Vulkan**.
   - **CPU-only (>= 6 cores / AVX2, >= 8 GB RAM) or Vulkan validation failed:** `cohere-transcribe-2.0-nano-Q8_0` on **CPU** (`threads = min(physicalCores, 6)`, `857 ms` on 10 s clip, `784 MiB` WS).
   - **Low-end CPU / < 8 GB RAM / battery-saver mode:** `cohere-transcribe-2.0-nano-Q4_K_M` (335 MB, unmeasured here — see Section 8) on **CPU**.
   - **Operational rules (all tiers):** Run `transcribe.cpp` in a separate `--asr-worker` process killed after idle timeout; always segment audio (`<= 30 s` Parakeet, `<= 35 s` Cohere energy-split); enforce host-side repetition guard on Cohere; check available RAM before loading so system RAM stays well below 90%.

---

## 8. Unmeasured Items (Out of Scope for Spike 1b)

- **`parakeet-unified-en-0.6b` buffered streaming mode** (`transcribe_stream_*` latency, revision flicker, and WER on `take1.wav`).
- **Smaller quantizations** (`Q4_K_M`, `Q5_K_M`, `Q6_K`) of Cohere 2B / Nano and Parakeet (only `Q8_0` was benchmarked here).
- **Short-utterance latency with `--vocab` enabled** on Parakeet (full 81 s with `--vocab` was measured; overhead was negligible: +87 ms on v2, -23 ms on unified).
- **Combined WER after Murmur's Phase 1 `TextPipeline`** (vocabulary post-pass + T1 self-correction rules on top of Cohere `clean`).
- **Non-NVIDIA Vulkan GPUs** (AMD Radeon, Intel Arc / UHD iGPUs) and battery-power throttling.
- **Long multi-minute meeting soak** (30–60 min incremental chunking memory stability).
- **Direct A/B against sherpa-onnx Parakeet v2 int8** (being measured separately in Spike 1a / `docs/LOCAL-ASR-SPIKE.md`).
