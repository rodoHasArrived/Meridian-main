#!/usr/bin/env python3
"""Check that the Provider Capability Matrix covers every direct adapter folder.

The matrix in ``docs/reference/provider-capability-matrix.md`` is hand-maintained. It promises to
cover every direct folder under ``src/Meridian.Infrastructure/Adapters/``. This check keeps that
promise honest without generating the prose:

* every direct adapter folder has exactly one matrix row, and no row names a missing folder;
* the stated folder count ("covers the N direct folders") matches the folder count;
* a family that ``ProviderCapabilityDescriptorCatalog.ExcludedAdapterFamilies`` excludes from the
  catalog shows no ``Yes`` cell, because ``Yes`` means "declared in the catalog".

It reads files only and exits non-zero on drift.
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

MATRIX_PATH = Path("docs/reference/provider-capability-matrix.md")
ADAPTERS_PATH = Path("src/Meridian.Infrastructure/Adapters")
CATALOG_PATH = ADAPTERS_PATH / "Core" / "ProviderCapabilityDescriptorCatalog.cs"

CONTRACT_COLUMNS = ("Streaming", "Historical", "Search", "Options", "Corporate actions", "Brokerage")
ROW_PATTERN = re.compile(r"^\|\s*`(?P<folder>[A-Za-z0-9_]+)`(?:\s*\(`[^`]*`\))?\s*\|(?P<rest>.*)\|\s*$")
COUNT_PATTERN = re.compile(r"covers the (?P<count>\d+) direct folders")
EXCLUSION_BLOCK = re.compile(r"ExcludedAdapterFamilies\s*\{\s*get;\s*\}\s*=\s*\[(?P<body>.*?)\];", re.DOTALL)
EXCLUSION_ENTRY = re.compile(r'new\(\s*"(?P<name>[A-Za-z0-9_]+)"')


def adapter_folders(root: Path) -> list[str]:
    directory = root / ADAPTERS_PATH
    return sorted(p.name for p in directory.iterdir() if p.is_dir() and not p.name.startswith((".", "bin", "obj")))


def excluded_families(root: Path) -> set[str]:
    path = root / CATALOG_PATH
    if not path.exists():
        return set()
    match = EXCLUSION_BLOCK.search(path.read_text(encoding="utf-8"))
    return set(EXCLUSION_ENTRY.findall(match.group("body"))) if match else set()


def matrix_rows(text: str) -> dict[str, list[str]]:
    """Return folder -> contract cells for rows of the main matrix table."""
    rows: dict[str, list[str]] = {}
    in_table = False
    for line in text.splitlines():
        if line.startswith("| Adapter folder"):
            in_table = True
            continue
        if in_table:
            if not line.startswith("|"):
                break
            match = ROW_PATTERN.match(line)
            if not match:
                continue
            cells = [cell.strip() for cell in match.group("rest").split("|")]
            folder = match.group("folder")
            if folder in rows:
                rows[folder + " (duplicate)"] = cells
            else:
                rows[folder] = cells
    return rows


def check(root: Path) -> list[str]:
    errors: list[str] = []
    matrix = root / MATRIX_PATH
    if not matrix.exists():
        return [f"{MATRIX_PATH} is missing"]
    text = matrix.read_text(encoding="utf-8")
    folders = adapter_folders(root)
    rows = matrix_rows(text)
    if not rows:
        return [f"{MATRIX_PATH}: no '| Adapter folder ...' table rows found"]

    for name in sorted(rows):
        if name.endswith(" (duplicate)"):
            errors.append(f"{MATRIX_PATH}: folder `{name.split()[0]}` has more than one row")
    for folder in folders:
        if folder not in rows:
            errors.append(f"{MATRIX_PATH}: adapter folder `{folder}` has no row in the matrix")
    for name in sorted(rows):
        base = name.split()[0]
        if base not in folders:
            errors.append(f"{MATRIX_PATH}: row `{base}` names no folder under {ADAPTERS_PATH.as_posix()}/")

    count = COUNT_PATTERN.search(text)
    if count is None:
        errors.append(f"{MATRIX_PATH}: the 'covers the N direct folders' statement is missing")
    elif int(count.group("count")) != len(folders):
        errors.append(
            f"{MATRIX_PATH}: says it covers {count.group('count')} direct folders; "
            f"{ADAPTERS_PATH.as_posix()}/ has {len(folders)}"
        )

    for family in sorted(excluded_families(root)):
        cells = rows.get(family)
        if cells is None:
            continue
        contract_cells = cells[: len(CONTRACT_COLUMNS)]
        for column, cell in zip(CONTRACT_COLUMNS, contract_cells):
            if cell.lower().startswith("yes"):
                errors.append(
                    f"{MATRIX_PATH}: `{family}` is excluded from the provider catalog but shows "
                    f"'Yes' under {column}; 'Yes' means declared in the catalog"
                )
    return errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[3])
    parser.add_argument("--summary", action="store_true", help="Print a one-line result on success.")
    args = parser.parse_args(argv)

    errors = check(args.root)
    if errors:
        for error in errors:
            print(f"ERROR: {error}", file=sys.stderr)
        return 1
    if args.summary:
        print(f"Provider capability matrix covers all {len(adapter_folders(args.root))} adapter folders.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
