"""Pipe protocol shared with TrayTra.exe (mirror of src/TrayTra.Core/Ipc/Messages.cs).

Wire format: one UTF-8 JSON object per line, discriminated by ``"type"``, which must be the FIRST
property (System.Text.Json requires that for polymorphic reads). Property names are PascalCase and
enums are strings, exactly as the C# side writes them.

    tray -> worker : start-job, exit
    worker -> tray : hello, progress, job-done, job-failed, idle

Idle protocol: after the idle timeout the worker sends ``idle`` and keeps waiting; the tray replies
``exit`` (nothing queued) or ``start-job``. The worker never exits on its own while connected.
"""

from __future__ import annotations

import json
from dataclasses import dataclass, field
from datetime import datetime
from typing import Any


@dataclass(frozen=True)
class ModelSpec:
    id: str
    display_name: str
    kind: str  # "NemoTransducer" | "Whisper"
    encoder: str
    decoder: str
    joiner: str
    tokens: str
    license: str

    @staticmethod
    def from_wire(d: dict[str, Any]) -> ModelSpec:
        return ModelSpec(
            id=d["Id"],
            display_name=d.get("DisplayName", d["Id"]),
            kind=d["Kind"],
            encoder=d.get("Encoder", ""),
            decoder=d.get("Decoder", ""),
            joiner=d.get("Joiner", "") or "",
            tokens=d.get("Tokens", ""),
            license=d.get("License", ""),
        )


@dataclass(frozen=True)
class AudioTrack:
    label: str  # speaker label in merged output, e.g. "Me" or "Device"
    wav_path: str
    source: str = "Mic"  # Mic | Device — what was captured


@dataclass(frozen=True)
class OutputSpec:
    folder: str
    file_name_pattern: str
    include_header: bool = False
    timestamps: str = "Off"  # Off | EveryLine | EveryParagraph
    layout: str = "Paragraphs"  # Paragraphs | SentencePerLine


@dataclass(frozen=True)
class TranscriptionJob:
    job_id: str
    mode: str  # Mic | Device | Both
    started_at: datetime  # timezone-aware
    tracks: list[AudioTrack]
    language: str  # Auto | English | Hindi | Hinglish
    model: ModelSpec
    model_dir: str
    vad_model_path: str
    output: OutputSpec
    vad_threshold: float = 0.5
    num_threads: int = 4

    @staticmethod
    def from_wire(d: dict[str, Any]) -> TranscriptionJob:
        out = d["Output"]
        return TranscriptionJob(
            job_id=d["JobId"],
            mode=d["Mode"],
            started_at=datetime.fromisoformat(d["StartedAt"]),
            tracks=[AudioTrack(t["Label"], t["WavPath"], t.get("Source", "Mic")) for t in d["Tracks"]],
            language=d["Language"],
            model=ModelSpec.from_wire(d["Model"]),
            model_dir=d["ModelDir"],
            vad_model_path=d["VadModelPath"],
            vad_threshold=float(d.get("VadThreshold", 0.5)),
            num_threads=int(d.get("NumThreads", 4)),
            output=OutputSpec(
                folder=out["Folder"],
                file_name_pattern=out["FileNamePattern"],
                include_header=bool(out.get("IncludeHeader", False)),
                timestamps=out.get("Timestamps", "Off"),
                layout=out.get("Layout", "Paragraphs"),
            ),
        )


@dataclass
class TranscriptionResult:
    output_path: str | None = None  # None when no speech was found (nothing is written)
    preview: str = ""
    audio_seconds: float = 0.0
    elapsed_seconds: float = 0.0
    segment_count: int = 0

    def to_wire(self) -> dict[str, Any]:
        return {
            "OutputPath": self.output_path,
            "Preview": self.preview,
            "AudioSeconds": self.audio_seconds,
            "ElapsedSeconds": self.elapsed_seconds,
            "SegmentCount": self.segment_count,
        }


# ---- messages -------------------------------------------------------------------------------


@dataclass(frozen=True)
class StartJob:
    job: TranscriptionJob


@dataclass(frozen=True)
class Exit:
    pass


@dataclass(frozen=True)
class Unknown:
    type: str
    raw: dict[str, Any] = field(default_factory=dict)


def parse(line: str) -> StartJob | Exit | Unknown:
    """Parses one line received from the tray."""
    d = json.loads(line)
    kind = d.get("type")
    if kind == "start-job":
        return StartJob(TranscriptionJob.from_wire(d["Job"]))
    if kind == "exit":
        return Exit()
    return Unknown(str(kind), d)


def _line(kind: str, **props: Any) -> bytes:
    # "type" first, then the payload — see the module docstring.
    return (json.dumps({"type": kind, **props}, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")


def hello(process_id: int, version: str) -> bytes:
    return _line("hello", ProcessId=process_id, Version=version)


def progress(job_id: str, fraction: float, stage: str) -> bytes:
    return _line("progress", JobId=job_id, Fraction=fraction, Stage=stage)


def job_done(job_id: str, result: TranscriptionResult) -> bytes:
    return _line("job-done", JobId=job_id, Result=result.to_wire())


def job_failed(job_id: str, error: str) -> bytes:
    return _line("job-failed", JobId=job_id, Error=error)


def idle() -> bytes:
    return _line("idle")
