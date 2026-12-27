"""Check what a branch becomes once merged, before a pull request run does.

Meridian CI tests the merge of a pull request with `main`, while the pre-push hook and local checks
see the branch alone. Two changes that pass separately can fail together: each adds one line to a
file one line under its size limit, or one removes a type the other starts using. Git reports no
conflict in either case.

`preview` merges HEAD with the base in memory (`git merge-tree`), exports the result to a temporary
directory, and runs the `scripts/ci.sh` checks that need only the source tree. A check that fails is
rerun on the base and on HEAD, so the report says whether the base already fails, this branch fails
alone, or only the combination does. It also lists types and packages that one side removes while
the other side adds a use.

Reviewed generated files go stale the same way: one side changes a source and the other changes the
file rendered from it, or its renderer. The generators that need only the source tree therefore run
on a second export, and any reviewed file they change is reported. The remaining generators need npm,
Docker or Git history, and only `buildctl regen` or the hosted lane runs those.

The checkout, index, refs and configuration are not touched. `git merge-tree` may write unreferenced
Git objects. Nothing is compiled: a clean preview does not replace a build or the hosted gates.
"""
from __future__ import annotations

import os
import re
import shlex
import subprocess
import sys
import tempfile
import threading
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path, PurePosixPath

import ci_steps
import ci_triage
import pr_overlap

CHECK_TIMEOUT_SECONDS = 180
GENERATOR_CATALOG = "build/scripts/run-maintained-generation.py"
STALE_FILES = "Reviewed generated files"
REGENERATE = "python build/python/cli/buildctl.py regen --fix"
USE_SUFFIXES = (".cs", ".fs", ".fsi", ".xaml")
PROJECT_SUFFIXES = (".csproj", ".fsproj", ".props", ".targets")
MAX_USES = 5


class MergePreviewError(ValueError):
    """The merge could not be computed (old Git, unrelated histories, missing objects)."""


def _run(root: Path, *arguments: str, env: dict | None = None) -> subprocess.CompletedProcess:
    return subprocess.run(["git", *arguments], cwd=root, capture_output=True, env=env, check=False)


def merge_tree(root: Path, base: str, head: str = "HEAD") -> tuple[str, list[str]]:
    """(tree id of the merge, conflicted paths). The tree holds conflict markers when paths conflict."""
    result = _run(root, "merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", base, head)
    fields = result.stdout.decode("utf-8", "replace").split("\0")
    if result.returncode not in (0, 1) or not re.fullmatch(r"[0-9a-f]{40,64}", fields[0]):
        detail = result.stderr.decode("utf-8", "replace").strip().splitlines()
        raise MergePreviewError("git merge-tree could not merge "
                                f"{base} and {head} (Git 2.38 or newer is needed): {detail[0] if detail else 'no output'}")
    return fields[0], sorted({name for name in fields[1:] if name})


def export_tree(root: Path, tree: str, target: Path) -> None:
    """Write a tree's files under target through a private index; the repository's index is not used."""
    target.mkdir(parents=True)
    environment = dict(os.environ, GIT_INDEX_FILE=str(target.parent / f"{target.name}.index"))
    for arguments in (("read-tree", tree), ("checkout-index", "--all", "--quiet", f"--prefix={target.as_posix()}/")):
        result = _run(root, *arguments, env=environment)
        if result.returncode != 0:
            raise MergePreviewError(f"git {arguments[0]} failed: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")


def _run_script(tree: Path, argv: list[str]) -> tuple[str, list[str] | None]:
    """(stdout, None when it passed or else the finding it printed) for one Python script of an exported tree."""
    # A hook or outer Git command may export GIT_DIR; a check must not reach the real repository.
    environment = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    environment["PYTHONDONTWRITEBYTECODE"] = "1"
    try:
        result = subprocess.run([sys.executable, *argv[1:]], cwd=tree, env=environment, capture_output=True, text=True,
                                encoding="utf-8", errors="replace", timeout=CHECK_TIMEOUT_SECONDS, check=False)
    except subprocess.TimeoutExpired:
        return "", [f"did not finish within {CHECK_TIMEOUT_SECONDS} s"]
    if result.returncode == 0:
        return result.stdout, None
    found = ci_triage.diagnose((result.stdout + "\n" + result.stderr).splitlines())
    return result.stdout, found["lines"] if found else [f"exit code {result.returncode} without output"]


def run_checks(tree: Path, checks: dict[str, list[str]], workers: int | None = None) -> dict[str, list[str] | None]:
    """Run checks in an exported tree. Value: None when passed, else the finding it printed."""
    with ThreadPoolExecutor(max_workers=workers or min(4, os.cpu_count() or 1)) as pool:
        return dict(zip(checks, pool.map(lambda argv: _run_script(tree, argv)[1], checks.values())))


def source_generators(tree: Path) -> dict[str, list[str]]:
    """The catalog's generators that need only source files, as the exported tree itself declares them."""
    if not (tree / GENERATOR_CATALOG).is_file():
        return {}
    listing, failed = _run_script(tree, ["python3", GENERATOR_CATALOG, "--dry-run", "--source-only"])
    if failed:
        # Without the catalog nothing was checked, which must not read as "nothing is stale".
        raise MergePreviewError("the generator catalog could not be listed: " + "; ".join(failed)[:300])
    rows = (line.split(": ", 2) for line in listing.splitlines())
    commands = {row[1]: shlex.split(row[2]) for row in rows if len(row) == 3}
    return {name: argv for name, argv in commands.items() if argv[0] == "python3"}


def run_generators(root: Path, tree: Path, generators: dict[str, list[str]],
                   stop: threading.Event | None = None) -> dict[str, list[str]]:
    """Regenerate in an exported tree, in catalog order. Returns failed generators and files that changed."""
    findings = {}
    for name, argv in generators.items():
        if stop and stop.is_set():
            return {}
        if (tree / argv[1]).is_file():
            _, failed = _run_script(tree, argv)
            if failed:
                findings[name] = failed
    # The export's private index still holds the exported content, so Git can say what is different.
    environment = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    environment["GIT_INDEX_FILE"] = str(tree.parent / f"{tree.name}.index")
    changed: set[str] = set()
    for arguments in (("diff", "--name-only", "-z", "--no-ext-diff"), ("ls-files", "--others", "--exclude-standard", "-z")):
        result = _run(root, f"--work-tree={tree}", *arguments, env=environment)
        if result.returncode != 0:
            raise MergePreviewError(f"git {arguments[0]} failed: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")
        changed |= {name for name in result.stdout.decode("utf-8", "replace").split("\0") if name}
    if changed:
        findings[STALE_FILES] = [f"- {path}" for path in sorted(changed)]
    return findings


def _diff(root: Path, start: str, end: str) -> str:
    result = _run(root, "diff", "--no-color", "--no-ext-diff", "-U0", start, end)
    if result.returncode != 0:
        raise MergePreviewError(f"git diff failed: {result.stderr.decode('utf-8', 'replace').strip()[:300]}")
    return result.stdout.decode("utf-8", "replace")


def _added_by_file(diff_text: str) -> dict[str, list[tuple[int, str]]]:
    added: dict[str, list[tuple[int, str]]] = {}
    current, number, in_hunk = "", 0, False
    for line in diff_text.splitlines():
        if line.startswith("diff --git "):
            current, in_hunk = "", False
        elif not in_hunk and line.startswith("+++ "):
            current = line[6:] if line.startswith("+++ b/") else ""
        elif line.startswith("@@ "):
            match = re.match(r"@@ -\S+ \+(\d+)", line)
            number, in_hunk = int(match.group(1)) if match else 0, True
        elif in_hunk and line.startswith("+"):
            if current:
                added.setdefault(current, []).append((number, line[1:]))
            number += 1
    return added


def crossed_names(root: Path, merge_base: str, base: str, head: str, merged: str) -> list[dict]:
    """Types and packages one side removes while the other side's added lines name them.

    Textual, like `pr-overlap`: comments are skipped, and reflection or removed members are not seen.
    """
    sides = {"base": _diff(root, merge_base, base), "branch": _diff(root, merge_base, head)}
    rows = []
    for remover, user in (("base", "branch"), ("branch", "base")):
        removed = pr_overlap.removed_names(sides[remover])
        types = removed["types"]
        if types:
            declared = pr_overlap.declared_types(root, types, merged)
            types = [name for name in types if name not in declared]
        wanted = [("type", name, USE_SUFFIXES) for name in types]
        wanted += [("package", name, PROJECT_SUFFIXES) for name in removed["packages"]]
        if not wanted:
            continue
        added = _added_by_file(sides[user])
        for kind, name, suffixes in wanted:
            word = re.compile(rf"(?<![\w.]){re.escape(name)}(?![\w.])" if kind == "package" else rf"\b{re.escape(name)}\b")
            uses = [f"{path}:{number}" for path, lines in sorted(added.items())
                    if PurePosixPath(path).suffix in suffixes for number, text in lines
                    if word.search(text) and not text.lstrip().startswith(("//", "*", "<!--"))]
            if uses:
                rows.append({"kind": kind, "name": name, "removedBy": remover, "usedBy": user,
                             "uses": uses[:MAX_USES], "useCount": len(uses)})
    return rows


def preview(root: Path, base: str, *, generated: tuple[set[str], tuple[str, ...]] = (set(), ())) -> dict:
    """Merge HEAD with base in memory and report conflicts, failing checks and crossed removals."""
    merge_base = _run(root, "merge-base", "HEAD", base).stdout.decode("ascii", "replace").strip()
    if not merge_base:
        raise MergePreviewError(f"HEAD shares no history with {base}; a shallow clone may need `git fetch --unshallow`")
    merged, conflicts = merge_tree(root, base)
    files, trees = generated
    regenerated = [path for path in conflicts if path in files or path.startswith(tuple(trees) or ("\0",))]
    authored = [path for path in conflicts if path not in regenerated]
    report = {"mergeBase": merge_base, "mergedTree": merged, "conflicts": authored, "generatedConflicts": regenerated,
              "crossedNames": [], "checks": [], "checksRun": 0, "generatorsRun": 0}
    if authored:
        return report  # conflict markers would make every later finding unreliable
    report["crossedNames"] = crossed_names(root, merge_base, base, "HEAD", merged)
    with tempfile.TemporaryDirectory(prefix="meridian-merge-preview-") as temporary:
        directory = Path(temporary).resolve()
        export_tree(root, merged, directory / "merged")
        checks = ci_steps.check_scripts(directory / "merged")
        # A generated file that conflicts holds conflict markers, and its remedy is to regenerate anyway.
        generators = {} if regenerated else source_generators(directory / "merged")
        report["checksRun"], report["generatorsRun"] = len(checks), len(generators)

        stop = threading.Event()

        def regenerate(tree: str, name: str) -> dict[str, list[str]]:
            # Generators write, so they get a tree that no check is reading.
            export_tree(root, tree, directory / name)
            return run_generators(root, directory / name, generators, stop)

        with ThreadPoolExecutor(max_workers=1) as background:
            generation = background.submit(regenerate, merged, "merged-generated") if generators else None
            try:
                failed = {name: lines for name, lines in run_checks(directory / "merged", checks).items() if lines}
            except BaseException:
                stop.set()  # an interrupted preview must not run the remaining generators first
                raise
            outdated = generation.result() if generation else {}
        if failed or outdated:
            alone = {}
            for side, ref in (("base", base), ("head", "HEAD")):
                alone[side] = {}
                if failed:
                    export_tree(root, ref, directory / side)
                    available = ci_steps.check_scripts(directory / side)
                    # A check one side does not have yet cannot fail there.
                    alone[side] = run_checks(directory / side, {name: available[name] for name in failed if name in available})
                if outdated:
                    alone[side].update(regenerate(ref, f"{side}-generated"))
            commands = {name: " ".join(argv) for name, argv in checks.items()} | dict.fromkeys(outdated, REGENERATE)
            failed.update(outdated)
            for name, lines in failed.items():
                # A check the base already fails can still have new findings, and those are not the base's.
                on_base, on_head = alone["base"].get(name), alone["head"].get(name)
                added = ci_triage.new_findings(lines, on_base) if on_base else lines
                if not added:
                    origin, added = "base", lines
                else:
                    inherited = on_head and len(ci_triage.new_findings(added, on_head)) < len(added)
                    origin = "branch" if inherited else "combination"
                report["checks"].append({"name": name, "command": commands[name], "lines": ci_triage.clip(added),
                                         "origin": origin, "baseAlsoFails": bool(on_base)})
    return report


def add_checks(report: dict, base: str, check) -> None:
    """Turn a preview into push-readiness checks."""
    if report["conflicts"]:
        shown = ", ".join(report["conflicts"][:5]) + (" ..." if len(report["conflicts"]) > 5 else "")
        check("merge-preview", "blocked", f"{len(report['conflicts'])} file(s) conflict with {base}: {shown}",
              f"git merge {base}, resolve, and rerun; checks on the merged tree were not run")
        return
    if report["generatedConflicts"]:
        check("merge-preview", "attention", f"Only generated files conflict with {base}: "
              + ", ".join(report["generatedConflicts"][:5]),
              f"git merge {base}, then python build/python/cli/buildctl.py regen --fix")
    for row in report["crossedNames"]:
        side = {"base": base, "branch": "this branch"}
        check("merge-names", "attention",
              f"{side[row['removedBy']]} removes {row['kind']} {row['name']}, but {side[row['usedBy']]} adds "
              f"{row['useCount']} use(s): {', '.join(row['uses'])}",
              f"git merge {base} and compile; Git reports no conflict here, but the merged code may not build")
    explain = {"base": f"already fails on {base} without this branch",
               "branch": "fails on this branch", "combination": f"passes on {base} and on this branch, fails once merged"}
    for item in report["checks"]:
        check("merge-check", "attention" if item["origin"] == "base" else "blocked",
              f"{item['name']}: "
              + (f"{base} already fails this check, and this branch or its merge adds the findings below"
                 if item["baseAlsoFails"] and item["origin"] != "base" else explain[item["origin"]]) + "\n" + "\n".join(f"| {line}" for line in item["lines"]),
              f"git merge {base}, fix, then {item['command']}" if item["origin"] != "base"
              else "Look for an open fix first: python build/python/cli/buildctl.py ci-failures --branch main --find-prs")
    if not report["checks"] and not report["crossedNames"] and not report["generatedConflicts"]:
        check("merge-preview", "pass",
              f"Merges cleanly with {base}; {report['checksRun']} source checks pass on the merged tree (not compiled)"
              + (f"; {report['generatorsRun']} generators leave its reviewed files unchanged" if report["generatorsRun"] else ""))
