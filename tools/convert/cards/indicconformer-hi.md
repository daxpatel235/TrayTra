---
license: mit
language:
  - hi
base_model: ai4bharat/indicconformer_stt_hi_hybrid_ctc_rnnt_large
pipeline_tag: automatic-speech-recognition
library_name: sherpa-onnx
tags:
  - nemo
  - conformer
  - ctc
  - onnx
  - int8
  - hindi
  - sherpa-onnx
---

# IndicConformer Hindi (CTC): sherpa-onnx int8

An ONNX export with int8 weights of AI4Bharat's
[IndicConformer Hindi](https://huggingface.co/ai4bharat/indicconformer_stt_hi_hybrid_ctc_rnnt_large)
for [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx). It turns spoken Hindi into Hindi text in
Devanagari, fully offline, on CPU.

It is the Hindi model of [TrayTra](https://github.com/daxpatel235/TrayTra), an offline speech-to-text
app. All credit for the model goes to **AI4Bharat**. This repository only changes the file format.

## Files

{{FILES}}

## Use

```python
import sherpa_onnx

recognizer = sherpa_onnx.OfflineRecognizer.from_nemo_ctc(
    model="model.int8.onnx",
    tokens="tokens.txt",
)
stream = recognizer.create_stream()
stream.accept_waveform(16000, samples)  # float32 mono samples at 16 kHz
recognizer.decode_stream(stream)
print(stream.result.text)
```

## How it was made

From AI4Bharat's `.nemo` checkpoint at commit `deada84ce880997c56ee933aa21571d768264700`, with
[`tools/convert/convert_hindi.py`](https://github.com/daxpatel235/TrayTra/blob/main/tools/convert/convert_hindi.py):

The checkpoint is AI4Bharat's multilingual hybrid RNN-T/CTC Conformer. It has one encoder for 22
Indian languages and a "multisoftmax" output layer with 256 tokens per language: for Hindi it scores
only Hindi's block plus the blank token. This export rebuilds exactly that as a standard NeMo CTC
model:

1. The encoder and feature extractor weights, unchanged.
2. The CTC output layer cut down to Hindi's 256 rows (tokens 1536–1791 of 5632) plus the blank row.
   Hindi's block of the joint vocabulary was checked to match Hindi's own SentencePiece tokenizer
   piece for piece.
3. Exported to ONNX with sherpa-onnx's NeMo CTC metadata (80 mel bins, per-feature normalisation,
   subsampling 4), then quantized to int8 (dynamic quantization, ONNX Runtime).

**Changes from the original:** the file format, only the CTC branch with only Hindi's outputs, and the
weights are quantized to int8. The RNN-T branch and the other 21 languages' outputs are not included.
The model was not retrained.

## License and credits

- Model: [ai4bharat/indicconformer_stt_hi_hybrid_ctc_rnnt_large](https://huggingface.co/ai4bharat/indicconformer_stt_hi_hybrid_ctc_rnnt_large),
  MIT, © AI4Bharat (see `LICENSE`).
- Export tooling: [NeMo](https://github.com/NVIDIA/NeMo) and [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), Apache-2.0.
