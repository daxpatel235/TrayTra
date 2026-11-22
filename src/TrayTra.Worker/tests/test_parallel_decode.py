"""Parallel decoding: layout rules and the job's decoder pool (fake engine, no model files)."""

import threading
import time

import numpy as np
import pytest

from traytra_worker.asr import decoder_layout
from traytra_worker.jobs import _Decoder


@pytest.mark.parametrize("kind, budget, layout", [
    ("NemoCtc", 6, (2, 3)), ("NemoTransducer", 8, (2, 4)), ("NemoCtc", 4, (2, 2)), ("NemoCtc", 5, (2, 2)),
    ("NemoCtc", 3, (1, 3)), ("NemoCtc", 1, (1, 1)), ("NemoCtc", 0, (1, 1)),
    ("Whisper", 6, (1, 6)), ("Whisper", 8, (1, 8)),  # Whisper only takes turns: one decoder
])
def test_layout_splits_the_thread_budget(kind, budget, layout):
    assert decoder_layout(kind, budget) == layout


class SlowEngine:
    """Answers with the segment's first sample after a delay; tracks how many decode at once."""

    def __init__(self, delay=0.05, fail_on=None):
        self.delay, self.fail_on = delay, fail_on
        self.active = self.peak = 0
        self.lock = threading.Lock()

    def transcribe(self, samples):
        with self.lock:
            self.active += 1
            self.peak = max(self.peak, self.active)
        try:
            time.sleep(self.delay)
            if self.fail_on is not None and samples[0] == self.fail_on:
                raise RuntimeError("decode failed")
            return f"seg{int(samples[0])}"
        finally:
            with self.lock:
                self.active -= 1


def run_decoder(engine, parallel, n=12):
    got = []
    d = _Decoder(engine, parallel)
    try:
        for i in range(n):
            d.submit(np.full(10, i, np.float32), (i, i + 1, None), lambda s, e, label, text: got.append((s, text)))
        d.finish(lambda s, e, label, text: got.append((s, text)))
    finally:
        d.close()
    return got


def test_one_decoder_decodes_in_place_in_order():
    engine = SlowEngine(delay=0)
    assert run_decoder(engine, 1) == [(i, f"seg{i}") for i in range(12)]
    assert engine.peak == 1


def test_parallel_decoders_keep_every_segment_in_order_and_really_overlap():
    engine = SlowEngine(delay=0.05)
    t = time.perf_counter()
    got = run_decoder(engine, 2)
    elapsed = time.perf_counter() - t
    assert got == [(i, f"seg{i}") for i in range(12)]
    assert engine.peak == 2  # never more than the layout allows
    assert elapsed < 12 * 0.05 * 0.8  # clearly faster than one at a time


def test_a_failed_decode_reaches_the_job():
    with pytest.raises(RuntimeError, match="decode failed"):
        run_decoder(SlowEngine(delay=0.01, fail_on=5), 2)


def test_close_drops_segments_not_started_yet():
    engine = SlowEngine(delay=0.05)
    d = _Decoder(engine, 2)
    for i in range(4):
        d.submit(np.full(10, i, np.float32), (i, i + 1, None), lambda *a: None)
    t = time.perf_counter()
    d.close()  # what a cancelled job does
    assert time.perf_counter() - t < 4 * 0.05  # did not decode everything that was queued
