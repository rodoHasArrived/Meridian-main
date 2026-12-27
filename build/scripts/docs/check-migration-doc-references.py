#!/usr/bin/env python3
"""Fail when documentation names a ledger migration file that is neither on disk nor reserved.

Blueprints and references name concrete migration files such as
``V_ledger_031__private_capital_commitments.sql``. Ledger ordinals are a shared resource: when
another change ships first, the documented name keeps pointing at an ordinal that now belongs to a
different script. A reader who follows the document then either collides with that script or
looks for a file that never existed.

Each ``V_<set>_NNN__<slug>.sql`` name in authored Markdown must be one of:

* a migration file that exists under ``src/`` or ``database/``; or
* a pending claim in ``database/migration-reservations.json``.

A line that deliberately records a name that never shipped (for example, a dated design note)
can carry ``<!-- migration-ref: historical -->`` to be skipped. Prefer a placeholder such as
``V_ledger_<next>__slug.sql`` in new designs; ``python build/scripts/schema-control.py
new-migration`` assigns the real ordinal.

The check reads files only and writes nothing. Exit codes: 0 clean, 1 findings, 2 usage error.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]

DEFAULT_DOC_PATHS: tuple[str, ...] = ("README.md", "docs", "src")

#: Generated and dated-evidence trees whose text is not authored guidance.
EXCLUDED_DOC_PREFIXES: tuple[str, ...] = (
    "docs/generated/",
    "docs/status/",
    "docs/testing/evidence/",
    "docs/reference/source-api/",
)

HISTORICAL_MARKER = "migration-ref: historical"

REGISTER_PATH = "database/migration-reservations.json"

_MIGRATION_NAME = re.compile(r"(?<![\w])(V_[a-z][a-z0-9_]*?_(\d{3})__[a-z0-9_]+\.sql)")


@dataclass(frozen=True)
class Finding:
    path: str
    line: int
    name: str
    occupant: str | None

    def render(self) -> str:
        if self.occupant:
            detail = f"ordinal is taken by `{self.occupant}`"
        else:
            detail = "no such file exists"
        return (
            f"{self.path}:{self.line}: `{self.name}` is not on disk or reserved ({detail}); "
            "reserve it in database/migration-reservations.json, use a placeholder such as "
            "V_ledger_<next>__slug.sql, or mark a historical record with "
            f"<!-- {HISTORICAL_MARKER} -->"
        )


def _skip(parts: tuple[str, ...]) -> bool:
    return any(part in {"bin", "obj", "node_modules", ".git"} for part in parts)


def collect_migration_files(repo_root: Path) -> set[str]:
    names: set[str] = set()
    for base in ("src", "database"):
        root = repo_root / base
        if not root.is_dir():
            continue
        for path in root.rglob("*.sql"):
            if not _skip(path.relative_to(repo_root).parts):
                names.add(path.name)
    return names


def collect_reserved_names(repo_root: Path) -> set[str]:
    register = repo_root / REGISTER_PATH
    if not register.is_file():
        return set()
    data = json.loads(register.read_text(encoding="utf-8"))
    names: set[str] = set()
    for migration_set in data.get("migration_sets", []):
        template = migration_set.get("filename_template")
        if not template:
            continue
        for reservation in migration_set.get("reservations", []):
            names.add(template.format(ordinal=int(reservation["ordinal"]), slug=reservation["slug"]))
    return names


def iter_markdown(repo_root: Path, doc_paths: list[str]) -> list[Path]:
    files: list[Path] = []
    for entry in doc_paths:
        target = (repo_root / entry).resolve()
        if target.is_file() and target.suffix == ".md":
            files.append(target)
        elif target.is_dir():
            files.extend(sorted(target.rglob("*.md")))
    result: list[Path] = []
    for path in files:
        rel = path.relative_to(repo_root)
        if _skip(rel.parts) or any(rel.as_posix().startswith(prefix) for prefix in EXCLUDED_DOC_PREFIXES):
            continue
        result.append(path)
    return result


def _occupants(on_disk: set[str]) -> dict[tuple[str, str], list[str]]:
    by_ordinal: dict[tuple[str, str], list[str]] = {}
    for name in on_disk:
        match = _MIGRATION_NAME.fullmatch(name)
        if match:
            prefix = name[: match.start(2)]
            by_ordinal.setdefault((prefix, match.group(2)), []).append(name)
    return by_ordinal


def scan(repo_root: Path, doc_paths: list[str]) -> list[Finding]:
    on_disk = collect_migration_files(repo_root)
    known = on_disk | collect_reserved_names(repo_root)
    occupants = _occupants(on_disk)
    findings: list[Finding] = []
    for path in iter_markdown(repo_root, doc_paths):
        rel = path.relative_to(repo_root).as_posix()
        text = path.read_text(encoding="utf-8", errors="replace")
        for number, line in enumerate(text.splitlines(), start=1):
            if HISTORICAL_MARKER in line:
                continue
            for match in _MIGRATION_NAME.finditer(line):
                name = match.group(1)
                if name in known:
                    continue
                prefix = name[: match.start(2) - match.start(1)]
                taken = sorted(occupants.get((prefix, match.group(2)), []))
                findings.append(Finding(rel, number, name, taken[0] if taken else None))
    return findings


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root.")
    parser.add_argument(
        "paths",
        nargs="*",
        default=list(DEFAULT_DOC_PATHS),
        help="Markdown files or directories to scan, relative to the root.",
    )
    parser.add_argument("--summary", action="store_true", help="Print only the summary line.")
    args = parser.parse_args(argv)

    root = args.root.resolve()
    if not (root / "src").is_dir():
        print(f"error: {root / 'src'} does not exist", file=sys.stderr)
        return 2

    findings = scan(root, args.paths)
    if not args.summary:
        for finding in findings:
            print(finding.render())
    status = "FAIL" if findings else "OK"
    print(f"{status}: {len(findings)} documented migration name(s) neither on disk nor reserved")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
