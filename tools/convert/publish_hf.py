"""Publishes a converted model to the TrayTra owner's Hugging Face account and prints its catalog entry.

    $env:HF_TOKEN = "<write token>"
    .venv-publish\\Scripts\\python.exe tools\\convert\\publish_hf.py hinglish-apex
    .venv-publish\\Scripts\\python.exe tools\\convert\\publish_hf.py indicconformer-hi

(.venv-publish: py -3.12 -m venv .venv-publish, then pip install -r tools\\convert\\requirements-publish.txt)

Puts the files that convert_*.py wrote (artifacts/convert/<name>/<id>/) together with a model card
(tools/convert/cards/<id>.md) and the original license into artifacts/publish/<id>/, and uploads
that folder with upload_large_folder: chunked (Xet), retried and resumable, so a slow or flaky
connection only costs time. Run the same command again after an interruption to continue.

Then it checks every file at the exact URL TrayTra will download, anonymously like a user: size and
fingerprint (SHA-256 for large files, the git blob hash for small ones) must match the local file.
It prints the "Files" list for src/TrayTra.Core/Models/models.json, pinned to the uploaded commit, so
a later push to the repo can never change what TrayTra downloads.

The token is read from the environment only and never written anywhere.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import shutil
import sys

OWNER = "daxpatel235"
HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))

MODELS = {
    "hinglish-apex": {
        "repo": f"{OWNER}/sherpa-onnx-whisper-hindi2hinglish-apex-int8",
        "src": os.path.join(ROOT, "artifacts", "convert", "hinglish", "hinglish-apex"),
        "files": ["encoder.int8.onnx", "decoder.int8.onnx", "tokens.txt"],
        "license": "LICENSE-Apache-2.0.txt",
        # Built on Whisper: OpenAI's MIT notice travels with it.
        "extra": {"LICENSE-OpenAI-Whisper": "LICENSE-MIT-OpenAI-Whisper.txt"},
    },
    "indicconformer-hi": {
        "repo": f"{OWNER}/sherpa-onnx-indicconformer-hi-ctc-int8",
        "src": os.path.join(ROOT, "artifacts", "convert", "hindi", "indicconformer-hi"),
        "files": ["model.int8.onnx", "tokens.txt"],
        "license": "LICENSE-MIT-AI4Bharat.txt",
    },
    # Not converted: the unchanged sherpa-onnx release file, as installed (its SHA-256 is checked
    # against the catalog when downloaded). Hosted here so TrayTra downloads it from a pinned commit.
    "silero-vad": {
        "repo": f"{OWNER}/silero-vad",
        "src": os.path.join(os.environ.get("ProgramData", r"C:\ProgramData"), "TrayTra", "models", "silero-vad"),
        "files": ["silero_vad.onnx"],
        "license": "LICENSE-MIT-Silero.txt",
    },
}


def sha256(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def git_blob_sha1(path: str) -> str:
    h = hashlib.sha1(f"blob {os.path.getsize(path)}\0".encode())
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def stage(model_id: str, src: str) -> tuple[str, list[dict]]:
    """artifacts/publish/<id>/ with the model files (hard links: no extra disk space), card and license."""
    m = MODELS[model_id]
    out = os.path.join(ROOT, "artifacts", "publish", model_id)
    os.makedirs(out, exist_ok=True)
    files = []
    for name in m["files"]:
        path = os.path.join(src, name)
        if not os.path.isfile(path):
            sys.exit(f"Missing {path}. Run the conversion first.")
        target = os.path.join(out, name)
        if not (os.path.isfile(target) and os.path.samefile(path, target)):
            if os.path.exists(target):
                os.remove(target)
            try:
                os.link(path, target)
            except OSError:
                shutil.copyfile(path, target)
        files.append({"Name": name, "Path": target, "Size": os.path.getsize(path), "Sha256": sha256(path)})

    with open(os.path.join(HERE, "cards", f"{model_id}.md"), encoding="utf-8") as f:
        card = f.read()
    table = "\n".join(f"| `{x['Name']}` | {x['Size']:,} | `{x['Sha256']}` |" for x in files)
    card = card.replace("{{FILES}}", "| File | Bytes | SHA-256 |\n|---|---:|---|\n" + table)
    with open(os.path.join(out, "README.md"), "w", encoding="utf-8", newline="\n") as f:
        f.write(card)
    shutil.copyfile(os.path.join(HERE, "cards", m["license"]), os.path.join(out, "LICENSE"))
    for name, source in m.get("extra", {}).items():
        shutil.copyfile(os.path.join(HERE, "cards", source), os.path.join(out, name))
    return out, files


def docs(model_id: str) -> list[str]:
    """The card and license files (everything uploaded besides the model files)."""
    return ["README.md", "LICENSE", *MODELS[model_id].get("extra", {})]


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("model", choices=sorted(MODELS))
    p.add_argument("--dir", help="folder with the model files (default: the convert script's output)")
    p.add_argument("--docs-only", action="store_true",
                   help="update only the card and license files (the model files are already uploaded)")
    args = p.parse_args()

    os.environ.setdefault("HF_HUB_DOWNLOAD_TIMEOUT", "120")
    os.environ.setdefault("HF_HUB_ETAG_TIMEOUT", "60")
    from huggingface_hub import HfApi, get_hf_file_metadata, hf_hub_url

    token = os.environ.get("HF_TOKEN")
    if not token:
        sys.exit("Set HF_TOKEN to a Hugging Face token with write access to your account.")
    m = MODELS[args.model]
    folder, files = stage(args.model, os.path.abspath(args.dir or m["src"]))

    api = HfApi(token=token)
    user = api.whoami()["name"]
    if user != OWNER:
        sys.exit(f"The token belongs to {user}, not {OWNER}.")

    repo = m["repo"]
    print(f"Publishing {args.model} to https://huggingface.co/{repo}", flush=True)
    api.create_repo(repo, repo_type="model", private=False, exist_ok=True)
    if args.docs_only:
        api.upload_folder(repo_id=repo, folder_path=folder, repo_type="model", allow_patterns=docs(args.model),
                          commit_message="Update model card and license files")
    else:
        api.upload_large_folder(repo_id=repo, folder_path=folder, repo_type="model", num_workers=2,
                                allow_patterns=[x["Name"] for x in files] + docs(args.model))
    sha = api.model_info(repo).sha
    print(f"Commit {sha}", flush=True)

    # What a user downloads: the pinned URL, without a token.
    for x in files:
        meta = get_hf_file_metadata(hf_hub_url(repo, x["Name"], revision=sha), token=False)
        etag = (meta.etag or "").strip('"')
        if meta.size != x["Size"] or etag not in (x["Sha256"], git_blob_sha1(x["Path"])):
            sys.exit(f"{x['Name']} on Hugging Face does not match the local file (size {meta.size}, etag {etag}).")
    print("Verified: every file at its pinned URL matches the local file.", flush=True)

    entry = [{"Name": x["Name"], "Url": f"https://huggingface.co/{repo}/resolve/{sha}/{x['Name']}",
              "Size": x["Size"], "Sha256": x["Sha256"]} for x in files]
    print(json.dumps({"Homepage": f"https://huggingface.co/{repo}", "Files": entry}, indent=2))
    return 0


if __name__ == "__main__":
    sys.exit(main())
