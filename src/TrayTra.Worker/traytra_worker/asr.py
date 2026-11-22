"""Speech recognizers (sherpa-onnx, CPU), one per model family:

- NemoTransducer: NVIDIA Parakeet TDT (English)
- NemoCtc:        AI4Bharat IndicConformer (Hindi), exported with its CTC head
- Whisper:        Whisper fine-tunes (Hinglish) and Whisper turbo (Auto-detect)

All take 16 kHz mono float32 speech segments (cut by Silero VAD, at most 20 s, so Whisper's
30 s window is never exceeded) and return text.
"""

from __future__ import annotations

import logging
import os
import re
import time
from typing import Protocol

import numpy as np

from traytra_worker.messages import ModelSpec
from traytra_worker.wav import TARGET_RATE

log = logging.getLogger(__name__)


class AsrEngine(Protocol):
    def transcribe(self, samples: np.ndarray) -> str:
        """Text for one chunk of 16 kHz mono float32 audio."""
        ...


def _paths(model: ModelSpec, model_dir: str, *names: str) -> list[str]:
    """Absolute paths of the model's files; a clear error when one is missing."""
    paths = []
    for name in names:
        if not name:
            raise ValueError(f"The {model.display_name} model description is incomplete.")
        path = os.path.join(model_dir, name)
        if not os.path.isfile(path):
            raise FileNotFoundError(
                f"Model file missing: {path}. Download {model.display_name} again in Settings → Models.")
        paths.append(path)
    return paths


class _SherpaEngine:
    """Common decode loop: one sherpa-onnx offline stream per speech segment."""

    _rec: object

    def transcribe(self, samples: np.ndarray) -> str:
        if len(samples) == 0:
            return ""
        stream = self._rec.create_stream()
        stream.accept_waveform(TARGET_RATE, samples)
        self._rec.decode_stream(stream)
        return stream.result.text.strip()


class SherpaTransducerEngine(_SherpaEngine):
    def __init__(self, model: ModelSpec, model_dir: str, num_threads: int):
        import sherpa_onnx

        encoder, decoder, joiner, tokens = _paths(model, model_dir, model.encoder, model.decoder, model.joiner, model.tokens)
        # model_type "nemo_transducer" selects NeMo feature extraction; the mel count and
        # normalisation are read from the model's metadata (feature_dim is overridden).
        self._rec = sherpa_onnx.OfflineRecognizer.from_transducer(
            encoder=encoder, decoder=decoder, joiner=joiner, tokens=tokens,
            num_threads=num_threads, sample_rate=TARGET_RATE, decoding_method="greedy_search",
            model_type="nemo_transducer", provider="cpu",
        )


class SherpaNemoCtcEngine(_SherpaEngine):
    def __init__(self, model: ModelSpec, model_dir: str, num_threads: int):
        import sherpa_onnx

        onnx, tokens = _paths(model, model_dir, model.model, model.tokens)
        self._rec = sherpa_onnx.OfflineRecognizer.from_nemo_ctc(
            model=onnx, tokens=tokens, num_threads=num_threads, sample_rate=TARGET_RATE,
            decoding_method="greedy_search", provider="cpu",
        )


# Padding after each speech segment, in 10 ms feature frames. sherpa-onnx's default is 1000 (10 s),
# which Whisper then has to encode for every segment. 3 s measured 1.4-1.56x faster with the same
# WER/CER (tools/eval/whisper_speed.py, FLEURS en/hi). It must be feature padding like this:
# appending real silent audio made Whisper skip sentences. VAD groups stay <= ~20.5 s
# (vad.split_long), so segment + padding stays under Whisper's 30 s window.
WHISPER_TAIL_FRAMES = 300


class SherpaWhisperEngine(_SherpaEngine):
    def __init__(self, model: ModelSpec, model_dir: str, num_threads: int):
        import sherpa_onnx

        encoder, decoder, tokens = _paths(model, model_dir, model.encoder, model.decoder, model.tokens)
        # language "" lets Whisper detect it per segment (Auto-detect); fine-tunes pin theirs
        # (the Hinglish model writes Roman script when decoding as "en").
        self._rec = sherpa_onnx.OfflineRecognizer.from_whisper(
            encoder=encoder, decoder=decoder, tokens=tokens, language=model.whisper_language,
            task="transcribe", num_threads=num_threads, decoding_method="greedy_search", provider="cpu",
            tail_paddings=WHISPER_TAIL_FRAMES,
        )

    def transcribe(self, samples: np.ndarray) -> str:
        return collapse_loops(drop_empty_marker(super().transcribe(samples)))


# A phrase of 1-8 words followed by 2+ more copies of itself. Boundaries are whitespace, not \b:
# Devanagari vowel signs (ा ि ी…) are not \w in Python, so \b would fire inside Hindi words.
_LOOP = re.compile(r"(?<!\S)(\S+(?:\s+\S+){0,7}?)(?:[\s,.]+\1(?=[\s,.!?]|$)){2,}")


def collapse_loops(text: str) -> str:
    """Greedy Whisper decoding can get stuck repeating itself ("or in extreme cases or in extreme
    cases …", "पर पर पर …") until the token limit. A phrase repeated 3+ times in a row is kept once;
    a real double ("that that", "pukka pukka") is left alone. Text with no letters or digits
    ("... ... ...") counts as no speech."""
    prev = None
    while prev != text:
        prev, text = text, _LOOP.sub(r"\1", text)
    return text if re.search(r"\w", text) else ""


_EMPTY_MARKER = re.compile(r"[\W_]*(?:nan[\W_]*)+", re.IGNORECASE)


def drop_empty_marker(text: str) -> str:
    """The Hinglish model answers "nan" (sometimes repeated: "nannannan") for a segment it cannot make
    out; its training data stored empty transcripts as NaN. A segment made only of that is no speech."""
    return "" if _EMPTY_MARKER.fullmatch(text) else text


_ENGINES = {
    "NemoTransducer": SherpaTransducerEngine,
    "NemoCtc": SherpaNemoCtcEngine,
    "Whisper": SherpaWhisperEngine,
}


def decoder_layout(kind: str, cpu_threads: int) -> tuple[int, int]:
    """(decoders working in parallel, threads per decoder) for a CPU thread budget.

    Measured with tools/eval (threads.py, batching.py, parallel.py) on FLEURS: one decoder stops
    getting faster after about 4 threads (its threads wait on each other and on memory), so two
    decoders with half the threads each, sharing one loaded model, get ~1.4-1.5x the throughput of
    NeMo models with the same text. Whisper writes its text token by token and the two decoders
    only take turns, so it keeps one. Batching segments (decode_streams) was slower and changed the
    text (padding), so it isn't used.
    """
    cpu_threads = max(1, cpu_threads)
    if kind in ("NemoCtc", "NemoTransducer") and cpu_threads >= 4:
        return 2, cpu_threads // 2
    return 1, cpu_threads


def create_engine(model: ModelSpec, model_dir: str, num_threads: int) -> AsrEngine:
    """One recognizer using ``num_threads`` threads per decode."""
    engine_type = _ENGINES.get(model.kind)
    if engine_type is None:
        raise NotImplementedError(f"Model kind {model.kind} is not supported by this version of TrayTra.")
    start = time.perf_counter()
    engine = engine_type(model, model_dir, num_threads)
    log.info("Loaded %s (%s) from %s with %d threads in %d ms",
             model.id, model.kind, model_dir, num_threads, (time.perf_counter() - start) * 1000)
    return engine


class EngineCache:
    """Keeps the last model loaded between jobs until the worker exits.

    ``get`` takes the job's whole CPU thread budget and returns the engine plus how many segments
    may be decoded at the same time on it (see decoder_layout). Parallel decoders share the one
    loaded model: sherpa-onnx recognizers are safe to use from several threads, each with its own
    stream, and give the same text.
    """

    def __init__(self) -> None:
        self._key: tuple | None = None
        self._engine: AsrEngine | None = None
        self._parallel = 1

    def get(self, model: ModelSpec, model_dir: str, cpu_threads: int) -> tuple[AsrEngine, int]:
        parallel, per_decoder = decoder_layout(model.kind, cpu_threads)
        key = (model.id, os.path.normcase(model_dir), parallel, per_decoder)
        if self._engine is None or key != self._key:
            self._engine = None  # release the old model before loading the next one
            self._engine = create_engine(model, model_dir, per_decoder)
            self._key, self._parallel = key, parallel
            if parallel > 1:
                log.info("%d segments decoded in parallel, %d threads each", parallel, per_decoder)
        return self._engine, self._parallel
