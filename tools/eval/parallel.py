"""Backlog throughput: one decoder with all threads vs several decoders in parallel with fewer threads each.

    .venv\\Scripts\\python.exe -I -X utf8 tools\\eval\\parallel.py --fleurs artifacts\\eval\\fleurs --models artifacts\\eval\\models.json

"P x T" = P recognizers decoding different segments at the same time, T threads each. Prints the
real-time factor for the whole backlog (lower is faster) and checks the text is unchanged.
"""

from __future__ import annotations

import argparse
import json
import os
import random
import sys
import threading
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import benchmark as b  # noqa: E402


def run(engines, clips):
    out = [None] * len(clips)
    next_i = [0]
    lock = threading.Lock()

    def work(engine):
        while True:
            with lock:
                i = next_i[0]
                next_i[0] += 1
            if i >= len(clips):
                return
            out[i] = engine.transcribe(clips[i])

    threads = [threading.Thread(target=work, args=(e,)) for e in engines]
    t = time.perf_counter()
    for th in threads:
        th.start()
    for th in threads:
        th.join()
    return time.perf_counter() - t, out


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--fleurs", required=True)
    p.add_argument("--models", required=True)
    p.add_argument("--ids", default="indicconformer-hi,parakeet-v2-en")
    p.add_argument("--layouts", default="1x6,2x3,3x2,1x4,2x2")
    args = p.parse_args()
    with open(os.path.join(b.ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = json.load(f)
    clips = [r["audio"] for r in random.Random(4).sample(b.load_fleurs(args.fleurs, "hi_in"), 24)]
    secs_audio = sum(len(a) for a in clips) / b.RATE

    for model_id in args.ids.split(","):
        line, base = f"{model_id:<20}", None
        for layout in args.layouts.split(","):
            shared = layout.endswith("s")  # "2x3s": 2 decoders sharing one loaded model
            n_par, n_thr = (int(x) for x in layout.rstrip("s").split("x"))
            if shared:
                engines = [b.create_engine(b.spec_for(model_id, catalog), dirs[model_id], n_thr)] * n_par
            else:
                engines = [b.create_engine(b.spec_for(model_id, catalog), dirs[model_id], n_thr) for _ in range(n_par)]
            for e in engines:
                e.transcribe(clips[0])  # warm-up
            secs, texts = run(engines, clips)
            base = base or texts
            same = sum(x == y for x, y in zip(texts, base))
            line += f"  {layout}: {secs / secs_audio:.3f}" + ("" if same == len(base) else f" ({same}/{len(base)} same)")
            del engines
        print(line, flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
