from datetime import datetime

import pytest

from traytra_worker.formatter import Header, Segment, format_time, format_transcript, merge_turns, split_sentences

TALK = [
    Segment(0.5, 3.0, "Hello there. How are you?"),
    Segment(3.4, 6.0, "I am fine."),
    Segment(10.0, 12.0, "New topic after a pause!"),  # 4 s gap -> new paragraph
]


def test_paragraphs_without_timestamps():
    assert format_transcript(TALK) == "Hello there. How are you? I am fine.\n\nNew topic after a pause!\n"


def test_paragraphs_with_paragraph_timestamps():
    assert format_transcript(TALK, "Paragraphs", "EveryParagraph") == \
        "[00:00:00] Hello there. How are you? I am fine.\n\n[00:00:10] New topic after a pause!\n"


def test_paragraphs_with_line_timestamps_put_each_segment_on_its_own_line():
    assert format_transcript(TALK, "Paragraphs", "EveryLine") == \
        "[00:00:00] Hello there. How are you?\n[00:00:03] I am fine.\n\n[00:00:10] New topic after a pause!\n"


def test_one_sentence_per_line():
    assert format_transcript(TALK, "SentencePerLine", "Off") == \
        "Hello there.\nHow are you?\nI am fine.\n\nNew topic after a pause!\n"


def test_sentence_split_handles_devanagari_danda():
    assert split_sentences("मेरा नाम राम है। आप कैसे हैं?") == ["मेरा नाम राम है।", "आप कैसे हैं?"]


def test_header_is_included_when_requested():
    header = Header(datetime(2026, 11, 20, 21, 45, 3), 83.7, "Mic", "English", "Parakeet v2")
    text = format_transcript(TALK[:1], header=header)
    assert text.startswith("Date:     2026-11-20 21:45:03\nDuration: 00:01:23\nMode:     Mic\n"
                           "Language: English\nModel:    Parakeet v2\n")
    assert text.endswith("Hello there. How are you?\n")


@pytest.mark.parametrize("seconds,expected", [(0, "00:00:00"), (59.9, "00:00:59"), (3725, "01:02:05"),
                                              (36000 * 2.5, "25:00:00"), (-3, "00:00:00")])
def test_time_format_shows_hours(seconds, expected):
    assert format_time(seconds) == expected


def test_blank_segments_are_skipped():
    assert format_transcript([Segment(0, 1, "  "), Segment(1, 2, "Only this.")]) == "Only this.\n"


# ---- Both mode ----------------------------------------------------------------------------------

CALL = [
    Segment(5.2, 6.8, "Yes, loud and clear.", "Me"),
    Segment(3.1, 4.9, "Hi, can you hear me?", "Device"),
    Segment(7.0, 8.0, "Great.", "Device"),
    Segment(8.5, 9.5, "Let's start.", "Device"),  # same speaker, short gap -> same turn
]


def test_both_mode_merges_tracks_by_start_time_with_labels_and_timestamps():
    assert format_transcript(CALL, "Paragraphs", "EveryLine") == (
        "[00:00:03] [Device]: Hi, can you hear me?\n"
        "[00:00:05] [Me]: Yes, loud and clear.\n"
        "[00:00:07] [Device]: Great. Let's start.\n"
    )


def test_both_mode_without_timestamps():
    assert format_transcript(CALL, "Paragraphs", "Off") == (
        "[Device]: Hi, can you hear me?\n[Me]: Yes, loud and clear.\n[Device]: Great. Let's start.\n"
    )


def test_both_mode_sentence_per_line_stamps_only_first_line_of_a_turn():
    assert format_transcript(CALL[2:], "SentencePerLine", "EveryParagraph") == (
        "[00:00:07] [Device]: Great.\n[Device]: Let's start.\n"
    )


def test_merge_turns_splits_same_speaker_after_a_long_pause():
    turns = merge_turns([Segment(0, 1, "One.", "Me"), Segment(5, 6, "Two.", "Me")])
    assert [t.text for t in turns] == ["One.", "Two."]


def test_merge_turns_keeps_overlapping_speakers_in_start_order():
    turns = merge_turns([Segment(2, 6, "Long device talk.", "Device"), Segment(3, 4, "Mm-hmm.", "Me")])
    assert [t.speaker for t in turns] == ["Device", "Me"]
