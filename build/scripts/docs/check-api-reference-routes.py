#!/usr/bin/env python3
"""Fail when a route that docs/reference/api-reference.md documented is no longer documented.

``api-reference.md`` mixes hand-written sections with generated blocks, and several pull requests
edit it at once. A merge that keeps one side of a conflict can silently drop another change's
hand-written section: in December 2026 the statement tolerance profile, portfolio classification
and journal file import sections disappeared this way while every documentation check stayed green.
Those routes are mapped through ``UiApiRoutes`` constants, which the literal-route scans used by the
coverage report and the HTTP declaration reference do not resolve.

This check is a ratchet, not a coverage gate:

* It resolves every ``Map{Get,Post,Put,Delete,Patch}(UiApiRoutes.Name, ...)`` call and every
  literal ``Map*("/api/...")`` call under ``src/``.
* ``api-reference-route-baseline.json`` records the routes the reference documented when the
  baseline was last updated.
* A baselined route that is still mapped in source but no longer named in the reference is a
  finding. New undocumented routes and routes removed from source are reported, not failed.

After documenting new routes, run with ``--update-baseline`` so they are protected too. A route
counts as documented when its path, with ``{name:constraint}`` reduced to ``{name}``, appears in
the reference on a route boundary. Routes mapped relative to a ``MapGroup`` with a literal child
path are not resolved here.

Exit codes: 0 clean, 1 findings, 2 usage error.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]

REFERENCE = "docs/reference/api-reference.md"
ROUTES_FILE = "src/Meridian.Contracts/Api/UiApiRoutes.cs"
BASELINE = "build/scripts/docs/api-reference-route-baseline.json"

_CONSTANT = re.compile(r'const\s+string\s+(\w+)\s*=\s*"([^"]+)"')
_MAP_CONSTANT = re.compile(r"\.Map(?:Get|Post|Put|Delete|Patch)\(\s*UiApiRoutes\.(\w+)")
_MAP_LITERAL = re.compile(r'\.Map(?:Get|Post|Put|Delete|Patch)\(\s*"(/api/[^"]*)"')
_CONSTRAINT = re.compile(r"\{(\w+)(?::[^}]*)?\??\}")


def normalize(route: str) -> str:
    return _CONSTRAINT.sub(r"{\1}", route.strip()).rstrip("/") or "/"


def _skip(path: Path, root: Path) -> bool:
    return any(part in {"bin", "obj", "node_modules"} for part in path.relative_to(root).parts)
_ROUTE_CHARACTER = re.compile(r"[\w/{}-]")


def mapped_routes(repo_root: Path) -> set[str]:
    routes_file = repo_root / ROUTES_FILE
    constants = (
        dict(_CONSTANT.findall(routes_file.read_text(encoding="utf-8", errors="replace")))
        if routes_file.is_file()
        else {}
    )
    routes: set[str] = set()
    src = repo_root / "src"
    for path in src.rglob("*.cs"):
        if _skip(path, repo_root):
            continue
        text = path.read_text(encoding="utf-8", errors="replace")
        if ".Map" not in text:
            continue
        for name in _MAP_CONSTANT.findall(text):
            value = constants.get(name)
            if value and value.startswith("/"):
                routes.add(normalize(value))
        for literal in _MAP_LITERAL.findall(text):
            routes.add(normalize(literal))
    return routes


def documented(route: str, reference_text: str) -> bool:
    """Whether the reference names this route on its own, not as part of a longer route."""
    # str.find first: a pattern that starts with a lookbehind is tried at every character instead.
    start = reference_text.find(route)
    while start >= 0:
        end = start + len(route)
        if not (_ROUTE_CHARACTER.match(reference_text[start - 1:start]) or _ROUTE_CHARACTER.match(reference_text[end:end + 1])):
            return True
        start = reference_text.find(route, start + 1)
    return False


def reference_text(repo_root: Path) -> str:
    path = repo_root / REFERENCE
    if not path.is_file():
        return ""
    return _CONSTRAINT.sub(r"{\1}", path.read_text(encoding="utf-8", errors="replace"))


def load_baseline(repo_root: Path) -> set[str]:
    path = repo_root / BASELINE
    if not path.is_file():
        return set()
    return set(json.loads(path.read_text(encoding="utf-8")).get("documentedRoutes", []))


def write_baseline(repo_root: Path, routes: set[str]) -> None:
    payload = {
        "description": (
            "Routes docs/reference/api-reference.md documented when this baseline was last updated. "
            "check-api-reference-routes.py fails if one of them is still mapped but no longer documented. "
            "Regenerate with: python build/scripts/docs/check-api-reference-routes.py --update-baseline"
        ),
        "documentedRoutes": sorted(routes),
    }
    target = repo_root / BASELINE
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def evaluate(repo_root: Path) -> tuple[list[str], set[str], set[str], set[str]]:
    """Return (lost, documented_now, undocumented_now, baseline_not_mapped)."""
    mapped = mapped_routes(repo_root)
    text = reference_text(repo_root)
    documented_now = {route for route in mapped if documented(route, text)}
    undocumented_now = mapped - documented_now
    baseline = load_baseline(repo_root)
    lost = sorted(route for route in baseline if route in mapped and route not in documented_now)
    return lost, documented_now, undocumented_now, baseline - mapped


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=REPO_ROOT, help="Repository root.")
    parser.add_argument("--summary", action="store_true", help="Print only the summary line.")
    parser.add_argument(
        "--update-baseline",
        action="store_true",
        help="Record the routes the reference documents now, then exit 0.",
    )
    args = parser.parse_args(argv)

    root = args.root.resolve()
    if not (root / "src").is_dir():
        print(f"error: {root / 'src'} does not exist", file=sys.stderr)
        return 2

    lost, documented_now, undocumented_now, unmapped = evaluate(root)
    if args.update_baseline:
        write_baseline(root, documented_now)
        print(f"Baseline updated: {len(documented_now)} documented route(s) recorded in {BASELINE}")
        return 0

    if not args.summary:
        for route in lost:
            print(
                f"{REFERENCE}: `{route}` was documented and is still mapped in src/, "
                "but the reference no longer names it (restore the section, or update the "
                "baseline if the removal is intended)"
            )
        if unmapped:
            print(f"note: {len(unmapped)} baselined route(s) are no longer mapped; --update-baseline drops them")
    status = "FAIL" if lost else "OK"
    print(
        f"{status}: {len(lost)} previously documented route(s) missing from {REFERENCE}; "
        f"{len(documented_now)} documented, {len(undocumented_now)} mapped but undocumented"
    )
    return 1 if lost else 0


if __name__ == "__main__":
    sys.exit(main())
