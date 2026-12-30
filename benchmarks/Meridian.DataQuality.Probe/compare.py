#!/usr/bin/env python3
"""Validate and summarize mirrored pairs of retained quality-scoring observations."""

import argparse
from datetime import datetime
import json
import math
from pathlib import Path
import re
import statistics
from uuid import UUID


FILE_PATTERN = re.compile(r"controlled-(\d+)-(clean|mixed)-(baseline|candidate)-([12])\.json")
METRICS = (
    "elapsedMs", "cpuMs", "allocatedBytes", "pauseMs", "peakManagedBytes",
    "peakWorkingSetBytes", "retainedBytes",
)
SETTING_KEYS = (
    "fixtureVersion", "samples", "warmups", "runtime", "os", "processArchitecture",
    "processorCount", "serverGc", "build", "tieredCompilation", "gcHeapHardLimit",
    "cacheState", "measurementScope", "resourceScope", "verification",
)
FIXTURE_KEYS = (
    "rows", "pattern", "sourceBytes", "inputHashSha256",
    "expectedDimensions", "expectedOverallScore",
)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def identity(report, key):
    value = report[key]
    require(re.fullmatch(r"[0-9a-f]{64}", value["sha256"]) is not None,
            f"Invalid {key} SHA-256 identity")
    require(UUID(value["moduleVersionId"]).int != 0, f"Invalid {key} MVID")
    require(value["fileBytes"] > 0, f"Empty {key} binary")
    return value


def check_samples(report, name):
    count = report["samples"]
    require(isinstance(count, int) and not isinstance(count, bool) and count > 0,
            f"Nonpositive sample count: {name}")
    require(len(report["measurements"]) == count, f"Sample count mismatch: {name}")
    require(isinstance(report["warmups"], int) and report["warmups"] >= 0,
            f"Invalid warmup count: {name}")
    require(len(report["warmupMeasurements"]) == report["warmups"],
            f"Warmup count mismatch: {name}")
    expected_state = ("CompletedWithWarnings" if any(d["issues"] for d in report["expectedDimensions"])
                      else "Succeeded")
    for index, sample in enumerate(report["measurements"]):
        require(sample["iteration"] == index, f"Missing or duplicated sample index: {name}")
        for metric in METRICS:
            value = sample[metric]
            require(isinstance(value, (int, float)) and not isinstance(value, bool)
                    and math.isfinite(value) and value >= 0,
                    f"Invalid {metric}: {name}, sample {index}")
        require(sample["elapsedMs"] > 0, f"Zero measured duration: {name}")
        require(len(sample["collections"]) == 3 and all(
            isinstance(value, int) and not isinstance(value, bool) and value >= 0
            for value in sample["collections"]), f"Invalid GC collection counts: {name}")
        require(sample["overallScore"] == report["expectedOverallScore"]
                and sample["terminalState"] == expected_state,
                f"Scoring oracle or terminal outcome mismatch: {name}")


def summarize(samples):
    result = {"sampleCount": len(samples), "metrics": {}}
    for metric in METRICS:
        values = [sample[metric] for sample in samples]
        mean = statistics.mean(values)
        deviation = statistics.stdev(values) if len(values) > 1 else None
        result["metrics"][metric] = {
            "median": statistics.median(values), "minimum": min(values),
            "maximum": max(values), "mean": mean, "sampleStandardDeviation": deviation,
            "coefficientOfVariation": deviation / mean if deviation is not None and mean else None,
        }
    result["medianGcCollectionsByGeneration"] = [
        statistics.median(sample["collections"][generation] for sample in samples)
        for generation in range(3)
    ]
    return result


def changes(before, after):
    result = {}
    for metric in METRICS:
        baseline = before["metrics"][metric]["median"]
        candidate = after["metrics"][metric]["median"]
        result[metric] = {
            "candidateMinusBaseline": candidate - baseline,
            "reductionPercent": 100 * (baseline - candidate) / baseline if baseline else None,
            "direction": "lower" if candidate < baseline else "higher" if candidate > baseline else "equal",
        }
    return result


def compare(input_dir):
    reports, sources = {}, []
    settings, shared_identities, production_identities = None, {}, {}
    for path in sorted(input_dir.glob("controlled-*.json")):
        match = FILE_PATTERN.fullmatch(path.name)
        require(match is not None, f"Unexpected controlled measurement filename: {path.name}")
        rows, pattern, variant, round_number = match.groups()
        case, round_number = (int(rows), pattern), int(round_number)
        report = json.loads(path.read_text(encoding="utf-8"))
        require(report["rows"] == case[0] and report["pattern"] == pattern,
                f"Filename and fixture disagree: {path.name}")
        check_samples(report, path.name)
        current_settings = {key: report[key] for key in SETTING_KEYS}
        if settings is None:
            settings = current_settings
        require(current_settings == settings, f"Runtime/build/method settings differ: {path.name}")
        for key in ("probeAssembly", "contractsAssembly"):
            current = identity(report, key)
            require(shared_identities.setdefault(key, current) == current,
                    f"Shared {key} changed across builds or runs: {path.name}")
        current = identity(report, "productionAssembly")
        require(production_identities.setdefault(variant, current) == current,
                f"Storage assembly changed within {variant}: {path.name}")
        runs = reports.setdefault(case, {})
        require((round_number, variant) not in runs, f"Duplicate case/round/variant: {path.name}")
        runs[(round_number, variant)] = report
        sources.append(path.name)

    require(reports, "No controlled measurement files found")
    require(set(production_identities) == {"baseline", "candidate"}, "Both production variants are required")
    require(production_identities["baseline"]["sha256"] != production_identities["candidate"]["sha256"],
            "Baseline and candidate loaded identical Storage binaries")
    comparisons = []
    required = {(round_number, variant) for round_number in (1, 2) for variant in ("baseline", "candidate")}
    for (rows, pattern), runs in sorted(reports.items()):
        require(set(runs) == required, f"Incomplete mirrored pair for {rows}/{pattern}")
        fixture = {key: runs[(1, "baseline")][key] for key in FIXTURE_KEYS}
        require(re.fullmatch(r"[0-9a-f]{64}", fixture["inputHashSha256"]) is not None,
                f"Invalid input hash for {rows}/{pattern}")
        for report in runs.values():
            require({key: report[key] for key in FIXTURE_KEYS} == fixture,
                    f"Fixture or expected output differs for {rows}/{pattern}")
        order = [(1, "baseline"), (1, "candidate"), (2, "candidate"), (2, "baseline")]
        completed = [datetime.fromisoformat(runs[key]["recordedAtUtc"].replace("Z", "+00:00")) for key in order]
        require(all(left < right for left, right in zip(completed, completed[1:])),
                f"Completion timestamps do not follow mirrored round order for {rows}/{pattern}")
        summaries = {
            variant: summarize([sample for round_number in (1, 2)
                                for sample in runs[(round_number, variant)]["measurements"]])
            for variant in ("baseline", "candidate")
        }
        rounds = []
        for round_number in (1, 2):
            pair = {variant: summarize(runs[(round_number, variant)]["measurements"])
                    for variant in ("baseline", "candidate")}
            rounds.append({
                "round": round_number,
                "completionOrder": ["baseline", "candidate"] if round_number == 1 else ["candidate", "baseline"],
                **pair, "changes": changes(pair["baseline"], pair["candidate"]),
            })
        comparisons.append({"fixture": fixture, **summaries,
                            "changes": changes(summaries["baseline"], summaries["candidate"]),
                            "rounds": rounds})
    return {
        "schema": "meridian.quality-scoring-comparison.v1", "sources": sources,
        "settings": settings, "sharedAssemblies": shared_identities,
        "productionAssemblies": production_identities,
        "interpretation": "Pooled descriptive summaries contain two processes per variant/case; per-round results remain separate. Completion order is checked but does not establish absence of overlapping workloads. No p95, statistical independence, physical disk or production capacity claim.",
        "changeConvention": "Candidate minus baseline is negative for a reduction. Direction compares medians without a significance claim; reductionPercent is null for a zero baseline.",
        "comparisons": comparisons,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input-dir", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    try:
        require(args.input_dir.is_dir(), "Input directory does not exist")
        require(not args.output.exists(), f"Refusing to overwrite comparison evidence: {args.output}")
        report = compare(args.input_dir)
        args.output.parent.mkdir(parents=True, exist_ok=True)
        with args.output.open("x", encoding="utf-8") as output:
            json.dump(report, output, indent=2, allow_nan=False)
            output.write("\n")
        print(f"Validated {len(report['comparisons'])} paired cases; saved {args.output}")
    except (KeyError, TypeError, ValueError, OSError) as error:
        parser.exit(1, f"Comparison refused: {error}\n")


if __name__ == "__main__":
    main()
