"""Runs the real worker process against an in-test named-pipe server: hello -> idle -> exit."""

import asyncio
import json
import os
import subprocess
import sys
import uuid

import pytest

WORKER_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

pytestmark = pytest.mark.skipif(sys.platform != "win32", reason="named pipes are Windows-only")


class _Server(asyncio.Protocol):
    def __init__(self, lines: asyncio.Queue):
        self.lines, self.buf, self.transport = lines, b"", None

    def connection_made(self, transport):
        self.transport = transport

    def data_received(self, data):
        self.buf += data
        while b"\n" in self.buf:
            line, self.buf = self.buf.split(b"\n", 1)
            self.lines.put_nowait(json.loads(line))

    def connection_lost(self, exc):
        self.lines.put_nowait(None)


async def _scenario(tmp_path):
    loop = asyncio.get_running_loop()
    name = f"TrayTra.Test.{uuid.uuid4().hex}"
    lines: asyncio.Queue = asyncio.Queue()
    proto = _Server(lines)
    servers = await loop.start_serving_pipe(lambda: proto, rf"\\.\pipe\{name}")
    env = dict(os.environ, LOCALAPPDATA=str(tmp_path))  # keep test logs out of the real log folder
    proc = subprocess.Popen([sys.executable, "-m", "traytra_worker", "--pipe", name, "--idle-timeout", "0.5"],
                            cwd=WORKER_DIR, env=env)
    try:
        hello = await asyncio.wait_for(lines.get(), 30)
        # (A venv's python.exe is a launcher that starts the real interpreter as a child, so the pid
        # in hello can differ from proc.pid; the tray therefore tracks the pid from hello.)
        assert hello["type"] == "hello" and hello["ProcessId"] > 0 and hello["Version"]

        # An unknown message is ignored, not fatal.
        proto.transport.write(b'{"type":"something-new"}\n')

        idle = await asyncio.wait_for(lines.get(), 10)
        assert idle["type"] == "idle"

        proto.transport.write(b'{"type":"exit"}\n')
        code = await asyncio.wait_for(loop.run_in_executor(None, proc.wait), 10)
        assert code == 0
        assert os.path.isdir(os.path.join(tmp_path, "TrayTra", "logs"))
    finally:
        if proc.poll() is None:
            proc.kill()
        for s in servers:
            s.close()


def test_worker_handshake_idle_and_exit(tmp_path):
    asyncio.run(_scenario(tmp_path))


MODELS = os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"), "TrayTra", "models")
HAVE_MODELS = os.path.isfile(os.path.join(MODELS, "parakeet-v2-en", "encoder.int8.onnx")) and \
    os.path.isfile(os.path.join(MODELS, "silero-vad", "silero_vad.onnx"))


async def _job_scenario(tmp_path):
    import wave

    wav = tmp_path / "silence.wav"
    with wave.open(str(wav), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(16000)
        w.writeframes(b"\0\0" * 16000 * 3)

    with open(os.path.join(os.path.dirname(__file__), "..", "..", "..", "tests", "protocol", "start-job.json"),
              encoding="utf-8") as f:
        msg = json.load(f)
    job = msg["Job"]
    job.update(Mode="Mic", Tracks=[{"Label": "Me", "WavPath": str(wav), "Source": "Mic"}],
               ModelDir=os.path.join(MODELS, "parakeet-v2-en"),
               VadModelPath=os.path.join(MODELS, "silero-vad", "silero_vad.onnx"), NumThreads=2)
    job["Output"]["Folder"] = str(tmp_path / "out")

    loop = asyncio.get_running_loop()
    name = f"TrayTra.Test.{uuid.uuid4().hex}"
    lines: asyncio.Queue = asyncio.Queue()
    proto = _Server(lines)
    servers = await loop.start_serving_pipe(lambda: proto, rf"\\.\pipe\{name}")
    env = dict(os.environ, LOCALAPPDATA=str(tmp_path))
    proc = subprocess.Popen([sys.executable, "-m", "traytra_worker", "--pipe", name, "--idle-timeout", "0"],
                            cwd=WORKER_DIR, env=env)
    try:
        assert (await asyncio.wait_for(lines.get(), 30))["type"] == "hello"
        proto.transport.write((json.dumps(msg) + "\n").encode())
        stages = []
        while True:
            m = await asyncio.wait_for(lines.get(), 120)
            if m["type"] == "progress":
                stages.append(m["Stage"])
                continue
            break
        assert m["type"] == "job-done", m
        assert m["Result"]["OutputPath"] is None  # silence: no file is written
        assert abs(m["Result"]["AudioSeconds"] - 3.0) < 0.01
        assert "Loading model" in stages
        assert not os.path.exists(tmp_path / "out") or not os.listdir(tmp_path / "out")
        proto.transport.write(b'{"type":"exit"}\n')
        assert await asyncio.wait_for(loop.run_in_executor(None, proc.wait), 10) == 0
    finally:
        if proc.poll() is None:
            proc.kill()
        for s in servers:
            s.close()


@pytest.mark.skipif(not HAVE_MODELS, reason="models not installed (tools/get-models.ps1)")
def test_worker_runs_a_real_job_over_the_pipe(tmp_path):
    asyncio.run(_job_scenario(tmp_path))


def _wav_header() -> bytes:
    import struct
    return (b"RIFF" + struct.pack("<I", 36) + b"WAVE" + b"fmt " +
            struct.pack("<IHHIIHH", 16, 1, 1, 16000, 32000, 2, 16) + b"data" + struct.pack("<I", 0))


async def _live_scenario(tmp_path, cancel: bool):
    """A recording that is still being written: the job follows the file until finish/cancel."""
    wav = tmp_path / "mic.wav"
    rec = open(wav, "wb")
    rec.write(_wav_header() + b"\0\0" * 16000)  # 1 s so far
    rec.flush()

    with open(os.path.join(os.path.dirname(__file__), "..", "..", "..", "tests", "protocol", "start-job.json"),
              encoding="utf-8") as f:
        msg = json.load(f)
    job = msg["Job"]
    job.update(Mode="Mic", Live=True, Tracks=[{"Label": "Me", "WavPath": str(wav), "Source": "Mic"}],
               ModelDir=os.path.join(MODELS, "parakeet-v2-en"),
               VadModelPath=os.path.join(MODELS, "silero-vad", "silero_vad.onnx"), NumThreads=2)
    job["Output"]["Folder"] = str(tmp_path / "out")

    loop = asyncio.get_running_loop()
    name = f"TrayTra.Test.{uuid.uuid4().hex}"
    lines: asyncio.Queue = asyncio.Queue()
    proto = _Server(lines)
    servers = await loop.start_serving_pipe(lambda: proto, rf"\\.\pipe\{name}")
    proc = subprocess.Popen([sys.executable, "-m", "traytra_worker", "--pipe", name, "--idle-timeout", "0"],
                            cwd=WORKER_DIR, env=dict(os.environ, LOCALAPPDATA=str(tmp_path)))
    try:
        assert (await asyncio.wait_for(lines.get(), 30))["type"] == "hello"
        proto.transport.write((json.dumps(msg) + "\n").encode())
        for _ in range(3):  # the "recording" goes on while the worker follows it
            await asyncio.sleep(0.5)
            rec.write(b"\0\0" * 16000)
            rec.flush()
        rec.close()  # recording stopped: file complete
        kind = "cancel-job" if cancel else "finish-job"
        proto.transport.write((json.dumps({"type": kind, "JobId": job["JobId"]}) + "\n").encode())

        while (m := await asyncio.wait_for(lines.get(), 120))["type"] == "progress":
            pass
        if cancel:
            assert m == {"type": "job-cancelled", "JobId": job["JobId"]}
            os.remove(wav)  # the worker released the file, so the tray can delete the session
        else:
            assert m["type"] == "job-done", m
            assert abs(m["Result"]["AudioSeconds"] - 4.0) < 0.01  # all audio, including what came last
        proto.transport.write(b'{"type":"exit"}\n')
        assert await asyncio.wait_for(loop.run_in_executor(None, proc.wait), 10) == 0
    finally:
        if not rec.closed:
            rec.close()
        if proc.poll() is None:
            proc.kill()
        for s in servers:
            s.close()


@pytest.mark.skipif(not HAVE_MODELS, reason="models not installed (tools/get-models.ps1)")
def test_live_job_follows_the_recording_until_finish(tmp_path):
    asyncio.run(_live_scenario(tmp_path, cancel=False))


@pytest.mark.skipif(not HAVE_MODELS, reason="models not installed (tools/get-models.ps1)")
def test_live_job_is_cancelled_when_the_recording_is_discarded(tmp_path):
    asyncio.run(_live_scenario(tmp_path, cancel=True))
