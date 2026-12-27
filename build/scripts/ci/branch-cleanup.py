#!/usr/bin/env python3
"""Select and delete remote branches whose work is finished.

Pull requests here are usually squash-merged, so ancestry alone does not identify a finished
branch. A branch is selected when one of these holds and nothing protects it:

* its most recent pull request was merged, or was closed unmerged at least
  ``--closed-unmerged-days`` ago, and the branch tip is still that pull request's head commit;
* its tip is an ancestor of the default branch;
* it is named, with its current tip commit, in the reviewed approved-deletions list.

A branch is never selected when it is the default branch, matches a keep pattern, is the head or
base of an open pull request, or is the ref that dispatched the run. Without ``--delete`` the
script only reports.
"""
from __future__ import annotations

import argparse
import datetime as dt
import fnmatch
import json
import os
import subprocess
import sys
import urllib.parse
from dataclasses import dataclass
from pathlib import Path

DEFAULT_KEEP_PATTERNS = ("main", "claude/scheduled-task-ledger", "automation/*")
RULE_REFUSAL_LIMIT = 3


@dataclass(frozen=True)
class ClosedPull:
    number: int
    head_ref: str
    head_sha: str
    merged: bool
    closed_at: dt.datetime


@dataclass(frozen=True)
class Candidate:
    branch: str
    sha: str
    reason: str
    pull: int | None = None


def parse_time(value: str) -> dt.datetime:
    return dt.datetime.fromisoformat(value.replace("Z", "+00:00"))


def is_kept(branch: str, keep_patterns: tuple[str, ...]) -> bool:
    return any(fnmatch.fnmatchcase(branch, pattern) for pattern in keep_patterns)


def latest_closed_pulls(pulls: list[ClosedPull]) -> dict[str, ClosedPull]:
    latest: dict[str, ClosedPull] = {}
    for pull in pulls:
        current = latest.get(pull.head_ref)
        if current is None or pull.closed_at > current.closed_at:
            latest[pull.head_ref] = pull
    return latest


def ref_api_path(api: str, branch: str) -> str:
    """Build the ref path; characters such as ``#`` and ``?`` in a branch name must be escaped."""
    return f"{api}/git/refs/heads/{urllib.parse.quote(branch, safe='/')}"


def parse_approved(text: str) -> dict[str, str]:
    """Parse ``branch<TAB>sha`` lines; blank lines and ``#`` comments are ignored."""
    approved: dict[str, str] = {}
    for line in text.splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        parts = line.split("\t")
        if len(parts) >= 2 and parts[0].strip() and parts[1].strip():
            approved[parts[0].strip()] = parts[1].strip()
    return approved


def select_candidates(
    heads: dict[str, str],
    closed_pulls: list[ClosedPull],
    open_pull_refs: set[str],
    ancestors_of_default: set[str],
    approved: dict[str, str],
    now: dt.datetime,
    keep_patterns: tuple[str, ...] = DEFAULT_KEEP_PATTERNS,
    closed_unmerged_days: int = 14,
) -> list[Candidate]:
    """Return deletable branches: merged first, then by how long ago the work finished."""
    latest = latest_closed_pulls(closed_pulls)
    ranked: list[tuple[int, str, Candidate]] = []
    for branch, sha in heads.items():
        if is_kept(branch, keep_patterns) or branch in open_pull_refs:
            continue
        pull = latest.get(branch)
        if pull is not None and pull.head_sha == sha:
            if pull.merged:
                ranked.append((0, pull.closed_at.isoformat(), Candidate(branch, sha, "merged", pull.number)))
                continue
            if now - pull.closed_at >= dt.timedelta(days=closed_unmerged_days):
                ranked.append((1, pull.closed_at.isoformat(), Candidate(branch, sha, "closed-unmerged", pull.number)))
                continue
        if branch in ancestors_of_default:
            ranked.append((2, branch, Candidate(branch, sha, "contained-in-default")))
            continue
        if approved.get(branch) == sha:
            ranked.append((3, branch, Candidate(branch, sha, "approved", pull.number if pull else None)))
    ranked.sort(key=lambda item: (item[0], item[1], item[2].branch))
    return [candidate for _, _, candidate in ranked]


def run(args: list[str], check: bool = True) -> subprocess.CompletedProcess[str]:
    return subprocess.run(args, check=check, capture_output=True, text=True)


def gh_pages(path: str, max_pages: int) -> list[dict]:
    items: list[dict] = []
    separator = "&" if "?" in path else "?"
    for page in range(1, max_pages + 1):
        result = run(["gh", "api", f"{path}{separator}per_page=100&page={page}"])
        batch = json.loads(result.stdout)
        if not batch:
            break
        items.extend(batch)
        if len(batch) < 100:
            break
    return items


def load_heads() -> dict[str, str]:
    """Read branch tips from the fetched remote-tracking refs (the caller fetches with --prune)."""
    result = run(["git", "for-each-ref", "refs/remotes/origin/", "--format=%(objectname)\t%(refname:lstrip=3)"])
    heads: dict[str, str] = {}
    for line in result.stdout.splitlines():
        sha, _, branch = line.partition("\t")
        if branch and branch != "HEAD":
            heads[branch] = sha
    return heads


def load_ancestors(default_branch: str) -> set[str]:
    result = run([
        "git", "for-each-ref", "refs/remotes/origin/", "--format=%(refname:lstrip=3)",
        "--merged", f"refs/remotes/origin/{default_branch}",
    ])
    return {line.strip() for line in result.stdout.splitlines() if line.strip() and line.strip() != "HEAD"}


def load_approved(ref: str, path: str) -> dict[str, str]:
    result = run(["git", "show", f"refs/remotes/origin/{ref}:{path}"], check=False)
    return parse_approved(result.stdout) if result.returncode == 0 else {}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", ""))
    parser.add_argument("--default-branch", default="main")
    parser.add_argument("--delete", action="store_true", help="Delete the selected branches; otherwise report only.")
    parser.add_argument("--max-delete", type=int, default=500)
    parser.add_argument("--closed-unmerged-days", type=int, default=14)
    parser.add_argument("--keep", action="append", default=[], help="Extra branch name or glob to keep.")
    parser.add_argument("--approved-ref", default="claude/scheduled-task-ledger")
    parser.add_argument("--approved-path", default="ledger/branch-delete-approved.tsv")
    parser.add_argument("--max-pull-pages", type=int, default=60)
    parser.add_argument("--report", type=Path, help="Write the selection and outcome as tab-separated text.")
    options = parser.parse_args()
    if not options.repo:
        parser.error("--repo or GITHUB_REPOSITORY is required")

    keep_patterns = tuple(dict.fromkeys((*DEFAULT_KEEP_PATTERNS, options.default_branch, *options.keep)))
    heads = load_heads()
    api = f"repos/{options.repo}"
    full_name = options.repo.lower()
    closed = [
        ClosedPull(
            number=item["number"],
            head_ref=item["head"]["ref"],
            head_sha=item["head"]["sha"],
            merged=bool(item.get("merged_at")),
            closed_at=parse_time(item["closed_at"]),
        )
        for item in gh_pages(f"{api}/pulls?state=closed&sort=updated&direction=desc", options.max_pull_pages)
        if ((item["head"].get("repo") or {}).get("full_name") or "").lower() == full_name
    ]
    open_refs: set[str] = set()
    for item in gh_pages(f"{api}/pulls?state=open", options.max_pull_pages):
        open_refs.add(item["base"]["ref"])
        if ((item["head"].get("repo") or {}).get("full_name") or "").lower() == full_name:
            open_refs.add(item["head"]["ref"])

    candidates = select_candidates(
        heads=heads,
        closed_pulls=closed,
        open_pull_refs=open_refs,
        ancestors_of_default=load_ancestors(options.default_branch),
        approved=load_approved(options.approved_ref, options.approved_path),
        now=dt.datetime.now(dt.timezone.utc),
        keep_patterns=keep_patterns,
        closed_unmerged_days=options.closed_unmerged_days,
    )
    by_reason: dict[str, int] = {}
    for candidate in candidates:
        by_reason[candidate.reason] = by_reason.get(candidate.reason, 0) + 1

    selected = candidates[: max(options.max_delete, 0)]
    outcomes: dict[str, str] = {}
    blocked_message = ""
    if options.delete:
        consecutive_refusals = 0
        for candidate in selected:
            result = run(["gh", "api", "-X", "DELETE", ref_api_path(api, candidate.branch)], check=False)
            if result.returncode == 0:
                outcomes[candidate.branch] = "deleted"
                consecutive_refusals = 0
                continue
            message = (result.stderr or result.stdout).strip().splitlines()[-1:] or ["unknown error"]
            outcomes[candidate.branch] = f"failed: {message[0]}"
            if "rule" in message[0].lower() or "protected" in message[0].lower():
                consecutive_refusals += 1
                if consecutive_refusals >= RULE_REFUSAL_LIMIT:
                    blocked_message = message[0]
                    break
            else:
                consecutive_refusals = 0

    deleted = sum(1 for outcome in outcomes.values() if outcome == "deleted")
    failed = sum(1 for outcome in outcomes.values() if outcome.startswith("failed"))
    lines = [
        "## Branch cleanup",
        f"Remote branches: {len(heads)}",
        f"Eligible for deletion: {len(candidates)} "
        + "(" + ", ".join(f"{reason}: {count}" for reason, count in sorted(by_reason.items())) + ")",
    ]
    if options.delete:
        lines.append(f"Deleted: {deleted}; failed: {failed}; left for a later run: {len(candidates) - len(outcomes)}")
    else:
        lines.append("Dry run: nothing deleted.")
    if blocked_message:
        lines.append(
            f"Stopped after {RULE_REFUSAL_LIMIT} consecutive refusals by repository rules: {blocked_message}. "
            "A ruleset or branch protection blocks branch deletion for this workflow's token."
        )
    summary = "\n\n".join(lines)
    print(summary)
    if summary_path := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary_path, "a", encoding="utf-8") as handle:
            handle.write(summary + "\n")

    if options.report:
        options.report.parent.mkdir(parents=True, exist_ok=True)
        with options.report.open("w", encoding="utf-8") as handle:
            handle.write("branch\tsha\treason\tpull\toutcome\n")
            for candidate in candidates:
                outcome = outcomes.get(candidate.branch, "not attempted" if options.delete else "dry run")
                handle.write(f"{candidate.branch}\t{candidate.sha}\t{candidate.reason}\t{candidate.pull or ''}\t{outcome}\n")

    return 1 if blocked_message else 0


if __name__ == "__main__":
    sys.exit(main())
