#!/usr/bin/env python3
"""Fail when a canonical document cites an HTTP route that no mapping in ``src/`` resolves.

Operator runbooks, start guides, architecture pages and the AI guidance files tell readers which
routes to call. Those citations rot silently when routes are renamed: in December 2026
``docs/ai/claude/CLAUDE.api.md`` still listed a ``/api/backtesting/*`` family and
``/api/portfolio/positions`` that no longer exist, the security remediation backlog named
``/api/compliance/approvals/{id}/decision`` after the route had become
``/api/compliance/approval-requests/{id}/decisions``, and the evidence fabric page placed the vault
manifest under ``/api``. ``check-api-reference-routes.py`` protects ``api-reference.md`` only, and
``check-doc-path-references.py`` checks file paths, not routes.

How a citation is resolved:

* Every backticked or plain ``/api/...`` token in the documents listed in ``SCOPES`` is a
  citation. A query string is dropped, and tokens with ``*``, ``<``, ``...`` or ``…`` are skipped
  as families or placeholders.
* The mapped set combines the HTTP declaration resolver from ``render-endpoint-reference.py``
  (literal routes, ``MapGroup`` prefixes, groups passed into helpers) with ``UiApiRoutes``
  constants and local ``const string`` routes, including ``+ "/suffix"`` concatenations, that are
  referenced from a file that maps endpoints.
* A citation resolves when it matches a mapped route segment by segment. A ``{name}`` segment on
  either side matches any segment, so ``/api/providers/alpaca/verify`` resolves against
  ``/api/providers/{providerName}/verify``. A citation that is a literal leading segment run of a
  mapped route also resolves, so route families such as ``/api/workstation/reporting`` are allowed.

This check is a ratchet. ``doc-route-citation-baseline.json`` records citations that are
intentionally unresolved, such as historical changelog entries or routes mapped through a pattern
the resolver cannot see. A new unresolved citation fails. Baselined citations that now resolve are
reported so the baseline can shrink. A resolving citation says only that some mapping matches; it
does not prove the HTTP method, permission or behavior the document describes.

Exit codes: 0 clean, 1 findings, 2 usage error.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import re
import sys
from dataclasses import dataclass
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]
HERE = Path(__file__).resolve().parent

BASELINE = "build/scripts/docs/doc-route-citation-baseline.json"
ROUTES_FILE = "src/Meridian.Contracts/Api/UiApiRoutes.cs"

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
    "docs/ai/claude",
)

# Sub-trees inside SCOPES that hold dated evidence or generated output rather than guidance.
EXCLUDED_PARTS = frozenset({"evidence", "generated", "source-api"})

_CITATION = re.compile(r"(?<![\w/.\-])(/api/[A-Za-z0-9_\-/{}.:*<>…]*[A-Za-z0-9_}*>…])")
_SKIP = re.compile(r"[*<>]|\.\.\.|…")
_CONSTRAINT = re.compile(r"\{(\w+)(?::[^}]*)?\??\}")
_CONSTANT = re.compile(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"')
_LOCAL_ROUTE = re.compile(r'const\s+string\s+(\w+)\s*=\s*"(/api/[^"]*)"')
_ROUTE_REFERENCE = re.compile(r'UiApiRoutes\.(\w+)(?:\s*\+\s*"([^"]*)")?')
_LITERAL_MAP = re.compile(r'\.Map(?:Get|Post|Put|Delete|Patch|Methods)\(\s*"(/api/[^"]*)"')


@dataclass(frozen=True, order=True)
class Finding:
    document: str
    line: int
    route: str

    @property
    def key(self) -> str:
        return f"{self.document}::{self.route}"

    def render(self) -> str:
        return (
            f"{self.document}:{self.line}: `{self.route}` matches no route mapped in src/ "
            "(fix the citation, or update the baseline if it is intentionally historical)"
        )


def normalize(route: str) -> str:
    return _CONSTRAINT.sub(r"{\1}", route.split("?", 1)[0].strip()).rstrip("/.:") or "/"


def _segments(route: str) -> tuple[str, ...]:
    return tuple("{}" if part.startswith("{") else part for part in route.strip("/").split("/"))


def _skip_source(path: Path, root: Path) -> bool:
    return any(part in {"bin", "obj", "node_modules"} for part in path.relative_to(root).parts)


def _declared_routes(repo_root: Path) -> set[str]:
    """Routes the HTTP declaration resolver sees, including MapGroup prefixes and mounted helpers."""
    script = HERE / "render-endpoint-reference.py"
    spec = importlib.util.spec_from_file_location("doc_route_citations_endpoint_reference", script)
    if spec is None or spec.loader is None:
        return set()
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    routes: set[str] = set()
    for declaration in module.collect(repo_root):
        routes.add(normalize(declaration.route))
        routes.update(normalize(route) for route in declaration.mounted_routes)
    return routes


def mapped_routes(repo_root: Path, include_declarations: bool = True) -> set[str]:
    routes_file = repo_root / ROUTES_FILE
    constants = (
        dict(_CONSTANT.findall(routes_file.read_text(encoding="utf-8", errors="replace")))
        if routes_file.is_file()
        else {}
    )
    routes: set[str] = set()
    src = repo_root / "src"
    for path in sorted(src.rglob("*.cs")):
        if _skip_source(path, repo_root) or path.name == Path(ROUTES_FILE).name:
            continue
        text = path.read_text(encoding="utf-8", errors="replace")
        if ".Map" not in text:
            continue
        for name, suffix in _ROUTE_REFERENCE.findall(text):
            if name in constants:
                routes.add(normalize(constants[name] + suffix))
        for name, value in _LOCAL_ROUTE.findall(text):
            routes.add(normalize(value))
            for suffix in re.findall(r"\b" + re.escape(name) + r'\s*\+\s*"([^"]*)"', text):
                routes.add(normalize(value + suffix))
        routes.update(normalize(literal) for literal in _LITERAL_MAP.findall(text))
    if include_declarations:
        routes |= _declared_routes(repo_root)
    return routes


def _matches(citation: tuple[str, ...], mapped: tuple[str, ...]) -> bool:
    if len(citation) == len(mapped):
        return all(a == b or a == "{}" or b == "{}" for a, b in zip(citation, mapped))
    if len(citation) < len(mapped):
        # Route family: a literal leading run of a longer mapped route. Wildcard segments must line
        # up exactly so that "/api/strategies/list" cannot pass as a prefix of "/api/strategies/{id}/stop".
        return all(a == b for a, b in zip(citation, mapped))
    return False


def resolves(route: str, mapped: list[tuple[str, ...]]) -> bool:
    citation = _segments(route)
    return any(_matches(citation, candidate) for candidate in mapped)


def _scope_files(repo_root: Path) -> list[Path]:
    files: list[Path] = []
    for scope in SCOPES:
        target = repo_root / scope
        if target.is_file():
            files.append(target)
        elif target.is_dir():
            for path in sorted(target.rglob("*.md")):
                if EXCLUDED_PARTS.intersection(path.relative_to(target).parts):
                    continue
                files.append(path)
    return files


def citations(repo_root: Path) -> list[Finding]:
    found: list[Finding] = []
    for document in _scope_files(repo_root):
        relative = document.relative_to(repo_root).as_posix()
        text = document.read_text(encoding="utf-8", errors="replace")
        for line_number, line in enumerate(text.splitlines(), start=1):
            for match in _CITATION.finditer(line):
                token = match.group(1)
                if _SKIP.search(token):
                    continue
                found.append(Finding(relative, line_number, normalize(token)))
    return found


def scan(repo_root: Path, include_declarations: bool = True) -> tuple[list[Finding], int]:
    """Return (unresolved citations, total citations checked)."""
    mapped = [_segments(route) for route in mapped_routes(repo_root, include_declarations)]
    cited = citations(repo_root)
    unresolved = sorted({finding for finding in cited if not resolves(finding.route, mapped)})
    return unresolved, len(cited)


def load_baseline(repo_root: Path) -> set[str]:
    path = repo_root / BASELINE
    if not path.is_file():
        return set()
    return set(json.loads(path.read_text(encoding="utf-8")).get("intentionalCitations", []))


def write_baseline(repo_root: Path, findings: list[Finding]) -> None:
    payload = {
        "description": (
            "Route citations in canonical docs that intentionally match no mapped route, such as "
            "historical changelog entries or routes mapped through a pattern the resolver cannot "
            "see. Entries are '<document>::<route>'. check-doc-route-citations.py fails on any "
            "other unresolved citation. Regenerate with: "
            "python build/scripts/docs/check-doc-route-citations.py --update-baseline"
        ),
        "intentionalCitations": sorted({finding.key for finding in findings}),
    }
    target = repo_root / BASELINE
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def evaluate(repo_root: Path, include_declarations: bool = True) -> tuple[list[Finding], list[Finding], set[str], int]:
    """Return (new_findings, baselined_findings, baseline_entries_now_resolved, citations_checked)."""
    findings, total = scan(repo_root, include_declarations)
    baseline = load_baseline(repo_root)
    new = [finding for finding in findings if finding.key not in baseline]
    known = [finding for finding in findings if finding.key in baseline]
    resolved = baseline - {finding.key for finding in findings}
    return new, known, resolved, total


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root.")
    parser.add_argument("--summary", action="store_true", help="Print only the summary line.")
    parser.add_argument(
        "--update-baseline",
        action="store_true",
        help="Record every currently unresolved citation as intentional, then exit 0.",
    )
    args = parser.parse_args(argv)

    root = args.root.resolve()
    if not (root / "docs").is_dir() or not (root / "src").is_dir():
        print(f"error: {root} needs both docs/ and src/", file=sys.stderr)
        return 2

    if args.update_baseline:
        findings, _ = scan(root)
        write_baseline(root, findings)
        print(f"Baseline updated: {len({f.key for f in findings})} intentional citation(s) recorded in {BASELINE}")
        return 0

    new, known, resolved, total = evaluate(root)
    if not args.summary:
        for finding in new:
            print(finding.render())
        if resolved:
            print(f"note: {len(resolved)} baselined citation(s) now resolve; --update-baseline drops them")
    status = "FAIL" if new else "OK"
    print(
        f"{status}: {len(new)} unresolved route citation(s) in canonical docs; "
        f"{total} checked, {len(known)} baselined as intentional"
    )
    return 1 if new else 0


if __name__ == "__main__":
    sys.exit(main())
