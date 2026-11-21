"""Transcript file names (mirror of src/TrayTra.Core/Naming/FileNamer.cs, which the Settings window
uses for its live preview — keep the two in sync; both are unit-tested with the same cases).

Tokens: {date} -> 2026-11-20, {time} -> 21-45-03, {mode} -> mic|device|both, {lang} -> en|hi|hinglish|auto.
"""

from __future__ import annotations

import os
import re
from collections.abc import Callable
from datetime import datetime

DEFAULT_PATTERN = "transcript_{date}_{time}_{mode}"
_INVALID = set('"<>|:*?\\/') | {chr(c) for c in range(32)}
_RESERVED = {"CON", "PRN", "AUX", "NUL"}

_MODE = {"Mic": "mic", "Device": "device", "Both": "both"}
_LANG = {"English": "en", "Hindi": "hi", "Hinglish": "hinglish"}


def mode_token(mode: str) -> str:
    return _MODE.get(mode, "rec")


def language_token(lang: str) -> str:
    return _LANG.get(lang, "auto")


def _replace_ci(text: str, token: str, value: str) -> str:
    return re.sub(re.escape(token), lambda _: value, text, flags=re.IGNORECASE)


def expand(pattern: str, started_local: datetime, mode: str, lang: str) -> str:
    """Expands the pattern into a safe file name WITHOUT extension."""
    if not pattern or not pattern.strip():
        pattern = DEFAULT_PATTERN
    name = _replace_ci(pattern, "{date}", started_local.strftime("%Y-%m-%d"))
    name = _replace_ci(name, "{time}", started_local.strftime("%H-%M-%S"))
    name = _replace_ci(name, "{mode}", mode_token(mode))
    name = _replace_ci(name, "{lang}", language_token(lang))
    return sanitize(name)


def sanitize(name: str) -> str:
    """Replaces characters Windows forbids in file names and trims trailing dots/spaces."""
    result = "".join("_" if c in _INVALID else c for c in name).strip().rstrip(". ")
    if not result:
        result = "transcript"
    stem = result.split(".")[0].upper()
    if stem in _RESERVED or (len(stem) == 4 and stem[:3] in ("COM", "LPT") and stem[3].isdigit()):
        result = "_" + result
    return result[:150]


def make_unique(folder: str, base_name: str, extension: str,
                exists: Callable[[str], bool] = os.path.exists) -> str:
    """name.txt, then name_2.txt, name_3.txt … — every recording gets a NEW file."""
    if not extension.startswith("."):
        extension = "." + extension
    candidate = os.path.join(folder, base_name + extension)
    i = 2
    while exists(candidate):
        candidate = os.path.join(folder, f"{base_name}_{i}{extension}")
        i += 1
    return candidate
