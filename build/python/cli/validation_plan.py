"""Read-only focused validation recommendations; required integration checks remain mandatory.

Mappings are conservative suggestions grounded in the task-to-proof matrix, existing
package scripts, exact Python test names and a transitive ProjectReference graph.
MSBuild is not evaluated: dynamic references produce explicit coverage warnings.
"""
from __future__ import annotations

import hashlib
import importlib.util
import json
import os
from pathlib import Path, PurePosixPath
import re
import shlex
import subprocess
import xml.etree.ElementTree as ET

MATRIX = "docs/ai/codex/quickstart.md"
REGISTRY = "docs/source/data/source-modules.yml"
BROWSER = "src/Meridian.Ui/dashboard"
SHARED = ("src/Meridian.Contracts", "src/Meridian.Ui.Shared", "src/Meridian.Ui.Services")
IGNORED_PARTS = {"obj", "bin", "node_modules", ".git", "artifacts"}
GATED_SUFFIXES = {".cs", ".fs", ".sql"}


def _gated_tests_module():
    """Load gated_tests.py beside this file; task_context.py imports this module by path."""
    import sys
    name = "meridian_validation_gated_tests"
    if name in sys.modules:
        return sys.modules[name]
    path = Path(__file__).resolve().with_name("gated_tests.py")
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module  # dataclasses resolve annotations through sys.modules
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(name, None)
        raise
    return module


def _first_ring_module():
    """Load first_ring.py beside this file (fast filtered feedback; never replaces the checks)."""
    import sys
    name = "meridian_validation_first_ring"
    if name in sys.modules:
        return sys.modules[name]
    path = Path(__file__).resolve().with_name("first_ring.py")
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(name, None)
        raise
    return module


def normalize_path(root: Path, value: str) -> str:
    text = value.replace("\\", "/")
    path = PurePosixPath(text)
    if not text or path.is_absolute() or ".." in path.parts or ":" in text or text.startswith("-"):
        raise ValueError(f"expected a repository-relative path without traversal: {value}")
    result = path.as_posix()
    if result == "." or not (root / result).resolve().is_relative_to(root.resolve()):
        raise ValueError(f"path escapes repository: {value}")
    return result


def collect_changed_paths(root: Path, base: str | None = None) -> list[str]:
    """Read local changes and optionally committed changes since a merge base.

    Disabling rename detection deliberately retains both the old and new paths so
    a cross-subsystem move selects proof for both consumers. NUL records preserve
    spaces and newlines in filenames. No validation commands are executed here.
    """
    paths = set()
    commands = []
    if base is not None:
        proc = subprocess.run(["git", "merge-base", "--", "HEAD", base], cwd=root, capture_output=True)
        if proc.returncode:
            raise ValueError(f"cannot resolve base {base!r}: {proc.stderr.decode(errors='replace').strip()}")
        ancestor = proc.stdout.decode("ascii").strip()
        commands.append(("diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "-z", ancestor, "HEAD", "--"))
    commands.extend((
        ("diff", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "-z"),
        ("diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-renames", "--name-only", "-z"),
        ("ls-files", "--others", "--exclude-standard", "-z"),
    ))
    for args in commands:
        proc = subprocess.run(["git", *args], cwd=root, capture_output=True)
        if proc.returncode:
            raise ValueError(f"git {' '.join(args)} failed: {proc.stderr.decode(errors='replace').strip()}")
        paths.update(normalize_path(root, p.decode("utf-8")) for p in proc.stdout.split(b"\0") if p)
    return sorted(paths)


def project_files(root: Path, tree: str) -> list[Path]:
    """Prune directories whose projects the graph has always excluded."""
    found = []
    for directory, children, files in os.walk(root / tree, followlinks=False):
        children[:] = sorted(child for child in children if child not in IGNORED_PARTS)
        found.extend(Path(directory) / name for name in files if name.endswith((".csproj", ".fsproj")))
    return sorted(found)


def needs_project_graph(root: Path, paths: list[str]) -> bool:
    """Probe nearest ownership without walking or opening unrelated project trees."""
    for path in paths:
        candidate = PurePosixPath(path)
        if candidate.suffix in {".props", ".targets", ".sln", ".slnf"} or candidate.name.lower() in {"global.json", "nuget.config"}:
            return True
        if not path.startswith(("src/", "tests/")) or path.startswith((BROWSER + "/", "tests/scripts/")):
            continue
        if candidate.suffix in {".cs", ".fs", ".csproj", ".fsproj", ".xaml", ".razor"}:
            return True
        # Runtime JSON, assets and future/deleted files can still belong to .NET.
        # Inspect only ancestor directories; directory membership establishes ownership.
        for parent in candidate.parents:
            if parent == PurePosixPath("."):
                break
            if any(project.suffix in {".csproj", ".fsproj"} for project in (root / parent).glob("*.*proj")):
                return True
    return False


def profile_build_definitions(root: Path) -> dict[str, str]:
    """Use exactly the build-profile compatibility inputs without requiring .NET."""
    path = Path(__file__).with_name("build_profiles.py")
    spec = importlib.util.spec_from_file_location("meridian_recommendation_build_profiles", path)
    if spec is None or spec.loader is None:
        raise ValueError(f"Cannot load build-profile definition reader: {path}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module._build_definitions(root)


def iteration_profile(project: str, definitions: dict[str, str]) -> str:
    """Keep source edits warm and rotate sessions when build compatibility changes."""
    label = re.sub(r"[^A-Za-z0-9._-]", "-", PurePosixPath(project).stem)[:40]
    identity = json.dumps([project, definitions], sort_keys=True, separators=(",", ":"))
    digest = hashlib.sha256(identity.encode("utf-8")).hexdigest()[:12]
    return f"session:checks-{label}-{digest}"


def recommend_validation(root: Path, paths: list[str], *, fresh: bool = False) -> dict:
    root = root.resolve()
    if not root.is_dir():
        raise ValueError("repository root must be an existing directory")
    paths = sorted({normalize_path(root, path) for path in paths})
    checks: dict[tuple[str, ...], dict] = {}
    warnings: set[str] = set()
    consumers: set[str] = set()
    sources: dict[str, str] = {}
    profile_definitions: dict[str, str] | None = None

    def track(path: str) -> bool:
        safe = normalize_path(root, path)
        candidate = root / safe
        if not candidate.is_file():
            return False
        sources[safe] = hashlib.sha256(candidate.read_bytes()).hexdigest()
        return True

    def add(identifier: str, argv: list[str], reason: str, affected: list[str]) -> None:
        key = tuple(argv)
        if key not in checks:
            checks[key] = {"id": identifier, "argv": argv, "reason": reason, "paths": []}
        checks[key]["paths"] = sorted(set(checks[key]["paths"]) | set(affected))

    def python_check(path: str, affected: list[str], reason: str) -> None:
        if track(path):
            add(PurePosixPath(path).stem, ["python", path, "--summary"], reason, affected)
        else:
            warnings.add(f"Expected validator is unavailable: {path}; select proof manually.")

    graph_needed = needs_project_graph(root, paths)
    metadata_paths = [p for p in paths if p.endswith((".props", ".targets", ".sln", ".slnf"))
                      or PurePosixPath(p).name.lower() in {"global.json", "nuget.config"}]
    required_metadata = [MATRIX]
    if graph_needed:
        required_metadata += [REGISTRY, "Directory.Build.props", "tests/Directory.Build.props"]
    for metadata in required_metadata:
        if not track(metadata):
            warnings.add(f"Validation metadata unavailable: {metadata}.")
    if graph_needed:
        for metadata in ("Directory.Packages.props", "Directory.Build.targets", "global.json", "NuGet.Config"):
            track(metadata)
    track("build/python/cli/buildctl.py")
    # Changes to the recommendation implementation invalidate packets built from its mapping.
    module = Path(__file__).resolve()
    if module.is_relative_to(root):
        track(module.relative_to(root).as_posix())
    for path in paths:
        if not (root / path).exists():
            warnings.add(f"Changed path is absent (deleted or planned): {path}; using path/dependency coverage.")
    if paths:
        add("diff-check", ["git", "diff", "--check", "--", *paths], "Unstaged whitespace check", paths)
        add("diff-check-staged", ["git", "diff", "--cached", "--check", "--", *paths], "Staged whitespace check", paths)

    projects: dict[str, set[str]] = {}
    test_projects: set[str] = set()
    for tree in (("src", "tests") if graph_needed else ()):
        for project in project_files(root, tree):
            if project.suffix not in {".csproj", ".fsproj"} or IGNORED_PARTS & set(project.relative_to(root).parts):
                continue
            relative = normalize_path(root, project.relative_to(root).as_posix())
            track(relative)
            projects[relative] = set()
            try:
                xml = ET.fromstring(project.read_text(encoding="utf-8"))
            except (ET.ParseError, UnicodeError) as exc:
                warnings.add(f"Cannot parse {relative}: {exc}; dependency coverage is unknown.")
                continue
            test_flags = [element for element in xml.iter() if element.tag.split("}")[-1] == "IsTestProject"]
            flag_values = [(flag.text or "").strip().lower() for flag in test_flags]
            has_test_sdk = any(element.tag.split("}")[-1] == "PackageReference" and
                               element.get("Include", "").lower() in {"microsoft.net.test.sdk", "xunit", "xunit.v3",
                                                                       "nunit", "mstest.testframework", "expecto"}
                               for element in xml.iter())
            # A literal false excludes helper executables; conditional/dynamic metadata remains uncertain.
            unconditional_false = any(value == "false" and not flag.get("Condition")
                                      for flag, value in zip(test_flags, flag_values))
            uncertain_flags = any(value not in {"true", "false"} or flag.get("Condition")
                                  for flag, value in zip(test_flags, flag_values))
            if uncertain_flags:
                warnings.add(f"Conditional or dynamic IsTestProject in {relative}; runtime test classification is unknown.")
            if not unconditional_false and ("true" in flag_values or has_test_sdk):
                test_projects.add(relative)
            for element in xml.iter():
                if element.tag.split("}")[-1] != "ProjectReference":
                    continue
                reference = element.get("Include", "").replace("\\", "/")
                if not reference or any(token in reference for token in ("$(", "@(", "%(", "*", "?", ";")):
                    warnings.add(f"Unresolved ProjectReference in {relative}: {reference!r}; dependency coverage is unknown.")
                    continue
                destination = (project.parent / reference).resolve()
                if not destination.is_relative_to(root):
                    warnings.add(f"ProjectReference escapes repository in {relative}: {reference!r}.")
                    continue
                target = destination.relative_to(root).as_posix()
                projects[relative].add(target)
                if not destination.is_file():
                    warnings.add(f"Missing referenced project {target} from {relative}; dependency coverage is incomplete.")

    def add_dotnet(project: str, affected: list[str], reason: str) -> None:
        nonlocal profile_definitions
        if not track(project):
            warnings.add(f"Expected test project is unavailable: {project}; select proof manually.")
            return
        argv = ["python", "build/python/cli/buildctl.py", "test", "--project", project, "--queue"]
        if fresh:
            argv.append("--fresh")
        else:
            if profile_definitions is None:
                profile_definitions = profile_build_definitions(root)
                sources.update(profile_definitions)
                track("build/python/cli/build_profiles.py")
            argv += ["--profile", iteration_profile(project, profile_definitions)]
        if "Wpf" in project:
            argv.append("--full-wpf-build")
        add("dotnet-" + PurePosixPath(project).stem, argv, reason, affected)
        if "Wpf" in project:
            consumers.add("wpf")
            warnings.add("WPF tests require Windows with full WPF compilation; a non-Windows stub is not consumer proof.")

    reverse: dict[str, set[str]] = {}
    for project, dependencies in projects.items():
        for dependency in dependencies:
            reverse.setdefault(dependency, set()).add(project)
    if metadata_paths:
        for project in sorted(test_projects):
            add_dotnet(project, metadata_paths, "MSBuild/SDK metadata change requires broad existing project coverage")
        warnings.add("MSBuild/SDK metadata may alter the evaluated dependency graph; broad existing test projects selected, "
                     "but evaluated coverage is unknown and requires review.")
    browser_paths = []
    shared_paths = [path for path in paths if any(path == prefix or path.startswith(prefix + "/") for prefix in SHARED)]
    for path in paths:
        if path in metadata_paths:
            continue
        if path.startswith(BROWSER + "/"):
            browser_paths.append(path)
            continue
        # Repository identities are normalized to POSIX above. Native Windows
        # separators here would silently drop ownership and exact test matches.
        owning = [project for project in projects if path == project or path.startswith(str(PurePosixPath(project).parent) + "/")]
        max_parent = max((len(str(PurePosixPath(p).parent)) for p in owning), default=0)
        owners = [p for p in owning if len(str(PurePosixPath(p).parent)) == max_parent]
        if path.endswith((".csproj", ".fsproj")):
            owners = [path]
        if owners:
            affected = set()
            pending = owners[:]
            while pending:
                project = pending.pop()
                if project in affected:
                    continue
                affected.add(project)
                pending.extend(reverse.get(project, set()))
            for project in sorted(affected & test_projects):
                add_dotnet(project, [path], "Changed project or transitive ProjectReference consumer")
            if not affected & test_projects:
                warnings.add(f"No existing test project mapped to {path}; select focused proof manually.")
            continue
        if path.startswith(("src/", "tests/")) and PurePosixPath(path).suffix in {".cs", ".fs", ".xaml", ".razor"}:
            warnings.add(f"No .NET project owner found for {path}; linked Compile items and MSBuild Import ownership "
                         "are not evaluated. Inspect project/build definitions and select focused proof manually.")
            continue
        if path.startswith("scripts/dev/") and path.endswith((".mjs", ".js")):
            test = path if ".test." in path else str(PurePosixPath(path).with_suffix(".test" + PurePosixPath(path).suffix))
            if track(test):
                add("node-" + PurePosixPath(test).stem, ["node", "--test", test],
                    "Exact existing development launcher test file", [path])
            else:
                warnings.add(f"No exact Node test filename found for {path}; select focused proof manually.")
        elif path.endswith((".py", ".sh")) or path.startswith(".githooks/"):
            name = PurePosixPath(path).stem.replace("-", "_")
            test_name = name if name.startswith("test_") else "test_" + name
            matches = []
            if name.startswith("test_") and path.endswith(".py") and (root / path).is_file():
                matches.append(path)
            folders = ("tests/scripts", "build/scripts/ai/tests", "build/scripts/docs/tests", "build/python/tests")
            names = [test_name]
            if path.startswith("build/python/cli/") and not name.startswith(("test_", "buildctl")):
                # buildctl subcommand modules are tested as test_buildctl_<module>.py (dev_db, fixture_index).
                names.append("test_buildctl_" + name)
            for folder in folders:
                for candidate_name in names:
                    candidate = f"{folder}/{candidate_name}.py"
                    if (root / candidate).is_file():
                        matches.append(candidate)
            if path.startswith(".githooks/") and (root / "tests/scripts/test_git_hooks.py").is_file():
                matches.append("tests/scripts/test_git_hooks.py")
            reason = "Exact existing Python test filename"
            if not matches and not name.startswith("test_"):
                # Module families such as buildctl.py -> test_buildctl_*.py.
                for folder in folders:
                    if (root / folder).is_dir():
                        matches += [f"{folder}/{test.name}" for test in (root / folder).glob(f"{test_name}_*.py")]
                reason = "Existing Python test family for this module (name prefix match)"
            for candidate in sorted(set(matches)):
                track(candidate)
                add("python-" + candidate.removesuffix(".py").replace("/", "-"), ["python", "-m", "unittest", "discover", "-s",
                    str(PurePosixPath(candidate).parent), "-p", PurePosixPath(candidate).name], reason, [path])
            if not matches:
                warnings.add(f"No exact Python test filename found for {path}; select focused proof manually.")
        elif not (path.startswith(("docs/", ".codex/", ".claude/", ".agents/")) or path.endswith(".md")):
            warnings.add(f"No focused mapping for {path}; select proof manually.")

    if shared_paths:
        consumers.update(("browser", "wpf"))
        browser_paths.extend(shared_paths)
        for project in ("tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj",
                        "tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj",
                        "tests/Meridian.Tests/Meridian.Tests.csproj"):
            add_dotnet(project, shared_paths, "Shared contract/service seam requires UI consumer coverage")
    if browser_paths:
        consumers.add("browser")
        manifest = BROWSER + "/package.json"
        scripts = {}
        if track(manifest):
            try:
                scripts = json.loads((root / manifest).read_text(encoding="utf-8")).get("scripts", {})
                if not isinstance(scripts, dict):
                    raise ValueError("scripts must be an object")
            except (ValueError, AttributeError):
                scripts = {}
                warnings.add("Browser package scripts cannot be parsed; select consumer proof manually.")
        for script in ("lint", "typecheck:strict", "build"):
            if script in scripts:
                add("browser-" + script, ["npm", "--prefix", BROWSER, "run", script],
                    "Browser workstation package validation", browser_paths)
            else:
                warnings.add(f"Browser package script unavailable: {script}.")
        targets = set()
        broad = bool(shared_paths)
        for path in browser_paths:
            relative = path.removeprefix(BROWSER + "/")
            candidates = [path] if ".test." in path else [str(PurePosixPath(path).with_suffix(suffix))
                          for suffix in (".test.ts", ".test.tsx", ".test.js", ".test.jsx")]
            matches = [p for p in candidates if (root / p).is_file() and ".test." in p]
            targets.update(p.removeprefix(BROWSER + "/") for p in matches)
            broad |= not bool(matches)
        if "test" in scripts:
            argv = ["npm", "--prefix", BROWSER, "run", "test"]
            if targets and not broad:
                argv += ["--", *sorted(targets)]
                for target in targets:
                    track(BROWSER + "/" + target)
            add("browser-test", argv, "Shared/general browser coverage" if broad else "Exact browser test files", browser_paths)
        else:
            warnings.add("Browser test script is unavailable; select consumer proof manually.")

    workflow_paths = [p for p in paths if p.startswith(".github/workflows/") or p in
                      ("scripts/ci.sh", ".github/CODEOWNERS", ".github/pull_request_template.md")]
    if workflow_paths:
        add("workflow-lane", ["bash", "scripts/ci.sh", "--lane", "verify-workflows"],
            "Workflow or governance inputs require workflow validation and human review", workflow_paths)
    docs_paths = [p for p in paths if p.startswith(("docs/", ".codex/", ".claude/", ".agents/", "build/scripts/docs/"))
                  or p.endswith(".md") or p == ".github/copilot-instructions.md"]
    if docs_paths:
        add("docs-lane", ["bash", "scripts/ci.sh", "--lane", "verify-docs"],
            "Documentation/guidance inputs require documentation validation", docs_paths)
    ai_paths = [p for p in paths if p.startswith(("docs/ai/", ".codex/", ".claude/", ".agents/", "build/scripts/ai/"))]
    if ai_paths:
        for script in ("check-ai-inventory.py", "check-codex-skills.py"):
            python_check("build/scripts/docs/" + script, ai_paths, "Task-to-proof matrix AI tooling/guidance check")
    if any(p.startswith(".codex/memory/") for p in paths):
        python_check("build/scripts/docs/check-codex-memory.py", paths, "Codex memory routing changed")
    if not paths:
        warnings.add("No changed paths supplied or discovered; no focused checks selected.")
    gated = None
    if any(p.startswith(("src/", "tests/")) and PurePosixPath(p).suffix in GATED_SUFFIXES for p in paths):
        try:
            gated = _gated_tests_module().gated_coverage(root, paths)
        except (OSError, ValueError, ImportError) as exc:
            warnings.add(f"Environment-gated test coverage could not be computed: {exc}.")
        else:
            warnings.update(gated["warnings"])
            for source in gated["sources"]:
                track(source)
            track("build/python/cli/gated_tests.py")
            track("build/scripts/ci/integration_evidence.py")
    first_ring = None
    if any(p.startswith(("src/", "tests/")) and PurePosixPath(p).suffix in {".cs", ".fs"} for p in paths):
        try:
            ring = _first_ring_module().first_ring(root, paths, fresh=fresh)
        except (OSError, ValueError, ImportError, re.error) as exc:
            warnings.add(f"First-ring test selection could not be computed: {exc}.")
        else:
            track("build/python/cli/first_ring.py")
            first_ring = {"runs": [{key: run[key] for key in ("project", "mode", "approxTests", "argv")}
                                   for run in ring["runs"]],
                          "untestedTypes": ring["untestedTypes"], "broadTypes": ring["broadTypes"],
                          "policy": ring["policy"]}
    return {"schemaVersion": 1, "iterationMode": "fresh" if fresh else "warm-profile", "changedPaths": paths, "checks": sorted(checks.values(), key=lambda c: (c["id"], c["argv"])),
            "affectedConsumers": sorted(consumers), "coverageWarnings": sorted(warnings),
            "sources": [{"path": path, "sha256": sha} for path, sha in sorted(sources.items())],
            "requiredFinalChecks": final_checks(paths),
            # Additive: database/Docker-gated tests that reference the change and how to run them.
            "gatedTests": None if gated is None else {
                "classes": [{key: item[key] for key in ("qualified", "attribute", "kind", "tests", "lane", "variables")}
                            for item in gated["classes"]],
                "rehearsals": [{key: item[key] for key in ("suite", "tests", "argv", "localArgv")} for item in gated["rehearsals"]],
                "unlaned": gated["unlaned"]},
            # Additive: filtered runs of the test classes that name a changed type. Fast feedback to run
            # before the project-level checks above; it is a text heuristic and never replaces them.
            "firstRing": first_ring,
            "policy": "Recommendations only; no commands executed. Focused checks do not replace the hosted final checks."}


# Paths whose change makes the full local aggregate expected (Level 3 / CI-tooling risk).
LOCAL_CI_REQUIRED_PREFIXES = (".github/workflows/", "build/ci/", "build/python/")
LOCAL_CI_REQUIRED_PATHS = ("scripts/ci.sh",)
LOCAL_CI_OPTIONAL_REASON = "Optional full local aggregate; expected for Level 3 and build/CI-tooling changes"
INTEGRATION_REHEARSAL_ARGV = ["python3", "build/python/cli/buildctl.py", "integration-env", "run"]
LOCAL_CI_REQUIRED_REASON = "Required: changed paths include CI tooling or workflow definitions (Level 3)"


def local_ci_required(paths) -> bool:
    return any(p in LOCAL_CI_REQUIRED_PATHS or p.startswith(LOCAL_CI_REQUIRED_PREFIXES) for p in paths)


def final_checks(paths) -> list[dict]:
    """Tier-aware final checks. The hosted gates are always authoritative; the full local
    aggregate is required only for CI-tooling paths. Entry shape is additive (`required`)."""
    required = local_ci_required(paths)
    return [
        {"id": "local-ci", "argv": ["bash", "scripts/ci.sh"], "required": required,
         "reason": LOCAL_CI_REQUIRED_REASON if required else LOCAL_CI_OPTIONAL_REASON},
        {"id": "quality-gate", "kind": "github", "required": True, "name": "Meridian CI / quality-gate"},
        {"id": "integration-gate", "kind": "github", "required": True, "name": "Meridian CI / integration-gate",
         # Optional local rehearsal of the same suites against an isolated loopback PostgreSQL;
         # it never replaces the hosted gate.
         "localRehearsal": INTEGRATION_REHEARSAL_ARGV}]


def run_cli(args) -> int:
    try:
        root = args.root.resolve()
        paths = list(args.changed_file or [])
        base = getattr(args, "base", None)
        if args.from_git or base is not None or not paths:
            paths.extend(collect_changed_paths(root, base))
        data = recommend_validation(root, paths, fresh=getattr(args, "fresh", False))
        if args.json:
            content = json.dumps(data, indent=2) + "\n"
        else:
            lines = [data["policy"], ""]
            ring = data.get("firstRing") or {}
            if ring.get("runs"):
                lines.append("Fast first ring (tests that name a changed type; run first, then the checks below):")
                for run in ring["runs"]:
                    scope = f"~{run['approxTests']} test(s)" if run["mode"] == "filtered" else "whole project"
                    lines.append("  " + shlex.join(run["argv"]) + f"  # {scope}")
                lines.append("  Why these classes: rerun with `python build/python/cli/buildctl.py first-ring` "
                             "(same paths) plus --explain")
                lines.append("")
            lines += [shlex.join(check["argv"]) + "  # " + check["reason"] for check in data["checks"]]
            lines += ["Coverage warning: " + warning for warning in data["coverageWarnings"]]
            for rehearsal in (data.get("gatedTests") or {}).get("rehearsals", []):
                lines += [f"Gated tests ({rehearsal['tests']}+ in suite {rehearsal['suite']}) skip without a database; run: "
                          + shlex.join(rehearsal["argv"]),
                          "  or, with `buildctl dev-db env` exported: " + shlex.join(rehearsal["localArgv"])]
            parts = []
            for check in data["requiredFinalChecks"]:
                label = shlex.join(check["argv"]) if check.get("argv") else check["name"]
                suffix = "" if check.get("required", True) else " (optional)"
                if check.get("localRehearsal"):
                    suffix += " [rehearse locally: " + shlex.join(check["localRehearsal"]) + "]"
                parts.append(label + suffix)
            lines += ["Final checks (by risk tier): " + "; ".join(parts)]
            content = "\n".join(lines) + "\n"
        if args.output:
            output = args.output.resolve()
            protected = {(root / source["path"]).resolve() for source in data["sources"]} | {
                (root / path).resolve() for path in data["changedPaths"]}
            if output in protected:
                raise ValueError("output may not overwrite a source or changed path")
            output.parent.mkdir(parents=True, exist_ok=True)
            output.write_text(content, encoding="utf-8")
        else:
            print(content, end="")
        return 0
    except (OSError, ValueError, UnicodeError) as exc:
        import sys
        print(f"recommend-validation: {exc}", file=sys.stderr)
        return 1
