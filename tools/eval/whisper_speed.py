"""Whisper speed levers on long recordings, through TrayTra's real VAD (traytra_worker.vad.VadStream).

    .venv\\Scripts\\python.exe -I -X utf8 tools\\eval\\whisper_speed.py --fleurs artifacts\\eval\\fleurs --models artifacts\\eval\\models.json

sherpa-onnx's Whisper does NOT run the encoder on a fixed 30 s window: it encodes the segment's
frames plus ``tail_paddings`` frames of padding (default 1000 = 10 s), capped at 3000 (30 s). So the
encoder cost grows with segment length + padding. This script measures, per model and language:

  tail T     every VAD group decoded on its own (what the worker does) with tail_paddings=T
             (-1 = sherpa-onnx's default 1000 frames)
  pack N     consecutive VAD groups merged into windows of at most N s (real audio in between)

Scores: English FLEURS: WER/CER of the joined transcript against the joined references (the
benchmark.py normalisation). Hindi speech (no Roman-script reference for Hinglish): character
similarity and exact-match rate of each group's text against the default configuration.
Also counts groups whose decode stopped at sherpa-onnx's token limit (6 tokens per second of audio).
Every configuration is timed ``--reps`` times (warm recognizer); the median is reported.
"""

from __future__ import annotations

import argparse
import difflib
import json
import os
import random
import statistics
import sys
import time

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import benchmark as b  # noqa: E402
from traytra_worker.vad import VadStream  # noqa: E402


def build_long(rows, seconds, seed):
    """FLEURS utterances joined with natural 0.6-1.5 s pauses; returns audio and references in order."""
    rng = random.Random(seed)
    parts, refs, total = [], [], 0
    for r in rng.sample(rows, len(rows)):
        gap = np.zeros(int(b.RATE * rng.uniform(0.6, 1.5)), np.float32)
        parts += [r["audio"], gap]
        refs.append(r)
        total += len(r["audio"]) + len(gap)
        if total >= seconds * b.RATE:
            break
    return np.concatenate(parts), refs


def vad_groups(audio, vad_path, threshold=0.5):
    """The worker's groups: VadStream fed 1 s chunks, as jobs.JobRunner does for a finished file."""
    vad = VadStream(vad_path, threshold)
    out = []
    for i in range(0, len(audio), b.RATE):
        out += vad.feed(audio[i:i + b.RATE])
    out += vad.finish()
    return [(s, e) for s, e, _ in out]


def pack(groups, max_seconds):
    """Merges consecutive groups while the window (first start .. last end) stays <= max_seconds."""
    limit = int(max_seconds * b.RATE)
    out = []
    for s, e in groups:
        if out and e - out[-1][0] <= limit:
            out[-1] = (out[-1][0], e)
        else:
            out.append((s, e))
    return out


def recognizer(model_dir, spec, tail, threads):
    import sherpa_onnx

    return sherpa_onnx.OfflineRecognizer.from_whisper(
        encoder=os.path.join(model_dir, spec.encoder), decoder=os.path.join(model_dir, spec.decoder),
        tokens=os.path.join(model_dir, spec.tokens), language=spec.whisper_language, task="transcribe",
        num_threads=threads, decoding_method="greedy_search", provider="cpu", tail_paddings=tail)


def parse_config(text):
    """'t300p28z2' -> (tail 300, pack 28.0, ('z', 2.0)); missing parts are None (tail -1)."""
    import re

    m = re.fullmatch(r"t(-?\d+)(?:p([\d.]+))?(?:([zf])([\d.]+))?", text.strip())
    if not m:
        raise SystemExit(f"bad config {text!r}")
    return (int(m[1]), float(m[2]) if m[2] else None, (m[3], float(m[4])) if m[3] else None)


def name(key):
    tail, n, zpad = key
    return f"tail={tail} pack={n}" + (f" {zpad[0]}{zpad[1]:g}" if zpad else "")


def with_zeros(x, zpad):
    """zpad ('z', S): append S s of digital silence; ('f', S): fill up to S s (Whisper's own 30 s padding)."""
    if not zpad:
        return x
    kind, secs = zpad
    n = int(secs * b.RATE) if kind == "z" else max(0, int(secs * b.RATE) - len(x))
    return np.concatenate([x, np.zeros(n, np.float32)]) if n else x


def token_count(result):
    """Tokens decoded; Devanagari byte-level tokens can't be turned into str one by one, so fall back
    to the per-token log-probabilities."""
    try:
        return len(result.tokens)
    except UnicodeDecodeError:
        return len(result.ys_log_probs)


def decode(rec, audio, spans, max_tps=None, zpad=None):
    from traytra_worker.asr import drop_empty_marker

    texts, capped, t0 = [], 0, time.perf_counter()
    for s, e in spans:
        x = with_zeros(audio[s:e], zpad)
        st = rec.create_stream()
        if max_tps:
            # must be an integer string: sherpa-onnx silently ignores "20.0"
            st.set_option("max_tokens_per_second", str(int(max_tps)))
        st.accept_waveform(b.RATE, x)
        rec.decode_stream(st)
        texts.append(drop_empty_marker(st.result.text.strip()))
        capped += token_count(st.result) >= int((max_tps or 6) * len(x) / b.RATE)
    return time.perf_counter() - t0, texts, capped


def wer(refs, texts, lang):
    ref = b.normalize(" ".join(r["ref"] for r in refs), lang)
    hyp = b.normalize(" ".join(texts), lang)
    rw, hw = ref.split(), hyp.split()
    w = b.edits(rw, hw) / max(1, len(rw))
    c = b.edits(list(ref.replace(" ", "")), list(hyp.replace(" ", ""))) / max(1, len(ref.replace(" ", "")))
    return 100 * w, 100 * c


def similarity(a, b_):
    return difflib.SequenceMatcher(None, a, b_, autojunk=False).ratio()


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--fleurs", required=True)
    p.add_argument("--models", required=True)
    p.add_argument("--threads", type=int, default=6)
    p.add_argument("--reps", type=int, default=2)
    p.add_argument("--seconds", type=float, default=180)
    p.add_argument("--tails", default="-1,400,200")
    p.add_argument("--packs", default="28", help="window lengths (s) to try at the first and best tail")
    p.add_argument("--runs", default="whisper-turbo:en_us,hinglish-apex:en_us,hinglish-apex:hi_in")
    p.add_argument("--max-tps", type=float, default=None, help="per-stream max_tokens_per_second (default: sherpa's 6)")
    p.add_argument("--configs", default="",
                   help="explicit list instead of --tails/--packs, e.g. t-1,t-1p28,t50z3,t50f30 "
                        "(tT = tail_paddings T; pN = pack to N s; zS = append S s of zero audio; fS = zero-fill to S s)")
    p.add_argument("--seed", type=int, default=21, help="which FLEURS utterances make up the long recording")
    p.add_argument("--out", default="")
    args = p.parse_args()
    with open(os.path.join(b.ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = json.load(f)
    vad_path = os.path.join(dirs["root-en"], "silero-vad", "silero_vad.onnx")
    tails = [int(t) for t in args.tails.split(",")]
    packs = [float(x) for x in args.packs.split(",") if x]
    data = {}
    results = []

    for run in args.runs.split(","):
        model_id, lang = run.split(":")
        if lang not in data:
            audio, refs = build_long(b.load_fleurs(args.fleurs, lang), args.seconds, seed=args.seed)
            groups = vad_groups(audio, vad_path)
            data[lang] = (audio, refs, groups)
            lens = [(e - s) / b.RATE for s, e in groups]
            print(f"{lang}: {len(audio) / b.RATE:.0f} s audio, {len(refs)} utterances, {len(groups)} VAD groups "
                  f"(mean {statistics.mean(lens):.1f} s, max {max(lens):.1f} s, speech {sum(lens):.0f} s)", flush=True)
        audio, refs, groups = data[lang]
        audio_s = len(audio) / b.RATE
        spec = b.spec_for(model_id, catalog)
        if args.configs:
            configs = [parse_config(c) for c in args.configs.split(",")]
        else:
            configs = []  # grouped by tail so each recognizer is loaded once per rep
            for i, t in enumerate(tails):
                configs.append((t, None, None))
                if i in (0, len(tails) - 1):
                    configs += [(t, n, None) for n in packs]
        base_texts = None
        rec_cache = {}
        times: dict = {}
        outs: dict = {}
        for rep in range(args.reps):
            for key in configs:
                tail, n, zpad = key
                if tail not in rec_cache:
                    rec_cache.clear()  # one model in memory at a time
                    rec_cache[tail] = recognizer(dirs[model_id], spec, tail, args.threads)
                    decode(rec_cache[tail], audio, groups[:1], args.max_tps)  # warm-up
                spans = groups if n is None else pack(groups, n)
                secs, texts, capped = decode(rec_cache[tail], audio, spans, args.max_tps, zpad)
                times.setdefault(key, []).append(secs)
                outs[key] = (spans, texts, capped)
                print(f"  rep {rep + 1} {model_id} {lang} {name(key)}: {secs:.1f} s", flush=True)
            # reload per rep so the order of loads (and memory state) is the same each time
            rec_cache.clear()
        base_key = configs[0]
        base_med = statistics.median(times[base_key])
        base_texts = outs[base_key][1]
        for key in configs:
            spans, texts, capped = outs[key]
            med = statistics.median(times[key])
            row = {"model": model_id, "lang": lang, "config": name(key), "calls": len(spans),
                   "rtf": round(med / audio_s, 3), "speedup": round(base_med / med, 2), "capped": capped,
                   "times": [round(t, 1) for t in times[key]]}
            if lang == "en_us" or not spec.whisper_language:  # Auto-detect writes Devanagari for Hindi
                row["wer"], row["cer"] = (round(v, 2) for v in wer(refs, texts, lang[:2]))
            if key[1] == base_key[1]:  # same spans as the baseline: compare one by one
                row["exact"] = round(sum(a == c for a, c in zip(texts, base_texts)) / len(texts), 3)
                row["sim"] = round(statistics.mean(similarity(a, c) for a, c in zip(texts, base_texts)), 4)
            else:
                row["sim"] = round(similarity(" ".join(texts), " ".join(base_texts)), 4)
            results.append(row)
            print(json.dumps(row, ensure_ascii=False), flush=True)
            outs[key] = (spans, texts, capped)
        if args.out:
            os.makedirs(args.out, exist_ok=True)
            with open(os.path.join(args.out, f"{model_id}-{lang}.json"), "w", encoding="utf-8") as f:
                json.dump({"results": [r for r in results if r["model"] == model_id and r["lang"] == lang],
                           "refs": [r["raw"] for r in refs],
                           "outputs": {name(k): [(s / b.RATE, e / b.RATE, t) for (s, e), t in zip(v[0], v[1])]
                                       for k, v in outs.items()}}, f, ensure_ascii=False, indent=1)
    return 0


if __name__ == "__main__":
    sys.exit(main())
