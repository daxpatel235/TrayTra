"""Turns recognized segments into the .txt transcript (SPEC §5). Pure logic, unit-tested.

Single-track recordings: paragraphs or one sentence per line, optional timestamps.

Multi-track (Both mode): one line per speaker turn, merged by start time::

    [00:00:03] [Device]: Hi, can you hear me?
    [00:00:05] [Me]: Yes, loud and clear.

Lines use "\\n"; the writer converts to Windows line endings.
"""

from __future__ import annotations

import math
import re
from collections.abc import Iterable, Sequence
from dataclasses import dataclass
from datetime import datetime

PARAGRAPH_GAP_SECONDS = 2.5  # a pause at least this long starts a new paragraph / speaker turn

_SENTENCE_END = re.compile(r"(?<=[.!?।])\s+")


@dataclass(frozen=True)
class Segment:
    start: float  # seconds from the start of the recording
    end: float
    text: str
    speaker: str | None = None  # track label in multi-track recordings


@dataclass(frozen=True)
class Header:
    started_local: datetime
    duration_seconds: float
    mode: str
    language: str
    model_name: str


def format_time(seconds: float) -> str:
    """hh:mm:ss (hours always shown — recordings can be long)."""
    s = int(math.floor(max(0.0, seconds)))
    return f"{s // 3600:02d}:{s // 60 % 60:02d}:{s % 60:02d}"


def split_sentences(text: str) -> list[str]:
    """Splits after . ! ? and the Devanagari danda (।), keeping the punctuation."""
    return [s.strip() for s in _SENTENCE_END.split(text.strip()) if s.strip()]


def split_paragraphs(segments: Sequence[Segment]) -> list[list[Segment]]:
    result: list[list[Segment]] = []
    prev: Segment | None = None
    for s in segments:
        if not result or (prev is not None and s.start - prev.end >= PARAGRAPH_GAP_SECONDS):
            result.append([])
        result[-1].append(s)
        prev = s
    return result


def merge_turns(segments: Iterable[Segment]) -> list[Segment]:
    """Sorts by start time and joins consecutive segments of the same speaker into one turn,
    unless a long pause separates them."""
    turns: list[Segment] = []
    for s in sorted(segments, key=lambda x: (x.start, x.end)):
        last = turns[-1] if turns else None
        if last is not None and last.speaker == s.speaker and s.start - last.end < PARAGRAPH_GAP_SECONDS:
            turns[-1] = Segment(last.start, max(last.end, s.end), f"{last.text} {s.text.strip()}", s.speaker)
        else:
            turns.append(Segment(s.start, s.end, s.text.strip(), s.speaker))
    return turns


def format_transcript(segments: Sequence[Segment], layout: str = "Paragraphs", timestamps: str = "Off",
                      header: Header | None = None) -> str:
    """``layout``: Paragraphs | SentencePerLine; ``timestamps``: Off | EveryLine | EveryParagraph."""
    lines: list[str] = []
    if header is not None:
        lines += [
            f"Date:     {header.started_local:%Y-%m-%d %H:%M:%S}",
            f"Duration: {format_time(header.duration_seconds)}",
            f"Mode:     {header.mode}",
            f"Language: {header.language}",
            f"Model:    {header.model_name}",
            "-" * 40,
            "",
        ]

    segs = [s for s in segments if s.text and s.text.strip()]
    if any(s.speaker for s in segs):
        lines += _conversation(segs, layout, timestamps)
    else:
        for i, para in enumerate(split_paragraphs(segs)):
            if i > 0:
                lines.append("")
            lines += _paragraph(para, layout, timestamps)

    return "\n".join(lines).rstrip() + "\n"


def _stamp(s: Segment) -> str:
    return f"[{format_time(s.start)}] "


def _paragraph(para: list[Segment], layout: str, timestamps: str) -> list[str]:
    out: list[str] = []
    if timestamps == "EveryLine" and layout == "Paragraphs":
        # Each recognized chunk becomes its own stamped line.
        out += [_stamp(s) + s.text.strip() for s in para]
    elif timestamps == "EveryLine":
        for s in para:
            out += [_stamp(s) + sentence for sentence in split_sentences(s.text)]
    elif layout == "SentencePerLine":
        sentences = split_sentences(" ".join(s.text.strip() for s in para))
        for i, sentence in enumerate(sentences):
            out.append((_stamp(para[0]) if i == 0 and timestamps == "EveryParagraph" else "") + sentence)
    else:
        prefix = _stamp(para[0]) if timestamps == "EveryParagraph" else ""
        out.append(prefix + " ".join(s.text.strip() for s in para))
    return out


def _conversation(segs: list[Segment], layout: str, timestamps: str) -> list[str]:
    out: list[str] = []
    for turn in merge_turns(segs):
        label = f"[{turn.speaker}]: " if turn.speaker else ""
        stamp = _stamp(turn) if timestamps != "Off" else ""
        if layout == "SentencePerLine":
            for i, sentence in enumerate(split_sentences(turn.text)):
                first_or_every = i == 0 or timestamps == "EveryLine"
                out.append((stamp if first_or_every else "") + label + sentence)
        else:
            out.append(stamp + label + turn.text)
    return out
