---
license: apache-2.0
language:
  - hi
  - en
base_model: Oriserve/Whisper-Hindi2Hinglish-Apex
pipeline_tag: automatic-speech-recognition
library_name: sherpa-onnx
tags:
  - whisper
  - onnx
  - int8
  - hinglish
  - sherpa-onnx
---

# Whisper Hindi2Hinglish Apex: sherpa-onnx int8

An ONNX export with int8 weights of [Oriserve/Whisper-Hindi2Hinglish-Apex](https://huggingface.co/Oriserve/Whisper-Hindi2Hinglish-Apex)
for [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx). It turns spoken Hindi and Hindi-English
(Hinglish) into romanised Hinglish text, fully offline, on CPU.

It is the Hinglish model of [TrayTra](https://github.com/daxpatel235/TrayTra), an offline
speech-to-text app. All credit for the model goes to **Oriserve**. This repository only changes the
file format.

## Files

{{FILES}}

## Use

```python
import sherpa_onnx

recognizer = sherpa_onnx.OfflineRecognizer.from_whisper(
    encoder="encoder.int8.onnx",
    decoder="decoder.int8.onnx",
    tokens="tokens.txt",
    language="en",   # Apex writes Hinglish in Latin script
    task="transcribe",
)
stream = recognizer.create_stream()
stream.accept_waveform(16000, samples)  # float32 mono samples at 16 kHz, at most 30 s
recognizer.decode_stream(stream)
print(stream.result.text)
```

Split longer audio first, for example with Silero VAD.

Like the original model, it answers `nan` (sometimes repeated, `nannannan`) for audio it can't make
out. Its training data stored empty transcripts that way. Treat a result made only of `nan` as no
speech. It also works best on segments of a few seconds or more: very short clips (about 1 s) give it
too little context.

## How it was made

From Oriserve's checkpoint at commit `f3214eed20b4e4d4144e739982d911f87b9cb223`, with
[`tools/convert/convert_hinglish.py`](https://github.com/daxpatel235/TrayTra/blob/main/tools/convert/convert_hinglish.py):

1. The Hugging Face weights were mapped to the original OpenAI Whisper layout with Oriserve's own
   `convert_hf2openai.json`. Every weight was mapped, checked with a strict load.
2. The model was exported with sherpa-onnx's official `scripts/whisper/export-onnx.py` (v2.0.2), using
   its large-v3-turbo layout (32 encoder and 4 decoder layers, 128 mel bins).
3. The weights were quantized to int8 by that script (dynamic quantization, ONNX Runtime).

**Changes from the original (Apache-2.0 §4):** the file format, and the weights are quantized to int8.
The model was not retrained.

## License and credits

- Model: [Oriserve/Whisper-Hindi2Hinglish-Apex](https://huggingface.co/Oriserve/Whisper-Hindi2Hinglish-Apex), Apache-2.0 (see `LICENSE`).
- Base model: [openai/whisper-large-v3-turbo](https://huggingface.co/openai/whisper-large-v3-turbo), MIT (see `LICENSE-OpenAI-Whisper`).
- Export tooling: [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), Apache-2.0.
