#!/usr/bin/env python3
"""Repeat the offline provider suite on an already restored checkout and retain evidence.

Use a fresh output directory. The only network used by simulation tests is loopback.
Restore (and workstation asset preparation, where required) is a separate prerequisite.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import statistics
import subprocess
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
PROJECT = "tests/Meridian.Tests/Meridian.Tests.csproj"
FILTER = "FullyQualifiedName~Providers.Simulation|FullyQualifiedName~.WireMock_"
BENCHMARK = ROOT / "tests/Meridian.Tests/Infrastructure/Providers/Simulation/ProviderSimulationBenchmarkTests.cs"


def marked_lines(source: str, marker: str) -> int:
    block = source.split(f"// AUTHORING_{marker}_START", 1)[1].split(f"// AUTHORING_{marker}_END", 1)[0]
    return sum(bool(line.strip()) and not line.strip().startswith("//") for line in block.splitlines())


def summarize_run(directory: Path, revision: str, code: int, seconds: float) -> dict:
    packets = []
    for path in sorted(directory.glob("*.json")):
        if path.name == "paired-transport-metrics.json":
            continue
        raw = path.read_bytes()
        digest = hashlib.sha256(raw).hexdigest()
        if path.stem != digest:
            raise ValueError("Certification packet digest mismatch")
        packet = json.loads(raw)
        if packet["SourceRevision"] != revision:
            raise ValueError("Certification packet is from another checkout")
        report = packet["Report"]
        packets.append({"digest": digest, "outcome": report["Outcome"], "evidence": report["Evidence"]})
    metrics_path = directory / "paired-transport-metrics.json"
    metrics = json.loads(metrics_path.read_text()) if metrics_path.is_file() else None
    if metrics and metrics["sourceRevision"] != revision:
        raise ValueError("Benchmark is from another checkout")
    counts: dict[str, int] = {}
    for trx in directory.glob("*.trx"):
        tree = ET.parse(trx)
        for element in tree.findall(".//{*}UnitTestResult"):
            result = element.attrib.get("outcome", "Unknown")
            counts[result] = counts.get(result, 0) + 1
    return {
        "exitCode": code, "elapsedSeconds": seconds, "testCounts": counts,
        "packets": packets, "pairedMetrics": metrics,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--repeats", type=int, default=2, choices=range(2, 6))
    parser.add_argument("--no-build", action="store_true", help="Use a previously built exact checkout.")
    parser.add_argument("--require-certified", action="store_true", help="Fail unless all required probes pass.")
    args = parser.parse_args()
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    dirty = subprocess.check_output(["git", "status", "--porcelain", "--untracked-files=no"], cwd=ROOT, text=True)
    if dirty:
        parser.error("Tracked source changes are not committed; certification requires an exact source revision.")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    if not args.no_build:
        result = subprocess.run(["dotnet", "build", PROJECT, "--no-restore", "-c", args.configuration], cwd=ROOT)
        if result.returncode:
            (output / "summary.json").write_text(json.dumps({"sourceRevision": revision, "outcome": "Incomplete", "buildExitCode": result.returncode}, indent=2) + "\n")
            return result.returncode
    runs = []
    for index in range(args.repeats):
        directory = output / f"run-{index + 1}"
        directory.mkdir()
        env = os.environ.copy()
        env["MERIDIAN_PROVIDER_CERTIFICATION_DIR"] = str(directory)
        env["MERIDIAN_PROVIDER_CERTIFICATION_SHA"] = revision
        for key in list(env):
            if key.startswith(("ALPACA_", "APCA_", "POLYGON_", "FRED_", "PLAID_")):
                del env[key]
        start = time.perf_counter()
        result = subprocess.run(["dotnet", "test", PROJECT, "--no-build", "--no-restore", "-c", args.configuration,
                                 "--filter", FILTER, "--results-directory", str(directory),
                                 "--logger", "trx;LogFileName=provider-certification.trx"], cwd=ROOT, env=env)
        runs.append(summarize_run(directory, revision, result.returncode, time.perf_counter() - start))
    # Exact content hashes exclude timings; benchmark comparisons ignore elapsed time.
    packet_sets = [[p["digest"] for p in run["packets"]] for run in runs]
    reproducible = all(len(p) == 1 and p == packet_sets[0] for p in packet_sets)
    samples = [sample for run in runs if run["pairedMetrics"] for sample in run["pairedMetrics"]["samples"]]
    medians = {
        name: statistics.median(s["Milliseconds"] for s in samples if s["Transport"] == name)
        for name in ("scripted", "wiremock") if any(s["Transport"] == name for s in samples)
    }
    outcomes = [{(s["Case"], s["Transport"], s["Repeat"], s["ScenarioDigest"],
                   json.dumps(s["Observed"], sort_keys=True)) for s in run["pairedMetrics"]["samples"]}
                if run["pairedMetrics"] else set() for run in runs]
    pairs_reproduced = all(len(o) == 12 and o == outcomes[0] for o in outcomes)
    source = BENCHMARK.read_text(encoding="utf-8")
    summary = {
        "schemaVersion": 1, "notice": "SYNTHETIC TEST EVIDENCE ONLY", "sourceRevision": revision,
        "runs": runs, "packetDigestsReproduced": reproducible, "pairedOutcomesReproduced": pairs_reproduced,
        "pairedMedianMilliseconds": medians,
        "authoringProxyNonblankLines": {"scripted": marked_lines(source, "BASELINE"), "wiremock": marked_lines(source, "WIREMOCK")},
        "authoringTimeMinutes": None,
        "limitations": "Source-line proxy excludes shared fixture and adapter code; timings are not human authoring time. Two ordered repeats per case per run; no performance threshold."
    }
    (output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    executed = all(run["exitCode"] == 0 and run["testCounts"].get("Passed", 0) > 0 for run in runs)
    certified = all(p["outcome"] == "Passed" for run in runs for p in run["packets"])
    return 0 if executed and reproducible and pairs_reproduced and (not args.require_certified or certified) else 1


if __name__ == "__main__":
    raise SystemExit(main())
