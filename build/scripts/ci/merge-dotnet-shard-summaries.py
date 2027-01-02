#!/usr/bin/env python3
"""Combine hosted .NET shard summaries and prove the complete roster ran exactly once.

Meridian CI runs the default .NET test roster as one shard today. Each shard is a
complete `scripts/ci.sh --lane verify-dotnet` invocation restricted to its slice. This
script is the lane's single verdict: it fails unless every expected shard reported for the
same commit, the shards together ran every default roster entry once and only once, and no
entry failed. A missing, duplicated or foreign summary can therefore never read as green.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
import sys
from pathlib import Path

SUMMARY_NAME = "ci-dotnet-test-summary.json"
RUNNER_PATH = Path(__file__).resolve().parent / "run-dotnet-ci-tests.py"


def default_roster() -> list[str]:
    spec = importlib.util.spec_from_file_location("run_dotnet_ci_tests", RUNNER_PATH)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return [name for name, _, _ in module.DEFAULT_TEST_PROJECTS]


def succeeded(result: dict) -> bool:
    return isinstance(result, dict) and type(result.get("exit_code")) is int and result["exit_code"] == 0


def valid_evidence(evidence: dict | None) -> bool:
    """Check the producer's TRX summary before using its counts and identities."""
    if not isinstance(evidence, dict):
        return False
    counts = evidence.get("counts")
    identities = evidence.get("testIdentities")
    keys = ("passed", "failed", "skipped", "other")
    return (
        isinstance(counts, dict)
        and all(type(counts.get(key)) is int and counts[key] >= 0 for key in keys)
        and isinstance(identities, list)
        and len(identities) == sum(counts[key] for key in keys)
        and all(isinstance(name, str) and name.strip(" |") for name in identities)
    )


def merge(shards_dir: Path, *, expected_shards: int, roster: list[str],
          expected_identity: dict[str, str] | None = None) -> tuple[dict, list[str]]:
    """Return the combined summary and every reason it cannot be accepted."""
    errors: list[str] = []
    by_index: dict[int, dict] = {}
    for path in sorted(shards_dir.rglob(SUMMARY_NAME)):
        try:
            payload = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError) as exc:
            errors.append(f"{path}: unreadable summary ({exc})")
            continue
        shard = payload.get("shard") if isinstance(payload, dict) else None
        if (not isinstance(shard, dict) or type(shard.get("index")) is not int
                or type(shard.get("total")) is not int or shard["total"] != expected_shards
                or not 1 <= shard["index"] <= expected_shards):
            errors.append(f"{path}: summary is not one of the {expected_shards} expected shards")
            continue
        if shard["index"] in by_index:
            errors.append(f"{path}: duplicate summary for shard {shard['index']}")
            continue
        for key, expected in (expected_identity or {}).items():
            if not expected or payload.get(key) != expected:
                errors.append(f"{path}: {key} does not match this workflow attempt")
        entries = payload.get("results")
        if not isinstance(entries, list) or any(
            not isinstance(entry, dict) or not isinstance(entry.get("name"), str)
            or not isinstance(entry.get("path"), str) or not entry["path"]
            for entry in entries
        ):
            errors.append(f"{path}: invalid roster entries")
            continue
        by_index[shard["index"]] = payload

    for index in range(1, expected_shards + 1):
        if index not in by_index:
            errors.append(f"shard {index}/{expected_shards}: no summary was produced")

    shards = [by_index[index] for index in sorted(by_index)]
    commits = {payload.get("commitSha") for payload in shards}
    if len(commits) > 1:
        errors.append(f"shards report different commits: {sorted(str(commit) for commit in commits)}")

    results: dict[str, dict] = {}
    failed_entries = set()
    for payload in shards:
        index = payload["shard"]["index"]
        builds = payload.get("build_results")
        if builds is None:
            # A failed build writes only build results, which must not pass for test results.
            errors.append(f"shard {index}: tests did not start")
            continue
        if not isinstance(builds, list) or not builds or not all(map(succeeded, builds)):
            errors.append(f"shard {index}: missing or failed build evidence")
        if not payload["results"]:
            errors.append(f"shard {index}: no test entries")
        for result in payload["results"]:
            name = result.get("name")
            if name in results:
                errors.append(f"roster entry '{name}' ran in more than one shard")
                continue
            results[name] = result
            evidence = result.get("evidence")
            if not valid_evidence(evidence):
                # Preserve the raw summary in the shard artifact, never aggregate malformed data.
                result["evidence"] = None
                errors.append(f"roster entry '{name}' has missing or invalid test evidence")
                failed_entries.add(name)
            else:
                counts = evidence["counts"]
                if not counts["passed"] or counts["failed"] or counts["other"] or result.get("evidence_error"):
                    errors.append(f"roster entry '{name}' has no passes or reports test errors")
                    failed_entries.add(name)
            if not succeeded(result):
                failed_entries.add(name)
                errors.append(f"roster entry '{name}' failed in shard {index}")
    for name in roster:
        if name not in results:
            errors.append(f"roster entry '{name}' did not run in any shard")
    for name in results:
        if name not in roster:
            errors.append(f"'{name}' is not a default roster entry")

    ordered = [results[name] for name in roster if name in results]
    identities = sorted(
        f"{result['path']}|{identity}"
        for result in ordered if result.get("evidence")
        for identity in result["evidence"]["testIdentities"]
    )
    failed = sum(result["name"] in failed_entries for result in ordered)
    combined = {
        "total": len(ordered),
        "passed": len(ordered) - failed,
        "failed": failed,
        "results": ordered,
        "counts": {
            key: sum(result["evidence"]["counts"][key] for result in ordered if result.get("evidence"))
            for key in ("passed", "failed", "skipped", "other")
        },
        "testIdentityDigest": (
            hashlib.sha256(json.dumps(identities, ensure_ascii=True).encode()).hexdigest() if identities else None
        ),
        # Shards overlap, so their sum is runner time and the longest is the lane's test time.
        "testSeconds": max((payload.get("testSeconds") or 0 for payload in shards), default=0) or None,
        "testRunnerSeconds": sum(payload.get("testSeconds") or 0 for payload in shards) or None,
        "commitSha": next(iter(commits)) if len(commits) == 1 else None,
        "shards": [
            {
                "index": payload["shard"]["index"],
                "runId": payload.get("runId"),
                "runAttempt": payload.get("runAttempt"),
                "cacheHit": payload.get("cacheHit"),
                "testSeconds": payload.get("testSeconds"),
                "entries": [result.get("name") for result in payload["results"]],
            }
            for payload in shards
        ],
        "accepted": not errors,
        "errors": errors,
    }
    return combined, errors


def render(combined: dict, expected_shards: int) -> str:
    lines = [
        "### .NET CI combined shard summary",
        "",
        f"- Shards reporting: {len(combined['shards'])} of {expected_shards}",
        f"- Roster entries: {combined['total']} (passed {combined['passed']}, failed {combined['failed']})",
        f"- Tests: {json.dumps(combined['counts'])}",
        f"- Verdict: {'accepted' if combined['accepted'] else 'rejected'}",
        "",
    ]
    if combined["errors"]:
        lines.extend(["#### Rejected because", ""])
        lines.extend(f"- {error}" for error in combined["errors"])
        lines.append("")
    lines.extend(["| Shard | Run attempt | Test seconds | Entries |", "| ---: | --- | ---: | --- |"])
    for shard in combined["shards"]:
        seconds = f"{shard['testSeconds']:.1f}" if shard["testSeconds"] else "—"
        entries = ", ".join(f"`{name}`" for name in shard["entries"])
        lines.append(f"| {shard['index']} | {shard['runAttempt'] or 'local'} | {seconds} | {entries} |")
    return "\n".join(lines) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--shards-dir", type=Path, required=True,
                        help="Directory tree holding one downloaded evidence artifact per shard.")
    parser.add_argument("--expected-shards", type=int, required=True)
    parser.add_argument("--json-output", type=Path, required=True)
    parser.add_argument("--summary-output", type=Path, required=True)
    parser.add_argument("--github-step-summary", type=Path)
    args = parser.parse_args()
    if args.expected_shards < 1:
        parser.error("--expected-shards must be a positive integer")

    # PRs test github.sha (the merge candidate). A stale summary can agree with
    # itself in a one-shard job, so compare against the runner's own identity.
    identity = None
    if os.environ.get("GITHUB_ACTIONS") == "true":
        identity = {
            "commitSha": os.environ.get("GITHUB_SHA", ""),
            "runId": os.environ.get("GITHUB_RUN_ID", ""),
            "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT", ""),
        }
    combined, errors = merge(args.shards_dir, expected_shards=args.expected_shards,
                             roster=default_roster(), expected_identity=identity)
    markdown = render(combined, args.expected_shards)
    for output, text in ((args.json_output, json.dumps(combined, indent=2) + "\n"), (args.summary_output, markdown)):
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_text(text, encoding="utf-8")
    if args.github_step_summary:
        with args.github_step_summary.open("a", encoding="utf-8") as stream:
            stream.write(markdown)

    if errors:
        print("Combined .NET shard evidence was rejected:", file=sys.stderr)
        for error in errors:
            print(f"- {error}", file=sys.stderr)
        return 1
    print(f"All {combined['total']} .NET roster entries passed across {args.expected_shards} shards.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
