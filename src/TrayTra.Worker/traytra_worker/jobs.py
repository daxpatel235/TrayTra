"""Runs one transcription job end to end: WAV track(s) -> VAD -> recognizer -> merged .txt."""

from __future__ import annotations

import logging
import os
import time
from collections.abc import Callable

from traytra_worker import naming
from traytra_worker.asr import EngineCache
from traytra_worker.formatter import Header, Segment, format_transcript
from traytra_worker.merge import drop_echo_duplicates
from traytra_worker.messages import TranscriptionJob, TranscriptionResult
from traytra_worker.vad import VadSegmenter
from traytra_worker.wav import TARGET_RATE, WavSource

log = logging.getLogger(__name__)

ProgressFn = Callable[[float, str], None]


class JobRunner:
    def __init__(self, engines: EngineCache):
        self._engines = engines

    def run(self, job: TranscriptionJob, progress: ProgressFn,
            should_stop: Callable[[], bool] | None = None) -> TranscriptionResult:
        """``progress(fraction 0..1, stage)`` is called often; the caller throttles."""
        t0 = time.perf_counter()
        log.info("Job %s: %s, %d track(s), model %s", job.job_id, job.mode, len(job.tracks), job.model.id)

        progress(0.0, "Loading model")
        engine = self._engines.get(job.model, job.model_dir, job.num_threads)
        vad = VadSegmenter(job.vad_model_path, job.vad_threshold)
        multi = len(job.tracks) > 1

        segments: list[Segment] = []
        audio_seconds = 0.0
        for index, track in enumerate(job.tracks):
            if not os.path.isfile(track.wav_path):
                log.warning("Job %s: track %s is missing (%s); skipped", job.job_id, track.label, track.wav_path)
                continue
            with WavSource(track.wav_path) as source:
                audio_seconds = max(audio_seconds, source.duration_seconds)
                total = max(1, source.total_samples)

                def on_group(start: int, end: int, samples, _label=track.label) -> None:
                    text = engine.transcribe(samples)
                    if text:
                        segments.append(Segment(start / TARGET_RATE, end / TARGET_RATE, text,
                                                _label if multi else None))

                def on_progress(pos: int, _i=index) -> None:
                    frac = min(1.0, pos / total)
                    progress((_i + frac) / len(job.tracks) * 0.98, "Transcribing")

                vad.process(source.chunks(), on_group, on_progress, should_stop)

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
        if not segments:
            log.info("Job %s: no speech found in %.1f s of audio", job.job_id, audio_seconds)
            return TranscriptionResult(audio_seconds=audio_seconds, elapsed_seconds=elapsed)

        segments.sort(key=lambda s: (s.start, s.end))
        started_local = job.started_at.astimezone()  # the PC's local time zone
        header = Header(started_local, audio_seconds, job.mode, job.language, job.model.display_name) \
            if job.output.include_header else None
        text = format_transcript(segments, job.output.layout, job.output.timestamps, header)

        progress(0.99, "Saving")
        path = write_transcript(job, text, started_local)

        body = " ".join(s.text for s in segments)
        result = TranscriptionResult(
            output_path=path,
            preview=body if len(body) <= 140 else body[:140] + "…",
            audio_seconds=audio_seconds,
            elapsed_seconds=time.perf_counter() - t0,
            segment_count=len(segments),
        )
        log.info("Job %s: %d segments, %.1f s audio in %.1f s -> %s",
                 job.job_id, result.segment_count, audio_seconds, result.elapsed_seconds, path)
        return result


def write_transcript(job: TranscriptionJob, text: str, started_local) -> str:
    """Writes to a NEW file in the output folder (never overwrites), UTF-8 without BOM, CRLF."""
    os.makedirs(job.output.folder, exist_ok=True)
    base = naming.expand(job.output.file_name_pattern, started_local, job.mode, job.language)
    while True:
        path = naming.make_unique(job.output.folder, base, ".txt")
        tmp = path + ".partial"
        # Write to a temp file first so a crash never leaves a half-written transcript behind.
        with open(tmp, "w", encoding="utf-8", newline="\r\n") as f:
            f.write(text)
        try:
            os.rename(tmp, path)  # fails if the name was taken meanwhile; never overwrites
            return path
        except FileExistsError:
            os.remove(tmp)
