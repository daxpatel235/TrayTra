"""Pipe-client side of the tray <-> worker protocol (rules in ``messages.py``).

Runs on an asyncio Proactor loop (overlapped named-pipe I/O, so reads and writes never block each
other). One job runs at a time on a worker thread while the loop keeps reading the pipe, so
finish-job / cancel-job for a live job are handled immediately. Progress is marshalled back to the
loop, so it is always written before the job's result.
"""

from __future__ import annotations

import asyncio
import collections
import logging
import os
import time

from traytra_worker import __version__, messages
from traytra_worker.asr import EngineCache
from traytra_worker.jobs import JobControl, JobRunner
from traytra_worker.messages import CancelJob, Exit, FinishJob, StartJob, TranscriptionJob
from traytra_worker.vad import Cancelled

log = logging.getLogger(__name__)

_JOB_DONE = object()  # inbox sentinel: the running job finished (restarts the idle timer)


class _LineProtocol(asyncio.Protocol):
    def __init__(self, inbox: asyncio.Queue):
        self._inbox = inbox
        self._buf = b""

    def data_received(self, data: bytes) -> None:
        self._buf += data
        while (i := self._buf.find(b"\n")) >= 0:
            line, self._buf = self._buf[:i], self._buf[i + 1:]
            if line.strip():
                # "replace": a corrupt byte must not kill the worker; the line then fails to parse
                # and is logged and skipped.
                self._inbox.put_nowait(line.decode("utf-8", errors="replace"))

    def connection_lost(self, exc) -> None:
        # The tray is gone (quit or crashed). Nobody to report to, so stop at once — even mid-job.
        # Unfinished audio stays in recording-temp for crash recovery.
        log.info("Tray disconnected; worker exiting")
        logging.shutdown()
        os._exit(0)


class _Host:
    def __init__(self, loop: asyncio.AbstractEventLoop, transport, inbox: asyncio.Queue):
        self.loop = loop
        self.transport = transport
        self.inbox = inbox
        self.runner = JobRunner(EngineCache())
        self.pending: collections.deque[TranscriptionJob] = collections.deque()
        self.current: tuple[TranscriptionJob, JobControl] | None = None

    def start_next(self) -> None:
        if self.current is not None or not self.pending:
            return
        job = self.pending.popleft()
        control = JobControl() if job.live else JobControl.for_finished_recording()
        self.current = (job, control)
        fut = self.loop.run_in_executor(None, self.runner.run, job, self._progress_fn(job), control)
        fut.add_done_callback(lambda f: self._on_done(job, f))

    def _on_done(self, job: TranscriptionJob, fut: asyncio.Future) -> None:
        try:
            result = fut.result()
            self.transport.write(messages.job_done(job.job_id, result))
        except Cancelled:
            log.info("Job %s cancelled", job.job_id)
            self.transport.write(messages.job_cancelled(job.job_id))
        except Exception as ex:  # report every failure to the tray; the audio is kept for a retry
            log.error("Job %s failed", job.job_id, exc_info=ex)
            self.transport.write(messages.job_failed(job.job_id, str(ex) or type(ex).__name__))
        self.current = None
        self.inbox.put_nowait(_JOB_DONE)
        self.start_next()

    def _progress_fn(self, job: TranscriptionJob):
        state = {"sent": -1.0, "stage": "", "at": 0.0}

        def progress(fraction: float, stage: str) -> None:
            # Throttle to <= 4 messages/s and >= 1 % steps; a new stage is always reported.
            now = time.monotonic()
            due = fraction - state["sent"] >= 0.01 and now - state["at"] >= 0.25
            if not due and stage == state["stage"]:
                return
            state.update(sent=fraction, stage=stage, at=now)
            self.loop.call_soon_threadsafe(self.transport.write, messages.progress(job.job_id, fraction, stage))

        return progress

    def signal(self, job_id: str, cancel: bool) -> None:
        if self.current is not None and self.current[0].job_id == job_id:
            control = self.current[1]
            (control.cancelled if cancel else control.finished).set()
            log.info("Job %s: recording %s", job_id, "discarded" if cancel else "stopped")
            return
        for job in list(self.pending):
            if job.job_id == job_id:
                self.pending.remove(job)
                if cancel:
                    self.transport.write(messages.job_cancelled(job_id))
                else:
                    from dataclasses import replace
                    self.pending.appendleft(replace(job, live=False))
                return
        log.warning("%s for unknown job %s ignored", "cancel-job" if cancel else "finish-job", job_id)


async def run(pipe_name: str, idle_timeout: float) -> int:
    loop = asyncio.get_running_loop()
    inbox: asyncio.Queue = asyncio.Queue()
    transport, _ = await loop.create_pipe_connection(lambda: _LineProtocol(inbox), rf"\\.\pipe\{pipe_name}")
    transport.write(messages.hello(os.getpid(), __version__))
    log.info("Worker %s connected to tray (pipe %s), idle timeout %ss", __version__, pipe_name, idle_timeout)

    host = _Host(loop, transport, inbox)
    idle_sent = False
    while True:
        busy = host.current is not None or bool(host.pending)
        try:
            if not busy and not idle_sent and idle_timeout > 0:
                item = await asyncio.wait_for(inbox.get(), idle_timeout)
            else:
                item = await inbox.get()
        except TimeoutError:
            # Ask permission to exit; keep listening. The tray replies "exit" or sends a job.
            transport.write(messages.idle())
            idle_sent = True
            continue

        if item is _JOB_DONE:
            continue  # loop again: the idle timer restarts now that nothing is running
        try:
            msg = messages.parse(item)
        except (ValueError, KeyError, TypeError) as ex:
            log.error("Bad message from tray: %s", ex)
            continue

        if isinstance(msg, Exit):
            log.info("Tray asked worker to exit")
            if host.current is not None:
                host.current[1].cancelled.set()
            return 0
        if isinstance(msg, StartJob):
            idle_sent = False
            host.pending.append(msg.job)
            host.start_next()
        elif isinstance(msg, FinishJob):
            host.signal(msg.job_id, cancel=False)
        elif isinstance(msg, CancelJob):
            host.signal(msg.job_id, cancel=True)
        else:
            log.warning("Ignoring unexpected message %s", msg.type)


def main(pipe_name: str, idle_timeout: float) -> int:
    return asyncio.run(run(pipe_name, idle_timeout))
