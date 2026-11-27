from traytra_worker import messages
from traytra_worker.corrections import Corrector, Rule, from_wire


def fix(text, *rules):
    return Corrector([Rule(a, b) for a, b in rules]).apply(text)


def test_no_rules_changes_nothing():
    c = Corrector([])
    assert not c
    assert c.apply("Hello world.") == "Hello world."


def test_plain_word_fixes_the_spelling_whatever_the_case():
    assert fix("I use traytra and TRAYTRA daily.", ("TrayTra", "TrayTra")) == "I use TrayTra and TrayTra daily."


def test_replacement_matches_any_spacing_and_case():
    assert fix("Open Tray  tra now", ("tray tra", "TrayTra")) == "Open TrayTra now"


def test_only_whole_words_are_replaced():
    assert fix("cat category concat cat.", ("cat", "dog")) == "dog category concat dog."


def test_longest_rule_wins_and_results_are_not_replaced_again():
    rules = (("new york", "NYC"), ("new york city", "New York City"), ("NYC", "should not happen"))
    assert fix("I love new york city and new york.", *rules) == "I love New York City and NYC."


def test_sentence_start_keeps_its_capital_for_lower_case_replacements():
    assert fix("Gonna go. I'm gonna stay.", ("gonna", "going to")) == "Going to go. I'm going to stay."


def test_mixed_case_replacement_is_kept_as_written():
    assert fix("Kuber netties is great", ("kuber netties", "Kubernetes")) == "Kubernetes is great"


def test_devanagari_whole_words():
    # "नमस्ते" must not match inside a longer word; vowel signs aren't \w in Python.
    assert fix("नमस्ते दोस्त, नमस्तेजी", ("नमस्ते", "नमस्कार")) == "नमस्कार दोस्त, नमस्तेजी"


def test_special_characters_are_literal():
    assert fix("I write c++ and c#", ("c++", "C++"), ("c#", "C#")) == "I write C++ and C#"


def test_first_rule_for_a_phrase_wins_and_empty_rules_are_ignored():
    assert fix("hello", ("hello", "Hi"), ("HELLO", "Hey"), ("", "x"), ("y", " ")) == "Hi"


def test_wire_format_skips_bad_entries():
    rules = from_wire([{"From": "a", "To": "b"}, {"From": 1, "To": "x"}, "junk", {"To": "y"}])
    assert rules == [Rule("a", "b")]
    assert from_wire(None) == []


def test_job_without_corrections_parses():
    job = messages.TranscriptionJob.from_wire({
        "JobId": "j", "Mode": "Mic", "StartedAt": "2026-11-20T21:45:03+05:30", "Tracks": [],
        "Language": "English", "Model": {"Id": "m", "Kind": "Whisper"}, "ModelDir": "d", "VadModelPath": "v",
        "Output": {"Folder": "f", "FileNamePattern": "p"},
    })
    assert job.corrections == [] and job.output.write_srt is False
