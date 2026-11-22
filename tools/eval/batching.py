"""Speed of one-at-a-time vs batched decoding (sherpa-onnx decode_streams), per model and thread count.

    .venv\\Scripts\\python.exe -I -X utf8 tools\\eval\\batching.py --fleurs artifacts\\eval\\fleurs --models artifacts\\eval\\models.json

Same 16 Hindi FLEURS recordings each time; prints the real-time factor (lower is faster) and checks
that batching gives exactly the same text.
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
from traytra_worker.wav import TARGET_RATE  # noqa: E402


def decode(rec, clips, batch):
    out = []
    for i in range(0, len(clips), batch):
        streams = []
        for a in clips[i:i + batch]:
            s = rec.create_stream()
            s.accept_waveform(TARGET_RATE, a)
            streams.append(s)
        if len(streams) == 1:
            rec.decode_stream(streams[0])
        else:
            rec.decode_streams(streams)
        out += [s.result.text.strip() for s in streams]
    return out


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--fleurs", required=True)
    p.add_argument("--models", required=True)
    p.add_argument("--ids", default="indicconformer-hi,parakeet-v2-en,whisper-turbo")
    p.add_argument("--threads", default="4,6")
    args = p.parse_args()
    with open(os.path.join(b.ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = json.load(f)
    rows = random.Random(2).sample(b.load_fleurs(args.fleurs, "hi_in"), 16)

    for model_id in args.ids.split(","):
        clips = [r["audio"] for r in (rows[:6] if model_id == "whisper-turbo" else rows)]
        secs_audio = sum(len(a) for a in clips) / TARGET_RATE
        for n in [int(x) for x in args.threads.split(",")]:
            rec = b.create_engine(b.spec_for(model_id, catalog), dirs[model_id], n)._rec
            decode(rec, clips[:1], 1)  # warm-up
            line, base = f"{model_id:<20} {n}t", None
            for batch in (1, 2, 4, 8, 16):
                if batch > len(clips):
                    continue
                t = time.perf_counter()
                texts = decode(rec, clips, batch)
                rtf = (time.perf_counter() - t) / secs_audio
                base = base or texts
                same = sum(x == y for x, y in zip(texts, base))
                line += f"  b{batch}: {rtf:.3f}" + ("" if same == len(base) else f" ({same}/{len(base)} same)")
            print(line, flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
