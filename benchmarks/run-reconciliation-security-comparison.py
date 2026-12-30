#!/usr/bin/env python3
"""Compare prebuilt Release reconciliation preparation probes without changing source.

Each build/case runs in a fresh process. Round two reverses baseline/candidate order.
The probes verify complete output and ordered validation-call digests outside timing.
Use --cases skew to inspect small displayed populations before accepting an index.
An existing output directory is refused; partial evidence from failures is retained.
"""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import statistics
import subprocess


def cases_from(value):
    matched = [("matched", n, n) for n in (10, 100, 1000, 5000, 10000)]
    skew = [(shape, n, 10000) for shape in ("portfolio-early", "portfolio-late", "portfolio-missing")
            for n in (1, 5, 100)] + [("ledger-one", 1, 10000)]
    if value in ("matched", "skew", "all"):
        return {"matched": matched, "skew": skew, "all": matched + skew}[value]
    parsed = []
    for case in value.split(","):
        parts = case.split(":")
        if len(parts) != 3:
            raise ValueError("Custom cases are shape:positions:accountingRows, separated by commas.")
        shape, count, accounting = parts[0], int(parts[1]), int(parts[2])
        if shape not in {x[0] for x in matched + skew} or not 1 <= count <= 10000 or not 1 <= accounting <= 10000:
            raise ValueError("Unknown shape or population outside 1..10,000.")
        if (shape.startswith("portfolio-") and count > accounting) or (shape == "ledger-one" and count != 1):
            raise ValueError("Skew display population must fit its accounting population; ledger-one requires positions=1.")
        if shape == "matched" and count != accounting:
            raise ValueError("Matched fixtures require equal display and accounting populations.")
        parsed.append((shape, count, accounting))
    if not parsed or len(parsed) > 30 or len(set(parsed)) != len(parsed):
        raise ValueError("Specify 1..30 distinct cases.")
    return parsed


def summarize(processes):
    samples = [sample for process in processes for sample in process["samples"]]
    durations = sorted(sample["elapsedMs"] for sample in samples)
    median = statistics.median(durations)
    return {
        "processes": len(processes), "samples": len(samples),
        "medianMs": median,
        "p95DescriptiveMs": durations[math.ceil(0.95 * len(durations)) - 1],
        "minMs": durations[0], "maxMs": durations[-1], "meanMs": statistics.mean(durations),
        "stdDevMs": statistics.stdev(durations) if len(durations) > 1 else None,
        "medianAllocatedBytes": statistics.median(sample["allocatedBytes"] for sample in samples),
        "medianProcessCpuMs": statistics.median(sample["processCpuMs"] for sample in samples),
        "collections": [sum(sample[f"gen{i}Collections"] for sample in samples) for i in range(3)],
        "processLifetimePeakWorkingSetBytes": [process["peakWorkingSetBytes"] for process in processes],
        "preparationsPerSecond": 1000 / median if median > 0 else None,
        "assemblyIdentities": [process["assemblies"] for process in processes],
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", required=True, help="The same .NET executable for both builds.")
    parser.add_argument("--baseline", required=True, type=Path, help="Prebuilt baseline probe DLL.")
    parser.add_argument("--candidate", required=True, type=Path, help="Prebuilt candidate probe DLL.")
    parser.add_argument("--baseline-source", required=True, type=Path)
    parser.add_argument("--candidate-source", required=True, type=Path)
    parser.add_argument("--baseline-revision", default="unrecorded")
    parser.add_argument("--candidate-revision", default="unrecorded")
    parser.add_argument("--output", required=True, type=Path, help="Fresh evidence directory; existing paths are refused.")
    parser.add_argument("--cases", default="all", help="matched, skew, all, or shape:positions:accountingRows tuples.")
    parser.add_argument("--rounds", type=int, default=2)
    parser.add_argument("--samples", type=int, default=16)
    parser.add_argument("--warmups", type=int, default=3)
    parser.add_argument("--cpu", type=int, help="Linux logical CPU; defaults to the first available CPU.")
    args = parser.parse_args()
    if not 2 <= args.rounds <= 4 or not 1 <= args.samples <= 64 or not 0 <= args.warmups <= 10:
        parser.error("Use 2..4 rounds, 1..64 samples and 0..10 warmups.")
    try:
        cases = cases_from(args.cases)
    except ValueError as error:
        parser.error(str(error))
    paths = {"baseline": args.baseline.resolve(strict=True), "candidate": args.candidate.resolve(strict=True)}
    source_hashes = {name: hashlib.sha256(path.read_bytes()).hexdigest()
                     for name, path in (("baseline", args.baseline_source), ("candidate", args.candidate_source))}
    revisions = {"baseline": args.baseline_revision, "candidate": args.candidate_revision}
    cpu = None
    prefix = []
    if hasattr(os, "sched_getaffinity"):
        available = os.sched_getaffinity(0)
        cpu = min(available) if args.cpu is None else args.cpu
        if cpu not in available or shutil.which("taskset") is None:
            parser.error("Requested CPU is unavailable or taskset is not installed.")
        prefix = ["taskset", "-c", str(cpu)]
    elif args.cpu is not None:
        parser.error("--cpu requires Linux affinity support; omit it to run unpinned on this platform.")
    args.output = args.output.resolve()
    args.output.mkdir(parents=True, exist_ok=False)
    env = os.environ.copy()
    env.update(DOTNET_PROCESSOR_COUNT="1", DOTNET_TieredCompilation="0")
    observations = {case: {name: [] for name in paths} for case in cases}
    expected = {}
    with (args.output / "commands.jsonl").open("x", encoding="utf-8") as commands:
        for round_index in range(args.rounds):
            order = ("baseline", "candidate") if round_index % 2 == 0 else ("candidate", "baseline")
            for case in cases:
                shape, count, accounting = case
                for name in order:
                    output = args.output / f"{name}-{shape}-{count}-{accounting}-round{round_index + 1}.json"
                    command = prefix + [args.dotnet, str(paths[name]), "--reconciliation-security",
                        "--shape", shape, "--positions", str(count), "--accounting-rows", str(accounting),
                        "--samples", str(args.samples), "--warmups", str(args.warmups), "--label", name,
                        "--revision", revisions[name], "--source-sha256", source_hashes[name], "--output", str(output)]
                    commands.write(json.dumps({"round": round_index + 1, "command": command}) + "\n")
                    commands.flush()
                    with output.with_suffix(".stderr.jsonl").open("x", encoding="utf-8") as error:
                        process = subprocess.run(command, env=env, text=True, stdout=subprocess.PIPE,
                                                 stderr=error, check=False)
                    if process.returncode:
                        raise RuntimeError(f"{name} case={case} failed ({process.returncode}); see {output.with_suffix('.stderr.jsonl')}")
                    data = json.loads(output.read_text(encoding="utf-8"))
                    proof, edge = data["fixtureProof"], data["edgeProof"]
                    identity = (proof["outputSha256"], proof["callSequenceSha256"], edge["outputSha256"], edge["callSequenceSha256"])
                    if case in expected and identity != expected[case]:
                        raise RuntimeError(f"Complete output or ordered validation-call digest changed: {name}, {case}")
                    expected[case] = identity
                    if data["sampleCount"] != args.samples or len(data["samples"]) != args.samples:
                        raise RuntimeError(f"Incomplete sample population: {output}")
                    observations[case][name].append(data)
                    print(json.dumps({"phase": name, "shape": shape, "positions": count, "accountingRows": accounting,
                        "round": round_index + 1, "medianMs": statistics.median(row["elapsedMs"] for row in data["samples"]),
                        "outputDigest": identity[0]}), flush=True)

    results = []
    for case, versions in observations.items():
        row = {"shape": case[0], "positions": case[1], "accountingRows": case[2],
               "outputSha256": expected[case][0], "callSequenceSha256": expected[case][1],
               "edgeSha256": expected[case][2], "edgeCallSequenceSha256": expected[case][3]}
        for name, processes in versions.items():
            row[name] = summarize(processes)
        row["elapsedReductionMs"] = row["baseline"]["medianMs"] - row["candidate"]["medianMs"]
        row["elapsedReductionPercent"] = 100 * row["elapsedReductionMs"] / row["baseline"]["medianMs"]
        row["allocationReductionBytes"] = row["baseline"]["medianAllocatedBytes"] - row["candidate"]["medianAllocatedBytes"]
        results.append(row)
    result = {"schema": "meridian.reconciliation-security-comparison.v1", "revisions": revisions,
        "sourceSha256": source_hashes, "cpu": cpu, "tieredCompilation": False, "runtimeProcessorCount": 1,
        "method": "Fresh process per build/case/round; alternating build order; fixture construction, full-output proofs, warmups and per-sample full GC outside timing.",
        "limits": "Preparation stage with deterministic no-I/O validation gate; not an API, database or complete reconciliation benchmark. Shared host. Descriptive p95 has samples nested within processes. Process-lifetime peak includes fixture/proof allocation. Source hashes identify caller-supplied compile sources; actual assembly identities are independently recorded by every process.",
        "results": results}
    with (args.output / "comparison.json").open("x", encoding="utf-8") as output:
        json.dump(result, output, indent=2)
        output.write("\n")
    print(args.output / "comparison.json")


if __name__ == "__main__":
    main()
