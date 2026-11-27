# TrayTra — Build Prompt & Specification

> **How to use:** Put this file in an empty folder as `SPEC.md`, open an AI coding agent there, and say:
> *"Read SPEC.md fully. Act as the engineer described in Section 0. Start with Phase 1 only. Ask me before any decision not covered by the spec."*

---

## 0. Your role

You are a **senior desktop engineer** (Windows first; macOS and Linux later) with deep experience in:
- C# / .NET, WPF (Fluent theme, MVVM), Win32 interop (P/Invoke, low-level keyboard hooks, tray icons)
- Windows audio: WASAPI capture, loopback capture, process loopback, resampling, NAudio
- On-device speech recognition with ONNX Runtime and **sherpa-onnx** (NeMo transducers, Whisper, Silero VAD, speaker diarization)
- Shipping Windows software: Inno Setup installers, autostart, single-instance apps, crash safety, logging

Working rules:
1. **Build in phases** (Section 12). Finish one phase, make it compile and run, then stop and report: what works, what to test, known issues.
2. **Never guess on decisions not in this spec.** Ask the owner with 2–3 clear options and your recommendation.
3. **Verify before you rely on it:** model formats, licenses, API availability, package versions. If something in this spec turns out to be wrong or impossible, say so and propose the closest alternative.
4. Keep the tray process **light** (target < 80 MB RAM idle). No model is loaded while idle.
5. **Privacy is a hard requirement:** the microphone and audio devices are opened **only** while recording and released immediately on stop. No audio or text ever leaves the PC. Network is used only for model downloads and (optional) update checks.
6. Write clean, commented code. Add unit tests for all non-UI logic (merging, file naming, settings, text cleanup).
7. The owner builds and runs on their own Windows PC. After each phase, give exact build/run steps.

---

## 1. Product summary

**TrayTra** is a background app that turns speech into text files, fully offline. It is built for
**Windows first**; **macOS and Linux** versions follow (Section 13).

- Lives **only in the system tray**. There is **no main window**.
- Records from **Mic**, **Device** (system audio / speakers), or **Both**, started and stopped by **global shortcuts** or the **tray menu**.
- On stop, it transcribes locally and saves a **new transcript file** each time.
- The **only window** is a small **Settings** window, opened from the tray menu.
- Supports **English, Hindi, Hinglish**, and **Auto-detect**.

---

## 2. Platform & tech stack

| Part | Choice |
|---|---|
| OS | Windows 10 (21H2+) and Windows 11, x64, plus Windows 11 on ARM (native ARM64 build, separate setup); macOS and Linux later (Section 13) |
| Language / runtime | C# on **.NET 10 LTS** (fall back to .NET 8 LTS only if a dependency requires it) |
| Settings UI | **WPF** with Fluent theme; Light / Dark / Follow Windows |
| Tray | WPF-compatible tray icon (e.g. H.NotifyIcon.Wpf) or WinForms `NotifyIcon` — pick the most reliable, justify it |
| Global shortcuts | Win32 low-level keyboard hook (`WH_KEYBOARD_LL`) — needed for key-up (push-to-talk) |
| Audio | **NAudio** (`WasapiCapture`, `WasapiLoopbackCapture`) + Win32 interop for **process loopback** (per-app capture) |
| Speech engine | **sherpa-onnx** (NuGet `org.k2fsa.sherpa.onnx`) + **Silero VAD** |
| Notifications | Windows toast notifications |
| Settings storage | JSON |
| Installer | **Inno Setup 6** (.exe) with a model-selection + download page |
| Build | Visual Studio 2022+ or `dotnet` CLI on the owner's PC |

### Process architecture
- **`TrayTra.exe`** (always running): tray, menu, hotkeys, recording, settings window, model manager, job queue.
- **`TrayTra.Worker.exe`** (on demand): loads the model, transcribes, writes the output, reports progress to the tray over a named pipe, and exits after the configured idle time. This keeps the tray process light and isolates native crashes.
- If you believe a single process is clearly better, explain why and ask first.

---

## 3. Recording modes

| Mode | Captures | Default shortcut | Default behavior |
|---|---|---|---|
| Mic | Selected microphone | `Ctrl+Alt+M` | Push-to-talk (hold) |
| Device | System audio (loopback of selected output) or one app only | `Ctrl+Alt+D` | Toggle |
| Both | Mic + Device as **two separate tracks** | `Ctrl+Alt+B` | Toggle |

Other default shortcuts:
- Pause / Resume: `Ctrl+Alt+P` (while recording)
- Cancel & Discard: `Ctrl+Alt+X` (while recording)
- Open last transcript: `Ctrl+Alt+O`
- Pause all shortcuts: `Ctrl+Alt+F12`

Behavior options per mode: **Toggle**, **Push-to-talk**, **Smart** (tap = toggle, hold = push-to-talk).
Ignore push-to-talk presses shorter than a configurable minimum (default 0.5 s).
Only one recording at a time. Starting a mode while another is recording is ignored, with a short notification.

### Recording rules
- Stream audio **to disk** during recording (temp WAV in `%LocalAppData%\TrayTra\recording-temp\`). Never hold long recordings in RAM. Recordings of any length (seconds to many hours) must work.
- Both mode writes `mic.wav` and `device.wav` separately with a shared start timestamp.
- On stop: close devices immediately, queue the job, and allow a new recording right away while the previous one transcribes.
- **Crash recovery:** on startup, if unfinished temp recordings exist, offer to transcribe or delete them.
- Auto-stop after N minutes of silence (setting, default 10, can be off). Max length setting (default unlimited).
- If the selected device disappears mid-recording, save what was recorded and notify.

---

## 4. Languages & models

All models run through **sherpa-onnx** on CPU in v1. Models are stored in `C:\ProgramData\TrayTra\models\<model-id>\`.

| Language setting | Model | Approx. size | Notes |
|---|---|---|---|
| English | **NVIDIA Parakeet TDT 0.6B v2**, int8 (sherpa-onnx export) | ~630 MB | Default. CC-BY-4.0, so attribution is required |
| Hindi | **AI4Bharat IndicConformer Hindi** (`indicconformer_stt_hi_hybrid_ctc_rnnt_large`, MIT) | ~138 MB | The official checkpoint (22-language multisoftmax model): its CTC branch with only Hindi's output block, rebuilt as a standard NeMo CTC model by `tools/convert/convert_hindi.py` (sherpa-onnx NeMo CTC; subsampling 4). Hosted at `daxpatel235/sherpa-onnx-indicconformer-hi-ctc-int8` |
| Hinglish | **Oriserve Whisper-Hindi2Hinglish-Apex** (large-v3-turbo fine-tune, Apache-2.0) | ~1 GB | Best accuracy of the candidates checked (FLEURS WER 29.8 vs 50.8 for Whisper large-v3). Writes Roman script. Converted with `tools/convert/convert_hinglish.py`; hosted at `daxpatel235/sherpa-onnx-whisper-hindi2hinglish-apex-int8`. Answers "nan" for unclear audio; the worker drops such segments |
| Auto-detect | **Whisper large-v3-turbo**, int8 (official sherpa-onnx export) | ~990 MB | Detects the language itself. Weaker on Hindi than the Hindi model (repetition loops seen in tests) |
| (always) | **Silero VAD** | ~1 MB | Required, installed with the app |
| (optional) | Speaker diarization models (segmentation + embedding) | ~40 MB | For `[Speaker 1]`, `[Speaker 2]` |

Requirements:
- A **model catalog** (`models.json`, versioned, built into the app) lists each model's id, languages, files, pinned URLs, sizes, and **SHA-256**. The in-app model manager (Settings → Models) downloads (with resume), verifies, installs and removes models, on every OS.
- Provide the **one-time conversion scripts** (Python, run on the dev machine; `tools/convert/`) for any model that needs exporting to sherpa-onnx format. Converted models are hosted on the owner's Hugging Face account (`tools/convert/publish_hf.py`: resumable upload, then every file is checked anonymously at its pinned URL).
- Model folders: Windows `C:\ProgramData\TrayTra\models\` (shared, users may modify); macOS `~/Library/Application Support/TrayTra/models/`; Linux `~/.local/share/TrayTra/models/`.
- Long audio: segment with Silero VAD, transcribe segments, and keep accurate timestamps.

### Hinglish output script (setting)
- **Mixed** (default): `मेरा favourite festival Diwali है` (the model's native output)
- **Roman**: `mera favourite festival Diwali hai`, via a Devanagari→Roman transliteration post-process
- **Devanagari**: transliterate the Latin-script words to Devanagari

Roman and Devanagari are best-effort post-processing. Propose the transliteration approach (library or model, offline, license) and ask before adding it.

---

## 5. Output

- Default folder: `%USERPROFILE%\Documents\Transcripts\` (changeable).
- **A new file for every recording.** Default name: `transcript_{date}_{time}_{mode}` → `transcript_2026-11-20_21-45-03_both.txt`. Tokens: `{date} {time} {mode} {lang}`.
- Formats: `.txt` (always), plus optional `.srt`, `.md`, `.json`.
- Optional header: date, duration, mode, language, model.
- Timestamps: Off / Every line / Every paragraph. Layout: Paragraphs / One sentence per line.
- **Both mode:** transcribe each track separately, then merge by segment start time:
  ```
  [00:00:03] [Device]: Hi, can you hear me?
  [00:00:05] [Me]: Yes, loud and clear.
  ```
  Label names are editable. With diarization on, device speakers become `[Speaker 1]`, `[Speaker 2]`, etc.
- Text cleanup options: remove filler words, write numbers as digits, hide profanity, **custom words** list (spelling hints and corrections), **auto-replace** rules.
- After saving (each a toggle): notify (clicking opens the file), open file, copy text to clipboard, paste into the active window.
- Optional audio save (WAV / MP3 / FLAC) to `Transcripts\audio\`. Auto-cleanup: delete audio after N days, transcripts after N days or never.

---

## 6. Tray

Icon states (provide light- and dark-taskbar variants): **logo** idle (the TrayTra logo: two interlocked T's in mid blue on a white tile), **red** mic, **blue** device, **purple** both, **orange** transcribing.

Menu:
```
● Idle · Parakeet v2 · CPU            ← live status (recording time / transcription progress)
─────────────
🎤 Start/Stop Mic                Ctrl+Alt+M
🔊 Start/Stop Device             Ctrl+Alt+D
🎧 Start/Stop Both               Ctrl+Alt+B
⏸  Pause / Resume               (only while recording)
✖  Cancel & Discard             (only while recording)
─────────────
🎙 Microphone            ▸  list of input devices
🔈 Capture From          ▸  output devices / "Only one app…"
🌐 Language              ▸  Auto / English / Hindi / Hinglish
⚡ Quick Toggles         ▸  Save audio, Speaker labels, Timestamps, Copy to clipboard, Sounds
─────────────
🕘 Recent Transcripts    ▸  last 5
📂 Open Transcripts Folder
─────────────
🚫 Pause All Shortcuts
⚙️ Settings…
🔄 Check for Updates
ℹ️ About
❌ Quit
```
Left-click and double-click actions are configurable. Tray toggles and Settings share the same values and stay in sync.

---

## 7. Settings window (the only window)

- Small, fixed-size window (around 860 × 600), settings grouped on cards with on/off switches. Opens centered or near the tray. **Only one instance.** Closing it (X / Esc) closes only the window; the app stays in the tray. It doesn't stay in memory after closing.
- Left-side tab list, content on the right, `[Save] [Cancel] [Apply]` at the bottom. Most changes apply live.
- **Theme: Light / Dark / Follow Windows** (in General). Applies to the window and tray icon variant.

Tabs:
1. **General:** theme, start with Windows, startup notification, left/double-click actions, check for updates.
2. **Shortcuts:** key recorder box per action, behavior per mode, minimum push-to-talk length, conflict warning, reset to defaults.
3. **Audio:** microphone (with Test + live level meter), capture source (all system audio / one app), follow Windows default device, noise suppression, echo cancellation (Auto/On/Off), auto-volume, auto-stop on silence, max length.
4. **Transcription:** language (Auto / English / Hindi / Hinglish), model per language, Hinglish output script (Mixed / Roman / Devanagari), quality (Fast / Balanced / Best), CPU threads, VAD sensitivity, speaker labels and names, diarization (+ number of speakers), text cleanup toggles, edit custom words, edit auto-replace.
5. **Output:** folder, file name pattern with live preview, formats, timestamps, layout, header, after-save actions, save audio + format, auto-cleanup.
6. **Sounds & Notifications:** start/stop sounds (with preview), volume, notify on save / errors, reminder every N minutes while recording.
7. **Models:** table of models (size, status, default), Download / Delete / Set default, progress bar, storage location, verify, total storage used.
8. **Advanced:** log level, open logs folder, export/import settings, clear temp files, storage summary, reset everything, offline statement.
9. **About:** version, credits and licenses (Parakeet CC-BY-4.0, Whisper MIT, AI4Bharat MIT, sherpa-onnx, NAudio, others).

---

## 8. File & folder layout

```
C:\Program Files\TrayTra\
├── TrayTra.exe
├── TrayTra.Worker.exe
├── sherpa-onnx / onnxruntime DLLs
├── assets\icons\  assets\sounds\
├── licenses\
└── unins000.exe / unins000.dat

C:\ProgramData\TrayTra\models\
├── parakeet-v2-en\   indicconformer-hi\   hinglish\   whisper-turbo\
├── silero-vad\   speaker-labels\
└── models.json

%AppData%\TrayTra\        settings.json, custom-words.txt, auto-replace.txt
%LocalAppData%\TrayTra\   logs\, recording-temp\
Documents\Transcripts\    transcript files, audio\ (optional)
```

Source layout:
```
TrayTra\
├── src\TrayTra\            App, Tray, Hotkeys, Audio, Settings (WPF), Models, System, Jobs
├── src\TrayTra.Worker\     Transcription, VAD, Diarization, Merge, Output, TextCleanup
├── src\TrayTra.Core\       shared: settings model, IPC contracts, file naming, catalog
├── tests\TrayTra.Tests\
├── tools\model-export\     Python scripts to convert models to sherpa-onnx format
├── installer\TrayTra.iss
└── README.md               build, run, release steps
```

---

## 9. Installer (Inno Setup)

- Online installer `TrayTra-Setup.exe`. Pages: Welcome → License → Install location → **Choose languages** (one checkbox per published model with its download size, English pre-checked; generated from the app's model catalog at build time) → Options (start with Windows, desktop shortcut) → **Download with progress**, SHA-256 verify, retry on failure → Finish (launch TrayTra).
- Optional **offline installer** with the English model bundled.
- Autostart via `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.
- Uninstaller asks whether to keep or delete downloaded models and settings.
- If no model is installed when the app starts: prompt "No model found. Download now?"

---

## 10. Quality bar

- Single instance (a second launch just shows a notification).
- No crash takes down recording without saving audio. All exceptions are logged and shown as friendly notifications.
- Shortcut conflicts are detected and reported.
- Works with device changes (headphones plugged in or out, Bluetooth).
- Idle CPU ≈ 0%, idle RAM < 80 MB.
- Unit tests for merging, file naming, settings load/save and migration, text cleanup, catalog parsing.

---

## 11. Open items — verify and report before or during the relevant phase

1. sherpa-onnx compatibility of the AI4Bharat Hindi model (or the best Hindi fallback).
2. The best Hinglish Whisper fine-tune: license, accuracy, size. Recommend one.
3. The transliteration approach for Roman / Devanagari Hinglish output.
4. Process-loopback (per-app capture) availability on the owner's Windows version.
5. The echo cancellation and noise suppression libraries (offline, license, C# interop).
6. GPU acceleration: v1 is CPU-only. Report what it would take to add CUDA/DirectML later.

---

## 12. Build phases

Stop after each phase and report.

1. **Core:** solution skeleton, single instance, tray icon + menu, Mic mode with Toggle + Push-to-talk, recording to temp WAV, worker process with Parakeet v2 + Silero VAD, `.txt` output, toast on save, logging. *Done when:* pressing the shortcut records the mic and a correct English transcript file appears.
2. **Device + Both:** loopback capture, two-track Both mode, merge with `[Me]` / `[Device]` labels, timestamps, pause/cancel, crash recovery.
3. **Settings window:** all tabs and settings wired to `settings.json`, Light/Dark/Follow Windows theme, shortcut recorder, autostart, tray ↔ settings sync.
4. **Languages:** model catalog + model manager, Hindi, Hinglish (with output-script options), Auto-detect via Whisper turbo, conversion scripts.
5. **Extras:** diarization, custom words/auto-replace, filler removal, number formatting, `.srt/.md/.json`, audio save + cleanup, noise suppression, echo cancellation, per-app capture, reminders.
6. **Ship:** Inno Setup installer (online + offline), credits/licenses, README with release steps, final test checklist.
7. **macOS and Linux:** the ports described in Section 13.

---

## 13. Other platforms: macOS and Linux

TrayTra is built for Windows first (Phases 1–6). macOS and Linux versions follow as Phase 7, with the
same features, settings file, transcript format and privacy rules.

To keep the ports small:
- OS-specific parts (tray UI, global shortcuts, audio capture, notifications, autostart, installer) sit
  behind small interfaces; shared logic lives in `TrayTra.Core` (plain .NET) and the Python worker,
  which already run on all three systems.
- The worker connection uses a named pipe on Windows and a Unix domain socket on macOS/Linux.

| Part | macOS | Linux |
|---|---|---|
| Tray + Settings window | Menu-bar app; cross-platform .NET UI (e.g. Avalonia) | Tray via StatusNotifierItem / AppIndicator; same UI |
| Global shortcuts (with key-up for push-to-talk) | Event tap (needs Input Monitoring permission) | X11; on Wayland via the desktop's GlobalShortcuts portal |
| Microphone | Core Audio | PipeWire / PulseAudio |
| Device (system audio) | Core Audio process taps (macOS 14.2+) or ScreenCaptureKit (macOS 13+) | PipeWire / PulseAudio monitor source |
| Package | Signed and notarized `.dmg` (needs an Apple Developer ID) | AppImage and/or `.deb` / Flatpak |
| Autostart | Login item | XDG autostart entry |

Verify API availability and permissions on the owner's test machines before building each port.
