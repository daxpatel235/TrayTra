"""Command line.

    TrayTra.Worker.exe --pipe <name> [--idle-timeout 60] [--log-level Information]
        Normal mode: started by TrayTra.exe.

    TrayTra.Worker.exe --transcribe <file.wav> [--model parakeet-v2-en] [--out folder] [--threads 4]
                       [--vad-threshold 0.5] [--models <models folder>]
        Diagnostic: transcribe one WAV without the tray app. --model is one of CLI_MODELS
        (default: Parakeet v2, English).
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
    """Transcription is background work: never compete with what the user is doing. With a lower
    priority the worker still gets every idle core, and the OS hands the CPU to the user's apps first.
    Recording runs in the tray app at normal priority, so audio is never affected."""
    try:
        if sys.platform == "win32":
            import ctypes
            from ctypes import wintypes

            BELOW_NORMAL_PRIORITY_CLASS = 0x00004000
            kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
            # Types must be declared: by default ctypes truncates the pseudo-handle -1 to a 32-bit int
            # and SetPriorityClass then fails with ERROR_INVALID_HANDLE, silently.
            kernel32.GetCurrentProcess.restype = wintypes.HANDLE
            kernel32.SetPriorityClass.argtypes = (wintypes.HANDLE, wintypes.DWORD)
            kernel32.SetPriorityClass.restype = wintypes.BOOL
            if not kernel32.SetPriorityClass(kernel32.GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS):
                log.warning("Could not lower the worker's priority (Windows error %d)", ctypes.get_last_error())
        else:
            os.nice(10)  # macOS / Linux: the same idea (0 = normal, 19 = lowest)
    except OSError:
        log.warning("Could not lower the worker's priority", exc_info=True)


def _offline_guard() -> None:
    """Belt and braces for the privacy rule: libraries that could reach the network
    (e.g. Hugging Face hub, used by Whisper loaders in Phase 4) are told to stay offline."""
    os.environ["HF_HUB_OFFLINE"] = "1"
    os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
    os.environ["TRANSFORMERS_OFFLINE"] = "1"


def default_models_dir() -> str:
    """Same folders as AppPaths.DefaultModelsRoot in TrayTra.Core."""
    if sys.platform == "win32":
        return os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"), "TrayTra", "models")
    if sys.platform == "darwin":
        return os.path.expanduser("~/Library/Application Support/TrayTra/models")
    return os.path.join(os.environ.get("XDG_DATA_HOME", os.path.expanduser("~/.local/share")), "TrayTra", "models")


# Models the diagnostic command line can use: (language, kind, file roles, Whisper language).
# Mirrors src/TrayTra.Core/Models/models.json (test_cli_models_match_the_catalog keeps them in sync).
CLI_MODELS: dict[str, dict] = {
    "parakeet-v2-en": dict(name="Parakeet v2", language="English", kind="NemoTransducer",
                           encoder="encoder.int8.onnx", decoder="decoder.int8.onnx", joiner="joiner.int8.onnx",
                           tokens="tokens.txt"),
    "indicconformer-hi": dict(name="IndicConformer Hindi", language="Hindi", kind="NemoCtc",
                              model="model.int8.onnx", tokens="tokens.txt"),
    "hinglish-apex": dict(name="Hinglish Apex", language="Hinglish", kind="Whisper",
                          encoder="encoder.int8.onnx", decoder="decoder.int8.onnx", tokens="tokens.txt",
                          whisper_language="en"),
    "whisper-turbo": dict(name="Whisper turbo", language="Auto", kind="Whisper",
                          encoder="turbo-encoder.int8.onnx", decoder="turbo-decoder.int8.onnx",
                          tokens="turbo-tokens.txt", whisper_language=""),
}


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(prog="TrayTra.Worker", description="TrayTra transcription worker")
    p.add_argument("--pipe")
    p.add_argument("--idle-timeout", type=float, default=60)
    p.add_argument("--log-level", default="Information")
    p.add_argument("--transcribe", metavar="WAV")
    p.add_argument("--out")
    p.add_argument("--threads", type=int, default=max(1, min(8, (os.cpu_count() or 2) // 2)))
    p.add_argument("--vad-threshold", type=float, default=0.5)
    p.add_argument("--model", choices=sorted(CLI_MODELS), default="parakeet-v2-en")
    p.add_argument("--models", default=default_models_dir())
    p.add_argument("--version", action="version", version=__version__)
    args = p.parse_args(argv)

    _offline_guard()
    logsetup.initialize(args.log_level)
    _set_low_priority()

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
    m = CLI_MODELS[args.model]
    job = TranscriptionJob(
        job_id="cli",
        mode="Mic",
        started_at=datetime.now().astimezone(),
        tracks=[AudioTrack("Me", wav)],
        language=m["language"],
        model=ModelSpec(args.model, m["name"], m["kind"], m.get("encoder", ""), m.get("decoder", ""),
                        m.get("joiner", ""), m["tokens"], "", model=m.get("model", ""),
                        whisper_language=m.get("whisper_language", "")),
        model_dir=os.path.join(args.models, args.model),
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
