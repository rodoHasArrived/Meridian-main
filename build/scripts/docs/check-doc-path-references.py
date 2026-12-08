#!/usr/bin/env python3
"""Fail when a canonical document names a repository path that does not exist.

Reference, operator, architecture, start, development, testing, security and domain pages name
source files, scripts and folders in backticks (for example ``src/Meridian.Storage/Wal/...``).
Those paths rot silently when code moves: in December 2026 the OMS/EMS integration reference
still pointed at ``src/Meridian.Ui.Shared/Contracts/Integrations/`` after the contracts had moved
to ``src/Meridian.Workstation.Abstractions``, and the security remediation backlog named four
files that no longer existed. ``repair-links.py`` checks Markdown links only, so nothing caught
backticked paths.

This check is a ratchet:

* It scans backticked tokens that start with a top-level repository folder (``src/``, ``tests/``,
  ``build/``, ``scripts/``, ``deploy/``, ``config/``, ``database/``, ``docs/``, ``tools/``,
  ``benchmarks/``) in the canonical documentation lanes listed in ``SCOPES``.
* A path counts as present when it exists, when Git ignores it (build output, local
  configuration), or when the maintained generation manifest delivers it as a CI file or tree.
  Tokens containing glob or placeholder characters (``*``, ``{``, ``<``) are skipped.
* ``doc-path-reference-baseline.json`` records the missing references that are intentional when
  the baseline was last updated, such as legacy-path routing tables. A missing reference not in
  the baseline is a finding. Baselined references that now resolve are reported so the baseline
  can shrink.

Dated reviews, plans, blueprints and evidence are out of scope: they describe the tree at their
date or files that do not exist yet. After fixing or intentionally keeping a reference, run with
``--update-baseline``.

Exit codes: 0 clean, 1 findings, 2 usage error.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]

BASELINE = "build/scripts/docs/doc-path-reference-baseline.json"
GENERATION_MANIFEST = "build/scripts/maintained-generation-outputs.json"

# Canonical documentation lanes. Directories are scanned recursively for Markdown.
SCOPES = (
    "README.md",
    "docs/README.md",
    "docs/HELP.md",
    "docs/engineering/README.md",
    "docs/reference",
    "docs/operators",
    "docs/architecture",
    "docs/start",
    "docs/development",
    "docs/testing",
    "docs/security",
    "docs/domain",
)

# Sub-trees inside SCOPES that hold dated evidence rather than maintained guidance.
EXCLUDED_PARTS = frozenset({"evidence", "generated", "source-api"})

_TOP_LEVEL = "src|tests|build|scripts|deploy|config|database|docs|tools|benchmarks"
_PATH_TOKEN = re.compile(r"`((?:" + _TOP_LEVEL + r")/[A-Za-z0-9_./\-]+)`")
_PLACEHOLDER = re.compile(r"[*{}<>]")


@dataclass(frozen=True, order=True)
class Finding:
    document: str
    line: int
    path: str

    @property
    def key(self) -> str:
        return f"{self.document}::{self.path}"

    def render(self) -> str:
        return (
            f"{self.document}:{self.line}: `{self.path}` does not exist, is not ignored by Git and "
            "is not a CI-delivered generated output (fix the path, or update the baseline if the "
            "reference is intentionally historical)"
        )


def _scope_files(repo_root: Path) -> list[Path]:
    files: list[Path] = []
    for scope in SCOPES:
        target = repo_root / scope
        if target.is_file():
            files.append(target)
        elif target.is_dir():
            for path in sorted(target.rglob("*.md")):
                relative_parts = path.relative_to(target).parts
                if EXCLUDED_PARTS.intersection(relative_parts):
                    continue
                files.append(path)
    return files


def _delivered_outputs(repo_root: Path) -> tuple[set[str], tuple[str, ...]]:
    manifest = repo_root / GENERATION_MANIFEST
    if not manifest.is_file():
        return set(), ()
    delivery = json.loads(manifest.read_text(encoding="utf-8")).get("delivery", {})
    files = {str(entry).rstrip("/") for entry in delivery.get("ci_files", [])}
    trees = tuple(str(entry).rstrip("/") for entry in delivery.get("ci_trees", []))
    return files, trees


def _git_ignored(repo_root: Path, candidates: list[str]) -> set[str]:
    if not candidates or not (repo_root / ".git").exists():
        return set()
    try:
        completed = subprocess.run(
            ["git", "-C", str(repo_root), "check-ignore", "--no-index", "--stdin"],
            # A directory-only pattern such as ``bin/`` matches only with the trailing slash.
            input="\n".join(candidates + [candidate + "/" for candidate in candidates]) + "\n",
            capture_output=True,
            text=True,
            check=False,
        )
    except OSError:
        return set()
    return {line.strip().rstrip("/") for line in completed.stdout.splitlines() if line.strip()}


def candidate_references(repo_root: Path) -> list[Finding]:
    """Return every backticked repository path in scope that does not exist on disk."""
    missing: list[Finding] = []
    for document in _scope_files(repo_root):
        relative_doc = document.relative_to(repo_root).as_posix()
        text = document.read_text(encoding="utf-8", errors="replace")
        for line_number, line in enumerate(text.splitlines(), start=1):
            for match in _PATH_TOKEN.finditer(line):
                token = match.group(1).rstrip("/.")
                if _PLACEHOLDER.search(token):
                    continue
                if (repo_root / token).exists():
                    continue
                missing.append(Finding(relative_doc, line_number, token))
    return missing


def scan(repo_root: Path) -> list[Finding]:
    """Return missing references that are neither Git-ignored nor CI-delivered outputs."""
    missing = candidate_references(repo_root)
    files, trees = _delivered_outputs(repo_root)
    ignored = _git_ignored(repo_root, sorted({finding.path for finding in missing}))
    findings = []
    for finding in missing:
        path = finding.path
        if path in files or path in ignored:
            continue
        if any(path == tree or path.startswith(tree + "/") for tree in trees):
            continue
        findings.append(finding)
    return sorted(set(findings))


def load_baseline(repo_root: Path) -> set[str]:
    path = repo_root / BASELINE
    if not path.is_file():
        return set()
    return set(json.loads(path.read_text(encoding="utf-8")).get("intentionalReferences", []))


def write_baseline(repo_root: Path, findings: list[Finding]) -> None:
    payload = {
        "description": (
            "Backticked repository paths in canonical docs that are intentionally absent, such as "
            "legacy-path routing tables and historical notes. Entries are '<document>::<path>'. "
            "check-doc-path-references.py fails on any other missing path. Regenerate with: "
            "python build/scripts/docs/check-doc-path-references.py --update-baseline"
        ),
        "intentionalReferences": sorted({finding.key for finding in findings}),
    }
    target = repo_root / BASELINE
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def evaluate(repo_root: Path) -> tuple[list[Finding], list[Finding], set[str]]:
    """Return (new_findings, baselined_findings, baseline_entries_now_resolved)."""
    findings = scan(repo_root)
    baseline = load_baseline(repo_root)
    new = [finding for finding in findings if finding.key not in baseline]
    known = [finding for finding in findings if finding.key in baseline]
    resolved = baseline - {finding.key for finding in findings}
    return new, known, resolved


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root.")
    parser.add_argument("--summary", action="store_true", help="Print only the summary line.")
    parser.add_argument(
        "--update-baseline",
        action="store_true",
        help="Record every currently missing reference as intentional, then exit 0.",
    )
    args = parser.parse_args(argv)

    root = args.root.resolve()
    if not (root / "docs").is_dir():
        print(f"error: {root / 'docs'} does not exist", file=sys.stderr)
        return 2

    if args.update_baseline:
        findings = scan(root)
        write_baseline(root, findings)
        print(f"Baseline updated: {len({f.key for f in findings})} intentional reference(s) recorded in {BASELINE}")
        return 0

    new, known, resolved = evaluate(root)
    if not args.summary:
        for finding in new:
            print(finding.render())
        if resolved:
            print(f"note: {len(resolved)} baselined reference(s) now resolve; --update-baseline drops them")
    status = "FAIL" if new else "OK"
    print(
        f"{status}: {len(new)} missing repository path reference(s) in canonical docs; "
        f"{len(known)} baselined as intentional"
    )
    return 1 if new else 0


if __name__ == "__main__":
    sys.exit(main())
