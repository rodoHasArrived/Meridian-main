"""Read-only view of every open pull request against `main` and against each other.

GitHub says whether one pull request conflicts with `main`. It does not say why, what the next merge
will do to the others, or that two of them add the same migration number. `buildctl.py landing`
merges the open heads in memory (`git merge-tree`) and reports:

* which merge cleanly now, and with how many other open pull requests each one conflicts;
* for the rest, whether the conflict needs a decision or only regeneration;
* migration numbers claimed twice or landing out of order, which Git does not report.

The only write is Git objects: heads are fetched without creating refs or touching FETCH_HEAD, the
checkout, the index or the configuration. Nothing from a pull request is executed. A clean merge says
nothing about compilation, tests or review; required checks stay authoritative.
"""
from __future__ import annotations

import argparse
import importlib.util
import itertools
import json
import os
import re
import subprocess
import sys
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path, PurePosixPath

import migration_numbers
import pr_overlap

SCHEMA_VERSION = 1
RESOLVER = "build/scripts/resolve-generated-merge-conflicts.py"
SCHEMA_MANIFESTS = "database/manifest/"
SHA = re.compile(r"^[0-9a-f]{40,64}$")
MAX_SHOWN = 6


class LandingError(ValueError):
    """A precondition (base ref, GitHub access, objects) prevents producing a report."""


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "landing", help="Which open PRs merge cleanly now, which conflict with each other, and migration-number clashes")
    parser.add_argument("--base", default="origin/main", help="Ref the pull requests target (default: origin/main)")
    parser.add_argument("--repo", help="owner/name on GitHub (default: derived from the origin remote)")
    parser.add_argument("--pr", type=int, action="append", metavar="N",
                        help="Show only this pull request and what conflicts with it (repeatable)")
    parser.add_argument("--pulls-json", type=Path, help="Read the open pull requests from this file instead of GitHub")
    parser.add_argument("--no-fetch", action="store_true", help="Use only heads whose objects are already present")
    parser.add_argument("--max-prs", type=int, default=pr_overlap.DEFAULT_MAX_PRS)
    parser.add_argument("--json", action="store_true", help="Emit the structured report as JSON")


def _git(root: Path, *arguments: str) -> subprocess.CompletedProcess:
    return subprocess.run(["git", *arguments], cwd=root, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", check=False)


def _pool(function, items: list) -> list:
    with ThreadPoolExecutor(max_workers=min(8, os.cpu_count() or 1)) as pool:
        return list(pool.map(function, items))


def fetch_heads(root: Path, pulls: list[dict]) -> list[str]:
    """Bring the listed heads into the object database. Returns what could not be fetched."""
    def missing() -> list[dict]:
        return [pull for pull in pulls if _git(root, "cat-file", "-e", f"{pull['headSha']}^{{commit}}").returncode != 0]

    def fetch(wanted: list[dict]) -> subprocess.CompletedProcess:
        return _git(root, "fetch", "--quiet", "--no-tags", "--no-write-fetch-head", "--refmap=", "--no-recurse-submodules", "origin",
                    *(f"refs/pull/{pull['number']}/head" for pull in wanted))

    wanted, problems = missing(), []
    if wanted and fetch(wanted).returncode != 0:
        # One unavailable head fails the whole request, so ask for each of the others on its own.
        for pull in wanted:
            result = fetch([pull])
            if result.returncode != 0:
                detail = (result.stderr.strip().splitlines() or ["no output"])[0]
                problems.append(f"#{pull['number']} could not be fetched: {pr_overlap._redact(detail)[:200]}")
    elif wanted:
        problems = [f"#{pull['number']} moved while it was fetched; run the command again" for pull in missing()]
    return problems


def merge(root: Path, first: str, second: str) -> dict[str, dict[str, str]] | None:
    """Conflicted paths of an in-memory merge, each with its blobs by stage; None when it could not be computed."""
    result = _git(root, "merge-tree", "--write-tree", "--no-messages", "-z", first, second)
    fields = result.stdout.split("\0")
    if result.returncode not in (0, 1) or not SHA.match(fields[0]):
        return None
    conflicts: dict[str, dict[str, str]] = defaultdict(dict)
    for field in fields[1:]:
        if field:
            details, path = field.split("\t", 1)
            _, blob, stage = details.split(" ")
            conflicts[path][stage] = blob
    return None if result.returncode == 1 and not conflicts else dict(conflicts)


class ConflictKinds:
    """Sorts a conflicted path into 'regenerate', 'schema' or 'review'.

    It uses the merge recovery command's own policy and merge functions, so this report does not promise
    a resolution that command would refuse. Like that command it trusts the policy beside this tool, not
    one in the checkout being inspected.
    """

    def __init__(self, root: Path) -> None:
        self.root = root
        spec = importlib.util.spec_from_file_location(
            "landing_conflict_resolver", Path(__file__).resolve().parents[3] / RESOLVER)
        self.resolver = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.resolver)
        self.policy = self.resolver.load_conflict_policy()

    def handwritten(self, path: str) -> bool:
        """Whether a file holds text that two pull requests can really disagree about."""
        strategy = self.resolver.conflict_strategy(path, self.policy)
        return strategy != "regenerate" and not (strategy == "manual" and path.startswith(SCHEMA_MANIFESTS))

    def of(self, path: str, blobs: dict[str, str]) -> str:
        strategy = self.resolver.conflict_strategy(path, self.policy)
        if strategy == "regenerate":
            return "regenerate"
        if strategy == "manual" and path.startswith(SCHEMA_MANIFESTS):
            return "schema"
        if strategy not in {"generated-blocks", "protected-suffix"} or set(blobs) != {"1", "2", "3"}:
            return "review"
        # The recovery command keeps prose from both sides, or refuses. Ask it.
        contents = [subprocess.run(["git", "cat-file", "blob", blobs[stage]], cwd=self.root, capture_output=True,
                                   check=False).stdout for stage in "123"]
        try:
            if strategy == "generated-blocks":
                self.resolver.merge_blocks(contents, self.policy["hybrid_files"][path])
            else:
                self.resolver.merge_suffix(contents, self.policy["protected_suffixes"][path])
        except ValueError:
            return "review"
        return "regenerate"


def changed_paths(root: Path, base: str, head: str) -> dict[str, str] | None:
    """Status by path for what a head changes since its merge base, or None without one."""
    merge_base = _git(root, "merge-base", base, head).stdout.strip()
    result = _git(root, "diff", "--name-status", "--no-renames", "-z", merge_base, head) if merge_base else None
    if result is None or result.returncode != 0:
        return None
    fields = result.stdout.split("\0")
    return dict(zip(fields[1::2], fields[::2]))


class Footprint:
    """The paths a change could conflict on. A rename appears as one deleted and one added path."""

    def __init__(self, changes: dict[str, str], kinds: ConflictKinds) -> None:
        self.paths = {path for path in changes if kinds.handwritten(path)}
        # A file in one branch may be a directory in the other, and a file added to a directory that
        # the other branch moved conflicts although no path is shared.
        self.parents = {str(parent) for path in self.paths for parent in PurePosixPath(path).parents} - {"."}
        self.left = {str(PurePosixPath(path).parent) for path in self.paths if changes[path] == "D"}
        self.entered = {str(parent) for path in self.paths if changes[path] == "A"
                        for parent in PurePosixPath(path).parents} - {"."}

    def meets(self, other: "Footprint") -> bool:
        return bool(self.paths & other.paths or self.paths & other.parents or self.parents & other.paths
                    or self.left & other.entered or self.entered & other.left)


def analyse(root: Path, base: str, pulls: list[dict], target: str = "main") -> dict:
    kinds = ConflictKinds(root)
    rows = {pull["number"]: {**pull, "state": "unknown", "conflicts": {}, "conflictsWith": {}, "notComparedWith": []}
            for pull in pulls}
    details = dict(zip(rows, _pool(lambda row: changed_paths(root, base, row["headSha"]), list(rows.values()))))
    known = [number for number in rows if details[number] is not None]
    for number, conflicts in zip(known, _pool(lambda number: merge(root, base, rows[number]["headSha"]), known)):
        if conflicts is None:
            continue
        row = rows[number]
        for path, blobs in conflicts.items():
            row["conflicts"].setdefault(kinds.of(path, blobs), []).append(path)
        row["state"] = next((name for name in ("review", "schema", "regenerate") if name in row["conflicts"]), "clean")
    # A fork can use any branch name, `main` included; only branches of this repository can be a base.
    by_branch = {row["headRef"]: number for number, row in rows.items() if not row["fork"]}
    for number, row in rows.items():
        parent = None if row["baseRef"] in (None, target) else by_branch.get(row["baseRef"])
        row["stackedOn"] = parent if parent != number else None
        row["otherBase"] = row["baseRef"] if parent is None and row["baseRef"] not in (None, target) else None

    def pair_conflicts(pair: tuple[int, int]) -> list[str] | None:
        first, second = (rows[number]["headSha"] for number in pair)
        if any(_git(root, "merge-base", "--is-ancestor", *order).returncode == 0
               for order in ((first, second), (second, first))):
            return []
        conflicts = merge(root, first, second)
        return None if conflicts is None else [path for path, blobs in conflicts.items() if kinds.of(path, blobs) == "review"]

    footprints = {number: Footprint(details[number], kinds) for number in known}
    pairs = [pair for pair in itertools.combinations(sorted(known), 2) if footprints[pair[0]].meets(footprints[pair[1]])]
    for (first, second), paths in zip(pairs, _pool(pair_conflicts, pairs)):
        for number, other in ((first, second), (second, first)):
            if paths is None:
                rows[number]["notComparedWith"].append(other)
            elif paths:
                rows[number]["conflictsWith"][other] = paths

    numbers = {"collisions": [], "belowHighest": [], "nextFree": {}, "landingOrder": {}}
    registry = [_git(root, "show", f"{base}:{path}") for path in (migration_numbers.REGISTRY, migration_numbers.RESERVATIONS)]
    if all(result.returncode == 0 for result in registry):
        sets = migration_numbers.migration_sets(*(result.stdout for result in registry))
        listing = _git(root, "ls-tree", "-r", "--name-only", "-z", base, "--", *(item["directory"] for item in sets))
        numbers = migration_numbers.review(
            listing.stdout.split("\0"), {f"#{number}": [path for path, status in details[number].items() if status == "A"] for number in known}, sets,
            migration_numbers.unavailable_numbers(registry[1].stdout))
    return {"pulls": rows, "migrations": numbers, "notInspected": [number for number in rows if details[number] is None]}


def _text(value: str, width: int = 88) -> str:
    clean = migration_numbers.printable(value)
    return clean if len(clean) <= width else clean[:width - 1] + "…"


def _some(values: list[str]) -> str:
    return ", ".join(values[:MAX_SHOWN]) + (f" (+{len(values) - MAX_SHOWN} more)" if len(values) > MAX_SHOWN else "")


def render(report: dict, only: list[int] | None = None) -> str:
    rows = report["pulls"]
    lines = [f"{len(rows)} open pull request(s) against {report['base']} ({report['baseSha'][:9]})", ""]

    def entry(row: dict) -> list[str]:
        clashes = row["conflictsWith"]
        if row["number"] in report["notInspected"]:
            return [f"  #{row['number']} {_text(row['title'])}", "      not checked against main or any other PR"]
        note = (f"conflicts with {len(clashes)} other PR(s)" if clashes else "no conflicting edits with another PR")
        out = [f"  #{row['number']} {'[draft] ' if row['draft'] else ''}{_text(row['title'])}",
               f"      {note}" + (": " + _some([f"#{number}" for number in clashes]) if clashes else "")]
        if row["notComparedWith"]:
            out.append("      could not be compared with: " + _some([f"#{number}" for number in row["notComparedWith"]]))
        for name, label in (("review", "resolve"), ("schema", "take a new schema snapshot for"), ("regenerate", "regenerate")):
            if row["conflicts"].get(name):
                out.append(f"      {label}: " + _some([_text(path) for path in row["conflicts"][name]]))
        return out

    def section(title: str, members: list[dict]) -> None:
        if members:
            lines.extend([f"{title} ({len(members)})", *(line for row in members for line in entry(row)), ""])

    if only:
        for number in only:
            if number not in rows:
                lines.append(f"  #{number} is not an open pull request")
                continue
            lines += [*entry(rows[number]), f"      state against {report['base']}: {rows[number]['state']}"]
            lines += [f"      with #{other}: {_some([_text(path) for path in paths])}"
                      for other, paths in rows[number]["conflictsWith"].items()]
        lines.append("")
    else:
        ranked = sorted(rows.values(), key=lambda row: (len(row["conflictsWith"]), row["number"]))
        own = [row for row in ranked if row["stackedOn"] is None and row["otherBase"] is None]
        section("Merges cleanly now, fewest conflicts with other PRs first", [r for r in own if r["state"] == "clean"])
        section("Conflicts only in generated files; the recovery command settles them", [r for r in own if r["state"] == "regenerate"])
        section("Conflicts in database manifests; needs a new schema snapshot", [r for r in own if r["state"] == "schema"])
        section("Needs a decision about conflicting edits", [r for r in own if r["state"] == "review"])
        stacked = [row for row in ranked if row["stackedOn"] is not None]
        if stacked:
            lines += [f"Stacked on another open PR; land that one first ({len(stacked)})"]
            lines += [f"  #{row['number']} on #{row['stackedOn']}  {_text(row['title'], 70)}" for row in sorted(
                stacked, key=lambda row: (row["stackedOn"], row["number"]))] + [""]
        section("Targets a branch that has no open PR; the results are still against " + report["base"],
                [r for r in ranked if r["otherBase"]])
        section("Could not be merged here (head or shared history missing)", [r for r in own if r["state"] == "unknown"])
    numbers = migration_numbers.render(report["migrations"])
    lines += ["Migration numbers", *(numbers or ["  No clash between the open pull requests that were checked."])]
    unchecked = [f"#{number}" for number in report["notInspected"]]
    if unchecked:
        lines.append("  Not checked: " + ", ".join(unchecked))
    if report["migrations"]["nextFree"]:
        lines.append("  Next free: " + ", ".join(f"{key} {value:03d}" for key, value in report["migrations"]["nextFree"].items()))
    lines += [""] + [f"Warning: {_text(problem, 240)}" for problem in report["problems"]] + ([""] if report["problems"] else [])
    if any(row["conflicts"].get("regenerate") for row in rows.values()):
        lines += ["To settle generated conflicts on a branch:",
                  f"  git merge --no-commit --no-ff {report['base']}",
                  f"  python {RESOLVER} --apply",
                  "  python build/python/cli/buildctl.py regen --fix", ""]
    lines.append("A clean merge is not a passed build: required checks and review still decide. Merging one PR can change every row above.")
    return "\n".join(lines) + "\n"


def open_pulls(root: Path, repo: str | None = None, max_prs: int | None = None,
               saved: Path | None = None) -> tuple[list[dict], list[str]]:
    """Open pull requests with their head commits, and a note when the list was cut."""
    if saved:
        raw = pr_overlap.load_pulls(saved)
    else:
        client, raw = pr_overlap.GitHubSource(repo or pr_overlap.repository_from_remote(root)), []
        for page in itertools.count(1):
            batch = client.get(f"repos/{client.repo}/pulls?state=open&per_page=100&page={page}")
            raw += [{"number": item["number"], "title": item.get("title") or "", "draft": bool(item.get("draft")),
                     "headRef": item["head"]["ref"],
                     "fork": ((item["head"].get("repo") or {}).get("full_name") or "").lower() != client.repo.lower(),
                     "headSha": item["head"]["sha"], "baseRef": item["base"]["ref"]}
                    for item in batch or []]
            if len(batch or []) < 100 or (max_prs is not None and len(raw) > max_prs):
                break
    for item in raw:
        if not SHA.match(str(item.get("headSha", ""))):
            raise LandingError(f"pull request {item['number']} has no usable headSha")
    cut = [f"only the first {max_prs} open pull requests were checked (--max-prs)"] if max_prs is not None and len(raw) > max_prs else []
    return [{"title": "", "draft": False, "fork": False, "headRef": None, "baseRef": None, **item}
            for item in raw[:max_prs]], cut


def cmd_landing(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        root = Path(repo_root).resolve()
        if args.base.startswith("-"):
            raise LandingError("--base must be a ref name, not an option")
        base_sha = _git(root, "rev-parse", "--verify", "-q", f"{args.base}^{{commit}}").stdout.strip()
        if not base_sha:
            raise LandingError(f"base ref {args.base!r} not found; run `git fetch origin main` or pass --base")
        pulls, problems = open_pulls(root, args.repo, args.max_prs, args.pulls_json)
        if not args.no_fetch:
            problems += fetch_heads(root, pulls)
        report = {"schemaVersion": SCHEMA_VERSION, "base": args.base, "baseSha": base_sha, "problems": problems,
                  **analyse(root, base_sha, pulls, args.base.removeprefix("origin/"))}
    except (LandingError, pr_overlap.OverlapError, OSError, subprocess.TimeoutExpired) as exc:
        print(f"landing: {exc}", file=sys.stderr)
        return 2
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(errors="backslashreplace")  # a title may hold a character a Windows console lacks
    if args.json:
        if args.pr:
            report["pulls"] = {number: row for number, row in report["pulls"].items() if number in args.pr}
        print(json.dumps(report, indent=2))
    else:
        print(render(report, args.pr), end="")
    return 0
