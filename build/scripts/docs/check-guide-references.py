#!/usr/bin/env python3
"""Fail when a task guide names a repository path or host option that does not exist.

Task guides (docs/start/common-workflows.md, docs/testing/validation-evidence-map.md) are read
by people deciding what to run and what a check proves. Two kinds of drift make them wrong
silently:

  * a path in backticks (a workflow, script, test project or source file) is renamed or
    removed, so the guide points at nothing;
  * an ``--option`` in a command that runs ``src/Meridian/Meridian.csproj`` is not an option the
    host documents, so a reader copies a command that fails.

The check is deliberately narrow: it validates references, not prose, and it only reads the
guides listed in GUIDES. Host options are taken from the host's own help text in
``src/Meridian.Application/Commands/HelpCommand.cs``, the source of ``--help``.
"""
from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]

GUIDES = (
    "docs/start/common-workflows.md",
    "docs/testing/validation-evidence-map.md",
)
HELP_SOURCE = "src/Meridian.Application/Commands/HelpCommand.cs"

PATH_PREFIXES = (".github/", "build/", "config/", "docs/", "scripts/", "src/", "tests/")
BACKTICK = re.compile(r"`([^`\s]+)`")
FENCE = re.compile(r"```[a-z]*\n(.*?)```", re.S)
OPTION = re.compile(r"(?<![\w-])(--[a-z][a-z0-9-]*)")
HOST_PROJECT = "src/Meridian/Meridian.csproj"


def documented_options(root: Path) -> set[str]:
    text = (root / HELP_SOURCE).read_text(encoding="utf-8")
    return set(OPTION.findall(text))


def _host_commands(markdown: str) -> list[str]:
    """Return each shell command (continuation lines joined) that runs the host project."""
    commands: list[str] = []
    for block in FENCE.findall(markdown):
        joined = re.sub(r"\\\n\s*", " ", block)
        for line in joined.splitlines():
            if HOST_PROJECT in line and " -- " in line:
                commands.append(line.split(" -- ", 1)[1])
    return commands


def find_problems(root: Path, guides: tuple[str, ...] = GUIDES) -> list[str]:
    options = documented_options(root)
    problems: list[str] = []
    for guide in guides:
        path = root / guide
        if not path.is_file():
            problems.append(f"{guide}: guide is missing")
            continue
        markdown = path.read_text(encoding="utf-8")
        for token in BACKTICK.findall(markdown):
            if token.startswith(PATH_PREFIXES) and not any(ch in token for ch in "*<>{}"):
                candidate = token.split(":", 1)[0].rstrip("/")
                if not (root / candidate).exists():
                    problems.append(f"{guide}: path `{token}` does not exist")
        for command in _host_commands(markdown):
            for option in OPTION.findall(command):
                if option not in options:
                    problems.append(
                        f"{guide}: host option `{option}` is not documented in {HELP_SOURCE}"
                    )
    return problems


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT)
    args = parser.parse_args(argv)
    problems = find_problems(args.root)
    for problem in problems:
        print(f"ERROR: {problem}")
    if problems:
        return 1
    print(f"Guide references: {len(GUIDES)} guide(s) checked, 0 problems")
    return 0


if __name__ == "__main__":
    sys.exit(main())
