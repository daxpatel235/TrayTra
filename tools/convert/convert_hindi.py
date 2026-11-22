"""One-time conversion: AI4Bharat IndicConformer (.nemo, MIT) -> sherpa-onnx NeMo CTC, Hindi only (int8).

    $env:HF_TOKEN = "<read token>"        # after accepting AI4Bharat's terms on Hugging Face
    .venv-nemo\\Scripts\\python.exe tools\\convert\\convert_hindi.py [--work artifacts\\convert\\hindi]

Needs the NeMo toolkit in its own environment, .venv-nemo (see tools\\convert\\requirements-nemo.txt).

The checkpoint is AI4Bharat's multilingual hybrid RNN-T/CTC Conformer: one encoder for 22 languages
and a "multisoftmax" output layer of 22 x 256 tokens, one block per language. For a language it
scores only that language's block plus the blank token. Stock NeMo can't load it (the multilingual
tokenizer and multisoftmax are in AI4Bharat's fork), so this script rebuilds what the model computes
for Hindi as a standard NeMo CTC model, which sherpa-onnx runs as is:

  - the encoder (and feature extractor) weights, unchanged;
  - the CTC output layer cut down to Hindi's 256 rows plus the blank row;
  - Hindi's own SentencePiece tokenizer from the checkpoint.

It checks that Hindi's block of the joint vocabulary is exactly Hindi's tokenizer, piece by piece,
then exports to ONNX with sherpa-onnx's metadata and quantizes the weights to int8. The RNN-T branch
is not used. The token is read from the environment only and never written anywhere.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
import tarfile
import time

REPO = "ai4bharat/indicconformer_stt_hi_hybrid_ctc_rnnt_large"
REVISION = "deada84ce880997c56ee933aa21571d768264700"
NEMO_FILE = "indicconformer_stt_hi_hybrid_rnnt_large.nemo"
LANGUAGE = "hi"
MODEL_ID = "indicconformer-hi"


def sha256(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def download(work: str) -> str:
    os.environ.setdefault("HF_HUB_DOWNLOAD_TIMEOUT", "120")  # the default 10 s fails on slow connections
    from huggingface_hub import hf_hub_download

    token = os.environ.get("HF_TOKEN")
    if not token:
        sys.exit("Set HF_TOKEN to a Hugging Face read token (after accepting AI4Bharat's terms for the model).")
    print(f"[1/5] Downloading {REPO} @ {REVISION[:7]}", flush=True)
    # A plain folder, not the symlinked HF cache (symlinks need admin rights or Developer Mode on Windows).
    # A dropped connection resumes from the partial file.
    for attempt in range(1, 11):
        try:
            return hf_hub_download(REPO, NEMO_FILE, revision=REVISION, token=token, local_dir=os.path.join(work, "source"))
        except (OSError, ConnectionError) as ex:  # requests' network errors are OSErrors
            if attempt == 10:
                raise
            print(f"      connection problem ({type(ex).__name__}); retrying in {10 * attempt} s", flush=True)
            time.sleep(10 * attempt)


def unpack(nemo_path: str, work: str):
    """model_config.yaml, the weights and Hindi's tokenizer files out of the .nemo archive."""
    from omegaconf import OmegaConf

    print("[2/5] Unpacking the checkpoint", flush=True)
    out = os.path.join(work, "unpacked")
    os.makedirs(out, exist_ok=True)
    with tarfile.open(nemo_path) as tar:
        names = {os.path.basename(m.name): m for m in tar.getmembers() if m.isfile()}
        tar.extract(names["model_config.yaml"], out, filter="data")
        cfg = OmegaConf.load(os.path.join(out, names["model_config.yaml"].name))
        if cfg.tokenizer.get("type") != "multilingual" or not cfg.decoder.get("multisoftmax"):
            sys.exit("Unexpected checkpoint: expected a multilingual tokenizer with multisoftmax outputs.")
        lang = cfg.tokenizer.langs[LANGUAGE]

        tok_dir = os.path.join(work, "tokenizer-hi")
        os.makedirs(tok_dir, exist_ok=True)
        for key, target in (("model_path", "tokenizer.model"), ("vocab_path", "vocab.txt"),
                            ("spe_tokenizer_vocab", "tokenizer.vocab")):
            member = names[lang[key].removeprefix("nemo:")]
            with tar.extractfile(member) as src, open(os.path.join(tok_dir, target), "wb") as dst:
                dst.write(src.read())

        weights = os.path.join(out, "model_weights.ckpt")
        if not os.path.isfile(weights) or os.path.getsize(weights) != names["model_weights.ckpt"].size:
            tar.extract(names["model_weights.ckpt"], out, filter="data")
            weights = os.path.join(out, names["model_weights.ckpt"].name)
    return cfg, weights, tok_dir


def build_hindi_ctc(cfg, weights: str, tok_dir: str):
    import signal

    import sentencepiece as spm
    import torch
    from omegaconf import OmegaConf

    if not hasattr(signal, "SIGKILL"):  # Windows: NeMo 2.0.0 uses it as a default in a training-only option
        signal.SIGKILL = signal.SIGTERM
    from nemo.collections.asr.models import EncDecCTCModelBPE

    print("[3/5] Rebuilding the Hindi CTC model", flush=True)
    langs = list(cfg.tokenizer.langs.keys())
    joint_vocab = list(cfg.aux_ctc.decoder.vocabulary)
    per_lang = len(joint_vocab) // len(langs)
    if per_lang * len(langs) != len(joint_vocab):
        sys.exit(f"{len(joint_vocab)} tokens do not split evenly over {len(langs)} languages.")
    offset = langs.index(LANGUAGE) * per_lang

    sp = spm.SentencePieceProcessor(model_file=os.path.join(tok_dir, "tokenizer.model"))
    pieces = [sp.id_to_piece(i) for i in range(sp.get_piece_size())]
    if pieces != joint_vocab[offset:offset + per_lang]:
        sys.exit("Hindi's tokenizer does not match its block of the joint vocabulary; refusing to guess.")
    print(f"      {len(langs)} languages x {per_lang} tokens; Hindi = tokens {offset}..{offset + per_lang - 1}", flush=True)

    state = torch.load(weights, map_location="cpu", weights_only=True)
    w, b = state["ctc_decoder.decoder_layers.0.weight"], state["ctc_decoder.decoder_layers.0.bias"]
    if w.shape[0] != len(joint_vocab) + 1:
        sys.exit(f"Unexpected CTC output layer {tuple(w.shape)}: expected {len(joint_vocab)} tokens + blank.")
    rows = list(range(offset, offset + per_lang)) + [len(joint_vocab)]  # Hindi's block, then the blank

    ctc_cfg = OmegaConf.create({
        "sample_rate": cfg.sample_rate,
        "preprocessor": OmegaConf.to_container(cfg.preprocessor),
        "encoder": OmegaConf.to_container(cfg.encoder),
        "decoder": {"_target_": "nemo.collections.asr.modules.ConvASRDecoder",
                    "feat_in": int(cfg.aux_ctc.decoder.feat_in), "num_classes": per_lang, "vocabulary": pieces},
        "tokenizer": {"dir": tok_dir, "type": "bpe"},
    })
    model = EncDecCTCModelBPE(cfg=ctc_cfg)

    keep = {k: v for k, v in state.items() if k.startswith(("preprocessor.", "encoder."))}
    keep["decoder.decoder_layers.0.weight"] = w[rows].clone()
    keep["decoder.decoder_layers.0.bias"] = b[rows].clone()
    missing, unexpected = model.load_state_dict(keep, strict=False)
    missing = [k for k in missing if not k.startswith("preprocessor.")]  # feature buffers are recomputed
    if missing or unexpected:
        sys.exit(f"Weights do not fit the rebuilt model. Missing: {missing[:5]} Unexpected: {unexpected[:5]}")
    model.eval()
    return model, pieces


def export(model, pieces: list[str], work: str) -> None:
    import onnx
    import torch
    from onnxruntime.quantization import QuantType, quantize_dynamic

    print("[4/5] Exporting to ONNX + int8", flush=True)
    out = os.path.join(work, MODEL_ID)
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, "tokens.txt"), "w", encoding="utf-8", newline="\n") as f:
        for i, piece in enumerate(pieces):
            f.write(f"{piece} {i}\n")
        f.write(f"<blk> {len(pieces)}\n")

    fp32 = os.path.join(work, "model.onnx")
    with torch.no_grad():
        model.export(fp32)

    cfg = model.cfg
    normalize = cfg.preprocessor.get("normalize", "NA")
    meta = {
        "vocab_size": len(pieces) + 1,
        "normalize_type": "" if normalize == "NA" else normalize,
        "subsampling_factor": int(cfg.encoder.get("subsampling_factor", 4)),
        "model_type": "EncDecCTCModelBPE",
        "version": "1",
        "model_author": "AI4Bharat",
        "url": f"https://huggingface.co/{REPO}",
        "comment": "Hindi only: the multilingual model's CTC branch with Hindi's output block (TrayTra tools/convert/convert_hindi.py)",
    }
    m = onnx.load(fp32)
    while len(m.metadata_props):
        m.metadata_props.pop()
    for k, v in meta.items():
        p = m.metadata_props.add()
        p.key, p.value = k, str(v)
    onnx.save(m, fp32)
    print(f"      features: {cfg.preprocessor.get('features')} mels, metadata: {meta}", flush=True)
    quantize_dynamic(model_input=fp32, model_output=os.path.join(out, "model.int8.onnx"), weight_type=QuantType.QUInt8)


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--work", default=os.path.join("artifacts", "convert", "hindi"))
    args = p.parse_args()
    work = os.path.abspath(args.work)
    os.makedirs(work, exist_ok=True)

    cfg, weights, tok_dir = unpack(download(work), work)
    model, pieces = build_hindi_ctc(cfg, weights, tok_dir)
    export(model, pieces, work)

    print("[5/5] Files for the model catalog", flush=True)
    out = os.path.join(work, MODEL_ID)
    files = [{"Name": n, "Size": os.path.getsize(os.path.join(out, n)), "Sha256": sha256(os.path.join(out, n))}
             for n in ("model.int8.onnx", "tokens.txt")]
    print(f"\nDone: {out}")
    print(json.dumps(files, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
