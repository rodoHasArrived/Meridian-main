#!/usr/bin/env python3
"""Check that the module map's layer table names every source project.

``docs/architecture/module-map.md`` is hand-maintained. Its layer table ("| Layer | Projects |
Rule |") tells readers which layer owns each project, and the architecture dependency guards cite
it. A new project that is missing from the table has no documented owner or dependency rule. This
check keeps that table honest without generating its prose:

* every directory directly under ``src/`` that contains a ``.csproj`` or ``.fsproj`` file is named
  by a backticked ``src/<Project>`` entry in the table, either exactly or by a trailing-``*``
  pattern such as ``src/Meridian.Execution*``;
* every exact ``src/...`` entry in the table names a path that exists, and every pattern matches
  at least one project directory.

It reads files only and exits non-zero on drift. It does not judge whether a layer rule is right.
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

MODULE_MAP_PATH = Path("docs/architecture/module-map.md")
SOURCE_ROOT = Path("src")
TABLE_HEADER = re.compile(r"^\|\s*Layer\s*\|\s*Projects\s*\|")
ENTRY = re.compile(r"`(?P<path>src/[A-Za-z0-9._/-]+\*?)`")


def project_directories(root: Path) -> list[str]:
    """Return the names of ``src/`` children that hold a C# or F# project file."""
    source = root / SOURCE_ROOT
    if not source.is_dir():
        return []
    return sorted(
        child.name
        for child in source.iterdir()
        if child.is_dir() and (any(child.glob("*.csproj")) or any(child.glob("*.fsproj")))
    )


def table_entries(text: str) -> list[str]:
    """Return every backticked ``src/...`` entry from the layer table's Projects column."""
    entries: list[str] = []
    in_table = False
    for line in text.splitlines():
        if TABLE_HEADER.match(line):
            in_table = True
            continue
        if not in_table:
            continue
        if not line.startswith("|"):
            break
        cells = line.split("|")
        if len(cells) < 4:
            continue
        entries.extend(match.group("path").rstrip("/") for match in ENTRY.finditer(cells[2]))
    return entries


def covers(entry: str, project: str) -> bool:
    name = entry[len("src/"):]
    if name.endswith("*"):
        return project.startswith(name[:-1])
    return name == project


def check(root: Path) -> list[str]:
    module_map = root / MODULE_MAP_PATH
    if not module_map.exists():
        return [f"{MODULE_MAP_PATH} is missing"]
    entries = table_entries(module_map.read_text(encoding="utf-8"))
    if not entries:
        return [f"{MODULE_MAP_PATH}: no '| Layer | Projects | Rule |' table entries found"]
    projects = project_directories(root)
    errors: list[str] = []
    for project in projects:
        if not any(covers(entry, project) for entry in entries):
            errors.append(
                f"{MODULE_MAP_PATH}: project `src/{project}` is not named in the layer table; "
                "add it to the row for the layer that owns it"
            )
    for entry in sorted(set(entries)):
        if entry.endswith("*"):
            if not any(covers(entry, project) for project in projects):
                errors.append(f"{MODULE_MAP_PATH}: pattern `{entry}` matches no project under src/")
        elif not (root / entry).exists():
            errors.append(f"{MODULE_MAP_PATH}: entry `{entry}` names no path in the repository")
    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--summary", action="store_true", help="print a one-line result on success")
    args = parser.parse_args(argv)
    errors = check(args.root)
    for error in errors:
        print(f"ERROR: {error}", file=sys.stderr)
    if errors:
        return 1
    if args.summary:
        print(f"Module map layer table names all {len(project_directories(args.root))} source projects.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
