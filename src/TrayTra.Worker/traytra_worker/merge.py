"""Both-mode helpers: combining the mic and device tracks. Pure logic, unit-tested."""

from __future__ import annotations

import re
from dataclasses import replace
from difflib import SequenceMatcher

from traytra_worker.formatter import Segment

_NON_WORD = re.compile(r"[^\w]+", re.UNICODE)

MIN_ECHO_RUN = 3  # words in a row that must match the device audio before they are cut


def _norm(token: str) -> str:
    return _NON_WORD.sub("", token).lower()


def overlap_seconds(a: Segment, b: Segment) -> float:
    return max(0.0, min(a.end, b.end) - max(a.start, b.start))


def drop_echo_duplicates(segments: list[Segment], mic_label: str, device_label: str,
                         min_similarity: float = 0.6, tolerance: float = 1.0) -> list[Segment]:
    """Removes what the microphone picked up from the speakers.

    Without headphones the mic hears the device audio too, so the other side's words would appear
    twice ([Device] and [Me]). For each mic segment that overlaps device speech in time (within
    ``tolerance`` seconds):

    * if most of its words (``min_similarity``) appear in that device speech, it is dropped;
    * otherwise runs of ``MIN_ECHO_RUN``+ words copied from the device speech are cut out, so
      "Can you hear me? Yes, loud and clear." (echo + own answer) keeps only the answer.

    The user's own words don't match the device text and are kept. Real acoustic echo cancellation
    comes in Phase 5; this is the transcript-level safety net.
    """
    device = [s for s in segments if s.speaker == device_label]
    if not device:
        return segments

    result: list[Segment] = []
    for s in segments:
        if s.speaker != mic_label:
            result.append(s)
            continue
        near = [d for d in device if d.start - tolerance < s.end and s.start < d.end + tolerance]
        if not near:
            result.append(s)
            continue

        tokens = s.text.split()
        words = [_norm(t) for t in tokens]
        dev_words = [w for d in near for w in (_norm(t) for t in d.text.split()) if w]
        idx = [i for i, w in enumerate(words) if w]  # positions of real words among tokens
        mic_words = [words[i] for i in idx]
        if not mic_words or not dev_words:
            result.append(s)
            continue

        blocks = SequenceMatcher(None, mic_words, dev_words, autojunk=False).get_matching_blocks()
        matched = sum(b.size for b in blocks)
        if matched / len(mic_words) >= min_similarity:
            continue  # essentially all echo

        cut: set[int] = set()
        for b in blocks:
            if b.size >= MIN_ECHO_RUN:
                cut.update(idx[b.a:b.a + b.size])
        if not cut:
            result.append(s)
            continue
        kept = " ".join(t for i, t in enumerate(tokens) if i not in cut).strip()
        if _norm(kept):
            result.append(replace(s, text=kept[0].upper() + kept[1:]))
    return result
