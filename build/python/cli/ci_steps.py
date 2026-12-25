"""Read the steps of scripts/ci.sh, so local tools name the command CI ran instead of a whole lane.

`scripts/ci.sh` declares each check as `run_step "<name>" <command...>`. That file stays the only
list: this parser reads it, so a new CI step needs no second registration here. Steps whose command
depends on a shell variable other than the Python interpreter are returned without a command.
"""
from __future__ import annotations

import re
import shlex
from pathlib import Path

CI_SCRIPT = "scripts/ci.sh"
# These two read build products or the Git index, which an exported source tree does not have.
NEEDS_BUILD_OUTPUT = frozenset({"Validate workstation bundle", "Check reviewed generated documentation freshness"})
_STEP = re.compile(r"^\s*run_step\s+(?=\")")
_PYTHON = "@python@"
_CHECK_SCRIPT = re.compile(r"build/scripts/ci/check-[a-z0-9-]+\.py")


def _statements(text: str) -> list[str]:
    """`run_step` statements with backslash continuations joined."""
    statements: list[str] = []
    current: list[str] | None = None
    for line in text.splitlines():
        if current is None:
            if not _STEP.match(line):
                continue
            current = []
        continued = line.endswith("\\")
        current.append(line[:-1] if continued else line)
        if not continued:
            statements.append(" ".join(current).strip())
            current = None
    return statements


def ci_steps(root: Path) -> dict[str, list[str] | None]:
    """Step name -> argv (first word `python3` for Python checks), or None when not reproducible as is."""
    try:
        text = (root / CI_SCRIPT).read_text(encoding="utf-8")
    except (OSError, UnicodeDecodeError):
        return {}
    steps: dict[str, list[str] | None] = {}
    for statement in _statements(text):
        try:
            words = shlex.split(statement.replace("$python_cmd", _PYTHON), comments=True)
        except ValueError:
            continue
        if len(words) < 3:
            continue
        name, argv = words[1], words[2:]
        # `bash -c '"$0" script.py' "$python_cmd"` passes the interpreter as $0, so it runs as printed.
        inline = argv[:2] == ["bash", "-c"] and len(argv) == 4 and argv[3] == _PYTHON
        checked = [argv[2].replace("$0", "")] if inline else argv
        usable = (not any("$" in word or "`" in word for word in checked)
                  and not {"||", "&&", ";", "|", "then"} & set(argv))
        steps[name] = ["python3" if word == _PYTHON else word for word in argv] if usable else None
    return steps


def check_scripts(root: Path) -> dict[str, list[str]]:
    """CI's `build/scripts/ci/check-*.py` checks that need only the source tree: no build, network or Git."""
    return {name: argv for name, argv in ci_steps(root).items()
            if argv and argv[0] == "python3" and _CHECK_SCRIPT.fullmatch(argv[1])
            and argv[2:] in ([], ["--summary"]) and name not in NEEDS_BUILD_OUTPUT}
