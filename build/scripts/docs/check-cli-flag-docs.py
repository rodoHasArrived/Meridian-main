#!/usr/bin/env python3
"""Fail when documentation shows a Meridian CLI flag that no source file declares.

Documentation often shows host commands such as::

    dotnet run --project src/Meridian/Meridian.csproj -- --backfill --backfill-symbols AAPL

or, for installed builds, ``Meridian --seed-demo``. When a flag is renamed or removed in
``src/``, those examples keep advertising it. This check collects every ``--flag`` that a
C# source file declares as a string literal and reports documented Meridian invocations that
use any other flag.

A passing check only proves that the flag *name* exists in source. It does not prove the flag
has a handler: ``--recommend-providers``, for example, is parsed but ignored. Keep
behavioural claims in ``docs/reference/cli-reference.md`` checked against the command classes.

The check reads files only and writes nothing. Exit codes: 0 clean, 1 findings, 2 usage error.
"""

from __future__ import annotations

import argparse
import re
import sys
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]

#: Markdown roots scanned by default, relative to the repository root.
DEFAULT_DOC_PATHS: tuple[str, ...] = ("README.md", "docs")

#: Generated, dated-evidence and machine-written trees whose command text is not authored guidance.
EXCLUDED_DOC_PREFIXES: tuple[str, ...] = (
    "docs/generated/",
    "docs/testing/evidence/",
    "docs/status/",
    "docs/reference/source-api/",
)

#: Flags passed to the dotnet driver or to tools invoked beside the host, not to Meridian.
NON_MERIDIAN_FLAGS: frozenset[str] = frozenset({"--help"})

_SOURCE_FLAG = re.compile(r'"(--[a-z][a-z0-9-]*)')
_DOC_FLAG = re.compile(r"(?<![\w-])(--[a-z][a-z0-9-]*)")
# `dotnet run ... --project src/Meridian/Meridian.csproj ... -- <meridian args>`
_DOTNET_HOST = re.compile(r"--project\s+\S*src/Meridian/Meridian\.csproj\b[^\n`]*?\s--\s(?P<args>[^\n`]*)")
# `Meridian --flag ...` or `./Meridian --flag ...` (installed executable)
_INSTALLED_HOST = re.compile(r"(?:^|[\s`(])(?:\./)?Meridian(?:\.exe)?\s+(?P<args>--[^\n`]*)")


@dataclass(frozen=True)
class Finding:
    path: str
    line: int
    flag: str

    def render(self) -> str:
        return f"{self.path}:{self.line}: `{self.flag}` is not declared by any C# source file under src/"


def collect_source_flags(src_root: Path) -> set[str]:
    flags: set[str] = set()
    for path in src_root.rglob("*.cs"):
        if any(part in {"bin", "obj", "node_modules"} for part in path.parts):
            continue
        try:
            text = path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        flags.update(_SOURCE_FLAG.findall(text))
    return flags


def iter_markdown(repo_root: Path, doc_paths: list[str]) -> list[Path]:
    files: list[Path] = []
    for entry in doc_paths:
        target = (repo_root / entry).resolve()
        if target.is_file() and target.suffix == ".md":
            files.append(target)
        elif target.is_dir():
            files.extend(sorted(target.rglob("*.md")))
    result = []
    for path in files:
        rel = path.relative_to(repo_root).as_posix()
        if any(rel.startswith(prefix) for prefix in EXCLUDED_DOC_PREFIXES):
            continue
        result.append(path)
    return result


def documented_flags(line: str) -> list[str]:
    """Return the Meridian flags used by host invocations on one Markdown line."""
    flags: list[str] = []
    for pattern in (_DOTNET_HOST, _INSTALLED_HOST):
        for match in pattern.finditer(line):
            flags.extend(_DOC_FLAG.findall(match.group("args")))
    return flags


def scan(repo_root: Path, doc_paths: list[str], source_flags: set[str]) -> list[Finding]:
    findings: list[Finding] = []
    for path in iter_markdown(repo_root, doc_paths):
        rel = path.relative_to(repo_root).as_posix()
        text = path.read_text(encoding="utf-8", errors="replace")
        for number, line in enumerate(text.splitlines(), start=1):
            for flag in documented_flags(line):
                if flag in NON_MERIDIAN_FLAGS or flag in source_flags:
                    continue
                findings.append(Finding(rel, number, flag))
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
    src_root = root / "src"
    if not src_root.is_dir():
        print(f"error: {src_root} does not exist", file=sys.stderr)
        return 2

    source_flags = collect_source_flags(src_root)
    findings = scan(root, args.paths, source_flags)
    if not args.summary:
        for finding in findings:
            print(finding.render())
    status = "FAIL" if findings else "OK"
    print(f"{status}: {len(findings)} undeclared Meridian CLI flag reference(s); {len(source_flags)} flags declared in src/")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
