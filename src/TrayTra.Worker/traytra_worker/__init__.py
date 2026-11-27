"""TrayTra transcription worker.

Started on demand by TrayTra.exe, talks to it over a per-user named pipe (newline-delimited JSON,
see ``messages.py``), transcribes recordings fully offline and exits when idle.

Privacy: this process never opens a network connection. It only reads WAV files and local model
files and writes transcripts.
"""

__version__ = "0.2.1"
