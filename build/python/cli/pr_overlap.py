"""Read-only check of the current change against other open pull requests.

`buildctl.py pr-overlap` automates two publication rules that were otherwise answered by hand,
one API call per open pull request:

* CLAUDE.md / AGENTS.md rule 11: before opening a PR, list open PRs touching the same
  `src/<Project>/` directory and either build on that branch or name it under `Overlaps`.
* Rule 13: a PR that removes a package, type, or code pattern must check open PR branches for new
  uses of what it removes.

It also reports a migration number this branch and an open pull request both claim under different
file names, which Git merges without a conflict.

The command compares the files this branch changes (committed since the merge base plus the
working tree) with the files each open pull request changes, and scans the lines those pull
requests add for names this branch removes. It prints a ready-to-paste `Overlaps:` line.

Nothing is written to GitHub, the checkout, the index, refs or configuration. Pull-request data
comes from `gh api` when the GitHub CLI is available, otherwise from the REST API with a token
read from GH_TOKEN or GITHUB_TOKEN (never printed), or from a saved JSON file (`--pulls-json`).
Removed-name detection is a textual heuristic over diffs: a clean result is evidence, not proof,
and a branch must still merge current main and pass CI before merging (rule 13).
"""
from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.error
import urllib.request
from pathlib import Path, PurePosixPath

SCHEMA_VERSION = 1
DEFAULT_MAX_PRS = 100
MAX_FILE_PAGES = 30  # GitHub returns at most 3000 files per pull request
REQUEST_TIMEOUT_SECONDS = 30
API_ROOT = "https://api.github.com"
TYPE_DECLARATION = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|internal|private|protected|file|static|sealed|abstract|partial|readonly|"
    r"ref|unsafe|new)\s+)*(?:class|record(?:\s+(?:struct|class))?|interface|enum|struct)\s+([A-Z][A-Za-z0-9_]{3,})")
FSHARP_TYPE_DECLARATION = re.compile(r"^\s*(?:and|type)\s+(?:private\s+|internal\s+)?([A-Z][A-Za-z0-9_]{3,})\b")
PACKAGE_VERSION = re.compile(r"<PackageVersion\s+Include=\"([^\"]+)\"")
SOURCE_SUFFIXES = (".cs", ".fs", ".fsi")
# A package is "used" only where it is referenced; `using` lines that share a package's namespace
# (System.Net.Http.Json, for example) are not package references.
PACKAGE_REFERENCE_SUFFIXES = (".csproj", ".fsproj", ".vbproj", ".props", ".targets")
REPOSITORY = re.compile(r"github\.com[:/]+([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$")
SAFE_REPOSITORY = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*$")


class OverlapError(ValueError):
    """A precondition (repository, base ref, data source) prevents producing a report."""


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "pr-overlap",
        help="List open PRs touching the same src/<Project>/ directories and new uses of removed names (read-only)",
    )
    parser.add_argument("--base", default="origin/main", help="Ref the pull request targets (default: origin/main)")
    parser.add_argument("--repo", help="owner/name on GitHub (default: derived from the origin remote)")
    parser.add_argument("--pulls-json", type=Path,
                        help="Read open pull requests from this file instead of GitHub (see --save-pulls)")
    parser.add_argument("--save-pulls", type=Path,
                        help="Also save the fetched open pull requests and their files to this JSON file")
    parser.add_argument("--max-prs", type=int, default=DEFAULT_MAX_PRS,
                        help=f"Inspect at most this many open pull requests (default {DEFAULT_MAX_PRS})")
    parser.add_argument("--committed-only", action="store_true",
                        help="Ignore uncommitted working-tree changes")
    parser.add_argument("--json", action="store_true", help="Emit the structured report as JSON")
    parser.add_argument("--output", type=Path, help="Also write the JSON report to this file")
    parser.add_argument("--fail-on-overlap", action="store_true",
                        help="Exit 1 when an overlap or a new use of a removed name is found")


# ---------------------------------------------------------------------------
# Local change
# ---------------------------------------------------------------------------

def _git(root: Path, *arguments: str, check: bool = True) -> str:
    result = subprocess.run(["git", *arguments], cwd=root, capture_output=True, text=True,
                            encoding="utf-8", errors="replace", check=False)
    if check and result.returncode != 0:
        raise OverlapError(f"git {arguments[0]} failed: {result.stderr.strip()}")
    return result.stdout if result.returncode == 0 else ""


def _names(root: Path, *arguments: str) -> list[str]:
    output = subprocess.run(["git", *arguments], cwd=root, capture_output=True, check=False)
    return [name for name in output.stdout.decode("utf-8", "replace").split("\0") if name]


def area_of(path: str) -> str | None:
    """The rule-11 unit for a path: `src/<Project>`, else None (other paths compare file by file)."""
    parts = PurePosixPath(path).parts
    if len(parts) >= 3 and parts[0] == "src":
        return f"{parts[0]}/{parts[1]}"
    return None


def removed_names(diff_text: str) -> dict[str, list[str]]:
    """Types and central packages a unified diff removes and does not add back.

    A name counts as removed only when a deleted line declares it and no added line in the same
    diff declares it again (renames across files and moved declarations are not removals).
    """
    removed_types: set[str] = set()
    added_types: set[str] = set()
    removed_packages: set[str] = set()
    added_packages: set[str] = set()
    current = ""
    for line in diff_text.splitlines():
        if line.startswith("+++ ") or line.startswith("--- "):
            if line.startswith("+++ "):
                current = line[6:] if line.startswith("+++ b/") else current
            elif line.startswith("--- a/"):
                current = line[6:]
            continue
        if not line or line[0] not in "+-":
            continue
        sign, body = line[0], line[1:]
        if current.endswith(SOURCE_SUFFIXES):
            pattern = FSHARP_TYPE_DECLARATION if current.endswith((".fs", ".fsi")) else TYPE_DECLARATION
            match = pattern.match(body)
            if match:
                (removed_types if sign == "-" else added_types).add(match.group(1))
        elif PurePosixPath(current).name == "Directory.Packages.props":
            for name in PACKAGE_VERSION.findall(body):
                (removed_packages if sign == "-" else added_packages).add(name)
    return {"types": sorted(removed_types - added_types), "packages": sorted(removed_packages - added_packages)}


def declared_types(root: Path, names: list[str], tree: str | None = None) -> set[str]:
    """Which of these type names a source file declares, in the working tree or in a Git tree.

    Whole lines are matched as declarations, so a string or comment such as `"record Money("` does
    not count.
    """
    alternatives = "|".join(re.escape(name) for name in names)
    pattern = (r"(class|record|interface|enum|struct|type|and)[[:space:]]+((class|struct|private|internal)[[:space:]]+)?"
               rf"({alternatives})([^A-Za-z0-9_]|$)")
    output = _git(root, "grep", *([] if tree else ["--untracked"]), "-h", "-E", pattern, *([tree] if tree else []),
                  "--", "*.cs", "*.fs", "*.fsi", check=False)
    declared: set[str] = set()
    for line in output.splitlines():
        for declaration in (TYPE_DECLARATION, FSHARP_TYPE_DECLARATION):
            match = declaration.match(line)
            if match:
                declared.add(match.group(1))
    return declared


def still_declared(root: Path, removed: dict[str, list[str]]) -> dict[str, list[str]]:
    """Drop names the working tree still declares (partial types, a declaration moved elsewhere)."""
    remaining = dict(removed)
    if removed["types"]:
        declared = declared_types(root, removed["types"])
        remaining["types"] = [name for name in removed["types"] if name not in declared]
    if removed["packages"]:
        present: set[str] = set()
        for props in _names(root, "ls-files", "-z", "--", "Directory.Packages.props", "*/Directory.Packages.props"):
            try:
                present |= set(PACKAGE_VERSION.findall((root / props).read_text(encoding="utf-8")))
            except OSError:
                continue
        remaining["packages"] = [name for name in removed["packages"] if name not in present]
    return remaining


def local_change(root: Path, base: str, *, committed_only: bool) -> dict:
    if not base or base.startswith("-") or any(char in base for char in "\0\n\r"):
        raise OverlapError("--base must be a ref name, not an option")
    if not _git(root, "rev-parse", "--verify", "-q", f"{base}^{{commit}}", check=False):
        raise OverlapError(f"base ref {base!r} not found; run `git fetch origin main` or pass --base")
    merge_base = _git(root, "merge-base", "HEAD", base, check=False).strip()
    if not merge_base:
        raise OverlapError(f"HEAD shares no history with {base!r}")
    committed = set(_names(root, "diff", "--name-only", "-z", f"{merge_base}..HEAD"))
    paths = set(committed)
    if committed_only:
        diff_text = _git(root, "diff", "--no-color", "--no-ext-diff", "-U0", f"{merge_base}..HEAD")
    else:
        paths |= set(_names(root, "diff", "--name-only", "-z", merge_base))
        paths |= set(_names(root, "ls-files", "--others", "--exclude-standard", "-z"))
        # Diff the working tree against the merge base so uncommitted removals count too.
        diff_text = _git(root, "diff", "--no-color", "--no-ext-diff", "-U0", merge_base)
    return {
        "mergeBase": merge_base,
        "head": _git(root, "rev-parse", "HEAD").strip(),
        "branch": _git(root, "symbolic-ref", "--short", "-q", "HEAD", check=False).strip() or None,
        "paths": sorted(paths),
        "uncommittedPaths": sorted(paths - committed),
        "removed": still_declared(root, removed_names(diff_text)),
    }


# ---------------------------------------------------------------------------
# Open pull requests
# ---------------------------------------------------------------------------

def repository_from_remote(root: Path) -> str:
    url = _git(root, "remote", "get-url", "origin", check=False).strip()
    match = REPOSITORY.search(url) or re.search(r"/git/([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$", url)
    if not match:
        raise OverlapError("could not derive owner/name from the origin remote; pass --repo owner/name")
    return f"{match.group(1)}/{match.group(2)}"


def _redact(text: str) -> str:
    for name in ("GH_TOKEN", "GITHUB_TOKEN"):
        value = os.environ.get(name)
        if value and len(value) >= 8:
            text = text.replace(value, "[redacted]")
    return re.sub(r"(gh[pousr]_|github_pat_)[A-Za-z0-9_]{8,}", r"\1[redacted]", text)


class GitHubSource:
    """Minimal read-only GitHub REST client: `gh api` when available, else urllib."""

    def __init__(self, repo: str) -> None:
        if not SAFE_REPOSITORY.match(repo):
            raise OverlapError(f"--repo must look like owner/name, not {repo!r}")
        self.repo = repo
        self.gh = shutil.which("gh")
        self.token = os.environ.get("GH_TOKEN") or os.environ.get("GITHUB_TOKEN")
        self.requests = 0

    def get(self, path: str):
        self.requests += 1
        if self.gh:
            result = subprocess.run([self.gh, "api", "-X", "GET", path], capture_output=True, text=True,
                                    encoding="utf-8", errors="replace", timeout=REQUEST_TIMEOUT_SECONDS, check=False)
            if result.returncode != 0:
                raise OverlapError(f"gh api {path.split('?')[0]} failed: {_redact(result.stderr.strip())[:300]}")
            return json.loads(result.stdout or "null")
        request = urllib.request.Request(f"{API_ROOT}/{path}", headers={
            "Accept": "application/vnd.github+json", "User-Agent": "meridian-buildctl-pr-overlap"})
        if self.token:
            request.add_header("Authorization", f"Bearer {self.token}")
        try:
            with urllib.request.urlopen(request, timeout=REQUEST_TIMEOUT_SECONDS) as response:  # noqa: S310 - fixed https host
                return json.loads(response.read().decode("utf-8"))
        except (urllib.error.URLError, TimeoutError, ValueError) as exc:
            hint = "" if self.token else " (no gh CLI and no GH_TOKEN/GITHUB_TOKEN; private repositories need one)"
            raise OverlapError(f"GitHub request for {path.split('?')[0]} failed: {_redact(str(exc))}{hint}") from exc

    def open_pulls(self, max_prs: int) -> list[dict]:
        pulls: list[dict] = []
        page = 1
        while len(pulls) < max_prs:
            batch = self.get(f"repos/{self.repo}/pulls?state=open&per_page=100&page={page}")
            if not isinstance(batch, list) or not batch:
                break
            pulls.extend(batch)
            if len(batch) < 100:
                break
            page += 1
        result = []
        for pull in pulls[:max_prs]:
            number = int(pull["number"])
            files: list[dict] = []
            for file_page in range(1, MAX_FILE_PAGES + 1):
                batch = self.get(f"repos/{self.repo}/pulls/{number}/files?per_page=100&page={file_page}")
                if not isinstance(batch, list) or not batch:
                    break
                files.extend({key: item.get(key) for key in ("filename", "previous_filename", "status", "patch")}
                             for item in batch)
                if len(batch) < 100:
                    break
            result.append({
                "number": number,
                "title": pull.get("title", ""),
                "draft": bool(pull.get("draft")),
                "headRef": (pull.get("head") or {}).get("ref"),
                "baseRef": (pull.get("base") or {}).get("ref"),
                "url": pull.get("html_url"),
                "files": files,
            })
        return result


def load_pulls(path: Path) -> list[dict]:
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise OverlapError(f"could not read --pulls-json {path}: {exc}") from exc
    pulls = data.get("pulls") if isinstance(data, dict) else data
    if not isinstance(pulls, list) or not all(isinstance(item, dict) and "number" in item for item in pulls):
        raise OverlapError(f"--pulls-json {path} must hold a list of pull requests with numbers and files")
    return pulls


# ---------------------------------------------------------------------------
# Analysis
# ---------------------------------------------------------------------------

def added_lines(patch: str | None) -> list[str]:
    if not patch:
        return []
    return [line[1:] for line in patch.splitlines() if line.startswith("+") and not line.startswith("+++")]


def generated_policy(root: Path) -> tuple[set[str], tuple[str, ...]]:
    """Generated outputs from the maintained-generation policy; nearly every PR rewrites them."""
    if str(Path(__file__).resolve().parent) not in sys.path:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
    from push_readiness import generated_paths
    return generated_paths(root)


def analyse(change: dict, pulls: list[dict], generated: tuple[set[str], tuple[str, ...]] = (set(), ())) -> dict:
    files_policy, trees_policy = generated
    mine = {path for path in change["paths"] if path not in files_policy and not path.startswith(trees_policy)}
    my_areas = {area for area in map(area_of, mine) if area}
    removed = change["removed"]
    patterns = [(kind, name, re.compile(rf"(?<![A-Za-z0-9_.]){re.escape(name)}(?![A-Za-z0-9_])"))
                for kind, names in (("type", removed["types"]), ("package", removed["packages"])) for name in names]
    overlaps, conflicts, skipped = [], [], []
    for pull in pulls:
        if change.get("branch") and pull.get("headRef") == change["branch"]:
            skipped.append({"number": pull["number"], "reason": "this branch's own pull request"})
            continue
        files = pull.get("files") or []
        their_paths = set()
        for item in files:
            their_paths.add(item.get("filename") or "")
            if item.get("previous_filename"):
                their_paths.add(item["previous_filename"])
        their_paths.discard("")
        shared_areas = sorted(my_areas & {area for area in map(area_of, their_paths) if area})
        shared_files = sorted(mine & their_paths)
        if shared_areas or shared_files:
            overlaps.append({"number": pull["number"], "title": pull.get("title", ""), "draft": bool(pull.get("draft")),
                             "headRef": pull.get("headRef"), "url": pull.get("url"),
                             "areas": shared_areas, "files": shared_files})
        if not patterns:
            continue
        uses = []
        unreadable = []
        for item in files:
            name = item.get("filename") or ""
            if item.get("status") == "removed":
                continue
            if item.get("patch") is None and item.get("status") != "renamed":
                unreadable.append(name)
                continue
            text = "\n".join(added_lines(item.get("patch")))
            for kind, removed_name, pattern in patterns:
                if kind == "package" and not name.endswith(PACKAGE_REFERENCE_SUFFIXES):
                    continue
                if pattern.search(text):
                    uses.append({"kind": kind, "name": removed_name, "file": name})
        if uses or (unreadable and any(n.endswith(SOURCE_SUFFIXES + PACKAGE_REFERENCE_SUFFIXES) for n in unreadable)):
            conflicts.append({"number": pull["number"], "title": pull.get("title", ""), "headRef": pull.get("headRef"),
                              "uses": uses, "patchUnavailable": sorted(unreadable)[:20]})
    return {"overlaps": overlaps, "removalConflicts": conflicts, "skipped": skipped}


def migration_review(root: Path, base: str, paths: list[str], pulls: list[dict], branch: str | None) -> dict:
    """Migration numbers this branch claims that the base or an open pull request also claims."""
    if str(Path(__file__).resolve().parent) not in sys.path:
        sys.path.insert(0, str(Path(__file__).resolve().parent))
    import migration_numbers
    try:
        reservations = (root / migration_numbers.RESERVATIONS).read_text(encoding="utf-8")
        sets = migration_numbers.migration_sets(
            (root / migration_numbers.REGISTRY).read_text(encoding="utf-8"), reservations)
    except (OSError, ValueError, KeyError):
        return {"collisions": [], "lines": []}
    on_base = set(_names(root, "ls-tree", "-r", "--name-only", "-z", base, "--", *(item["directory"] for item in sets)))
    mine = [path for path in paths if path not in on_base and (root / path).is_file() and migration_numbers.number_of(path, sets)]
    if not mine:
        return {"collisions": [], "lines": []}
    claimed = {(item["id"], number) for item, number in (migration_numbers.number_of(path, sets) for path in mine)}
    added = {"this branch": mine}
    for pull in pulls:
        if branch and pull.get("headRef") == branch:
            continue
        added[f"#{pull['number']}"] = [
            name for item in pull.get("files") or [] if item.get("status") in ("added", "renamed", "copied")
            for name in [item.get("filename") or ""]
            if (found := migration_numbers.number_of(name, sets)) and (found[0]["id"], found[1]) in claimed]
    result = migration_numbers.review(sorted(on_base), added, sets, migration_numbers.unavailable_numbers(reservations))
    # Free numbers and landing order need every open migration; `landing` has them, this subset does not.
    result.update(nextFree={}, landingOrder={},
                  belowHighest=[row for row in result["belowHighest"] if row["by"] == "this branch"])
    return {"collisions": result["collisions"], "belowHighest": result["belowHighest"], "lines": migration_numbers.render(result)}


def overlaps_line(overlaps: list[dict]) -> str:
    if not overlaps:
        return "- Overlaps: none"
    parts = []
    for item in overlaps:
        scope = ", ".join(item["areas"][:3]) or ", ".join(item["files"][:2])
        parts.append(f"#{item['number']} ({scope})")
    return "- Overlaps: " + "; ".join(parts)


def build_report(root: Path, base: str, pulls: list[dict], *, source: str, repo: str | None,
                 committed_only: bool = False, requests: int | None = None) -> dict:
    change = local_change(root, base, committed_only=committed_only)
    analysis = analyse(change, pulls, generated_policy(root))
    removed = change["removed"]
    migrations = migration_review(root, base, change["paths"], pulls, change["branch"])
    status = "attention" if analysis["overlaps"] or analysis["removalConflicts"] or migrations["lines"] else "clear"
    report = {
        "schemaVersion": SCHEMA_VERSION,
        "base": base,
        "mergeBase": change["mergeBase"],
        "head": change["head"],
        "branch": change["branch"],
        "repository": repo,
        "source": source,
        "githubRequests": requests,
        "pullsInspected": len(pulls) - len(analysis["skipped"]),
        "changedPaths": len(change["paths"]),
        "uncommittedPaths": len(change["uncommittedPaths"]),
        "areas": sorted({area for area in map(area_of, change["paths"]) if area}),
        "removed": removed,
        **analysis,
        "migrationNumbers": migrations,
        "overlapsLine": overlaps_line(analysis["overlaps"]),
        "status": status,
        "policy": ("Read-only and advisory. Overlap means another open PR changes the same src/<Project>/ "
                   "directory or the same non-generated file: build on its branch or name it under Overlaps "
                   "(rule 11). Removed-name detection is textual; a PR that removes a package, type or pattern "
                   "must still merge current main and get a green run immediately before merging (rule 13)."),
    }
    return report


def render(report: dict) -> str:
    lines = [f"PR overlap for {report['branch'] or 'detached HEAD'} vs {report['base']} "
             f"({report['changedPaths']} changed path(s), {report['uncommittedPaths']} uncommitted; "
             f"{report['pullsInspected']} open PR(s) from {report['source']}): {report['status'].upper()}"]
    lines.append("Areas this change touches: " + (", ".join(report["areas"]) or "(none under src/)"))
    lines.append("")
    if report["overlaps"]:
        lines.append("Open PRs touching the same project directories or files (rule 11):")
        for item in report["overlaps"]:
            draft = " [draft]" if item["draft"] else ""
            lines.append(f"  #{item['number']}{draft} {item['headRef']}: {item['title']}")
            if item["areas"]:
                lines.append(f"      areas: {', '.join(item['areas'])}")
            if item["files"]:
                shown = ", ".join(item["files"][:5]) + (f" (+{len(item['files']) - 5} more)" if len(item["files"]) > 5 else "")
                lines.append(f"      same files: {shown}")
        lines.append("  -> Build on that branch, or name it under Overlaps in the PR body.")
    else:
        lines.append("No open PR touches the same project directories or files.")
    lines.append("")
    removed = report["removed"]
    if removed["types"] or removed["packages"]:
        names = [f"type {name}" for name in removed["types"]] + [f"package {name}" for name in removed["packages"]]
        shown = ", ".join(names[:12]) + (f" (+{len(names) - 12} more)" if len(names) > 12 else "")
        lines.append(f"This change removes: {shown}")
        if report["removalConflicts"]:
            lines.append("Open PRs that add uses of removed names, or whose diff could not be read (rule 13):")
            for item in report["removalConflicts"]:
                lines.append(f"  #{item['number']} {item['headRef']}: {item['title']}")
                for use in item["uses"][:10]:
                    lines.append(f"      adds {use['kind']} {use['name']} in {use['file']}")
                if item["patchUnavailable"]:
                    lines.append(f"      diff not returned by GitHub (large/binary); inspect: {', '.join(item['patchUnavailable'][:5])}")
        else:
            lines.append("No open PR adds a use of a removed name (textual check of added lines).")
        lines.append("  -> Rule 13: merge current main and get a green run immediately before merging.")
    else:
        lines.append("This change removes no type declarations or central package versions.")
    if report.get("migrationNumbers", {}).get("lines"):
        lines += ["", "Migration numbers:", *report["migrationNumbers"]["lines"],
                  "  -> Renumber the migration that has not merged; `buildctl.py landing` prints the next free number."]
    lines.append("")
    lines.append("PR body line:")
    lines.append("  " + report["overlapsLine"])
    lines.append("")
    lines.append(report["policy"])
    return "\n".join(lines) + "\n"


def _write_json(path: Path, content: str, root: Path) -> None:
    output = path if path.is_absolute() else Path.cwd() / path
    resolved = output.resolve()
    if resolved.is_relative_to(root) and _git(
            root, "ls-files", "--error-unmatch", "--", resolved.relative_to(root).as_posix(), check=False):
        raise OverlapError(f"{path} is tracked; refusing to overwrite it")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(content, encoding="utf-8")


def cmd_pr_overlap(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        root = Path(_git(Path(repo_root), "rev-parse", "--show-toplevel").strip()).resolve()
        if args.max_prs < 1:
            raise OverlapError("--max-prs must be at least 1")
        requests = None
        if args.pulls_json:
            pulls = load_pulls(args.pulls_json)[: args.max_prs]
            repo, source = args.repo, f"file {args.pulls_json}"
        else:
            repo = args.repo or repository_from_remote(root)
            client = GitHubSource(repo)
            pulls = client.open_pulls(args.max_prs)
            requests = client.requests
            source = "gh api" if client.gh else "GitHub REST"
            if args.save_pulls:
                _write_json(args.save_pulls, json.dumps({"repository": repo, "pulls": pulls}, indent=2) + "\n", root)
        report = build_report(root, args.base, pulls, source=source, repo=repo,
                              committed_only=args.committed_only, requests=requests)
        content = json.dumps(report, indent=2) + "\n"
        if args.output:
            _write_json(args.output, content, root)
    except (OverlapError, OSError, subprocess.TimeoutExpired) as exc:
        print(f"pr-overlap: {_redact(str(exc))}", file=sys.stderr)
        return 2
    print(content if args.json else render(report), end="")
    if args.fail_on_overlap and report["status"] != "clear":
        return 1
    return 0
