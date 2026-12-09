#!/usr/bin/env python3
"""Run deterministic skill fixtures; collect live traces without certifying agent behavior."""

from __future__ import annotations

import argparse
import json
import math
import os
import signal
import subprocess
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[4]


@dataclass
class EvalResult:
    eval_id: int
    description: str
    status: str
    checks: list[str] = field(default_factory=list)
    command: list[str] = field(default_factory=list)
    exit_code: int | None = None


def finite_number(value: Any) -> bool:
    return type(value) in (int, float) and (not isinstance(value, float) or math.isfinite(value))


def strict_json(text: str) -> Any:
    def unique_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in pairs:
            if key in result:
                raise ValueError(f"duplicate JSON key: {key}")
            result[key] = value
        return result

    def reject_constant(value: str) -> None:
        raise ValueError(f"non-finite JSON number: {value}")

    def finite_float(value: str) -> float:
        parsed = float(value)
        if not math.isfinite(parsed):
            raise ValueError(f"non-finite JSON number: {value}")
        return parsed

    return json.loads(text, object_pairs_hook=unique_object, parse_constant=reject_constant, parse_float=finite_float)


def validate_cases(payload: Any, skill_name: str, *, require_commands: bool = True) -> list[dict[str, Any]]:
    if not isinstance(payload, dict) or payload.get("skill_name", skill_name) != skill_name:
        raise ValueError(f"evals must be an object; declared skill_name must equal {skill_name}")
    cases = payload.get("evals")
    if not isinstance(cases, list) or not cases:
        raise ValueError("evals must contain at least one case")
    ids: set[int] = set()
    for case in cases:
        if not isinstance(case, dict) or type(case.get("id")) is not int or case["id"] < 1:
            raise ValueError("each eval must have a positive integer id")
        if case["id"] in ids:
            raise ValueError(f"duplicate eval id: {case['id']}")
        ids.add(case["id"])
        if not isinstance(case.get("description"), str) or not case["description"].strip():
            raise ValueError(f"eval-{case['id']} needs a description")
        command = case.get("deterministic_command")
        if command is None and not require_commands:
            if (not isinstance(case.get("prompt"), str) or not case["prompt"].strip()
                    or not isinstance(case.get("assertions"), list) or not case["assertions"]
                    or not all(isinstance(item, str) and item.strip() for item in case["assertions"])):
                raise ValueError(f"eval-{case['id']} needs a deterministic command or prompt with assertions")
            continue
        if not isinstance(command, list) or not command or not all(isinstance(arg, str) and arg for arg in command):
            raise ValueError(f"eval-{case['id']} deterministic_command must be a nonempty argument list")
        expect = case.get("expect")
        if not isinstance(expect, dict) or type(expect.get("exit_code")) is not int:
            raise ValueError(f"eval-{case['id']} must declare an integer expect.exit_code")
        unknown = set(expect) - {"exit_code", "json_equals", "json_min"}
        if unknown:
            raise ValueError(f"eval-{case['id']} has unsupported expectations: {sorted(unknown)}")
        for name in ("json_equals", "json_min"):
            predicates = expect.get(name, {})
            if not isinstance(predicates, dict) or any(
                not isinstance(path, str) or not path or any(not part for part in path.split("."))
                for path in predicates
            ):
                raise ValueError(f"eval-{case['id']} {name} must map nonempty dotted paths to values")
            if name == "json_min" and any(not finite_number(value) for value in predicates.values()):
                raise ValueError(f"eval-{case['id']} json_min requires finite numbers, not booleans")
    return cases


def load_baseline(skill_dir: Path, cases: list[dict[str, Any]]) -> dict[int, str]:
    path = skill_dir / "evals" / "benchmark_baseline.json"
    if not path.exists():
        return {}
    payload = strict_json(path.read_text(encoding="utf-8"))
    if not isinstance(payload, dict) or payload.get("skill_name", skill_dir.name) != skill_dir.name:
        raise ValueError(f"baseline must be an object; declared skill_name must equal {skill_dir.name}")
    entries = payload.get("baselines")
    if not isinstance(entries, list):
        raise ValueError("baseline must contain a baselines list")
    known_ids = {case["id"] for case in cases}
    accepted: dict[int, str] = {}
    for entry in entries:
        if (not isinstance(entry, dict) or type(entry.get("eval_id")) is not int
                or entry["eval_id"] not in known_ids or entry["eval_id"] in accepted
                or entry.get("accepted_status") not in ("pass", "fail")):
            raise ValueError("baseline entries need unique known eval_id values and accepted_status pass/fail")
        accepted[entry["eval_id"]] = entry["accepted_status"]
    return accepted


def parse_args(description: str) -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=description)
    selector = parser.add_mutually_exclusive_group(required=True)
    selector.add_argument("--eval-id", type=int, help="Run one eval by numeric id.")
    selector.add_argument("--all", action="store_true", help="Run all evals.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--dry-run", action="store_true", help="Run deterministic fixtures (default); no agent behavior score.")
    mode.add_argument("--live-run", action="store_true", help="Collect live Codex traces in an isolated checkout; review still required.")
    parser.add_argument("--timeout-seconds", type=float, default=120.0, help="Positive per-command limit (default: 120 seconds).")
    parser.add_argument("--summary", action="store_true", help="Print aggregate summary.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON.")
    args = parser.parse_args()
    if not finite_number(args.timeout_seconds) or args.timeout_seconds <= 0:
        parser.error("--timeout-seconds must be positive and finite")
    return args


def json_at(payload: Any, dotted_path: str) -> Any:
    current = payload
    for part in dotted_path.split("."):
        if isinstance(current, dict) and part in current:
            current = current[part]
        elif isinstance(current, list) and part.isascii() and part.isdecimal() and int(part) < len(current):
            current = current[int(part)]
        else:
            raise KeyError(dotted_path)
    return current


def json_equal(actual: Any, expected: Any) -> bool:
    # Python considers True == 1, including inside collections; JSON assertions must not.
    if finite_number(actual) and finite_number(expected):
        return actual == expected
    if type(actual) is not type(expected):
        return False
    if isinstance(actual, dict):
        return actual.keys() == expected.keys() and all(json_equal(actual[k], expected[k]) for k in actual)
    if isinstance(actual, list):
        return len(actual) == len(expected) and all(json_equal(a, e) for a, e in zip(actual, expected))
    return actual == expected


def expand_command(command: list[str], skill_dir: Path) -> list[str]:
    replacements = {"{python}": sys.executable, "{repo_root}": str(REPO_ROOT), "{skill_dir}": str(skill_dir)}
    expanded: list[str] = []
    for part in command:
        for marker, value in replacements.items():
            part = part.replace(marker, value)
        expanded.append(part)
    return expanded


def check_expectations(case: dict[str, Any], completed: subprocess.CompletedProcess[str]) -> EvalResult:
    checks: list[str] = []
    failures: list[str] = []
    expect = case["expect"]
    expected_exit = expect["exit_code"]
    if completed.returncode == expected_exit:
        checks.append(f"exit_code={expected_exit}")
    else:
        failures.append(f"expected exit_code={expected_exit}, got {completed.returncode}")

    stdout_json: Any = None
    valid_json = False
    if completed.stdout.strip():
        try:
            stdout_json = strict_json(completed.stdout)
            valid_json = True
            checks.append("stdout parsed as JSON")
        except ValueError as exc:
            failures.append(f"stdout was not valid JSON: {exc}")
    elif expect.get("json_equals") or expect.get("json_min"):
        failures.append("stdout was empty; required JSON evidence is missing")

    if valid_json:
        for path, expected in expect.get("json_equals", {}).items():
            try:
                actual = json_at(stdout_json, path)
            except KeyError:
                failures.append(f"{path} missing from stdout JSON")
                continue
            if json_equal(actual, expected):
                checks.append(f"{path} == {expected!r}")
            else:
                failures.append(f"{path} expected {expected!r}, got {actual!r}")
        for path, minimum in expect.get("json_min", {}).items():
            try:
                actual = json_at(stdout_json, path)
            except KeyError:
                failures.append(f"{path} missing from stdout JSON")
                continue
            if finite_number(actual) and finite_number(minimum) and actual >= minimum:
                checks.append(f"{path} >= {minimum}")
            else:
                failures.append(f"{path} expected >= {minimum}, got {actual}")

    return EvalResult(case["id"], case["description"], "pass" if not failures else "fail", checks + failures, [], completed.returncode)


def select_cases(cases: list[dict[str, Any]], eval_id: int | None) -> list[dict[str, Any]]:
    if eval_id is None:
        return cases
    selected = [case for case in cases if case["id"] == eval_id]
    if not selected:
        raise ValueError(f"eval-id {eval_id} not found")
    return selected


def execute(case: dict[str, Any], command: list[str], timeout: float) -> subprocess.CompletedProcess[str] | EvalResult:
    try:
        process = subprocess.Popen(command, cwd=REPO_ROOT, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                   text=True, encoding="utf-8", errors="replace", start_new_session=os.name != "nt",
                                   creationflags=subprocess.CREATE_NEW_PROCESS_GROUP if os.name == "nt" else 0)
    except OSError as exc:
        return EvalResult(case["id"], case["description"], "fail", [f"command could not start: {exc}"], command)
    try:
        stdout, stderr = process.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        checks = [f"command timed out after {timeout:g}s"]
        cleanup_issue = stop_process_tree(process)
        if cleanup_issue:
            checks.append(cleanup_issue)
        return EvalResult(case["id"], case["description"], "fail", checks, command)
    except KeyboardInterrupt:
        stop_process_tree(process)
        raise
    return subprocess.CompletedProcess(command, process.returncode, stdout, stderr)


def stop_process_tree(process: subprocess.Popen[str]) -> str | None:
    """Stop only the session/tree created for this command, including surviving children."""
    issue = None
    try:
        if os.name == "nt":
            result = subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"],
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5, check=False)
            if result.returncode != 0:
                issue = "process-tree cleanup was not confirmed by taskkill"
                process.kill()
        else:
            # The leader can exit while a child still holds our pipes or writes artifacts.
            os.killpg(process.pid, signal.SIGKILL)
    except ProcessLookupError:
        pass
    except (OSError, subprocess.TimeoutExpired) as exc:
        issue = f"process-tree cleanup was not confirmed: {exc}"
        if process.poll() is None:
            process.kill()
    try:
        process.communicate(timeout=5)
    except subprocess.TimeoutExpired:
        issue = "process-tree cleanup incomplete; a descendant may still hold output pipes"
        for stream in (process.stdout, process.stderr):
            if stream:
                stream.close()
    return issue


def run_deterministic(case: dict[str, Any], skill_dir: Path, timeout: float) -> EvalResult:
    command = expand_command(case["deterministic_command"], skill_dir)
    completed = execute(case, command, timeout)
    if isinstance(completed, EvalResult):
        return completed
    result = check_expectations(case, completed)
    result.command = command
    return result


def run_live(case: dict[str, Any], skill_dir: Path, timeout: float) -> EvalResult:
    artifacts_dir = skill_dir / "evals" / "artifacts"
    artifacts_dir.mkdir(parents=True, exist_ok=True)
    trace_path = artifacts_dir / f"eval-{case['id']}.jsonl"
    # Clear stale evidence even when this attempt cannot launch because its prompt is invalid.
    trace_path.write_text("", encoding="utf-8")
    prompt = case.get("prompt")
    if not isinstance(prompt, str) or not prompt.strip():
        return EvalResult(case["id"], case["description"], "fail", ["live-run prompt is missing"], [])
    command = ["codex", "exec", "--json", "--full-auto", prompt]
    completed = execute(case, command, timeout)
    if isinstance(completed, EvalResult):
        return completed
    trace_path.write_text(completed.stdout or "", encoding="utf-8")
    checks = [f"trace={trace_path.relative_to(skill_dir).as_posix()}", f"codex exec exit_code={completed.returncode}"]
    try:
        events = [strict_json(line) for line in completed.stdout.splitlines() if line.strip()]
        if not events or not all(isinstance(event, dict) for event in events):
            raise ValueError("trace must contain JSON event objects")
        if not any(event.get("type") == "turn.completed" for event in events):
            raise ValueError("trace has no completed turn")
        if any(event.get("type") in ("error", "turn.failed") for event in events):
            raise ValueError("trace contains an execution failure")
    except ValueError as exc:
        return EvalResult(case["id"], case["description"], "fail", checks + [str(exc)], command, completed.returncode)
    checks.append("trace collection only; review scenario assertions and artifacts before a behavioral verdict")
    return EvalResult(case["id"], case["description"], "unreviewed" if completed.returncode == 0 else "fail", checks, command, completed.returncode)


def main(skill_dir: Path, description: str | None = None, *, allow_live: bool = True) -> int:
    args = parse_args(description or __doc__ or "")
    if args.live_run and not allow_live:
        print("error: live-run is not implemented for this dry-run package eval", file=sys.stderr)
        return 2
    try:
        payload = strict_json((skill_dir / "evals" / "evals.json").read_text(encoding="utf-8"))
        all_cases = validate_cases(payload, skill_dir.name)
        accepted = load_baseline(skill_dir, all_cases)
        cases = select_cases(all_cases, args.eval_id)
    except (OSError, ValueError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2

    if args.live_run:
        print("[live-run] Collecting Codex traces; use only an isolated checkout. Behavior requires separate review.", file=sys.stderr)
    run = run_live if args.live_run else run_deterministic
    results = [run(case, skill_dir, args.timeout_seconds) for case in cases]
    # Fixture baselines are not comparable to agent behavior or trace collection.
    warnings = [] if args.live_run else [
        f"eval-{result.eval_id} status {result.status} differs from baseline {accepted[result.eval_id]}"
        for result in results if result.eval_id in accepted and result.status != accepted[result.eval_id]
    ]
    status = "fail" if warnings or any(result.status == "fail" for result in results) else ("unreviewed" if args.live_run else "pass")
    payload = {"status": status, "evidence_mode": "live-trace" if args.live_run else "deterministic-fixture",
               "behavior_status": "not-evaluated", "results": [asdict(result) for result in results], "regressions": warnings}
    if args.json:
        print(json.dumps(payload, indent=2))
    else:
        print(f"evidence_mode={payload['evidence_mode']}; behavior_status=not-evaluated")
        for result in results:
            print(f"eval-{result.eval_id} {result.status}: {result.description}")
            for check in result.checks:
                print(f"  - {check}")
        if args.summary:
            passed = sum(1 for result in results if result.status == "pass")
            print(f"summary {passed}/{len(results)} passed; status={status}")
            for warning in warnings:
                print(f"regression: {warning}")
    return {"pass": 0, "fail": 1, "unreviewed": 3}[status]
