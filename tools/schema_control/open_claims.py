"""Migration numbers already used on `main` or by an open pull request.

`new-migration` sees one checkout. Two branches that each scaffold "the next number" get the same one,
and Git merges both files without a conflict. This module reads the migration directory of current
`main` and of every open pull request head. It fetches Git objects but changes no ref or file.
"""

from __future__ import annotations

import sys
from collections import defaultdict
from pathlib import Path, PurePosixPath

from .reservations import MigrationReservationSet

_CLI = str(Path(__file__).resolve().parents[2] / "build/python/cli")


class OpenClaimsError(ValueError):
    """Not every branch could be read, so no number can be called free."""


def claimed_numbers(root: Path, directory: str, rules: MigrationReservationSet) -> dict[int, list[str]] | None:
    """Who uses each number, or None when the checkout has no `origin` to ask."""
    if _CLI not in sys.path:
        sys.path.insert(0, _CLI)
    import landing
    import pr_overlap

    if landing._git(root, "remote", "get-url", "origin").returncode != 0:
        return None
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
    for label, revision in [("main", main_sha), *((f"#{pull['number']}", pull["headSha"]) for pull in pulls)]:
        listing = landing._git(root, "ls-tree", "--name-only", "-z", revision, "--", directory.rstrip("/") + "/")
        if listing.returncode != 0:
            raise OpenClaimsError(f"could not read the migrations of {label}")
        numbers = {rules.parse_ordinal(PurePosixPath(name).name) for name in listing.stdout.split("\0") if name.endswith(".sql")}
        for number in numbers - {None}:
            claims[number].append(label)
    return dict(claims)
