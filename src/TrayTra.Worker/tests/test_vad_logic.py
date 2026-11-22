import numpy as np

from traytra_worker.vad import AudioRing, SpeechGroup, SpeechGrouper

SR = 16000


def S(seconds: float) -> int:
    return int(seconds * SR)


def new() -> SpeechGrouper:
    # Defaults: merge gap 1.0 s, max group 20 s, pad 0.25 s.
    return SpeechGrouper(SR)


def test_close_segments_are_merged_into_one_group():
    g = new()
    g.add_segment(S(1.0), S(2.0))  # 1.0–3.0
    g.add_segment(S(3.6), S(1.0))  # 3.6–4.6 (gap 0.6 s < 1.0 s)
    g.finish(S(10))
    assert g.take_ready() == [SpeechGroup(S(0.75), S(4.85))]


def test_a_long_pause_starts_a_new_group_with_non_overlapping_padding():
    g = new()
    g.add_segment(S(1.0), S(1.0))  # 1–2
    g.add_segment(S(2.3) + S(1.0), S(1.0))  # 3.3–4.3, gap 1.3 s
    g.finish(S(4.3))
    groups = g.take_ready()
    assert len(groups) == 2
    assert groups[0].end == S(2.25)  # full 0.25 pad fits in the 1.3 s gap
    assert groups[1].start == S(3.05)
    assert groups[1].end == S(4.3)  # clamped to end of audio
    assert groups[0].end <= groups[1].start


def test_groups_never_exceed_the_maximum_length():
    g = new()
    for i in range(5):  # continuous speech, forced VAD splits every 8 s
        g.add_segment(S(i * 8.0), S(8.0))
    g.finish(S(40))
    groups = g.take_ready()
    assert all(x.length <= S(20) + 2 * S(0.25) for x in groups)
    for a, b in zip(groups, groups[1:]):
        assert a.end <= b.start  # back-to-back groups get no padding at the seam
    assert groups[0].start == 0
    assert groups[-1].end == S(40)


def test_group_is_released_early_once_silence_is_long_enough():
    g = new()
    g.add_segment(S(1.0), S(1.0))  # ends at 2.0
    g.advance_to(S(2.5), speech_active=False)
    assert g.take_ready() == []  # could still merge
    g.advance_to(S(3.5), speech_active=False)
    assert g.take_ready() == []  # past the merge gap, but the VAD may not have reported new speech yet
    g.advance_to(S(4.1), speech_active=False)
    assert len(g.take_ready()) == 1  # merge gap + margin of silence -> released


def test_speech_starting_inside_the_gap_is_merged_even_if_reported_late():
    # Live transcription checks often; the next word starts 0.7 s after the group, and the VAD
    # reports it only once it has heard enough of it.
    g = new()
    g.add_segment(S(1.0), S(1.0))  # ends at 2.0
    for t in (2.2, 2.5, 2.8, 3.0, 3.2):  # frequent checks while the VAD still says "silence"
        g.advance_to(S(t), speech_active=False)
    g.add_segment(S(2.7), S(1.0))  # the late-reported segment: gap 0.7 s < merge gap
    g.finish(S(5))
    assert len(g.take_ready()) == 1


def test_group_is_not_released_while_the_vad_is_inside_speech():
    g = new()
    g.add_segment(S(1.0), S(1.0))
    g.advance_to(S(15), speech_active=True)
    assert g.take_ready() == []
    g.add_segment(S(2.0), S(13.0))  # forced split: starts right where the first ended
    g.finish(S(15))
    assert len(g.take_ready()) == 1  # merged (14 s total)


def test_padding_never_goes_before_zero():
    g = new()
    g.add_segment(S(0.1), S(1.0))
    g.finish(S(2))
    assert g.take_ready()[0].start == 0


def test_empty_segments_are_ignored():
    g = new()
    g.add_segment(S(1), 0)
    g.finish(S(2))
    assert g.take_ready() == []


def test_audio_ring_extracts_by_absolute_index_and_clamps():
    ring = AudioRing(10)
    ring.append(np.arange(25, dtype=np.float32))
    assert ring.available_start == 15
    assert ring.written_end == 25
    assert ring.extract(20, 23).tolist() == [20, 21, 22]
    assert ring.extract(5, 17).tolist() == [15, 16]  # older part is gone
    assert ring.extract(24, 99).tolist() == [24]
    assert ring.extract(30, 40).size == 0


def test_audio_ring_wraps_across_many_small_appends():
    ring = AudioRing(7)
    for i in range(0, 30, 3):
        ring.append(np.arange(i, i + 3, dtype=np.float32))
    assert ring.extract(23, 30).tolist() == list(range(23, 30))
