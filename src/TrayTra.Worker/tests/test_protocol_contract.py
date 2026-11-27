"""The shared pipe contract (tests/protocol/start-job.json) — see tests/TrayTra.Tests/ProtocolContractTests.cs."""

import os

from traytra_worker import messages
from traytra_worker.messages import StartJob

GOLDEN = os.path.join(os.path.dirname(__file__), "..", "..", "..", "tests", "protocol", "start-job.json")


def test_python_parses_the_start_job_the_tray_writes():
    with open(GOLDEN, encoding="utf-8") as f:
        msg = messages.parse(f.read().replace("\n", " "))
    assert isinstance(msg, StartJob)
    job = msg.job
    assert job.job_id == "20261120-214503-both-ab12"
    assert job.mode == "Both" and job.language == "English"
    assert [(t.label, t.source) for t in job.tracks] == [("Me", "Mic"), ("Device", "Device")]
    assert job.model.kind == "NemoTransducer" and job.model.joiner == "joiner.int8.onnx"
    assert job.vad_threshold == 0.4 and job.num_threads == 6
    assert job.output.file_name_pattern == "x_{mode}" and job.output.timestamps == "EveryLine"
    assert job.started_at.isoformat() == "2026-11-20T21:45:03+05:30"
    assert [(r.source, r.target) for r in job.corrections] == [("TrayTra", "TrayTra"), ("tray tra", "TrayTra")]
    assert job.output.write_srt is True
