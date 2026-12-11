#!/usr/bin/env python3
"""Validate brainstorm output structure, not idea quality or factual evidence."""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

SAMPLES = {
    "receipt-table": """**Skill Selection**
- Skill: `meridian-brainstorm`
- Mode: `quick wins`
- Reason: operator trust ideation
- Required Opening: compact triage table first

## Ideas at a Glance
| # | Idea | Effort | Audience | Impact | Depends On |
| --- | --- | --- | --- | --- | --- |
| 1 | Exception close cockpit | M | Financial operations | High | Shared explorers |

## Idea 1
Tie retained evidence, reconciliation status, and close blockers into one operator queue.

## Synthesis
Start with the shared explorer-backed queue before larger workflow automation.
""",
}
SAMPLES["narrative-before-triage"] = SAMPLES["receipt-table"].replace(
    "## Ideas at a Glance",
    "## Detailed Ideas\nA narrative comes before the requested triage.\n\n## Ideas at a Glance",
)
SAMPLES["header-with-no-data"] = SAMPLES["receipt-table"].split("| --- |", 1)[0]
SAMPLES["empty-triage"] = SAMPLES["receipt-table"].replace(
    "| 1 | Exception close cockpit | M | Financial operations | High | Shared explorers |\n", ""
)

RECEIPT_RE = re.compile(
    r"^\*\*Skill Selection\*\*\s*\n"
    r"- Skill:\s*`?meridian-brainstorm`?\s*\n"
    r"- Mode:\s*`?([^`\n]+)`?\s*\n"
    r"- Reason:\s*([^\n]+)\n"
    r"- Required Opening:\s*([^\n]+)",
    re.MULTILINE,
)
TABLE_HEADER = "| # | Idea | Effort | Audience | Impact | Depends On |"
TABLE_COLUMNS = ["#", "Idea", "Effort", "Audience", "Impact", "Depends On"]
FENCE_RE = re.compile(r"^ {0,3}(`{3,}|~{3,})")
SEPARATOR_RE = re.compile(r":?-{3,}:?")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--file", type=Path, help="Markdown response to inspect.")
    source.add_argument("--text", help="Markdown response text to inspect.")
    source.add_argument("--sample", choices=sorted(SAMPLES), help="Built-in deterministic sample.")
    parser.add_argument("--summary", action="store_true", help="Print a compact human summary.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON.")
    return parser.parse_args()


def load_text(args: argparse.Namespace) -> str:
    if args.file is not None:
        return args.file.read_text(encoding="utf-8")
    if args.text is not None:
        return args.text
    return SAMPLES[args.sample]


def prose_lines(text: str) -> list[str]:
    """Mask fenced examples without hiding substantive content from ordering checks."""
    lines: list[str] = []
    fence = ""
    for line in text.lstrip("\ufeff").splitlines():
        marker = FENCE_RE.match(line)
        if fence:
            if (
                marker
                and marker.group(1)[0] == fence[0]
                and len(marker.group(1)) >= len(fence)
                and not line[marker.end():].strip(" \t")
            ):
                fence = ""
            lines.append("[fenced code]")
        elif marker and (marker.group(1)[0] != "`" or "`" not in line[marker.end():]):
            fence = marker.group(1)
            lines.append("[fenced code]")
        else:
            lines.append(line)
    return lines


def table_cells(line: str) -> list[str]:
    if not line.strip().startswith("|") or not line.strip().endswith("|"):
        return []
    return [cell.strip() for cell in re.split(r"(?<!\\)\|", line.strip()[1:-1])]


def validate(text: str) -> dict[str, object]:
    failures: list[str] = []
    lines = prose_lines(text)
    prose = "\n".join(lines)
    receipt_matches = list(RECEIPT_RE.finditer(prose))
    table_lines = [index for index, line in enumerate(lines) if table_cells(line) == TABLE_COLUMNS]
    heading_lines = [index for index, line in enumerate(lines) if line.strip() == "## Ideas at a Glance"]
    table_line = table_lines[0] if table_lines else -1
    heading_line = heading_lines[0] if heading_lines else -1
    idea_rows = 0

    if not receipt_matches:
        failures.append("missing meridian-brainstorm Skill Selection receipt")
    if len(receipt_matches) > 1:
        failures.append("multiple skill selection receipts")
    if heading_line < 0:
        failures.append("missing Ideas at a Glance heading")
    if table_line < 0:
        failures.append("missing compact idea triage table header")

    mode = ""
    if receipt_matches:
        first = receipt_matches[0]
        mode = first.group(1).strip()
        required_shape = first.group(3).strip().lower()
        if first.start() > 0 and prose[: first.start()].strip():
            failures.append("receipt is not the first substantive output")
        if not mode or "<" in mode or mode.lower() in {"n/a", "unknown"}:
            failures.append("receipt mode is not concrete")
        if "triage table" not in required_shape and "summary table" not in required_shape:
            failures.append("receipt does not name the compact table opening shape")
        if heading_line >= 0:
            heading_index = sum(len(line) + 1 for line in lines[:heading_line])
            if heading_index < first.end() or prose[first.end():heading_index].strip():
                failures.append("Ideas at a Glance must immediately follow the receipt")

    if table_line >= 0:
        if heading_line >= 0 and (
            table_line <= heading_line or any(line.strip() for line in lines[heading_line + 1:table_line])
        ):
            failures.append("triage table must immediately follow Ideas at a Glance")
        separator = table_cells(lines[table_line + 1]) if table_line + 1 < len(lines) else []
        if len(separator) != len(TABLE_COLUMNS) or not all(SEPARATOR_RE.fullmatch(cell) for cell in separator):
            failures.append("triage table needs a valid six-column separator row")
        else:
            for line in lines[table_line + 2:]:
                cells = table_cells(line)
                if not cells:
                    break
                if len(cells) != len(TABLE_COLUMNS) or not all(cells):
                    failures.append("triage idea rows need six nonempty cells")
                else:
                    idea_rows += 1
        if idea_rows == 0:
            failures.append("triage table needs at least one populated idea row")

    status = "pass" if not failures else "fail"
    return {
        "status": status,
        "evidence_scope": "output-shape-only",
        "failures": failures,
        "summary": {
            "skill": "meridian-brainstorm",
            "mode": mode,
            "receipt_count": len(receipt_matches),
            "table_count": len(table_lines),
            "ideas_heading_count": len(heading_lines),
            "idea_row_count": idea_rows,
        },
    }


def main() -> int:
    args = parse_args()
    payload = validate(load_text(args))

    if args.json:
        print(json.dumps(payload, indent=2))
    else:
        print(
            "brainstorm_output_check "
            f"status={payload['status']} "
            f"receipts={payload['summary']['receipt_count']} "
            f"tables={payload['summary']['table_count']}"
        )
        if args.summary:
            for failure in payload["failures"]:
                print(f"- {failure}")

    return 0 if payload["status"] == "pass" else 1


if __name__ == "__main__":
    raise SystemExit(main())
