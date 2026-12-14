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

A citation that names its HTTP method is also checked against the methods mapped for that path.
Two forms are read: an inline ``POST /api/...`` (backticks optional) and a Markdown table row whose
only method cell (``GET``, or a list such as ``GET, POST``) sits beside exactly one route. The
method is compared only where the resolver knows every mapping of the cited path: declarations from
``render-endpoint-reference.py``, ``Map<Verb>(UiApiRoutes.X ...)`` calls and literal ``Map<Verb>``
routes. A path that is also reached through a constant used outside a ``Map<Verb>`` call, a local
route constant, or a non-verb mapping helper such as ``MapContractualCashFlowRuns("/x", ...)`` has
an unknown method set and is not method-checked. A citation's literal segment may match a mapped
``{parameter}``, but a cited ``{parameter}`` matches only a mapped parameter, so a method on one
path cannot vouch for a sibling path.

This check is a ratchet. ``doc-route-citation-baseline.json`` records citations that are
intentionally unresolved, such as historical changelog entries or routes mapped through a pattern
the resolver cannot see. A new unresolved citation fails. Baselined citations that now resolve are
reported so the baseline can shrink. A resolving citation says only that some mapping matches; it
does not prove the permission or behavior the document describes, and a method check proves only
that a mapping with that method exists.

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

_ROUTE_TOKEN = r"(/api/[A-Za-z0-9_\-/{}.:*<>…]*(?:[A-Za-z0-9_}*>…]|\.\.\.))"
_CITATION = re.compile(r"(?<![\w/.\-])" + _ROUTE_TOKEN)
_SKIP = re.compile(r"[*<>]|\.\.\.|…")
_CONSTRAINT = re.compile(r"\{(\w+)(?::[^}]*)?\??\}")
_CONSTANT = re.compile(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"')
_LOCAL_ROUTE = re.compile(r'const\s+string\s+(\w+)\s*=\s*"(/api/[^"]*)"')
_ROUTE_REFERENCE = re.compile(r'UiApiRoutes\.(\w+)(?:\s*\+\s*"([^"]*)")?')
_LITERAL_MAP = re.compile(r'\.Map(?:Get|Post|Put|Delete|Patch|Methods)\(\s*"(/api/[^"]*)"')
_VERB_ROUTE_REFERENCE = re.compile(
    r'(\.Map(Get|Post|Put|Delete|Patch)\(\s*)?UiApiRoutes\.(\w+)(?:\s*\+\s*"([^"]*)")?'
)
_VERB_LITERAL_MAP = re.compile(r'\.Map(Get|Post|Put|Delete|Patch)\(\s*"(/api/[^"]*)"')
_HELPER_MAP = re.compile(r'\.Map(?!(?:Get|Post|Put|Delete|Patch|Methods|Group)\b)\w+\(\s*"(/[^"]*)"')
_INLINE_METHOD = re.compile(
    r"(?<![\w-])(GET|POST|PUT|PATCH|DELETE)`?\s+`?" + _ROUTE_TOKEN
)
_METHOD_CELL = re.compile(
    r"^`?(?:GET|POST|PUT|PATCH|DELETE)`?(?:\s*[,/·]\s*`?(?:GET|POST|PUT|PATCH|DELETE)`?)*$"
)
UNKNOWN_METHOD = "*"


@dataclass(frozen=True, order=True)
class MethodFinding:
    document: str
    line: int
    method: str
    route: str
    mapped_methods: tuple[str, ...]

    @property
    def key(self) -> str:
        return f"{self.document}::{self.method} {self.route}"

    def render(self) -> str:
        mapped = ", ".join(self.mapped_methods) or "none"
        return (
            f"{self.document}:{self.line}: `{self.method} {self.route}` names a method that src/ does not "
            f"map for this path (mapped: {mapped}); fix the method, or update the baseline if the "
            "resolver cannot see the mapping"
        )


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


def _declarations(repo_root: Path) -> list:
    script = HERE / "render-endpoint-reference.py"
    spec = importlib.util.spec_from_file_location("doc_route_citations_endpoint_methods", script)
    if spec is None or spec.loader is None:
        return []
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return list(module.collect(repo_root))


def method_index(
    repo_root: Path, include_declarations: bool = True
) -> tuple[dict[tuple[str, ...], set[str]], set[tuple[str, ...]]]:
    """Return (path segments -> mapped methods, helper route suffixes with unknown methods).

    ``UNKNOWN_METHOD`` in a method set means at least one mapping of that path was found without a
    resolvable verb, so citations of the path are not method-checked.
    """
    index: dict[tuple[str, ...], set[str]] = {}

    def add(route: str, method: str) -> None:
        index.setdefault(_segments(normalize(route)), set()).add(method)

    if include_declarations:
        for declaration in _declarations(repo_root):
            add(declaration.route, declaration.method.upper())
            for mounted in declaration.mounted_routes:
                add(mounted, declaration.method.upper())

    routes_file = repo_root / ROUTES_FILE
    constants = (
        dict(_CONSTANT.findall(routes_file.read_text(encoding="utf-8", errors="replace")))
        if routes_file.is_file()
        else {}
    )
    helper_suffixes: set[tuple[str, ...]] = set()
    for path in sorted((repo_root / "src").rglob("*.cs")):
        if _skip_source(path, repo_root) or path.name == Path(ROUTES_FILE).name:
            continue
        text = path.read_text(encoding="utf-8", errors="replace")
        if ".Map" not in text:
            continue
        for _, verb, name, suffix in _VERB_ROUTE_REFERENCE.findall(text):
            if name in constants:
                add(constants[name] + suffix, verb.upper() if verb else UNKNOWN_METHOD)
        for verb, literal in _VERB_LITERAL_MAP.findall(text):
            add(literal, verb.upper())
        for _, value in _LOCAL_ROUTE.findall(text):
            add(value, UNKNOWN_METHOD)
        helper_suffixes.update(_segments(normalize(route)) for route in _HELPER_MAP.findall(text))
    return index, helper_suffixes


def _method_candidate(citation: tuple[str, ...], mapped: tuple[str, ...]) -> bool:
    """A cited literal may fill a mapped parameter; a cited parameter matches only a parameter."""
    return len(citation) == len(mapped) and all(
        a == b or (b == "{}" and a != "{}") for a, b in zip(citation, mapped)
    )


def method_citations(repo_root: Path) -> list[tuple[str, int, str, str]]:
    """Return (document, line, METHOD, route) for every method-qualified citation in scope."""
    found: list[tuple[str, int, str, str]] = []
    for document in _scope_files(repo_root):
        relative = document.relative_to(repo_root).as_posix()
        text = document.read_text(encoding="utf-8", errors="replace")
        for line_number, line in enumerate(text.splitlines(), start=1):
            for method, token in _INLINE_METHOD.findall(line):
                if not _SKIP.search(token):
                    found.append((relative, line_number, method, normalize(token)))
            if not line.lstrip().startswith("|"):
                continue
            cells = [cell.strip() for cell in line.strip().strip("|").split("|")]
            method_cells = [cell for cell in cells if _METHOD_CELL.match(cell)]
            routes = {normalize(token) for token in _CITATION.findall(line) if not _SKIP.search(token)}
            if len(method_cells) != 1 or len(routes) != 1:
                continue
            route = routes.pop()
            for method in sorted(set(re.findall(r"GET|POST|PUT|PATCH|DELETE", method_cells[0]))):
                found.append((relative, line_number, method, route))
    return sorted(set(found))


def scan_methods(repo_root: Path, include_declarations: bool = True) -> tuple[list[MethodFinding], int]:
    """Return (method mismatches, method-qualified citations whose path the index fully knows)."""
    index, helper_suffixes = method_index(repo_root, include_declarations)
    findings: list[MethodFinding] = []
    checked = 0
    for document, line, method, route in method_citations(repo_root):
        citation = _segments(route)
        if any(len(suffix) <= len(citation) and citation[-len(suffix):] == suffix for suffix in helper_suffixes):
            continue
        mapped: set[str] = set()
        for segments, methods in index.items():
            if _method_candidate(citation, segments):
                mapped |= methods
        if not mapped or UNKNOWN_METHOD in mapped:
            continue
        checked += 1
        if method not in mapped:
            findings.append(MethodFinding(document, line, method, route, tuple(sorted(mapped))))
    return sorted(set(findings)), checked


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


def load_baseline(repo_root: Path, key: str = "intentionalCitations") -> set[str]:
    path = repo_root / BASELINE
    if not path.is_file():
        return set()
    return set(json.loads(path.read_text(encoding="utf-8")).get(key, []))


def write_baseline(
    repo_root: Path, findings: list[Finding], method_findings: list[MethodFinding] | None = None
) -> None:
    payload = {
        "description": (
            "Route citations in canonical docs that intentionally match no mapped route, such as "
            "historical changelog entries or routes mapped through a pattern the resolver cannot "
            "see. Entries are '<document>::<route>'. check-doc-route-citations.py fails on any "
            "other unresolved citation. Regenerate with: "
            "python build/scripts/docs/check-doc-route-citations.py --update-baseline"
        ),
        "intentionalCitations": sorted({finding.key for finding in findings}),
        "intentionalMethodCitations": sorted({finding.key for finding in method_findings or []}),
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


def evaluate_methods(
    repo_root: Path, include_declarations: bool = True
) -> tuple[list[MethodFinding], list[MethodFinding], set[str], int]:
    """Return (new_mismatches, baselined_mismatches, baseline_entries_now_resolved, methods_checked)."""
    findings, checked = scan_methods(repo_root, include_declarations)
    baseline = load_baseline(repo_root, "intentionalMethodCitations")
    new = [finding for finding in findings if finding.key not in baseline]
    known = [finding for finding in findings if finding.key in baseline]
    resolved = baseline - {finding.key for finding in findings}
    return new, known, resolved, checked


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
        method_findings, _ = scan_methods(root)
        write_baseline(root, findings, method_findings)
        print(
            f"Baseline updated: {len({f.key for f in findings})} intentional citation(s) and "
            f"{len({f.key for f in method_findings})} method citation(s) recorded in {BASELINE}"
        )
        return 0

    new, known, resolved, total = evaluate(root)
    new_methods, known_methods, resolved_methods, methods_checked = evaluate_methods(root)
    if not args.summary:
        for finding in new:
            print(finding.render())
        for finding in new_methods:
            print(finding.render())
        if resolved or resolved_methods:
            print(
                f"note: {len(resolved) + len(resolved_methods)} baselined citation(s) now resolve; "
                "--update-baseline drops them"
            )
    failed = bool(new or new_methods)
    status = "FAIL" if failed else "OK"
    print(
        f"{status}: {len(new)} unresolved route citation(s) in canonical docs; "
        f"{total} checked, {len(known)} baselined as intentional; "
        f"{len(new_methods)} method mismatch(es) in {methods_checked} method-qualified citation(s), "
        f"{len(known_methods)} baselined"
    )
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
