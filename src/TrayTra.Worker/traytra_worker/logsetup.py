"""Daily log files next to the tray's: %LocalAppData%\\TrayTra\\logs\\worker-YYYYMMDD.log, 14 days kept.

Logs contain timings, file paths and errors — never transcript text or audio.
"""

from __future__ import annotations

import glob
import logging
import os
import sys
import time
from datetime import date

KEEP_DAYS = 14

# Serilog level names used in settings.json -> Python levels.
_LEVELS = {
    "verbose": logging.DEBUG,
    "debug": logging.DEBUG,
    "information": logging.INFO,
    "info": logging.INFO,
    "warning": logging.WARNING,
    "error": logging.ERROR,
    "fatal": logging.CRITICAL,
}


def default_logs_dir() -> str:
    base = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
    return os.path.join(base, "TrayTra", "logs")


def parse_level(name: str | None) -> int:
    return _LEVELS.get((name or "").strip().lower(), logging.INFO)


class _DailyFileHandler(logging.Handler):
    """Writes to <dir>/<prefix>-YYYYMMDD.log, switching file at midnight."""

    def __init__(self, folder: str, prefix: str):
        super().__init__()
        self._folder, self._prefix = folder, prefix
        self._day: date | None = None
        self._stream = None

    def emit(self, record: logging.LogRecord) -> None:
        try:
            today = date.today()
            if today != self._day:
                if self._stream:
                    self._stream.close()
                path = os.path.join(self._folder, f"{self._prefix}-{today:%Y%m%d}.log")
                self._stream = open(path, "a", encoding="utf-8")
                self._day = today
            self._stream.write(self.format(record) + "\n")
            self._stream.flush()
        except Exception:
            self.handleError(record)

    def close(self) -> None:
        if self._stream:
            self._stream.close()
            self._stream = None
        super().close()


def initialize(level: str | None, prefix: str = "worker", folder: str | None = None) -> None:
    folder = folder or default_logs_dir()
    os.makedirs(folder, exist_ok=True)
    _prune(folder, prefix)

    fmt = logging.Formatter("%(asctime)s.%(msecs)03d [%(levelname).3s] (%(process)d) %(name)s: %(message)s",
                            "%Y-%m-%d %H:%M:%S")
    handler = _DailyFileHandler(folder, prefix)
    handler.setFormatter(fmt)
    root = logging.getLogger()
    root.handlers.clear()
    root.addHandler(handler)
    if sys.stderr is not None and sys.stderr.isatty():
        console = logging.StreamHandler(sys.stderr)
        console.setFormatter(fmt)
        root.addHandler(console)
    root.setLevel(parse_level(level))


def _prune(folder: str, prefix: str) -> None:
    cutoff = time.time() - KEEP_DAYS * 86400
    for path in glob.glob(os.path.join(folder, f"{prefix}-*.log")):
        try:
            if os.path.getmtime(path) < cutoff:
                os.remove(path)
        except OSError:
            pass
