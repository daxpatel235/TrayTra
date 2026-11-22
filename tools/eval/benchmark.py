"""Hard test of TrayTra's speech models on Google FLEURS (CC-BY-4.0) test sets.

    .venv\\Scripts\\python.exe -I tools\\eval\\benchmark.py --fleurs artifacts\\eval\\fleurs --out artifacts\\eval\\results

Runs each model through TrayTra's own recognition code (traytra_worker.asr, the same engines and
filters the app uses) on every test recording, clean and under harder conditions:

  babble 10/5/0 dB   other people talking (a mix of 4 other recordings) at that signal-to-noise ratio
  white 10 dB        steady hiss
  phone              8 kHz with mu-law companding, like a phone call
  quiet              -40 dBFS peak, stored as 16-bit (a far or turned-down microphone)

and a long recording (about 8 minutes of joined utterances) through the full worker pipeline
(Silero VAD splitting, the transcript writer). Scores: WER (word error rate) and CER (character
error rate) against FLEURS' normalised transcripts, after the same normalisation of the output;
RTF (real-time factor: processing time / audio time; below 1 is faster than real time).

Needs: --models, a JSON file naming each model's folder on this PC, and the FLEURS files
data/<lang>/test.tsv and data/<lang>/audio/test.tar.gz under --fleurs.
"""

from __future__ import annotations

import argparse
import json
import os
import random
import re
import struct
import subprocess
import sys
import tarfile
import time
import unicodedata
import wave

import numpy as np

from traytra_worker.asr import create_engine
from traytra_worker.messages import ModelSpec
from traytra_worker.wav import Resampler

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
RATE = 16000

# ───────────── data ─────────────


def load_fleurs(fleurs: str, lang: str) -> list[dict]:
    rows = []
    with open(os.path.join(fleurs, "data", lang, "test.tsv"), encoding="utf-8") as f:
        for line in f:
            c = line.rstrip("\n").split("\t")
            rows.append({"id": c[0], "file": c[1], "raw": c[2], "ref": c[3]})
    audio = {}
    with tarfile.open(os.path.join(fleurs, "data", lang, "audio", "test.tar.gz")) as tar:
        for m in tar:
            if m.isfile() and m.name.endswith(".wav"):
                audio[os.path.basename(m.name)] = read_wav(tar.extractfile(m).read())
    rows = [r for r in rows if r["file"] in audio]
    seen = set()  # FLEURS repeats a file once per transcript row; keep each recording once
    out = []
    for r in rows:
        if r["file"] not in seen:
            seen.add(r["file"])
            r["audio"] = audio[r["file"]]
            out.append(r)
    return out


def read_wav(data: bytes) -> np.ndarray:
    """16 kHz WAV, 16-bit PCM or 32-bit float (FLEURS uses float), as mono float32."""
    fmt, i = None, 12
    while i + 8 <= len(data):
        cid, size = data[i:i + 4], struct.unpack("<I", data[i + 4:i + 8])[0]
        body = data[i + 8:i + 8 + size]
        if cid == b"fmt ":
            tag, channels, rate, _, _, bits = struct.unpack("<HHIIHH", body[:16])
            if tag == 0xFFFE:
                tag = struct.unpack("<H", body[24:26])[0]
            fmt = (tag, channels, rate, bits)
        elif cid == b"data" and fmt:
            tag, channels, rate, bits = fmt
            if rate != RATE:
                raise ValueError(f"expected {RATE} Hz, got {rate}")
            if tag == 3 and bits == 32:
                a = np.frombuffer(body, dtype="<f4").astype(np.float32)
            elif tag == 1 and bits == 16:
                a = np.frombuffer(body[: len(body) // 2 * 2], dtype="<i2").astype(np.float32) / 32768.0
            else:
                raise ValueError(f"unsupported WAV format {tag}/{bits} bit")
            return a.reshape(-1, channels).mean(axis=1).astype(np.float32) if channels > 1 else a
        i += 8 + size + (size % 2)
    raise ValueError("no audio data")


# ───────────── conditions ─────────────


def rms(x: np.ndarray) -> float:
    return float(np.sqrt(np.mean(x.astype(np.float64) ** 2)) + 1e-12)


def at_snr(clean: np.ndarray, noise: np.ndarray, snr_db: float) -> np.ndarray:
    noise = np.resize(noise, len(clean))
    noise = noise * (rms(clean) / rms(noise)) / (10 ** (snr_db / 20))
    mix = clean + noise
    peak = np.abs(mix).max()
    return (mix / peak * 0.9 if peak > 0.99 else mix).astype(np.float32)


def babble(others: list[np.ndarray], n: int, rng: random.Random) -> np.ndarray:
    parts = [np.resize(o, n) * rng.uniform(0.6, 1.0) for o in rng.sample(others, 4)]
    return np.sum(parts, axis=0).astype(np.float32)


def resample(x: np.ndarray, a: int, b: int) -> np.ndarray:
    r = Resampler(a, b)
    return np.concatenate([r.process(x), r.flush()]).astype(np.float32)


def phone(x: np.ndarray) -> np.ndarray:
    y = resample(x, RATE, 8000)
    mu = 255.0
    y = np.sign(y) * np.log1p(mu * np.abs(np.clip(y, -1, 1))) / np.log1p(mu)
    y = np.round((y + 1) / 2 * 255) / 255 * 2 - 1  # 8-bit mu-law
    y = np.sign(y) * ((1 + mu) ** np.abs(y) - 1) / mu
    y = resample(y.astype(np.float32), 8000, RATE)[: len(x)]
    return np.pad(y, (0, len(x) - len(y)))  # resampling twice can lose a sample at the end


def quiet(x: np.ndarray) -> np.ndarray:
    y = x / (np.abs(x).max() + 1e-9) * 10 ** (-40 / 20)
    return (np.round(y * 32767) / 32768).astype(np.float32)


def conditions(rows: list[dict], names: list[str], seed: int = 7):
    """(condition, row, audio) for every row; noise is deterministic per row."""
    others = [r["audio"] for r in rows]
    for name in names:
        rng = random.Random(seed)
        for i, r in enumerate(rows):
            x = r["audio"]
            if name == "clean":
                y = x
            elif name.startswith("babble"):
                pool = others[:i] + others[i + 1:]
                y = at_snr(x, babble(pool, len(x), rng), float(name.split()[1].removesuffix("dB")))
            elif name == "white 10dB":
                y = at_snr(x, np.random.default_rng(rng.randrange(1 << 30)).standard_normal(len(x)).astype(np.float32), 10)
            elif name == "phone":
                y = phone(x)
            elif name == "quiet":
                y = quiet(x)
            else:
                raise ValueError(name)
            yield name, r, y


# ───────────── scoring ─────────────

def normalize(text: str, lang: str) -> str:
    """Lower case; punctuation and symbols (Unicode P* and S*) become spaces. Letters, digits and
    combining marks stay: Devanagari vowel signs and virama are marks (M*), not \\w in Python."""
    t = unicodedata.normalize("NFC", text).lower().replace("’", "'")
    keep_apostrophe = lang == "en"  # "it's", "don't"
    t = "".join(" " if unicodedata.category(ch)[0] in "PS" and not (keep_apostrophe and ch == "'") else ch for ch in t)
    return " ".join(t.split())


def edits(a: list, b: list) -> int:
    prev = list(range(len(b) + 1))
    for i, x in enumerate(a, 1):
        cur = [i] + [0] * len(b)
        for j, y in enumerate(b, 1):
            cur[j] = min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (x != y))
        prev = cur
    return prev[-1]


class Score:
    def __init__(self):
        self.we = self.wn = self.ce = self.cn = 0
        self.audio = self.secs = 0.0
        self.empty = 0
        self.n = 0
        self.worst: list[tuple[float, str, str]] = []

    def add(self, ref: str, hyp: str, audio_s: float, secs: float):
        rw, hw = ref.split(), hyp.split()
        we, ce = edits(rw, hw), edits(list(ref.replace(" ", "")), list(hyp.replace(" ", "")))
        self.we += we
        self.wn += len(rw)
        self.ce += ce
        self.cn += len(ref.replace(" ", ""))
        self.audio += audio_s
        self.secs += secs
        self.empty += not hyp
        self.n += 1
        self.worst.append((we / max(1, len(rw)), ref, hyp))
        self.worst = sorted(self.worst, reverse=True)[:3]

    def row(self) -> dict:
        return {"utterances": self.n, "WER": round(100 * self.we / max(1, self.wn), 1),
                "CER": round(100 * self.ce / max(1, self.cn), 1), "RTF": round(self.secs / max(1e-9, self.audio), 3),
                "empty": self.empty}


# ───────────── runs ─────────────


OUT = ""


def save(results: dict, samples: dict) -> None:
    """Written after every condition, so an interrupted run keeps what it finished."""
    with open(os.path.join(OUT, "results.json"), "w", encoding="utf-8") as f:
        json.dump({"results": results, "samples": samples}, f, ensure_ascii=False, indent=2)


def spec_for(model_id: str, catalog: dict, override: dict | None = None) -> ModelSpec:
    entry = next(m for m in catalog["Models"] if m["Id"] == model_id)
    return ModelSpec.from_wire({**entry, **(override or {})})


def run(engine, rows, lang, names, label, results, samples, devanagari_check=False):
    scores: dict[str, Score] = {}
    script_hits = 0
    for name, r, audio in conditions(rows, names):
        t = time.perf_counter()
        hyp = engine.transcribe(audio)
        secs = time.perf_counter() - t
        s = scores.setdefault(name, Score())
        s.add(normalize(r["ref"], lang), normalize(hyp, lang), len(audio) / RATE, secs)
        if name == "clean":
            if devanagari_check:
                script_hits += bool(re.search(r"[ऀ-ॿ]", hyp))
            if len(samples.setdefault(label, [])) < 4:
                samples[label].append({"ref": r["raw"], "hyp": hyp})
        if s.n % 50 == 0:
            print(f"  {label} [{name}] {s.n}/{len(rows)}  WER so far {s.row()['WER']}%", flush=True)
    for name, s in scores.items():
        row = s.row()
        if devanagari_check and name == "clean":
            row["Devanagari output"] = f"{script_hits}/{s.n}"
        row["worst"] = [{"WER": round(100 * w, 0), "ref": a, "hyp": b} for w, a, b in s.worst]
        results.setdefault(label, {})[name] = row
        save(results, samples)
        print(f"{label:<40} {name:<11} WER {row['WER']:5.1f}%  CER {row['CER']:5.1f}%  RTF {row['RTF']:.3f}  empty {row['empty']}", flush=True)


def long_form(rows, lang, model_id, models_root, out_dir, results, label, n=40):
    """~8 minutes of joined utterances with natural pauses, through the worker CLI (VAD + writer)."""
    rng = random.Random(11)
    pick = rng.sample(rows, min(n, len(rows)))
    parts, refs = [], []
    for r in pick:
        parts += [r["audio"], np.zeros(int(RATE * rng.uniform(0.6, 1.6)), np.float32)]
        refs.append(r["ref"])
    audio = np.concatenate(parts)
    os.makedirs(out_dir, exist_ok=True)
    wav = os.path.join(out_dir, f"long-{lang}.wav")
    with wave.open(wav, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes((np.clip(audio, -1, 1) * 32767).astype("<i2").tobytes())
    tdir = os.path.join(out_dir, f"long-{lang}-{model_id}")
    os.makedirs(tdir, exist_ok=True)
    for f in os.listdir(tdir):
        os.remove(os.path.join(tdir, f))
    t = time.perf_counter()
    subprocess.run([sys.executable, "-m", "traytra_worker", "--transcribe", wav, "--model", model_id,
                    "--models", models_root, "--out", tdir], check=True, capture_output=True)
    secs = time.perf_counter() - t
    text = open(os.path.join(tdir, os.listdir(tdir)[0]), encoding="utf-8").read()
    hyp = text.split("-" * 40, 1)[-1] if "-" * 40 in text else text
    s = Score()
    s.add(normalize(" ".join(refs), lang), normalize(hyp, lang), len(audio) / RATE, secs)
    row = s.row()
    row["minutes"] = round(len(audio) / RATE / 60, 1)
    row.pop("worst", None)
    results.setdefault(label, {})["long-form"] = row
    print(f"{label:<40} long-form   WER {row['WER']:5.1f}%  CER {row['CER']:5.1f}%  RTF {row['RTF']:.3f}  ({row['minutes']} min, incl. model load)", flush=True)


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--fleurs", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--models", required=True,
                   help='JSON: {"<model id>": "<its folder>", ..., "root-hi": "<models root with Hindi + VAD>", '
                        '"root-en": "<models root with Parakeet + VAD>"}; optional "indicconformer-hi-fp32"')
    # The app's default (AppSettings.EffectiveCpuThreads): half the logical cores, 1..8.
    p.add_argument("--threads", type=int, default=max(1, min(8, (os.cpu_count() or 2) // 2)))
    p.add_argument("--subset", type=int, default=100, help="utterances for the slow Whisper runs")
    args = p.parse_args()

    with open(os.path.join(ROOT, "src", "TrayTra.Core", "Models", "models.json"), encoding="utf-8") as f:
        catalog = json.load(f)
    with open(args.models, encoding="utf-8") as f:
        dirs = {k: os.path.expandvars(v) for k, v in json.load(f).items()}
    os.makedirs(args.out, exist_ok=True)
    global OUT
    OUT = args.out
    results, samples = {}, {}
    hard = ["clean", "babble 10dB", "babble 5dB", "babble 0dB", "white 10dB", "phone", "quiet"]

    print("Loading FLEURS…", flush=True)
    hi = load_fleurs(args.fleurs, "hi_in")
    en = load_fleurs(args.fleurs, "en_us")
    print(f"  Hindi {len(hi)} recordings ({sum(len(r['audio']) for r in hi) / RATE / 60:.0f} min), "
          f"English {len(en)} ({sum(len(r['audio']) for r in en) / RATE / 60:.0f} min)", flush=True)
    sub = lambda rows: random.Random(3).sample(rows, min(args.subset, len(rows)))  # noqa: E731

    def engine(model_id, override=None, folder=None):
        return create_engine(spec_for(model_id, catalog, override), folder or dirs[model_id], args.threads)

    run(engine("indicconformer-hi"), hi, "hi", hard, "Hindi: IndicConformer int8", results, samples)
    if "indicconformer-hi-fp32" in dirs:
        run(engine("indicconformer-hi", {"Model": "model.onnx"}, dirs["indicconformer-hi-fp32"]), hi, "hi", ["clean"],
            "Hindi: IndicConformer full precision", results, samples)
    parakeet = engine("parakeet-v2-en")
    run(parakeet, en, "en", ["clean"], "English: Parakeet v2 int8", results, samples)
    en_hard = random.Random(5).sample(en, min(200, len(en)))  # the harder conditions on a fixed 200
    run(parakeet, en_hard, "en", ["babble 10dB", "babble 5dB", "babble 0dB", "phone", "quiet"],
        "English: Parakeet v2 int8", results, samples)
    run(engine("whisper-turbo"), sub(hi), "hi", ["clean"], "Auto-detect (Whisper turbo) on Hindi", results, samples,
        devanagari_check=True)
    run(engine("whisper-turbo"), sub(en), "en", ["clean"], "Auto-detect (Whisper turbo) on English", results, samples)
    run(engine("hinglish-apex"), sub(en), "en", ["clean"], "Hinglish (Apex) on English speech", results, samples)
    # FLEURS has no Roman-script (Hinglish) transcripts, so Hindi speech gets samples, speed and the
    # empty-output rate, not an error rate.
    apex, label, audio_s, secs, empty = engine("hinglish-apex"), "Hinglish (Apex) on Hindi speech", 0.0, 0.0, 0
    for r in sub(hi):
        t = time.perf_counter()
        hyp = apex.transcribe(r["audio"])
        secs += time.perf_counter() - t
        audio_s += len(r["audio"]) / RATE
        empty += not hyp
        if len(samples.setdefault(label, [])) < 8:
            samples[label].append({"ref": r["raw"], "hyp": hyp})
    results[label] = {"clean": {"utterances": min(args.subset, len(hi)), "RTF": round(secs / audio_s, 3), "empty": empty}}
    print(f"{label:<40} clean       RTF {secs / audio_s:.3f}  empty {empty}", flush=True)

    long_form(hi, "hi", "indicconformer-hi", dirs["root-hi"], args.out, results, "Hindi: IndicConformer int8")
    long_form(en, "en", "parakeet-v2-en", dirs["root-en"], args.out, results, "English: Parakeet v2 int8")

    save(results, samples)
    print(f"\nSaved {os.path.join(args.out, 'results.json')}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
