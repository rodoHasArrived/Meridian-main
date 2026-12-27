#!/usr/bin/env python3
"""Contract compatibility gate for workstation/strategy/ledger API surfaces."""

from __future__ import annotations

import argparse
import re
import shutil
import subprocess
import sys
from pathlib import Path

TRACKED_PREFIXES = (
    "src/Meridian.Contracts/Workstation/",
    "src/Meridian.Contracts/FundStructure/",
    "src/Meridian.Strategies/Services/",
    "src/Meridian.Ledger/",
)
TRACKED_EXACT = {
    "src/Meridian.Contracts/Api/UiApiRoutes.cs",
    "src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs",
}

BREAKING_REMOVAL_PATTERNS = (
    re.compile(r"^-\s*public\s+(?:sealed\s+|static\s+|partial\s+|readonly\s+|abstract\s+)*"
               r"(?:record|class|interface|enum|struct|delegate)\b"),
    re.compile(r"^-\s*public\s+[^=;]+\("),
    re.compile(r"^-\s*public\s+(?:const|static\s+readonly)\s+string\s+[A-Za-z_]\w*\s*="),
    re.compile(r"^-\s*public\s+(?:required\s+|static\s+|virtual\s+|override\s+|sealed\s+|readonly\s+)*"
               r"[A-Za-z_][\w<>,?\[\]\s.]*\s+[A-Za-z_]\w*\s*\{\s*(?:get|init|set)\b"),
    re.compile(r"^-\s*group\.Map(?:Get|Post|Put|Delete|Patch)\("),
    re.compile(r"^-\s*\.WithName\("),
    re.compile(r"^-\s*\.Produces<"),
)

CS_CONTRACT_TYPE_PATTERN = (
    r"(?:bool|byte|sbyte|short|ushort|int|uint|long|ulong|float|double|decimal|string|object|"
    r"Guid|DateOnly|DateTime|DateTimeOffset|TimeSpan|CancellationToken|"
    r"IReadOnlyList<[^>]+>|IReadOnlyDictionary<[^>]+>|IEnumerable<[^>]+>|"
    r"Dictionary<[^>]+>|List<[^>]+>|[A-Z][\w.<>?,\[\]]+)(?:\[\])?\??"
)

BREAKING_CONTRACT_SHAPE_PATTERNS = (
    re.compile(
        r"^-\s*(?:\[property:\s*[^\]]+\]\s*)?"
        rf"{CS_CONTRACT_TYPE_PATTERN}\s+@?[A-Za-z_]\w*\s*(?:=\s*[^,)]+)?\s*[,)]\s*;?\s*$"
    ),
    re.compile(r"^-\s*[A-Z][A-Za-z0-9_]*\s*(?:=\s*[-+]?\d+)?\s*,?\s*$"),
)

GIT_EXECUTABLE = shutil.which("git") or shutil.which("git.cmd") or "git"
DEFAULT_MATRIX_DOC = "docs/reference/contract-compatibility-matrix.md"
# One file per change. Notes appended to the matrix all landed on the same line, so any two open
# pull requests with a note conflicted there. An entry in the matrix itself still counts.
MIGRATION_NOTES_DIR = "docs/reference/contract-migration-notes/"

GOVERNANCE_DTO_PATH_HINTS = ("workstation", "fundstructure", "governance", "accounting", "reporting")
INSTRUMENT_FIELD_HINTS = (
    "instrument",
    "symbol",
    "ticker",
    "cusip",
    "isin",
    "figi",
)
REQUIRED_SECURITY_MASTER_HINTS = (
    "securityid",
    "securitymaster",
    "provenance",
    "source",
)
RECORD_PARAMETER_ADDITION_PATTERN = re.compile(
    r"^\+\s*(?:\[property:\s*[^\]]+\]\s*)?"
    rf"({CS_CONTRACT_TYPE_PATTERN})\s+@?([A-Za-z_]\w*)\s*(?:=\s*([^,)]+))?\s*[,)]\s*;?\s*$"
)
PROPERTY_ADDITION_PATTERN = re.compile(
    r"^\+\s*public\s+(required\s+)?(?:static\s+|virtual\s+|override\s+|sealed\s+|readonly\s+)*"
    rf"({CS_CONTRACT_TYPE_PATTERN})\s+([A-Za-z_]\w*)\s*\{{\s*(?:get|init|set)\b"
)


def run_git(args: list[str]) -> str:
    result = subprocess.run([GIT_EXECUTABLE, *args], check=True, capture_output=True, text=True)
    return result.stdout


def is_tracked(path: str) -> bool:
    return path in TRACKED_EXACT or path.startswith(TRACKED_PREFIXES)


def load_pr_body(path: str | None) -> str:
    if not path:
        return ""
    file_path = Path(path)
    if not file_path.exists():
        return ""
    return file_path.read_text(encoding="utf-8")


def migration_note_in_pr_body(pr_body: str) -> bool:
    if not pr_body.strip():
        return False

    if re.search(r"\[x\]\s+.*contract migration notes added", pr_body, re.IGNORECASE):
        return True

    return bool(re.search(r"migration notes", pr_body, re.IGNORECASE))


def migration_note_paths(matrix_doc_path: str) -> list[str]:
    """Where a migration note may be added. A custom matrix does not use the shared note files."""
    return [matrix_doc_path, MIGRATION_NOTES_DIR] if matrix_doc_path == DEFAULT_MATRIX_DOC else [matrix_doc_path]


def migration_notes_updated(changed_files: list[str], matrix_doc_path: str) -> bool:
    return any(changed == path or (path.endswith("/") and changed.startswith(path) and changed != f"{path}README.md")
               for path in migration_note_paths(matrix_doc_path) for changed in changed_files)


def migration_note_in_matrix(diff_range: str, matrix_doc_path: str) -> bool:
    """Checks if a new migration note entry was added in the diff."""
    try:
        patch = run_git(["diff", "--unified=0", diff_range, "--", *migration_note_paths(matrix_doc_path),
                         f":(exclude){MIGRATION_NOTES_DIR}README.md"])
        return bool(re.search(r"^\+\s*-\s+\d{4}-\d{2}-\d{2}:", patch, re.MULTILINE))
    except Exception:
        return False


def is_breaking_removal_line(line: str) -> bool:
    return any(pattern.search(line) for pattern in BREAKING_REMOVAL_PATTERNS) or any(
        pattern.search(line) for pattern in BREAKING_CONTRACT_SHAPE_PATTERNS
    )


def patch_has_breaking_removal(patch: str) -> bool:
    return any(is_breaking_removal_line(line) for line in patch.splitlines())


def _is_contract_source_file(path: str) -> bool:
    normalized = path.lower()
    return normalized.startswith("src/meridian.contracts/") and normalized.endswith(".cs")


def find_required_field_regressions(changed_files: list[str], patch: str) -> list[str]:
    current_file: str | None = None
    violations: set[str] = set()
    tracked_contract_files = {path for path in changed_files if _is_contract_source_file(path)}
    if not tracked_contract_files:
        return []

    for raw_line in patch.splitlines():
        if raw_line.startswith("+++ b/"):
            current_file = raw_line[len("+++ b/"):].strip()
            continue
        if not current_file or current_file not in tracked_contract_files:
            continue
        if not raw_line.startswith("+") or raw_line.startswith("+++"):
            continue

        line = raw_line.rstrip()
        property_match = PROPERTY_ADDITION_PATTERN.match(line)
        if property_match:
            required_prefix, property_type, _ = property_match.groups()
            is_required = bool(required_prefix) or not property_type.endswith("?")
            if is_required:
                violations.add(current_file)
            continue

        parameter_match = RECORD_PARAMETER_ADDITION_PATTERN.match(line)
        if not parameter_match:
            continue
        parameter_type, _, default_expression = parameter_match.groups()
        is_nullable = parameter_type.endswith("?")
        has_safe_default = bool(default_expression and default_expression.strip() in ("null", "default", "default!"))
        if not is_nullable and not has_safe_default:
            violations.add(current_file)

    return sorted(violations)


def _is_governance_contract_dto_path(path: str) -> bool:
    normalized = path.lower()
    return normalized.startswith("src/meridian.contracts/") and normalized.endswith(".cs") and any(
        hint in normalized for hint in GOVERNANCE_DTO_PATH_HINTS
    )


def find_missing_security_master_instrument_references(changed_files: list[str], patch: str) -> list[str]:
    instrument_touched_by_file: dict[str, bool] = {}
    for raw_line in patch.splitlines():
        if raw_line.startswith("+++ b/"):
            path = raw_line[len("+++ b/"):].strip()
            instrument_touched_by_file[path] = False
            continue
        if not raw_line.startswith("+") or raw_line.startswith("+++"):
            continue
        line = raw_line[1:].strip().lower()
        if any(hint in line for hint in INSTRUMENT_FIELD_HINTS):
            current = next(reversed(instrument_touched_by_file), None)
            if current:
                instrument_touched_by_file[current] = True

    violations: list[str] = []
    for file_path in changed_files:
        if not _is_governance_contract_dto_path(file_path):
            continue
        if not instrument_touched_by_file.get(file_path):
            continue
        body = Path(file_path).read_text(encoding="utf-8").lower()
        if any(hint in body for hint in REQUIRED_SECURITY_MASTER_HINTS):
            continue
        violations.append(file_path)

    return violations


def main() -> int:
    parser = argparse.ArgumentParser(description="Enforce contract compatibility migration-note requirements.")
    parser.add_argument("--base", required=True, help="Base git ref for comparison.")
    parser.add_argument("--head", required=True, help="Head git ref for comparison.")
    parser.add_argument(
        "--matrix-doc",
        default=DEFAULT_MATRIX_DOC,
        help="Compatibility matrix documentation path.",
    )
    parser.add_argument("--pr-body-file", default=None, help="Optional pull request body text file.")
    args = parser.parse_args()

    diff_range = f"{args.base}...{args.head}"
    changed_files_raw = run_git(["diff", "--name-only", diff_range])
    changed_files = [line.strip() for line in changed_files_raw.splitlines() if line.strip()]

    tracked_changed_files = [path for path in changed_files if is_tracked(path)]
    if not tracked_changed_files:
        print("No tracked contract surfaces changed; compatibility gate passed.")
        return 0

    print("Tracked surfaces changed:")
    for path in tracked_changed_files:
        print(f"  - {path}")

    patch = run_git(["diff", "--unified=0", diff_range, "--", *tracked_changed_files])
    security_master_reference_violations = find_missing_security_master_instrument_references(tracked_changed_files, patch)
    if security_master_reference_violations:
        print("Contract compatibility gate failed: governance/accounting/reporting DTO instrument metadata must include Security Master identity/provenance fields.")
        for violation in security_master_reference_violations:
            print(f"- Add required Security Master identity/provenance fields to `{violation}` (for example: SecurityId + SecurityMasterSource/Provenance).")
        return 1

    required_field_violations = find_required_field_regressions(tracked_changed_files, patch)
    if required_field_violations:
        print("Contract compatibility gate failed: v1 contract changes must be additive-only and cannot introduce new required fields.")
        for violation in required_field_violations:
            print(f"- Make new DTO members optional in `{violation}` (nullable or null/default-backed) or defer to a versioned v2 contract.")
        return 1

    is_breaking = patch_has_breaking_removal(patch)

    if not is_breaking:
        print("Tracked surfaces changed, but no breaking-removal heuristic matched; compatibility gate passed.")
        return 0

    print("Potential breaking contract change detected by removal heuristics.")

    matrix_doc = Path(args.matrix_doc)
    matrix_updated = migration_notes_updated(changed_files, args.matrix_doc)
    where = " or in a new file under ".join(f"`{path}`" for path in migration_note_paths(args.matrix_doc))
    has_matrix_migration_note = migration_note_in_matrix(diff_range, args.matrix_doc)
    pr_body = load_pr_body(args.pr_body_file)
    has_pr_migration_note = migration_note_in_pr_body(pr_body)

    failures: list[str] = []
    if not matrix_updated:
        failures.append(f"- Add compatibility and migration notes for this break to {where}.")
    if not has_matrix_migration_note:
        failures.append(f"- Add an entry in `- YYYY-MM-DD:` format to {where}.")
    if args.pr_body_file and not has_pr_migration_note:
        failures.append("- Include migration notes in the PR body and check the contract migration-notes checklist item.")

    if failures:
        print("Contract compatibility gate failed:")
        for failure in failures:
            print(failure)
        return 1

    print("Breaking change has migration documentation and notes; compatibility gate passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
