"""Silero VAD segmentation for recordings of any length.

The recording is streamed through the VAD; speech segments are merged into groups of up to 20 s
(``SpeechGrouper``) and each group's audio is cut from a bounded ring buffer (``AudioRing``), so
memory stays constant no matter how long the recording is.
"""

from __future__ import annotations

import logging
from collections.abc import Callable, Iterable
from dataclasses import dataclass

import numpy as np

from traytra_worker.wav import TARGET_RATE

log = logging.getLogger(__name__)


@dataclass(frozen=True)
class SpeechGroup:
    """A span of audio, in absolute 16 kHz sample indices, to send to the recognizer."""

    start: int
    end: int

    @property
    def length(self) -> int:
        return self.end - self.start


class SpeechGrouper:
    """Merges short VAD segments into chunks so the recognizer sees whole sentences (better
    punctuation and casing) instead of fragments split at every short pause. Pure logic.

    Segments separated by less than ``merge_gap`` are joined (the real audio between them is kept).
    Each finished group gets up to ``pad`` of context on both sides, but never more than half the gap
    to a neighbour, so no word is decoded twice.
    """

    def __init__(self, sample_rate: int = TARGET_RATE, merge_gap_seconds: float = 1.0,
                 max_group_seconds: float = 20.0, pad_seconds: float = 0.25, release_margin_seconds: float = 1.0):
        self.merge_gap = int(merge_gap_seconds * sample_rate)
        self.max_group = int(max_group_seconds * sample_rate)
        self.pad = int(pad_seconds * sample_rate)
        self.release_margin = int(release_margin_seconds * sample_rate)
        self._ready: list[SpeechGroup] = []
        self._start = -1
        self._end = -1
        self._prev_end: int | None = None  # unpadded end of the previous group
        self._start_pad = 0

    def add_segment(self, start: int, length: int) -> None:
        """Adds a VAD segment. Segments must arrive in time order."""
        if length <= 0:
            return
        end = start + length
        if self._start < 0:
            self._open(start, end)
            return
        gap = start - self._end
        if gap < self.merge_gap and end - self._start <= self.max_group:
            self._end = max(self._end, end)
            return
        self._close(end_pad=min(self.pad, max(0, gap) // 2))
        self._open(start, end)

    def advance_to(self, position: int, speech_active: bool) -> None:
        """Audio up to ``position`` has been fed to the VAD. A group that can no longer be extended is
        released early (keeps the ring buffer small and lets live transcription keep up). While the
        VAD is inside speech the next segment's start is unknown — it may directly follow a forced
        split — so nothing is released.

        The VAD reports new speech only after ``min_speech_duration`` (and a window or two), so the
        release waits ``release_margin`` beyond the merge gap: speech that starts inside the gap is
        then always known by the time we decide. This makes the result independent of how the
        audio was chunked (finished file vs. a file that is still being recorded).
        """
        if (not speech_active and self._start >= 0
                and position - self._end >= self.merge_gap + self.release_margin):
            self._close(end_pad=self.pad)

    def finish(self, total_samples: int) -> None:
        """End of audio: releases the last group, clamped to ``total_samples``."""
        if self._start >= 0:
            self._close(end_pad=max(0, min(self.pad, total_samples - self._end)))

    def take_ready(self) -> list[SpeechGroup]:
        ready, self._ready = self._ready, []
        return ready

    def _open(self, start: int, end: int) -> None:
        pad = self.pad if self._prev_end is None else min(self.pad, max(0, start - self._prev_end) // 2)
        self._start_pad = min(pad, start)  # never before sample 0
        self._start, self._end = start, end

    def _close(self, end_pad: int) -> None:
        self._ready.append(SpeechGroup(self._start - self._start_pad, self._end + end_pad))
        self._prev_end = self._end
        self._start = self._end = -1


class AudioRing:
    """Fixed-size ring of the most recent samples, addressed by absolute sample index."""

    def __init__(self, capacity: int):
        self._buf = np.zeros(capacity, dtype=np.float32)
        self.capacity = capacity
        self.written_end = 0  # absolute index one past the newest sample

    @property
    def available_start(self) -> int:
        return max(0, self.written_end - self.capacity)

    def append(self, x: np.ndarray) -> None:
        x = np.asarray(x, dtype=np.float32)
        if len(x) > self.capacity:  # only the newest `capacity` samples can be kept
            self.written_end += len(x) - self.capacity
            x = x[len(x) - self.capacity:]
        n = len(x)
        pos = self.written_end % self.capacity
        first = min(n, self.capacity - pos)
        self._buf[pos:pos + first] = x[:first]
        self._buf[:n - first] = x[first:]
        self.written_end += n

    def extract(self, start: int, end: int) -> np.ndarray:
        """Samples [start, end), clamped to what is still in the ring."""
        start = max(start, self.available_start)
        end = min(end, self.written_end)
        if end <= start:
            return np.zeros(0, dtype=np.float32)
        n = end - start
        pos = start % self.capacity
        first = min(n, self.capacity - pos)
        return np.concatenate([self._buf[pos:pos + first], self._buf[:n - first]])


class LevelNormalizer:
    """Automatic gain for what the VAD hears (the recognizer still gets the original audio).

    Silero misses very quiet speech: on FLEURS, recordings peaking below about -40 dBFS (a quiet
    laptop microphone, someone far away) were dropped whole, so their words silently vanished from
    the transcript. Each window is scaled so the recent peak reaches ``target``, by at most
    ``max_gain``. The peak follows a louder sound at once and decays over ``release_seconds``, so a
    quiet speaker after a loud one is picked up again within a few seconds. Never attenuates.
    """

    def __init__(self, target: float = 0.3, max_gain: float = 30.0, release_seconds: float = 1.0,
                 window: int = 512, sample_rate: int = TARGET_RATE):
        self.target = target
        self.max_gain = max_gain
        self._decay = float(np.exp(-window / (release_seconds * sample_rate)))
        self._peak = 0.0

    def gain_for(self, x: np.ndarray) -> float:
        peak = float(np.max(np.abs(x))) if len(x) else 0.0
        self._peak = max(peak, self._peak * self._decay)
        if self._peak <= 0:
            return 1.0
        return float(np.clip(self.target / self._peak, 1.0, self.max_gain))

    def process(self, x: np.ndarray) -> np.ndarray:
        g = self.gain_for(x)
        return x if g == 1.0 else (x * g).astype(np.float32)


class Cancelled(Exception):
    """The tray cancelled the job (recording discarded)."""


class VadStream:
    """Incremental Silero VAD: feed audio as it arrives, get back finished speech groups.

    Each group is ``(start, end, samples)`` in absolute 16 kHz sample indices, in time order.
    Used both for finished files and for files that are still being recorded.
    """

    WINDOW = 512  # Silero expects exactly this many samples per call at 16 kHz
    RING_SECONDS = 120  # covers the longest group (20 s) + VAD latency + merge window, with margin

    def __init__(self, vad_model_path: str, threshold: float):
        import sherpa_onnx  # imported lazily so pure-logic tests don't need the native library

        config = sherpa_onnx.VadModelConfig()
        config.silero_vad.model = vad_model_path
        config.silero_vad.threshold = float(threshold)
        config.silero_vad.min_silence_duration = 0.5
        config.silero_vad.min_speech_duration = 0.25
        config.silero_vad.max_speech_duration = 20.0  # force a split inside very long speech
        config.silero_vad.window_size = self.WINDOW
        config.sample_rate = TARGET_RATE
        config.num_threads = 1
        config.debug = False
        self._vad = sherpa_onnx.VoiceActivityDetector(config, buffer_size_in_seconds=60)
        self._grouper = SpeechGrouper(TARGET_RATE)
        self._level = LevelNormalizer(window=self.WINDOW)
        self._ring = AudioRing(self.RING_SECONDS * TARGET_RATE)
        self._pending = np.zeros(0, dtype=np.float32)
        self.position = 0  # samples fed so far
        self._finished = False

    def feed(self, chunk: np.ndarray) -> list[tuple[int, int, np.ndarray]]:
        if len(chunk) == 0:
            return []
        self._ring.append(chunk)
        pending = np.concatenate([self._pending, chunk]) if len(self._pending) else chunk
        whole = len(pending) - len(pending) % self.WINDOW
        for i in range(0, whole, self.WINDOW):
            self._vad.accept_waveform(self._level.process(pending[i:i + self.WINDOW]))
        self._pending = pending[whole:]
        self.position += len(chunk)

        self._drain()
        self._grouper.advance_to(self.position, self._vad.is_speech_detected())
        return self._emit()

    def finish(self) -> list[tuple[int, int, np.ndarray]]:
        """End of audio: flushes the VAD and returns the remaining groups."""
        if self._finished:
            return []
        self._finished = True
        # Pad the final partial window with silence so the last samples are analysed too.
        if len(self._pending):
            last = np.concatenate([self._pending, np.zeros(self.WINDOW - len(self._pending), np.float32)])
            self._vad.accept_waveform(self._level.process(last))
            self._pending = np.zeros(0, dtype=np.float32)
        self._vad.flush()
        self._drain()
        self._grouper.finish(self.position)
        return self._emit()

    def _drain(self) -> None:
        vad = self._vad
        while not vad.empty():
            seg = vad.front
            self._grouper.add_segment(int(seg.start), len(seg.samples))
            vad.pop()

    def _emit(self) -> list[tuple[int, int, np.ndarray]]:
        out = []
        for g in self._grouper.take_ready():
            if g.start < self._ring.available_start:
                log.warning("Speech group %d-%d partly left the ring buffer; context trimmed", g.start, g.end)
            out += split_long(g.start, self._ring.extract(g.start, g.end), self._grouper.max_group + 2 * self._grouper.pad)
        return out


def split_long(start: int, samples: np.ndarray, limit: int, search: int = 2 * TARGET_RATE,
               frame: int = 400) -> list[tuple[int, int, np.ndarray]]:
    """Cuts a group longer than ``limit`` samples into pieces of at most ``limit`` samples, each cut
    at the quietest 25 ms in the last ``search`` samples before the limit (between words, where
    possible).

    The VAD's max_speech_duration is only a soft limit (sherpa-onnx raises its threshold instead of
    cutting), so dense speech or speech over music can give segments over 20 s, and Whisper silently
    drops everything after 30 s. Pieces never overlap, so no word is decoded twice.
    """
    out = []
    pos, n = 0, len(samples)
    while n - pos > limit:
        lo = pos + max(frame, limit - search)
        hi = pos + limit - frame  # a cut at hi still ends this piece within the limit
        x = samples[lo:hi + frame].astype(np.float64)
        energy = np.convolve(x * x, np.ones(frame), mode="valid")  # energy of the frame starting at each sample
        cut = lo + int(np.argmin(energy[::80])) * 80  # 5 ms steps
        out.append((start + pos, start + cut, samples[pos:cut]))
        pos = cut
    out.append((start + pos, start + n, samples[pos:]))
    return out
