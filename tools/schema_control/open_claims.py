"""Migration numbers already used on `main` or by an open pull request.

`new-migration` sees one checkout. Two branches that each scaffold "the next number" get the same one,
and Git merges both files without a conflict. This module reads the migration directory of current
`main` and of every open pull request head. It fetches Git objects but changes no ref or file.
"""

from __future__ import annotations

import sys
from collections import defaultdict
from dataclasses import dataclass
from pathlib import Path, PurePosixPath

from .reservations import MigrationReservationSet

_CLI = str(Path(__file__).resolve().parents[2] / "build/python/cli")


class OpenClaimsError(ValueError):
    """Not every branch could be read, so no number can be called free."""


@dataclass(frozen=True, slots=True)
class OpenClaims:
    """Numbers with a script, and numbers another branch's register reserves or retires."""

    used: dict[int, list[str]]
    set_aside: frozenset[int]


def claimed_numbers(root: Path, directory: str, rules: MigrationReservationSet, register: str) -> OpenClaims | None:
    """Numbers taken outside this checkout, or None when the directory is not a Git checkout."""
    if _CLI not in sys.path:
        sys.path.insert(0, _CLI)
    import landing
    import migration_numbers
    import pr_overlap

    if landing._git(root, "rev-parse", "--git-dir").returncode != 0:
        return None
    if landing._git(root, "remote", "get-url", "origin").returncode != 0:
        raise OpenClaimsError("this checkout has no remote named `origin`")
    remote = landing._git(root, "ls-remote", "--exit-code", "origin", "refs/heads/main")
    if remote.returncode != 0:
        raise OpenClaimsError("could not read `main` from origin")
    main_sha = remote.stdout.split()[0]
    try:
        pulls, problems = landing.open_pulls(root)
    except (pr_overlap.OverlapError, OSError, landing.subprocess.TimeoutExpired) as exc:
        raise OpenClaimsError(f"could not list the open pull requests: {exc}") from exc
    if landing._git(root, "cat-file", "-e", f"{main_sha}^{{commit}}").returncode != 0:
        landing._git(root, "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--refmap=", "origin", "refs/heads/main")
    problems += landing.fetch_heads(root, pulls)
    if problems:
        raise OpenClaimsError("; ".join(problems))
    claims: dict[int, list[str]] = defaultdict(list)
    set_aside: set[int] = set()
    for label, revision in [("main", main_sha), *((f"#{pull['number']}", pull["headSha"]) for pull in pulls)]:
        listing = landing._git(root, "ls-tree", "--name-only", "-z", revision, "--", directory.rstrip("/") + "/")
        if listing.returncode != 0:
            raise OpenClaimsError(f"could not read the migrations of {label}")
        numbers = {rules.parse_ordinal(PurePosixPath(name).name) for name in listing.stdout.split("\0") if name.endswith(".sql")}
        for number in numbers - {None}:
            claims[number].append(label)
        saved = landing._git(root, "show", f"{revision}:{register}")
        if saved.returncode == 0:  # a head from before the register existed has none
            try:
                set_aside |= migration_numbers.unavailable_numbers(saved.stdout).get(rules.id, set())
            except (ValueError, KeyError, TypeError) as exc:
                raise OpenClaimsError(f"could not read the reservation register of {label}") from exc
    return OpenClaims(dict(claims), frozenset(set_aside))
