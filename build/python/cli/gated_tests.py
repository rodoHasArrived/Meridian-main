"""Which environment-gated tests cover a change, which hosted lane runs them, and will they run here.

About a thousand Meridian tests use attributes such as ``[LedgerDatabaseFact]`` that set
``Skip`` when no PostgreSQL is reachable. A focused ``buildctl test`` run on a machine without
Docker or a connection string reports them as skipped and still exits 0, so "the focused tests
passed" can mean "the tests for the changed store never ran". This module makes that visible:

    python build/python/cli/buildctl.py gated-tests                    # inventory and local availability
    python build/python/cli/buildctl.py gated-tests --base origin/main  # gated tests that reference the change
    python build/python/cli/buildctl.py gated-tests --unlaned          # gated tests no hosted lane runs

``recommend-validation`` and ``push-readiness`` use the same analysis, and ``buildctl test``
reports the skips it actually observed in its TRX results.

Everything here reads files only. Gating attributes are found by scanning test projects for
``FactAttribute``/``TheoryAttribute`` subclasses that assign ``Skip``; the variables they consult
come from the string literals in their bodies. "References the change" means a test file names
a type declared in a changed source file (or the changed file itself): a text heuristic, not a
compiled dependency graph. A hosted lane is derived from ``build/scripts/ci/integration_evidence.py``
(the integration-gate suite contract) and the class's ``Category`` traits.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path, PurePosixPath

BUILDCTL = "python3 build/python/cli/buildctl.py"
CONTRACT = "build/scripts/ci/integration_evidence.py"
DISABLE_DOCKER_VARIABLE = "MERIDIAN_DISABLE_DOCKER_TESTS"
# PostgresTestServer.ResolveExternalConnectionString falls back to this shared variable, which
# `buildctl dev-db env` exports.
SHARED_TEST_CONNECTION_VARIABLE = "MERIDIAN_TEST_POSTGRES_CONNECTION_STRING"
SKIP_DIRS = {"bin", "obj", "node_modules", "TestResults", ".git", "artifacts"}
# Hosted lanes that never run gated tests: quality-gate exports MERIDIAN_DISABLE_DOCKER_TESTS=true
# and filters out Category=Integration (.github/workflows/meridian-ci.yml, scripts/ci.sh).
QUALITY_GATE_NOTE = ("Meridian CI / quality-gate sets MERIDIAN_DISABLE_DOCKER_TESTS=true and filters "
                     "Category!=Integration, so it skips or excludes every database-gated test")
MIN_TYPE_NAME = 8  # shorter names (Result, Option) match unrelated files
MAX_FILTER_CLASSES = 12

_ATTRIBUTE_CLASS = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)*(?:public\s+|internal\s+|file\s+)?(?:sealed\s+)?class\s+(\w+)Attribute\s*:\s*"
    r"(?:Xunit\.)?(Fact|Theory)Attribute\b", re.MULTILINE)
_VARIABLE = re.compile(r"\b(MERIDIAN_[A-Z0-9_]{3,})\b")
_DELEGATES = re.compile(r"new\s+(\w+)Attribute\s*\(")
_NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)", re.MULTILINE)
_CLASS = re.compile(r"^\s*(?:public\s+|internal\s+|file\s+)?(?:sealed\s+|static\s+|partial\s+|abstract\s+)*class\s+(\w+)")
_TRAIT = re.compile(r"\[\s*Trait\(\s*\"Category\"\s*,\s*\"([^\"]+)\"\s*\)")
_DECLARATION_CS = re.compile(r"\b(?:class|record|struct|interface|enum)\s+(?:struct\s+|class\s+)?([A-Z]\w+)")
_DECLARATION_FS = re.compile(r"^\s*type\s+(?:private\s+|internal\s+)?([A-Z]\w+)", re.MULTILINE)


@dataclass
class GatingAttribute:
    name: str
    file: str
    kind: str  # database | docker | opt-in | platform | environment
    variables: list[str]
    docker: bool
    windows_only: bool
    disable_checked_first: bool
    file_scoped: bool


@dataclass
class GatedClass:
    file: str
    project: str
    class_name: str
    qualified: str
    attribute: str
    kind: str
    tests: int
    categories: list[str]
    lane: str | None  # integration-gate suite key, or None
    variables: list[str]
    references: list[str] = field(default_factory=list)


def _rel(root: Path, path: Path) -> str:
    return path.relative_to(root).as_posix()


def _test_sources(root: Path):
    base = root / "tests"
    if not base.is_dir():
        return
    for directory, dirnames, filenames in os.walk(base):
        dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIRS)
        for name in sorted(filenames):
            if name.endswith((".cs", ".fs")):
                yield Path(directory) / name


def _read(path: Path) -> str:
    try:
        return path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return ""


def _class_body(text: str, start: int) -> str:
    """Text of a class from its declaration to its matching closing brace (or a bounded window)."""
    opening = text.find("{", start)
    if opening < 0:
        return text[start:start + 4000]
    depth = 0
    for index in range(opening, min(len(text), opening + 20000)):
        if text[index] == "{":
            depth += 1
        elif text[index] == "}":
            depth -= 1
            if depth == 0:
                return text[start:index + 1]
    return text[start:start + 4000]


def collect_gating_attributes(root: Path) -> dict[tuple[str, str], GatingAttribute]:
    """Return {(name, file): attribute}. File-scoped attributes are visible only in their file."""
    found: dict[tuple[str, str], GatingAttribute] = {}
    delegated: dict[tuple[str, str], str] = {}
    for path in _test_sources(root):
        text = _read(path)
        if "Attribute" not in text or "Skip" not in text:
            continue
        for match in _ATTRIBUTE_CLASS.finditer(text):
            body = _class_body(text, match.start())
            if not re.search(r"\bSkip\s*=", body):
                continue
            name, relative = match.group(1), _rel(root, path)
            # Some attributes delegate to a helper in the same file (DirectLendingDatabaseTestEnvironment);
            # read the whole file when the attribute body names no variable and delegates to no attribute.
            if not _VARIABLE.search(body) and not _DELEGATES.search(body):
                body = text
            variables = sorted(set(_VARIABLE.findall(body)) - {DISABLE_DOCKER_VARIABLE})
            if "ResolveExternalConnectionString" in body:
                variables = sorted(set(variables) | {SHARED_TEST_CONNECTION_VARIABLE})
            disable_at = body.find("DisableDockerVariable),")
            if disable_at < 0:
                disable_at = body.find(f'"{DISABLE_DOCKER_VARIABLE}"),')
            resolve_at = body.find("ResolveExternalConnectionString(")
            attribute = GatingAttribute(
                name=name, file=relative, kind="environment", variables=variables,
                docker="Docker" in body or "docker.sock" in body,
                windows_only="IsWindows()" in body,
                disable_checked_first=0 <= disable_at < resolve_at if resolve_at >= 0 else disable_at >= 0,
                file_scoped=bool(re.search(r"\bfile\s+(?:sealed\s+)?class\s+" + re.escape(name) + "Attribute", body)),
            )
            if delegate := _DELEGATES.search(body):
                delegated[(name, relative)] = delegate.group(1)
            found[(name, relative)] = attribute
    for key, target in delegated.items():
        source = next((a for (n, _), a in found.items() if n == target and not a.file_scoped), None)
        if source:
            attribute = found[key]
            attribute.variables = sorted(set(attribute.variables) | set(source.variables))
            attribute.docker |= source.docker
            attribute.disable_checked_first = source.disable_checked_first
    for attribute in found.values():
        if any(v.endswith("CONNECTION_STRING") for v in attribute.variables):
            attribute.kind = "database"
        elif attribute.docker:
            attribute.kind = "docker"
        elif attribute.windows_only or "Dpapi" in attribute.name or "Directory" in attribute.name:
            attribute.kind = "platform"
        elif attribute.variables:
            attribute.kind = "opt-in"
    return found


def load_contract_suites(root: Path) -> dict | None:
    """The integration-gate suites, or None when the contract is missing or unreadable (lanes unknown)."""
    path = root / CONTRACT
    if not path.is_file():
        return None
    spec = importlib.util.spec_from_file_location("meridian_integration_contract", path)
    if spec is None or spec.loader is None:
        return None
    module = importlib.util.module_from_spec(spec)
    previous, sys.dont_write_bytecode = sys.dont_write_bytecode, True  # read-only: no __pycache__ beside the contract
    try:
        spec.loader.exec_module(module)
    except Exception:  # noqa: BLE001 - a broken contract means "lanes unknown"; callers say so
        return None
    finally:
        sys.dont_write_bytecode = previous
    suites = getattr(module, "SUITES", None)
    return suites if isinstance(suites, dict) else None


def filter_selects(expression: str, categories: list[str]) -> bool | None:
    """Evaluate a suite filter made of '&'-joined Category=X / Category!=X clauses; None if unsupported."""
    for clause in expression.split("&"):
        clause = clause.strip().strip("()")
        if match := re.fullmatch(r"Category\s*=\s*(\w+)", clause):
            if match.group(1) not in categories:
                return False
        elif match := re.fullmatch(r"Category\s*!=\s*(\w+)", clause):
            if match.group(1) in categories:
                return False
        else:
            return None
    return True


def _owning_project(root: Path, path: Path) -> str:
    for parent in path.parents:
        if parent == root:
            break
        projects = sorted(list(parent.glob("*.csproj")) + list(parent.glob("*.fsproj")))
        if projects:
            return _rel(root, projects[0])
    return ""


def collect_class_traits(root: Path) -> dict[str, set[str]]:
    """Category traits per namespace-qualified class, merged across partial declarations."""
    traits: dict[str, set[str]] = {}
    for path in _test_sources(root):
        text = _read(path)
        if "Trait(" not in text:
            continue
        match = _NAMESPACE.search(text)
        namespace = match.group(1).rstrip(";") if match else ""
        pending: list[str] = []
        top_indent: int | None = None
        for line in text.splitlines():
            stripped = line.strip()
            pending += _TRAIT.findall(line)
            class_match = _CLASS.match(line)
            indent = len(line) - len(line.lstrip())
            if class_match and (top_indent is None or indent <= top_indent):
                top_indent = indent if top_indent is None else top_indent
                qualified = ".".join(p for p in (namespace, class_match.group(1)) if p)
                traits.setdefault(qualified, set()).update(pending)
            if stripped and not stripped.startswith(("[", "//")):
                pending = []
    return traits


def collect_gated_classes(root: Path, attributes: dict | None = None, suites: dict | None = None,
                          class_traits: dict[str, set[str]] | None = None) -> list[GatedClass]:
    """One entry per (file, class, gating attribute, lane); categories merge class and method traits."""
    attributes = collect_gating_attributes(root) if attributes is None else attributes
    suites = (load_contract_suites(root) or {}) if suites is None else suites
    by_name: dict[str, list[GatingAttribute]] = {}
    for attribute in attributes.values():
        by_name.setdefault(attribute.name, []).append(attribute)
    if not by_name:
        return []
    class_traits = collect_class_traits(root) if class_traits is None else class_traits
    usage = re.compile(r"[\[,]\s*(?:<\s*)?(" + "|".join(sorted(map(re.escape, by_name))) + r")\b")
    groups: dict[tuple, GatedClass] = {}
    for path in _test_sources(root):
        text = _read(path)
        if not usage.search(text):
            continue
        relative = _rel(root, path)
        match = _NAMESPACE.search(text)
        namespace = match.group(1).rstrip(";") if match else ""
        project = _owning_project(root, path)
        current_name, top_indent = "", None
        block_traits: list[str] = []
        block_gate: GatingAttribute | None = None
        for line in text.splitlines():
            stripped = line.strip()
            class_match = _CLASS.match(line)
            indent = len(line) - len(line.lstrip())
            if class_match and (top_indent is None or indent <= top_indent):
                top_indent = indent if top_indent is None else top_indent
                current_name, block_traits, block_gate = class_match.group(1), [], None
                continue
            if stripped.startswith("[") or (stripped.startswith("//") and block_gate is None):
                block_traits += _TRAIT.findall(line)
                for name in usage.findall(line):
                    candidates = by_name[name]
                    block_gate = next((a for a in candidates if a.file == relative), None) or \
                        next((a for a in candidates if not a.file_scoped), candidates[0])
                continue
            if not stripped or stripped.startswith("//"):
                continue
            if block_gate is not None:
                qualified = ".".join(p for p in (namespace, current_name) if p)
                categories = sorted(class_traits.get(qualified, set()) | set(block_traits))
                lane = next((key for key, suite in suites.items()
                             if suite.get("project") == project
                             and filter_selects(suite.get("filter", ""), categories)), None)
                key = (relative, qualified, block_gate.name, lane)
                if key not in groups:
                    groups[key] = GatedClass(
                        file=relative, project=project, class_name=current_name, qualified=qualified,
                        attribute=block_gate.name, kind=block_gate.kind, tests=0, categories=categories,
                        lane=lane, variables=block_gate.variables)
                groups[key].tests += 1
            block_traits, block_gate = [], None
    return list(groups.values())


def declared_types(root: Path, relative: str) -> set[str]:
    path = root / relative
    if not path.is_file() or path.suffix not in {".cs", ".fs"}:
        return set()
    text = _read(path)
    pattern = _DECLARATION_FS if path.suffix == ".fs" else _DECLARATION_CS
    return {name for name in pattern.findall(text) if len(name) >= MIN_TYPE_NAME}


def availability(environ: dict[str, str] | None = None, docker: bool | None = None) -> dict:
    environ = dict(os.environ) if environ is None else environ
    if docker is None:
        docker = docker_reachable()
    return {"docker": docker,
            "disableDocker": environ.get(DISABLE_DOCKER_VARIABLE, "").strip().lower() == "true",
            "setVariables": sorted(name for name in environ if name.startswith("MERIDIAN_") and environ[name].strip())}


def docker_reachable() -> bool:
    if shutil.which("docker") is None:
        return False
    try:
        return subprocess.run(["docker", "info", "--format", "{{.ServerVersion}}"], capture_output=True,
                              timeout=8, check=False).returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


def runs_here(kind: str, variables: list[str], attribute: GatingAttribute | None, local: dict) -> bool:
    """Best-effort prediction of whether the gating attribute leaves Skip unset on this machine."""
    variable_set = any(v in local["setVariables"] for v in variables if v.endswith("CONNECTION_STRING"))
    if kind == "database":
        if variable_set and not (attribute and attribute.disable_checked_first and local["disableDocker"]):
            return True
        return local["docker"] and not local["disableDocker"]
    if kind == "docker":
        return local["docker"] and not local["disableDocker"]
    if kind == "opt-in":
        return bool(variables) and variables[0] in local["setVariables"]
    return False  # platform gates are judged by the test process itself


def _filter(classes: list[dict]) -> str:
    names = sorted({c["qualified"] for c in classes if c["qualified"]})
    return "|".join(f"FullyQualifiedName~{name}" for name in names[:MAX_FILTER_CLASSES])


def gated_coverage(root: Path, changed_paths: list[str], classes: list[GatedClass] | None = None) -> dict:
    """Gated test classes that reference the change, grouped by the lane that runs them."""
    root = root.resolve()
    classes = collect_gated_classes(root) if classes is None else classes
    changed = sorted({p.replace("\\", "/") for p in changed_paths})
    types: dict[str, str] = {}
    stems: dict[str, str] = {}
    for path in changed:
        if path.startswith("tests/"):
            continue
        for name in declared_types(root, path):
            types.setdefault(name, path)
        stem = PurePosixPath(path).stem
        if path.startswith("src/") and PurePosixPath(path).suffix in {".sql", ".json"} and len(stem) >= MIN_TYPE_NAME:
            stems.setdefault(PurePosixPath(path).name, path)
    needles = {**types, **stems}
    pattern = re.compile(r"(?<![\w.])(" + "|".join(sorted(map(re.escape, needles), key=len, reverse=True)) + r")(?!\w)") \
        if needles else None
    texts: dict[str, str] = {}
    matched: list[GatedClass] = []
    for item in classes:
        hits: set[str] = set()
        if item.file in changed:
            hits.add(item.file)
        if pattern is not None:
            text = texts.setdefault(item.file, _read(root / item.file))
            hits |= {needles[m] for m in pattern.findall(text)}
        if hits:
            matched.append(GatedClass(**{**asdict(item), "references": sorted(hits)}))
    merged: dict[tuple, dict] = {}
    for item in matched:
        key = (item.qualified, item.attribute, item.lane)
        entry = merged.setdefault(key, {
            "qualified": item.qualified, "project": item.project, "attribute": item.attribute, "kind": item.kind,
            "lane": item.lane, "categories": item.categories, "variables": item.variables,
            "tests": 0, "files": [], "references": []})
        entry["tests"] += item.tests
        entry["files"] = sorted(set(entry["files"]) | {item.file})
        entry["references"] = sorted(set(entry["references"]) | set(item.references))
    grouped = sorted(merged.values(), key=lambda e: (e["lane"] or "~", e["qualified"]))
    rehearsals = []
    for lane in sorted({c["lane"] for c in grouped if c["lane"]}):
        group = [c for c in grouped if c["lane"] == lane]
        expression = _filter(group)
        project = group[0]["project"]
        rehearsals.append({
            "suite": lane, "project": project, "classes": sorted({c["qualified"] for c in group}),
            "tests": sum(c["tests"] for c in group),
            "argv": ["python3", "build/python/cli/buildctl.py", "integration-env", "run", "--suite", lane,
                     "--filter", expression],
            # Same classes through `buildctl test` once `buildctl dev-db env` (or a loopback
            # connection string) is exported in this shell.
            "localArgv": ["python3", "build/python/cli/buildctl.py", "test", "--project", project,
                          "--filter", expression],
            "truncated": len({c["qualified"] for c in group}) > MAX_FILTER_CLASSES,
        })
    contract_known = load_contract_suites(root) is not None
    unlaned = [c for c in grouped if contract_known and not c["lane"] and c["kind"] in {"database", "docker"}]
    warnings = []
    if grouped and not contract_known:
        warnings.append(f"{CONTRACT} could not be read, so which hosted lane runs these gated tests is unknown.")
    if grouped:
        variables = sorted({v for c in grouped for v in c["variables"] if v.endswith("CONNECTION_STRING")})
        warnings.append(
            f"{sum(c['tests'] for c in grouped)} environment-gated test(s) in {len(grouped)} class(es) "
            "reference this change and are skipped by a focused run unless Docker is reachable or one of "
            f"{', '.join(variables) or 'their gate variables'} is set; a pass with skips is not proof for them.")
    for item in unlaned:
        warnings.append(
            f"{item['qualified']} ({item['tests']} {item['attribute']} test(s)) references this change but no hosted lane "
            f"runs it: its categories {item['categories'] or ['(none)']} fall outside the integration-gate suite filters, "
            f"and {QUALITY_GATE_NOTE}. Run it locally with a database, or add [Trait(\"Category\", \"Integration\")].")
    return {
        "schemaVersion": 1,
        "changedPaths": changed,
        "classes": grouped,
        "rehearsals": rehearsals,
        "unlaned": [c["qualified"] for c in unlaned],
        "warnings": warnings,
        "sources": sorted({c.file for c in matched}),
        "policy": ("Text-reference heuristic: a gated test that reaches the change only through another type is not listed. "
                   "Meridian CI / integration-gate remains the authoritative run of these suites."),
    }


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------

def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "gated-tests",
        help="Show environment-gated tests (database, Docker, opt-in) that cover a change and where they run")
    parser.add_argument("--base", help="Analyse committed changes since the merge base with REF plus local changes")
    parser.add_argument("--changed-file", action="append", default=[], help="Analyse this path (repeatable)")
    parser.add_argument("--unlaned", action="store_true",
                        help="List every database/Docker-gated class that no hosted lane runs")
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--no-docker-probe", action="store_true", help="Do not run `docker info` to judge local availability")


def _local(args) -> dict:
    return availability(docker=False if args.no_docker_probe else None)


def cmd_gated_tests(args: argparse.Namespace, repo_root: Path) -> int:
    root = repo_root.resolve()
    attributes = collect_gating_attributes(root)
    classes = collect_gated_classes(root, attributes)
    by_name = {a.name: a for a in attributes.values() if not a.file_scoped}
    if args.changed_file or args.base:
        from validation_plan import collect_changed_paths, normalize_path
        try:
            paths = [normalize_path(root, p) for p in args.changed_file]
            if args.base:
                paths += collect_changed_paths(root, args.base)
        except ValueError as exc:
            print(f"gated-tests: {exc}", file=sys.stderr)
            return 2
        report = gated_coverage(root, paths, classes)
        local = _local(args)
        for item in report["classes"]:
            item["runsHere"] = runs_here(item["kind"], item["variables"], by_name.get(item["attribute"]), local)
        report["local"] = local
        if args.json:
            print(json.dumps(report, indent=2))
            return 0
        if not report["classes"]:
            print(f"No environment-gated test references the {len(report['changedPaths'])} changed path(s). "
                  "Ordinary focused tests apply; see `buildctl recommend-validation`.")
            return 0
        print("Environment-gated tests that reference this change:")
        for item in report["classes"]:
            state = "runs here" if item["runsHere"] else "SKIPS here"
            lane = f"integration-gate suite {item['lane']}" if item["lane"] else "NO hosted lane"
            files = f"{len(item['files'])} files" if len(item["files"]) > 1 else item["files"][0]
            print(f"  {item['qualified']}  [{item['tests']} x {item['attribute']}; {state}; {lane}]  {files}")
        for rehearsal in report["rehearsals"]:
            print(f"\nRun them ({rehearsal['tests']}+ test(s); filters select whole classes):")
            print(f"  against a disposable PostgreSQL container, as integration-gate does:\n    {shlex.join(rehearsal['argv'])}")
            print("  or after `buildctl dev-db up` and `eval \"$(python3 build/python/cli/buildctl.py dev-db env)\"`:\n"
                  f"    {shlex.join(rehearsal['localArgv'])}")
            if rehearsal["truncated"]:
                print(f"  (filter lists the first {MAX_FILTER_CLASSES} classes; run the whole suite to cover the rest)")
        for warning in report["warnings"]:
            print(f"warning: {warning}")
        print(f"\n{report['policy']}")
        return 0

    local = _local(args)
    if args.unlaned:
        if load_contract_suites(root) is None:
            print(f"gated-tests: {CONTRACT} is missing or unreadable; hosted lanes are unknown.", file=sys.stderr)
            return 2
        selected = [c for c in classes if not c.lane and c.kind in {"database", "docker"}]
        if args.json:
            print(json.dumps([asdict(c) for c in selected], indent=2))
            return 0
        for item in selected:
            print(f"{item.qualified}  [{item.tests} x {item.attribute}; categories {item.categories or ['(none)']}]  {item.file}")
        print(f"\n{len(selected)} database/Docker-gated class(es), {sum(c.tests for c in selected)} test(s), run in no hosted lane. "
              f"{QUALITY_GATE_NOTE}; integration-gate runs only the suites in {CONTRACT}.")
        return 0

    summary = []
    for attribute in sorted(attributes.values(), key=lambda a: (a.kind, a.name, a.file)):
        users = [c for c in classes if c.attribute == attribute.name and
                 (not attribute.file_scoped or c.file == attribute.file)]
        if attribute.file_scoped and not users:
            continue
        summary.append({**asdict(attribute), "tests": sum(c.tests for c in users), "classes": len({c.qualified for c in users}),
                        "laned": sum(c.tests for c in users if c.lane),
                        "runsHere": runs_here(attribute.kind, attribute.variables, attribute, local)})
    if args.json:
        print(json.dumps({"local": local, "attributes": summary}, indent=2))
        return 0
    print(f"Local: Docker {'reachable' if local['docker'] else 'not reachable'}"
          f"{'; MERIDIAN_DISABLE_DOCKER_TESTS=true' if local['disableDocker'] else ''}; "
          f"{len(local['setVariables'])} MERIDIAN_* variable(s) set (values not shown)\n")
    print(f"{'attribute':<34} {'kind':<9} {'tests':>5} {'in CI lane':>10}  here")
    for row in summary:
        print(f"{row['name']:<34} {row['kind']:<9} {row['tests']:>5} {row['laned']:>10}  {'runs' if row['runsHere'] else 'SKIPS'}")
        if row["variables"] and not row["runsHere"]:
            print(f"{'':<34} set one of: {', '.join(row['variables'])}" + ("  (or start Docker)" if row["docker"] else ""))
    total = sum(r["tests"] for r in summary)
    unlaned = sum(r["tests"] - r["laned"] for r in summary if r["kind"] in {"database", "docker"})
    print(f"\n{total} gated test(s). {unlaned} database/Docker-gated test(s) run in no hosted lane (`--unlaned` lists them).")
    print("Database-gated tests run here after `buildctl dev-db up` and `eval \"$(buildctl dev-db env)\"`, or via "
          "`buildctl integration-env run`.")
    return 0


# ---------------------------------------------------------------------------
# Observed skips (used by `buildctl test`)
# ---------------------------------------------------------------------------

SUMMARY_TRX = "buildctl-summary.trx"
MAX_REASON = 160
MAX_REASON_GROUPS = 6


def _tag(element_tag: str) -> str:
    return element_tag.rsplit("}", 1)[-1]


def _skip_reason(result) -> str:
    """xUnit's VSTest adapter puts the Skip text in Output/ErrorInfo/Message, or StdOut."""
    texts = []
    for element in result.iter():
        if _tag(element.tag) in ("Message", "StdOut") and (element.text or "").strip():
            texts.append(element.text.strip())
    reason = texts[0] if texts else "(no reason recorded)"
    reason = " ".join(reason.split())
    # Keep the first sentence, which names the gate; later sentences are remedies.
    first = re.split(r"(?<=[.!?])\s", reason, maxsplit=1)[0]
    return first[:MAX_REASON]


def summarize_trx(results_directory: Path) -> dict | None:
    """Totals and skipped tests grouped by reason across every TRX file in a results directory."""
    import xml.etree.ElementTree as ET
    files = sorted(Path(results_directory).rglob("*.trx"))
    if not files:
        return None
    counts = {"total": 0, "passed": 0, "failed": 0, "skipped": 0, "other": 0}
    reasons: dict[str, dict] = {}
    for file in files:
        try:
            tree = ET.parse(file)
        except (ET.ParseError, OSError):
            continue
        for result in tree.getroot().iter():
            if _tag(result.tag) != "UnitTestResult":
                continue
            counts["total"] += 1
            outcome = result.get("outcome", "").lower()
            key = {"passed": "passed", "failed": "failed", "notexecuted": "skipped", "skipped": "skipped"}.get(outcome, "other")
            counts[key] += 1
            if key == "skipped":
                reason = _skip_reason(result)
                group = reasons.setdefault(reason, {"reason": reason, "count": 0, "example": result.get("testName", "")})
                group["count"] += 1
    groups = sorted(reasons.values(), key=lambda g: (-g["count"], g["reason"]))
    database = sum(g["count"] for g in groups if re.search(r"postgres|docker|database", g["reason"], re.IGNORECASE))
    return {**counts, "databaseGatedSkipped": database, "skipReasons": groups[:MAX_REASON_GROUPS],
            "otherSkipReasons": max(0, len(groups) - MAX_REASON_GROUPS), "trxFiles": len(files)}


def render_trx_summary(summary: dict) -> list[str]:
    lines = [f"Test results: {summary['passed']} passed, {summary['failed']} failed, {summary['skipped']} skipped "
             f"(of {summary['total']})"]
    for group in summary["skipReasons"]:
        lines.append(f"  skipped {group['count']:>4}: {group['reason']}  (e.g. {group['example'][:100]})")
    if summary["otherSkipReasons"]:
        lines.append(f"  ... {summary['otherSkipReasons']} more skip reason(s) in the TRX")
    if summary["databaseGatedSkipped"]:
        lines.append(
            f"  {summary['databaseGatedSkipped']} database-gated test(s) did not run, so this pass is not evidence for them. "
            "Run them with a local database (`buildctl dev-db up`, then `eval \"$(python3 build/python/cli/buildctl.py dev-db env)\"` "
            "and rerun), or see `buildctl gated-tests --base origin/main`.")
    return lines
