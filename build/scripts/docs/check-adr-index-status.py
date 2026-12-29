#!/usr/bin/env python3
"""Fail when the ADR index disagrees with the ADR records it lists.

The index at ``docs/adr/README.md`` is what most readers consult, so a status that
drifts there misleads readers even when the record itself is accurate. This check is
deliberately narrow and deterministic. For every ``docs/adr/NNN-*.md`` record it requires:

1. the index links the record exactly once;
2. the index status cell starts with the same decision word as the record's
   ``**Status:**`` line (Accepted, Proposed, Superseded, Deprecated or Rejected); and
3. when the record's status line names something pending (for example "pending human
   review" on an amendment), the index cell carries the same "pending ..." phrase.

It does not judge whether a decision is implemented. ADR status records decision
approval, not implementation completeness.
"""
from __future__ import annotations

import argparse
import re
import sys
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
DECISION_WORDS = ("accepted", "proposed", "superseded", "deprecated", "rejected")
RECORD_NAME = re.compile(r"^\d{3}-[a-z0-9-]+\.md$")
STATUS_LINE = re.compile(r"^\*\*Status:\*\*\s*(?P<status>.+?)\s*$", re.MULTILINE)
INDEX_ROW = re.compile(r"^\|\s*\[[^\]]+\]\((?P<target>\d{3}-[a-z0-9-]+\.md)\)\s*\|\s*(?P<status>[^|]*?)\s*\|\s*$")


@dataclass(frozen=True)
class Finding:
    record: str
    message: str


def decision_word(status: str) -> str | None:
    match = re.match(r"[\s*_`(]*([A-Za-z]+)", status)
    if not match:
        return None
    word = match.group(1).lower()
    return word if word in DECISION_WORDS else None


def pending_phrases(status: str) -> list[str]:
    """Return each "pending <word> <word>" phrase, lower-cased, e.g. "pending human review"."""
    return [m.group(0).lower() for m in re.finditer(r"pending(?:\s+[A-Za-z-]+){1,2}", status, re.IGNORECASE)]


def record_status(path: Path) -> str | None:
    match = STATUS_LINE.search(path.read_text(encoding="utf-8"))
    return match.group("status") if match else None


def index_rows(index_text: str) -> dict[str, list[str]]:
    rows: dict[str, list[str]] = {}
    for line in index_text.splitlines():
        match = INDEX_ROW.match(line.strip())
        if match:
            rows.setdefault(match.group("target"), []).append(match.group("status"))
    return rows


def check(adr_dir: Path) -> list[Finding]:
    index_path = adr_dir / "README.md"
    if not index_path.is_file():
        return [Finding("README.md", "ADR index not found")]
    rows = index_rows(index_path.read_text(encoding="utf-8"))
    findings: list[Finding] = []
    records = sorted(p for p in adr_dir.iterdir() if p.is_file() and RECORD_NAME.match(p.name))
    for path in records:
        name = path.name
        status = record_status(path)
        if status is None:
            findings.append(Finding(name, "record has no '**Status:**' line"))
            continue
        cells = rows.get(name, [])
        if not cells:
            findings.append(Finding(name, "record is not listed in the index"))
            continue
        if len(cells) > 1:
            findings.append(Finding(name, f"record is listed {len(cells)} times in the index"))
            continue
        cell = cells[0]
        expected = decision_word(status)
        actual = decision_word(cell)
        if expected is None:
            findings.append(Finding(name, f"record status does not start with a decision word: {status!r}"))
        elif actual != expected:
            findings.append(
                Finding(name, f"index says {actual or cell!r} but the record says {expected!r} ({status!r})")
            )
        for phrase in pending_phrases(status):
            if phrase not in cell.lower():
                findings.append(
                    Finding(name, f"index omits the record's {phrase!r} qualifier ({status!r})")
                )
    record_names = {p.name for p in records}
    for target in sorted(set(rows) - record_names):
        findings.append(Finding(target, "index links a record that does not exist"))
    return findings


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--adr-dir", type=Path, default=REPO_ROOT / "docs" / "adr")
    parser.add_argument("--summary", action="store_true", help="Print a one-line summary on success.")
    args = parser.parse_args(argv)
    findings = check(args.adr_dir)
    if findings:
        print("ADR index status drift:", file=sys.stderr)
        for finding in findings:
            print(f"  - {finding.record}: {finding.message}", file=sys.stderr)
        return 1
    if args.summary:
        print("ADR index status check passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
