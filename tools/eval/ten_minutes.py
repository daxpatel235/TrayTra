"""Every model on about 10 minutes of real speech, through the worker exactly as the app runs it.

    .venv\\Scripts\\python.exe -I -X utf8 tools\\eval\\ten_minutes.py --fleurs artifacts\\eval\\fleurs --models artifacts\\eval\\models.json --out artifacts\\eval\\ten-min

For each model, FLEURS test recordings (already on disk) are joined, with 0.6-1.4 s pauses, into
one ~10 minute WAV. A short clip loads the model first (not timed), then the whole recording goes
through JobRunner: Silero VAD, the parallel decoders, filters and the transcript writer. Reported:
processing time, speed (x real time), and WER against FLEURS' transcripts of the same recordings,
in order. Hinglish writes Roman script for Hindi speech, so it has no reference to score against;
its text is saved for reading.
"""

from __future__ import annotations

import argparse
import json
import os
import random
import sys
import time
import wave
from datetime import datetime

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import benchmark as b  # noqa: E402
from traytra_worker import asr  # noqa: E402
from traytra_worker.jobs import JobRunner  # noqa: E402
from traytra_worker.messages import AudioTrack, OutputSpec, TranscriptionJob  # noqa: E402

RUNS = [  # model, FLEURS language, what it is in the app
    ("parakeet-v2-en", "en_us", "Parakeet (English)"),
    ("indicconformer-hi", "hi_in", "IndicConformer (Hindi)"),
    ("hinglish-apex", "hi_in", "Apex (Hinglish)"),
    ("whisper-turbo", "en_us", "Auto-detect, English speech"),
    ("whisper-turbo", "hi_in", "Auto-detect, Hindi speech"),
]


def write_wav(path: str, audio: np.ndarray) -> None:
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(b.RATE)
        w.writeframes((np.clip(audio, -1, 1) * 32767).astype("<i2").tobytes())


def long_recording(rows: list[dict], path: str, minutes: float, seed: int = 10) -> tuple[float, str]:
    """Joins random recordings up to `minutes`; returns the length and the reference text, in order."""
    rng = random.Random(seed)
    parts, refs, total = [], [], 0
    for r in rng.sample(rows, len(rows)):
        gap = np.zeros(int(b.RATE * rng.uniform(0.6, 1.4)), np.float32)
        parts += [r["audio"], gap]
        refs.append(r["ref"])
        total += len(r["audio"]) + len(gap)
        if total >= minutes * 60 * b.RATE:
            break
    write_wav(path, np.concatenate(parts))
    return total / b.RATE, " ".join(refs)


def job(model_id: str, catalog: dict, dirs: dict, wav: str, out: str, threads: int, vad: str) -> TranscriptionJob:
    return TranscriptionJob(
        job_id=model_id, mode="Mic", started_at=datetime.now().astimezone(), tracks=[AudioTrack("Me", wav)],
        language="", model=b.spec_for(model_id, catalog), model_dir=dirs[model_id], vad_model_path=vad,
        num_threads=threads, output=OutputSpec(folder=out, file_name_pattern=f"{model_id}_{{time}}"))


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--fleurs", required=True)
    p.add_argument("--models", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--minutes", type=float, default=10.0)
    p.add_argument("--threads", type=int, default=6)
    args = p.parse_args()
    os.makedirs(args.out, exist_ok=True)
    with open(os.path.join(b.ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = json.load(f)
    vad = os.path.join(dirs["root-en"], "silero-vad", "silero_vad.onnx")

    recordings: dict[str, tuple[str, float, str]] = {}
    warmups: dict[str, str] = {}
    for lang in sorted({lang for _, lang, _ in RUNS}):
        print(f"Preparing {args.minutes:g} min of {lang} speech…", flush=True)
        rows = b.load_fleurs(args.fleurs, lang)
        wav = os.path.join(args.out, f"{lang}-{args.minutes:g}min.wav")
        seconds, ref = long_recording(rows, wav, args.minutes)
        recordings[lang] = (wav, seconds, ref)
        warmups[lang] = os.path.join(args.out, f"{lang}-warmup.wav")
        write_wav(warmups[lang], rows[0]["audio"])

    results = []
    runner = JobRunner(asr.EngineCache())
    for model_id, lang, label in RUNS:
        wav, seconds, ref = recordings[lang]
        runner.run(job(model_id, catalog, dirs, warmups[lang], args.out, args.threads, vad), lambda f, s: None)
        t = time.perf_counter()
        res = runner.run(job(model_id, catalog, dirs, wav, args.out, args.threads, vad), lambda f, s: None)
        secs = time.perf_counter() - t
        with open(res.output_path, encoding="utf-8") as f:
            text = f.read()
        hyp_words = b.normalize(text, lang[:2]).split()
        row = {"model": label, "audio_min": round(seconds / 60, 1), "seconds": round(secs, 1),
               "x_realtime": round(seconds / secs, 1), "segments": res.segment_count, "words_out": len(hyp_words),
               "transcript": res.output_path}
        if model_id != "hinglish-apex":
            ref_words = b.normalize(ref, lang[:2]).split()
            row["WER"] = round(100 * b.edits(ref_words, hyp_words) / max(1, len(ref_words)), 1)
            row["words_ref"] = len(ref_words)
        results.append(row)
        wer = f"WER {row['WER']:5.1f} %" if "WER" in row else "WER   n/a (Roman-script output)"
        print(f"{label:<30} {row['audio_min']:4.1f} min audio in {secs:6.1f} s  ({row['x_realtime']:4.1f}x real time)  "
              f"{wer}  {len(hyp_words)} words", flush=True)
        with open(os.path.join(args.out, "results.json"), "w", encoding="utf-8") as f:
            json.dump(results, f, ensure_ascii=False, indent=2)
    return 0


if __name__ == "__main__":
    sys.exit(main())
