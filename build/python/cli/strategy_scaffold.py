"""Create an opt-in, review-only strategy example with its executable contract."""

from __future__ import annotations

import argparse
import os
import re
import sys
from pathlib import Path

TEMPLATES = Path(__file__).with_name("templates") / "strategy"
# The entry order is also the preview order. Only the name and ID are variable.
OUTPUTS = (
    ("provider.cs.txt", "src/Meridian.Strategies/Services/{name}StrategyDefinitionProvider.cs"),
    ("registration.cs.txt", "src/Meridian.Ui.Shared/Services/{name}StrategyRegistration.cs"),
    ("tests.cs.txt", "tests/Meridian.Tests/Extensibility/{name}StrategyTests.cs"),
    ("guide.md.txt", "docs/development/strategy-{identifier}.md"),
)


def add_parser(commands: argparse._SubParsersAction) -> None:
    parser = commands.add_parser("scaffold-strategy", help="Create a review-only strategy definition and conformance tests")
    parser.add_argument("identifier", help="Lowercase suffix such as sample-income for synthetic-sample-income")
    parser.add_argument("--dry-run", action="store_true", help="Check and list outputs without writing files")


def _plan(root: Path, identifier: str) -> dict[Path, str]:
    if len(identifier) > 56 or not re.fullmatch(r"[a-z][a-z0-9]*(?:-[a-z0-9]+)*", identifier):
        raise ValueError("Use a lowercase strategy ID of up to 56 letters, digits and single hyphens, starting with a letter.")
    name = "".join(part.capitalize() for part in identifier.split("-"))
    files = {}
    for source, pattern in OUTPUTS:
        relative = Path(pattern.format(name=name, identifier=identifier))
        path = root / relative
        if not path.parent.is_dir() or path.parent.resolve() != path.parent:
            raise ValueError(f"Expected an existing repository directory without symlinks for {relative}.")
        if any(entry.name.casefold() == path.name.casefold() for entry in path.parent.iterdir()):
            raise FileExistsError(f"Refusing to replace {relative}. Choose a distinct strategy ID.")
        template = (TEMPLATES / source).read_text(encoding="utf-8")
        # A Designer definition need not have a provider filename. Isolate examples
        # from those real IDs and still run the registry's duplicate check in tests.
        files[path] = template.replace("@NAME@", name).replace("@ID@", "synthetic-" + identifier)
    return files


def cmd_scaffold(args: argparse.Namespace, repo_root: Path) -> int:
    root = repo_root.resolve()
    created = []
    try:
        files = _plan(root, args.identifier)
        if not args.dry_run:
            for path, content in files.items():
                with path.open("x", encoding="utf-8", newline="\n") as stream:
                    created.append((path, os.fstat(stream.fileno())))
                    stream.write(content)
    except (ValueError, OSError) as error:
        for path, identity in reversed(created):
            # A later open may have failed because a second writer started. Never
            # remove a replacement, symlink or edited file during cleanup.
            try:
                if os.path.samestat(identity, path.lstat()) and path.read_bytes() == files[path].encode("utf-8"):
                    path.unlink()
            except FileNotFoundError:
                continue
            except OSError:
                print(f"Inspect {path.relative_to(root)} after the interrupted write.", file=sys.stderr)
        print(f"Could not scaffold strategy. {error}", file=sys.stderr)
        return 1
    for path in files:
        print(path.relative_to(root).as_posix())
    if not args.dry_run:
        print("Registration is opt-in. Follow the generated guide to test the new definition.")
    return 0
