"""Explain failed Meridian CI steps, and say whether other runs fail the same way.

`ci-failures` reads test results from artifacts. Two questions remain for a red check, and both are
answered from the job log, which GitHub serves with one GET request per job:

* **What did a step that is not a test report?** A compiler error, a ratchet finding or a parity
  mismatch is printed in the log only. `diagnose` returns those lines, not the whole step output.
* **Is this failure mine?** A pull request run tests the merge with `main`, so a break on `main`
  fails every open branch. `compare` looks for the same failure in recent failed runs of `main` and
  of other branches, and reports whether the latest finished `main` run is green.

Everything here is a pure function of log text and API records except `compare`, which reads through
the caller's GET-only client. A match is evidence about where a failure was seen, not its cause.
"""
from __future__ import annotations

import re
from datetime import datetime, timedelta, timezone

MAX_DIAGNOSTIC_LINES = 8
MAX_LINE_CHARS = 320
COMPARE_WINDOW = timedelta(hours=72)

_TIMESTAMP = re.compile(r"^\ufeff?(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)\.\d+Z ?")
_ANSI = re.compile(r"\x1b\[[0-9;?]*[ -/]*[@-~]")
_STEP_END = re.compile(r"^##\[error\]Process completed with exit code \d+")
# scripts/ci.sh prints this under each step it ran at the same time as others.
_OVERLAPPED_END = re.compile(r"^Overlapped step finished with exit code (\d+)\.$")
_COMPILE_ERROR = re.compile(
    r"^(?:##\[error\])?\s*(?P<path>[^\s(][^(]*?)\((?P<line>\d+)(?:,\d+)*\): error (?P<code>[A-Z]{2,}\d+): "
    r"(?P<message>.*?)(?: \[(?P<project>[^\]]+proj)(?:::[^\]]*)?\])?$")
_TOOL_ERROR = re.compile(
    r"^(?:##\[error\])?\s*(?P<path>[^\s:].*?)\s?: error (?P<code>(?:MSB|NU|NETSDK)\d+): (?P<message>.*?)(?: \[[^\]]+\])?$")
_UNITTEST = re.compile(r"^(?:FAIL|ERROR): (?P<name>\S+) \((?P<id>[\w.]+)\)")
_FAILURE = re.compile(r"\bFAIL(?:ED|URE)?\b|\b(?:failed|stale|Traceback|missing|refus\w+|violation\w*)\b|\berror\b", re.I)
# Lines that mention a failure word while reporting success, or as part of a warning.
_BENIGN = re.compile(r"stale-warning|\bpassed\b|\b0 (?:failed|error)|(?:failures|errors)=0|\b(?:warning|info)\b|^##\[|^\|", re.I)
_BULLET = re.compile(r"^\s*(?:[-*•]|\d+[.)])\s+\S")


# What remains after ANSI colour codes: other control characters and text-direction overrides, which
# could make a log line look like this tool's own output in a terminal.
_CONTROL = re.compile(r"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)?|[\x00-\x08\x0b-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]")


def printable(text: str) -> str:
    """Text without terminal control sequences; tabs and newlines stay."""
    return _CONTROL.sub("", _ANSI.sub("", text))


def strip_line(line: str) -> str:
    return printable(_TIMESTAMP.sub("", line)).rstrip()


def branch_label(run: dict) -> str:
    """The run's branch; a pull request from a fork's own `main` is not this repository's `main`."""
    name = str(run.get("head_branch"))
    return "main (pull request)" if name == "main" and run.get("event") == "pull_request" else name


def step_section(log: str, name: str, known_steps: set[str] | frozenset[str] = frozenset(),
                 *, failed_only: bool = False) -> list[str]:
    """Lines printed by one `scripts/ci.sh` step, which opens a log group with its own name.

    Inner groups may close early, so the section ends at the next known step or at the job step's exit.
    A lane stops at its first failed step, so with failed_only a section that another step follows is
    a step that passed, and yields nothing. Steps that ran at the same time all report before the
    lane stops, so each of those states its own exit code instead.
    """
    section: list[str] | None = None
    failed = False
    for raw in log.splitlines():
        line = strip_line(raw)
        if section is None:
            if line == f"##[group]{name}":
                section = []
            continue
        overlapped = _OVERLAPPED_END.match(line)
        if overlapped:
            failed = overlapped.group(1) != "0"
            break
        failed = bool(_STEP_END.match(line))
        if failed or (line.startswith("##[group]") and line[9:] in known_steps):
            break
        if line != "##[endgroup]":
            section.append(line)
    return (section or []) if failed or not failed_only else []


def _time(value: str | None) -> datetime | None:
    try:
        return datetime.fromisoformat(str(value).replace("Z", "+00:00")) if value else None
    except ValueError:
        return None


def window_section(log: str, started: str | None, completed: str | None) -> list[str]:
    """Lines logged while a workflow step ran, for steps that `scripts/ci.sh` does not name."""
    begin, end = _time(started), _time(completed)
    if begin is None or end is None:
        return []
    lines = []
    for raw in log.splitlines():
        match = _TIMESTAMP.match(raw)
        moment = _time(match.group(1) + "+00:00") if match else None
        if moment and begin <= moment <= end:
            lines.append(strip_line(raw))
    return lines


def compile_errors(lines: list[str]) -> list[dict]:
    """Distinct compiler, restore and MSBuild errors. MSBuild repeats each one in its final summary."""
    errors: dict[tuple, dict] = {}
    for line in lines:
        match = _COMPILE_ERROR.match(line) or _TOOL_ERROR.match(line)
        if not match:
            continue
        fields = match.groupdict()
        key = (fields["path"], fields.get("line"), fields["code"])
        entry = {"path": fields["path"].strip(), "line": fields.get("line"), "code": fields["code"],
                 "message": fields["message"].strip(), "project": fields.get("project")}
        # Keep the variant that names the project; annotations omit it.
        if key not in errors or (entry["project"] and not errors[key]["project"]):
            errors[key] = entry
    return list(errors.values())


def finding_lines(lines: list[str]) -> list[str]:
    """The first failure message of a check: its heading and the list directly under it.

    Checks print advice after the finding (for example every file near its size cap), so the block
    stops at the first line that is not a list item once a list has started.
    """
    failed = [line for line in lines if _UNITTEST.match(line)]
    if failed:
        return failed + [line for line in lines if re.match(r"^\w*(?:Error|Exception): ", line)][:3]
    for index, line in enumerate(lines):
        if not line.strip() or not _FAILURE.search(line) or _BENIGN.search(line):
            continue
        block = [line]
        for following in lines[index + 1:]:
            if not following.strip():
                break
            if _BULLET.match(following):
                block.append(following)
            elif len(block) > 1 or not line.endswith(":"):
                break
            else:
                block.append(following)
        return block
    return []


def diagnose(lines: list[str]) -> dict | None:
    """What a failed step reported: compiler errors, else its finding, else its last lines."""
    errors = compile_errors(lines)
    if errors:
        shown = [f"{e['path']}{'(' + e['line'] + ')' if e['line'] else ''}: error {e['code']}: {e['message']}"
                 for e in errors]
        return {"kind": "compile", "lines": shown, "errors": errors}
    found = finding_lines(lines)
    if found:
        return {"kind": "finding", "lines": found}
    tail = [line for line in lines if line.strip() and not line.startswith("##[")][-MAX_DIAGNOSTIC_LINES:]
    return {"kind": "tail", "lines": tail} if tail else None


def clip(lines: list[str]) -> list[str]:
    shown = [line if len(line) <= MAX_LINE_CHARS else line[:MAX_LINE_CHARS].rstrip() + " ..."
             for line in lines[:MAX_DIAGNOSTIC_LINES]]
    if len(lines) > MAX_DIAGNOSTIC_LINES:
        shown.append(f"... and {len(lines) - MAX_DIAGNOSTIC_LINES} more")
    return shown


# ---------------------------------------------------------------------------
# Comparison with other runs
# ---------------------------------------------------------------------------


def _names_file(line: str) -> bool:
    return bool(re.search(r"[\w-]+\.(?:cs|fs|tsx?|py|json|ya?ml|csproj|fsproj|props|sql|xaml|mjs|sh|md)\b", line))


def _normal(line: str) -> str:
    """Compare findings without counts, which move as other changes land."""
    return re.sub(r"\d+", "#", line).strip()


def compare_test(log: str, test: dict, clean=strip_line) -> str | None:
    """"same" when the log reports this test failing with this message, "different" when only the test
    matches, None when it did not fail there.

    One architecture ratchet fails on two branches for two unrelated files, so the test name alone is
    not enough. A ratchet whose message names no file cannot be matched and counts as different.
    """
    lines = log.splitlines()
    file, title = test.get("file") or "", test.get("title") or ""
    if test["kind"] == "dotnet":
        name = f"{test.get('className')}.{test.get('method')}"
        needle, pattern = name, re.compile(r"\bFailed " + re.escape(name) + r"(?![\w.])")
    else:
        needle, pattern = file, re.compile(r"\bFAIL\b.*" + re.escape(title) + "$")
    if not needle:
        return None
    own = next((_normal(line) for line in str(test.get("message", "")).splitlines() if line.strip()), "")
    own = own.removesuffix(" ...")
    unnamed_ratchet = "ratchet" in f"{file} {test.get('testName', '')}".lower() and not _names_file(own)
    found = None
    for index, line in enumerate(lines):
        if needle not in line or not pattern.search(strip_line(line)):
            continue
        found = "different"
        nearby = (_normal(clean(following)) for following in lines[index + 1:index + 8])
        if own and not unnamed_ratchet and any(own in text for text in nearby):
            return "same"
    return found


def compare_step(own: dict, other: dict | None) -> str | None:
    """Same meaning as compare_test, for what two failed steps printed."""
    if not other or other["kind"] == "compile" and not other["errors"]:
        return None
    if own["kind"] != other["kind"]:
        return "different"
    if own["kind"] == "compile":
        def keys(diagnostic: dict) -> set[tuple]:
            return {(e["path"], e["code"], e["message"]) for e in diagnostic["errors"]}
        return "same" if keys(own) <= keys(other) else "different"
    # Every finding must recur: one shared finding would hide those only this run has.
    named = {_normal(line) for line in own["lines"] if is_specific(line)}
    return "same" if named and named <= {_normal(line) for line in other["lines"]} else "different"


def new_findings(lines: list[str], known: list[str]) -> list[str]:
    """The findings in `lines` that `known` does not have, ignoring counts."""
    seen = {_normal(line) for line in known}
    return [line for line in lines if _normal(line) not in seen]


def is_specific(line: str) -> bool:
    """A finding identifies its cause when it names a file, a test or a list item."""
    return bool(_BULLET.match(line) or _UNITTEST.match(line) or _names_file(line))


def candidate_runs(runs: list[dict], own: dict, limit: int) -> list[dict]:
    """Failed runs to compare: `main` first, then the nearest run of each other branch."""
    moment = _time(own.get("createdAt")) or datetime.now(timezone.utc)
    pool = []
    for run in runs:
        created = _time(run.get("created_at"))
        if run.get("id") == own.get("id") or created is None or abs(created - moment) > COMPARE_WINDOW:
            continue
        if run.get("head_branch") == own.get("headBranch"):
            continue
        pool.append((branch_label(run) != "main", abs(created - moment), run))
    pool.sort(key=lambda item: item[:2])
    chosen: list[dict] = []
    per_branch: dict[str, int] = {}
    for _, _, run in pool:
        branch = branch_label(run)
        if per_branch.get(branch, 0) >= (3 if branch == "main" else 1):
            continue
        per_branch[branch] = per_branch.get(branch, 0) + 1
        chosen.append(run)
        if len(chosen) >= limit:
            break
    return chosen


def verdict(matches: list[dict], main: dict | None, own_branch: str | None, related: int = 0) -> str:
    """Where the same failure was seen; `related` counts runs where only the check matched."""
    if own_branch != "main" and any(match["branch"] == "main" for match in matches):
        newest = max(match["createdAt"] for match in matches if match["branch"] == "main")
        if main and main["conclusion"] == "success" and main["createdAt"] > newest:
            return "main-recovered"
        return "seen-on-main"
    if matches:
        return "seen-on-other-branches"
    return "same-check-other-cause" if related else "only-here"
