---
license: mit
library_name: sherpa-onnx
pipeline_tag: voice-activity-detection
tags:
  - vad
  - silero
  - sherpa-onnx
  - onnx
---

# Silero VAD (ONNX, for sherpa-onnx)

A pinned copy of the Silero voice activity detector that
[TrayTra](https://huggingface.co/daxpatel235) uses to find speech in a recording before transcribing it.
It works fully offline.

This is the `silero_vad.onnx` file from the
[sherpa-onnx `asr-models` release](https://github.com/k2-fsa/sherpa-onnx/releases/tag/asr-models), **unchanged**:
it has the same bytes and SHA-256 as that release. It is hosted here so that TrayTra downloads it from a fixed,
versioned address.

## Files

{{FILES}}

## Usage with sherpa-onnx

```python
import sherpa_onnx

config = sherpa_onnx.VadModelConfig()
config.silero_vad.model = "silero_vad.onnx"
config.sample_rate = 16000
vad = sherpa_onnx.VoiceActivityDetector(config, buffer_size_in_seconds=60)
```

## License and credits

- Model: [Silero VAD](https://github.com/snakers4/silero-vad) by the Silero Team, MIT (see `LICENSE`).
- ONNX file as distributed by [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) (Apache-2.0).
