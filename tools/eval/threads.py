"""How speed scales with CPU threads on this PC, per model (TrayTra's own engines).

    .venv\\Scripts\\python.exe -I -X utf8 tools\\eval\\threads.py --fleurs artifacts\\eval\\fleurs --models artifacts\\eval\\models.json

Decodes the same 12 Hindi FLEURS recordings with 1, 2, 4, ... threads (up to the logical core count)
and prints the real-time factor (processing time / audio time) for each. The first pass warms up.
"""

from __future__ import annotations

import argparse
import json
import os
import random
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import benchmark as b  # noqa: E402


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--fleurs", required=True)
    p.add_argument("--models", required=True)
    p.add_argument("--ids", default="indicconformer-hi,parakeet-v2-en,whisper-turbo")
    args = p.parse_args()
    with open(os.path.join(b.ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = json.load(f)

    rows = random.Random(1).sample(b.load_fleurs(args.fleurs, "hi_in"), 12)
    audio_s = sum(len(r["audio"]) for r in rows) / b.RATE
    logical = os.cpu_count() or 2
    counts = sorted({1, 2, 3, 4, 6, 8, 10, 12, 16, logical} & set(range(1, logical + 1)))
    print(f"{logical} logical cores; {len(rows)} recordings, {audio_s:.0f} s of speech", flush=True)
    for model_id in args.ids.split(","):
        clips = rows[:4] if model_id == "whisper-turbo" else rows  # Whisper is slow: fewer clips
        secs_audio = sum(len(r["audio"]) for r in clips) / b.RATE
        line = f"{model_id:<20}"
        for n in counts:
            engine = b.create_engine(b.spec_for(model_id, catalog), dirs[model_id], n)
            engine.transcribe(clips[0]["audio"])  # warm-up
            t = time.perf_counter()
            for r in clips:
                engine.transcribe(r["audio"])
            line += f"  {n}t: {(time.perf_counter() - t) / secs_audio:.3f}"
            del engine
        print(line, flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
