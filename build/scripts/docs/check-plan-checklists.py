#!/usr/bin/env python3
"""Check that engineering blueprints include implementation checklists."""

from __future__ import annotations

import re
from pathlib import Path

from common import Finding, build_arg_parser, emit_findings, repo_path, repo_root


def has_checklist(text: str) -> bool:
    """Match task lists and the ordered steps used by accounting blueprints."""
    level = None
    fence = None
    for line in text.splitlines():
        if fence:
            if line.strip().startswith(fence) and not line.strip().strip(fence[0]):
                fence = None
            continue
        opening = re.match(r"^ {0,3}(`{3,}|~{3,})", line)
        if opening:
            fence = opening[1]
            continue
        heading = re.match(r"^(#{1,6})[ \t]+(.+)", line)
        if heading:
            depth = len(heading[1])
            if level is None or depth <= level:
                level = depth if re.search(r"\bchecklist\b", heading[2], re.IGNORECASE) else None
        elif level and re.match(r"\s*(?:[-*+] \[[ xX]\]|\d+\.)\s+\S", line):
            return True
    return False


def validate(root: Path) -> list[Finding]:
    findings: list[Finding] = []
    # The register requires checklists for code-ready designs. Working plans also
    # include inventories and retrospective evidence with no implementation tasks.
    directory = root / "docs/engineering/blueprints"
    designs = sorted(path for path in directory.rglob("*.md") if path.name.lower() != "readme.md")
    if not designs:
        return [Finding("warning", repo_path(directory, root), "no blueprints found to check")]

    for path in designs:
        text = path.read_text(encoding="utf-8")
        if not has_checklist(text):
            findings.append(
                Finding("warning", repo_path(path, root), "expected a checklist heading with tasks or numbered steps")
            )
    return findings


def main() -> int:
    parser = build_arg_parser("Check engineering blueprints for implementation checklists.")
    args = parser.parse_args()
    findings = validate(repo_root(args.root))
    # Advisory by design: warnings document gaps without blocking current migration.
    emit_findings(findings, args.summary, "plan checklist advisory")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
