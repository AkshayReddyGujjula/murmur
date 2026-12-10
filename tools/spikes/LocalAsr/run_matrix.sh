#!/usr/bin/env bash
# Throwaway Phase 0 spike: runs the Parakeet v2 int8 matrix used in docs/LOCAL-ASR-SPIKE.md.
# One recognizer per process; refuses to start a run when system RAM use is >= 85%.
# Long audio is NEVER decoded whole (a 5 min clip pushed one process past 4.5 GB); the
# harness itself also refuses > 20 s per decode call and aborts above 2500 MB private.
set -u
DEV=${DEV:-D:/murmur-dev}
BENCH=${BENCH:-$(dirname "$0")/../../../build/spikes/LocalAsr/LocalAsrBench.exe}
RUNTIME="$DEV/runtime/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts/lib"
MODEL="$DEV/models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8"
OUT="$DEV/results"; mkdir -p "$OUT"
export TEMP="$DEV/tmp" TMP="$DEV/tmp"
ram() { powershell -NoProfile -Command '$o=Get-CimInstance Win32_OperatingSystem; [int]((1-$o.FreePhysicalMemory/$o.TotalVisibleMemorySize)*100)'; }
run() { # label list extra-args...
  local label=$1 list=$2; shift 2
  local used; used=$(ram | tr -d '\r')
  echo "== $label (RAM ${used}%)"
  if [ "$used" -ge 85 ]; then echo "skip: RAM too high"; return; fi
  "$BENCH" --runtime "$RUNTIME" --model-dir "$MODEL" --model-type nemo_transducer \
    --wavs "$DEV/audio/lists/$list" --label "$label" --out "$OUT/results.tsv" "$@" > "$OUT/$label.log" 2>&1
  echo "exit $?"
  grep -A1 '^SUMMARY' "$OUT/$label.log"; grep '^model load\|^after destroy\|^process peak\|REFUSED\|ABORT' "$OUT/$label.log"
}
for t in ${THREADS:-2 4 6}; do run "short-t$t" short.tsv --threads $t; done
for t in ${LONG_THREADS:-4 6}; do
  run "long-vad-t$t" long.tsv --threads $t --mode vad --vad "$DEV/models/silero_vad.onnx"
  run "long-fixed20-t$t" long.tsv --threads $t --mode fixed --window-sec 20
done
for t in ${USER_THREADS:-4 6}; do
  run "user-vad-t$t" user.tsv --threads $t --mode vad --vad "$DEV/models/silero_vad.onnx"
  run "user-fixed20-t$t" user.tsv --threads $t --mode fixed --window-sec 20
done
