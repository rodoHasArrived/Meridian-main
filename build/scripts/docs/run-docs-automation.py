#!/usr/bin/env python3
"""Documentation automation orchestrator.

Provides a single entry point for running the repository documentation
automation scripts with selectable profiles and machine-readable summary output.

Examples:
    python3 build/scripts/docs/run-docs-automation.py --profile quick --dry-run
    python3 build/scripts/docs/run-docs-automation.py --profile full --json-output docs/status/docs-automation-summary.json
    python3 build/scripts/docs/run-docs-automation.py --scripts scan-todos,validate-examples
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Dict, Iterable, List, Sequence


# Path constants for JSON output coordination
TODO_SCAN_JSON_PATH = "docs/status/todo-scan-results.json"
TODO_ISSUE_SUMMARY_PATH = "docs/status/todo-issue-creation-summary.json"

# Recorded commands use this token so summary artifacts stay identical across
# machines; execution substitutes the running interpreter (see execution_command).
PYTHON_DISPLAY = "python3"


def execution_command(command: Sequence[str]) -> List[str]:
    """Swap the recorded interpreter token for the interpreter running this script."""
    if command and command[0] == PYTHON_DISPLAY:
        return [sys.executable, *command[1:]]
    return list(command)


def write_text_lf(path: Path, content: str) -> None:
    """Write UTF-8 text with LF endings so generated summaries match the repo on every platform."""
    with path.open("w", encoding="utf-8", newline="\n") as handle:
        handle.write(content)


@dataclass
class ScriptResult:
    """Execution result for a single documentation automation script."""

    name: str
    command: List[str]
    return_code: int
    duration_seconds: float
    status: str
    output_file: str | None = None
    error: str | None = None


SCRIPT_CONFIG: Dict[str, Dict[str, Sequence[str] | str]] = {
    "scan-todos": {
        "script": "scan-todos.py",
        "args": ["--output", "docs/status/TODO.md", "--json-output", "docs/status/todo-scan-results.json"],
        "output": "docs/status/TODO.md",
    },
    "generate-structure-docs": {
        "script": "generate-structure-docs.py",
        "args": ["--output", "docs/generated/repository-structure.md"],
        "output": "docs/generated/repository-structure.md",
    },
    "validate-docs-structure": {
        "script": "validate-docs-structure.py",
        "args": ["--summary"],
    },
    "check-docfx-navigation": {
        "script": "check-docfx-navigation.py",
        "args": ["--summary"],
    },
    "check-cli-flag-docs": {
        "script": "check-cli-flag-docs.py",
        "args": ["--summary"],
    },
    "check-config-reference-coverage": {
        "script": "check-config-reference-coverage.py",
        "args": ["--summary"],
    },
    "check-migration-doc-references": {
        "script": "check-migration-doc-references.py",
        "args": ["--summary"],
    },
    "check-api-reference-routes": {
        "script": "check-api-reference-routes.py",
        "args": ["--summary"],
    },
    "check-doc-path-references": {
        "script": "check-doc-path-references.py",
        "args": ["--summary"],
    },
    "check-doc-route-citations": {
        "script": "check-doc-route-citations.py",
        "args": ["--summary"],
    },
    "validate-agent-definitions": {
        "script": "validate-agent-definitions.py",
        "args": [],
    },
    "validate-adapter-readiness": {
        "script": "validate-adapter-readiness.py",
        "args": ["--summary"],
    },
    "check-adapter-readiness-matrix": {
        "script": "render-adapter-readiness.py",
        "args": ["--check"],
    },
    "generate-health-dashboard": {
        "script": "generate-health-dashboard.py",
        # Absolute counts, file lists and line counts go only to the ignored artifacts/
        # tree; the tracked dashboard keeps the score and ratios. See generate-health-dashboard.py.
        "args": [
            "--output",
            "docs/status/doc-health-dashboard.md",
            "--json-output",
            "docs/status/doc-health-dashboard.json",
            "--details-json-output",
            "artifacts/docs/doc-health-details.json",
        ],
        "output": "docs/status/doc-health-dashboard.md",
    },
    "repair-links": {
        "script": "repair-links.py",
        "args": ["--output", "docs/status/link-repair-report.md"],
        "output": "docs/status/link-repair-report.md",
    },
    "validate-examples": {
        "script": "validate-examples.py",
        "args": ["--output", "docs/status/example-validation.md"],
        "output": "docs/status/example-validation.md",
    },
    "check-ai-inventory": {
        "script": "check-ai-inventory.py",
        "args": [
            "--output",
            "docs/status/ai-inventory-report.md",
            "--json-output",
            "docs/status/ai-inventory-report.json",
        ],
        "output": "docs/status/ai-inventory-report.md",
    },
    "check-ai-handoff": {
        "script": "check-ai-handoff.py",
        "args": [
            "--output",
            "docs/status/ai-handoff-checklist-report.md",
            "--json-output",
            "docs/status/ai-handoff-checklist-report.json",
        ],
        "output": "docs/status/ai-handoff-checklist-report.md",
    },
    "check-ai-handoff-strict": {
        "script": "check-ai-handoff.py",
        "args": [
            "--strict",
            "--output",
            "docs/status/ai-handoff-checklist-report.md",
            "--json-output",
            "docs/status/ai-handoff-checklist-report.json",
        ],
        "output": "docs/status/ai-handoff-checklist-report.md",
    },
    "check-ai-contract-drift": {
        "script": "check-ai-contract-drift.py",
        "args": [
            "--canonical",
            "docs/ai/contract-policy.json",
            "--mirror",
            "docs/ai/copilot/contract-policy.mirror.json",
            "--mirror",
            "docs/ai/claude/contract-policy.mirror.json",
            "--routing-rules",
            "docs/ai/codex/prompt-route-rules.json",
            "--routing-host-doc",
            "docs/ai/codex/README.md",
            "--routing-host-doc",
            "docs/ai/assistant-workflow-contract.md",
        ],
    },
    "prompt-route-linter": {
        "script": "prompt-route-linter.py",
        "args": [
            "--summary",
            "--prompt",
            "provider adapter integration",
            "--json-output",
            "docs/status/prompt-route-lint-report.json",
        ],
        "output": "docs/status/prompt-route-lint-report.json",
    },
    "handoff-packet-generator": {
        "script": "handoff-packet-generator.py",
        "args": [
            "--route-json",
            "docs/status/prompt-route-lint-report.json",
            "--scope",
            "Docs automation generated handoff packet",
            "--next-lane",
            "implementation-assurance",
            "--allow-incomplete",
            "--suppress-changed-files",
            "--model",
            "docs-automation-profile",
            "--input-tokens",
            "1",
            "--output-tokens",
            "1",
            "--estimated-cost-usd",
            "0",
            "--latency-ms",
            "1",
            "--validation",
            "python build/scripts/docs/prompt-route-linter.py --summary::pass",
            "--output",
            "docs/status/ai-handoff-packet.md",
            "--json-output",
            "docs/status/ai-handoff-packet.json",
        ],
        "output": "docs/status/ai-handoff-packet.json",
    },
    "check-handoff-packet-schema": {
        "script": "check-handoff-packet-schema.py",
        "args": [
            "--packet-json",
            "docs/status/ai-handoff-packet.json",
            "--summary",
        ],
    },
    "check-mode-escalation": {
        "script": "check-mode-escalation.py",
        "args": [
            "--route-json",
            "docs/status/prompt-route-lint-report.json",
            "--summary",
        ],
    },
    "check-ai-routing-parity": {
        "script": "check-ai-routing-parity.py",
        "args": [
            "--summary",
        ],
    },
    "generate-coverage": {
        "script": "generate-coverage.py",
        "args": ["--output", "docs/status/coverage-report.md"],
        "output": "docs/status/coverage-report.md",
    },
    "check-public-type-reference": {
        "script": "render-public-type-reference.py",
        "args": ["--check"],
    },
    "check-endpoint-reference": {
        "script": "render-endpoint-reference.py",
        "args": ["--check"],
    },
    "check-route-authorization-reference": {
        "script": "render-route-authorization-reference.py",
        "args": ["--check"],
    },
    "check-configuration-reference": {
        "script": "generate-configuration-reference.py",
        "args": ["--check"],
    },
    "generate-changelog": {
        "script": "generate-changelog.py",
        "args": ["--output", "docs/status/CHANGELOG.md", "--recent", "50"],
        "output": "docs/status/CHANGELOG.md",
    },
    "rules-engine": {
        "script": "rules-engine.py",
        "args": ["--rules", "build/rules/doc-rules.yaml", "--output", "docs/status/rules-report.md"],
        "output": "docs/status/rules-report.md",
    },
    "validate-api-docs": {
        "script": "validate-api-docs.py",
        "args": ["--output", "docs/status/api-docs-report.md"],
        "output": "docs/status/api-docs-report.md",
    },
    "generate-dependency-graph": {
        "script": "generate-dependency-graph.py",
        "args": ["--output", "docs/generated/project-dependencies.md", "--format", "markdown"],
        "output": "docs/generated/project-dependencies.md",
    },
    "sync-readme-badges": {
        "script": "sync-readme-badges.py",
        "args": ["--output", "docs/status/badge-sync-report.md"],
        "output": "docs/status/badge-sync-report.md",
    },
    "generate-metrics-dashboard": {
        "script": "generate-metrics-dashboard.py",
        "args": ["--output", "docs/status/metrics-dashboard.md", "--json-output", "docs/status/metrics-dashboard.json"],
        "output": "docs/status/metrics-dashboard.md",
    },
    "generate-api-contract-coverage-dashboard": {
        "script": "generate-api-contract-coverage-dashboard.py",
        "args": ["--output", "docs/status/api-contract-coverage-dashboard.md", "--json-output", "docs/status/api-contract-coverage-dashboard.json"],
        "output": "docs/status/api-contract-coverage-dashboard.md",
    },
    "generate-pilot-readiness-dashboard": {
        "script": "generate-pilot-readiness-dashboard.py",
        "args": ["--output", "docs/status/pilot-readiness-dashboard.md", "--json-output", "docs/status/pilot-readiness-dashboard.json"],
        "output": "docs/status/pilot-readiness-dashboard.md",
    },
    "generate-paper-replay-reliability-dashboard": {
        "script": "generate-paper-replay-reliability-dashboard.py",
        "args": ["--output", "docs/status/paper-replay-reliability-dashboard.md", "--json-output", "docs/status/paper-replay-reliability-dashboard.json"],
        "output": "docs/status/paper-replay-reliability-dashboard.md",
    },
    "generate-evidence-continuity-dashboard": {
        "script": "generate-evidence-continuity-dashboard.py",
        "args": ["--output", "docs/status/evidence-continuity-dashboard.md", "--json-output", "docs/status/evidence-continuity-dashboard.json"],
        "output": "docs/status/evidence-continuity-dashboard.md",
    },
    "generate-governance-readiness-dashboard": {
        "script": "generate-governance-readiness-dashboard.py",
        "args": ["--output", "docs/status/governance-readiness-dashboard.md", "--json-output", "docs/status/governance-readiness-dashboard.json"],
        "output": "docs/status/governance-readiness-dashboard.md",
    },
    "generate-workflow-manifest": {
        "script": "generate-workflow-manifest.py",
        "args": [],
        "output": "docs/status/workflow-validation-summary.json",
    },
    "create-todo-issues": {
        "script": "create-todo-issues.py",
        "args": ["--scan-json", TODO_SCAN_JSON_PATH, "--output-json", TODO_ISSUE_SUMMARY_PATH],
        "output": TODO_ISSUE_SUMMARY_PATH,
    },
}

PROFILE_CONFIG: Dict[str, List[str]] = {
    "quick": [
        "check-public-type-reference",
        "check-endpoint-reference",
        "check-route-authorization-reference",
        "check-configuration-reference",
        "scan-todos",
        "validate-docs-structure",
        "check-docfx-navigation",
        "check-cli-flag-docs",
        "check-config-reference-coverage",
        "check-migration-doc-references",
        "check-api-reference-routes",
        "check-doc-path-references",
        "check-doc-route-citations",
        "validate-agent-definitions",
        "validate-adapter-readiness",
        "check-adapter-readiness-matrix",
        "validate-examples",
        "repair-links",
        "check-ai-inventory",
        "check-ai-handoff",
        "check-ai-contract-drift",
        "prompt-route-linter",
        "handoff-packet-generator",
        "check-handoff-packet-schema",
        "check-ai-routing-parity",
        "generate-workflow-manifest",
    ],
    "core": [
        "check-public-type-reference",
        "check-endpoint-reference",
        "check-route-authorization-reference",
        "check-configuration-reference",
        "scan-todos",
        "validate-docs-structure",
        "check-docfx-navigation",
        "check-cli-flag-docs",
        "check-config-reference-coverage",
        "check-migration-doc-references",
        "check-api-reference-routes",
        "check-doc-path-references",
        "check-doc-route-citations",
        "validate-agent-definitions",
        "validate-adapter-readiness",
        "check-adapter-readiness-matrix",
        "generate-structure-docs",
        "generate-health-dashboard",
        "check-ai-inventory",
        "check-ai-handoff-strict",
        "check-ai-contract-drift",
        "prompt-route-linter",
        "handoff-packet-generator",
        "check-handoff-packet-schema",
        "check-ai-routing-parity",
        "check-mode-escalation",
        "generate-coverage",
        "generate-pilot-readiness-dashboard",
        "generate-paper-replay-reliability-dashboard",
        "generate-evidence-continuity-dashboard",
        "generate-governance-readiness-dashboard",
        "generate-api-contract-coverage-dashboard",
        "generate-workflow-manifest",
        # Last: it scans every docs/**/*.md, so it must follow every Markdown producer in the
        # profile (the in-progress summary is written before the manifest). Running it earlier
        # made a fresh checkout's first pass miss those files and forced a third full pass.
        "validate-examples",
    ],
    "full": [
        "check-public-type-reference",
        "check-endpoint-reference",
        "check-route-authorization-reference",
        "check-configuration-reference",
        "scan-todos",
        "validate-docs-structure",
        "check-docfx-navigation",
        "check-cli-flag-docs",
        "check-config-reference-coverage",
        "check-migration-doc-references",
        "check-api-reference-routes",
        "check-doc-path-references",
        "check-doc-route-citations",
        "validate-agent-definitions",
        "validate-adapter-readiness",
        "check-adapter-readiness-matrix",
        "generate-structure-docs",
        "generate-health-dashboard",
        "repair-links",
        "validate-examples",
        "check-ai-inventory",
        "check-ai-contract-drift",
        "prompt-route-linter",
        "handoff-packet-generator",
        "check-handoff-packet-schema",
        "check-ai-routing-parity",
        "check-mode-escalation",
        "generate-coverage",
        "generate-changelog",
        "rules-engine",
        "validate-api-docs",
        "generate-dependency-graph",
        "sync-readme-badges",
        "generate-metrics-dashboard",
        "generate-pilot-readiness-dashboard",
        "check-ai-handoff-strict",
        "generate-paper-replay-reliability-dashboard",
        "generate-evidence-continuity-dashboard",
        "generate-governance-readiness-dashboard",
        "generate-api-contract-coverage-dashboard",
        "generate-workflow-manifest",
    ],
}


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run documentation automation scripts with profiles.")
    parser.add_argument(
        "--profile",
        choices=sorted(PROFILE_CONFIG.keys()),
        default="core",
        help="Named script profile to execute (default: core).",
    )
    parser.add_argument(
        "--scripts",
        help="Comma-separated script names to run instead of a profile.",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Print what would run without executing scripts.",
    )
    parser.add_argument(
        "--continue-on-error",
        action="store_true",
        help="Continue running remaining scripts even if one fails.",
    )
    parser.add_argument(
        "--json-output",
        help="Optional JSON output path for run summary.",
    )
    parser.add_argument(
        "--summary-output",
        help="Optional Markdown output path for run summary.",
    )
    parser.add_argument(
        "--include-pilot-readiness",
        action="store_true",
        help=(
            "Regenerate the pilot-readiness dashboard. Off by default because its output "
            "depends on the gitignored pilot-acceptance artifact left behind by a local test "
            "run, which makes the committed dashboard non-reproducible."
        ),
    )
    parser.add_argument(
        "--auto-create-todos",
        action="store_true",
        help="After scan-todos, create GitHub issues for untracked TODO items.",
    )
    parser.add_argument(
        "--todo-repo",
        help="Repository slug (owner/repo) for TODO issue creation; defaults to GITHUB_REPOSITORY.",
    )
    parser.add_argument(
        "--todo-token",
        help="GitHub token for TODO issue creation; defaults to GITHUB_TOKEN / GH_TOKEN.",
    )
    parser.add_argument(
        "--todo-max-issues",
        type=int,
        default=20,
        help="Maximum TODO issues to create when --auto-create-todos is enabled.",
    )
    return parser.parse_args()


PILOT_READINESS_TASK = "generate-pilot-readiness-dashboard"


def resolve_selected_scripts(args: argparse.Namespace) -> List[str]:
    if args.scripts:
        selected = [name.strip() for name in args.scripts.split(",") if name.strip()]
    else:
        selected = PROFILE_CONFIG[args.profile]

    unknown = [name for name in selected if name not in SCRIPT_CONFIG]
    if unknown:
        raise ValueError(f"Unknown script names: {', '.join(unknown)}")

    # generate-pilot-readiness-dashboard reads artifacts/pilot-acceptance/latest/pilot-readiness.json,
    # which PilotAcceptanceHarnessTests writes and .gitignore keeps untracked. Whether that artifact
    # happens to exist therefore decides whether the committed dashboard is regenerated as a
    # placeholder or enriched with one local run's ephemeral identifiers (fresh GUIDs, session ids,
    # timestamps). Anyone who ran the test suite and then any docs regeneration in the same workspace
    # silently committed local test output as repository truth, and the drift gate only caught it
    # afterwards. Opt in explicitly instead; the golden-path workflow calls the generator directly
    # with its own artifact-scoped output paths and is unaffected.
    if PILOT_READINESS_TASK in selected and not getattr(args, "include_pilot_readiness", False):
        selected = [name for name in selected if name != PILOT_READINESS_TASK]

    # Validation: --auto-create-todos requires scan-todos
    if args.auto_create_todos and "scan-todos" not in selected:
        raise ValueError(
            "--auto-create-todos requires scan-todos to be in the selected scripts. "
            "Either add scan-todos to --scripts or use a profile that includes it."
        )

    return selected


def run_script_with_args(name: str, root: Path, extra_args: Sequence[str] | None = None) -> ScriptResult:
    config = SCRIPT_CONFIG[name]
    script_path = root / "build" / "scripts" / "docs" / str(config["script"])
    command = [PYTHON_DISPLAY, str(script_path), *[str(arg) for arg in config.get("args", [])]]
    if extra_args:
        command.extend(str(arg) for arg in extra_args)

    started = time.perf_counter()
    proc = subprocess.run(execution_command(command), cwd=root, capture_output=True, text=True)
    duration = time.perf_counter() - started

    if proc.returncode == 0:
        status = "success"
        error = None
    else:
        status = "failed"
        stderr = proc.stderr.strip()
        stdout = proc.stdout.strip()
        error = stderr or stdout or "Script exited with non-zero status"

    return ScriptResult(
        name=name,
        command=command,
        return_code=proc.returncode,
        duration_seconds=round(duration, 3),
        status=status,
        output_file=str(config.get("output")) if config.get("output") else None,
        error=error,
    )


# Scripts that, with the arguments configured above, only read the tree and report. Neighbours in a
# profile run at the same time; a script that writes keeps its place, so every check still sees
# exactly the files it saw in a serial run.
READ_ONLY_SCRIPTS = frozenset({
    "check-public-type-reference", "check-endpoint-reference", "check-route-authorization-reference",
    "check-configuration-reference", "validate-docs-structure", "check-docfx-navigation", "check-cli-flag-docs",
    "check-config-reference-coverage", "check-migration-doc-references", "check-api-reference-routes",
    "check-doc-path-references", "check-doc-route-citations", "validate-agent-definitions",
    "validate-adapter-readiness", "check-adapter-readiness-matrix",
})
PARALLEL_CHECKS = min(4, os.cpu_count() or 1)


def script_groups(selected: Sequence[str]) -> List[List[str]]:
    """Split the selection, in order, into runs of read-only neighbours and single other scripts."""
    groups: List[List[str]] = []
    for name in selected:
        if name in READ_ONLY_SCRIPTS and groups and groups[-1][-1] in READ_ONLY_SCRIPTS:
            groups[-1].append(name)
        else:
            groups.append([name])
    return groups


def run_script(name: str, root: Path) -> ScriptResult:
    return run_script_with_args(name, root, extra_args=None)


def stable_command(command: Sequence[str], root: Path) -> List[str]:
    stable: List[str] = []
    resolved_root = root.resolve()
    for part in command:
        try:
            path = Path(part)
            if path.is_absolute():
                stable.append(path.resolve().relative_to(resolved_root).as_posix())
            else:
                stable.append(part)
        except (OSError, ValueError):
            stable.append(part)
    return stable


def stable_result(result: ScriptResult, root: Path) -> dict:
    payload = asdict(result)
    payload["command"] = stable_command(result.command, root)
    payload["duration_seconds"] = 0.0
    return payload


def write_markdown_summary(path: Path, results: Iterable[ScriptResult], dry_run: bool) -> None:
    rows = list(results)
    lines = [
        "# Documentation Automation Run Summary",
        "",
        "> Auto-generated by `build/scripts/docs/run-docs-automation.py`.",
        "",
        f"- Dry run: `{str(dry_run).lower()}`",
        "",
        "| Script | Status | Duration (s) | Output |",
        "|--------|--------|--------------|--------|",
    ]
    for result in rows:
        output = result.output_file or "-"
        lines.append(
            f"| `{result.name}` | `{result.status}` | `0.000` | `{output}` |"
        )

    failures = [r for r in rows if r.status == "failed"]
    if failures:
        lines.append("")
        lines.append("## Failures")
        lines.append("")
        for failed in failures:
            lines.append(f"- `{failed.name}`: {failed.error or 'Unknown error'}")

    path.parent.mkdir(parents=True, exist_ok=True)
    write_text_lf(path, "\n".join(lines) + "\n")


def write_run_summaries(args: argparse.Namespace, root: Path, selected: Sequence[str],
                        results: Sequence[ScriptResult], *, in_progress: bool = False) -> None:
    if args.summary_output:
        write_markdown_summary(Path(args.summary_output), results, args.dry_run)
        if in_progress:
            output = Path(args.summary_output)
            write_text_lf(output, output.read_text(encoding="utf-8") + "\nRun in progress; selected steps without results have not completed.\n")
        if not in_progress:
            print(f"Wrote markdown summary: {args.summary_output}")

    if args.json_output:
        payload = {
            "dry_run": args.dry_run,
            "profile": args.profile,
            "selected_scripts": selected,
            "results": [stable_result(result, root) for result in results],
        }
        if in_progress:
            payload["in_progress"] = True
        out = Path(args.json_output)
        out.parent.mkdir(parents=True, exist_ok=True)
        write_text_lf(out, json.dumps(payload, indent=2) + "\n")
        if not in_progress:
            print(f"Wrote JSON summary: {args.json_output}")


def main() -> int:  # noqa: C901
    args = parse_args()
    root = Path(__file__).resolve().parents[3]

    try:
        selected = resolve_selected_scripts(args)
    except ValueError as exc:
        print(f"Error: {exc}", file=sys.stderr)
        return 2

    print(f"Selected scripts ({len(selected)}): {', '.join(selected)}")

    results: List[ScriptResult] = []

    if args.dry_run:
        for name in selected:
            config = SCRIPT_CONFIG[name]
            script_path = root / "build" / "scripts" / "docs" / str(config["script"])
            command = [PYTHON_DISPLAY, str(script_path), *[str(arg) for arg in config.get("args", [])]]
            # For scan-todos, add JSON output if --auto-create-todos is set
            if name == "scan-todos" and args.auto_create_todos:
                command.extend(["--json-output", TODO_SCAN_JSON_PATH])
            results.append(
                ScriptResult(
                    name=name,
                    command=command,
                    return_code=0,
                    duration_seconds=0.0,
                    status="planned",
                    output_file=str(config.get("output")) if config.get("output") else None,
                )
            )
            print(f"[dry-run] {' '.join(command)}")

        if args.auto_create_todos and "scan-todos" in selected:
            issue_cmd = [
                PYTHON_DISPLAY,
                str(root / "build" / "scripts" / "docs" / "create-todo-issues.py"),
                "--scan-json",
                TODO_SCAN_JSON_PATH,
                "--output-json",
                TODO_ISSUE_SUMMARY_PATH,
                "--max-issues",
                str(args.todo_max_issues),
                "--dry-run",
            ]
            if args.todo_repo:
                issue_cmd.extend(["--repo", args.todo_repo])
            results.append(
                ScriptResult(
                    name="create-todo-issues",
                    command=issue_cmd,
                    return_code=0,
                    duration_seconds=0.0,
                    status="planned",
                    output_file=TODO_ISSUE_SUMMARY_PATH,
                )
            )
            print(f"[dry-run] {' '.join(issue_cmd)}")
    else:
        finished: Dict[str, ScriptResult] = {}
        leaders = {group[0]: group for group in script_groups(selected) if len(group) > 1}
        for name in selected:
            if name in leaders:
                group = leaders[name]
                print(f"Running {len(group)} read-only checks, up to {PARALLEL_CHECKS} at a time...")
                with ThreadPoolExecutor(PARALLEL_CHECKS) as pool:
                    finished.update(zip(group, pool.map(lambda item: run_script_with_args(item, root, extra_args=[]), group)))
            extra_args: List[str] = []
            if name == "scan-todos" and args.auto_create_todos:
                extra_args.extend(["--json-output", TODO_SCAN_JSON_PATH])

            if name == "generate-workflow-manifest":
                # The manifest audits these files. Publish completed results
                # before invoking it; selected-but-unrun steps remain absent,
                # so this partial report makes no success claim for the child.
                write_run_summaries(args, root, selected, results, in_progress=True)
            print(f"Running {name}...")
            result = finished.pop(name, None) or run_script_with_args(name, root, extra_args=extra_args)
            results.append(result)
            print(f" -> {result.status} ({result.duration_seconds:.3f}s)")

            if result.status != "success" and not args.continue_on_error:
                print("Stopping due to failure. Use --continue-on-error to continue.", file=sys.stderr)
                break

        any_failed = any(r.status == "failed" for r in results)

        if args.auto_create_todos and "scan-todos" in selected:
            scan_result = next((result for result in results if result.name == "scan-todos"), None)
            if any_failed and not args.continue_on_error:
                print(
                    "Skipping create-todo-issues because a prior script failed "
                    "(use --continue-on-error to override).",
                    file=sys.stderr,
                )
            elif scan_result is None or scan_result.status != "success":
                print("Skipping create-todo-issues because scan-todos did not succeed.", file=sys.stderr)
            else:
                # Build additional args beyond SCRIPT_CONFIG defaults
                issue_args: List[str] = ["--max-issues", str(args.todo_max_issues)]
                if args.todo_repo:
                    issue_args.extend(["--repo", args.todo_repo])
                if args.todo_token:
                    issue_args.extend(["--token", args.todo_token])

                print("Running create-todo-issues...")
                todo_result = run_script_with_args("create-todo-issues", root, extra_args=issue_args)
                results.append(todo_result)
                print(f" -> {todo_result.status} ({todo_result.duration_seconds:.3f}s)")

                if todo_result.status != "success" and not args.continue_on_error:
                    print("Stopping due to failure. Use --continue-on-error to continue.", file=sys.stderr)

    write_run_summaries(args, root, selected, results)

    failed = [r for r in results if r.status == "failed"]
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
