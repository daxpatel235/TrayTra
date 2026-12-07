<p align="center">
  <img src="assets/icons/logo.png" alt="TrayTra logo" width="120">
</p>

<h1 align="center">TrayTra</h1>

Offline speech-to-text that lives in your system tray. Press a shortcut, speak (or play a
call/video), and a new transcript file appears in `Documents\Transcripts`. Everything runs on your
computer: no audio or text is sent anywhere by TrayTra. See [SPEC.md](SPEC.md) for the full specification.

| Platform | Status |
|---|---|
| Windows 10 (2004+) and 11, x64 (Intel / AMD) | Available |
| Windows 11 on ARM (ARM64, e.g. Snapdragon) | Available |
| macOS | Planned |
| Linux | Planned |

**What it does:** record your **microphone**, what your PC **plays** (calls, videos), or **both** at
once, as push-to-talk or start/stop. You can pause, resume or cancel. In Both mode, the transcript
shows who said what (`[Me]` / `[Device]`), in time order. Transcription runs while you record, so the
text is ready about a second after you stop. If the PC crashes mid-recording, the audio is kept and
can be transcribed at the next start.

A small floating bar shows the recording time and your voice level, with pause/stop/cancel buttons.
TrayTra can type the text straight into the app you were using (dictation), save subtitles (`.srt`)
next to the transcript, and fix names and terms with your own list of custom words.

## Screenshots

**Recording bar:** time, voice level and pause / stop / cancel while you record, then the result.

<p>
  <img src="docs/screenshots/recording-bar.png" alt="Recording bar while recording the PC's sound" height="70">
  <img src="docs/screenshots/recording-bar-transcribing.png" alt="Recording bar while finishing the transcript" height="70">
  <img src="docs/screenshots/recording-bar-saved.png" alt="Recording bar after the transcript is saved" height="70">
</p>

**Tray menu** with the optional glass look (a strong blur of what's behind, like macOS):

<img src="docs/screenshots/tray-menu.png" alt="TrayTra tray menu with Quick Toggles, glass look" width="520">

**Settings**, in dark and light, with the glass look:

<p>
  <img src="docs/screenshots/settings-glass-dark.png" alt="Settings, General page, dark glass" width="49%">
  <img src="docs/screenshots/settings-glass-light.png" alt="Settings, General page, light glass" width="49%">
</p>

<details>
<summary>More Settings pages</summary>

| Custom words | After saving: subtitles, typing into your app |
|---|---|
| <img src="docs/screenshots/settings-custom-words.png" alt="Custom words list"> | <img src="docs/screenshots/settings-output.png" alt="Output page"> |
| **Sounds** | **Models** |
| <img src="docs/screenshots/settings-sounds.png" alt="Notifications and sounds page"> | <img src="docs/screenshots/settings-models.png" alt="Models page"> |

</details>

## Languages

Pick a model in the tray menu → **Models**. Each one is downloaded once, then works offline.

| In the menu | Writes | Good for | Download |
|---|---|---|---|
| **Parakeet (English)** | English, with punctuation and capitals | English speech: fastest and most accurate | about 630 MB |
| **IndicConformer (Hindi)** | Hindi in Devanagari (नमस्ते) | Hindi speech | about 130 MB |
| **Apex (Hinglish)** | Hindi and mixed Hindi-English in Roman letters (*namaste, kaise ho*) | Everyday Hinglish, chats, notes | about 990 MB |
| **Auto-detect** | Whatever language it hears | Mixed or other languages, mainly English | about 990 MB |

### How accurate and how fast?

Measured on 10 minutes of real recorded speech per model (Google FLEURS test set), on an ordinary
laptop (AMD Ryzen 5 5600H, 6 cores):

| Model | Words right | 10 minutes of speech is transcribed in |
|---|---|---|
| Parakeet (English) | about **95 of 100** | about **30 seconds** |
| IndicConformer (Hindi) | about **87 of 100** | about **25 seconds** |
| Auto-detect, on English | about **94 of 100** | about 3 minutes |
| Apex (Hinglish) | (no Roman-script reference to score against) | about 3½ minutes |

Quiet microphones and far-away speakers are picked up too. TrayTra works at low priority and uses
only your PC's fast cores, so other apps stay smooth while it transcribes.

> **Tip:** for Hindi, use **IndicConformer (Hindi)** or **Apex (Hinglish)**. Auto-detect handles
> English well but is not reliable on Hindi speech.

## Download

From the GitHub *Releases* page, get the setup for your PC and run it:

| Your PC | Setup |
|---|---|
| Windows 10 / 11, Intel or AMD (x64) | `TrayTra-Setup-0.2.1-x64.exe` |
| Windows 11 on ARM (ARM64) | `TrayTra-Setup-0.2.1-arm64.exe` |

Not sure? *Settings* → *System* → *About* → *System type* says "x64-based processor" or
"ARM-based processor". Setup asks which languages to download; you can add or remove them later in
TrayTra's *Settings* → *Models*. See [CHANGELOG.md](CHANGELOG.md) for what changed in each version.

## Architecture

| Part | Language | Why |
|---|---|---|
| `TrayTra.exe` — tray, menu, shortcuts, recording, Settings window, job queue | C# / .NET 10, WPF | Always running: low-level keyboard hook, WASAPI capture, Fluent UI, ~35 MB RAM idle |
| Transcription worker — models, VAD, merge, output | Python 3.12 | The speech models (Parakeet, IndicConformer, Whisper) run through sherpa-onnx, which is first-class in Python; runs on Windows, macOS and Linux |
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
- About 1 GB free disk space for the English model (up to 3 GB with every language)

## First-time setup

From the repo root:

```powershell
# 1. Speech models (English Parakeet v2 int8 ≈ 630 MB + Silero VAD) → C:\ProgramData\TrayTra\models\
#    Uses the app's catalog (src\TrayTra.Core\Models\models.json): same files and SHA-256 values,
#    resumes if interrupted. Add more with -Ids, e.g. -Ids indicconformer-hi,hinglish-apex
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
powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1 [-Arch x64|arm64]
```

Output: `artifacts\installer\TrayTra-Setup-<version>-<arch>.exe`. The version comes from `<Version>` in
`Directory.Build.props`. The setup:

- installs a self-contained TrayTra (includes the .NET runtime and the frozen Python worker, so
  nothing else has to be installed) into `C:\Program Files\TrayTra\`;
- lets you choose the languages to download now: English (≈ 630 MB, preselected), Hindi
  (≈ 130 MB), Hinglish (≈ 990 MB) and Auto-detect (≈ 990 MB). The voice detector (< 1 MB)
  comes with any of them. Every file is checked against its SHA-256 and installed into
  `C:\ProgramData\TrayTra\models\` (skipped if already there). The list is generated from the app's
  model catalog (`src\TrayTra.Core\Models\models.json`), so setup and *Settings → Models* always
  offer the same files. Languages can be added or removed later in *Settings → Models*;
- offers *Start with Windows* and a desktop shortcut, and starts TrayTra at the end;
- on uninstall, asks whether to also delete the models, settings and logs (transcripts are kept).

Installing a newer version over an older one upgrades it in place (same app id); settings and
models are kept. The installer is not code-signed yet, so Windows SmartScreen shows "Windows
protected your PC" → *More info* → *Run anyway*.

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
- **Language:** tray menu → *Models* → Parakeet (English), IndicConformer (Hindi), Apex (Hinglish)
  or Auto-detect. A model that isn't downloaded yet shows *download…* and opens *Settings → Models*.
- Tray icon: the TrayTra logo (blue on white) when idle; red while recording the mic, blue for
  device, purple for both, orange while transcribing.
- **Glass look** (Settings → General, off by default, Windows 11 22H2 or later): the tray menu, its
  submenus and the recording bar become real glass, a strong blur of whatever is behind them with
  a light tint and a bright edge, like macOS; the Settings window uses Windows' acrylic.
- **Recording bar:** while recording, a small bar on the main screen shows the mode, the time and
  your voice level, with Pause, Stop and Cancel buttons. After you stop it shows *Transcribing…*,
  then *Saved* (click to open the transcript). It never takes the keyboard focus. Position and
  on/off: Settings → General.
- **Type into the active app** (Settings → Output, off by default): the transcript's words are typed
  where your cursor was when the recording started, and your clipboard is put back afterwards. If
  you switched windows meanwhile, the text is left on the clipboard instead. Windows doesn't allow
  typing into apps run as administrator.
- **Subtitles** (Settings → Output): also save a `.srt` with the same name as the `.txt`.
- **Custom words** (Settings → Transcription): one per line, either a word spelled your way
  (`TrayTra`) or a fix (`tray tra => TrayTra`). Whole words, any capitals.
- **Sounds:** short sounds when a recording starts, stops or is cancelled (Settings → Notifications
  & Sounds, with volume). **Microphone test** with a level meter: Settings → Audio.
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
- **Transcribe while recording** (default on, Settings → Transcription): the model loads when you
  start recording and speech is transcribed as you talk, so the transcript is ready about a second
  after you stop, however long the recording. Measured on a Ryzen 5 5600H: a 165 s recording is
  saved 0.8 s after stop (18 s without it).
- **CPU use:** TrayTra counts the PC's performance cores (up to 8) and runs at low priority, so the
  PC stays responsive. *Settings → Transcription → CPU threads* overrides it (0 = automatic).
- **Pause** releases the microphone/output (the Windows mic indicator turns off); paused time is not
  part of the recording.
- **Crash recovery:** if TrayTra was closed or crashed during a recording, or a transcription failed,
  the audio is kept. At the next start a notification offers *Transcribe* / *Delete*, and the tray
  menu shows *Unfinished Recordings*.
- **Notifications:** a notification tells you when a recording starts (and how to stop it), is
  paused or resumed, stops, is saved or discarded. Choose which ones you want in Settings →
  *Notifications & Sounds*; errors are always shown. Recording notifications replace each other
  instead of piling up and are silent, so no notification sound ends up in a recording.
- **Settings:** tray menu → *Settings…* (or `TrayTra.exe --settings`).
- **Uninstall:** tray menu → *Uninstall TrayTra…* (or Windows Settings → Apps → Installed apps).
  After you confirm, TrayTra closes itself (any recording in progress is saved), then the
  uninstaller asks whether to keep your models and settings. Transcripts are never deleted.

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
src/TrayTra.Worker/     Python worker (package traytra_worker): WAV reader, Silero VAD, speech models
                        (sherpa-onnx), Both-mode merge, formatting, output; tests/ (pytest)
tests/TrayTra.Tests/    xUnit tests for all non-UI C# logic
tests/protocol/         Pipe contract shared by the C# and Python tests
tools/                  get-models.ps1, setup-dev.ps1, build-worker.ps1, build-installer.ps1, make-icons.ps1
tools/convert/          How the Hindi and Hinglish models were converted and published to Hugging Face
tools/eval/             Accuracy and speed tests (FLEURS benchmark, 10-minute runs, thread layouts)
assets/icons/           app.ico, logo.png, installer images (all drawn by tools/make-icons.ps1)
```

## Licenses & credits

- NVIDIA Parakeet TDT 0.6B v2: CC-BY-4.0 (attribution: NVIDIA)
- AI4Bharat IndicConformer (Hindi): MIT
- Oriserve Whisper-Hindi2Hinglish-Apex: Apache-2.0 (based on OpenAI Whisper, MIT)
- OpenAI Whisper large-v3-turbo: MIT
- Silero VAD: MIT
- sherpa-onnx (k2-fsa): Apache-2.0
- ONNX Runtime: MIT
- NAudio: MIT
- H.NotifyIcon: MIT
- Windows Community Toolkit: MIT
- Serilog: Apache-2.0
- Python: PSF License · NumPy: BSD-3-Clause
- PyInstaller (packaging): GPL-2.0 with the bootloader exception, which allows shipping the frozen worker
