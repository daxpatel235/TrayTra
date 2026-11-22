"""Streaming WAV reader that yields 16 kHz mono float32 chunks.

Never loads a whole recording into memory (recordings can be hours long).

Tolerates the header damage a crash leaves behind: if the RIFF/data sizes are 0, 0xFFFFFFFF or
larger than the file, the data chunk is taken to run to the end of the file. That is what makes
crash-recovered recordings transcribable.

TrayTra.exe always records 16 kHz mono 16-bit PCM. Other formats (for the ``--transcribe``
diagnostic) are down-mixed and resampled here.
"""

from __future__ import annotations

import os
import struct
from collections.abc import Iterator
from typing import BinaryIO

import numpy as np

TARGET_RATE = 16000

_WAVE_FORMAT_PCM = 1
_WAVE_FORMAT_IEEE_FLOAT = 3
_WAVE_FORMAT_EXTENSIBLE = 0xFFFE


class WavFormatError(ValueError):
    pass


class WavSource:
    """Reads a WAV file as 16 kHz mono float32 in chunks of about ``chunk_seconds``.

    ``live=True`` follows a file that is still being recorded: the audio data is taken to run to the
    current end of the file (the header sizes lag behind while recording), and :meth:`read` returns
    whatever new audio has arrived since the last call.
    """

    def __init__(self, path: str, chunk_seconds: float = 1.0, live: bool = False):
        self.path = path
        self.live = live
        self._f: BinaryIO = open(path, "rb")
        try:
            self._parse_header()
        except Exception:
            self._f.close()
            raise
        self._chunk_frames = max(1, int(self.sample_rate * chunk_seconds))
        self._resampler = None if self.sample_rate == TARGET_RATE else Resampler(self.sample_rate, TARGET_RATE)
        self._pos = 0  # frames read so far
        self._flushed = False

    # -- header ----------------------------------------------------------------------------------

    def _parse_header(self) -> None:
        f = self._f
        file_size = os.fstat(f.fileno()).st_size
        riff = f.read(12)
        if len(riff) < 12 or riff[0:4] != b"RIFF" or riff[8:12] != b"WAVE":
            raise WavFormatError(f"{self.path} is not a WAV file.")

        fmt: tuple[int, int, int, int] | None = None
        while True:
            head = f.read(8)
            if len(head) < 8:
                raise WavFormatError(f"{self.path} has no audio data.")
            cid, size = head[0:4], struct.unpack("<I", head[4:8])[0]
            if cid == b"fmt ":
                body = f.read(size)
                tag, channels, rate, _, _, bits = struct.unpack("<HHIIHH", body[:16])
                if tag == _WAVE_FORMAT_EXTENSIBLE and len(body) >= 26:
                    tag = struct.unpack("<H", body[24:26])[0]  # first 2 bytes of the sub-format GUID
                fmt = (tag, channels, rate, bits)
                if size % 2:
                    f.read(1)
            elif cid == b"data":
                if fmt is None:
                    raise WavFormatError(f"{self.path}: data chunk before fmt chunk.")
                start = f.tell()
                remaining = file_size - start
                # A crashed recorder leaves 0 (or a stale value) here; trust the file length then.
                # A file being recorded always runs to the end of the file.
                if self.live or size == 0 or size == 0xFFFFFFFF or size > remaining:
                    size = remaining
                self._data_start = start
                self._data_size = size
                break
            else:
                f.seek(size + (size % 2), os.SEEK_CUR)

        tag, channels, rate, bits = fmt
        if tag == _WAVE_FORMAT_PCM and bits in (16, 24, 32):
            pass
        elif tag == _WAVE_FORMAT_IEEE_FLOAT and bits == 32:
            pass
        else:
            raise WavFormatError(f"{self.path}: unsupported WAV format (tag {tag}, {bits} bit).")
        if channels < 1 or rate < 1000:
            raise WavFormatError(f"{self.path}: invalid WAV header.")

        self.format_tag, self.channels, self.sample_rate, self.bits = tag, channels, rate, bits
        self._frame_bytes = channels * bits // 8
        self._frames = self._data_size // self._frame_bytes

    # -- reading ---------------------------------------------------------------------------------

    @property
    def frames(self) -> int:
        """Frames in the file now (grows while a live file is being recorded)."""
        if self.live:
            size = os.fstat(self._f.fileno()).st_size
            self._frames = max(self._frames, (size - self._data_start) // self._frame_bytes)
        return self._frames

    @property
    def duration_seconds(self) -> float:
        return self.frames / self.sample_rate

    @property
    def total_samples(self) -> int:
        """Length in 16 kHz samples."""
        return int(round(self.frames * TARGET_RATE / self.sample_rate))

    @property
    def position_samples(self) -> int:
        """16 kHz samples read so far."""
        return int(round(self._pos * TARGET_RATE / self.sample_rate))

    def read(self) -> np.ndarray:
        """Next chunk of new audio (up to ``chunk_seconds``), or an empty array if none has arrived."""
        n = min(self.frames - self._pos, self._chunk_frames)
        if n <= 0:
            return np.zeros(0, dtype=np.float32)
        self._f.seek(self._data_start + self._pos * self._frame_bytes)
        raw = self._f.read(n * self._frame_bytes)
        n = len(raw) // self._frame_bytes
        if n == 0:
            if not self.live:
                self._frames = self._pos  # file shorter than its header said: stop here
            return np.zeros(0, dtype=np.float32)
        self._pos += n
        mono = self._decode(raw[: n * self._frame_bytes])
        return self._resampler.process(mono) if self._resampler is not None else mono

    def finish(self) -> np.ndarray:
        """Call once at the very end: returns the resampler's delayed tail (if any)."""
        if self._resampler is None or self._flushed:
            return np.zeros(0, dtype=np.float32)
        self._flushed = True
        return self._resampler.flush()

    def chunks(self) -> Iterator[np.ndarray]:
        """All audio from the start (non-live use)."""
        self._pos = 0
        while (chunk := self.read()).size or self._pos < self.frames:
            if chunk.size:
                yield chunk
        tail = self.finish()
        if tail.size:
            yield tail

    def _decode(self, raw: bytes) -> np.ndarray:
        if self.format_tag == _WAVE_FORMAT_IEEE_FLOAT:
            x = np.frombuffer(raw, dtype="<f4").astype(np.float32)
        elif self.bits == 16:
            x = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768.0
        elif self.bits == 32:
            x = np.frombuffer(raw, dtype="<i4").astype(np.float32) / 2147483648.0
        else:  # 24-bit
            b = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3).astype(np.int32)
            v = b[:, 0] | (b[:, 1] << 8) | (b[:, 2] << 16)
            v = np.where(v >= 1 << 23, v - (1 << 24), v)
            x = v.astype(np.float32) / 8388608.0
        if self.channels > 1:
            x = x.reshape(-1, self.channels).mean(axis=1, dtype=np.float32)
        return x

    def close(self) -> None:
        self._f.close()

    def __enter__(self) -> WavSource:
        return self

    def __exit__(self, *exc) -> None:
        self.close()


class Resampler:
    """Streaming resampler: windowed-sinc low-pass (anti-aliasing) followed by linear interpolation.

    Good enough for speech recognition input; only used for WAV files TrayTra did not record itself.
    The causal filter delays the signal by ``(taps-1)/2`` samples; output positions are shifted by
    the same amount so the result stays time-aligned with the input.
    """

    def __init__(self, in_rate: int, out_rate: int, taps: int = 63):
        self._step = in_rate / out_rate  # input samples per output sample
        if out_rate < in_rate:
            cutoff = 0.45 * out_rate / in_rate  # cycles per input sample, just below output Nyquist
            n = np.arange(taps) - (taps - 1) / 2
            h = 2 * cutoff * np.sinc(2 * cutoff * n) * np.hanning(taps)
            self._fir: np.ndarray | None = (h / h.sum()).astype(np.float32)
            self._delay = (taps - 1) // 2
            self._hist = np.zeros(taps - 1, dtype=np.float32)
        else:
            self._fir, self._delay, self._hist = None, 0, np.zeros(0, np.float32)
        self._buf = np.zeros(0, dtype=np.float32)  # filtered samples still needed
        self._offset = 0  # absolute index of _buf[0]
        self._next = float(self._delay)  # absolute position of the next output sample

    def _filter(self, x: np.ndarray) -> np.ndarray:
        if self._fir is None:
            return x
        ext = np.concatenate([self._hist, x])
        self._hist = ext[len(ext) - len(self._hist):]
        return np.convolve(ext, self._fir, mode="valid").astype(np.float32)

    def process(self, x: np.ndarray) -> np.ndarray:
        return self._emit(self._filter(np.asarray(x, dtype=np.float32)))

    def flush(self) -> np.ndarray:
        """Call once after the last chunk: pushes the filter's delayed tail out."""
        return self._emit(self._filter(np.zeros(self._delay, dtype=np.float32)))

    def _emit(self, y: np.ndarray) -> np.ndarray:
        self._buf = np.concatenate([self._buf, y])
        last = self._offset + len(self._buf) - 1  # last available absolute index
        if len(self._buf) == 0 or self._next > last:
            return np.zeros(0, np.float32)
        count = int(np.floor((last - self._next) / self._step)) + 1
        pos = self._next + np.arange(count) * self._step
        rel = pos - self._offset
        i0 = np.floor(rel).astype(np.int64)
        frac = (rel - i0).astype(np.float32)
        i1 = np.minimum(i0 + 1, len(self._buf) - 1)
        out = self._buf[i0] * (1 - frac) + self._buf[i1] * frac
        self._next = float(pos[-1] + self._step)
        drop = min(len(self._buf), int(np.floor(self._next - self._offset)))
        self._buf = self._buf[drop:]
        self._offset += drop
        return out.astype(np.float32)


