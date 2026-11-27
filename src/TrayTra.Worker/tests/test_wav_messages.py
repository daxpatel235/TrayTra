import json
import struct
import wave

import numpy as np

from traytra_worker import messages
from traytra_worker.messages import Exit, StartJob, TranscriptionResult, Unknown
from traytra_worker.wav import Resampler, WavSource

# ---- WAV ----------------------------------------------------------------------------------------


def _write_wav(path, samples: np.ndarray, rate=16000, channels=1):
    pcm = (np.clip(samples, -1, 1) * 32767).astype("<i2")
    with wave.open(str(path), "wb") as w:
        w.setnchannels(channels)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(pcm.tobytes())


def _read_all(path) -> np.ndarray:
    with WavSource(str(path), chunk_seconds=0.3) as src:
        return np.concatenate(list(src.chunks()))


def test_reads_16k_mono_exactly(tmp_path):
    x = np.linspace(-0.5, 0.5, 16000 * 2, dtype=np.float32)
    _write_wav(tmp_path / "a.wav", x)
    y = _read_all(tmp_path / "a.wav")
    assert len(y) == len(x)
    assert np.max(np.abs(y - x)) < 1e-3


def test_crashed_recording_with_zero_sizes_is_read_to_end_of_file(tmp_path):
    p = tmp_path / "crash.wav"
    _write_wav(p, np.full(8000, 0.25, dtype=np.float32))
    raw = bytearray(p.read_bytes())
    raw[4:8] = struct.pack("<I", 0)  # RIFF size never updated
    raw[40:44] = struct.pack("<I", 0)  # data size never updated
    p.write_bytes(bytes(raw))
    with WavSource(str(p)) as src:
        assert src.frames == 8000
    assert len(_read_all(p)) == 8000


def test_stale_data_size_larger_than_file_is_clamped(tmp_path):
    p = tmp_path / "stale.wav"
    _write_wav(p, np.zeros(1600, dtype=np.float32))
    raw = bytearray(p.read_bytes())
    raw[40:44] = struct.pack("<I", 10_000_000)
    p.write_bytes(bytes(raw))
    with WavSource(str(p)) as src:
        assert src.frames == 1600


def test_stereo_48k_is_downmixed_and_resampled_keeping_pitch_and_length(tmp_path):
    t = np.arange(48000 * 2) / 48000
    tone = 0.5 * np.sin(2 * np.pi * 440 * t)
    stereo = np.stack([tone, tone], axis=1).reshape(-1)
    _write_wav(tmp_path / "s.wav", stereo, rate=48000, channels=2)
    y = _read_all(tmp_path / "s.wav")
    assert abs(len(y) - 32000) <= 2
    spectrum = np.abs(np.fft.rfft(y[1600:-1600]))
    peak_hz = np.argmax(spectrum) * 16000 / len(y[1600:-1600])
    assert abs(peak_hz - 440) < 5
    assert 0.45 < np.max(np.abs(y[1600:-1600])) < 0.55


def test_resampler_removes_frequencies_above_the_new_nyquist():
    t = np.arange(48000) / 48000
    alias = np.sin(2 * np.pi * 12000 * t).astype(np.float32)  # 12 kHz can't exist at 16 kHz
    r = Resampler(48000, 16000)
    y = np.concatenate([r.process(alias[i:i + 4800]) for i in range(0, 48000, 4800)] + [r.flush()])
    assert np.sqrt(np.mean(y[200:-200] ** 2)) < 0.05


def _header(data_size: int = 0) -> bytes:
    # 16 kHz mono 16-bit PCM, data size as a recorder leaves it before its first header refresh.
    return (b"RIFF" + struct.pack("<I", 36 + data_size) + b"WAVE" + b"fmt " +
            struct.pack("<IHHIIHH", 16, 1, 1, 16000, 32000, 2, 16) + b"data" + struct.pack("<I", data_size))


def test_live_source_follows_a_file_that_is_still_being_written(tmp_path):
    p = tmp_path / "rec.wav"
    with open(p, "wb") as w:
        w.write(_header())
        w.write(np.full(8000, 1000, "<i2").tobytes())  # 0.5 s
        w.flush()
        src = WavSource(str(p), live=True)
        first = src.read()
        assert len(first) == 8000
        assert src.read().size == 0  # caught up: nothing new yet

        w.write(np.full(16000 * 3, 2000, "<i2").tobytes())  # 3 more seconds arrive
        w.flush()
        got = [src.read() for _ in range(4)]
        assert [len(g) for g in got] == [16000, 16000, 16000, 0]  # 1 s chunks, then caught up
        assert abs(got[0][0] - 2000 / 32768) < 1e-6
        assert src.duration_seconds == 3.5
        src.close()


def test_non_live_source_trusts_a_valid_header(tmp_path):
    p = tmp_path / "a.wav"
    _write_wav(p, np.zeros(16000, dtype=np.float32))
    with open(p, "ab") as f:
        f.write(b"LIST" + struct.pack("<I", 4) + b"INFO")  # trailing metadata chunk is not audio
    with WavSource(str(p)) as src:
        assert src.frames == 16000


# ---- pipe messages ------------------------------------------------------------------------------

JOB = {
    "type": "start-job",
    "Job": {
        "JobId": "20261120-214503-both-ab12",
        "Mode": "Both",
        "StartedAt": "2026-11-20T21:45:03.1234567+05:30",
        "Tracks": [{"Label": "Me", "WavPath": "C:\\r\\mic.wav", "Source": "Mic"},
                   {"Label": "Device", "WavPath": "C:\\r\\device.wav", "Source": "Device"}],
        "Language": "English",
        "Model": {"Id": "parakeet-v2-en", "DisplayName": "Parakeet v2", "Kind": "NemoTransducer",
                  "Encoder": "e.onnx", "Decoder": "d.onnx", "Joiner": "j.onnx", "Tokens": "t.txt",
                  "License": "CC-BY-4.0"},
        "ModelDir": "C:\\m\\parakeet-v2-en",
        "VadModelPath": "C:\\m\\silero-vad\\silero_vad.onnx",
        "VadThreshold": 0.4,
        "NumThreads": 6,
        "Output": {"Folder": "C:\\out", "FileNamePattern": "x_{mode}", "IncludeHeader": True,
                   "Timestamps": "EveryLine", "Layout": "Paragraphs"},
    },
}


def test_parses_a_start_job_message_written_by_the_tray():
    msg = messages.parse(json.dumps(JOB))
    assert isinstance(msg, StartJob)
    job = msg.job
    assert job.mode == "Both" and job.num_threads == 6 and job.vad_threshold == 0.4
    assert [t.source for t in job.tracks] == ["Mic", "Device"]
    assert job.started_at.utcoffset().total_seconds() == 5.5 * 3600
    assert job.output.timestamps == "EveryLine" and job.output.include_header
    assert job.model.kind == "NemoTransducer"


def test_parses_exit_and_unknown():
    assert isinstance(messages.parse('{"type":"exit"}'), Exit)
    assert isinstance(messages.parse('{"type":"future-thing","X":1}'), Unknown)


def test_live_flag_and_finish_cancel_messages():
    live = dict(JOB, Job=dict(JOB["Job"], Live=True))
    assert messages.parse(json.dumps(live)).job.live is True
    assert messages.parse(json.dumps(JOB)).job.live is False  # older trays don't send Live
    assert messages.parse('{"type":"finish-job","JobId":"j1"}') == messages.FinishJob("j1")
    assert messages.parse('{"type":"cancel-job","JobId":"j1"}') == messages.CancelJob("j1")
    assert json.loads(messages.job_cancelled("j1")) == {"type": "job-cancelled", "JobId": "j1"}


def test_outgoing_messages_put_type_first_and_end_with_newline():
    line = messages.job_done("j1", TranscriptionResult("C:\\a.txt", "hi", 1.5, 0.5, 2))
    assert line.endswith(b"\n") and b"\n" not in line[:-1]
    assert line.startswith(b'{"type":"job-done"')
    d = json.loads(line)
    assert d["Result"] == {"OutputPath": "C:\\a.txt", "SrtPath": None, "Text": "", "Preview": "hi",
                           "AudioSeconds": 1.5, "ElapsedSeconds": 0.5, "SegmentCount": 2}


def test_no_speech_result_has_null_output_path():
    assert json.loads(messages.job_done("j", TranscriptionResult()))["Result"]["OutputPath"] is None
