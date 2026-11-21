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
                 max_group_seconds: float = 20.0, pad_seconds: float = 0.25):
        self.merge_gap = int(merge_gap_seconds * sample_rate)
        self.max_group = int(max_group_seconds * sample_rate)
        self.pad = int(pad_seconds * sample_rate)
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
        released early (keeps the ring buffer small). While the VAD is inside speech the next
        segment's start is unknown — it may directly follow a forced split — so nothing is released.
        """
        if not speech_active and self._start >= 0 and position - self._end >= self.merge_gap:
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


class VadSegmenter:
    """Streams audio through Silero VAD and reports each speech group with its samples."""

    WINDOW = 512  # Silero expects exactly this many samples per call at 16 kHz
    RING_SECONDS = 120  # covers the longest group (20 s) + VAD latency + merge window, with margin

    def __init__(self, vad_model_path: str, threshold: float):
        self._model = vad_model_path
        self._threshold = float(threshold)

    def _create_vad(self):
        import sherpa_onnx  # imported lazily so pure-logic tests don't need the native library

        config = sherpa_onnx.VadModelConfig()
        config.silero_vad.model = self._model
        config.silero_vad.threshold = self._threshold
        config.silero_vad.min_silence_duration = 0.5
        config.silero_vad.min_speech_duration = 0.25
        config.silero_vad.max_speech_duration = 20.0  # force a split inside very long speech
        config.silero_vad.window_size = self.WINDOW
        config.sample_rate = TARGET_RATE
        config.num_threads = 1
        config.debug = False
        return sherpa_onnx.VoiceActivityDetector(config, buffer_size_in_seconds=60)

    def process(self, chunks: Iterable[np.ndarray],
                on_group: Callable[[int, int, np.ndarray], None],
                on_progress: Callable[[int], None] | None = None,
                should_stop: Callable[[], bool] | None = None) -> int:
        """Feeds all chunks; calls ``on_group(start, end, samples)`` in time order.

        Returns the number of samples processed.
        """
        vad = self._create_vad()
        grouper = SpeechGrouper(TARGET_RATE)
        ring = AudioRing(self.RING_SECONDS * TARGET_RATE)
        pending = np.zeros(0, dtype=np.float32)
        position = 0

        def drain() -> None:
            while not vad.empty():
                seg = vad.front
                grouper.add_segment(int(seg.start), len(seg.samples))
                vad.pop()

        def emit() -> None:
            for g in grouper.take_ready():
                if g.start < ring.available_start:
                    log.warning("Speech group %d-%d partly left the ring buffer; context trimmed", g.start, g.end)
                on_group(g.start, g.end, ring.extract(g.start, g.end))

        for chunk in chunks:
            if should_stop is not None and should_stop():
                raise InterruptedError("Transcription cancelled")
            ring.append(chunk)
            pending = np.concatenate([pending, chunk])
            whole = len(pending) - len(pending) % self.WINDOW
            for i in range(0, whole, self.WINDOW):
                vad.accept_waveform(pending[i:i + self.WINDOW])
            pending = pending[whole:]
            position += len(chunk)

            drain()
            grouper.advance_to(position, vad.is_speech_detected())
            emit()
            if on_progress:
                on_progress(position)

        # Pad the final partial window with silence so the last samples are analysed too.
        if len(pending):
            vad.accept_waveform(np.concatenate([pending, np.zeros(self.WINDOW - len(pending), np.float32)]))
        vad.flush()
        drain()
        grouper.finish(position)
        emit()
        if on_progress:
            on_progress(position)
        return position
