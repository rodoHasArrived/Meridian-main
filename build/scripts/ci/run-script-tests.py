#!/usr/bin/env python3
"""Run the repository's Python script-test suites with a visible quarantine list.

The repository accumulated ~75 script-test suites of which only a handful were
wired to any CI lane; several of the never-run suites had already rotted (audit
finding P9). This runner gates every suite by default and excludes only the
modules named in script-test-quarantine.json — printing each exclusion on every
run so the quarantine cannot rot silently.

The default run covers tests/scripts and then every directory in
ADDITIONAL_START_DIRS: suites that live beside the scripts they test. An explicit
--start-dir runs that directory only.
"""

from __future__ import annotations

import argparse
from concurrent.futures import ProcessPoolExecutor, as_completed
from contextlib import redirect_stderr, redirect_stdout
import io
import json
import multiprocessing
import os
from datetime import date
import subprocess
import sys
import tempfile
import time
import traceback
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]


def prioritize_repository_imports() -> None:
    """Keep repository packages ahead of suite-specific import directories."""
    repo_root = str(REPO_ROOT)
    sys.path[:] = [repo_root, *(entry for entry in sys.path if entry != repo_root)]


# Suites import repo-rooted modules (tools.schema_control, tests.scripts.*), which
# `python -m unittest` resolves via the cwd; resolve them regardless of invocation dir.
prioritize_repository_imports()
DEFAULT_START_DIR = REPO_ROOT / "tests" / "scripts"
DEFAULT_QUARANTINE = Path(__file__).resolve().parent / "script-test-quarantine.json"
# Suites kept beside the scripts they test. Each directory is its own import root and
# some module names repeat a tests/scripts name, so each one runs through a fresh copy
# of this runner. The quarantine names tests/scripts modules only: nothing here is excluded.
ADDITIONAL_START_DIRS = (
    REPO_ROOT / "build" / "scripts" / "tests",
    REPO_ROOT / "build" / "scripts" / "docs" / "tests",
    REPO_ROOT / "build" / "scripts" / "ai" / "tests",
)
# Both suites exercise many real PowerShell processes. Start them first so their
# native process startup costs overlap instead of extending the end of the lane.
LONG_RUNNING_MODULES = ("test_production_recovery", "test_recovery_evidence")
# A module runs in one process, so the slowest one sets a floor under the whole lane whatever the
# worker count: test_production_recovery took 364 s of a 373 s step. Its tests share nothing (each
# makes its own directory), so it runs as this many processes. Add a module here only if its tests
# do not depend on each other or on expensive class or module fixtures, which each part repeats.
SPLIT_MODULES = {"test_production_recovery": 2}


def load_quarantine(path: Path) -> dict[str, str]:
    payload = json.loads(path.read_text(encoding="utf-8"))
    modules = payload.get("quarantined_modules", {})
    if not isinstance(modules, dict):
        raise ValueError(f"'quarantined_modules' in {path} must be an object of module -> reason.")
    result = {}
    for name, entry in modules.items():
        if not isinstance(entry, dict) or any(not entry.get(k) for k in ("reason", "owner", "reviewBy", "tracking")):
            raise ValueError(f"Untracked quarantine {name}: reason, owner, reviewBy and tracking are required.")
        if date.fromisoformat(entry["reviewBy"]) < date.today():
            raise ValueError(f"Quarantine review overdue: {name} ({entry['reviewBy']})")
        if not (DEFAULT_START_DIR / f"{name}.py").is_file():
            raise ValueError(f"Quarantine names a missing test module: {name}")
        tracking_file = REPO_ROOT / entry["tracking"].split("#", 1)[0]
        if not tracking_file.is_file():
            raise ValueError(f"Quarantine tracking document is missing: {name}")
        result[name] = f"{entry['reason']} Owner: {entry['owner']}; review by {entry['reviewBy']}; {entry['tracking']}"
    return result


def resolve_module_name(test: unittest.TestCase) -> str:
    module = type(test).__module__.split(".")[0]
    if module == "unittest":
        # Import failures surface as unittest.loader._FailedTest whose test-method
        # name is the unimportable module's name (module files are test_*.py).
        return test.id().split(".")[-1]
    return module


def iter_tests(suite: unittest.TestSuite):
    for item in suite:
        if isinstance(item, unittest.TestSuite):
            yield from iter_tests(item)
        else:
            yield item


def partition_suite(
    discovered: unittest.TestSuite, quarantined: dict[str, str]
) -> tuple[unittest.TestSuite, set[str]]:
    kept = unittest.TestSuite()
    excluded: set[str] = set()
    for test in iter_tests(discovered):
        module_name = resolve_module_name(test)
        if module_name in quarantined:
            excluded.add(module_name)
        else:
            kept.addTest(test)
    return kept, excluded


def split_module(module: str, ids: list[str], parts: int) -> dict[str, list[str]]:
    """Divide a module's sorted test ids into labelled parts that hold every id exactly once."""
    parts = max(1, min(parts, len(ids)))
    if parts == 1:
        return {module: ids}
    return {f"{module} [{part + 1}/{parts}]": ids[part::parts] for part in range(parts)}


def run_module(module_name: str, start_dir: str, verbosity: int, expected_ids: list[str],
               selected_ids: list[str] | None = None) -> dict:
    """Run one module in a fresh process, including its class fixtures.

    With selected_ids, run only those tests, after the same check of the module's full contents.
    """
    # Spawn inherits sys.path after parent discovery, whose imports can put a
    # different 'tests' package ahead of the repository's tests.scripts package.
    prioritize_repository_imports()
    print(f"Starting script module: {module_name}", flush=True)
    started = time.monotonic()
    output = io.StringIO()
    with tempfile.TemporaryDirectory(prefix="meridian-script-test-") as temporary:
        # Scripts exercised by fixtures may write a GitHub summary. Give them a
        # real, private file instead of appending fixture evidence to the job's report.
        if os.environ.get("GITHUB_STEP_SUMMARY"):
            os.environ["GITHUB_STEP_SUMMARY"] = str(Path(temporary) / "summary.md")
        # pwsh keeps its startup JIT profile in $XDG_CACHE_HOME/powershell and the .NET
        # runtime rewrites that file in place on every exit. Concurrent modules sharing it
        # tear the file, and later pwsh starts crash while replaying it (FileLoadException
        # "The given assembly name was invalid" or SIGSEGV). Give each module its own cache.
        os.environ["XDG_CACHE_HOME"] = str(Path(temporary) / "cache")
        with redirect_stdout(output), redirect_stderr(output):
            loader = unittest.TestLoader()
            suite = loader.discover(start_dir=start_dir, pattern=f"{module_name}.py")
            discovered_ids = sorted(test.id() for test in iter_tests(suite))
            if discovered_ids != expected_ids:
                raise RuntimeError(
                    f"Test discovery changed for {module_name}: "
                    f"expected {len(expected_ids)} tests, found {len(discovered_ids)}"
                    + ("\nDiscovery import errors:\n" + "\n".join(loader.errors) if loader.errors else "")
                )
            if selected_ids is not None:
                chosen = set(selected_ids)
                suite = unittest.TestSuite(test for test in iter_tests(suite) if test.id() in chosen)
                if suite.countTestCases() != len(selected_ids):
                    raise RuntimeError(
                        f"Test selection changed for {module_name}: "
                        f"expected {len(selected_ids)} tests, found {suite.countTestCases()}"
                    )
            result = unittest.TextTestRunner(stream=output, verbosity=verbosity, buffer=True).run(suite)
    return {
        "testsRun": result.testsRun,
        "failures": len(result.failures),
        "errors": len(result.errors),
        "skipped": len(result.skipped),
        "successful": result.wasSuccessful(),
        "duration": time.monotonic() - started,
        "output": output.getvalue(),
    }


def run_modules(modules: dict[str, list[str]], start_dir: str, verbosity: int, workers: int,
                splits: dict[str, int]) -> dict:
    totals = {"testsRun": 0, "failures": 0, "errors": 0, "skipped": 0, "successful": True}
    # Tests change process globals (mocks, environment, locale and unittest's
    # output buffering). Spawn each module in its own interpreter; never reuse a
    # worker for another module or run unittest suites concurrently in threads.
    units = [
        (label, module, selected if selected != expected_ids else None)
        for module, expected_ids in modules.items()
        for label, selected in split_module(module, expected_ids, splits.get(module, 1)).items()
    ]
    with ProcessPoolExecutor(
        max_workers=min(workers, len(units)),
        mp_context=multiprocessing.get_context("spawn"),
        max_tasks_per_child=1,
    ) as executor:
        pending = {
            executor.submit(run_module, module, start_dir, verbosity, modules[module], selected): label
            for label, module, selected in units
        }
        for future in as_completed(pending):
            module = pending[future]
            try:
                result = future.result()
            except (Exception, SystemExit):
                totals["errors"] += 1
                totals["successful"] = False
                print(f"Script module crashed: {module}\n{traceback.format_exc()}", flush=True)
                continue
            for field in ("testsRun", "failures", "errors", "skipped"):
                totals[field] += result[field]
            totals["successful"] = totals["successful"] and result["successful"]
            status = "passed" if result["successful"] else "failed"
            print(
                f"Finished script module: {module}: {status} "
                f"({result['testsRun']} tests, {result['duration']:.3f}s)",
                flush=True,
            )
            if not result["successful"] or verbosity > 1:
                print(result["output"], end="", flush=True)
    return totals


# Written for pytest, which the lane does not install: unittest cannot import them where
# pytest is absent and finds no tests in them where it is present. Named here and printed on
# every run so they are not mistaken for gated suites.
PYTEST_ONLY_MODULES = {
    "test_audit_provider_integration_actors": "runs in no lane",
    "test_validate_budget": "run by the pipeline-benchmark workflow",
}


def run_additional_start_dirs(verbosity: int, workers: int) -> bool:
    """Run each ADDITIONAL_START_DIRS suite in its own runner process; True when all pass."""
    successful = True
    # The quarantine section of the job summary is written once, by this process.
    environment = {name: value for name, value in os.environ.items() if name != "GITHUB_STEP_SUMMARY"}
    with tempfile.TemporaryDirectory(prefix="meridian-script-test-") as temporary:
        no_quarantine = Path(temporary) / "no-quarantine.json"
        no_quarantine.write_text('{"quarantined_modules": {}}', encoding="utf-8")
        for start_dir in ADDITIONAL_START_DIRS:
            print(f"Script-test directory: {start_dir.relative_to(REPO_ROOT).as_posix()}", flush=True)
            completed = subprocess.run(
                [
                    sys.executable,
                    str(Path(__file__).resolve()),
                    "--start-dir",
                    str(start_dir),
                    "--quarantine",
                    str(no_quarantine),
                    "--verbosity",
                    str(verbosity),
                    "--workers",
                    str(workers),
                ],
                cwd=REPO_ROOT,
                env=environment,
                check=False,
            )
            successful = successful and completed.returncode == 0
    return successful


def main() -> int:
    parser = argparse.ArgumentParser(description="Run tests/scripts suites with quarantine.")
    parser.add_argument(
        "--start-dir",
        help="Run this directory only (default: tests/scripts, then each ADDITIONAL_START_DIRS suite).",
    )
    parser.add_argument("--quarantine", default=str(DEFAULT_QUARANTINE))
    parser.add_argument("--verbosity", type=int, default=1)
    parser.add_argument("--workers", type=int, default=2, help="Maximum isolated test-module processes (default: 2).")
    parser.add_argument("--split", action="append", default=[], metavar="MODULE=PARTS",
                        help="Also run this module's tests as PARTS processes (default: SPLIT_MODULES only).")
    args = parser.parse_args()
    if args.workers < 1:
        parser.error("--workers must be at least 1")

    splits = dict(SPLIT_MODULES)
    for value in args.split:
        module, _, parts = value.partition("=")
        if not parts.isdecimal() or int(parts) < 1:
            parser.error("--split needs MODULE=PARTS with at least one part")
        splits[module] = int(parts)

    run_additional = args.start_dir is None
    args.start_dir = args.start_dir or str(DEFAULT_START_DIR)

    quarantined = load_quarantine(Path(args.quarantine))
    discovered = unittest.TestLoader().discover(start_dir=args.start_dir, pattern="test_*.py")
    discovered, pytest_only = partition_suite(discovered, PYTEST_ONLY_MODULES)
    for module_name in sorted(pytest_only):
        print(f"PYTEST-ONLY (not run here): {module_name} — {PYTEST_ONLY_MODULES[module_name]}", flush=True)
    suite, excluded = partition_suite(discovered, quarantined)

    for module_name in sorted(excluded):
        print(f"QUARANTINED (skipped): {module_name} — {quarantined[module_name]}", flush=True)
    unmatched = set(quarantined) - excluded
    if unmatched or not suite.countTestCases():
        raise ValueError(f"Invalid discovery: unmatched quarantine={sorted(unmatched)}, selected={suite.countTestCases()}")
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write("\n### Script quarantine\n\n" + "\n".join(f"- {name}: {quarantined[name]}" for name in sorted(excluded)) + "\n")

    selected_ids: dict[str, list[str]] = {}
    for test in iter_tests(suite):
        selected_ids.setdefault(resolve_module_name(test), []).append(test.id())
    module_order = sorted(
        selected_ids,
        key=lambda name: (name not in LONG_RUNNING_MODULES, name),
    )
    modules = {module: sorted(selected_ids[module]) for module in module_order}
    result = run_modules(modules, args.start_dir, args.verbosity, args.workers, splits)

    print(
        f"Script-test lane: ran {result['testsRun']} tests, "
        f"{len(excluded)} module(s) quarantined, "
        f"failures={result['failures']}, errors={result['errors']}, "
        f"skipped={result['skipped']}."
    )
    successful = result["successful"]
    if run_additional:
        successful = run_additional_start_dirs(args.verbosity, args.workers) and successful
    return 0 if successful else 1


if __name__ == "__main__":
    raise SystemExit(main())
