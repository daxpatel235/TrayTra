"""Entry point for the frozen TrayTra.Worker.exe (PyInstaller). Same as ``python -m traytra_worker``."""

import sys

from traytra_worker.cli import main

if __name__ == "__main__":
    sys.exit(main())
