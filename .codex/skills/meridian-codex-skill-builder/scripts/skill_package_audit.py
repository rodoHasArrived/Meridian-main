#!/usr/bin/env python3
"""Audit Meridian repo-local Codex skill package completeness."""

from __future__ import annotations

import argparse
import ast
import importlib.util
import json
import re
import sys
from dataclasses import asdict, dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[4]
CODEX_SKILLS = REPO_ROOT / ".codex" / "skills"
CODEX_AGENTS = REPO_ROOT / ".codex" / "agents"
CODEX_CONFIG = REPO_ROOT / ".codex" / "config.toml"
CODEX_SKILLS_README = CODEX_SKILLS / "README.md"
CODEX_DOCS_README = REPO_ROOT / "docs" / "ai" / "codex" / "README.md"
AI_SKILLS_README = REPO_ROOT / "docs" / "ai" / "skills" / "README.md"
ROUTE_RULES = REPO_ROOT / "docs" / "ai" / "codex" / "prompt-route-rules.json"
REQUIRED_SECTIONS = (
    "## Use When",
    "## Do Not Use When",
    "## Workflow",
    "## Handoffs",
    "## Validation",
    "## Output Standards",
)
SCRIPT_NAME_RE = re.compile(r"^[a-z][a-z0-9_]*\.py$")
HELPER = CODEX_SKILLS / "_shared" / "scripts" / "simple_skill_eval_runner.py"
SPEC = importlib.util.spec_from_file_location("skill_package_eval_contract", HELPER)
assert SPEC and SPEC.loader
EVAL_CONTRACT = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = EVAL_CONTRACT
SPEC.loader.exec_module(EVAL_CONTRACT)


@dataclass(frozen=True)
class Finding:
    severity: str
    path: str
    message: str


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--skill", action="append", required=True, help="Skill name or path. Repeatable.")
    parser.add_argument("--summary", action="store_true", help="Emit a compact human-readable summary.")
    parser.add_argument("--json", action="store_true", help="Emit machine-readable JSON.")
    parser.add_argument("--fail-on-warning", action="store_true", help="Return nonzero on warnings.")
    return parser.parse_args()


def repo_relative(path: Path) -> str:
    try:
        return path.resolve().relative_to(REPO_ROOT.resolve()).as_posix()
    except ValueError:
        return path.as_posix()


def read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8", errors="replace")


def resolve_skill(value: str) -> Path:
    candidate = Path(value)
    if candidate.exists():
        return candidate.resolve()
    return CODEX_SKILLS / value


def require_file(findings: list[Finding], path: Path, label: str) -> bool:
    if path.is_file():
        return True
    findings.append(Finding("error", repo_relative(path), f"Missing {label}."))
    return False


def contains(path: Path, marker: str) -> bool:
    return path.is_file() and marker in read_text(path)


def validate_eval_files(skill_dir: Path, findings: list[Finding]) -> None:
    """Read fixture contracts without running a command or promoting a baseline."""
    eval_path = skill_dir / "evals" / "evals.json"
    if not eval_path.is_file():
        return
    try:
        payload = EVAL_CONTRACT.strict_json(read_text(eval_path))
        cases = EVAL_CONTRACT.validate_cases(payload, skill_dir.name, require_commands=False)
    except (OSError, ValueError) as exc:
        findings.append(Finding("error", repo_relative(eval_path), f"Invalid eval fixture: {exc}"))
        return
    baseline_path = skill_dir / "evals" / "benchmark_baseline.json"
    if not baseline_path.is_file():
        return
    try:
        # Assurance has a separate trace-check rate contract; do not reinterpret it
        # as a deterministic status baseline or require a new behavioral score.
        if all("deterministic_command" in case for case in cases):
            EVAL_CONTRACT.load_baseline(skill_dir, cases)
        else:
            baseline = EVAL_CONTRACT.strict_json(read_text(baseline_path))
            if not isinstance(baseline, dict) or baseline.get("skill_name", skill_dir.name) != skill_dir.name:
                raise ValueError("baseline must identify the same skill")
            entries = baseline.get("baselines")
            if not isinstance(entries, list):
                raise ValueError("baselines must be a list")
            known_ids = {case["id"] for case in cases}
            seen_ids: set[int] = set()
            for entry in entries:
                if (not isinstance(entry, dict) or type(entry.get("eval_id")) is not int
                        or entry["eval_id"] not in known_ids or entry["eval_id"] in seen_ids):
                    raise ValueError("baseline entries need unique known eval_id values")
                seen_ids.add(entry["eval_id"])
                rate = entry.get("accepted_pass_rate")
                if not EVAL_CONTRACT.finite_number(rate) or not 0 <= rate <= 1:
                    raise ValueError("accepted_pass_rate must be a finite number between 0 and 1")
    except (OSError, ValueError) as exc:
        findings.append(Finding("error", repo_relative(baseline_path), f"Invalid eval baseline: {exc}"))


def validate_skill(skill_dir: Path) -> dict[str, object]:
    findings: list[Finding] = []
    skill_name = skill_dir.name
    skill_md = skill_dir / "SKILL.md"
    openai_yaml = skill_dir / "agents" / "openai.yaml"
    evals_json = skill_dir / "evals" / "evals.json"
    baseline_json = skill_dir / "evals" / "benchmark_baseline.json"
    run_evals = skill_dir / "scripts" / "run_evals.py"
    score_eval = skill_dir / "scripts" / "score_eval.py"
    agent_profile = CODEX_AGENTS / f"{skill_name}.toml"

    if not skill_dir.exists():
        findings.append(Finding("error", repo_relative(skill_dir), "Skill directory is missing."))
        return {"skill": skill_name, "status": "fail", "findings": [asdict(f) for f in findings]}

    if require_file(findings, skill_md, "SKILL.md"):
        text = read_text(skill_md)
        for marker in (f"name: {skill_name}", "description:", "../_shared/project-context.md", "../_shared/codex-execution-contract.md"):
            if marker not in text:
                findings.append(Finding("error", repo_relative(skill_md), f"Missing marker {marker!r}."))
        for section in REQUIRED_SECTIONS:
            if section not in text:
                findings.append(Finding("error", repo_relative(skill_md), f"Missing required section {section}."))
        if "Trigger examples:" not in text:
            findings.append(Finding("error", repo_relative(skill_md), "Missing trigger examples."))
        if "Non-trigger examples:" not in text:
            findings.append(Finding("error", repo_relative(skill_md), "Missing non-trigger examples."))

    if require_file(findings, openai_yaml, "agents/openai.yaml"):
        openai_text = read_text(openai_yaml)
        for marker in ("display_name:", "short_description:", "default_prompt:", f"${skill_name}"):
            if marker not in openai_text:
                findings.append(Finding("error", repo_relative(openai_yaml), f"Missing marker {marker!r}."))

    for path, label in (
        (evals_json, "evals/evals.json"),
        (baseline_json, "evals/benchmark_baseline.json"),
        (run_evals, "scripts/run_evals.py"),
        (score_eval, "scripts/score_eval.py"),
        (agent_profile, "Codex agent profile"),
    ):
        require_file(findings, path, label)

    scripts = [path for path in (skill_dir / "scripts").glob("*.py")] if (skill_dir / "scripts").exists() else []
    helper_scripts = [path.name for path in scripts if path.name not in {"run_evals.py", "score_eval.py"}]
    if not helper_scripts:
        findings.append(Finding("error", repo_relative(skill_dir / "scripts"), "Missing a skill-specific helper script."))
    for script in scripts:
        if not SCRIPT_NAME_RE.fullmatch(script.name):
            findings.append(Finding("warning", repo_relative(script), "Python script should use lowercase snake_case."))
        try:
            # Let Python honor a UTF-8 BOM or declared source encoding just as execution does.
            ast.parse(script.read_bytes(), filename=repo_relative(script))
        except (OSError, SyntaxError) as exc:
            findings.append(Finding("error", repo_relative(script), f"Invalid Python script: {exc}"))

    validate_eval_files(skill_dir, findings)

    for path, label in (
        (CODEX_CONFIG, ".codex/config.toml"),
        (CODEX_SKILLS_README, ".codex/skills/README.md"),
        (CODEX_DOCS_README, "docs/ai/codex/README.md"),
        (AI_SKILLS_README, "docs/ai/skills/README.md"),
        (ROUTE_RULES, "prompt-route-rules.json"),
    ):
        if not contains(path, skill_name):
            findings.append(Finding("error", repo_relative(path), f"{label} does not mention {skill_name}."))

    status = "fail" if any(finding.severity == "error" for finding in findings) else "pass"
    return {
        "skill": skill_name,
        "status": status,
        "helper_scripts": helper_scripts,
        "findings": [asdict(finding) for finding in findings],
    }


def main() -> int:
    args = parse_args()
    reports = [validate_skill(resolve_skill(value)) for value in args.skill]
    error_count = sum(
        1 for report in reports for finding in report["findings"] if finding["severity"] == "error"
    )
    warning_count = sum(
        1 for report in reports for finding in report["findings"] if finding["severity"] == "warning"
    )
    payload = {
        "status": "fail" if error_count else "pass",
        "summary": {
            "skill_count": len(reports),
            "error_count": error_count,
            "warning_count": warning_count,
        },
        "reports": reports,
    }

    if args.json:
        print(json.dumps(payload, indent=2))
    else:
        for report in reports:
            print(f"{report['skill']}: {report['status']}")
            for finding in report["findings"]:
                print(f"  {finding['severity']}: {finding['path']}: {finding['message']}")
        if args.summary:
            summary = payload["summary"]
            print(
                f"skill_package_audit status={payload['status']} "
                f"skills={summary['skill_count']} errors={summary['error_count']} warnings={summary['warning_count']}"
            )

    if error_count:
        return 1
    if args.fail_on_warning and warning_count:
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
