"""Custom words: fixes the user's own names and terms in the recognized text (SPEC §5).

The tray sends the rules already parsed (src/TrayTra.Core/Text/CustomWords.cs), one per entry:

* a plain word or phrase, ``TrayTra``: From == To, so only the spelling/capitals are fixed
  ("traytra", "TRAYTRA" -> "TrayTra");
* a replacement, ``tray tra => TrayTra``: what the model writes -> what you want.

Matching is case-insensitive, on whole words, and any run of spaces in a rule matches any run of
whitespace in the text. All rules are applied in ONE pass, longest first, so a replacement is never
replaced again by another rule. When the matched text starts a sentence with a capital and the
replacement is all lower case, the replacement gets a capital too ("Gonna go" -> "Going to go").
"""

from __future__ import annotations

import re
from collections.abc import Iterable, Sequence
from dataclasses import dataclass

# Word characters for the boundary check: \w plus the Devanagari block, whose vowel signs and virama
# are not \w in Python (see formatter / the loop filter).
_WORD = r"\wऀ-ॿ"
_SPACES = re.compile(r"\s+")


@dataclass(frozen=True)
class Rule:
    source: str  # what to find ("From" on the wire)
    target: str  # what to write ("To")


def _key(text: str) -> str:
    return _SPACES.sub(" ", text.strip()).casefold()


class Corrector:
    """Compiled rules. ``Corrector([]).apply(t) == t``."""

    def __init__(self, rules: Iterable[Rule]):
        self._targets: dict[str, str] = {}
        for r in rules:
            key = _key(r.source)
            if key and r.target.strip() and key not in self._targets:  # the first rule for a phrase wins
                self._targets[key] = _SPACES.sub(" ", r.target.strip())
        if not self._targets:
            self._pattern = None
            return
        # Longest first, so "new york city" wins over "new york".
        alternatives = sorted(self._targets, key=len, reverse=True)
        body = "|".join(r"\s+".join(re.escape(part) for part in a.split(" ")) for a in alternatives)
        self._pattern = re.compile(rf"(?<![{_WORD}])(?:{body})(?![{_WORD}])", re.IGNORECASE)

    def __bool__(self) -> bool:
        return self._pattern is not None

    def apply(self, text: str) -> str:
        if self._pattern is None or not text:
            return text
        return self._pattern.sub(self._replace, text)

    def _replace(self, m: re.Match[str]) -> str:
        found = m.group(0)
        target = self._targets.get(_key(found), found)
        if found[:1].isupper() and target[:1].islower() and target == target.lower():
            target = target[:1].upper() + target[1:]
        return target


def from_wire(items: Sequence[dict] | None) -> list[Rule]:
    """``[{"From": "...", "To": "..."}]`` as written by the tray; bad entries are skipped."""
    rules: list[Rule] = []
    for item in items or []:
        if isinstance(item, dict):
            source, target = item.get("From"), item.get("To")
            if isinstance(source, str) and isinstance(target, str):
                rules.append(Rule(source, target))
    return rules
