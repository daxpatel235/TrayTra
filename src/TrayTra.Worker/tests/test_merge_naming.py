import os
from datetime import datetime

import pytest

from traytra_worker import naming
from traytra_worker.formatter import Segment
from traytra_worker.merge import drop_echo_duplicates

# ---- echo duplicates (Both mode without headphones) ---------------------------------------------


def test_mic_segment_that_repeats_the_device_audio_is_dropped():
    segs = [
        Segment(3.0, 5.0, "Hi, can you hear me?", "Device"),
        Segment(3.1, 5.1, "hi can you hear me", "Me"),  # the speakers, picked up by the mic
        Segment(6.0, 7.0, "Yes, loud and clear.", "Me"),
    ]
    kept = drop_echo_duplicates(segs, "Me", "Device")
    assert [s.text for s in kept] == ["Hi, can you hear me?", "Yes, loud and clear."]


def test_mic_segment_with_own_words_during_device_audio_is_kept():
    segs = [
        Segment(3.0, 6.0, "So the quarterly numbers look good overall.", "Device"),
        Segment(3.5, 5.5, "Sorry, could you repeat that?", "Me"),
    ]
    assert len(drop_echo_duplicates(segs, "Me", "Device")) == 2


def test_echo_followed_by_own_answer_in_one_segment_keeps_only_the_answer():
    segs = [
        Segment(0.0, 1.8, "Can you hear me?", "Device"),
        Segment(0.1, 4.0, "can you hear me? Yes, loud and clear.", "Me"),
    ]
    kept = drop_echo_duplicates(segs, "Me", "Device")
    assert [s.text for s in kept] == ["Can you hear me?", "Yes, loud and clear."]


def test_short_common_phrases_are_not_cut():
    segs = [
        Segment(0.0, 2.0, "Okay, thank you, see you.", "Device"),
        Segment(0.5, 3.0, "Thank you, I will call back tomorrow morning.", "Me"),  # only 2 words in a row match
    ]
    kept = drop_echo_duplicates(segs, "Me", "Device")
    assert kept[1].text == "Thank you, I will call back tomorrow morning."


def test_similar_words_at_a_different_time_are_kept():
    segs = [Segment(0, 2, "Thank you.", "Device"), Segment(10, 11, "Thank you.", "Me")]
    assert len(drop_echo_duplicates(segs, "Me", "Device")) == 2


def test_a_reply_right_after_the_device_speech_is_never_cut():
    segs = [
        Segment(10.0, 18.0, "We can talk to the team about it next week.", "Device"),
        Segment(18.5, 21.0, "Yes, I want to be sure that we have the numbers.", "Me"),
    ]
    assert [s.text for s in drop_echo_duplicates(segs, "Me", "Device")] == [s.text for s in segs]


def test_three_common_words_during_device_speech_are_not_cut():
    segs = [
        Segment(30.0, 36.0, "I spoke to the client about the plan yesterday.", "Device"),
        Segment(31.0, 34.0, "Did you talk about the plan with them?", "Me"),  # "about the plan": 3 words
    ]
    kept = [s.text for s in drop_echo_duplicates(segs, "Me", "Device")]
    assert "Did you talk about the plan with them?" in kept


def test_echo_filter_does_nothing_without_device_segments():
    segs = [Segment(0, 1, "Hello.", "Me")]
    assert drop_echo_duplicates(segs, "Me", "Device") == segs


# ---- file names (same cases as tests/TrayTra.Tests/FileNamerTests.cs) ---------------------------

START = datetime(2026, 11, 20, 21, 45, 3)


def test_default_pattern_matches_spec_example():
    assert naming.expand("transcript_{date}_{time}_{mode}", START, "Both", "English") == \
        "transcript_2026-11-20_21-45-03_both"


@pytest.mark.parametrize("lang,token", [("English", "en"), ("Hindi", "hi"), ("Hinglish", "hinglish"), ("Auto", "auto")])
def test_lang_token(lang, token):
    assert naming.expand("x_{lang}", START, "Mic", lang) == f"x_{token}"


def test_tokens_are_case_insensitive():
    assert naming.expand("{MODE}-{Date}", START, "Mic", "English") == "mic-2026-11-20"


def test_empty_pattern_falls_back_to_default():
    assert naming.expand("  ", START, "Device", "English") == "transcript_2026-11-20_21-45-03_device"


@pytest.mark.parametrize("pattern,expected", [
    ("a:b*c?d", "a_b_c_d"), ("notes/{mode}", "notes_mic"), ("trailing. ", "trailing"),
    ("CON", "_CON"), ("com1", "_com1"), ("console", "console"), ("...", "transcript"),
])
def test_sanitizes_invalid_names(pattern, expected):
    assert naming.expand(pattern, START, "Mic", "English") == expected


def test_make_unique_never_reuses_an_existing_name():
    existing = {os.path.join("C:\\t", "a.txt"), os.path.join("C:\\t", "a_2.txt")}
    assert naming.make_unique("C:\\t", "a", "txt", existing.__contains__) == os.path.join("C:\\t", "a_3.txt")
    assert naming.make_unique("C:\\t", "b", ".txt", existing.__contains__) == os.path.join("C:\\t", "b.txt")
