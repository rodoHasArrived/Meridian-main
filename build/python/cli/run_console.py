"""Bounded console output for `buildctl build` and `buildctl test`; the full output goes to a log.

A first focused test run compiles about two dozen projects and prints thousands of lines, most of them file
copies and warnings that were there before. A compiler error or a failed test is somewhere in between.
This module runs one dotnet step with its output sent to a file and shows only what needs action:
distinct compiler errors, warnings in files this checkout changed, failed tests, and a progress line
now and then. An explicit `--verbosity` bypasses it and streams dotnet's output unchanged.

The child writes straight to the log file and this process reads the file as it grows. With a pipe, a
compiler server or build node that outlives dotnet would keep the pipe open and hang the caller.
"""
from __future__ import annotations

import errno
import os
import re
import subprocess
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path

LOG_ROOT = Path(".ai/build-logs")
RETAINED_LOGS = 60  # three steps per test run
POLL_SECONDS = 0.1
PROGRESS_SECONDS = 20.0
MAX_ERRORS = 20
MAX_WARNINGS = 10
MAX_FAILED_TESTS = 20
MESSAGE_LINES = 24
TAIL_LINES = 20

_BUILT = re.compile(r"^\s*(\S+) -> \S.*\.(?:dll|exe)\s*$")
# MSBuild's one message format: "origin(line,column): [category] error|warning [code]: text [project]".
# The origin is a file or a tool such as CSC, and the code is optional.
_DIAGNOSTIC = re.compile(
    r"^\s*(?:\d+>)?(?P<path>\S.*?)(?:\((?P<line>\d+)(?:,\d+)*\))?\s?: (?:[\w-]+ )?(?P<kind>error|warning)"
    r"(?: (?P<code>[A-Za-z]+\d+))?\s?: (?P<message>.*?)(?: \[[^\]]+proj(?:::[^\]]*)?\])?$")
_COUNTED = re.compile(r"^\s*(\d+) Error\(s\)\s*$")
MAX_ABORT_LINES = 5
_ABORTED = re.compile(r"Test Run Aborted|test host process crashed|Testhost process .*exited", re.I)


class ClosedPipeTolerantStream:
    """Output stream for `buildctl ... | head`: once the reader is gone, output is discarded.

    Without this a read-only command ends in a traceback, and `test` would record the run as failed
    because its reader stopped listening. The command still finishes and returns its own exit code.
    """

    def __init__(self, stream):
        self._stream = stream

    def __getattr__(self, name):
        return getattr(self._stream, name)

    def _guard(self, action, *arguments):
        try:
            return action(*arguments)
        except OSError as exc:
            # Windows reports a closed pipe as EINVAL.
            if not isinstance(exc, BrokenPipeError) and not (os.name == "nt" and exc.errno == errno.EINVAL):
                raise
            null = os.open(os.devnull, os.O_WRONLY)
            os.dup2(null, self._stream.fileno())
            os.close(null)
            return None

    def write(self, text):
        self._guard(self._stream.write, text)
        return len(text)

    def flush(self):
        self._guard(self._stream.flush)


@dataclass
class StepResult:
    exit_code: int
    log: Path
    seconds: float
    projects: int = 0
    errors: list[str] = field(default_factory=list)
    warnings: int = 0
    changed_warnings: list[str] = field(default_factory=list)
    counted: int = 0  # errors in dotnet's own total
    recognised: int = 0  # the same, as far as this module matched them
    aborted: list[str] = field(default_factory=list)


def _relative(path: str, root: Path) -> str:
    value, prefix = path.strip().replace("\\", "/"), root.as_posix().rstrip("/") + "/"
    same = value.lower().startswith(prefix.lower()) if os.name == "nt" else value.startswith(prefix)
    return value[len(prefix):] if same else value


def changed_paths(root: Path) -> set[str]:
    """Files changed in the working tree or since the merge base with origin/main; empty when unknown."""
    def git(*arguments: str) -> list[str] | None:
        try:
            result = subprocess.run(["git", *arguments], cwd=root, capture_output=True, check=False,
                                    env=dict(os.environ, GIT_OPTIONAL_LOCKS="0"))
        except OSError:
            return None
        return result.stdout.decode("utf-8", "replace").split("\0") if result.returncode == 0 else None

    base = git("merge-base", "HEAD", "origin/main")
    start = base[0].strip() if base else "HEAD"
    found = (git("diff", "--name-only", "-z", start) or []) + (git("ls-files", "--others", "--exclude-standard", "-z") or [])
    return {path for path in found if path}


def prepare_log(root: Path, run_id: str, step: str) -> Path:
    """Path for a step's log; removes this module's oldest logs beyond the retained count."""
    directory = root / LOG_ROOT
    directory.mkdir(parents=True, exist_ok=True)
    if directory.resolve() == root.resolve() / LOG_ROOT:  # never prune through a symbolic link
        logs = sorted((path for path in directory.glob("*.log") if path.is_file() and not path.is_symlink()),
                      key=lambda path: path.stat().st_mtime, reverse=True)
        for path in logs[RETAINED_LOGS - 1:]:
            path.unlink(missing_ok=True)
    return directory / f"{run_id}.{step}.log"


def _stop(process: subprocess.Popen) -> None:
    """Let an interrupted dotnet finish its own Ctrl+C handling, then end it."""
    for action in (lambda: None, process.terminate, process.kill):
        action()
        try:
            process.wait(timeout=5)
            return
        except subprocess.TimeoutExpired:
            continue


def run_step(name: str, command: list[str], root: Path, log: Path, *, changed: set[str] | None = None) -> StepResult:
    """Run one dotnet command with its output in `log`, printing errors as they appear."""
    from ci_failures import redact
    from ci_triage import printable
    changed = changed or set()
    result = StepResult(0, log, 0.0)
    seen: set[tuple] = set()
    seen_lines: set[str] = set()
    projects: list[str] = []
    started = last_output = time.monotonic()

    def say(text: str) -> None:
        nonlocal last_output
        print(text, flush=True)
        last_output = time.monotonic()

    def handle(line: str) -> None:
        line = printable(line.rstrip())
        if built := _BUILT.match(line):
            if built.group(1) not in projects:
                projects.append(built.group(1))
        elif name == "test":
            # Tests print their own text, which can look like a compiler message. Failures come from the TRX.
            if _ABORTED.search(line) and len(result.aborted) < MAX_ABORT_LINES:
                result.aborted.append(redact(line.strip()))
        elif match := _DIAGNOSTIC.match(line):
            handle_diagnostic(match, line)
        elif match := _COUNTED.match(line):
            result.counted += int(match.group(1))

    def handle_diagnostic(match: re.Match, line: str) -> None:
        error, code = match["kind"] == "error", match["code"]
        if error and line.strip() not in seen_lines:
            seen_lines.add(line.strip())
            result.recognised += 1
        # MSB4181 only says that a task which already reported its error failed.
        path = _relative(match["path"], root)
        key = (match["kind"], path, match["line"], code, match["message"])
        if key in seen or code == "MSB4181":
            return
        seen.add(key)
        if not error:
            result.warnings += 1
            if path not in changed:
                return
        text = redact(f"{path}{'(' + match['line'] + ')' if match['line'] else ''}: "
                      f"{match['kind']}{' ' + code if code else ''}: {match['message']}")
        if not error:
            result.changed_warnings.append(text)
            return
        result.errors.append(text)
        if len(result.errors) <= MAX_ERRORS:
            say(f"  {text}")

    print(f"{name}: running (full output: {_relative(str(log), root)})", flush=True)
    with log.open("wb") as sink:
        process = subprocess.Popen(command, cwd=root, stdout=sink, stderr=subprocess.STDOUT)
    try:
        with log.open("r", encoding="utf-8", errors="replace") as reader:
            pending = ""
            while True:
                ended = process.poll() is not None  # read once more after the end
                while chunk := reader.readline():
                    pending += chunk
                    if pending.endswith("\n"):
                        handle(pending)
                        pending = ""
                if ended:
                    break
                if time.monotonic() - last_output >= PROGRESS_SECONDS:
                    detail = f"{len(projects)} project(s) built, latest {projects[-1]}" if projects else "working"
                    say(f"  ... {time.monotonic() - started:.0f} s: {detail}")
                time.sleep(POLL_SECONDS)
            if pending:
                handle(pending)
    except BaseException:
        _stop(process)
        raise
    result.exit_code = process.returncode
    result.seconds = time.monotonic() - started
    result.projects = len(projects)
    return result


def tail(log: Path, count: int = TAIL_LINES) -> list[str]:
    """The last non-empty lines of a log, with credentials removed."""
    from ci_failures import redact
    with log.open("rb") as handle:
        handle.seek(0, os.SEEK_END)
        handle.seek(max(0, handle.tell() - 64 * 1024))
        lines = [line.rstrip() for line in handle.read().decode("utf-8", "replace").splitlines() if line.strip()]
    return redact("\n".join(lines[-count:])).splitlines()


def render_build_step(name: str, result: StepResult) -> list[str]:
    """Summary of a restore or build step. Errors were printed while the step ran."""
    lines = []
    if len(result.errors) > MAX_ERRORS:
        lines.append(f"  ... {len(result.errors) - MAX_ERRORS} more error(s) in the log")
    if result.exit_code != 0 and result.errors and result.counted > result.recognised:
        lines.append(f"  dotnet counted {result.counted} error(s), of which {result.recognised} recognised here; the log has the rest")
    if result.changed_warnings:
        lines.append(f"  {len(result.changed_warnings)} warning(s) in files changed here:")
        lines += [f"  {text}" for text in result.changed_warnings[:MAX_WARNINGS]]
        if len(result.changed_warnings) > MAX_WARNINGS:
            lines.append(f"  ... {len(result.changed_warnings) - MAX_WARNINGS} more in the log")
    if result.exit_code != 0 and not result.errors:
        lines.append("  No compiler error was recognised. Last lines:")
        lines += [f"  | {line}" for line in tail(result.log)]
    counts = []
    if result.projects:
        counts.append(f"{result.projects} project(s)")
    if result.errors:
        counts.append(f"{len(result.errors)} error(s)")
    elsewhere = result.warnings - len(result.changed_warnings)
    if elsewhere:
        counts.append(f"{elsewhere} warning(s) in unchanged files")
    outcome = "ok" if result.exit_code == 0 else f"FAILED (exit {result.exit_code})"
    lines.append(f"{name}: {outcome} in {result.seconds:.1f} s" + (f" - {', '.join(counts)}" if counts else ""))
    return lines


def render_test_step(result: StepResult, results_directory: Path, root: Path) -> list[str]:
    """Failed tests from the TRX files, or the end of the log when the run failed without one."""
    from ci_failures import CiFailuresError, parse_trx
    failures, unreadable = [], []
    for path in sorted(results_directory.rglob("*.trx")):
        try:
            # Stack traces hold absolute local paths; the parser recognises repository-relative ones.
            data = path.read_bytes().replace(f"{root}{os.sep}".encode(), b"")
            failures += parse_trx(data, path.name, max_lines=MESSAGE_LINES)
        except (CiFailuresError, OSError) as exc:
            unreadable.append(f"  {exc}")
    # Two TRX loggers in one run report each failure twice.
    distinct = list({(item["project"], item["testName"], item["message"]): item for item in failures}.values())
    lines = list(unreadable)
    for item in distinct[:MAX_FAILED_TESTS]:
        name = item["testName"]
        if item["className"] and not name.startswith(item["className"]):
            name = f"{item['className']}: {name}"
        lines.append(f"  FAILED {name}")
        if item["location"]:
            lines.append(f"    at: {item['location']}")
        lines += [f"    | {line}" for line in item["message"].splitlines()]
    if len(distinct) > MAX_FAILED_TESTS:
        lines.append(f"  ... {len(distinct) - MAX_FAILED_TESTS} more failed test(s) in the log")
    if result.exit_code != 0:
        if result.aborted:
            lines.append("  A test host stopped before finishing, so its results are incomplete:")
            lines += [f"  | {line}" for line in result.aborted]
        if result.aborted or not distinct:
            lines.append("  Last lines:")
            lines += [f"  | {line}" for line in tail(result.log)]
    # Not "ok": dotnet also exits 0 when no test ran, and the caller reports the totals next.
    outcome = "finished" if result.exit_code == 0 else f"FAILED (exit {result.exit_code})"
    lines.append(f"test: {outcome} in {result.seconds:.1f} s")
    return lines


def tolerate_closed_pipe() -> None:
    """Prepare the process's output for a reader that leaves early and a console that lacks a character."""
    for stream in (sys.stdout, sys.stderr):
        # A Windows console on code page 1252 cannot print an arrow quoted in a compiler error; without
        # this the UnicodeEncodeError is shown instead of the error.
        stream.reconfigure(errors="replace")
    sys.stdout = ClosedPipeTolerantStream(sys.stdout)
