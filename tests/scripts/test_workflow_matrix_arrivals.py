"""Exercise the matrix runner's fixed-population receipt and exit contracts."""
import importlib.util
import json
from pathlib import Path
import subprocess
import sys

import pytest

MODULE = Path(__file__).resolve().parents[2] / "benchmarks/run-workflow-matrix.py"
spec = importlib.util.spec_from_file_location("workflow_matrix", MODULE)
matrix = importlib.util.module_from_spec(spec)
spec.loader.exec_module(matrix)


@pytest.mark.parametrize("failures", [[], ["offered-arrival response latency"]])
def test_fixed_population_is_forwarded_and_preserved(tmp_path, monkeypatch, failures):
    host = tmp_path / "host.runtimeconfig.json"
    probe = tmp_path / "probe.dll"
    options = {"runtimeOptions": {"configProperties": {}}}
    host.write_text(json.dumps(options))
    probe.with_suffix(".runtimeconfig.json").write_text(json.dumps(options))
    monkeypatch.setattr(matrix, "HOST", host)
    monkeypatch.setattr(matrix, "PROBE", probe)
    output = tmp_path / "runs"
    monkeypatch.setattr(sys, "argv", ["runner", str(output), "--runs", "1", "--cases",
                                     "control", "representative", "--arrivals", "5",
                                     "--arrival-interval-ms", "250"])
    response = 1200 if failures else 200
    payload = {"expectedArrivals": 5, "arrivalIntervalMs": 250, "offeredSamples": 5,
               "offeredInteractions": [{"Sequence": i, "DueMs": i * 250, "StartMs": i * 250,
                                        "QueueMs": 0, "ServiceMs": response, "ResponseMs": response}
                                       for i in range(5)],
               "offeredP95Ms": response, "startedP95Ms": 100,
               "failures": failures}
    calls = []

    def run(cmd, **kwargs):
        calls.append(cmd)
        return subprocess.CompletedProcess(cmd, int(bool(failures)), json.dumps(payload))

    monkeypatch.setattr(matrix.subprocess, "run", run)
    assert matrix.main() == int(bool(failures))
    assert len(calls) == 2
    assert all(cmd[-4:] == ["--arrivals", "5", "--arrival-interval-ms", "250"] for cmd in calls)
    assert json.loads((output / "representative-1.json").read_text()) == payload


def test_incomplete_population_is_rejected_with_receipt_retained(tmp_path, monkeypatch):
    config = tmp_path / "host.runtimeconfig.json"
    config.write_text('{"runtimeOptions":{"configProperties":{}}}')
    probe = tmp_path / "probe.dll"
    probe.with_suffix(".runtimeconfig.json").write_text(config.read_text())
    monkeypatch.setattr(matrix, "HOST", config)
    monkeypatch.setattr(matrix, "PROBE", probe)
    output = tmp_path / "runs"
    monkeypatch.setattr(sys, "argv", ["runner", str(output), "--runs", "1", "--cases", "control",
                                     "--arrivals", "5", "--arrival-interval-ms", "250"])
    payload = {"expectedArrivals": 5, "arrivalIntervalMs": 250, "offeredSamples": 1,
               "offeredInteractions": [{"Sequence": 0}], "failures": []}
    monkeypatch.setattr(matrix.subprocess, "run",
                        lambda cmd, **kw: subprocess.CompletedProcess(cmd, 0, json.dumps(payload)))
    with pytest.raises(RuntimeError, match="scheduled population"):
        matrix.main()
    assert (output / "control-1.json").exists()


@pytest.mark.parametrize("extra", [
    ["--arrivals", "5"],
    ["--arrival-interval-ms", "250"],
    ["--arrivals", "0", "--arrival-interval-ms", "250"],
    ["--arrivals", "5", "--arrival-interval-ms", "0"],
    ["--arrivals", "5", "--arrival-interval-ms", "250", "--cancel-listing"],
])
def test_invalid_schedule_fails_before_creating_output(tmp_path, monkeypatch, extra):
    output = tmp_path / "runs"
    monkeypatch.setattr(sys, "argv", ["runner", str(output), *extra])
    with pytest.raises(SystemExit) as error:
        matrix.main()
    assert error.value.code == 2
    assert not output.exists()


@pytest.mark.parametrize("corruption", ["queue", "p95", "due"])
def test_corrupt_timing_is_rejected(tmp_path, monkeypatch, corruption):
    config = tmp_path / "host.runtimeconfig.json"
    config.write_text('{"runtimeOptions":{"configProperties":{}}}')
    probe = tmp_path / "probe.dll"
    probe.with_suffix(".runtimeconfig.json").write_text(config.read_text())
    monkeypatch.setattr(matrix, "HOST", config)
    monkeypatch.setattr(matrix, "PROBE", probe)
    output = tmp_path / "runs"
    monkeypatch.setattr(sys, "argv", ["runner", str(output), "--runs", "1", "--cases", "control",
                                     "--arrivals", "5", "--arrival-interval-ms", "250"])
    payload = {"expectedArrivals": 5, "arrivalIntervalMs": 250, "offeredSamples": 5,
               "offeredInteractions": [{"Sequence": i, "DueMs": i * 250, "StartMs": i * 250,
                                        "QueueMs": 0, "ServiceMs": 100, "ResponseMs": 100}
                                       for i in range(5)],
               "offeredP95Ms": 100, "failures": []}
    if corruption == "queue":
        payload["offeredInteractions"][0]["QueueMs"] = 25
    elif corruption == "p95":
        payload["offeredP95Ms"] = 25
    else:
        payload["offeredInteractions"][0]["DueMs"] = 25
    monkeypatch.setattr(matrix.subprocess, "run",
                        lambda cmd, **kw: subprocess.CompletedProcess(cmd, 0, json.dumps(payload)))
    with pytest.raises(RuntimeError, match="Inconsistent|inconsistent"):
        matrix.main()
    assert (output / "control-1.json").exists()
