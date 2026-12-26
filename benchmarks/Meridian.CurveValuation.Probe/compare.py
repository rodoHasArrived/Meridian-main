#!/usr/bin/env python3
"""Compare preserved Release probe builds in fresh processes and reversed round order."""

import argparse
import json
import os
from pathlib import Path
import statistics
import subprocess


def validate_comparability(reports):
    """Refuse to summarize different fixtures, methods or build/runtime conditions."""
    reference_environment = None
    contracts_modules = {}
    for case, builds in reports.items():
        reference_fixture = None
        reference_method = None
        for label, runs in builds.items():
            for run in runs:
                environment = {key: value for key, value in run["Environment"].items()
                               if key != "ContractsModuleVersionId"}
                if reference_environment is None:
                    reference_environment = environment
                elif environment != reference_environment:
                    raise RuntimeError(f"Build/runtime conditions differ: {case}, {label}")
                module = run["Environment"]["ContractsModuleVersionId"]
                if contracts_modules.setdefault(label, module) != module:
                    raise RuntimeError(f"Contracts assembly changed between {label} runs: {case}")
                if len(run["Measurements"]) != 1:
                    raise RuntimeError(f"Expected one isolated workload: {case}, {label}")
                fixture = run["Measurements"][0]["Fixture"]
                method = (run["Schema"], run["Method"], run["HandCalculatedValidation"])
                if reference_fixture is None:
                    reference_fixture, reference_method = fixture, method
                elif fixture != reference_fixture or method != reference_method:
                    raise RuntimeError(f"Fixture or measurement method differs: {case}, {label}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-dir", type=Path, required=True)
    parser.add_argument("--candidate-dir", type=Path, required=True)
    parser.add_argument("--output-dir", type=Path, required=True)
    parser.add_argument("--repetitions", type=int, default=7)
    parser.add_argument("--warmups", type=int, default=2)
    parser.add_argument("--cpu", type=int, help="Optional Linux logical CPU affinity for every child")
    args = parser.parse_args()
    if args.cpu is not None:
        os.sched_setaffinity(0, {args.cpu})
    args.output_dir.mkdir(parents=True, exist_ok=False)
    directories = {"baseline": args.baseline_dir, "candidate": args.candidate_dir}
    environment = dict(os.environ, DOTNET_TieredCompilation="0")
    cases = ["monthly-60", "monthly-60-shock", "two-pillars"]
    reports = {case: {label: [] for label in directories} for case in cases}
    execution_order = []
    for round_number, order in enumerate([list(directories), list(reversed(directories))], start=1):
        for case in cases:
            for label in order:
                output = args.output_dir / f"{case}-{label}-{round_number}.json"
                command = [
                    "dotnet", str(directories[label] / "Meridian.CurveValuation.Probe.dll"),
                    "--output", str(output), "--label", f"{label}-round-{round_number}",
                    "--repetitions", str(args.repetitions), "--warmups", str(args.warmups), "--case", case,
                ]
                subprocess.run(command, env=environment, check=True)
                report = json.loads(output.read_text())
                reports[case][label].append(report)
                execution_order.append(output.name)

    validate_comparability(reports)
    comparisons = []
    for case in cases:
        measurements = {label: [run["Measurements"][0] for run in runs]
                        for label, runs in reports[case].items()}
        references = [measurement["Repeatability"] for rows in measurements.values() for measurement in rows]
        if any(reference != references[0] for reference in references[1:]):
            raise RuntimeError(f"Financial outputs differ across preserved builds or rounds: {case}")
        summaries = {}
        for label, rows in measurements.items():
            samples = [sample for row in rows for sample in row["Samples"]]
            times = [sample["WallMilliseconds"] for sample in samples]
            summaries[label] = {
                "samples": len(samples), "medianMs": statistics.median(times),
                "minimumMs": min(times), "maximumMs": max(times),
                "sampleStandardDeviationMs": statistics.stdev(times),
                "coefficientOfVariation": statistics.stdev(times) / statistics.mean(times),
                "meanProcessCpuMs": statistics.mean(sample["ProcessCpuMilliseconds"] for sample in samples),
                "medianThreadAllocatedBytes": statistics.median(sample["ThreadAllocatedBytes"] for sample in samples),
                "meanGcCollections": [statistics.mean(sample["GcCollectionsByGeneration"][generation] for sample in samples) for generation in range(3)],
                "processLifetimePeakWorkingSetBytes": max(sample["PeakWorkingSetBytes"] for sample in samples),
                "medianInstrumentsPerSecond": statistics.median(sample["InstrumentsPerSecond"] for sample in samples),
            }
        before, after = summaries["baseline"], summaries["candidate"]
        comparisons.append({
            "case": case, "financialOutputsMatch": True, "repeatability": references[0],
            **summaries,
            "medianMillisecondsSaved": before["medianMs"] - after["medianMs"],
            "medianLatencyReductionPercent": 100 * (1 - after["medianMs"] / before["medianMs"]),
            "threadAllocationReductionPercent": 100 * (1 - after["medianThreadAllocatedBytes"] / before["medianThreadAllocatedBytes"]),
        })
    summary = {"schema": "meridian.curve-comparison.v1", "cpuAffinity": args.cpu,
               "roundOrder": execution_order,
               "scope": "Two fresh processes per build/case, reversed build order in round two. Warm samples; process peaks include startup and fixtures. No production tail-latency estimate.",
               "comparisons": comparisons}
    (args.output_dir / "comparison.json").write_text(json.dumps(summary, indent=2) + "\n")
    print(json.dumps(comparisons, indent=2))


if __name__ == "__main__":
    main()
