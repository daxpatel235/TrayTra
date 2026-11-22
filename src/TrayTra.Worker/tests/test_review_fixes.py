"""Regression tests for issues found in the code review (no model files needed)."""

import os
import threading

import numpy as np
import pytest

from traytra_worker import jobs
from traytra_worker.jobs import JobControl, _Decoder, _open_source
from traytra_worker.messages import parse as parse_message
from traytra_worker.vad import Cancelled, split_long

RATE = 16000


# ---- speech groups over 20 s are cut (Whisper drops everything after 30 s) ----

def test_long_speech_is_cut_into_pieces_of_at_most_the_limit_at_quiet_points():
    rng = np.random.default_rng(1)
    speech = rng.standard_normal(45 * RATE).astype(np.float32) * 0.3
    speech[18 * RATE:18 * RATE + 800] = 0  # a short pause near the end of the first 20 s
    limit = 20 * RATE
    pieces = split_long(1000, speech, limit)
    assert all(e - s <= limit for s, e, _ in pieces)
    assert pieces[0][0] == 1000 and pieces[-1][1] == 1000 + len(speech)  # nothing lost
    assert all(a[1] == b[0] for a, b in zip(pieces, pieces[1:]))           # no gaps, no overlap
    assert np.array_equal(np.concatenate([p[2] for p in pieces]), speech)
    assert abs(pieces[0][1] - 1000 - 18 * RATE) < 800                      # cut in the pause


def test_quiet_speech_is_raised_for_the_vad():
    # A far/quiet microphone: peak 0.005 (-46 dBFS). The VAD hears it at the target level.
    from traytra_worker.vad import LevelNormalizer
    norm = LevelNormalizer(target=0.3, max_gain=30.0)
    quiet = np.full(512, 0.005, np.float32)
    assert np.max(norm.process(quiet)) == pytest.approx(0.15)  # capped at +30x (about +30 dB)


def test_loud_speech_is_never_attenuated_and_quiet_speech_recovers_quickly():
    from traytra_worker.vad import LevelNormalizer
    norm = LevelNormalizer(target=0.3, max_gain=30.0, release_seconds=1.0)
    loud = np.full(512, 0.8, np.float32)
    assert np.array_equal(norm.process(loud), loud)
    quiet = np.full(512, 0.01, np.float32)
    gains = [norm.gain_for(quiet) for _ in range(int(5 * RATE / 512))]  # 5 s of quiet speech (-38 dB)
    assert gains[0] < 1.5                     # right after the loud part: still careful
    assert gains[int(2 * RATE / 512)] > 2     # 2 s later: rising
    assert gains[-1] == pytest.approx(30.0)   # within 5 s: fully raised again


def test_digital_silence_stays_silent():
    from traytra_worker.vad import LevelNormalizer
    assert not np.any(LevelNormalizer().process(np.zeros(512, np.float32)))


def test_short_groups_are_left_alone():
    x = np.ones(5 * RATE, np.float32)
    assert [(s, e) for s, e, _ in split_long(0, x, 20 * RATE)] == [(0, 5 * RATE)]


# ---- live jobs wait for the WAV header instead of failing ----

def test_a_live_track_waits_for_its_header(tmp_path, monkeypatch):
    monkeypatch.setattr(jobs, "LIVE_POLL_SECONDS", 0.02)
    path = tmp_path / "mic.wav"
    path.write_bytes(b"")  # created, header still in the tray's write buffer
    header = (b"RIFF" + (36).to_bytes(4, "little") + b"WAVEfmt " + (16).to_bytes(4, "little")
              + (1).to_bytes(2, "little") + (1).to_bytes(2, "little") + (16000).to_bytes(4, "little")
              + (32000).to_bytes(4, "little") + (2).to_bytes(2, "little") + (16).to_bytes(2, "little")
              + b"data" + (0).to_bytes(4, "little"))
    threading.Timer(0.1, lambda: path.write_bytes(header)).start()
    src = _open_source(str(path), live=True, control=JobControl())
    assert src.sample_rate == 16000
    src.close()


def test_a_cancelled_live_job_stops_waiting(tmp_path):
    path = tmp_path / "mic.wav"
    path.write_bytes(b"")
    control = JobControl()
    control.cancelled.set()
    with pytest.raises(Cancelled):
        _open_source(str(path), live=True, control=control)


# ---- the decoder pool reports errors early and honours a late cancel ----

def test_a_cancel_during_the_final_drain_is_honoured():
    class Slow:
        def transcribe(self, samples):
            threading.Event().wait(0.05)
            return "x"

    cancelled = threading.Event()
    d = _Decoder(Slow(), 2, cancelled)
    try:
        for i in range(3):
            d.submit(np.zeros(10, np.float32), (i, i + 1, None), lambda *a: None)
        cancelled.set()
        with pytest.raises(Cancelled):
            d.finish(lambda *a: None)
    finally:
        d.close()


# ---- malformed pipe messages are rejected cleanly ----

@pytest.mark.parametrize("line", ["[1]", "null", '"x"', "42"])
def test_non_object_messages_raise_a_value_error(line):
    with pytest.raises(ValueError):
        parse_message(line)


# ---- transcripts: no leftover temp file, never overwrite ----

def test_a_failed_write_leaves_no_partial_file(tmp_path, monkeypatch):
    from types import SimpleNamespace
    from datetime import datetime

    job = SimpleNamespace(output=SimpleNamespace(folder=str(tmp_path), file_name_pattern="t"), mode="Mic", language="English")
    real_open = open

    def failing_open(path, *a, **kw):
        f = real_open(path, *a, **kw)
        if str(path).endswith(".partial"):
            f.close()
            raise OSError(28, "No space left on device")
        return f

    monkeypatch.setattr("builtins.open", failing_open)
    with pytest.raises(OSError):
        jobs.write_transcript(job, "hello", datetime.now().astimezone())
    assert not [p for p in os.listdir(tmp_path) if p.endswith(".partial")]
