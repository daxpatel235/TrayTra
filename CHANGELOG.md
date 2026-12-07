# Changelog

All notable changes to TrayTra. Versions follow [Semantic Versioning](https://semver.org/).

## [0.2.2] - 2026-12-07

Real glass, like macOS: with the glass look on, the tray menu, its submenus and the recording bar
show a strong blur of whatever is behind them, with a light tint and a bright edge, and the Settings
window shows the colours behind it instead of a grey layer. Screenshots in the README.

### Glass look

Settings → General → *Glass effect* (off by default; needs Windows 11 22H2 or later).

| | Before | Now |
|---|---|---|
| Tray menu and submenus | Windows' acrylic backdrop (fixed, fairly opaque grey tint) plus a wallpaper-coloured layer on top | Strong blur behind the menu with TrayTra's own light tint (a neutral light/dark base with 12-22 % of the wallpaper's colour), so colours behind glow through; bright 1 px edge |
| Recording bar | A see-through coloured bar, no blur | Real glass: the same blur and tint as the menus, a bright edge, Windows' rounded corners and shadow |
| Settings window | Acrylic, then a wallpaper tint and a dark/light veil on top | Windows' acrylic alone, with see-through cards and a bright edge on each card |

- **How:** the menus and the bar use DWM's blur-behind accent (`SetWindowCompositionAttribute`,
  acrylic blur behind) with the tint set by TrayTra: about 47 % (dark) and 61 % (light) for menus.
  Windows doesn't draw that blur under a window with a title bar, so the Settings window keeps
  Windows' acrylic backdrop, now without the extra layers.
- **Recording bar with glass:** it is a normal window instead of a per-pixel transparent one (the
  blur needs that), so it appears and disappears without the fade, and its corners are Windows'
  rounded corners. Turning glass on or off replaces the bar at once, even during a recording.
- With glass off, nothing changes: Mica in Settings, the usual menus and the see-through bar.

### Docs

- README: screenshots of the recording bar, the tray menu and Settings (dark and light glass),
  in `docs/screenshots/`.

## [0.2.1] - 2026-11-27

A new look and dictation features: a floating recording bar, typing the text straight into the app
you are using, subtitles, custom words, recording sounds and a microphone test. Still fully offline.

### New look

- **Settings redesign:** settings are grouped on rounded cards with on/off switches instead of
  checkboxes, models are shown as cards, and the window is larger (860×600).
- **Glass effect** (Settings → General, off by default): see-through tray menu and Settings window
  with Windows 11 acrylic, tinted with your wallpaper's colour. The tint follows wallpaper changes.
  Needs Windows 11 22H2 or later.
- **Pointer lift:** the card, tab or menu item under the pointer rises slightly, and a soft light
  follows the pointer across Settings cards.
- **Sharper submenu text:** the tray submenus' text was drawn as a soft bitmap (a shadow effect on
  the menu box); the shadow now sits behind the box, so the text is as crisp as the main menu.

### Recording bar

A small rounded bar on the main screen while you record (Settings → General → Recording bar):

- the mode in the tray icon's colour (red mic, blue PC sound, purple both), the time, and a live
  voice level;
- **Pause / Resume**, **Stop** and **Cancel** buttons, with their shortcuts in the tooltips;
- after Stop: *Finishing…* or *Transcribing 64 %*, then *Saved* (click it to open the transcript),
  *No speech found* or *Discarded*, and it fades away;
- it never takes the keyboard focus, so you keep typing in your app, and it is not in the taskbar
  or Alt+Tab;
- position: bottom centre (default), top centre, bottom right or top right. On/off also in the tray
  menu → Quick Toggles.

### Dictation: type the text into your app

Settings → Output → *Type the text into the app I was using* (off by default; also in Quick Toggles):

- the words (no header or timestamps) are typed where your cursor was when the recording started,
  using the clipboard and Ctrl+V; whatever you had copied is put back afterwards;
- only into that same window: if you switched to another one meanwhile, nothing is typed, the text
  is left on the clipboard and a notification says so;
- if you stopped from the tray menu, the window gets the focus back first;
- waits until Ctrl/Alt/Shift/Win are released, so Ctrl+V never becomes another shortcut;
- Windows doesn't allow typing into apps run as administrator.

### Subtitles (.srt)

Settings → Output → *Also save subtitles (.srt)* (off by default; also in Quick Toggles). The `.srt`
gets the same name as the `.txt`:

- at most two lines of 42 characters per subtitle;
- long stretches of speech are split at sentence ends, then by words, and the time is shared out by
  length;
- very short subtitles stay on screen for at least 0.8 s, unless the next one starts sooner;
- in Both mode each subtitle starts with the speaker, e.g. `[Me]`.

### Custom words

Settings → Transcription → *Custom words*, one entry per line:

- `TrayTra`: spelled your way, whatever capitals the model used;
- `tray tra => TrayTra` (or `->`): what the model writes, then what you want;
- whole words only, any spacing; all entries are applied in one pass, longest first, so a
  replacement is never replaced again;
- a lower-case replacement at the start of a sentence gets a capital (`gonna => going to`);
- works for Devanagari too;
- the box shows how many entries are in use and which lines were skipped and why.

### Sounds and microphone test

- **Sounds** (Settings → Notifications & Sounds, on by default): a short rising sound when a
  recording starts, falling when it stops, low when it is cancelled. Volume slider and Listen
  buttons. The stop and cancel sounds play after the devices are closed, so they are never
  recorded. On/off also in Quick Toggles.
- **Microphone test** (Settings → Audio): a live level bar for the microphone selected there,
  the loudest level in dB and a verdict (too quiet, good, too loud). It stops by itself after 15 s,
  or when you leave the page; nothing is recorded or saved.

### Tray menu

- The status line shows the speech model while recording, *Starting…* while the devices open, and
  *Saving transcript…* at the end.
- Quick Toggles: *Type into the active app*, *Subtitles (.srt)*, *Recording bar* and *Sounds* are new.

### Tests

- **C#:** 168 tests (new: custom words parsing, new settings and their defaults, Settings-window
  merge of the word list, the pipe contract with custom words and subtitles).
- **Python:** 141 tests (new: custom-word matching, including whole words, Devanagari and
  one-pass replacement; subtitle cues, timing and line length; plain text for typing).

## [0.2.0] - 2026-11-22

Three new languages (Hindi, Hinglish, Auto-detect), a model manager, 1.3-1.6x faster
transcription, and a fix for quiet speech that cut English word errors from 26% to 5%.
Still fully offline: models are downloaded once, then nothing you say or play leaves the PC.

### Highlights

| | Before | Now |
|---|---|---|
| Languages | English | English, Hindi, Hinglish, Auto-detect |
| English, 10 min of speech: word error rate | 25.8% | **5.2%** |
| English, words recovered (of 1,250 spoken) | 977 | **1,248** |
| Hindi, 5 min through the full pipeline | 25.7 s | **16.0 s** (1.61x) |
| English, 5 min through the full pipeline | 22.5 s | **17.2 s** (1.31x) |
| Hinglish / Auto-detect decoding vs sherpa-onnx defaults | (new) | **1.4-1.56x** faster |
| CPU priority while transcribing | normal | below normal |

All numbers were measured on an AMD Ryzen 5 5600H (6 cores / 12 threads, 16 GB) using Google
FLEURS test recordings and TrayTra's own worker pipeline: Silero VAD, then the decoders, then the
transcript writer. "Before" is the same code with each change turned off. The scripts are in
`tools/eval/`.

### New models

Choose one in the tray menu → **Models** or during setup. They are managed in *Settings* → *Models*.

| Menu name | Model | Output | Format | Download |
|---|---|---|---|---|
| Parakeet (English) | NVIDIA Parakeet TDT 0.6B v2 | English, punctuated | sherpa-onnx transducer, int8 | 630 MB |
| IndicConformer (Hindi) | AI4Bharat IndicConformer | Hindi, Devanagari | sherpa-onnx CTC, int8 | 130 MB |
| Apex (Hinglish) | Oriserve Whisper-Hindi2Hinglish-Apex | Hindi / Hinglish, Roman script | sherpa-onnx Whisper, int8 | 990 MB |
| Auto-detect | OpenAI Whisper large-v3-turbo | Detected language | sherpa-onnx Whisper, int8 | 990 MB |

- **IndicConformer (Hindi):** AI4Bharat publishes one 22-language "multisoftmax" checkpoint, which
  sherpa-onnx cannot load as-is. We cut out the Hindi output head (256 tokens plus blank), rebuilt it
  as a single-language NeMo CTC model, exported it to ONNX and quantized it to int8: 482 MB became
  138 MB. Clean FLEURS Hindi, per sentence: 11.7% WER.
- **Apex (Hinglish):** converted from the Hugging Face weights to the OpenAI Whisper layout, then
  exported with sherpa-onnx's Whisper exporter (turbo) and quantized to int8 (encoder 675 MB,
  decoder 361 MB). The model answers "nan" for audio it can't make out (its training data stored
  empty transcripts as NaN), so TrayTra drops those segments.
- Hosted on Hugging Face under
  [daxpatel235](https://huggingface.co/daxpatel235), with model cards and licenses: Hindi, Hinglish
  and a pinned copy of Silero VAD. Every file in the catalog (`src/TrayTra.Core/Models/models.json`)
  is pinned to a commit hash and checked by SHA-256, so a later push can never change what users
  download. The conversion and upload scripts are in `tools/convert/`.

### Accuracy: 10 minutes of real speech per model

The FLEURS test recordings were joined into one roughly 10-minute recording per language, with
0.6-1.4 s pauses between sentences, and run through the full pipeline with 6 threads.

| Model | Speech | WER before | WER now | Words out / reference | Time | Speed |
|---|---|---|---|---|---|---|
| Parakeet (English) | English | 25.8% | **5.2%** | 1,248 / 1,250 | 28 s | 21x real time |
| IndicConformer (Hindi) | Hindi | 14.5% | **12.9%** | 1,233 / 1,227 | 25 s | 24x |
| Auto-detect | English | 30.2% | **6.3%** | 1,249 / 1,250 | 181 s | 3.3x |
| Apex (Hinglish) | Hindi | n/a | n/a | 1,214 words (Roman script, no reference) | 218 s | 2.8x |
| Auto-detect | Hindi | 86.7% | 87.4% | 430 / 1,227 | 272 s | 2.2x |

**Quiet-speech fix:**
- **The bug:** Silero VAD missed speech recorded at very low level (peak below about -40 dBFS, e.g.
  a quiet laptop microphone or someone far away). Such sentences were never sent to the model, so
  their words silently disappeared: about 30% of the English test audio was lost this way.
- **The fix:** the VAD now hears a level-normalised copy of the audio: up to +30 dB of gain, an
  instant attack and a 1 s release, and never attenuated. The recognizer still gets the original
  audio.
- **Result:** speech reaching the model rose from 70.6% to 88.4% of the English recording (the rest is
  leading and trailing silence), with no extra false detections.

**Known limitation:** Auto-detect (Whisper) gets stuck in repetition loops on Hindi speech
("पर पर पर …"). Use IndicConformer (Hindi) or Apex (Hinglish) for Hindi.

### Speed and efficiency

- **Threads per PC:** TrayTra counts the CPU's *performance* cores and uses them, clamped to 1-8:
  - Windows: `GetLogicalProcessorInformationEx`, keeping only the highest EfficiencyClass, so Intel
    E-cores are skipped.
  - Otherwise: logical processors ÷ 2.
  - Measured: more than 6-8 threads made decoding slower (12 threads was worse than 6), so physical
    performance cores are the right budget. *Settings* → *Transcription* → *CPU threads* overrides
    it (0 = automatic).
- **Parallel decoders (English, Hindi):** two decoders share one loaded model and each gets half the
  thread budget, decoding consecutive speech segments at the same time.
  - Whole pipeline: Hindi 1.61x, English 1.31x faster.
  - No extra model in memory.
  - Batching segments with `decode_streams` was tested instead: it was slower and changed the text,
    so it isn't used.
  - Whisper models gain nothing from this, so they keep one decoder.
- **Whisper tail padding (Hinglish, Auto-detect):** sherpa-onnx pads every segment with 10 s of
  silence (1000 frames) before encoding. TrayTra uses 3 s (300 frames):
  - Speed: real-time factor 0.467 → 0.299 for Hinglish (1.56x) and about 0.49 → 0.33 for Auto-detect
    (1.4-1.5x).
  - Accuracy unchanged: Auto-detect English, mean over 4 recordings, WER 14.31% → 14.48%, CER
    11.11% → 11.05%.
  - Rejected, because they skipped whole sentences:
    - packing segments into about 28 s windows (WER 20.65% → 26.45%);
    - appending real silent audio instead of feature padding (WER 9.55% → 23.0%).
- **Repetition-loop filter:** a phrase of 1-8 words repeated 3 or more times in a row is kept once,
  so "or in extreme cases or in extreme cases …" becomes "or in extreme cases". Real doubles such as
  "that that" are kept. Word boundaries are whitespace-based, because Devanagari vowel signs are not
  `\w` in Python.
- **Low priority:** the worker runs at BELOW_NORMAL priority on Windows (`nice 10` elsewhere), so
  the PC stays responsive during long transcriptions.
- **Long segments:** VAD groups longer than 20 s are cut at the quietest 25 ms before the limit, so
  Whisper (30 s window) never drops audio.

### Downloads and setup

- **Setup:** asks which languages to download. The list is generated from the model catalog, so
  setup and *Settings* → *Models* always offer the same files. On upgrade, installed languages are
  pre-selected, and model files are copied, not moved.
- **Downloader:**
  - resumes with HTTP Range;
  - gives up on a stall after 60 s without data, and on a connection after 30 s;
  - restarts cleanly on HTTP 416 or a mismatched `Content-Range`;
  - keeps partial files after a dropped connection;
  - verifies SHA-256 before installing.
- **Model manager:** download, cancel and remove models while the app runs. Removing a model that is
  still downloading stops the download first.

### Reliability (from a full code review)

- **Recording:**
  - Disk-full and write errors stop the recording with a clear message instead of losing audio
    silently.
  - Track files always close properly, even on errors.
  - Discarding during a failed resume works.
- **Live transcription:** waits up to 15 s for the WAV header of a recording that just started,
  instead of failing.
- **Transcripts:** never overwrite an existing file, and leave no partial file on errors.
- **Settings:**
  - Edits from the tray while the Settings window is open are kept (Save writes only what was
    changed in the window).
  - A locked or damaged `settings.json` no longer stops TrayTra from starting: it falls back to
    defaults and says why.
  - Unknown enum values are reset.
- **Worker pipe:** malformed messages and invalid UTF-8 are logged and skipped instead of stopping the
  worker. A cancel during the final decode is honoured.
- **Quit:** each cleanup step runs on its own, so one failure can't block exit.
- **Recovery:** one broken unfinished recording no longer stops the others from being recovered.

### Tests

- **C#:** 158 tests: catalog, downloader (stall, resume, Range errors), settings merge, CPU detection,
  installer sync.
- **Python:** 122 tests: parallel decoding, loop filter, quiet-speech gain, long-segment splitting,
  live-job header wait, pipe robustness.
- **Accuracy and speed:** benchmarks in `tools/eval/`.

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
