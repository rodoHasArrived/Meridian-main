#!/usr/bin/env python3
"""Measure the real maintained-generation snapshot on a synthetic Git fixture.

The default fixture has 96 files of 512 KiB each (48 MiB), four simultaneously
retained snapshots, and five serial repetitions. Setup, module import, collection
before each repetition, and complete result verification are outside measurement.
Files are unchanged between snapshots and warm from setup/earlier reads; this is
not a cold-disk or end-to-end generation benchmark. No generator step is run.

The actual snapshot function and Git-visible path discovery are used. Path.read_bytes
is instrumented only during snapshot calls by a wrapper that delegates every read
and counts returned bytes without retaining them. If the loaded function declares
prior, subsequent calls receive the previous retained map. All retained maps
are independently checked against every deterministic fixture byte after measurement.

tracemalloc reports Python-traced current/peak allocations, not process RSS, native
Git memory, filesystem cache, or cumulative allocated bytes. Timing includes real
Git subprocesses and instrumentation, and has no pass/fail budget. Compare runs on
the same interpreter, host, filesystem, and fixture; these are local measurements.

Examples:
  python3 benchmarks/run-generation-snapshot-probe.py --output optimized.json
  python3 benchmarks/run-generation-snapshot-probe.py \
      --generation-module /tmp/run-maintained-generation-baseline.py \
      --output baseline.json

An explicitly selected module may be a verbatim baseline file in scratch. Its
helper imports resolve against this script's repository; the JSON records both
module and helper digests so the compared dependency identity is visible. No source
is copied, altered, staged, or committed by this probe. Git writes only the fixture.
"""

from __future__ import annotations

import argparse
import gc
import hashlib
import importlib.util
import inspect
import json
import os
from pathlib import Path
import platform
import statistics
import subprocess
import sys
import tempfile
import time
import tracemalloc
from types import ModuleType
from unittest.mock import patch


FILE_COUNT = 96
FILE_BYTES = 512 * 1024
SNAPSHOT_COUNT = 4
REPETITIONS = 5
POLICY = {
    "whole_files": [],
    "whole_trees": [],
    "hybrid_files": {},
    "protected_suffixes": {},
    "delivery": {"default": "reviewed-commit", "ci_files": [], "ci_trees": []},
}


def load_generation_module(module_path: Path, repo_root: Path) -> ModuleType:
    # The baseline module may live outside build/scripts. Its unmodified helper
    # import still resolves from the current checkout, rather than a fake service.
    sys.path.insert(0, str(repo_root / "build" / "python"))
    sys.path.insert(0, str(repo_root / "build" / "scripts"))
    spec = importlib.util.spec_from_file_location("meridian_snapshot_probe_subject", module_path)
    if spec is None or spec.loader is None:
        raise ImportError(f"Cannot load generation module: {module_path}")
    module = importlib.util.module_from_spec(spec)
    # dataclasses resolves annotations through the registered module at import time.
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    if not callable(getattr(module, "snapshot", None)):
        raise TypeError(f"Selected module has no callable snapshot: {module_path}")
    return module


def fixture_name(index: int) -> str:
    return f"fixture/synthetic-{index:03d}.bin"


def fixture_content(index: int) -> bytes:
    pattern = f"Meridian synthetic snapshot observation {index:03d}\n".encode("ascii")
    whole, remainder = divmod(FILE_BYTES, len(pattern))
    return pattern * whole + pattern[:remainder]


def create_fixture(root: Path) -> None:
    subprocess.run(["git", "init", "--quiet", str(root)], check=True, capture_output=True)
    (root / "fixture").mkdir()
    for index in range(FILE_COUNT):
        (root / fixture_name(index)).write_bytes(fixture_content(index))
    # Staging fixes the visible population even if the host has global ignore rules.
    # The temporary repository never receives a commit or a remote.
    subprocess.run(
        ["git", "add", "--force", "--", "fixture"],
        cwd=root,
        check=True,
        capture_output=True,
    )


def verify_snapshots(snapshots: list[dict[str, bytes]]) -> dict:
    expected_names = {fixture_name(index) for index in range(FILE_COUNT)}
    if len(snapshots) != SNAPSHOT_COUNT:
        raise AssertionError("Unexpected retained snapshot count")
    for index, snapshot in enumerate(snapshots):
        if not isinstance(snapshot, dict) or set(snapshot) != expected_names:
            raise AssertionError(f"Snapshot {index} has a different file population")
        if any(not isinstance(content, bytes) for content in snapshot.values()):
            raise AssertionError(f"Snapshot {index} contains a non-bytes payload")
        if sum(map(len, snapshot.values())) != FILE_COUNT * FILE_BYTES:
            raise AssertionError(f"Snapshot {index} has a different byte total")
    for file_index in range(FILE_COUNT):
        name = fixture_name(file_index)
        expected = fixture_content(file_index)
        for snapshot_index, snapshot in enumerate(snapshots):
            if snapshot[name] != expected:
                raise AssertionError(f"Snapshot {snapshot_index} changed fixture bytes: {name}")
    return {
        "verified": True,
        "entries_per_snapshot": [len(snapshot) for snapshot in snapshots],
        "payload_bytes_per_snapshot": [sum(map(len, snapshot.values())) for snapshot in snapshots],
        "unique_payload_objects": len({id(value) for snapshot in snapshots for value in snapshot.values()}),
        "unique_snapshot_maps": len({id(snapshot) for snapshot in snapshots}),
    }


def measure(module: ModuleType, root: Path, reuse_parameter: str | None) -> dict:
    snapshots: list[dict[str, bytes]] = []
    counts = {"read_calls": 0, "read_bytes": 0}
    original_read_bytes = Path.read_bytes

    def counted_read_bytes(path: Path) -> bytes:
        content = original_read_bytes(path)
        counts["read_calls"] += 1
        counts["read_bytes"] += len(content)
        return content

    gc.collect()
    tracemalloc.start()
    started = time.perf_counter()
    try:
        for _ in range(SNAPSHOT_COUNT):
            # Limit instrumentation to the real snapshot call. Neither verification
            # nor setup reads contribute to the reported fresh-read counters.
            with patch.object(Path, "read_bytes", counted_read_bytes):
                if reuse_parameter and snapshots:
                    current = module.snapshot(root, POLICY, **{reuse_parameter: snapshots[-1]})
                else:
                    current = module.snapshot(root, POLICY)
            snapshots.append(current)
        elapsed = time.perf_counter() - started
        current_bytes, peak_bytes = tracemalloc.get_traced_memory()
    finally:
        tracemalloc.stop()

    # Keep all maps alive through measurement and verify every prior map afterwards.
    # Expected payload creation and verification do not inflate the reported peak.
    verification = verify_snapshots(snapshots)
    return {
        "elapsed_seconds": elapsed,
        "tracemalloc_current_bytes": current_bytes,
        "tracemalloc_peak_bytes": peak_bytes,
        **counts,
        **verification,
    }


def file_identity(path: Path) -> dict:
    return {"path": str(path), "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}


def summarize(samples: list[dict]) -> dict:
    result = {}
    for metric in (
        "elapsed_seconds",
        "tracemalloc_current_bytes",
        "tracemalloc_peak_bytes",
        "read_calls",
        "read_bytes",
        "unique_payload_objects",
    ):
        values = [sample[metric] for sample in samples]
        result[metric] = {
            "minimum": min(values),
            "median": statistics.median(values),
            "maximum": max(values),
            "sample_standard_deviation": statistics.stdev(values),
        }
    return result


def main() -> int:
    repo_root = Path(__file__).resolve().parents[1]
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--generation-module",
        type=Path,
        default=repo_root / "build" / "scripts" / "run-maintained-generation.py",
        help="Actual module to load, including a verbatim baseline file in scratch.",
    )
    parser.add_argument("--output", type=Path, help="Write JSON here; default is stdout.")
    args = parser.parse_args()
    module_path = args.generation_module.resolve(strict=True)
    module = load_generation_module(module_path, repo_root)
    parameters = inspect.signature(module.snapshot).parameters
    reuse_parameter = next((name for name in ("reuse", "prior") if name in parameters), None)
    helper = sys.modules["generated_output_policy"]
    helper_path = Path(helper.__file__).resolve(strict=True)

    # The real snapshot launches Git itself. Keep its inherited repository/index
    # overrides inside the fixture too, then restore the caller's environment.
    fixture_environment = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    fixture_environment.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
    with patch.dict(os.environ, fixture_environment, clear=True):
        with tempfile.TemporaryDirectory(prefix="meridian-generation-snapshot-") as temporary:
            fixture_root = Path(temporary)
            create_fixture(fixture_root)
            samples = [measure(module, fixture_root, reuse_parameter) for _ in range(REPETITIONS)]

    result = {
        "schema_version": 1,
        "generation_module": file_identity(module_path),
        "generated_output_policy_module": file_identity(helper_path),
        "snapshot_supports_prior": reuse_parameter is not None,
        "reuse_parameter": reuse_parameter,
        "environment": {
            "python": sys.version,
            "platform": platform.platform(),
            "machine": platform.machine(),
            "logical_cpu_count": os.cpu_count(),
            "git": subprocess.check_output(["git", "--version"], text=True).strip(),
        },
        "workload": {
            "files": FILE_COUNT,
            "bytes_per_file": FILE_BYTES,
            "fixture_bytes": FILE_COUNT * FILE_BYTES,
            "retained_snapshots": SNAPSHOT_COUNT,
            "serial_repetitions": REPETITIONS,
            "file_state": "unchanged; warm from fixture setup and earlier reads",
            "git_visibility": "tracked in an isolated temporary index; no commit or remote",
            "git_isolation": "repository overrides and user/system configuration suppressed within fixture scope",
            "setup_and_verification_measured": False,
            "gc": "full collection before each repetition, outside measurement",
            "allocation_scope": "Python tracemalloc current/peak, not process RSS or cumulative allocations",
            "read_instrumentation": "Path.read_bytes delegates real reads during snapshot calls only",
            "generation_steps_executed": False,
        },
        "samples": samples,
        "summary": summarize(samples),
    }
    output = json.dumps(result, indent=2) + "\n"
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(output, encoding="utf-8")
    else:
        sys.stdout.write(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
