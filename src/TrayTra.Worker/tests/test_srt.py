import re

from traytra_worker.formatter import (SRT_LINE_CHARS, Segment, format_srt, format_srt_time, plain_text,
                                      srt_cues)


def test_srt_time_format():
    assert format_srt_time(0) == "00:00:00,000"
    assert format_srt_time(3723.4567) == "01:02:03,457"
    assert format_srt_time(-1) == "00:00:00,000"


def test_simple_cues_are_numbered_and_timed():
    srt = format_srt([Segment(1.0, 2.5, "Hello there."), Segment(3.0, 5.0, "How are you?")])
    assert srt == (
        "1\n00:00:01,000 --> 00:00:02,500\nHello there.\n\n"
        "2\n00:00:03,000 --> 00:00:05,000\nHow are you?\n"
    )


def test_both_mode_cues_carry_the_speaker():
    srt = format_srt([Segment(4, 5, "Yes.", "Me"), Segment(1, 3, "Can you hear me?", "Device")])
    assert srt.index("[Device] Can you hear me?") < srt.index("[Me] Yes.")


def test_long_segment_is_split_with_proportional_times_and_two_lines_max():
    text = " ".join(["This is a fairly long sentence that keeps going."] * 4)
    cues = srt_cues([Segment(10.0, 30.0, text)])
    assert len(cues) > 1
    assert cues[0][0] == 10.0 and abs(cues[-1][1] - 30.0) < 1e-6
    for (s1, e1, _), (s2, _e2, _) in zip(cues, cues[1:]):
        assert s1 < e1 <= s2 + 1e-9
    for block in format_srt([Segment(10.0, 30.0, text)]).split("\n\n"):
        lines = block.strip().split("\n")[2:]
        assert 1 <= len(lines) <= 2 and all(len(l) <= SRT_LINE_CHARS for l in lines)


def test_short_cues_are_stretched_but_never_overlap_the_next():
    cues = srt_cues([Segment(1.0, 1.1, "Hi."), Segment(1.5, 1.6, "Yo.")])
    assert cues[0] == (1.0, 1.5, "Hi.")
    assert cues[1][1] >= 1.5 + 0.8 - 1e-9


def test_empty_segments_are_skipped():
    assert format_srt([Segment(0, 1, "  ")]) == ""
    assert re.match(r"^1\n", format_srt([Segment(0, 1, ""), Segment(1, 2, "x")]))


def test_plain_text_has_no_timestamps_or_header():
    segs = [Segment(0.5, 3.0, "Hello there."), Segment(10.0, 12.0, "New topic!")]
    assert plain_text(segs) == "Hello there.\n\nNew topic!"
    assert plain_text([Segment(0, 1, "Hi.", "Me")]) == "[Me]: Hi."
