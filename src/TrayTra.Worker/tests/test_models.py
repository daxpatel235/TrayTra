"""Model kinds: wire format, engine selection and errors (no model files needed)."""

import json
import os

import pytest

from traytra_worker import asr
from traytra_worker.cli import CLI_MODELS
from traytra_worker.messages import ModelSpec

CATALOG = os.path.join(os.path.dirname(__file__), "..", "..", "TrayTra.Core", "Models", "models.json")


def spec(**kw) -> ModelSpec:
    base = dict(id="m", display_name="Model", kind="Whisper", encoder="", decoder="", joiner="", tokens="", license="")
    base.update(kw)
    return ModelSpec(**base)


def test_whisper_and_ctc_fields_come_from_the_wire():
    m = ModelSpec.from_wire({"Id": "hinglish-apex", "Kind": "Whisper", "Encoder": "e.onnx", "Decoder": "d.onnx",
                             "Tokens": "t.txt", "WhisperLanguage": "en", "Model": ""})
    assert (m.kind, m.whisper_language, m.joiner, m.model) == ("Whisper", "en", "", "")
    ctc = ModelSpec.from_wire({"Id": "indicconformer-hi", "Kind": "NemoCtc", "Model": "model.int8.onnx", "Tokens": "tokens.txt"})
    assert ctc.model == "model.int8.onnx" and ctc.whisper_language == ""


def test_older_trays_without_the_new_fields_still_parse():
    m = ModelSpec.from_wire({"Id": "parakeet-v2-en", "Kind": "NemoTransducer", "Encoder": "e", "Decoder": "d",
                             "Joiner": "j", "Tokens": "t"})
    assert m.model == "" and m.whisper_language == ""


@pytest.mark.parametrize("kind", ["NemoTransducer", "NemoCtc", "Whisper"])
def test_every_catalog_kind_has_an_engine(kind):
    assert kind in asr._ENGINES


def test_unknown_kind_is_reported_clearly(tmp_path):
    with pytest.raises(NotImplementedError, match="Speechless"):
        asr.create_engine(spec(kind="Speechless"), str(tmp_path), 1)


def test_missing_model_file_names_the_file_and_the_fix(tmp_path):
    with pytest.raises(FileNotFoundError, match=r"encoder\.onnx.*Settings → Models"):
        asr.create_engine(spec(encoder="encoder.onnx", decoder="decoder.onnx", tokens="tokens.txt"), str(tmp_path), 1)


def test_cli_models_match_the_catalog():
    with open(CATALOG, encoding="utf-8") as f:
        catalog = {m["Id"]: m for m in json.load(f)["Models"]}
    for model_id, m in CLI_MODELS.items():
        c = catalog[model_id]
        assert c["Kind"] == m["kind"]
        assert m["language"] in c["Languages"]
        for role in ("Encoder", "Decoder", "Joiner", "Model", "Tokens", "WhisperLanguage"):
            assert c.get(role, "") == m.get(role.lower() if role != "WhisperLanguage" else "whisper_language", ""), (model_id, role)


@pytest.mark.parametrize("text, kept", [
    ("nan", ""), ("Nan.", ""), (" NAN ", ""), ("nannannannan", ""), ("nan nan, nan.", ""),
    ("Naan", "Naan"), ("nana", "nana"),
    ("Aap pandrah log hain.", "Aap pandrah log hain."),
    ("Garlic nan aur dal", "Garlic nan aur dal"),  # the word inside real speech stays
])
def test_whisper_drops_the_hinglish_empty_marker(text, kept):
    assert asr.drop_empty_marker(text) == kept


@pytest.mark.parametrize("text, kept", [
    # loops (3+ copies in a row) are kept once
    ("or in extreme cases or in extreme cases or in extreme cases", "or in extreme cases"),
    ("It works, van van van van van van", "It works, van"),
    ("पर पर पर पर पर", "पर"),
    ("उसने किया किया किया किया", "उसने किया"),          # word ending in a vowel sign
    ("ok. ok. ok. ok.", "ok."),
    # real speech is left alone
    ("that that is fine", "that that is fine"),
    ("pukka pukka", "pukka pukka"),
    ("Aap pandrah log hain.", "Aap pandrah log hain."),
    ("van vanilla vanilla", "van vanilla vanilla"),
    # no letters or digits = no speech
    ("... ... ...", ""), ("…", ""),
])
def test_whisper_repetition_loops_are_collapsed(text, kept):
    assert asr.collapse_loops(text) == kept


def test_whisper_uses_short_tail_padding():
    # 3 s instead of sherpa-onnx's 10 s default: 1.4-1.56x faster, same accuracy (see asr.py).
    assert asr.WHISPER_TAIL_FRAMES == 300
