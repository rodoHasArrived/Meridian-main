#!/usr/bin/env python3
"""Regenerate the maintained browser/docs outputs to a bounded fixed point.

The explicit catalog below owns generation for CI, Documentation Automation, and
isolated repair. The adjacent output policy only authorizes writes. This command
does not stage, commit, or publish files.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shlex
import shutil
import stat
import subprocess
import sys
import tempfile
import time
from dataclasses import dataclass
from pathlib import Path

import yaml

sys.path.insert(0, str(Path(__file__).resolve().parent))
from generated_output_policy import ci_output_paths, delivery


@dataclass(frozen=True)
class Step:
    name: str
    command: tuple[str, ...]
    optional: bool = False
    # Repository paths this step reads or owns, when that set is known to be complete. A later pass
    # skips the step if nothing under them changed since it last ran; empty means always rerun.
    inputs: tuple[str, ...] = ()
    # Reads only files, so it also works in an exported tree without Git metadata, npm packages or
    # build output. `push-readiness --merge-preview` runs these on the merge before it exists.
    source_only: bool = False


POLICY = "build/scripts/maintained-generation-outputs.json"
REPORT = "artifacts/maintained-generation/report.json"
# Read by .githooks/pre-push: the pushed commit's tree must equal the working tree
# recorded here after the last successful regeneration.
STAMP = "artifacts/maintained-generation/stamp.json"
# Earlier versions of files that changed unexpectedly during a run that keeps such changes.
ORIGINALS = "artifacts/maintained-generation/originals"
# Docker Hub's official PlantUML manifest: registry-1.docker.io/v2/plantuml/plantuml/manifests/latest
# Verified Docker-Content-Digest against SHA-256(response body) on 2026-10-20.
PLANTUML_IMAGE = "plantuml/plantuml@sha256:9b5071ab56a4192aac458ab4b0d42261c22c8109695894ae5be6013c3be6cac1"

BROWSER_STEPS = (
    Step("Generate UI API routes", ("python3", "build/scripts/generate-ui-api-routes-ts.py")),
    Step("Generate workspace catalog", ("python3", "build/scripts/generate-workspace-catalog-ts.py")),
    Step("Generate panel workspace registry", ("python3", "build/scripts/generate-panel-workspace-catalog-ts.py")),
    # Traced with strace: the build opens nothing under docs/ or database/, where the later steps write.
    Step("Build browser workstation", ("npm", "--prefix", "src/Meridian.Ui/dashboard", "run", "build"),
         inputs=("src/", "Meridian Design System/", "build/", "scripts/", "tools/", "config/", "package")),
)

# Add producers here, not as extra workflow commands. All callers then share the
# same required steps, ordering, bounded convergence, and write protection.
# The core profile includes generate-workflow-manifest; do not run it twice.
DOCS_STEPS = (
    Step("Render public type reference", ("python3", "build/scripts/docs/render-public-type-reference.py"),
         inputs=("src/", "build/", "tools/", "docs/reference/source-api/")),
    Step("Render HTTP declaration reference", ("python3", "build/scripts/docs/render-endpoint-reference.py"), source_only=True),
    Step("Render route authorization reference", ("python3", "build/scripts/docs/render-route-authorization-reference.py"), source_only=True),
    Step("Render configuration reference", ("python3", "build/scripts/docs/generate-configuration-reference.py"), source_only=True),
    Step("Validate roadmap registry", ("python3", "build/scripts/docs/validate-roadmap-registry.py", "--summary")),
    Step("Generate source contract manifests and views", ("python3", "build/scripts/generate-contract-manifest.py"), source_only=True),
    Step("Render production readiness", ("python3", "build/scripts/docs/render-production-readiness.py", "--summary"), source_only=True),
    Step("Render program state summary", ("python3", "scripts/generate_program_state_summary.py")),
    Step("Validate source READMEs", ("python3", "build/scripts/docs/validate-source-readmes.py", "--summary")),
    Step("Scan source TODOs", ("python3", "build/scripts/docs/scan-source-todos.py", "--summary"), source_only=True),
    Step("Render adapter readiness", ("python3", "build/scripts/docs/render-adapter-readiness.py"), source_only=True),
    Step("Render roadmap docs", ("python3", "build/scripts/docs/render-roadmap-docs.py", "--summary"), source_only=True),
    Step("Render source docs", ("python3", "build/scripts/docs/render-source-docs.py", "--summary"), source_only=True),
    Step("Render roadmap diagrams", ("python3", "build/scripts/docs/render-roadmap-diagrams.py", "--summary"), source_only=True),
    Step("Render source diagrams", ("python3", "build/scripts/docs/render-source-diagrams.py", "--summary"), source_only=True),
    Step("Render WPF UI diagrams", ("npm", "run", "generate-diagrams")),
    Step("Render UML diagrams", ("bash", "-e", "-c",
        f'docker run --rm --user "$(id -u):$(id -g)" -v "$PWD/docs/diagrams/uml:/data" {PLANTUML_IMAGE} -tpng /data/*.puml\n'
        f'docker run --rm --user "$(id -u):$(id -g)" -v "$PWD/docs/diagrams/uml:/data" {PLANTUML_IMAGE} -tsvg /data/*.puml'), True),
    Step("Refresh workflow overview", (
        "python3", "build/scripts/docs/generate-structure-docs.py",
        "--workflows-only", "--output", "docs/generated/workflows-overview.md")),
    Step("Run docs automation profile", (
        "python3", "build/scripts/docs/run-docs-automation.py", "--profile", "core",
        "--summary-output", "docs/status/docs-automation-summary.md",
        "--json-output", "docs/status/docs-automation-summary.json")),
    Step("Export actual source hashes", ("python3", "build/scripts/docs/generate-source-inventory.py")),
)


def discover_steps(root: Path, *, docs_only: bool = False) -> list[Step]:
    """Return the reviewed catalog without interpreting workflow shell commands.

    Keep this API for isolated repair and existing local callers. The root is
    intentionally not used for executable discovery: a workflow is a consumer of
    the catalog, and cannot recursively add itself or an unrelated shell command.
    """
    return list(DOCS_STEPS if docs_only else BROWSER_STEPS + DOCS_STEPS)


def load_policy(root: Path) -> dict:
    policy = json.loads((root / POLICY).read_text(encoding="utf-8"))
    delivery(policy)
    modules = yaml.safe_load((root / "docs/source/data/source-modules.yml").read_text(encoding="utf-8"))
    for module in modules["modules"]:
        policy["hybrid_files"][module["readme"]] = [
            [f"<!-- {block}:begin module={module['id']} -->", f"<!-- {block}:end -->"]
            for block in ("source-roadmap-traceability", "source-todos")
        ]
    delivery(policy)
    return policy


def visible_paths(root: Path, policy: dict | None = None, *, reject_symlinks: bool = True) -> list[str]:
    names = subprocess.check_output(
        ["git", "ls-files", "--cached", "--others", "--exclude-standard", "-z"], cwd=root
    ).decode("utf-8").split("\0")
    return sorted((set(names) - {""}) | set(ci_output_paths(root, policy or {}, reject_symlinks=reject_symlinks)))


def snapshot(root: Path, policy: dict | None = None, *,
             reuse: dict[str, bytes] | None = None, names: list[str] | None = None) -> dict[str, bytes]:
    """Capture content, including nonignored new files and materialized deletions.

    Git status alone is insufficient: already-dirty files can change again.
    Ignored dependency caches and artifacts are deliberately outside this view.
    Every visible file is read again. Exactly equal immutable bytes may be shared
    with the prior snapshot; path membership and changed content remain independent.
    Pass names when they were just listed and checked for symlinks.
    """
    if names is None:
        names = visible_paths(root, policy)
        for name in names:
            if (root / name).is_symlink():
                raise ValueError(f"Symlinks are not supported in generation snapshots: {name}")
    result = {}
    for name in names:
        path = root / name
        if path.is_file():
            content = path.read_bytes()
            previous = reuse.get(name) if reuse is not None else None
            result[name] = previous if previous is not None and previous == content else content
    return result


def changes(before: dict[str, bytes], after: dict[str, bytes]) -> dict[str, list[str]]:
    return {
        "added": sorted(after.keys() - before.keys()),
        "modified": sorted(path for path in before.keys() & after.keys() if before[path] != after[path]),
        "deleted": sorted(before.keys() - after.keys()),
    }


def protected_content(path: str, content: bytes, policy: dict) -> bytes | None:
    """Return immutable bytes, or None for a whole generated output.

    Retain markers in the immutable view. Duplicate, missing, nested or reversed
    boundaries cannot expand a generator's write authority.
    """
    if path in policy.get("protected_suffixes", {}):
        marker = policy["protected_suffixes"][path].encode()
        return content[content.index(marker):] if marker in content else b""
    if path in policy["whole_files"] or any(
        path.startswith(tree.rstrip("/") + "/") for tree in policy["whole_trees"]
    ):
        return None
    spans = []
    for start, end in policy["hybrid_files"].get(path, []):
        start_bytes, end_bytes = start.encode(), end.encode()
        if content.count(start_bytes) != 1 or content.count(end_bytes) != 1:
            raise ValueError(f"Missing or duplicate generated markers: {path}")
        left, right = content.index(start_bytes) + len(start_bytes), content.index(end_bytes)
        if right < left:
            raise ValueError(f"Reversed generated markers: {path}")
        spans.append((left, right))
    immutable, cursor = [], 0
    for left, right in sorted(spans):
        if left < cursor:
            raise ValueError(f"Overlapping generated markers: {path}")
        immutable.append(content[cursor:left])
        cursor = right
    immutable.append(content[cursor:])
    return b"".join(immutable)


def validate_changes(before: dict[str, bytes], after: dict[str, bytes], policy: dict) -> list[str]:
    violations = []
    for paths in changes(before, after).values():
        for path in paths:
            try:
                old = protected_content(path, before.get(path, b""), policy)
                new = protected_content(path, after.get(path, b""), policy)
                presence_changed = (path not in before or path not in after) and path not in policy.get("protected_suffixes", {})
                if old is not None and (presence_changed or old != new):
                    violations.append(path)
            except ValueError:
                violations.append(path)
    return sorted(violations)


def missing_packages(root: Path, steps: list[Step]) -> list[str]:
    """Explain npm packages that required steps import but this checkout has not installed.

    Without this check a fresh checkout runs every generator for minutes, then fails on the one that
    needs them, with the reason only in that step's log.
    """
    problems = []
    for step in steps:
        if step.command[0] != "npm" or step.optional:
            continue
        prefix = step.command[step.command.index("--prefix") + 1] if "--prefix" in step.command else "."
        try:
            manifest = json.loads((root / prefix / "package.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue  # npm reports a missing or malformed manifest itself
        names = sorted({*manifest.get("dependencies", {}), *manifest.get("devDependencies", {})})
        absent = [name for name in names if not (root / prefix / "node_modules" / name).is_dir()]
        if absent:
            install = "npm ci" if prefix == "." else f"npm --prefix {prefix} ci --include=optional"
            shown = ", ".join(absent[:3]) + (f" and {len(absent) - 3} more" if len(absent) > 3 else "")
            problems.append(f"{step.name} needs {shown}, not installed here. Run: {install}")
    return problems


def log_path(root: Path, step: Step) -> Path:
    slug = re.sub(r"[^a-z0-9]+", "-", step.name.lower()).strip("-")
    return root / "artifacts/maintained-generation/logs" / f"{slug}.log"


def execute_step(root: Path, step: Step) -> int:
    command = list(step.command)
    if command[0] in {"python", "python3"}:
        command[0] = sys.executable
    elif command[0] == "npm":
        command[0] = shutil.which("npm") or "npm"
    log = log_path(root, step)
    log.parent.mkdir(parents=True, exist_ok=True)
    with log.open("w", encoding="utf-8") as output:
        try:
            return subprocess.run(command, cwd=root, stdout=output, stderr=subprocess.STDOUT, check=False).returncode
        except OSError as exc:
            output.write(f"{exc}\n")
            return 127


def restore_paths(root: Path, before: dict[str, bytes], paths: list[str]) -> None:
    for path in paths:
        target = root / path
        if target.is_symlink():
            target.unlink()
        originals = [name for name in before if name == path or name.startswith(path + "/")]
        if originals:
            for name in originals:
                target = root / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(before[name])
        elif target.exists():
            target.unlink()


def save_originals(root: Path, before: dict[str, bytes], paths: list[str]) -> str | None:
    """Copy the invocation-start versions of PATHS to a new directory; None when they had none."""
    existing = [path for path in paths if path in before]
    if not existing:
        return None
    parent = root / ORIGINALS
    parent.mkdir(parents=True, exist_ok=True)
    directory = Path(tempfile.mkdtemp(prefix=time.strftime("%Y%m%d-%H%M%S-"), dir=parent))
    for path in existing:
        target = directory / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(before[path])
    return directory.relative_to(root).as_posix()


def run_generation(root: Path, steps: list[Step], policy: dict, max_passes: int = 3,
                   runner=execute_step, *, keep_unexpected: bool = False) -> dict:
    """Run the steps until nothing changes. A change outside the policy fails the run.

    CI and isolated repair roll such a change back: only a generator can have made it. In a working
    checkout it is usually the developer's own edit, so keep_unexpected stops the run and leaves every
    file as it is, with the earlier versions saved in case a generator was at fault.
    """
    if max_passes < 1:
        raise ValueError("max_passes must be positive")
    before = snapshot(root, policy)
    before_modes = {path: stat.S_IMODE((root / path).stat().st_mode) for path in before}
    # Check hybrid boundaries before any subprocess can use an append fallback.
    for path in policy["hybrid_files"]:
        protected_content(path, before.get(path, b""), policy)
    report = {"successful": False, "converged": False, "passes": [], "failed_steps": [],
              "protection_violations": [], "changed_outputs": changes(before, before)}
    previous = before
    latest = before
    optional_done = set()
    completed: dict[str, dict[str, bytes]] = {}  # tree right after each step's last successful run
    for number in range(1, max_passes + 1):
        iteration = {"number": number, "steps": [], "changed_outputs": {}}
        report["passes"].append(iteration)
        for step in steps:
            # Freshness-excluded UML binaries are advisory and need only one attempt.
            if step.optional and step.name in optional_done:
                continue
            if step.inputs and step.name in completed:
                changed = {path for paths in changes(completed[step.name], latest).values() for path in paths}
                if not any(path.startswith(step.inputs) for path in changed):
                    print(f"Pass {number}: {step.name} skipped; its inputs have not changed since it ran", flush=True)
                    iteration["steps"].append({"name": step.name, "command": list(step.command), "return_code": 0,
                                               "optional": step.optional, "status": "skipped",
                                               "log": log_path(root, step).relative_to(root).as_posix()})
                    continue
            print(f"Pass {number}: {step.name}", flush=True)
            started = time.monotonic()
            try:
                code = runner(root, step)
            except OSError as exc:
                print(str(exc), file=sys.stderr)
                code = 127
            result = {"name": step.name, "command": list(step.command), "return_code": code,
                      "optional": step.optional, "status": "failed" if code else "success",
                      "seconds": round(time.monotonic() - started, 1),
                      "log": log_path(root, step).relative_to(root).as_posix()}
            iteration["steps"].append(result)
            if step.optional:
                optional_done.add(step.name)
            if code:
                report["failed_steps"].append({**result, "pass": number})
                print(f"  {'Advisory' if step.optional else 'Required'} step failed ({code}); see {result['log']}")
            names = visible_paths(root, policy, reject_symlinks=False)
            links = [path for path in names if os.path.islink(root / path)]
            if links and keep_unexpected:
                # Snapshots cannot hold a symlink, so stop before taking one.
                report["protection_violations"] = sorted(links)
                break
            if links:
                restore_paths(root, before, links)
            after = snapshot(root, policy, reuse=latest, names=None if links else names)
            latest = after
            if not code:
                completed[step.name] = after
            violations = validate_changes(before, after, policy)
            mode_changes = [
                path for path in after
                if (stat.S_IMODE((root / path).stat().st_mode) & 0o111)
                != (before_modes.get(path, 0) & 0o111)
            ]
            violations = sorted(set(violations + mode_changes))
            if violations and keep_unexpected:
                report["protection_violations"] = violations
                break
            if violations or links:
                # Roll back only unauthorized changes, to invocation-start bytes,
                # preserving user edits that existed before this command.
                restore_paths(root, before, violations)
                for path in set(violations + links) & before_modes.keys():
                    (root / path).chmod(before_modes[path])
                report["protection_violations"] = sorted(set(violations + links))
                break
        if report["protection_violations"] and keep_unexpected:
            report["kept_unexpected"] = True
            report["noticed_after"] = iteration["steps"][-1]["name"]
            report["originals"] = save_originals(root, before, report["protection_violations"])
            iteration["changed_outputs"] = changes(previous, latest)
            report["changed_outputs"] = changes(before, latest)
            break
        # The last step's snapshot is still current unless unauthorized changes were rolled back after it.
        current = snapshot(root, policy, reuse=latest) if report["protection_violations"] else latest
        latest = current
        iteration["changed_outputs"] = changes(previous, current)
        report["changed_outputs"] = changes(before, current)
        if report["protection_violations"] or any(not step["optional"] for step in report["failed_steps"]):
            break
        if not any(iteration["changed_outputs"].values()):
            report["converged"] = True
            report["successful"] = True
            break
        previous = current
    if report.get("kept_unexpected"):
        report["error"] = "Files changed while regeneration ran; it stopped and left them as they are"
    elif not report["converged"]:
        report["error"] = ("Generation failed or changed protected content" if any(not step["optional"] for step in report["failed_steps"])
                           or report["protection_violations"] else f"No fixed point after {max_passes} passes")
    return report


def working_tree_snapshot(root: Path) -> str:
    """Return the tree id the working tree would commit as, without touching the real index."""
    with tempfile.TemporaryDirectory(prefix="meridian-regen-stamp-") as temp:
        environment = dict(os.environ, GIT_INDEX_FILE=str(Path(temp) / "index"))
        for command in (["git", "read-tree", "HEAD"], ["git", "add", "--all", "--", "."]):
            subprocess.run(command, cwd=root, env=environment, check=True, capture_output=True)
        return subprocess.run(["git", "write-tree"], cwd=root, env=environment, check=True,
                              capture_output=True, text=True).stdout.strip()


def write_stamp(root: Path, docs_only: bool) -> None:
    stamp_path = root / STAMP
    stamp_path.parent.mkdir(parents=True, exist_ok=True)
    stamp = {"tree": working_tree_snapshot(root), "docs_only": docs_only}
    stamp_path.write_text(json.dumps(stamp, indent=2) + "\n", encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=Path(__file__).resolve().parents[2])
    parser.add_argument("--max-passes", type=int, default=3, choices=range(1, 11), metavar="1..10")
    parser.add_argument("--dry-run", action="store_true", help="Show the maintained catalog without writing anything")
    parser.add_argument("--docs-only", action="store_true", help="Run source/roadmap and workflow documentation generators; browser validation remains in its own lane")
    parser.add_argument("--keep-unexpected", action="store_true",
                        help="Leave files that change unexpectedly during the run as they are, instead of rolling them "
                             "back. For a checkout someone is working in; CI and isolated repair must not use it")
    parser.add_argument("--source-only", action="store_true",
                        help="With --dry-run: list only the generators that need nothing but the source files")
    parser.add_argument("--report", type=Path, default=Path(REPORT), help="JSON report under ignored artifacts/")
    args = parser.parse_args()
    root = args.repo.resolve()
    if args.source_only and not args.dry_run:
        # A partial run must not leave the stamp that says everything was regenerated.
        parser.error("--source-only lists generators; it needs --dry-run")
    try:
        steps = [step for step in discover_steps(root, docs_only=args.docs_only) if step.source_only or not args.source_only]
        if args.dry_run:
            for step in steps:
                print(f"{'Advisory' if step.optional else 'Required'}: {step.name}: {shlex.join(step.command)}")
            return 0
        report_path = (root / args.report).resolve()
        if not report_path.is_relative_to(root / "artifacts"):
            raise ValueError("Reports must be under ignored artifacts/ to avoid generator input churn")
        missing = missing_packages(root, steps)
        if missing:
            raise ValueError("npm packages are missing; nothing was generated.\n  " + "\n  ".join(missing))
        if args.keep_unexpected:
            print("You can keep editing: regeneration never undoes your changes, but it stops when it sees one.", flush=True)
        report = run_generation(root, steps, load_policy(root), args.max_passes, keep_unexpected=args.keep_unexpected)
        report_path.parent.mkdir(parents=True, exist_ok=True)
        report_path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
        for kind, paths in report["changed_outputs"].items():
            for path in paths:
                print(f"{kind}: {path}")
        timed = [step for number in report["passes"] for step in number["steps"] if step.get("seconds")]
        slowest = sorted(timed, key=lambda step: -step["seconds"])[:3]
        print(f"Passes: {len(report['passes'])}; slowest steps: "
              + ", ".join(f"{step['name']} {step['seconds']} s" for step in slowest))
        print(f"Converged: {report['converged']}; failed steps: {len(report['failed_steps'])}")
        if report.get("error"):
            print(report["error"], file=sys.stderr)
        if report.get("kept_unexpected"):
            print("\n".join([f"  changed: {path}" for path in report["protection_violations"]]
                            + [f"Noticed after the step \"{report['noticed_after']}\". If you made these changes, finish "
                               "editing and run regen again. If you did not, that generator wrote outside its declared outputs."]
                            + ([f"Versions from before this run: {report['originals']}/"] if report["originals"] else [])),
                  file=sys.stderr)
        elif report["protection_violations"]:
            print("Protected changes restored: " + ", ".join(report["protection_violations"]), file=sys.stderr)
        print(f"Report: {report_path.relative_to(root)}")
        if report["successful"]:
            write_stamp(root, args.docs_only)
        else:
            (root / STAMP).unlink(missing_ok=True)
        return 0 if report["successful"] else 1
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as exc:
        print(f"Generation precondition failed: {exc}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
