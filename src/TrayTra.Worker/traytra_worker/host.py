"""Pipe-client side of the tray <-> worker protocol (rules in ``messages.py``).

Runs on an asyncio Proactor loop (overlapped named-pipe I/O, so reads and writes never block each
other). Jobs run one at a time on a worker thread; progress is marshalled back to the loop so it is
always written before the job's result.
"""

from __future__ import annotations

import asyncio
import logging
import os
import threading
import time

from traytra_worker import __version__, messages
from traytra_worker.asr import EngineCache
from traytra_worker.jobs import JobRunner
from traytra_worker.messages import Exit, StartJob, TranscriptionJob

log = logging.getLogger(__name__)


class _LineProtocol(asyncio.Protocol):
    def __init__(self, inbox: asyncio.Queue):
        self._inbox = inbox
        self._buf = b""
        self.transport: asyncio.Transport | None = None

    def connection_made(self, transport) -> None:
        self.transport = transport

    def data_received(self, data: bytes) -> None:
        self._buf += data
        while (i := self._buf.find(b"\n")) >= 0:
            line, self._buf = self._buf[:i], self._buf[i + 1:]
            if line.strip():
                self._inbox.put_nowait(line.decode("utf-8"))

    def connection_lost(self, exc) -> None:
        # The tray is gone (quit or crashed). Nobody to report to, so stop at once — even mid-job.
        # Unfinished audio stays in recording-temp for crash recovery.
        log.info("Tray disconnected; worker exiting")
        logging.shutdown()
        os._exit(0)


async def run(pipe_name: str, idle_timeout: float) -> int:
    loop = asyncio.get_running_loop()
    inbox: asyncio.Queue[str] = asyncio.Queue()
    protocol = _LineProtocol(inbox)
    address = rf"\\.\pipe\{pipe_name}"
    transport, _ = await loop.create_pipe_connection(lambda: protocol, address)

    transport.write(messages.hello(os.getpid(), __version__))
    log.info("Worker %s connected to tray (pipe %s), idle timeout %ss", __version__, pipe_name, idle_timeout)

    runner = JobRunner(EngineCache())
    idle_sent = False
    while True:
        try:
            if not idle_sent and idle_timeout > 0:
                line = await asyncio.wait_for(inbox.get(), idle_timeout)
            else:
                line = await inbox.get()
        except TimeoutError:
            # Ask permission to exit; keep listening. The tray replies "exit" or sends a job.
            transport.write(messages.idle())
            idle_sent = True
            continue

        try:
            msg = messages.parse(line)
        except (ValueError, KeyError, TypeError) as ex:
            log.error("Bad message from tray: %s", ex)
            continue

        if isinstance(msg, Exit):
            log.info("Tray asked worker to exit")
            return 0
        if isinstance(msg, StartJob):
            idle_sent = False
            await _run_job(loop, transport, runner, msg.job)
        else:
            log.warning("Ignoring unexpected message %s", msg.type)


async def _run_job(loop: asyncio.AbstractEventLoop, transport, runner: JobRunner, job: TranscriptionJob) -> None:
    state = {"sent": -1.0, "stage": "", "at": 0.0}

    def progress(fraction: float, stage: str) -> None:
        # Throttle to <= 4 messages/s and >= 1 % steps; a new stage is always reported.
        now = time.monotonic()
        due = fraction - state["sent"] >= 0.01 and now - state["at"] >= 0.25
        if not due and stage == state["stage"]:
            return
        state.update(sent=fraction, stage=stage, at=now)
        loop.call_soon_threadsafe(transport.write, messages.progress(job.job_id, fraction, stage))

    try:
        result = await loop.run_in_executor(None, runner.run, job, progress)
        transport.write(messages.job_done(job.job_id, result))
    except Exception as ex:  # report every failure to the tray; the audio is kept for a retry
        log.exception("Job %s failed", job.job_id)
        transport.write(messages.job_failed(job.job_id, str(ex) or type(ex).__name__))


def main(pipe_name: str, idle_timeout: float) -> int:
    log.info("Worker pid %d on thread %s", os.getpid(), threading.current_thread().name)
    return asyncio.run(run(pipe_name, idle_timeout))
