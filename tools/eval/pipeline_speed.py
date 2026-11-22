"""Whole-pipeline speed (VAD -> decoders -> transcript) on a long FLEURS recording: one decoder vs the
parallel layout the worker now uses, with the same CPU thread budget and the same text check.

    .venv\\Scripts\\python.exe -I -X utf8 tools\\eval\\pipeline_speed.py --fleurs artifacts\\eval\\fleurs --models artifacts\\eval\\models.json
"""

from __future__ import annotations

import argparse
import json
import os
import random
import sys
import tempfile
import time
import wave
from datetime import datetime

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import benchmark as b  # noqa: E402
from traytra_worker import asr  # noqa: E402
from traytra_worker.jobs import JobRunner  # noqa: E402
from traytra_worker.messages import AudioTrack, OutputSpec, TranscriptionJob  # noqa: E402


def long_wav(rows, path, minutes=5.0):
    rng = random.Random(9)
    parts, total = [], 0
    for r in rng.sample(rows, len(rows)):
        gap = np.zeros(int(b.RATE * rng.uniform(0.6, 1.4)), np.float32)
        parts += [r["audio"], gap]
        total += len(r["audio"]) + len(gap)
        if total >= minutes * 60 * b.RATE:
            break
    a = np.concatenate(parts)
    with wave.open(path, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(b.RATE)
        w.writeframes((np.clip(a, -1, 1) * 32767).astype("<i2").tobytes())
    return len(a) / b.RATE


def run(model_id, catalog, dirs, wav, out, threads, vad):
    job = TranscriptionJob(
        job_id="speed", mode="Mic", started_at=datetime.now().astimezone(), tracks=[AudioTrack("Me", wav)],
        language="", model=b.spec_for(model_id, catalog), model_dir=dirs[model_id], vad_model_path=vad,
        num_threads=threads, output=OutputSpec(folder=out, file_name_pattern=f"{model_id}_{{time}}"))
    runner = JobRunner(asr.EngineCache())
    runner.run(job, lambda f, s: None)  # load the model and warm up (not timed)
    t = time.perf_counter()
    result = runner.run(job, lambda f, s: None)
    secs = time.perf_counter() - t
    with open(result.output_path, encoding="utf-8") as f:
        return secs, f.read()


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--fleurs", required=True)
    p.add_argument("--models", required=True)
    p.add_argument("--threads", type=int, default=6)
    args = p.parse_args()
    with open(os.path.join(b.ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = json.load(f)
    vad = os.path.join(dirs["root-en"], "silero-vad", "silero_vad.onnx")

    new_layout = asr.decoder_layout
    with tempfile.TemporaryDirectory() as tmp:
        for model_id, lang in (("indicconformer-hi", "hi_in"), ("parakeet-v2-en", "en_us")):
            wav = os.path.join(tmp, f"{lang}.wav")
            audio = long_wav(b.load_fleurs(args.fleurs, lang), wav)
            asr.decoder_layout = lambda kind, n: (1, max(1, n))  # before: one decoder
            old_s, old_text = run(model_id, catalog, dirs, wav, tmp, args.threads, vad)
            asr.decoder_layout = new_layout  # now
            new_s, new_text = run(model_id, catalog, dirs, wav, tmp, args.threads, vad)
            print(f"{model_id:<18} {audio / 60:.1f} min audio, {args.threads} threads: one decoder {old_s:5.1f} s, "
                  f"now {new_s:5.1f} s ({old_s / new_s:.2f}x faster), same text: {old_text == new_text}", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
