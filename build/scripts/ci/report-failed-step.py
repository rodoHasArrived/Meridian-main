#!/usr/bin/env python3
"""Name what a failed `scripts/ci.sh` step reported, on the checks page and in the lane summary.

A lane that stops at a ratchet, governance check, formatter or build break used to leave one
annotation, "Process completed with exit code 1"; the finding was only in the raw job log.
`scripts/ci.sh` keeps the output of the step it is running (in GitHub Actions only) and calls
this script when that step fails. Vitest's "FAIL <file> > <test>" lines come first, each followed
by the changed lines of its "- Expected / + Received" diff while room remains (a ratchet's message
says only "expected [ …(2) ] to deeply equal []"; the diff names the files); otherwise the
finding is chosen by `ci_triage.diagnose`, the same rules `buildctl ci-failures` applies to
downloaded job logs: compiler errors, else the check's first finding block (with the file-naming
lines just above a one-line verdict), else its last lines. A test's own console output is ignored.
Credential-shaped text is redacted with `ci_failures.redact`.

This is a diagnostic only. It always exits 0, so it can never change a lane's verdict.
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO_ROOT / "build/python/cli"))
sys.path.insert(0, str(Path(__file__).resolve().parent))

import ci_failures  # noqa: E402
import ci_triage  # noqa: E402
from test_evidence import _escape  # noqa: E402

# Only the end of a long step can matter here: failures are reported last, and the reader of a
# very large log (a full test roster) must not slow the lane's exit.
MAX_LOG_BYTES = 2_000_000
# A check that ends with a one-line verdict ("status: failed") usually lists the offending
# files just above it; up to this many of those lines are shown with the verdict.
MAX_CONTEXT_LINES = 5
# Vitest names each failed test as "FAIL <file> > <suite> > <test>"; that beats any other line.
_VITEST_FAIL = re.compile(r"^\s*FAIL\s+\S+\.(?:test|spec)\.[cm]?[jt]sx?\b")
# A test's own console output ("stderr | <file> > <test>") is not a finding, whatever it says.
_TEST_CONSOLE = re.compile(r"^\s*(?:stdout|stderr) \| ")
# Vitest prints "- Expected" then "+ Received" above a failed assertion's diff.
_DIFF_HEADER = ("- Expected", "+ Received")
# A diff line that carries only brackets, braces or punctuation says nothing on its own.
_DIFF_LINE = re.compile(r"^[+-] ")
_DIFF_PUNCTUATION = re.compile(r"^[+-]\s*(?:Array|Object)?\s*[\[\]{}(),;]*\s*$")
_NAMES_FILE = re.compile(r"[\w./-]+\.(?:cs|fs|tsx?|mjs|py|json|ya?ml|csproj|fsproj|props|targets|sql|xaml|sh|ps1|md|txt|toml)\b")


def read_lines(path: Path) -> list[str]:
    try:
        with path.open("rb") as handle:
            handle.seek(0, 2)
            size = handle.tell()
            handle.seek(max(size - MAX_LOG_BYTES, 0))
            text = handle.read().decode("utf-8", errors="replace")
    except OSError:
        return []
    return read_lines_from_text(text)


def read_lines_from_text(text: str) -> list[str]:
    lines = [ci_triage.strip_line(line) for line in text.splitlines()]
    # Workflow commands the step printed are not findings, and must not be repeated as commands.
    return [line for line in lines if not line.startswith("::") and not _TEST_CONSOLE.match(line)]


def file_context(lines: list[str], found: list[str]) -> list[str]:
    """Contiguous lines naming a file directly above a one-line finding that names none."""
    if len(found) != 1 or found[0] not in lines or _NAMES_FILE.search(found[0]):
        return []
    context: list[str] = []
    for line in reversed(lines[:lines.index(found[0])]):
        if not line.strip():
            continue
        # "> command" is npm echoing the script it runs, not a finding.
        if line.startswith(">") or not _NAMES_FILE.search(line) or len(context) == MAX_CONTEXT_LINES:
            break
        context.insert(0, line)
    return context


def assertion_diff(lines: list[str], start: int) -> list[str]:
    """The changed lines of the diff printed for the failed test whose FAIL line is at `start`."""
    end = next((i for i in range(start + 1, len(lines)) if _VITEST_FAIL.match(lines[i])), len(lines))
    block = lines[start + 1:end]
    for i in range(len(block) - 1):
        if (block[i].strip(), block[i + 1].strip()) == _DIFF_HEADER:
            changed: list[str] = []
            started = False
            for line in block[i + 2:]:
                if not line.strip():
                    if started:
                        break
                    continue
                # Unchanged lines are indented two spaces; anything else ends the diff.
                if not _DIFF_LINE.match(line) and not line.startswith("  "):
                    break
                started = True
                if _DIFF_LINE.match(line) and not _DIFF_PUNCTUATION.match(line):
                    changed.append("  " + line)
            return changed
    return []


def failed_test_lines(lines: list[str]) -> list[str]:
    """Each failed test once, then as many of its diff lines as fit after every test name."""
    first: dict[str, int] = {}
    for index, line in enumerate(lines):
        if _VITEST_FAIL.match(line):
            first.setdefault(line.strip(), index)
    room = max(ci_triage.MAX_DIAGNOSTIC_LINES - len(first), 0)
    shown: list[str] = []
    for test, index in first.items():
        diff = assertion_diff(lines, index)[:room]
        room -= len(diff)
        shown += [test, *diff]
    return shown


def finding(lines: list[str]) -> tuple[str, list[str]]:
    failed_tests = failed_test_lines(lines)
    if failed_tests:
        return "tests", [ci_failures.redact(line) for line in ci_triage.clip(failed_tests)]
    diagnosis = ci_triage.diagnose(lines)
    if not diagnosis:
        return "empty", ["The step printed nothing before it failed; see the job log."]
    shown = diagnosis["lines"]
    if diagnosis["kind"] == "finding":
        shown = file_context(lines, shown) + shown
    return diagnosis["kind"], [ci_failures.redact(line) for line in ci_triage.clip(shown)]


def annotation(lane: str, step: str, exit_code: int, lines: list[str]) -> str:
    title = _escape(f"{lane}: {step} failed (exit {exit_code})", prop=True)
    return f"::error title={title}::{_escape(chr(10).join(lines))}"


def markdown(step: str, exit_code: int, lines: list[str]) -> str:
    body = "\n".join(lines).replace("```", "'''")
    return (f"#### What the failed step reported\n\n`{step}` exited {exit_code}. "
            f"First finding, from its own output:\n\n```text\n{body}\n```\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--lane", required=True)
    parser.add_argument("--step", required=True)
    parser.add_argument("--exit-code", type=int, required=True)
    parser.add_argument("--log", required=True, help="The failed step's captured output.")
    parser.add_argument("--report", help="Markdown file the lane summary includes.")
    parser.add_argument("--annotate", action="store_true", help="Print a GitHub ::error annotation.")
    args = parser.parse_args(argv)
    try:
        _, lines = finding(read_lines(Path(args.log)))
        if args.annotate:
            print(annotation(args.lane, args.step, args.exit_code, lines), flush=True)
        if args.report:
            report = Path(args.report)
            report.parent.mkdir(parents=True, exist_ok=True)
            report.write_text(markdown(args.step, args.exit_code, lines), encoding="utf-8")
    except Exception as exc:  # noqa: BLE001 - a diagnostic must never fail the lane
        print(f"report-failed-step: could not describe the failure ({type(exc).__name__}: {exc})",
              file=sys.stderr)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
