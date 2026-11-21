"""Command line.

    TrayTra.Worker.exe --pipe <name> [--idle-timeout 60] [--log-level Information]
        Normal mode: started by TrayTra.exe.

    TrayTra.Worker.exe --transcribe <file.wav> [--out folder] [--threads 4] [--vad-threshold 0.5]
                       [--models C:\\ProgramData\\TrayTra\\models]
        Diagnostic: transcribe one WAV with Parakeet v2 (English) without the tray app.
"""

from __future__ import annotations

import argparse
import logging
import os
import sys
from datetime import datetime

from traytra_worker import __version__, logsetup

log = logging.getLogger("traytra_worker")


def _set_low_priority() -> None:
    """Transcription is background work: never compete with what the user is doing."""
    if sys.platform != "win32":
        return
    import ctypes

    BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
    kernel32 = ctypes.windll.kernel32
    kernel32.SetPriorityClass(kernel32.GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS)


def _offline_guard() -> None:
    """Belt and braces for the privacy rule: libraries that could reach the network
    (e.g. Hugging Face hub, used by Whisper loaders in Phase 4) are told to stay offline."""
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(prog="TrayTra.Worker", description="TrayTra transcription worker")
    p.add_argument("--pipe")
    p.add_argument("--idle-timeout", type=float, default=60)
    p.add_argument("--log-level", default="Information")
    p.add_argument("--transcribe", metavar="WAV")
    p.add_argument("--out")
    p.add_argument("--threads", type=int, default=max(1, min(8, (os.cpu_count() or 2) // 2)))
    p.add_argument("--vad-threshold", type=float, default=0.5)
    p.add_argument("--models", default=os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"), "TrayTra", "models"))
    p.add_argument("--version", action="version", version=__version__)
    args = p.parse_args(argv)

    _offline_guard()
    _set_low_priority()
    logsetup.initialize(args.log_level)

    try:
        if args.pipe:
            from traytra_worker import host

            return host.main(args.pipe, args.idle_timeout)
        if args.transcribe:
            return _transcribe_cli(args)
        p.print_help()
        return 2
    except Exception:
        log.exception("Worker failed")
        raise
    finally:
        logging.shutdown()


def _transcribe_cli(args) -> int:
    from traytra_worker.asr import EngineCache
    from traytra_worker.jobs import JobRunner
    from traytra_worker.messages import AudioTrack, ModelSpec, OutputSpec, TranscriptionJob

    wav = os.path.abspath(args.transcribe)
    out = os.path.abspath(args.out or os.path.dirname(wav))
    job = TranscriptionJob(
        job_id="cli",
        mode="Mic",
        started_at=datetime.now().astimezone(),
        tracks=[AudioTrack("Me", wav)],
        language="English",
        model=ModelSpec("parakeet-v2-en", "Parakeet v2", "NemoTransducer",
                        "encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt",
                        "CC-BY-4.0 (NVIDIA)"),
        model_dir=os.path.join(args.models, "parakeet-v2-en"),
        vad_model_path=os.path.join(args.models, "silero-vad", "silero_vad.onnx"),
        vad_threshold=args.vad_threshold,
        num_threads=args.threads,
        output=OutputSpec(folder=out, file_name_pattern="transcript_{date}_{time}_{mode}", include_header=True),
    )

    def progress(fraction: float, stage: str) -> None:
        print(f"\r{stage}: {fraction:5.1%}", end="", file=sys.stderr, flush=True)

    result = JobRunner(EngineCache()).run(job, progress)
    print(file=sys.stderr)
    if result.output_path is None:
        print("No speech found.")
        return 1
    print(f"{result.audio_seconds:.1f} s audio in {result.elapsed_seconds:.1f} s -> {result.output_path}")
    with open(result.output_path, encoding="utf-8") as f:
        print(f.read())
    return 0
