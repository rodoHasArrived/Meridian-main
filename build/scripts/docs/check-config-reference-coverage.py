#!/usr/bin/env python3
"""Check that the configuration references name what source actually reads.

``docs/reference/environment-variables.md`` and ``docs/reference/appsettings-schema.md`` are
hand-written. On 2026-12-23 the first omitted about sixty variables that ``src/`` read, including
ledger chart enforcement and the lending posting book, and the second omitted most sections the
host binds. Both documents still looked complete. This check compares names only:

* every ``MERIDIAN_*`` / ``MDC_*`` name written as a whole string literal in ``src/**/*.cs`` or
  ``*.fs`` appears in the environment reference;
* every ``MERIDIAN_*`` / ``MDC_*`` name in the first column of an environment-reference table still
  appears somewhere in product source, build scripts or deployment files;
* every configuration section declared as a ``SectionKey`` / ``SectionName`` constant, or passed to
  ``GetSection`` as a literal with a ``:`` in it, appears in backticks in the settings reference.

It does not prove a default, a description or that the shipped host binds a section. Names built at
run time, such as ``MERIDIAN_CONNECTOR_SECRET__*``, are out of reach and are described in prose.
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

ENVIRONMENT_REFERENCE = Path("docs/reference/environment-variables.md")
SETTINGS_REFERENCE = Path("docs/reference/appsettings-schema.md")

# Literals that name a variable without reading its value. Keep the reason beside each entry.
NOT_SETTINGS = {
    "MDC_IB_PASSWORD": "SensitiveValueMasker redacts it from logs; nothing reads it",
}

VARIABLE = r"(?:MERIDIAN|MDC)_[A-Z0-9_]*[A-Z0-9]"
# A ``StartsWith("MDC_IB")`` literal is a prefix used to group names, not a variable.
VARIABLE_LITERAL = re.compile(rf'(?<!StartsWith\()"({VARIABLE})"')
VARIABLE_NAME = re.compile(rf"(?<![A-Z0-9_])({VARIABLE})(?![A-Z0-9_])")
SECTION_CONSTANT = re.compile(r'\bconst\s+string\s+Section(?:Key|Name)\s*=\s*"([^"]+)"')
SECTION_LITERAL = re.compile(r'\bGetSection\(\s*"([^":]+(?::[^":]+)+)"\s*\)')
COMMENT_LINE = re.compile(r"^\s*//")
BACKTICK = re.compile(r"`([^`\n]+)`")

SOURCE_SUFFIXES = {".cs", ".fs"}
CONSUMER_ROOTS = ("src", "build", "scripts", "deploy")
CONSUMER_SUFFIXES = SOURCE_SUFFIXES | {
    ".cmd", ".iss", ".js", ".json", ".mjs", ".ps1", ".psm1", ".py", ".sh", ".ts", ".tsx", ".xaml", ".yaml", ".yml",
}
SKIPPED_DIRECTORIES = {"bin", "obj", "node_modules", "wwwroot", "__pycache__", "artifacts"}


def files_under(root: Path, folders: tuple[str, ...], suffixes: set[str]) -> list[Path]:
    found: list[Path] = []
    for folder in folders:
        pending = [root / folder]
        while pending:
            directory = pending.pop()
            if not directory.is_dir():
                continue
            for child in directory.iterdir():
                if child.is_dir():
                    if child.name not in SKIPPED_DIRECTORIES:
                        pending.append(child)
                elif child.suffix in suffixes:
                    found.append(child)
    return sorted(found)


def declared(root: Path) -> tuple[dict[str, str], dict[str, str]]:
    """Return (variables, sections) that source declares, each mapped to the first file naming it."""
    variables: dict[str, str] = {}
    sections: dict[str, str] = {}
    for path in files_under(root, ("src",), SOURCE_SUFFIXES):
        text = path.read_text(encoding="utf-8", errors="replace")
        if '"MERIDIAN_' not in text and '"MDC_' not in text and "Section" not in text:
            continue
        text = "\n".join(line for line in text.splitlines() if not COMMENT_LINE.match(line))
        relative = path.relative_to(root).as_posix()
        for name in VARIABLE_LITERAL.findall(text):
            variables.setdefault(name, relative)
        for pattern in (SECTION_CONSTANT, SECTION_LITERAL):
            for name in pattern.findall(text):
                sections.setdefault(name, relative)
    return variables, sections


def table_names(markdown: str) -> set[str]:
    """Return variable names from the first column of every table."""
    names: set[str] = set()
    for line in markdown.splitlines():
        if line.startswith("|"):
            cells = line.split("|")
            if len(cells) > 2:
                names.update(VARIABLE_NAME.findall(cells[1]))
    return names


def section_is_documented(section: str, tokens: set[str]) -> bool:
    """A section is documented by its own name or by a parent or child path of it."""
    return any(
        token == section or section.startswith(token + ":") or token.startswith(section + ":")
        for token in tokens
    )


def check(root: Path) -> list[str]:
    missing = [str(path) for path in (ENVIRONMENT_REFERENCE, SETTINGS_REFERENCE) if not (root / path).is_file()]
    if missing:
        return [f"{path} is missing" for path in missing]
    environment = (root / ENVIRONMENT_REFERENCE).read_text(encoding="utf-8")
    settings = (root / SETTINGS_REFERENCE).read_text(encoding="utf-8")
    variables, sections = declared(root)

    errors: list[str] = []
    named = set(VARIABLE_NAME.findall(environment))
    for name, path in sorted(variables.items()):
        if name not in named and name not in NOT_SETTINGS:
            errors.append(f"{ENVIRONMENT_REFERENCE}: `{name}` is read by {path} but is not documented")

    listed = table_names(environment)
    unseen = listed - set(variables)
    if unseen:
        for path in files_under(root, CONSUMER_ROOTS, CONSUMER_SUFFIXES):
            unseen -= set(VARIABLE_NAME.findall(path.read_text(encoding="utf-8", errors="replace")))
            if not unseen:
                break
    for name in sorted(unseen):
        errors.append(f"{ENVIRONMENT_REFERENCE}: `{name}` is listed but nothing in the product reads it")

    tokens = set(BACKTICK.findall(settings))
    for name, path in sorted(sections.items()):
        if not section_is_documented(name, tokens):
            errors.append(f"{SETTINGS_REFERENCE}: section `{name}` is declared by {path} but is not documented")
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
        variables, sections = declared(args.root)
        print(f"Configuration references name all {len(variables)} variables and {len(sections)} sections found in source.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
