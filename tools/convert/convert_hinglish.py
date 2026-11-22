"""One-time conversion: Oriserve Whisper-Hindi2Hinglish-Apex -> sherpa-onnx Whisper (int8).

    .venv-convert\\Scripts\\python.exe tools\\convert\\convert_hinglish.py [--work artifacts\\convert\\hinglish]

Steps (each one pinned, so the result is reproducible):
 1. Download the model from Hugging Face at a fixed commit (Apache-2.0).
 2. Convert the Hugging Face checkpoint to the original OpenAI Whisper layout with Oriserve's own
    name mapping (convert_hf2openai.json, from the model card). Every weight must map (strict load).
 3. Export to ONNX with sherpa-onnx's official script (scripts/whisper/export-onnx.py at v2.0.2,
    checked against its SHA-256), as its "turbo" layout: Apex is a large-v3-turbo fine-tune
    (32 encoder / 4 decoder layers, 128 mel bins). The script also writes tokens and int8 models.
 4. Copy encoder.int8.onnx, decoder.int8.onnx and tokens.txt to <work>/hinglish-apex/ and print
    their sizes and SHA-256 for the model catalog.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import re
import shutil
import sys
import urllib.request
from collections import OrderedDict

REPO = "Oriserve/Whisper-Hindi2Hinglish-Apex"
REVISION = "f3214eed20b4e4d4144e739982d911f87b9cb223"
EXPORT_URL = "https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/v2.0.2/scripts/whisper/export-onnx.py"
EXPORT_SHA256 = "5e0ddabfac8330ee9aecaba4c1b4286d1cd9f88df4cd30e54706b011bf976e45"
MODEL_ID = "hinglish-apex"


def sha256(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def download_checkpoint(work: str) -> str:
    os.environ.setdefault("HF_HUB_DOWNLOAD_TIMEOUT", "120")  # the default 10 s fails on slow connections
    from huggingface_hub import snapshot_download

    print(f"[1/4] Downloading {REPO} @ {REVISION[:7]}")
    # A plain folder, not the symlinked HF cache (symlinks need admin rights or Developer Mode on Windows).
    # Files already there are kept when their hash matches.
    return snapshot_download(
        REPO, revision=REVISION, local_dir=os.path.join(work, "apex"),
        allow_patterns=["*.json", "*.txt", "model.safetensors"],
    )


def to_openai_whisper(snapshot: str):
    """The model card's HF -> OpenAI conversion, loaded straight into whisper.model.Whisper."""
    import torch
    import whisper
    from transformers import AutoModelForSpeechSeq2Seq

    print("[2/4] Converting to the OpenAI Whisper layout")
    with open(os.path.join(snapshot, "convert_hf2openai.json"), encoding="utf-8") as f:
        mapping = OrderedDict(json.load(f))

    # The checkpoint is stored in float16: keep it so (half the memory, nothing lost). load_state_dict
    # below copies it into the float32 OpenAI model.
    hf = AutoModelForSpeechSeq2Seq.from_pretrained(snapshot, torch_dtype=torch.float16, use_safetensors=True)
    c = hf.config
    if (c.num_mel_bins, c.encoder_layers, c.decoder_layers) != (128, 32, 4):
        sys.exit(f"Unexpected architecture {c.num_mel_bins} mels / {c.encoder_layers} enc / {c.decoder_layers} dec "
                 "layers; this script expects a large-v3-turbo fine-tune.")
    dims = whisper.model.ModelDimensions(
        n_mels=c.num_mel_bins, n_vocab=c.vocab_size, n_audio_ctx=c.max_source_positions,
        n_audio_state=c.d_model, n_audio_head=c.encoder_attention_heads, n_audio_layer=c.encoder_layers,
        n_text_ctx=c.max_target_positions, n_text_state=c.d_model, n_text_head=c.decoder_attention_heads,
        n_text_layer=c.decoder_layers,
    )

    state = {}
    for key, value in hf.state_dict().items():
        key = key.replace("model.", "")
        for pattern, repl in mapping.items():
            if re.match(pattern, key):
                state[re.sub(pattern, repl, key)] = value
                break
    del hf

    model = whisper.model.Whisper(dims)
    model.load_state_dict(state, strict=True)  # every OpenAI weight must have been mapped
    del state
    model.eval()
    print(f"      {sum(p.numel() for p in model.parameters()) / 1e6:.0f} M parameters, multilingual={model.is_multilingual}, "
          f"{model.num_languages} languages")
    return model


def load_export_script(work: str):
    path = os.path.join(work, "sherpa_onnx_export_whisper.py")
    if not os.path.isfile(path) or sha256(path) != EXPORT_SHA256:
        urllib.request.urlretrieve(EXPORT_URL, path)
    if sha256(path) != EXPORT_SHA256:
        sys.exit("sherpa-onnx's export script does not match the pinned SHA-256; refusing to run it.")
    spec = importlib.util.spec_from_file_location("sherpa_onnx_export_whisper", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def export(model, work: str) -> str:
    import torch
    from whisper.model import disable_sdpa

    print("[3/4] Exporting to ONNX + int8 with sherpa-onnx's script (takes a few minutes)")
    export_dir = os.path.join(work, "export")
    os.makedirs(export_dir, exist_ok=True)
    script = load_export_script(work)
    script.load_model = lambda name: model  # use the converted Apex weights instead of OpenAI's turbo
    old_cwd, old_argv = os.getcwd(), sys.argv
    try:
        os.chdir(export_dir)  # the script writes into the current folder
        sys.argv = ["export-onnx.py", "--model", "turbo"]  # turbo layout: 128 mels, external weights
        torch.set_num_threads(max(1, (os.cpu_count() or 2) // 2))
        with disable_sdpa():
            script.main()
    finally:
        os.chdir(old_cwd)
        sys.argv = old_argv
    return export_dir


def collect(export_dir: str, work: str) -> None:
    print("[4/4] Collecting the int8 model")
    out = os.path.join(work, MODEL_ID)
    os.makedirs(out, exist_ok=True)
    files = {"turbo-encoder.int8.onnx": "encoder.int8.onnx",
             "turbo-decoder.int8.onnx": "decoder.int8.onnx",
             "turbo-tokens.txt": "tokens.txt"}
    catalog = []
    for src, dst in files.items():
        target = os.path.join(out, dst)
        shutil.copyfile(os.path.join(export_dir, src), target)
        catalog.append({"Name": dst, "Size": os.path.getsize(target), "Sha256": sha256(target)})
    print(f"\nDone: {out}")
    print(json.dumps(catalog, indent=2))


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--work", default=os.path.join("artifacts", "convert", "hinglish"))
    args = p.parse_args()
    work = os.path.abspath(args.work)
    os.makedirs(work, exist_ok=True)

    snapshot = download_checkpoint(work)
    model = to_openai_whisper(snapshot)
    export_dir = export(model, work)
    collect(export_dir, work)
    return 0


if __name__ == "__main__":
    sys.exit(main())
