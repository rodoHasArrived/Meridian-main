#!/usr/bin/env python3
"""Run every service-backed integration suite as its declared processes, one lane per database.

`integration_evidence.SUITES` declares each suite's project, filter and database. A suite with
`processes` (the Meridian suite) runs one process per complementary filter; any other suite is
one process. This runner groups the processes by database and starts one lane per database:
lanes run concurrently and a lane runs its processes one at a time in declaration order, so
two processes never share a database at the same time. Each process runs
`dotnet test --no-build` from the projects the workflow built, with a private temporary
directory and connection strings for its own database. A second process of the same project
gets an isolated copy of the built output, because coverage instruments assemblies in place.
Every process is attempted, whatever happened to the others; any failure fails the run.
Once every process has finished, the TRX logger's byte-identical copies of the coverage reports
are removed (see `remove_trx_coverage_copies`), so each report is hashed and uploaded once.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
TARGET_FRAMEWORK = "net10.0"
PREPARATION_FAILED = 2


def load_contract():
    spec = importlib.util.spec_from_file_location(
        "integration_evidence", Path(__file__).with_name("integration_evidence.py"))
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


def declared_processes(suites: dict, primary_database: str) -> list[dict]:
    """Flatten the suites into processes, in declaration order."""
    processes = []
    for prefix, suite in suites.items():
        declared = suite.get("processes")
        if declared:
            for name, process in declared.items():
                processes.append({
                    "name": f"{prefix}-{name}", "suite": prefix, "project": suite["project"],
                    "filter": f"({suite['filter']})&({process['filter']})",
                    "database": process["database"], "environment": suite.get("environment", {}),
                    # The primary database's process keeps the original output, as before.
                    "isolated": process["database"] != primary_database,
                })
            continue
        if "database" not in suite:
            raise ValueError(f"Integration suite {prefix} declares no database")
        processes.append({
            "name": prefix, "suite": prefix, "project": suite["project"], "filter": suite["filter"],
            "database": suite["database"], "environment": suite.get("environment", {}),
            "isolated": False,
        })
    owners: dict[tuple[str, str], str] = {}
    for process in processes:
        key = (process["project"], "copy" if process["isolated"] else "built")
        if not process["isolated"] and key in owners:
            raise ValueError(f"{process['name']} and {owners[key]} would share one built output")
        owners[key] = process["name"]
    return processes


def lanes(processes: list[dict]) -> list[list[dict]]:
    """One lane per database, in first-use order; a lane keeps its processes' order."""
    grouped: dict[str, list[dict]] = {}
    for process in processes:
        grouped.setdefault(process["database"], []).append(process)
    return list(grouped.values())


def process_environment(environment: dict[str, str], database: str, temporary: str,
                        primary_database: str = "meridian") -> dict[str, str]:
    """Point every Meridian connection string at this process's database."""
    result = dict(environment)
    result.update({name: temporary for name in ("TMPDIR", "TMP", "TEMP")})
    if database == primary_database:
        return result
    pattern = re.compile(rf"(?i)(?<![A-Za-z])Database={re.escape(primary_database)}(?=;|$)")
    rewritten = 0
    for name, value in environment.items():
        if name.startswith("MERIDIAN_") and name.endswith("_CONNECTION_STRING"):
            updated, count = pattern.subn(f"Database={database}", value)
            if count != 1:
                raise ValueError(f"{name} does not name the {primary_database} database exactly once")
            result[name] = updated
            rewritten += 1
    if not rewritten:
        raise ValueError("No Meridian connection strings were available to isolate")
    return result


def suite_environment(process: dict, results_dir: Path) -> dict[str, str]:
    """A suite's own variables are paths inside its results directory, so they are bound."""
    return {name: str(results_dir / process["suite"] / value)
            for name, value in process["environment"].items()}


def build_command(process: dict, *, configuration: str, results_dir: Path, settings: str,
                  output: Path | None) -> list[str]:
    command = [
        "dotnet", "test", process["project"], "-c", configuration, "--no-restore", "--no-build",
        "--collect", "XPlat Code Coverage", "--settings", settings,
        "--results-directory", str(results_dir / process["suite"]),
        "--logger", f"trx;LogFilePrefix={process['name']}",
        "--filter", process["filter"],
    ]
    if output is not None:
        command.extend(["--output", str(output)])
    return command


def built_output(project: str, configuration: str) -> Path:
    return (REPO_ROOT / project).parent / "bin" / configuration / TARGET_FRAMEWORK


def isolated_output(built: Path, name: str, assembly: str = "Meridian.Tests.dll") -> Path:
    """Copy the built output beside the original so repository-relative lookups still resolve."""
    if not (built / assembly).is_file():
        raise ValueError(f"Built test output is missing: {built}")
    target = built.with_name(f"{built.name}-{name}")
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(built, target, symlinks=True)
    return target


def file_sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def remove_trx_coverage_copies(results_dir: Path) -> int:
    """Delete the TRX logger's duplicate coverage reports; return how many bytes were freed.

    `--logger trx` copies every data-collector attachment into
    `<suite>/<user>_<machine>_<timestamp>/In/<machine>/coverage.cobertura[N].xml`, beside the
    collector's own `<suite>/<guid>/coverage.cobertura.xml`. Each Cobertura report is over
    100 MB, so the copies doubled the evidence that the receipt hashes and the artifact uploads.
    Only a copy whose bytes equal a report outside an `In` directory of the same suite is
    removed; a report with no identical original is kept.
    """
    freed = 0
    if not results_dir.is_dir():
        return freed
    for suite in sorted(path for path in results_dir.iterdir() if path.is_dir() and not path.is_symlink()):
        originals: dict[tuple[int, str], Path] = {}
        copies: list[Path] = []
        for path in sorted(suite.rglob("coverage.cobertura*.xml")):
            if path.is_symlink() or not path.is_file():
                continue
            parts = path.relative_to(suite).parts
            if len(parts) >= 3 and parts[1] == "In":
                copies.append(path)
            elif path.name == "coverage.cobertura.xml":
                originals[(path.stat().st_size, file_sha256(path))] = path
        for copy in copies:
            size = copy.stat().st_size
            if (size, file_sha256(copy)) not in originals:
                continue
            copy.unlink()
            freed += size
            for parent in copy.parents:
                if parent == suite:
                    break
                try:
                    parent.rmdir()
                except OSError:
                    break
    return freed


def run(command: list[str], environment: dict[str, str], name: str, lock: threading.Lock) -> int:
    with lock:
        print(f"[{name}] {' '.join(command)}", flush=True)
    started = time.perf_counter()
    try:
        process = subprocess.Popen(command, cwd=REPO_ROOT, env=environment, text=True, errors="replace",
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    except OSError as error:
        with lock:
            print(f"[{name}] Unable to launch: {error}", file=sys.stderr, flush=True)
        return 127
    assert process.stdout is not None
    for line in process.stdout:
        with lock:
            print(f"[{name}] {line.rstrip()}", flush=True)
    code = process.wait()
    with lock:
        print(f"[{name}] exited {code} after {time.perf_counter() - started:.1f}s", flush=True)
    return code


def run_lane(lane: list[dict], prepare, launch, codes: dict[str, int], lock: threading.Lock) -> None:
    """Attempt every process in order; one process's failure never skips the next."""
    for process in lane:
        try:
            command, environment = prepare(process)
        except (OSError, ValueError) as error:
            with lock:
                print(f"[{process['name']}] Cannot prepare: {error}", file=sys.stderr, flush=True)
            codes[process["name"]] = PREPARATION_FAILED
            continue
        codes[process["name"]] = launch(command, environment, process["name"], lock)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--results-dir", type=Path, required=True)
    parser.add_argument("--settings", default="tests/coverlet.runsettings")
    args = parser.parse_args()

    contract = load_contract()
    try:
        processes = declared_processes(contract.SUITES, contract.PRIMARY_DATABASE)
    except ValueError as error:
        print(f"Cannot plan integration processes: {error}", file=sys.stderr)
        return PREPARATION_FAILED
    lock = threading.Lock()
    codes: dict[str, int] = {}
    with tempfile.TemporaryDirectory(prefix="meridian-integrations-", ignore_cleanup_errors=True) as temporary:
        def prepare(process: dict) -> tuple[list[str], dict[str, str]]:
            private = Path(temporary) / process["name"]
            private.mkdir()
            output = None
            if process["isolated"]:
                output = isolated_output(built_output(process["project"], args.configuration).resolve(),
                                         process["name"], Path(process["project"]).stem + ".dll")
            environment = process_environment(dict(os.environ), process["database"], str(private),
                                              contract.PRIMARY_DATABASE)
            environment.update(suite_environment(process, args.results_dir))
            return build_command(process, configuration=args.configuration, results_dir=args.results_dir,
                                 settings=args.settings, output=output), environment

        threads = [threading.Thread(target=run_lane, args=(lane, prepare, run, codes, lock))
                   for lane in lanes(processes)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()

    try:
        freed = remove_trx_coverage_copies(args.results_dir)
        if freed:
            print(f"Removed {freed / 1048576:.0f} MiB of duplicate TRX coverage attachments.")
    except OSError as error:
        # Duplicates only cost space; the evidence gate still sees every report.
        print(f"Could not remove duplicate TRX coverage attachments: {error}", file=sys.stderr)

    failed = [process["name"] for process in processes if codes.get(process["name"]) != 0]
    if failed:
        print(f"Service-backed integration processes failed: {', '.join(failed)}", file=sys.stderr)
        return 1
    print(f"All {len(codes)} service-backed integration processes passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
