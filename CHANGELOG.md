# Changelog

All notable changes to TrayTra. Versions follow [Semantic Versioning](https://semver.org/).

## [0.1.0] - 2026-11-21

First release, for Windows 10 and 11 on x64 and Windows 11 on ARM, with a separate setup
for each (macOS and Linux versions are planned). Offline
speech-to-text in the system tray: nothing you say or play is sent anywhere; the internet is only
used by the installer to download the speech model.

### Recording
- **Mic** (`Ctrl+Alt+M`, push-to-talk), **Device** — what the PC plays, e.g. calls and videos
  (`Ctrl+Alt+D`, toggle) — and **Both** as two separate tracks (`Ctrl+Alt+B`, toggle).
- Toggle, push-to-talk or smart behaviour per mode; presses shorter than 0.5 s are ignored.
- Pause / resume (`Ctrl+Alt+P`) releases the microphone and output while paused.
- Cancel & discard (`Ctrl+Alt+X`), open last transcript (`Ctrl+Alt+O`), pause all shortcuts
  (`Ctrl+Alt+F12`). Shortcut conflicts with other apps are detected.
- Follows the Windows default microphone and output, also when they change mid-recording.
- Auto-stop after 10 minutes of silence (configurable), optional maximum length.
- Crash recovery: unfinished recordings are offered for transcription at the next start.

### Transcription and output
- English with NVIDIA Parakeet TDT 0.6B v2 (int8) and Silero VAD, on the CPU.
- A new `.txt` file for every recording in `Documents\Transcripts` (folder and name pattern configurable).
- Both mode merges the two tracks by time with `[Me]` / `[Device]` labels (names editable) and
  removes words the microphone picked up from the speakers.
- Paragraphs or one sentence per line, optional timestamps and header.
- After saving: notification (click to open), optional open file and copy to clipboard.

### App
- TrayTra logo (two interlocked T's in blue) for the app, tray, Settings window and installer.
- Tray icon with status (logo when idle; red mic, blue device, purple both, orange transcribing) and menu.
- Settings window (Light / Dark / follow Windows), start with Windows.
- Installer: downloads and verifies the English model, optional autostart and desktop shortcut;
  the uninstaller asks whether to keep the models and settings.
