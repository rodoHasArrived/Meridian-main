"""Repository command discovery shared by workflow documentation checks."""

import re
from pathlib import Path


def parse_make_targets(root: Path) -> set[str]:
    """Read literal targets in Meridian's Makefiles, excluding recipes and assignments."""
    targets = set()
    for path in [root / "Makefile", *(root / "make").glob("*.mk")]:
        if not path.is_file():
            continue
        for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
            match = re.match(r"^ *([A-Za-z0-9_.-]+) *:(?!=)", line)
            if match and match[1] not in {".PHONY", ".DEFAULT_GOAL"}:
                targets.add(match[1])
    return targets


def script_paths(root: Path) -> set[str]:
    """Return repository-relative paths, including non-executable workflow inputs."""
    return {
        path.relative_to(root).as_posix()
        for base in (root / "scripts", root / "build/scripts")
        for path in base.rglob("*")
        if path.is_file()
    }
