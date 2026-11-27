"""Runs one transcription job end to end: WAV track(s) -> VAD -> recognizer -> merged .txt.

Live jobs ("transcribe while recording") start when the recording starts: the track files are read
as they grow and every finished speech group is decoded right away, so when the recording stops
only the last few seconds are left. Finished recordings go through exactly the same loop.
"""

from __future__ import annotations

import logging
import os
import threading
import time
from collections import deque
from collections.abc import Callable
from concurrent.futures import Future, ThreadPoolExecutor
from dataclasses import dataclass, field, replace

from traytra_worker import naming
from traytra_worker.asr import EngineCache
from traytra_worker.corrections import Corrector
from traytra_worker.formatter import Header, Segment, format_srt, format_transcript, plain_text
from traytra_worker.merge import drop_echo_duplicates
from traytra_worker.messages import AudioTrack, TranscriptionJob, TranscriptionResult
from traytra_worker.vad import Cancelled, VadStream
from traytra_worker.wav import TARGET_RATE, WavFormatError, WavSource

log = logging.getLogger(__name__)

ProgressFn = Callable[[float, str], None]

LIVE_POLL_SECONDS = 0.25  # how often a live job looks for new audio when it has caught up


@dataclass
class JobControl:
    """Signals from the tray to a running job (set from the pipe thread, read by the job thread)."""

    finished: threading.Event = field(default_factory=threading.Event)  # recording stopped (live jobs)
    cancelled: threading.Event = field(default_factory=threading.Event)  # recording discarded

    @staticmethod
    def for_finished_recording() -> JobControl:
        c = JobControl()
        c.finished.set()
        return c


@dataclass
class _Track:
    track: AudioTrack
    source: WavSource
    vad: VadStream
    done: bool = False


KeepFn = Callable[[int, int, "str | None", str], None]  # (start, end, track label, text)

LIVE_HEADER_WAIT_SECONDS = 15.0


def _open_source(path: str, live: bool, control: JobControl) -> WavSource:
    """Opens a track. A live recording's WAV header can still be in the tray's write buffer for a
    moment after the job arrives (the file is 0 bytes): wait for it instead of failing the job."""
    if not live:
        return WavSource(path)
    deadline = time.monotonic() + LIVE_HEADER_WAIT_SECONDS
    while True:
        try:
            return WavSource(path, live=True)
        except WavFormatError:
            if control.cancelled.is_set():
                raise Cancelled() from None
            if control.finished.is_set() or time.monotonic() > deadline:
                return WavSource(path, live=False)  # last try; raises a clear error if still no header
            control.finished.wait(LIVE_POLL_SECONDS)


class _Decoder:
    """Decodes speech segments, ``parallel`` at a time on one shared engine (see asr.decoder_layout).

    With ``parallel`` 1 it decodes in place, exactly as before. Otherwise segments go to a small
    thread pool (sherpa-onnx releases the GIL while decoding) while the job loop keeps reading audio
    and running the VAD. At most two segments per decoder wait, so memory stays small and a
    cancelled job stops quickly. Results are handed back in submission order; the transcript is
    sorted by time afterwards anyway.
    """

    def __init__(self, engine, parallel: int, cancelled: threading.Event | None = None):
        self._engine = engine
        self._pool = ThreadPoolExecutor(parallel, thread_name_prefix="decode") if parallel > 1 else None
        self._limit = 2 * parallel
        self._pending: deque[tuple[Future, tuple]] = deque()
        self._cancelled = cancelled or threading.Event()

    def submit(self, samples, meta: tuple, keep: KeepFn) -> None:
        if self._pool is None:
            keep(*meta, self._engine.transcribe(samples))
            return
        self._pending.append((self._pool.submit(self._engine.transcribe, samples), meta))
        # Collect what is already done (so a failed decode surfaces now, not minutes later in a live
        # recording), then wait only while too much is queued.
        while self._pending and (self._pending[0][0].done() or len(self._pending) > self._limit):
            self._collect_one(keep)

    def finish(self, keep: KeepFn) -> None:
        while self._pending:
            if self._cancelled.is_set():
                raise Cancelled()
            self._collect_one(keep)

    def _collect_one(self, keep: KeepFn) -> None:
        future, meta = self._pending.popleft()
        keep(*meta, future.result())  # a decode error surfaces here, in the job thread

    def close(self) -> None:
        """Drops segments not started yet (cancel or error) and waits for those running."""
        if self._pool is not None:
            self._pool.shutdown(wait=True, cancel_futures=True)
            self._pending.clear()


class JobRunner:
    def __init__(self, engines: EngineCache):
        self._engines = engines

    def run(self, job: TranscriptionJob, progress: ProgressFn, control: JobControl | None = None) -> TranscriptionResult:
        """``progress(fraction 0..1, stage)`` is called often; the caller throttles."""
        control = control or JobControl.for_finished_recording()
        t0 = time.perf_counter()
        log.info("Job %s: %s, %d track(s), model %s%s", job.job_id, job.mode, len(job.tracks), job.model.id,
                 ", live" if job.live else "")

        progress(0.0, "Loading model")
        engine, parallel = self._engines.get(job.model, job.model_dir, job.num_threads)
        multi = len(job.tracks) > 1
        segments: list[Segment] = []
        tracks = self._open_tracks(job, control)
        t_stop: float | None = None
        decoder = _Decoder(engine, parallel, control.cancelled)

        def keep(start: int, end: int, label: str | None, text: str) -> None:
            if text:
                segments.append(Segment(start / TARGET_RATE, end / TARGET_RATE, text, label))

        try:
            while True:
                if control.cancelled.is_set():
                    raise Cancelled()
                finished = control.finished.is_set()
                if finished and t_stop is None:
                    t_stop = time.perf_counter()
                worked = False
                for t in tracks:
                    if t.done:
                        continue
                    chunk = t.source.read()
                    if chunk.size:
                        groups = t.vad.feed(chunk)
                        worked = True
                    elif finished:
                        # Recording over and this track is fully read: flush it.
                        tail = t.source.finish()
                        groups = (t.vad.feed(tail) if tail.size else []) + t.vad.finish()
                        t.done = True
                    else:
                        continue
                    for start, end, samples in groups:
                        if control.cancelled.is_set():
                            raise Cancelled()
                        decoder.submit(samples, (start, end, t.track.label if multi else None), keep)
                if all(t.done for t in tracks):
                    break
                if finished:
                    progress(self._fraction(tracks), "Transcribing")
                elif not worked:
                    # Caught up with the recording: wait for more audio (or the stop signal).
                    control.finished.wait(LIVE_POLL_SECONDS)
            decoder.finish(keep)
            audio_seconds = max((t.source.duration_seconds for t in tracks), default=0.0)
        finally:
            decoder.close()
            for t in tracks:
                t.source.close()

        if multi:
            mic = next((t.label for t in job.tracks if t.source == "Mic"), None)
            dev = next((t.label for t in job.tracks if t.source == "Device"), None)
            if mic and dev:
                before = len(segments)
                segments = drop_echo_duplicates(segments, mic, dev)
                if len(segments) != before:
                    log.info("Job %s: dropped %d mic segment(s) that echoed the device audio",
                             job.job_id, before - len(segments))

        elapsed = time.perf_counter() - t0
        after_stop = time.perf_counter() - (t_stop or t0)
        if not segments:
            log.info("Job %s: no speech found in %.1f s of audio", job.job_id, audio_seconds)
            return TranscriptionResult(audio_seconds=audio_seconds, elapsed_seconds=elapsed)

        segments.sort(key=lambda s: (s.start, s.end))
        corrector = Corrector(job.corrections)
        if corrector:
            segments = [replace(s, text=corrector.apply(s.text)) for s in segments]
        started_local = job.started_at.astimezone()  # the PC's local time zone
        header = Header(started_local, audio_seconds, job.mode, job.language, job.model.display_name) \
            if job.output.include_header else None
        text = format_transcript(segments, job.output.layout, job.output.timestamps, header)

        if control.cancelled.is_set():  # discarded during the last seconds: write nothing
            raise Cancelled()
        progress(0.99, "Saving")
        path = write_transcript(job, text, started_local)
        srt_path = None
        if job.output.write_srt:
            # Same name as the .txt, so the two belong together. A subtitle problem never costs the
            # transcript, which is already saved.
            try:
                srt_path = write_new_file(job.output.folder, os.path.splitext(os.path.basename(path))[0], ".srt",
                                          format_srt(segments))
            except OSError:
                log.exception("Job %s: could not write the subtitles", job.job_id)

        body = " ".join(s.text for s in segments)
        result = TranscriptionResult(
            output_path=path,
            srt_path=srt_path,
            text=plain_text(segments, job.output.layout),
            preview=body if len(body) <= 140 else body[:140] + "…",
            audio_seconds=audio_seconds,
            elapsed_seconds=time.perf_counter() - t0,
            segment_count=len(segments),
        )
        log.info("Job %s: %d segments, %.1f s audio, done %.2f s after the recording stopped (%.1f s total) -> %s",
                 job.job_id, result.segment_count, audio_seconds, after_stop, result.elapsed_seconds, path)
        return result

    def _open_tracks(self, job: TranscriptionJob, control: JobControl) -> list[_Track]:
        tracks: list[_Track] = []
        try:
            for track in job.tracks:
                if not os.path.isfile(track.wav_path):
                    log.warning("Job %s: track %s is missing (%s); skipped", job.job_id, track.label, track.wav_path)
                    continue
                # A live track keeps growing until the tray says the recording is finished.
                live = job.live and not control.finished.is_set()
                tracks.append(_Track(track, _open_source(track.wav_path, live, control),
                                     VadStream(job.vad_model_path, job.vad_threshold)))
        except Exception:
            for t in tracks:
                t.source.close()
            raise
        return tracks

    @staticmethod
    def _fraction(tracks: list[_Track]) -> float:
        total = sum(max(1, t.source.total_samples) for t in tracks)
        done = sum(t.source.total_samples if t.done else t.source.position_samples for t in tracks)
        return min(0.98, done / total * 0.98)


def write_transcript(job: TranscriptionJob, text: str, started_local) -> str:
    """Writes to a NEW file in the output folder (never overwrites), UTF-8 without BOM, CRLF."""
    base = naming.expand(job.output.file_name_pattern, started_local, job.mode, job.language)
    return write_new_file(job.output.folder, base, ".txt", text)


def write_new_file(folder: str, base: str, extension: str, text: str) -> str:
    """``base`` + ``extension`` in ``folder``, or base_2, base_3 … if taken: never overwrites."""
    os.makedirs(folder, exist_ok=True)
    while True:
        path = naming.make_unique(folder, base, extension)
        tmp = path + ".partial"
        try:
            # Write to a temp file first so a crash never leaves a half-written transcript behind.
            with open(tmp, "w", encoding="utf-8", newline="\r\n") as f:
                f.write(text)
            if _publish_without_overwrite(tmp, path):
                return path
        except BaseException:
            _remove_quietly(tmp)  # disk full, no permission, …: leave no .partial file behind
            raise


def _publish_without_overwrite(tmp: str, path: str) -> bool:
    """Moves ``tmp`` to ``path`` only if ``path`` doesn't exist (False: the name was taken meanwhile).
    os.rename never overwrites on Windows, but silently replaces on macOS/Linux, so there a hard link
    (which fails if the name exists) is used instead."""
    try:
        if os.name == "nt":
            os.rename(tmp, path)
        else:
            os.link(tmp, path)
            os.remove(tmp)
        return True
    except FileExistsError:
        _remove_quietly(tmp)
        return False


def _remove_quietly(path: str) -> None:
    try:
        os.remove(path)
    except OSError:
        pass
