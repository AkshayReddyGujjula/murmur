"""Throwaway Phase 0 spike: build the local-ASR benchmark audio set (16 kHz mono PCM16 WAV + TSV lists).

Usage (venv with soundfile, numpy, pyarrow):
  python -I prepare_audio.py <LibriSpeech/test-clean dir> <ami ihm test parquet> <out dir>

Writes into <out dir>:
  libri/*.wav + lists/libri10.tsv    10 test-clean utterances from 10 speakers (5-35 s)
  long/libri_10s.wav, libri_60s.wav, libri_5min.wav + lists/long.tsv
                                     consecutive utterances of one chapter joined with 0.6 s silence
  ami/*.wav + lists/ami.tsv          spontaneous meeting speech (AMI IHM test), 6 utterances with fillers
Selection is deterministic (sorted ids), so reruns produce identical files.
"""
import io
import sys
from pathlib import Path

import numpy as np
import pyarrow.parquet as pq
import soundfile as sf

RATE = 16000
GAP = np.zeros(int(0.6 * RATE), dtype=np.float32)


def write(path, audio):
    path.parent.mkdir(parents=True, exist_ok=True)
    sf.write(str(path), audio, RATE, subtype="PCM_16")


def libri_utterances(root):
    """Yield (utt_id, speaker, chapter, flac_path, text) for every utterance, sorted."""
    rows = []
    for trans in sorted(root.glob("*/*/*.trans.txt")):
        for line in trans.read_text(encoding="utf-8").splitlines():
            utt, text = line.split(" ", 1)
            spk, chap, _ = utt.split("-")
            rows.append((utt, spk, chap, trans.parent / (utt + ".flac"), text))
    return rows


def load(path):
    audio, rate = sf.read(str(path), dtype="float32")
    assert rate == RATE and audio.ndim == 1, (path, rate, audio.shape)
    return audio


def main(libri_root, ami_parquet, out):
    libri_root, out = Path(libri_root), Path(out)
    lists = out / "lists"
    lists.mkdir(parents=True, exist_ok=True)
    rows = libri_utterances(libri_root)

    # 10 utterances, one per speaker, 5-35 s.
    picked, speakers = [], set()
    for utt, spk, chap, flac, text in rows:
        if spk in speakers:
            continue
        dur = sf.info(str(flac)).duration
        if 5 <= dur <= 35:
            picked.append((utt, flac, text))
            speakers.add(spk)
        if len(picked) == 10:
            break
    with open(lists / "libri10.tsv", "w", encoding="utf-8", newline="\n") as f:
        f.write("# LibriSpeech test-clean (CC BY 4.0), one utterance per speaker\n")
        for utt, flac, text in picked:
            write(out / "libri" / (utt + ".wav"), load(flac))
            f.write(f"../libri/{utt}.wav\t{text}\n")

    # Long clips: consecutive utterances of the longest chapter, joined with 0.6 s gaps.
    chapters = {}
    for utt, spk, chap, flac, text in rows:
        chapters.setdefault((spk, chap), []).append((flac, text))
    longest = max(chapters.values(), key=lambda u: sum(sf.info(str(f)).duration for f, _ in u))
    with open(lists / "long.tsv", "w", encoding="utf-8", newline="\n") as f:
        f.write("# Concatenated consecutive LibriSpeech test-clean utterances (one chapter), 0.6 s silence between\n")
        # ~10 s: the single test-clean utterance closest to 10 s.
        ten = min(rows, key=lambda r: abs(sf.info(str(r[3])).duration - 10))
        write(out / "long" / "libri_10s.wav", load(ten[3]))
        f.write(f"../long/libri_10s.wav\t{ten[4]}\n")
        print(f"libri_10s: {sf.info(str(ten[3])).duration:.1f} s ({ten[0]})")
        for name, target in (("libri_60s", 60), ("libri_5min", 300)):
            parts, texts, total = [], [], 0.0
            for flac, text in longest:
                if total >= target - 0.5:
                    break
                audio = load(flac)
                parts += [audio, GAP]
                texts.append(text)
                total += (len(audio) + len(GAP)) / RATE
            write(out / "long" / (name + ".wav"), np.concatenate(parts[:-1]))
            f.write(f"../long/{name}.wav\t{' '.join(texts)}\n")
            print(f"{name}: {total:.1f} s from {len(texts)} utterances")

    # AMI: spontaneous meeting speech with fillers, 6-20 s, distinct meetings/speakers where possible.
    meta = pq.read_table(ami_parquet, columns=["audio_id", "text", "begin_time", "end_time", "speaker_id"]).to_pylist()
    order = sorted(range(len(meta)), key=lambda i: meta[i]["audio_id"])
    fillers = {"UM", "UH", "HMM", "MM-HMM"}
    picks, seen = [], set()
    for i in order:
        r = meta[i]
        words = r["text"].split()
        if 6 <= r["end_time"] - r["begin_time"] <= 20 and len(words) >= 15 and any(w in fillers for w in words) and r["speaker_id"] not in seen:
            picks.append(i)
            seen.add(r["speaker_id"])
        if len(picks) == 6:
            break
    audio_col = pq.read_table(ami_parquet, columns=["audio"]).column("audio")
    chosen = [dict(meta[i], audio=audio_col[i].as_py()) for i in picks]
    with open(lists / "ami.tsv", "w", encoding="utf-8", newline="\n") as f:
        f.write("# AMI Meeting Corpus IHM test (CC BY 4.0) via huggingface edinburghcstr/ami; spontaneous, disfluent\n")
        for r in chosen:
            audio, rate = sf.read(io.BytesIO(r["audio"]["bytes"]), dtype="float32")
            if audio.ndim > 1:
                audio = audio.mean(axis=1)
            assert rate == RATE, rate
            write(out / "ami" / (r["audio_id"] + ".wav"), audio)
            f.write(f"../ami/{r['audio_id']}.wav\t{r['text']}\n")
    print(f"libri10: {len(picked)}, ami: {len(chosen)}")


if __name__ == "__main__":
    if len(sys.argv) != 4:
        sys.exit(__doc__)
    main(*sys.argv[1:])
