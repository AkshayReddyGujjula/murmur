# Local ASR spike (Phase 0, spike 1)

Date: 2026-12-10. Branch `murmur-0.2`. The code is throwaway, under `tools/spikes/LocalAsr/`.

**Result: it works.** A C# 5 / .NET Framework 4.8 x64 exe, built with the framework `csc.exe`, runs NVIDIA Parakeet TDT 0.6B v2 int8 offline through the sherpa-onnx C API.

- A 10 s clip decodes in 0.79 to 0.90 s warm (target < 1.5 s).
- Clean read speech has a WER under 0.5%.
- Each process peaks at about 1.0 GB private bytes when decoding in segments of 20 s or less.
- Decoding long audio as one clip is **unsafe**: memory grows with clip length, and a 5 minute clip went past 4.5 GB.

## Machine

- CPU: Intel i5-10400F (6 cores, 12 threads).
- GPU: NVIDIA GTX 1660 Ti, 4 GB (not used; CPU only).
- RAM: 16 GB, about 63 to 75% used by other software during the runs.
- OS: Windows 11 Home 10.0.26300.

Other load (the running Murmur.exe, claude.exe and the IDE) was not controlled, so timing noise between runs is about ±15%.

## What was downloaded

Everything was downloaded to `D:\murmur-dev\`.

| Item | Source | Size | SHA-256 |
|---|---|---|---|
| sherpa-onnx **v2.0.4** (2026-12-09, git `4d40f91e`), `sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts.tar.bz2` | https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts.tar.bz2 | 32,427,158 B | `156c0bc9d11c2e487988af145b1884e52b407930e4fbe5f0ff16fb65c7a639a8` (matches the GitHub asset digest) |
| Parakeet TDT 0.6B v2 int8, `sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2` (model licence CC BY 4.0) | https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2 | 482,440,461 B | `6fc4426b54aa549a0019b8a75b8dea59164e71790a37ac56a045ad57f915f714` (matches) |
| `silero_vad.onnx` | https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx | 643,854 B | `9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6` (matches) |
| LibriSpeech test-clean (CC BY 4.0) | https://www.openslr.org/resources/12/test-clean.tar.gz | 346,663,984 B | `39fde525e59672dc6d1551919b1478f724438a95aa55f874b576be21967e6c23` (MD5 `32fa31d2…` matches OpenSLR) |
| AMI Meeting Corpus IHM test shard 0 (CC BY 4.0) | https://huggingface.co/api/datasets/edinburghcstr/ami/parquet/ihm/test/0.parquet | 241,989,739 B | `d95920dccc6924c15215239461bf5d1152fe07c9c61add073bd12da26dd602e0` |

### Runtime files used

The runtime files used are in `lib/`. `bin/` holds duplicate copies.

| File | Size |
|---|---|
| `sherpa-onnx-c-api.dll` | 5,258,240 B |
| `onnxruntime.dll` | 17,799,168 B |
| `onnxruntime_providers_shared.dll` | 104,960 B |

That is **about 23 MB** to ship. The `MT` build links the CRT statically, so no VC++ redistributable is needed. The `cxx-api` DLL is not needed.

### Extracted model files

| File | Size | SHA-256 |
|---|---|---|
| `encoder.int8.onnx` | 652,282,309 B | `92a10bd9…557ca8b` |
| `decoder.int8.onnx` | 7,257,753 B | `4d097bae…20f41` |
| `joiner.int8.onnx` | 1,739,080 B | `77a29f3e…f428` |
| `tokens.txt` | 9,384 B | `ec182b70…d497d` |

Total: **about 661 MB on disk**.

### GPU builds (noted, not downloaded)

v2.0.4 ships these CUDA builds:

| Archive | Size | SHA-256 |
|---|---|---|
| `sherpa-onnx-v2.0.4-cuda-12.x-cudnn-9.x-onnxruntime1.28.2-win-x64-cuda.tar.bz2` | 607 MB | `86a80e72…42e3` |
| `…cuda-13.x-cudnn-9.x…` | 490 MB | `7d8fb59c…187a` |

Both also need the user's CUDA and cuDNN install, so they are not a realistic download for most users.

There is **no DirectML build** in the v2.0.4 assets. I only checked v2.0.4 and the 4 newest releases, because the GitHub API rate limit stopped a wider search. DirectML would need a custom sherpa-onnx build. **Unmeasured:** GPU speed.

## Test audio

The audio is in `D:\murmur-dev\audio\` (16 kHz mono PCM16). `tools/spikes/LocalAsr/prepare_audio.py` rebuilds it, and selection is deterministic.

| List | Contents |
|---|---|
| `short.tsv` | 10 LibriSpeech test-clean utterances (10 speakers, 5 to 23 s), 4 AMI IHM spontaneous utterances with fillers (6 to 14 s), and the bundled `test_wavs/0.wav` (no reference, so no WER). |
| `long.tsv` | `libri_10s` (one 10.0 s utterance), `libri_60s` (66 s, 4 consecutive utterances from one chapter), `libri_5min` (304.6 s, 28 utterances). Gaps between utterances are 0.6 s of silence. |
| `user.tsv` | `user/take1.wav`, a real 81 s user recording of fast, disfluent, technical speech. It is listed twice, once with each reference from `tools/spikes/eval/take1.md` (verbatim and clean). |

Caveat: the AMI references have their own quirks ("SOMEONE S", "WHATE", "GO" for "got"), so the AMI WER is partly reference noise.

## Harness

- **Build:** `powershell -File tools/spikes/LocalAsr/build.ps1`. It uses the same csc flags as `scripts/build.mjs` and writes `build/spikes/LocalAsr/LocalAsrBench.exe`.
- **Run:**

  ```
  LocalAsrBench.exe --runtime <sherpa lib dir> --model-dir <dir> --model-type nemo_transducer|transducer|whisper|moonshine|nemo_ctc|sense_voice|paraformer --wavs <list.tsv> [--threads N] [--provider cpu|cuda|directml] [--mode whole|vad|fixed] [--vad silero_vad.onnx] [--window-sec 20] [--max-speech-sec 20] [--out results.tsv] [--label x]
  ```

- **Full matrix:** `bash tools/spikes/LocalAsr/run_matrix.sh`. Per-run logs and `results.tsv` go to `D:\murmur-dev\results\`.
- **Model files:** found by name stem, preferring `*int8*`, so other sherpa-onnx models only need `--model-type`. Only `nemo_transducer` has been exercised.
- **Each file reports:** hypothesis, wall time, RTF, WER (normalised word Levenshtein: lowercase, punctuation becomes a space, inner apostrophes kept), and peak private bytes and working set during that decode (20 ms polling).
- **Each run reports:** model load time, and memory after load, after `Destroy`, and the whole-process peaks (`GetProcessMemoryInfo`).

### Hard guards

These were added after two whole-clip runs blew the RAM budget. The caps can only be lowered:

- No decode call takes more than **20 s** of audio. `whole` mode marks longer files `REFUSED`, and `vad` and `fixed` split them.
- Every segment gets its own stream, which is destroyed straight away.
- A sampler thread calls `Environment.FailFast` if the process's private bytes exceed **2500 MB**. This was tested: with the limit at 800 MB the process aborted at 829 MB.
- `run_matrix.sh` will not start a run when system RAM use is 85% or higher.

## Struct layout notes and pitfalls

- **Source:** the field order is copied from v2.0.4 `c-api.h` and cross-checked against sherpa-onnx's own `scripts/dotnet/*.cs` at tag v2.0.4.
- **Strings:** all `const char*` fields are `IntPtr`s to UTF-8 buffers allocated with `AllocHGlobal`. They stay alive until the recognizer is destroyed. A NULL pointer gives the native default (`SHERPA_ONNX_OR`), so a zeroed struct plus the fields you need is enough.
- **Size checks:** `Marshal.SizeOf` matches a hand-computed x64 C layout.

  | Struct | Size |
  |---|---|
  | `SherpaOnnxOfflineRecognizerConfig` | 640 B (`model_config` @8, `lm_config` @528, `decoding_method` @544, `hr` @600, `ctc_fst_decoder_config` @624) |
  | `SherpaOnnxOfflineModelConfig` | 520 B (`tokens` @96, `num_threads` @104, `provider` @112, `model_type` @120, `moonshine` @176, `funasr_nano` @312, `qwen3_asr` @408, `kaldi` @512) |
  | `SherpaOnnxVadModelConfig` | 88 B |
  | `SherpaOnnxSpeechSegment` | 24 B |

- **Pitfall 1, layout churn:** v2.0.x appended several model configs (`funasr_nano`, `qwen3_asr`, `cohere_transcribe`, `w2v_bert_ctc`, `kaldi`) **in the middle of the struct chain**. One missing or extra field shifts every later offset with no error, and the native side then reads garbage. The production worker must pin the DLL version (SHA-256) and run a size self-test on every sherpa-onnx upgrade.
- **Pitfall 2, reading results:** `SherpaOnnxOfflineRecognizerResult` is only read through its first field (`text`). Do not marshal the whole struct, because it grows between versions. `SherpaOnnxGetOfflineStreamResultAsJson` is the stable alternative.
- **Pitfall 3, DLL loading:** the harness calls `LoadLibraryW` on the full paths of `onnxruntime.dll` and then `sherpa-onnx-c-api.dll` before the first P/Invoke. `DllImport` then binds to those modules whatever `PATH` or the current directory says. A stray `onnxruntime.dll` elsewhere on `PATH` (for example from another app) can otherwise be picked up.
- **Pitfall 4, VAD state:** call `SherpaOnnxVoiceActivityDetectorReset` before reusing a VAD for a new file, and call `Flush` at the end of a file. On x64 everything is Cdecl, which is the only convention there.

## Results (Parakeet v2 int8, CPU)

### Short utterances (whole-clip, ≤ 20 s each, warm)

14 files have references. The 22.6 s LibriSpeech file was refused by the 20 s cap; its pre-guard measurement was 0 errors in 49 words, at 1.24 GB peak.

| Threads | Audio | Decode | Aggregate RTF | WER (all) | Peak private / WS | Load |
|---|---|---|---|---|---|---|
| 2 | 131.0 s | 15.02 s | 0.115 | 4.79% (15/313) | 969 / 955 MB | 7.12 s |
| 4 | 131.0 s | 10.87 s | **0.083** | 4.79% | 970 / 955 MB | 6.87 s |
| 6 | 131.0 s | 12.31 s | 0.094 | 4.79% | 971 / 957 MB | 7.46 s |

By source:

- **LibriSpeech:** 1 error in 236 words (**0.4%**).
- **AMI spontaneous:** 14 errors in 77 words (**18%**). Part of this is reference noise, and part is fillers the model drops ("um", "uh").
- **10 s clips:** decode in 0.79 to 0.90 s warm, which **passes** the < 1.5 s target.

### Long audio (66 s and 305 s; 10 s shown for reference)

**Whole-clip (no longer allowed):**

| Clip | Decode | RTF | WER | Peak private | Peak WS |
|---|---|---|---|---|---|
| 10 s | 0.83 s | 0.083 | 0% | 966 MB | 907 MB |
| 66 s | 6.9 s | 0.10 | 3.9% | **1,774 MB** | 1,604 MB |
| 305 s (5 min) | — | — | — | — | **4.5 to 4.7 GB** |

The 5 minute decode never finished. It reached 4.5 to 4.7 GB working set and system RAM 94 to 97%, and the orchestrator watchdog killed it twice. This was **observed and deliberately not re-measured**. Memory grows faster than linearly with clip length, which fits the encoder's full self-attention.

**Segmented, 4 threads** (the 6-thread runs gave the same WER, with RTF 0.08 to 0.11):

| Clip | Mode | Segments | Decode | RTF | WER | Peak private |
|---|---|---|---|---|---|---|
| 10 s | VAD | 2 | 0.89 s | 0.089 | 0% | 840 MB |
| 10 s | fixed 20 s | 1 | 0.85 s | 0.085 | 0% | 966 MB |
| 66 s | VAD | 9 | 5.48 s | 0.083 | 3.4% | 987 MB |
| 66 s | fixed 20 s | 4 | 5.40 s | 0.082 | 5.1% | 1,242 MB |
| 305 s | VAD | 41 | 26.3 s | 0.086 | 3.1% | 1,018 MB |
| 305 s | fixed 20 s | 16 | 27.9 s | 0.092 | 2.9% | 1,272 MB |

**Whole-clip vs segmented on the 66 s clip:**

- Whole: 3.9% WER at 1.77 GB.
- VAD: 3.4% at 0.99 GB.
- Fixed: 5.1% at 1.24 GB. Blind cuts split words.

Segmenting costs no speed and keeps peak memory flat whatever the length. On the 66 s clip, VAD segments were slightly more accurate than whole-clip. On the 5 minute clip, VAD (3.1%) and fixed windows (2.9%) were within noise of each other.

### User take (81 s, fast, disfluent, technical; segmented only)

| Mode | Threads | Segments | Decode | RTF | Verbatim WER | Clean WER (raw output, no TextPipeline) | Terms exact | Peak private |
|---|---|---|---|---|---|---|---|---|
| VAD | 4 | 14 | 7.2 s | 0.089 | 14.4% (25/174) | 42.0% (55/131) | **9/22** | 859 to 999 MB |
| VAD | 6 | 14 | 7.0 s | 0.087 | 14.4% | 42.0% | 9/22 | 861 to 986 MB |
| fixed 20 s | 4 | 5 | 10.2 s | 0.127 | **11.5%** (20/174) | **35.9%** (47/131) | **10/22** | 1,251 MB |
| fixed 20 s | 6 | 5 | 6.1 s | 0.076 | 11.5% | 35.9% | 10/22 | 1,252 MB |

The clean WER is high mostly because the raw output keeps the fillers and repetitions ("um", "the the the", "and and and") and spells out numbers. This is expected before the Phase 1 TextPipeline and the Phase 5 number formatting.

**Term hits:**

- **Both modes:** Murmur, GitHub Actions, Parakeet, Kubernetes, kubectl, PostgreSQL, PyTorch, Wednesday.
- **VAD only:** transcribe.cpp.
- **Fixed only:** Vulkan, OAuth.

**Always missed:**

- Claude Code → "clued code"
- WASAPI → "Wasapi"
- MicLevelMeter.cs → "miclemeter dot cs"
- GTX 1660 Ti → "GTX16" with VAD, "GTX sixteen sixty TI" with fixed
- Next.js → "next.js"
- localhost:3000 → "localhost 3000"
- requirements.txt → ".txc" / ".tx"
- the number terms 4096, 16,000 and 300 milliseconds (spelled out)
- team@example.com → "team at example.com"

Most misses are casing, formatting or vocabulary, which the TextPipeline vocabulary and replacement rules target. "sherpa onnx" became "Sharper Onyx" or "Sherpa Onyx". This is a strong case for hotwords and vocabulary.

**VAD finding:** VAD segments clipped speech at the edges. For example, "GTX sixteen sixty Ti" became "GTX16", and "OAuth" became "all". In both cases a segment boundary fell inside fast speech. sherpa's Silero segments carry no padding, and `min_silence_duration` (0.5 s) is short enough to cut fast talkers.

### Thread count

- 2 threads is clearly slower (RTF 0.115).
- 4 threads was best or tied in most runs.
- 6 threads was no better, and sometimes worse (for example RTF 0.104 vs 0.086 on long VAD). The other load on the machine competes for the 6 physical cores.

### Load time and memory lifetime

- **Load time:** 2.7 to 11 s for the 652 MB encoder, mostly 6.5 to 8 s. The variance follows the OS file cache and disk; cold and warm cache were not controlled.
- **Private bytes after load:** 692 to 695 MB, every run.
- **Peak during decode:** about 0.84 to 1.0 GB with VAD segments, about 1.25 to 1.27 GB with 20 s windows.
- **After `SherpaOnnxDestroyOfflineRecognizer`, same process:** private bytes drop to 31 to 74 MB. The native allocator does return the model memory.
- **After the worker exits:** the process's memory is gone by definition. The worker-exit drop was not measured separately at system level (**unmeasured**).

## Recommendations for the Phase 5 worker

1. **Keep the separate `--asr-worker` process.** It costs about 0.7 GB resident with the model loaded and up to 1.0 to 1.3 GB while decoding. Kill it after the idle timeout. `Destroy` already frees most memory in-process, but killing the process is the guaranteed path.
2. **Never decode more than about 20 s in one call.** Segment every take. Enforce a hard per-call cap and a private-bytes self-abort in the worker itself, as this harness does.
3. **Use VAD to choose cut points, not to cut out speech.** Run Silero over the take, then cut at the middle of silences so each chunk is 15 s or less and preferably 8 to 15 s. Feed the **original audio between cut points** with about 0.25 to 0.3 s of overlap or padding, instead of the bare VAD segments. Fall back to a hard cut at 20 s if there is no silence. This combines VAD's lower memory and WER with fixed mode's lack of edge clipping. It needs a re-measurement on the user take.
4. **Use 4 threads by default** on a 6-core CPU, or about cores minus 2. Consider 2 threads for meetings, so the recorder and UI stay responsive.
5. **Ship the pinned runtime and model:**
   - sherpa-onnx v2.0.4 `win-x64-shared-MT-Release-no-tts`: 3 DLLs, about 23 MB, no VC++ redistributable.
   - The Parakeet v2 int8 files: about 661 MB.
   - SHA-256 for each file is listed above.
6. **Check the native layout at startup** with a struct-size self-test against the pinned version, and refuse to run on a mismatch.
7. **Accept about 7 s of model load** as the cold-start cost. For Auto mode or take rescue, start the worker when recording starts, not when it stops, so loading overlaps the user speaking.
8. **Add a vocabulary/hotwords path for technical dictation.** Parakeet transducers support sherpa hotwords via `modified_beam_search` (not tested here), and the Phase 1 TextPipeline vocabulary also helps. Number formatting (ITN) is needed for "four thousand and ninety six" → 4096.

### Unmeasured or open

- GPU (CUDA or DirectML) speed.
- `modified_beam_search` and hotwords.
- Memory at system level after the worker exits.
- Cold-cache vs warm-cache load time.
- Silence-midpoint cutting with padding (recommendation 3).
- Whisper or Moonshine through the same harness (the flags exist but are untested).
