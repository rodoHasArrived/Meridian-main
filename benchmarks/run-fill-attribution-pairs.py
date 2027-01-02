#!/usr/bin/env python3
"""Opt-in, alternating-process comparison of the production retained-fill workload.

Build both revisions with the same benchmark source and configuration first. The
runner preserves all receipts and checks complete financial equivalence before
reporting acceptance. It is deliberately not a wall-clock CI assertion.
"""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import statistics
import subprocess
import sys


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def save(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--baseline", type=Path, required=True, help="Baseline benchmark DLL")
    parser.add_argument("--candidate", type=Path, required=True, help="Candidate benchmark DLL")
    parser.add_argument("--runtimeconfig", type=Path, required=True, help="One complete runtimeconfig for both")
    parser.add_argument("--baseline-revision", required=True)
    parser.add_argument("--candidate-revision", required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--pairs", type=int, default=3)
    parser.add_argument("--repetitions", type=int, default=31)
    parser.add_argument("--warmups", type=int, default=5)
    args = parser.parse_args()
    if not 1 <= args.pairs <= 10 or not 21 <= args.repetitions <= 100 or not 0 <= args.warmups <= 20:
        parser.error("Use 1..10 pairs, 21..100 repetitions and 0..20 warmups.")

    assemblies = {"baseline": args.baseline.resolve(), "candidate": args.candidate.resolve()}
    runtimeconfig = args.runtimeconfig.resolve()
    artifacts = {}
    for revision, assembly in assemblies.items():
        artifacts[revision] = {
            "assembly": str(assembly),
            "benchmarkSha256": digest(assembly),
            "strategiesSha256": digest(assembly.parent / "Meridian.Strategies.dll"),
        }
    args.output.mkdir(parents=True, exist_ok=False)
    (args.output / "shared.runtimeconfig.json").write_bytes(runtimeconfig.read_bytes())
    manifest = {
        "schema": "meridian.fill-attribution-pairs.v1",
        "baselineRevision": args.baseline_revision,
        "candidateRevision": args.candidate_revision,
        "pairs": args.pairs,
        "repetitions": args.repetitions,
        "warmups": args.warmups,
        "runtimeConfigSha256": digest(runtimeconfig),
        "runtimeConfig": json.loads(runtimeconfig.read_text(encoding="utf-8")),
        "platform": platform.platform(),
        "processor": platform.processor(),
        "cpuAffinity": sorted(os.sched_getaffinity(0)) if hasattr(os, "sched_getaffinity") else None,
        "environment": {key: os.environ.get(key) for key in (
            "DOTNET_PROCESSOR_COUNT", "DOTNET_TieredCompilation", "DOTNET_TieredPGO",
            "DOTNET_GCHeapHardLimit", "DOTNET_GCServer", "LANG", "LC_ALL")},
        "artifacts": artifacts,
    }
    save(args.output / "manifest.json", manifest)

    summaries = []
    failures = []
    for symbols, case_name in [(1, "mixed"), (10, "mixed"), (100, "mixed"), (1000, "mixed"),
                               (1, "identical"), (1000, "identical")]:
        receipts = {"baseline": [], "candidate": []}
        reference = None
        reference_environment = None
        for pair in range(args.pairs):
            order = ["baseline", "candidate"] if pair % 2 == 0 else ["candidate", "baseline"]
            for revision in order:
                label = f"{case_name}-{symbols}-{pair + 1}-{revision}"
                command = [args.dotnet, "exec", "--runtimeconfig", str(runtimeconfig),
                           str(assemblies[revision]), "--fill-attribution", "--symbols", str(symbols),
                           "--case", case_name, "--repetitions", str(args.repetitions),
                           "--warmups", str(args.warmups), "--label", label]
                save(args.output / f"{label}.command.json", command)
                completed = subprocess.run(command, capture_output=True, text=True, timeout=900, check=False)
                (args.output / f"{label}.json").write_text(completed.stdout, encoding="utf-8")
                (args.output / f"{label}.stderr.txt").write_text(completed.stderr, encoding="utf-8")
                if completed.returncode:
                    raise RuntimeError(f"{label} failed with exit {completed.returncode}; see saved stderr.")
                receipt = json.loads(completed.stdout)
                expected_scenario = {
                    "schema": "meridian.fill-attribution-probe.v1", "label": label,
                    "symbols": symbols, "case": case_name, "warmups": args.warmups,
                    "repetitions": args.repetitions,
                }
                if any(receipt.get(key) != value for key, value in expected_scenario.items()):
                    raise RuntimeError(f"{label} returned a receipt for a different scenario.")
                # The original v1 probe always sampled resources and omitted this marker.
                if receipt.get("resourceSamplingEnabled", True) is not True:
                    raise RuntimeError(f"{label} disabled resource sampling in the full comparison.")
                if not receipt["oraclePassed"] or len(receipt["samples"]) != args.repetitions:
                    raise RuntimeError(f"{label} has an incomplete or rejected receipt.")
                identity = (receipt["completeResultSha256"], receipt["result"])
                if reference is None:
                    reference = identity
                    reference_environment = receipt["environment"]
                elif identity != reference:
                    raise RuntimeError(f"{label} differs from the complete baseline financial result.")
                elif receipt["environment"] != reference_environment:
                    raise RuntimeError(f"{label} uses a different measurement environment.")
                receipts[revision].append(receipt)
                print(f"{label}: {receipt['timings']['medianMs']:.3f} ms median; full result verified", flush=True)

        row = {"symbols": symbols, "case": case_name, "completeResultSha256": reference[0]}
        for revision, runs in receipts.items():
            medians = [run["timings"]["medianMs"] for run in runs]
            allocations = [statistics.median(sample["threadAllocatedBytes"] for sample in run["samples"])
                           for run in runs]
            row[revision] = {
                "processMediansMs": medians,
                "medianOfMediansMs": statistics.median(medians),
                "processP95Ms": [run["timings"]["p95Ms"] for run in runs],
                "processMedianAbsoluteDeviationMs": [run["timings"]["medianAbsoluteDeviationMs"] for run in runs],
                "medianThreadAllocatedBytes": statistics.median(allocations),
                "meanProcessCpuMsPerCall": statistics.mean(
                    sample["processCpuMs"] for run in runs for sample in run["samples"]),
                "gcCollections": {f"gen{generation}": sum(
                    sample[f"gen{generation}"] for run in runs for sample in run["samples"])
                    for generation in range(3)},
                "gcPauseMs": sum(sample["gcPauseMs"] for run in runs for sample in run["samples"]),
                "processLifetimePeakWorkingSetBytes": [run["processLifetimePeakWorkingSetBytes"] for run in runs],
                "sampledResources": [run["resources"] for run in runs],
            }
        before = row["baseline"]["medianOfMediansMs"]
        after = row["candidate"]["medianOfMediansMs"]
        row["absoluteReductionMs"] = before - after
        row["medianReductionPercent"] = (before - after) / before * 100
        row["allocationIncreasePercent"] = (
            row["candidate"]["medianThreadAllocatedBytes"] / row["baseline"]["medianThreadAllocatedBytes"] - 1) * 100
        if symbols == 1000 and (row["medianReductionPercent"] < 25 or row["allocationIncreasePercent"] > 5):
            failures.append(f"{case_name}/{symbols}: wide-case acceptance threshold missed")
        if symbols == 1 and after - before > 0.5:
            failures.append(f"{case_name}/{symbols}: investigate small-case regression over 0.5 ms")
        summaries.append(row)
        save(args.output / "summary.json", {"results": summaries, "acceptanceFailures": failures})

    print(json.dumps({"output": str(args.output), "acceptanceFailures": failures}))
    return 1 if failures else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError, subprocess.TimeoutExpired) as error:
        print(str(error), file=sys.stderr)
        sys.exit(2)
