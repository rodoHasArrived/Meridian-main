"""Read-only prediction of whether a push will pass Meridian's local publication checks.

`buildctl.py push-readiness` answers, before `git push`, the questions a developer or agent
otherwise answers by trial and error: will the tracked pre-push hook block on stale generated
files or whitespace, is the branch publishable, are the hooks installed, does the PR stay under
the hand-authored file budget, and which focused checks cover the change. With --open-prs (or
--pulls-json) it also runs the read-only `pr-overlap` comparison with other open pull requests.

Nothing here edits files, the index, refs or configuration. The only side effect is that
comparing the working tree with the regeneration stamp may write unreferenced Git objects,
exactly as `buildctl.py regen` does. `--run-pre-push` executes the tracked `.githooks/pre-push`
hook, which is itself read-only. `--merge-preview` runs CI's source-only checks on the merge with the
base, which is what a pull request run tests. Command output is never stored in the report.

Focused checks are recommendations, not complete validation: Meridian CI / quality-gate stays
the authoritative merge gate.
"""
from __future__ import annotations

import argparse
import json
import os
import shlex
import shutil
import subprocess
import tempfile
from pathlib import Path, PurePosixPath

STAMP = "artifacts/maintained-generation/stamp.json"
POLICY = "build/scripts/maintained-generation-outputs.json"
# Must match the regen trigger paths in .githooks/pre-push.
GENERATOR_INPUTS = ("src", "docs", "tests", "build", ".github")
PROTECTED_BRANCHES = {"main", "master"}
HAND_AUTHORED_FILE_BUDGET = 80  # CLAUDE.md critical rule 12
ZERO_SHA = "0" * 40
STATUSES = ("pass", "info", "attention", "blocked")
TRACKED_HOOKS = ("pre-commit", "pre-push", "post-merge")


class ReadinessError(ValueError):
    """A precondition (repository, base ref) prevents producing a report."""


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "push-readiness",
        help="Predict pre-push hook results and publication readiness without changing anything",
    )
    parser.add_argument("--base", default="origin/main", help="Ref the pull request targets (default: origin/main)")
    parser.add_argument("--json", action="store_true", help="Emit the structured report as JSON")
    parser.add_argument("--output", type=Path, help="Also write the JSON report to this file")
    parser.add_argument("--run-pre-push", action="store_true",
                        help="Also run the tracked .githooks/pre-push hook against HEAD (read-only)")
    parser.add_argument("--merge-preview", action="store_true",
                        help="Also check the merge with --base: conflicts, CI's source checks, and types one side "
                             "removes while the other uses them, stale generated files (about 30 s; fetch the base first)")
    parser.add_argument("--no-recommendations", action="store_true",
                        help="Skip focused validation recommendations (faster)")
    parser.add_argument("--open-prs", action="store_true",
                        help="Also compare the change with open pull requests on GitHub (rules 11 and 13; read-only network call)")
    parser.add_argument("--pulls-json", type=Path,
                        help="Compare with open pull requests saved by `pr-overlap --save-pulls` instead of fetching")


def _git(root: Path, *arguments: str, check: bool = True, env: dict | None = None) -> str:
    result = subprocess.run(["git", *arguments], cwd=root, capture_output=True, text=True,
                            encoding="utf-8", errors="replace", env=env, check=False)
    if check and result.returncode != 0:
        raise ReadinessError(f"git {arguments[0]} failed: {result.stderr.strip()}")
    return result.stdout.strip() if result.returncode == 0 else ""


def _names(root: Path, *arguments: str) -> list[str]:
    output = subprocess.run(["git", *arguments], cwd=root, capture_output=True, check=False)
    return [name for name in output.stdout.decode("utf-8", "replace").split("\0") if name]


def check_hooks(root: Path, check) -> None:
    """Use Git's effective hook directory, including worktree and command overrides."""
    result = subprocess.run(
        ["git", "rev-parse", "--path-format=absolute", "--git-path", "hooks"],
        cwd=root, capture_output=True, check=False,
    )
    remedy = "bash scripts/dev/install-git-hooks.sh --check"
    tracked_dir = root / ".githooks"
    effective = Path(os.fsdecode(result.stdout.removesuffix(b"\n")))
    active = False
    if result.returncode == 0 and result.stdout:
        try:
            active = effective.samefile(tracked_dir)
        except OSError:
            pass
    if not active:
        check("hooks", "attention", "Git does not resolve its active hooks to this checkout's .githooks", remedy)
        return

    inactive = []
    for name in TRACKED_HOOKS:
        hook = tracked_dir / name
        if tracked_dir.is_symlink() or hook.is_symlink() or not hook.is_file() or not os.access(hook, os.X_OK):
            inactive.append(name)
    if inactive:
        check("hooks", "attention", "Missing, symlinked or non-executable tracked hooks: " + ", ".join(inactive), remedy)
    else:
        check("hooks", "pass", "Tracked hooks are active in this checkout")


def working_tree_snapshot(root: Path) -> str:
    """Tree id the working tree would commit as, using a temporary index.

    Mirrors working_tree_snapshot in build/scripts/run-maintained-generation.py, which writes
    the stamp; tests assert both functions agree.
    """
    with tempfile.TemporaryDirectory(prefix="meridian-push-readiness-") as temp:
        environment = dict(os.environ, GIT_INDEX_FILE=str(Path(temp) / "index"))
        _git(root, "read-tree", "HEAD", env=environment)
        _git(root, "add", "--all", "--", ".", env=environment)
        return _git(root, "write-tree", env=environment)


def pushed_range_base(root: Path) -> tuple[str | None, str]:
    """Return (base, description) for the commits the pre-push hook would inspect.

    Mirrors .githooks/pre-push: the remote tip when known (the upstream here), else the parent
    of the oldest commit not on any remote-tracking ref. None means nothing new to push.
    """
    upstream = _git(root, "rev-parse", "--verify", "-q", "@{upstream}", check=False)
    if upstream:
        name = _git(root, "rev-parse", "--abbrev-ref", "@{upstream}", check=False)
        if _git(root, "rev-parse", "HEAD") == upstream:
            return None, f"HEAD matches {name}"
        return upstream, f"commits after {name}"
    new = _git(root, "rev-list", "--reverse", "HEAD", "--not", "--remotes", check=False).split()
    if not new:
        return None, "HEAD is already on a remote-tracking ref"
    parent = _git(root, "rev-parse", "--verify", "-q", f"{new[0]}^", check=False)
    empty_tree = subprocess.run(["git", "hash-object", "-t", "tree", "--stdin"], cwd=root, input=b"",
                                capture_output=True, check=True).stdout.decode("ascii").strip()
    return (parent or empty_tree), f"{len(new)} commit(s) not on any remote"


def generated_paths(root: Path) -> tuple[set[str], tuple[str, ...]]:
    try:
        policy = json.loads((root / POLICY).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return set(), ()
    files = set(policy.get("whole_files", [])) | set(policy.get("hybrid_files", {})) | set(policy.get("protected_suffixes", {}))
    trees = tuple(tree.rstrip("/") + "/" for tree in policy.get("whole_trees", []))
    return files, trees


def _read_stamp(root: Path) -> str | None:
    try:
        tree = json.loads((root / STAMP).read_text(encoding="utf-8")).get("tree")
    except (OSError, ValueError, AttributeError):
        return None
    return tree if isinstance(tree, str) and tree else None


def gated_check(gated: dict | None, check, local: dict | None = None) -> None:
    """Report database/Docker-gated tests that reference the change and whether they run here."""
    if not gated or not gated.get("classes"):
        return
    from validation_plan import _gated_tests_module
    module = _gated_tests_module()
    local = module.availability() if local is None else local
    classes = [c for c in gated["classes"] if c.get("kind") in ("database", "docker")]
    if not classes:
        return
    skipping = [c for c in classes if not module.runs_here(c["kind"], c["variables"], None, local)]
    tests = sum(c["tests"] for c in classes)
    rehearsal = next(iter(gated.get("rehearsals") or []), None)
    remedy = shlex.join(rehearsal["argv"]) if rehearsal else "python build/python/cli/buildctl.py gated-tests --base origin/main"
    if gated.get("unlaned"):
        check("gated-tests", "attention",
              f"{len(gated['unlaned'])} database-gated class(es) referencing the change run in no hosted lane: "
              + ", ".join(gated["unlaned"][:3]),
              "Add [Trait(\"Category\", \"Integration\")] so integration-gate runs them, and run them locally: " + remedy)
    elif skipping:
        check("gated-tests", "attention",
              f"{tests} database-gated test(s) in {len(classes)} class(es) reference the change and skip on this machine "
              "(no Docker or connection string); a local pass did not exercise them",
              remedy)
    else:
        check("gated-tests", "info",
              f"{tests} database-gated test(s) in {len(classes)} class(es) reference the change; a database is available "
              "here, so a focused run executes them", remedy)


def overlap_check(root: Path, base: str, pulls: list[dict], source: str, check) -> dict:
    """Add the rule 11/13 open-PR comparison from pr_overlap as one readiness check."""
    from pr_overlap import build_report
    overlap = build_report(root, base, pulls, source=source, repo=None, committed_only=True)
    conflicts = [f"#{item['number']}" for item in overlap["removalConflicts"]]
    if conflicts:
        check("pr-overlap", "attention",
              f"Open PR(s) {', '.join(conflicts)} add uses of names this change removes, or their diff could not be read",
              "python build/python/cli/buildctl.py pr-overlap; rule 13: merge current main and get a green run before merging")
    elif overlap["overlaps"]:
        check("pr-overlap", "attention",
              f"{len(overlap['overlaps'])} open PR(s) touch the same src/<Project>/ directories or files",
              f"Build on that branch, or put this in the PR body: {overlap['overlapsLine']}")
    else:
        check("pr-overlap", "pass", f"No overlap with {overlap['pullsInspected']} open PR(s) ({source})")
    return overlap


def inspect_push_readiness(root: Path, base: str = "origin/main", *, run_pre_push: bool = False,
                           recommendations: bool = True, pulls: list[dict] | None = None,
                           pulls_source: str = "", merge_preview: bool = False) -> dict:
    if not base or base.startswith("-") or any(char in base for char in "\0\n\r"):
        raise ReadinessError("--base must be a ref name, not an option")
    root = Path(_git(Path(root), "rev-parse", "--show-toplevel")).resolve()
    if not _git(root, "rev-parse", "--verify", "-q", "HEAD", check=False):
        raise ReadinessError("repository has no commits yet")
    if not _git(root, "rev-parse", "--verify", "-q", f"{base}^{{commit}}", check=False):
        raise ReadinessError(f"base ref {base!r} not found; run `git fetch origin main` or pass --base")
    merge_base = _git(root, "merge-base", "HEAD", base, check=False)
    if not merge_base:
        raise ReadinessError(f"HEAD shares no history with {base!r}")
    head = _git(root, "rev-parse", "HEAD")
    checks: list[dict] = []

    def check(check_id: str, status: str, detail: str, remedy: str = "") -> None:
        checks.append({"id": check_id, "status": status, "detail": detail, "remedy": remedy})

    # Branch
    branch = _git(root, "symbolic-ref", "--short", "-q", "HEAD", check=False)
    if not branch:
        check("branch", "attention", "HEAD is detached", "Create a branch before publishing: git switch -c claude/<task>")
    elif branch in PROTECTED_BRANCHES:
        check("branch", "blocked", f"On protected branch {branch!r}; it only changes through pull requests",
              "Move the work to a branch: git switch -c claude/<task> (or codex/<task>)")
    else:
        check("branch", "pass", f"On branch {branch!r}")

    # Commits ahead of base and the range the hook will inspect
    ahead = int(_git(root, "rev-list", "--count", f"{merge_base}..HEAD") or 0)
    range_base, range_detail = pushed_range_base(root)
    if ahead == 0:
        check("commits", "attention", f"No commits ahead of {base}", "Commit the change before pushing")
    else:
        check("commits", "pass" if range_base else "info", f"{ahead} commit(s) ahead of {base}; pre-push range: {range_detail}")

    # Working tree
    status_lines = [line for line in _git(root, "status", "--porcelain=v1", "--untracked-files=normal", check=False).splitlines() if line]
    untracked = sum(1 for line in status_lines if line.startswith("??"))
    tracked = len(status_lines) - untracked
    if status_lines:
        check("worktree", "attention",
              f"{tracked} modified and {untracked} untracked path(s) are not part of the push; "
              "pre-push ratchets read the working tree",
              "Commit what belongs in the push; leave unrelated work alone (it is never touched here)")
    else:
        check("worktree", "pass", "Working tree is clean")

    # Hooks
    check_hooks(root, check)

    # Generated-file freshness, as enforced by pre-push
    stamp_tree = _read_stamp(root)
    head_tree = _git(root, "rev-parse", "HEAD^{tree}")
    regen_remedy = "python build/python/cli/buildctl.py regen --fix, commit the result, then push"
    if range_base is None:
        check("generated-freshness", "info", "Nothing new to push; pre-push has nothing to check")
    elif not _names(root, "diff", "--name-only", "-z", range_base, "HEAD", "--", *GENERATOR_INPUTS):
        check("generated-freshness", "pass", "Pushed commits change no generator inputs; no stamp required")
    elif stamp_tree == head_tree:
        check("generated-freshness", "pass", "Regeneration stamp matches the HEAD tree")
    elif stamp_tree is None:
        check("generated-freshness", "blocked", f"Generator inputs changed and no regeneration stamp exists ({STAMP})", regen_remedy)
    elif status_lines and stamp_tree == working_tree_snapshot(root):
        check("generated-freshness", "blocked",
              "Regeneration matches the working tree, but those changes are not all committed",
              "Commit all regenerated and source changes (including untracked outputs), then push")
    else:
        check("generated-freshness", "blocked", "Regeneration stamp is from a different tree than HEAD", regen_remedy)

    # Whitespace check inputs
    sources = []
    if range_base is not None:
        sources = [path for path in _names(root, "diff", "--name-only", "--diff-filter=ACMR", "-z", range_base, "HEAD", "--", "*.cs", "*.vb")]
    if not sources:
        check("whitespace", "pass", "No pushed C#/VB changes; pre-push skips .NET formatting")
    elif shutil.which("dotnet") is None:
        check("whitespace", "blocked", f"{len(sources)} pushed C#/VB file(s) need the dotnet CLI, which is not on PATH",
              "Install the SDK from global.json, or rerun with --run-pre-push where dotnet is available")
    else:
        command = shlex.join(["dotnet", "format", "whitespace", "--folder", "--include", *(f"./{path}" for path in sources[:20])])
        hint = "see pre-push-run below" if run_pre_push else "run --run-pre-push to execute it now"
        check("whitespace", "info", f"pre-push will check {len(sources)} C#/VB file(s); {hint}",
              f"To fix: {command}" + (" ..." if len(sources) > 20 else ""))

    # Pull request size budget (CLAUDE.md rule 12)
    changed = _names(root, "diff", "--name-only", "-z", f"{merge_base}..HEAD")
    files, trees = generated_paths(root)
    generated = [path for path in changed if path in files or path.startswith(trees)]
    authored = len(changed) - len(generated)
    if authored > HAND_AUTHORED_FILE_BUDGET:
        check("pr-size", "attention",
              f"{authored} hand-authored file(s) changed (budget {HAND_AUTHORED_FILE_BUDGET}); {len(generated)} generated",
              "Split into stacked PRs and say in the body which part of the stack each is")
    else:
        check("pr-size", "pass", f"{authored} hand-authored and {len(generated)} generated file(s) changed vs {base}")

    preview = None
    behind = int(_git(root, "rev-list", "--count", f"HEAD..{base}") or 0)
    if behind and ahead and not merge_preview:
        check("base-position", "info", f"{behind} commit(s) behind {base}; a pull request run tests the merge, not this branch alone",
              "python build/python/cli/buildctl.py push-readiness --merge-preview")
    if merge_preview:
        import merge_preview as merging
        try:
            preview = merging.preview(root, base, generated=(files, trees))
            merging.add_checks(preview, base, check)
        except merging.MergePreviewError as exc:
            check("merge-preview", "attention", f"Not checked: {exc}")

    overlap = overlap_check(root, base, pulls, pulls_source, check) if pulls is not None else None

    report: dict = {
        "schemaVersion": 1,
        "base": base,
        "mergeBase": merge_base,
        "head": head,
        "branch": branch or None,
        "checks": checks,
        "recommendations": None,
        "overlapsLine": overlap["overlapsLine"] if overlap else None,
        "mergePreview": preview,
        "policy": ("Advisory and read-only. Focused checks are not complete validation; "
                   "Meridian CI / quality-gate and integration-gate remain the authoritative merge gates."),
    }

    if recommendations:
        try:
            from validation_plan import collect_changed_paths, recommend_validation
            plan = recommend_validation(root, collect_changed_paths(root, base))
            report["recommendations"] = {
                "checks": [{"command": shlex.join(item["argv"]), "reason": item["reason"]} for item in plan["checks"]],
                "coverageWarnings": plan["coverageWarnings"],
                "finalChecks": plan["requiredFinalChecks"],
            }
            gated_check(plan.get("gatedTests"), check)
        except (OSError, ValueError, ImportError) as exc:
            check("recommendations", "attention", f"Focused validation could not be computed: {exc}",
                  "python build/python/cli/buildctl.py recommend-validation --base " + shlex.quote(base))

    if run_pre_push:
        hook = root / ".githooks" / "pre-push"
        if range_base is None:
            check("pre-push-run", "info", "Nothing new to push; hook not run")
        elif hook.parent.is_symlink() or hook.is_symlink() or not hook.is_file():
            check("pre-push-run", "blocked", "Tracked .githooks/pre-push must be a regular file in this checkout")
        elif shutil.which("bash") is None:
            check("pre-push-run", "attention", "bash is not on PATH, so the hook could not be run here",
                  "On Windows, run from Git Bash; Git itself runs the hook with its bundled shell")
        else:
            ref = f"refs/heads/{branch}" if branch else "HEAD"
            remote_sha = range_base if _git(root, "rev-parse", "--verify", "-q", "@{upstream}", check=False) == range_base else ZERO_SHA
            stdin = f"{ref} {head} {ref} {remote_sha}\n"
            result = subprocess.run(["bash", str(hook), "origin", "push-readiness"], cwd=root, input=stdin,
                                    capture_output=True, text=True, encoding="utf-8", errors="replace", check=False)
            if result.returncode == 0:
                check("pre-push-run", "pass", "The tracked pre-push hook passed against HEAD")
            else:
                check("pre-push-run", "blocked", f"The tracked pre-push hook failed (exit {result.returncode}); its messages are shown above",
                      "Fix the reported issue, commit, and rerun")
            report["prePushExitCode"] = result.returncode
            report["_prePushOutput"] = (result.stdout + result.stderr).strip()

    worst = max((STATUSES.index(item["status"]) for item in checks), default=0)
    report["status"] = {3: "blocked", 2: "attention"}.get(worst, "ready")
    return report


def render(report: dict) -> str:
    lines = [f"Push readiness for {report['branch'] or 'detached HEAD'} "
             f"(base {report['base']} @ {report['mergeBase'][:10]}): {report['status'].upper()}"]
    for item in report["checks"]:
        detail = item["detail"].replace("\n", f"\n  {'':<11} {'':<20} ")
        lines.append(f"  [{item['status']:<9}] {item['id']:<20} {detail}")
        if item["remedy"] and item["status"] in ("attention", "blocked", "info"):
            lines.append(f"  {'':<11} {'':<20} -> {item['remedy']}")
    plan = report.get("recommendations")
    if plan:
        lines.append("")
        lines.append("Focused checks for this change (recommendations; not complete validation):")
        lines += [f"  {item['command']}  # {item['reason']}" for item in plan["checks"]] or ["  (none selected)"]
        lines += [f"  warning: {warning}" for warning in plan["coverageWarnings"]]
        finals = [(item.get("name") or shlex.join(item.get("argv", []))) + ("" if item.get("required", True) else " (optional)")
                  for item in plan["finalChecks"]]
        lines.append("Final checks: " + "; ".join(finals))
    if report.get("overlapsLine"):
        lines.append("")
        lines.append("PR body: " + report["overlapsLine"])
    lines.append("")
    lines.append(report["policy"])
    return "\n".join(lines) + "\n"


def cmd_push_readiness(args: argparse.Namespace, repo_root: Path) -> int:
    import sys
    from pr_overlap import GitHubSource, OverlapError, load_pulls, repository_from_remote
    try:
        pulls, source = None, ""
        if args.pulls_json:
            pulls, source = load_pulls(args.pulls_json), f"file {args.pulls_json}"
        elif args.open_prs:
            client = GitHubSource(repository_from_remote(Path(repo_root)))
            pulls, source = client.open_pulls(100), ("gh api" if client.gh else "GitHub REST")
        report = inspect_push_readiness(repo_root, args.base, run_pre_push=args.run_pre_push,
                                        recommendations=not args.no_recommendations,
                                        pulls=pulls, pulls_source=source, merge_preview=args.merge_preview)
    except (ReadinessError, OverlapError) as exc:
        print(f"push-readiness: {exc}", file=sys.stderr)
        return 2
    hook_output = report.pop("_prePushOutput", None)
    if hook_output and not args.json:
        print(hook_output)
        print()
    content = json.dumps(report, indent=2) + "\n"
    print(content if args.json else render(report), end="")
    if args.output:
        output = args.output if args.output.is_absolute() else Path.cwd() / args.output
        try:
            resolved, root = output.resolve(), Path(repo_root).resolve()
            if resolved.is_relative_to(root) and _git(
                    root, "ls-files", "--error-unmatch", "--", resolved.relative_to(root).as_posix(), check=False):
                print("push-readiness: --output may not overwrite a tracked file", file=sys.stderr)
                return 2
            output.parent.mkdir(parents=True, exist_ok=True)
            output.write_text(content, encoding="utf-8")
        except OSError as exc:
            print(f"push-readiness: could not write report: {exc}", file=sys.stderr)
            return 2
    return 1 if report["status"] == "blocked" else 0
