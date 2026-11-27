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


def plain_text(segments: Sequence[Segment], layout: str = "Paragraphs") -> str:
    """The words only (no header, no timestamps), for pasting into another app. Both mode keeps the
    speaker labels, so it still reads as a conversation."""
    return format_transcript(segments, layout, "Off", None).strip()


# ---- subtitles (.srt) -------------------------------------------------------------------------

SRT_LINE_CHARS = 42      # common subtitle line length
SRT_MAX_CHARS = 2 * SRT_LINE_CHARS
SRT_MAX_SECONDS = 7.0    # a cue longer than this is split
SRT_MIN_SECONDS = 0.8    # very short cues are stretched (when the next one leaves room)


def format_srt_time(seconds: float) -> str:
    """00:01:02,345"""
    ms = int(round(max(0.0, seconds) * 1000))
    return f"{ms // 3_600_000:02d}:{ms // 60_000 % 60:02d}:{ms // 1000 % 60:02d},{ms % 1000:03d}"


def _wrap(text: str, width: int = SRT_LINE_CHARS) -> list[str]:
    """Greedy word wrap; a single over-long word stays on its own line."""
    lines: list[str] = []
    for word in text.split():
        if lines and len(lines[-1]) + 1 + len(word) <= width:
            lines[-1] += " " + word
        else:
            lines.append(word)
    return lines


def _pieces(text: str) -> list[str]:
    """Splits a segment's text into cue-sized pieces: sentences first, then by words."""
    pieces: list[str] = []
    for sentence in split_sentences(text) or [text.strip()]:
        lines = _wrap(sentence)
        for i in range(0, len(lines), 2):  # two lines per cue
            pieces.append(" ".join(lines[i:i + 2]))
    return [p for p in pieces if p]


def srt_cues(segments: Sequence[Segment]) -> list[tuple[float, float, str]]:
    """(start, end, text) cues in time order. A long segment is split into pieces whose times are
    shared out in proportion to their length; speaker labels (Both mode) prefix each cue."""
    cues: list[tuple[float, float, str]] = []
    for s in sorted((s for s in segments if s.text and s.text.strip()), key=lambda x: (x.start, x.end)):
        text = s.text.strip()
        duration = max(0.0, s.end - s.start)
        pieces = [text] if len(text) <= SRT_MAX_CHARS and duration <= SRT_MAX_SECONDS else _pieces(text)
        total = sum(len(p) for p in pieces) or 1
        t = s.start
        for p in pieces:
            end = t + duration * len(p) / total
            cues.append((t, end, f"[{s.speaker}] {p}" if s.speaker else p))
            t = end
    # Give very short cues time to be read, without running into the next cue.
    for i, (start, end, text) in enumerate(cues):
        limit = cues[i + 1][0] if i + 1 < len(cues) else start + SRT_MIN_SECONDS
        if end - start < SRT_MIN_SECONDS:
            end = max(end, min(start + SRT_MIN_SECONDS, max(limit, end)))
        cues[i] = (start, max(end, start + 0.001), text)
    return cues


def format_srt(segments: Sequence[Segment]) -> str:
    """SubRip subtitles: numbered cues, ``start --> end``, at most two lines of text each."""
    blocks = []
    for n, (start, end, text) in enumerate(srt_cues(segments), 1):
        body = "\n".join(_wrap(text)) if len(text) > SRT_LINE_CHARS else text
        blocks.append(f"{n}\n{format_srt_time(start)} --> {format_srt_time(end)}\n{body}\n")
    return "\n".join(blocks)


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
