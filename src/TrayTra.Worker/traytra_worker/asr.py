"""Speech recognizers. Phase 1/2: NeMo transducers (Parakeet TDT 0.6B v2) via sherpa-onnx.
Phase 4 adds Whisper fine-tunes (Hinglish, Hindi, turbo) and IndicConformer behind the same interface.
"""

from __future__ import annotations

import logging
import os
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


class SherpaTransducerEngine:
    def __init__(self, model: ModelSpec, model_dir: str, num_threads: int):
        import sherpa_onnx

        def path(name: str) -> str:
            return os.path.join(model_dir, name)

        for name in (model.encoder, model.decoder, model.joiner, model.tokens):
            if name and not os.path.isfile(path(name)):
                raise FileNotFoundError(f"Model file missing: {path(name)}. Re-install the {model.display_name} model.")

        start = time.perf_counter()
        # model_type "nemo_transducer" selects NeMo feature extraction; the mel count and
        # normalisation are read from the model's metadata (feature_dim is overridden).
        self._rec = sherpa_onnx.OfflineRecognizer.from_transducer(
            encoder=path(model.encoder),
            decoder=path(model.decoder),
            joiner=path(model.joiner),
            tokens=path(model.tokens),
            num_threads=num_threads,
            sample_rate=TARGET_RATE,
            decoding_method="greedy_search",
            model_type="nemo_transducer",
            provider="cpu",
        )
        log.info("Loaded %s from %s with %d threads in %d ms",
                 model.id, model_dir, num_threads, (time.perf_counter() - start) * 1000)

    def transcribe(self, samples: np.ndarray) -> str:
        if len(samples) == 0:
            return ""
        stream = self._rec.create_stream()
        stream.accept_waveform(TARGET_RATE, samples)
        self._rec.decode_stream(stream)
        return stream.result.text.strip()


def create_engine(model: ModelSpec, model_dir: str, num_threads: int) -> AsrEngine:
    if model.kind == "NemoTransducer":
        return SherpaTransducerEngine(model, model_dir, num_threads)
    raise NotImplementedError(f"Model kind {model.kind} is not supported yet.")


class EngineCache:
    """Keeps the last model loaded between jobs until the worker exits."""

    def __init__(self) -> None:
        self._key: tuple | None = None
        self._engine: AsrEngine | None = None

    def get(self, model: ModelSpec, model_dir: str, num_threads: int) -> AsrEngine:
        key = (model.id, os.path.normcase(model_dir), num_threads)
        if self._engine is None or key != self._key:
            self._engine = None  # release the old model before loading the next one
            self._engine = create_engine(model, model_dir, num_threads)
            self._key = key
        return self._engine
