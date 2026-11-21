<img src="assets/icons/logo.png" alt="TrayTra logo" width="96" align="right">

# TrayTra

Offline speech-to-text that lives in your system tray. Press a shortcut, speak (or play a
call/video), and a new transcript file appears in `Documents\Transcripts`. Everything runs on your
computer: no audio or text is sent anywhere by TrayTra. See [SPEC.md](SPEC.md) for the full specification.

| Platform | Status |
|---|---|
| Windows 10 (2004+) and 11, x64 (Intel / AMD) | Available |
| Windows 11 on ARM (ARM64, e.g. Snapdragon) | Available |
| macOS | Planned |
| Linux | Planned |

**Version 0.1.0 — first release.** Mic, Device (system audio) and Both recording; push-to-talk /
toggle / smart; pause / resume; cancel; crash recovery; English transcription with NVIDIA Parakeet
TDT 0.6B v2 + Silero VAD; Both-mode transcripts merged by time with `[Me]` / `[Device]` labels.
See [CHANGELOG.md](CHANGELOG.md).

**Download (Windows):** from the GitHub *Releases* page, get the setup for your PC and run it:

| Your PC | Setup |
|---|---|
| Windows 10 / 11, Intel or AMD (x64) | `TrayTra-Setup-0.1.0-x64.exe` |
| Windows 11 on ARM (ARM64) | `TrayTra-Setup-0.1.0-arm64.exe` |

Not sure? *Settings* → *System* → *About* → *System type* says "x64-based processor" or
"ARM-based processor".

## Architecture

| Part | Language | Why |
|---|---|---|
| `TrayTra.exe` — tray, menu, shortcuts, recording, Settings window, job queue | C# / .NET 10, WPF | Always running: low-level keyboard hook, WASAPI capture, Fluent UI, ~35 MB RAM idle |
| Transcription worker — models, VAD, merge, output | Python 3.12 | The Hindi / Hinglish / Whisper models (Phase 4) are only first-class in Python; runs on Windows, macOS and Linux |
| Shared logic (`TrayTra.Core`) — settings, naming, shortcuts, recovery, IPC | C# / .NET 10 | Plain .NET with no Windows dependencies, shared by every platform |

The Windows-specific parts (tray UI, keyboard hook, WASAPI recording, toasts, installer) are kept
separate from the shared logic and the worker, so the macOS and Linux versions reuse everything
else.

The tray never loads a model. It starts the worker when there is something to transcribe, talks to
it over a per-user named pipe (newline-delimited JSON; contract in
[tests/protocol/start-job.json](tests/protocol/start-job.json)), and the worker exits after 60 s idle.
For release, the worker is frozen with PyInstaller into `worker\TrayTra.Worker.exe`, so users don't
need Python installed.

## Requirements (Windows build)

- Windows 10 2004+ or Windows 11, x64 or ARM64
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`winget install Microsoft.DotNet.SDK.10`)
- Python 3.12 for the PC's CPU, x64 or ARM64 (`winget install Python.Python.3.12`)
- About 1 GB free disk space for the English model

## First-time setup

From the repo root:

```powershell
# 1. Speech models (Parakeet v2 int8 ≈ 460 MB + Silero VAD) → C:\ProgramData\TrayTra\models\
#    Downloads from the official sherpa-onnx GitHub releases, verifies SHA-256, resumes if interrupted.
powershell -ExecutionPolicy Bypass -File tools\get-models.ps1

# 2. Python worker environment (.venv with pinned numpy, sherpa-onnx, pytest, PyInstaller)
powershell -ExecutionPolicy Bypass -File tools\setup-dev.ps1
```

## Build, test, run

```powershell
dotnet build TrayTra.sln -c Debug
dotnet test tests\TrayTra.Tests\TrayTra.Tests.csproj          # C# tests (tray + shared logic)
cd src\TrayTra.Worker; ..\..\.venv\Scripts\python.exe -m pytest; cd ..\..   # Python worker tests
.\artifacts\app\Debug\TrayTra.exe
```

A **Debug** build runs the worker straight from `src\TrayTra.Worker` using `.venv` (Python edits apply
on the next transcription, no rebuild).

**Release** build (the installed layout, no Python needed):

```powershell
dotnet build TrayTra.sln -c Release
powershell -ExecutionPolicy Bypass -File tools\build-worker.ps1 -Configuration Release
.\artifacts\app\Release\TrayTra.exe
```

`build-worker.ps1` writes `artifacts\app\Release\worker\TrayTra.Worker.exe` (≈ 75 MB with Python,
NumPy, sherpa-onnx and ONNX Runtime).

## Build the installer (setup .exe)

Needs Inno Setup 6 (`winget install JRSoftware.InnoSetup`) and the `.venv` from `tools\setup-dev.ps1`.

```powershell
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1              # this PC's CPU
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1 -Arch arm64 -WorkerDir <arm64 worker folder>
```

Output: `artifacts\installer\TrayTra-Setup-<version>-<arch>.exe` (≈ 67 MB), one setup per CPU:
`x64` or `arm64`. The version comes from `<Version>` in `Directory.Build.props`. The .NET app
cross-compiles, but the frozen Python worker must be built on a PC with the same CPU, so an ARM64
setup built on an x64 PC needs a worker folder from an ARM64 PC (GitHub Actions does this for you).
The script checks that both executables match the chosen CPU. The setup:

- installs a self-contained TrayTra (includes the .NET runtime and the frozen Python worker, so
  nothing else has to be installed) into `C:\Program Files\TrayTra\`;
- downloads the English model (≈ 465 MB) from the official sherpa-onnx GitHub releases, checks its
  SHA-256, and installs it into `C:\ProgramData\TrayTra\models\` (skipped if already there);
- offers *Start with Windows* and a desktop shortcut, and starts TrayTra at the end;
- on uninstall, asks whether to also delete the models, settings and logs (transcripts are kept).

The installer is not code-signed yet, so Windows SmartScreen shows "Windows protected your PC" →
*More info* → *Run anyway*.

## CI and releases (GitHub Actions)

- **CI** ([.github/workflows/ci.yml](.github/workflows/ci.yml)): every push to `main` and every pull
  request builds the solution and runs the C# and Python tests natively on x64 (`windows-latest`)
  and ARM64 (`windows-11-arm`) Windows. Tests that need the speech models are skipped there.
- **Release** ([.github/workflows/release.yml](.github/workflows/release.yml)): pushing a tag
  `vX.Y.Z` checks that the tag matches the version in the code and that `CHANGELOG.md` has a
  `## [X.Y.Z]` section, runs all tests on x64 and ARM64, builds the worker on each, then builds
  `TrayTra-Setup-X.Y.Z-x64.exe` and `TrayTra-Setup-X.Y.Z-arm64.exe` and publishes a GitHub Release
  with both setups, their SHA-256 and the changelog section as release notes.

To make a release:

```powershell
powershell -ExecutionPolicy Bypass -File tools\set-version.ps1 -Version X.Y.Z   # all version strings
# add a "## [X.Y.Z] - YYYY-MM-DD" section to CHANGELOG.md
git commit -am "Release vX.Y.Z"
git tag vX.Y.Z
git push origin main vX.Y.Z
```

## Using it

| Action | Default |
|---|---|
| Dictate from the microphone (push-to-talk: hold, speak, release) | `Ctrl+Alt+M` |
| Record what the PC plays — calls, videos (toggle) | `Ctrl+Alt+D` |
| Record mic + PC sound as two tracks (toggle) | `Ctrl+Alt+B` |
| Pause / resume the recording | `Ctrl+Alt+P` |
| Cancel & discard the recording | `Ctrl+Alt+X` |
| Open the last transcript | `Ctrl+Alt+O` |
| Pause / resume all shortcuts | `Ctrl+Alt+F12` |

- Push-to-talk presses shorter than 0.5 s are ignored. Only one recording at a time.
- Tray icon: the TrayTra logo (blue on white) when idle; red while recording the mic, blue for
  device, purple for both, orange while transcribing.
- **Device mode** records the Windows default output (followed if you switch to headphones
  mid-recording) or the output chosen in the tray menu → *Capture From* / Settings → Audio. While
  nothing plays, silence is recorded, so timestamps stay right.
- **Both mode** transcribes the mic and device tracks separately and merges them by time:
  ```
  [00:00:03] [Device]: Hi, can you hear me?
  [00:00:05] [Me]: Yes, loud and clear.
  ```
  Labels are editable (Settings → Transcription). Without headphones the mic also hears the
  speakers; words the mic picked up from the device audio are removed from the `[Me]` lines.
- **Pause** releases the microphone/output (the Windows mic indicator turns off); paused time is not
  part of the recording.
- **Crash recovery:** if TrayTra was closed or crashed during a recording, or a transcription failed,
  the audio is kept. At the next start a notification offers *Transcribe* / *Delete*, and the tray
  menu shows *Unfinished Recordings*.
- **Settings:** tray menu → *Settings…* (or `TrayTra.exe --settings`).

Diagnostic: transcribe any WAV (any rate/channels) without the tray app:

```powershell
cd src\TrayTra.Worker; ..\..\.venv\Scripts\python.exe -m traytra_worker --transcribe some.wav [--out folder] [--threads 4]
# or, after build-worker.ps1:  artifacts\app\Release\worker\TrayTra.Worker.exe --transcribe some.wav
```

## Where things are

| What | Where |
|---|---|
| Transcripts | `Documents\Transcripts\` (see the OneDrive note below) |
| Settings, recent list | `%AppData%\TrayTra\settings.json`, `state.json` |
| Logs (14 days) | `%LocalAppData%\TrayTra\logs\` (`traytra-*.log`, `worker-*.log`) |
| Recordings in progress | `%LocalAppData%\TrayTra\recording-temp\` (deleted after transcription) |
| Models | `C:\ProgramData\TrayTra\models\` |

> **OneDrive:** if Windows backs up your Documents folder to OneDrive, `Documents\Transcripts` is
> synced to the cloud by OneDrive. Choose a folder outside OneDrive in Settings → Output if
> transcripts must stay on this PC.

## Source layout

```
src/TrayTra/            Tray app (WPF): tray icon & menu, keyboard hook, recording, job queue
  Audio/                TrackRecorder (WASAPI mic / loopback → 16 kHz WAV on disk), device lookup
  Hotkeys/              Low-level keyboard hook, shortcut manager
  Jobs/                 Worker launch (WorkerLocator) + named-pipe connection, sequential job queue
  Platform/             Win32 interop, single instance, toast notifications, shell helpers
  Recording/            Recording lifecycle (modes, pause, auto-stop, recovery), session folders
  Settings/             Settings window
  Tray/                 Tray icon rendering, menu, app wiring (TrayController)
src/TrayTra.Core/       Shared C#: settings, IPC messages, file naming, shortcuts, timeline, recovery
src/TrayTra.Worker/     Python worker (package traytra_worker): WAV reader, Silero VAD, Parakeet
                        (sherpa-onnx), Both-mode merge, formatting, output; tests/ (pytest)
tests/TrayTra.Tests/    xUnit tests for all non-UI C# logic
tests/protocol/         Pipe contract shared by the C# and Python tests
tools/                  setup-dev.ps1, get-models.ps1, build-worker.ps1, build-installer.ps1,
                        set-version.ps1, make-icons.ps1
installer/              Inno Setup script (TrayTra.iss) and third-party notices
.github/workflows/      CI (build + tests) and release (setup .exe → GitHub Release)
assets/icons/           app.ico, logo.png, installer images (all drawn by tools/make-icons.ps1)
```

## License

TrayTra is released under the [MIT License](LICENSE).

## Third-party licenses & credits

- NVIDIA Parakeet TDT 0.6B v2: CC-BY-4.0 (attribution: NVIDIA)
- Silero VAD: MIT
- sherpa-onnx (k2-fsa): Apache-2.0
- ONNX Runtime: MIT
- NAudio: MIT
- H.NotifyIcon: MIT
- Windows Community Toolkit: MIT
- Serilog: Apache-2.0
- Python: PSF License · NumPy: BSD-3-Clause
- PyInstaller (packaging): GPL-2.0 with the bootloader exception, which allows shipping the frozen worker
