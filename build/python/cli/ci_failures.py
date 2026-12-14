"""Turn a failed Meridian CI run into the failing tests and the local commands that rerun them.

When `Meridian CI / quality-gate` fails, the lane summary names the failed step and a whole-lane
reproduction (`npm run test` is ~11 minutes, the .NET roster longer). The failing test itself is
inside an uploaded artifact: TRX files for .NET slices, Vitest JSON batches for the browser lane.
This command reads them and prints, per failure, the test, the first lines of its message, where
it failed, and one focused command per test project or test file:

    python build/python/cli/buildctl.py ci-failures                 # latest Meridian CI run for HEAD
    python build/python/cli/buildctl.py ci-failures --pr 4251       # latest run for a PR head
    python build/python/cli/buildctl.py ci-failures --run 49223431334 --run-local
    python build/python/cli/buildctl.py ci-failures --from-dir artifacts   # after a local scripts/ci.sh

Side effects: GitHub calls are GET requests (through `gh api` when installed, otherwise the REST API
with GH_TOKEN/GITHUB_TOKEN). Downloaded artifact archives are cached under the git-ignored
`artifacts/ci-failures/<run-id>/` and are read in memory; nothing is extracted, so archive paths
can never write outside that directory. `--run-local` runs the printed commands through
`buildctl test` (same locking and profiles) or Vitest and classifies each CI failure as reproduced,
passed locally, skipped locally or not found. A failure that passes locally is not fixed: it may
depend on the hosted environment. The hosted gates stay authoritative.

Messages are shown with ANSI codes removed, runner paths made repository-relative, and anything
that looks like a credential (connection-string passwords, tokens, URL credentials, and the values
of local secret-named environment variables) replaced with `[redacted]`.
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
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path, PurePosixPath

SCHEMA_VERSION = 1
WORKFLOW_FILE = "meridian-ci.yml"
CACHE_RELATIVE = PurePosixPath("artifacts/ci-failures")
DASHBOARD = PurePosixPath("src/Meridian.Ui/dashboard")
BUILDCTL = ["python3", "build/python/cli/buildctl.py"]
# Artifacts carrying each job's evidence. Only failed jobs' artifacts are fetched; the integration
# artifact (~65 MB) also on --include-integrations.
INTEGRATION_ARTIFACT_PREFIX = "meridian-ci-integrations-"
JOB_ARTIFACTS = (("verify-dotnet", "meridian-ci-dotnet-"), ("verify-browser", "meridian-ci-browser-"),
                 ("verify-docs-workflows", "meridian-ci-docs-"), ("verify-docs-workflows", "meridian-ci-workflows-"),
                 ("integration-gate", INTEGRATION_ARTIFACT_PREFIX))
MAX_ARTIFACT_BYTES = 200 * 1024 * 1024
MAX_MEMBER_BYTES = 64 * 1024 * 1024
MAX_MESSAGE_LINES = 6
MAX_MESSAGE_CHARS = 900
MAX_FILTER_CHARS = 6000  # below the Windows 8,191-character command-line limit
REQUEST_TIMEOUT_SECONDS = 60
SAFE_ID = re.compile(r"^[0-9]{1,20}$")
SAFE_SHA = re.compile(r"^[0-9a-fA-F]{7,40}$")
SAFE_BRANCH = re.compile(r"^[A-Za-z0-9._/-]{1,200}$")
SAFE_ARTIFACT_NAME = re.compile(r"^[A-Za-z0-9._-]{1,200}$")

POLICY = ("Focused reproductions of the tests a CI run reported as failed. A passing local rerun is "
          "not a fix and these commands are not the gate: Meridian CI / quality-gate and "
          "integration-gate remain authoritative.")

_ANSI = re.compile(r"\x1b\[[0-9;?]*[ -/]*[@-~]")
_RUNNER_ROOT = re.compile(
    r"(?:/home/runner/work|/Users/runner/work|[A-Za-z]:[\\/](?:a|actions-runner[\\/]_work))[\\/][^\\/\s]+[\\/][^\\/\s]+[\\/]")
_STACK_LOCATION = re.compile(r" in (.+?):line (\d+)")
_SECRET_ASSIGNMENT = re.compile(
    r"(?i)\b(password|pwd|passwd|secret|client[_-]?secret|api[_-]?key|apikey|access[_-]?token|token|"
    r"secret[_-]?key|access[_-]?key)(\s*[=:]\s*)(\"[^\"]*\"|'[^']*'|[^;\s,'\"}]+)")
_URL_CREDENTIALS = re.compile(r"(://[^/\s:@]+:)[^@/\s]+@")
_BEARER = re.compile(r"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{8,}")
_TOKEN_SHAPES = re.compile(
    r"\b(gh[pousr]_|github_pat_|sk-|sk_live_|pk_live_|xox[abpr]-|AKIA)[A-Za-z0-9_\-]{8,}")
_SECRET_ENV_NAME = re.compile(r"(?i)(KEY|SECRET|TOKEN|PASSWORD|PASSWD|CONNECTION_STRING|CREDENTIAL)")


class CiFailuresError(ValueError):
    """Invalid input or an unavailable source; reported with exit code 2 (3 for GitHub access)."""


class GitHubUnavailable(CiFailuresError):
    pass


# ---------------------------------------------------------------------------
# Redaction and normalisation
# ---------------------------------------------------------------------------


def redact(text: str, environ: dict[str, str] | None = None) -> str:
    """Remove ANSI codes and anything shaped like a credential from text shown or retained."""
    text = _ANSI.sub("", text)
    env = os.environ if environ is None else environ
    for name, value in env.items():
        if not value or not _SECRET_ENV_NAME.search(name):
            continue
        # A secret-named connection string is redacted whole and by its password component, which
        # a test message may quote on its own.
        parts = [value] + [m.group(3).strip("'\"") for m in _SECRET_ASSIGNMENT.finditer(value)]
        for part in sorted(set(parts), key=len, reverse=True):
            if len(part) >= 8:
                text = text.replace(part, "[redacted]")
    text = _URL_CREDENTIALS.sub(r"\1[redacted]@", text)
    text = _SECRET_ASSIGNMENT.sub(lambda m: f"{m.group(1)}{m.group(2)}[redacted]", text)
    text = _BEARER.sub(lambda m: f"{m.group(1)} [redacted]", text)
    return _TOKEN_SHAPES.sub(lambda m: f"{m.group(1)}[redacted]", text)


def relative_path(path: str, repo_root: Path | None = None) -> str:
    """Repository-relative POSIX path for a runner or local absolute path; unchanged otherwise."""
    value = path.strip()
    match = _RUNNER_ROOT.match(value)
    if match:
        value = value[match.end():]
    elif repo_root is not None:
        root = str(repo_root).replace("\\", "/").rstrip("/") + "/"
        if value.replace("\\", "/").startswith(root):
            value = value.replace("\\", "/")[len(root):]
    return value.replace("\\", "/")


def short_message(text: str, environ: dict[str, str] | None = None) -> str:
    lines = [line.rstrip() for line in redact(text, environ).splitlines() if line.strip()]
    clipped = "\n".join(lines[:MAX_MESSAGE_LINES])
    if len(clipped) > MAX_MESSAGE_CHARS:
        clipped = clipped[:MAX_MESSAGE_CHARS].rstrip() + " ..."
    elif len(lines) > MAX_MESSAGE_LINES:
        clipped += " ..."
    return _RUNNER_ROOT.sub("", clipped)


def _tag(element: ET.Element) -> str:
    return element.tag.rsplit("}", 1)[-1]


# ---------------------------------------------------------------------------
# Evidence parsers (pure: bytes in, records out)
# ---------------------------------------------------------------------------


def parse_trx(data: bytes, source: str, *, environ: dict[str, str] | None = None) -> list[dict]:
    """Failed results from one TRX file, with the owning test project taken from the test assembly."""
    try:
        root = ET.fromstring(data)
    except ET.ParseError as exc:
        raise CiFailuresError(f"{source}: not a readable TRX file ({exc})") from exc
    methods: dict[str, tuple[str, str, str]] = {}
    for test in root.iter():
        if _tag(test) != "UnitTest":
            continue
        method = next((child for child in test if _tag(child) == "TestMethod"), None)
        if method is not None:
            methods[test.get("id", "")] = (method.get("className", ""), method.get("name", ""),
                                           method.get("codeBase", "") or test.get("storage", ""))
    failures = []
    for result in root.iter():
        if _tag(result) != "UnitTestResult" or result.get("outcome", "").lower() != "failed":
            continue
        class_name, method_name, code_base = methods.get(result.get("testId", ""), ("", "", ""))
        test_name = result.get("testName", "")
        if not class_name and "." in test_name:
            class_name, method_name = test_name.split("(", 1)[0].rsplit(".", 1)
        message = "".join(node.text or "" for node in result.iter() if _tag(node) == "Message")
        stack = "".join(node.text or "" for node in result.iter() if _tag(node) == "StackTrace")
        assembly = PurePosixPath(code_base.replace("\\", "/")).name if code_base else ""
        project = assembly[:-4] if assembly.lower().endswith(".dll") else ""
        failures.append({
            "kind": "dotnet",
            "project": project,
            "className": redact(class_name, environ),
            "method": redact(method_name, environ),
            # Parameterised display names can carry argument values; publish only the redacted form.
            "testName": redact(test_name, environ),
            "message": short_message(message or stack, environ),
            "location": _stack_location(stack, class_name),
            "source": source,
        })
    return failures


def _stack_location(stack: str, class_name: str) -> str | None:
    """First repository frame in the test's own class when present, else the first repository frame."""
    candidates = []
    for line in stack.splitlines():
        match = _STACK_LOCATION.search(line)
        if not match:
            continue
        path = relative_path(match.group(1))
        if path.startswith(("tests/", "src/")):
            candidates.append((class_name and class_name.rsplit(".", 1)[-1] in line, f"{path}:{match.group(2)}"))
    own = [location for mine, location in candidates if mine]
    return (own or [location for _, location in candidates] or [None])[0]


def parse_vitest(data: bytes, source: str, *, environ: dict[str, str] | None = None) -> list[dict]:
    """Failed tests (and files that failed before any test ran) from one Vitest JSON report."""
    try:
        report = json.loads(data.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise CiFailuresError(f"{source}: not a readable Vitest JSON report ({exc})") from exc
    if not isinstance(report, dict) or not isinstance(report.get("testResults"), list):
        return []
    failures = []
    for file_result in report["testResults"]:
        if not isinstance(file_result, dict):
            continue
        file = _dashboard_relative(str(file_result.get("name", "")))
        failed = [a for a in file_result.get("assertionResults", []) or []
                  if isinstance(a, dict) and a.get("status") == "failed"]
        for assertion in failed:
            message = "\n".join(str(m) for m in assertion.get("failureMessages", []) or [])
            failures.append({
                "kind": "browser",
                "file": file,
                "title": redact(str(assertion.get("title", "")), environ),
                "rawTitleRedacted": redact(str(assertion.get("title", "")), environ) != str(assertion.get("title", "")),
                "testName": redact(str(assertion.get("fullName") or assertion.get("title", "")), environ),
                "message": short_message(message, environ),
                "location": _vitest_location(message, file),
                "source": source,
            })
        if not failed and file_result.get("status") == "failed":
            failures.append({
                "kind": "browser", "file": file, "title": "", "testName": "(test file failed to run)",
                "message": short_message(str(file_result.get("message", "")), environ),
                "location": None, "source": source,
            })
    return failures


def _dashboard_relative(path: str) -> str:
    """`src/...` relative to the dashboard project, from a runner, local or repo-relative path."""
    value = relative_path(path)
    marker = f"{DASHBOARD}/"
    index = value.find(marker)
    return value[index + len(marker):] if index >= 0 else value


def _vitest_location(message: str, file: str) -> str | None:
    if not file:
        return None
    match = re.search(re.escape(file) + r":(\d+)", _ANSI.sub("", message))
    return f"{DASHBOARD}/{file}:{match.group(1)}" if match else None


def parse_dotnet_summary(data: bytes) -> list[dict]:
    """Roster slices that failed, from run-dotnet-ci-tests' ci-dotnet-test-summary.json."""
    try:
        payload = json.loads(data.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError):
        return []
    slices = []
    for row in payload.get("results", []) if isinstance(payload, dict) else []:
        if isinstance(row, dict) and row.get("exit_code") not in (None, 0):
            command = row.get("command") if isinstance(row.get("command"), list) else []
            test_filter = next((str(command[i + 1]) for i, part in enumerate(command[:-1]) if part == "--filter"), "")
            slices.append({"name": str(row.get("name", "")), "project": str(row.get("path", "")),
                           "exitCode": row.get("exit_code"), "evidenceError": row.get("evidence_error"),
                           "filter": test_filter})
    return slices


def parse_steps_tsv(text: str, lane: str) -> list[dict]:
    """Failed steps from a scripts/ci.sh steps.tsv (name<TAB>exit<TAB>seconds)."""
    steps = []
    for line in text.splitlines():
        parts = line.split("\t")
        if len(parts) >= 2 and parts[1].strip() not in ("", "0"):
            steps.append({"lane": lane, "name": parts[0].strip(), "exitCode": parts[1].strip()})
    return steps


# ---------------------------------------------------------------------------
# Evidence collection from archives and directories
# ---------------------------------------------------------------------------


def _classify_member(name: str) -> str | None:
    lower = name.replace("\\", "/").lower()
    base = lower.rsplit("/", 1)[-1]
    if base.endswith(".trx"):
        return "trx"
    if "test-results/browser/" in lower and re.fullmatch(r"batch-\d+\.json", base):
        return "vitest"
    if base == "ci-dotnet-test-summary.json":
        return "dotnet-summary"
    if base == "steps.tsv" and "/ci-summary/" in f"/{lower}":
        return "steps"
    return None


def _empty_evidence() -> dict:
    return {"tests": [], "slices": [], "steps": [], "sources": [], "warnings": []}


def _add_member(evidence: dict, kind: str, name: str, data: bytes, environ: dict[str, str] | None) -> None:
    if kind == "trx":
        evidence["tests"].extend(parse_trx(data, name, environ=environ))
    elif kind == "vitest":
        evidence["tests"].extend(parse_vitest(data, name, environ=environ))
    elif kind == "dotnet-summary":
        evidence["slices"].extend(parse_dotnet_summary(data))
    elif kind == "steps":
        lane = PurePosixPath(name.replace("\\", "/")).parent.name
        evidence["steps"].extend(parse_steps_tsv(data.decode("utf-8", errors="replace"), lane))


def collect_zip(path: Path, evidence: dict | None = None, environ: dict[str, str] | None = None) -> dict:
    """Read evidence members of an artifact archive in memory; nothing is extracted to disk."""
    evidence = evidence or _empty_evidence()
    try:
        with zipfile.ZipFile(path) as archive:
            for info in archive.infolist():
                kind = _classify_member(info.filename)
                if kind is None or info.is_dir():
                    continue
                if info.file_size > MAX_MEMBER_BYTES:
                    evidence["warnings"].append(f"{path.name}:{info.filename} is larger than "
                                                f"{MAX_MEMBER_BYTES // (1024 * 1024)} MB; not read.")
                    continue
                try:
                    _add_member(evidence, kind, f"{path.name}:{info.filename}", archive.read(info), environ)
                except CiFailuresError as exc:
                    evidence["warnings"].append(str(exc))
    except (zipfile.BadZipFile, OSError) as exc:
        raise CiFailuresError(f"{path}: not a readable artifact archive ({exc})") from exc
    evidence["sources"].append(str(path))
    return evidence


def collect_dir(path: Path, evidence: dict | None = None, environ: dict[str, str] | None = None) -> dict:
    """Read evidence files under a directory (a downloaded artifact or a local scripts/ci.sh run)."""
    evidence = evidence or _empty_evidence()
    if not path.is_dir():
        raise CiFailuresError(f"{path} is not a directory.")
    for file in sorted(path.rglob("*")):
        if file.is_symlink() or not file.is_file():
            continue
        relative = file.relative_to(path).as_posix()
        if CACHE_RELATIVE.name in PurePosixPath(relative).parts:
            continue  # this command's own cache and rerun results are not CI evidence
        kind = _classify_member(relative)
        if kind is None:
            continue
        if file.stat().st_size > MAX_MEMBER_BYTES:
            evidence["warnings"].append(f"{relative} is too large to read; skipped.")
            continue
        try:
            _add_member(evidence, kind, relative, file.read_bytes(), environ)
        except CiFailuresError as exc:
            evidence["warnings"].append(str(exc))
    evidence["sources"].append(str(path))
    return evidence


# ---------------------------------------------------------------------------
# Analysis: failures -> focused reproduction commands
# ---------------------------------------------------------------------------


def _load_sibling(module_name: str, file_name: str):
    if module_name in sys.modules:
        return sys.modules[module_name]
    path = Path(__file__).resolve().parent / file_name
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(module_name, None)
        raise
    return module


def step_reproductions(root: Path) -> dict[str, tuple[str, ...]]:
    """The maintained step -> focused command map used by the CI lane summary (one source)."""
    path = root / "build/scripts/ci/summarize-ci-artifacts.py"
    if not path.is_file():
        return {}
    try:
        module = _load_sibling("meridian_ci_failures_summarize", str(path))
    except (ImportError, OSError, SyntaxError):
        return {}
    return dict(getattr(module, "STEP_REPRODUCTION_COMMANDS", {}))


def _project_path(root: Path, project: str) -> str | None:
    """tests/<Name>/<Name>.csproj (or .fsproj) for an assembly name, when it exists."""
    if not project or not re.fullmatch(r"[A-Za-z0-9_.-]+", project):
        return None
    for suffix in (".csproj", ".fsproj"):
        candidate = PurePosixPath("tests") / project / f"{project}{suffix}"
        if (root / candidate).is_file():
            return candidate.as_posix()
    return None


def _iteration_profile(root: Path, project: str, cache: dict) -> list[str]:
    """Reuse recommend-validation's warm session profile so reruns share incremental outputs."""
    try:
        plan = _load_sibling("meridian_ci_failures_validation_plan", "validation_plan.py")
        if "definitions" not in cache:
            cache["definitions"] = plan.profile_build_definitions(root)
        return ["--profile", plan.iteration_profile(project, cache["definitions"])]
    except Exception:  # noqa: BLE001 - profile selection is an optimisation; fall back to buildctl defaults
        return []


def known_error_hints(root: Path, class_names: list[str]) -> dict[str, list[str]]:
    """Known-error entries (docs/ai/ai-known-errors.md) that name a failing test class."""
    path = root / "docs/ai/ai-known-errors.md"
    if not class_names or not path.is_file():
        return {}
    hints: dict[str, list[str]] = {}
    current = None
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        heading = re.match(r"^###\s+(AI-[\w-]+)", line)
        if heading:
            current = heading.group(1)
            continue
        for name in class_names:
            short = name.rsplit(".", 1)[-1]
            if len(short) >= 8 and re.search(rf"\b{re.escape(short)}\b", line):
                entry = current or "docs/ai/ai-known-errors.md"
                if entry not in hints.setdefault(name, []):
                    hints[name].append(entry)
    return hints


def analyse(evidence: dict, root: Path, *, run: dict | None = None, jobs: list[dict] | None = None,
            fresh: bool = False) -> dict:
    """Deduplicate failures and plan one focused command per test project and per test file."""
    seen: set[tuple] = set()
    tests = []
    for failure in evidence["tests"]:
        key = ((failure["kind"], failure.get("project"), failure["testName"]) if failure["kind"] == "dotnet"
               else (failure["kind"], failure.get("file"), failure["testName"]))
        if key not in seen:
            seen.add(key)
            tests.append(failure)
    warnings = list(evidence["warnings"])
    commands: list[dict] = []
    profile_cache: dict = {}

    dotnet: dict[str, list[dict]] = {}
    for failure in (t for t in tests if t["kind"] == "dotnet"):
        project = _project_path(root, failure["project"])
        failure["projectPath"] = project
        if project is None:
            warnings.append(f"{failure['testName']}: test assembly {failure['project'] or '(unknown)'} does not "
                            "map to tests/<Name>/<Name>.csproj in this checkout; rerun its slice from the summary.")
            continue
        dotnet.setdefault(project, []).append(failure)
    for project, failures in sorted(dotnet.items()):
        names = sorted({f"{f['className']}.{f['method']}" if f["className"] and f["method"]
                        else f["testName"].split("(", 1)[0] for f in failures})
        expression = "|".join(f"FullyQualifiedName~{name}" for name in names)
        if len(expression) > MAX_FILTER_CHARS:
            classes = sorted({name.rsplit(".", 1)[0] for name in names})
            expression = "|".join(f"FullyQualifiedName~{name}" for name in classes)
        argv = [*BUILDCTL, "test", "--project", project]
        argv += ["--fresh"] if fresh else _iteration_profile(root, project, profile_cache)
        argv += ["--filter", expression]
        if "Wpf" in project:
            argv.append("--full-wpf-build")
        branch = (run or {}).get("headBranch") or _git(root, "rev-parse", "--abbrev-ref", "HEAD") or "<branch>"
        hosted = ["gh", "workflow", "run", "targeted-test.yml", "--ref", "<branch>" if branch == "HEAD" else branch,
                  "-f", "mode=dotnet-filtered", "-f", f"dotnet_project={project}", "-f", f"dotnet_filter={expression}"]
        if "Wpf" in project:
            # targeted-test.yml defaults to ubuntu-latest, where WPF test projects compile to an empty stub.
            hosted += ["-f", "runner=windows-latest", "-f", "enable_full_wpf_build=true"]
        commands.append({"kind": "dotnet", "target": project, "tests": [f["testName"] for f in failures],
                         "argv": argv, "hosted": hosted, "windowsOnly": "Wpf" in project})

    browser: dict[str, list[dict]] = {}
    for failure in (t for t in tests if t["kind"] == "browser"):
        browser.setdefault(failure["file"], []).append(failure)
    for file, failures in sorted(browser.items()):
        argv = ["npx", "vitest", "run", file]
        # A title changed by redaction no longer matches the test; run the whole file instead.
        titles = [f["title"] for f in failures if f["title"] and not f.get("rawTitleRedacted")]
        if titles and len(titles) == len(failures):
            argv += ["-t", "|".join(_js_regex_escape(title) for title in sorted(set(titles)))]
        commands.append({"kind": "browser", "target": f"{DASHBOARD}/{file}", "tests": [f["testName"] for f in failures],
                         "argv": argv, "cwd": DASHBOARD.as_posix(),
                         "note": "Run `npm --prefix src/Meridian.Ui/dashboard run generate:contracts` first in a fresh checkout."})

    # Slices that failed without a failed test result: a build break, a crash, or missing evidence.
    # CI names each slice's TRX `<slice>_<framework>_<time>.trx`, so a failure is matched to its own
    # slice; another slice of the same project that crashed stays listed.
    trx_names = {PurePosixPath(f["source"].replace("\\", "/")).name for f in tests if f["kind"] == "dotnet"}
    slices = []
    for item in evidence["slices"]:
        explained = any(name.startswith(f"{item['name']}_") for name in trx_names)
        if explained and not item.get("evidenceError"):
            continue
        slices.append(item)
    reproductions = step_reproductions(root)
    steps = []
    seen_steps: set[tuple[str, str]] = set()
    tsv_lanes = {step["lane"] for step in evidence["steps"]}
    for step in evidence["steps"] + _job_steps(jobs, tsv_lanes):
        key = (step.get("lane", ""), step["name"])
        if key in seen_steps or step["name"] in {s["name"] for s in steps}:
            continue
        seen_steps.add(key)
        lane = step.get("lane") or ""
        focused = list(reproductions.get(step["name"], ()))
        lane_command = f"bash scripts/ci.sh --lane {lane}" if lane.startswith("verify-") else None
        steps.append({**step, "commands": focused or ([lane_command] if lane_command else [])})

    hints = known_error_hints(root, sorted({f["className"] for f in tests if f["kind"] == "dotnet" and f["className"]}))
    for failure in tests:
        if failure.get("className") in hints:
            failure["knownErrors"] = hints[failure["className"]]
    if any(c.get("windowsOnly") for c in commands) and os.name != "nt":
        warnings.append("WPF test projects need Windows with full WPF compilation; a Linux or macOS rerun is not evidence.")
    status = "failed" if tests or slices or steps else "no-failures-found"
    if run and run.get("status") not in (None, "completed"):
        warnings.append(f"Run {run.get('id')} is still {run.get('status')}; artifacts may be incomplete.")
    return {"schemaVersion": SCHEMA_VERSION, "policy": POLICY, "status": status, "run": run,
            "failedJobs": [j["name"] for j in jobs or [] if j.get("conclusion") == "failure"],
            "tests": tests, "slices": slices, "steps": steps, "commands": commands,
            "sources": evidence["sources"], "warnings": warnings}


# Hosted job -> scripts/ci.sh lanes it runs. quality-gate only evaluates the other jobs.
JOB_LANES = {"verify-dotnet": ("verify-dotnet",), "verify-browser": ("verify-browser",),
             "verify-docs-workflows": ("verify-docs", "verify-workflows"), "integration-gate": ()}


def _js_regex_escape(text: str) -> str:
    """Escape a test title for Vitest's -t pattern (a JavaScript regular expression)."""
    return re.sub(r"[.*+?^${}()|[\]\\/]", lambda m: "\\" + m.group(0), text)


def _job_steps(jobs: list[dict] | None, tsv_lanes: set[str] | None = None) -> list[dict]:
    """Failed job steps from the Actions API that the lane steps.tsv files do not already explain.

    The lane wrapper step ("Run .NET lane") is dropped when that lane's steps.tsv lists a failure;
    evidence checks that run after the lane ("Require the complete roster") are kept.
    """
    tsv_lanes = tsv_lanes or set()
    steps = []
    for job in jobs or []:
        if job.get("conclusion") != "failure" or job.get("name") == "quality-gate":
            continue
        lanes = JOB_LANES.get(str(job.get("name", "")), ())
        explained = bool(lanes) and any(lane in tsv_lanes for lane in lanes)
        for step in job.get("steps", []) or []:
            if step.get("conclusion") != "failure":
                continue
            name = str(step.get("name", ""))
            if explained and re.match(r"^Run .* lane$", name):
                continue
            steps.append({"lane": lanes[0] if len(lanes) == 1 else "", "name": name,
                          "exitCode": "failure", "job": job.get("name")})
    return steps


# ---------------------------------------------------------------------------
# Rendering
# ---------------------------------------------------------------------------


def _command_line(command: dict) -> str:
    line = shlex.join(command["argv"])
    return f"cd {command['cwd']} && {line}" if command.get("cwd") else line


def render(report: dict) -> list[str]:
    lines = [report["policy"], ""]
    run = report.get("run")
    if run:
        lines.append(f"Run {run['id']} ({run.get('event')}) on {run.get('headBranch')} @ {str(run.get('headSha'))[:12]}: "
                     f"{run.get('status')}/{run.get('conclusion')}  {run.get('url', '')}")
        if report["failedJobs"]:
            lines.append("Failed jobs: " + ", ".join(report["failedJobs"]))
        lines.append("")
    if report["status"] == "no-failures-found":
        lines.append("No failed tests, roster slices or steps found in the evidence read.")
    tests = report["tests"]
    if tests:
        lines.append(f"Failed tests ({len(tests)}):")
        for failure in tests:
            where = failure.get("projectPath") or failure.get("project") or failure.get("file")
            lines.append(f"  {failure['testName']}  [{where}]")
            if failure.get("location"):
                lines.append(f"    at: {failure['location']}")
            for entry in failure.get("knownErrors", []):
                lines.append(f"    known error: docs/ai/ai-known-errors.md#{entry.lower()}")
            for message_line in failure["message"].splitlines():
                lines.append(f"    | {message_line}")
        lines.append("")
    if report["commands"]:
        lines.append("Rerun locally (focused: only the failed tests run, though a .NET project still compiles in full):")
        for command in report["commands"]:
            lines.append(f"  {command['target']}  ({len(command['tests'])} test(s))")
            lines.append(f"    {_command_line(command)}")
            if command.get("hosted"):
                lines.append(f"    hosted: {shlex.join(command['hosted'])}")
            if command.get("note"):
                lines.append(f"    note: {command['note']}")
        lines.append("")
    if report["slices"]:
        lines.append("Roster slices that failed without a failed test result (build break, crash or missing evidence):")
        for item in report["slices"]:
            detail = f"; {item['evidenceError']}" if item.get("evidenceError") else ""
            lines.append(f"  {item['name']} ({item['project']}) exited {item['exitCode']}{detail}")
            argv = [*BUILDCTL, "test", "--project", item["project"]]
            if item.get("filter"):
                argv += ["--filter", item["filter"]]
            lines.append(f"    {shlex.join(argv)}")
        lines.append("")
    if report["steps"]:
        lines.append("Failed steps:")
        for step in report["steps"]:
            lane = f"{step['lane']}: " if step.get("lane") else (f"{step['job']}: " if step.get("job") else "")
            lines.append(f"  {lane}{step['name']}")
            for command in step["commands"]:
                lines.append(f"    {command}")
        lines.append("")
    if "openPullRequests" in report:
        prs = report["openPullRequests"]
        lines.append("Open pull requests mentioning these failures (text search, not verified fixes; "
                     "build on one before opening another fix):" if prs else
                     "No open pull request mentions these failures (searched: "
                     + ", ".join(report.get("searchTerms", [])) + ").")
        for pr in prs:
            lines.append(f"  #{pr['number']} {pr['title']}  [{', '.join(pr['terms'])}]  {pr.get('url') or ''}")
        lines.append("")
    lines += ["Warning: " + warning for warning in report["warnings"]]
    if report.get("reproduction"):
        lines += ["", *render_reproduction(report["reproduction"])]
    return lines


# ---------------------------------------------------------------------------
# GitHub (read-only)
# ---------------------------------------------------------------------------


class GitHub:
    """GET-only access to Actions runs, jobs and artifacts."""

    def __init__(self, repo: str) -> None:
        overlap = _load_sibling("meridian_ci_failures_pr_overlap", "pr_overlap.py")
        try:
            self._source = overlap.GitHubSource(repo)
        except overlap.OverlapError as exc:
            raise CiFailuresError(str(exc)) from exc
        self._overlap = overlap
        self.repo = repo

    def get(self, path: str):
        try:
            return self._source.get(path)
        except self._overlap.OverlapError as exc:
            raise GitHubUnavailable(str(exc)) from exc

    def download(self, artifact_id: int, target: Path) -> None:
        """Download an artifact archive to target atomically (temporary file, then rename)."""
        target.parent.mkdir(parents=True, exist_ok=True)
        handle, temporary = tempfile.mkstemp(prefix=".download-", suffix=".zip", dir=target.parent)
        path = f"repos/{self.repo}/actions/artifacts/{artifact_id}/zip"
        try:
            with os.fdopen(handle, "wb") as stream:
                if self._source.gh:
                    result = subprocess.run([self._source.gh, "api", "-X", "GET", path], stdout=stream,
                                            stderr=subprocess.PIPE, timeout=600, check=False)
                    if result.returncode != 0:
                        error = self._overlap._redact(result.stderr.decode("utf-8", "replace").strip())[:300]
                        raise GitHubUnavailable(f"artifact {artifact_id} download failed: {error}")
                else:
                    request = urllib.request.Request(f"https://api.github.com/{path}", headers={
                        "Accept": "application/vnd.github+json", "User-Agent": "meridian-buildctl-ci-failures"})
                    if self._source.token:
                        request.add_header("Authorization", f"Bearer {self._source.token}")
                    try:
                        with urllib.request.urlopen(request, timeout=REQUEST_TIMEOUT_SECONDS) as response:  # noqa: S310
                            shutil.copyfileobj(response, stream)
                    except (urllib.error.URLError, TimeoutError) as exc:
                        raise GitHubUnavailable(f"artifact {artifact_id} download failed: "
                                                f"{self._overlap._redact(str(exc))}") from exc
            os.replace(temporary, target)
        finally:
            if os.path.exists(temporary):
                os.unlink(temporary)


def _git(root: Path, *arguments: str) -> str:
    result = subprocess.run(["git", *arguments], cwd=root, capture_output=True, text=True, check=False)
    return result.stdout.strip() if result.returncode == 0 else ""


def resolve_run(client: GitHub, root: Path, args: argparse.Namespace) -> dict:
    base = f"repos/{client.repo}/actions"
    if args.run:
        if not SAFE_ID.match(str(args.run)):
            raise CiFailuresError("--run must be a numeric workflow run id.")
        return _run_record(client.get(f"{base}/runs/{args.run}"))
    if args.pr is not None:
        pull = client.get(f"repos/{client.repo}/pulls/{int(args.pr)}")
        sha = pull["head"]["sha"]
    elif args.sha:
        if not SAFE_SHA.match(args.sha):
            raise CiFailuresError("--sha must be a hexadecimal commit id.")
        sha = args.sha
    elif args.branch:
        if not SAFE_BRANCH.match(args.branch):
            raise CiFailuresError("--branch contains unsupported characters.")
        runs = client.get(f"{base}/workflows/{WORKFLOW_FILE}/runs?branch={args.branch}&per_page=1")
        found = (runs or {}).get("workflow_runs") or []
        if not found:
            raise CiFailuresError(f"No Meridian CI run found for branch {args.branch}.")
        return _run_record(found[0])
    else:
        sha = _git(root, "rev-parse", "HEAD")
        if not sha:
            raise CiFailuresError("Could not read HEAD; pass --run, --pr, --sha or --branch.")
    if len(sha) < 40:
        full = _git(root, "rev-parse", "--verify", f"{sha}^{{commit}}")
        sha = full or sha
    runs = client.get(f"{base}/workflows/{WORKFLOW_FILE}/runs?head_sha={sha}&per_page=5")
    found = (runs or {}).get("workflow_runs") or []
    if not found:
        raise CiFailuresError(f"No Meridian CI run found for commit {sha[:12]}. Push it, or pass --run/--pr.")
    return _run_record(found[0])


def _run_record(run: dict) -> dict:
    return {"id": run["id"], "attempt": run.get("run_attempt"), "event": run.get("event"),
            "headBranch": run.get("head_branch"), "headSha": run.get("head_sha"), "status": run.get("status"),
            "conclusion": run.get("conclusion"), "url": run.get("html_url"),
            "pullRequests": sorted(int(pr["number"]) for pr in run.get("pull_requests") or [] if "number" in pr)}


def select_attempt(artifacts: list[dict], attempt) -> list[dict]:
    """Keep one attempt's artifacts per lane (names end in -<run_number>-<run_attempt>).

    A rerun keeps earlier attempts' archives under the same run; mixing them would report tests the
    latest attempt already passed. Prefer the run's attempt, else the newest attempt of each lane.
    """
    lanes: dict[str, dict[int, list[dict]]] = {}
    for artifact in artifacts:
        match = re.match(r"^(.*-)\d+-(\d+)$", str(artifact.get("name", "")))
        if not match:
            lanes.setdefault(str(artifact.get("name", "")), {}).setdefault(0, []).append(artifact)
            continue
        lanes.setdefault(match.group(1), {}).setdefault(int(match.group(2)), []).append(artifact)
    try:
        wanted = int(attempt) if attempt is not None else None
    except (TypeError, ValueError):
        wanted = None
    selected = []
    for by_attempt in lanes.values():
        chosen = wanted if wanted in by_attempt else max(by_attempt)
        selected += by_attempt[chosen]
    return selected


def fetch_evidence(client: GitHub, root: Path, run: dict, jobs: list[dict], *, include_integrations: bool,
                   cache_dir: Path, environ: dict[str, str] | None = None) -> dict:
    artifacts = client.get(f"repos/{client.repo}/actions/runs/{run['id']}/artifacts?per_page=100") or {}
    failed_jobs = {j.get("name") for j in jobs if j.get("conclusion") == "failure"}
    # Fetch only the evidence of jobs that failed; with no job list (an API gap), fetch every lane.
    want = [prefix for job, prefix in JOB_ARTIFACTS if not failed_jobs or job in failed_jobs]
    if include_integrations and INTEGRATION_ARTIFACT_PREFIX not in want:
        want.append(INTEGRATION_ARTIFACT_PREFIX)
    evidence = _empty_evidence()
    for artifact in select_attempt(artifacts.get("artifacts", []), run.get("attempt")):
        name = str(artifact.get("name", ""))
        if not name.startswith(tuple(want)):
            continue
        if not SAFE_ARTIFACT_NAME.match(name):
            evidence["warnings"].append(f"Artifact with an unexpected name was not read: {name[:80]!r}")
            continue
        if artifact.get("expired"):
            evidence["warnings"].append(f"Artifact {name} has expired; its test results are unavailable.")
            continue
        size = int(artifact.get("size_in_bytes") or 0)
        if size > MAX_ARTIFACT_BYTES:
            evidence["warnings"].append(f"Artifact {name} is {size // (1024 * 1024)} MB; not downloaded.")
            continue
        target = cache_dir / f"{name}.zip"
        if not (target.is_file() and target.stat().st_size == size):
            print(f"ci-failures: downloading {name} ({size // 1024} KB)", file=sys.stderr, flush=True)
            client.download(int(artifact["id"]), target)
        collect_zip(target, evidence, environ)
    if not evidence["sources"]:
        evidence["warnings"].append("No Meridian CI test artifacts were available for this run.")
    return evidence


MAX_PR_SEARCHES = 5


def search_terms(report: dict) -> list[str]:
    """Distinctive names to look for in open pull requests: failing classes, test files and steps."""
    terms: list[str] = []
    for failure in report["tests"]:
        term = (failure.get("className") or "").rsplit(".", 1)[-1] if failure["kind"] == "dotnet" \
            else PurePosixPath(failure.get("file") or "").name
        if len(term) >= 8 and term not in terms:
            terms.append(term)
    for item in report["slices"] + report["steps"]:
        if not report["tests"] and item["name"] not in terms:
            terms.append(item["name"])
    return terms[:MAX_PR_SEARCHES]


def find_open_prs(client, terms: list[str]) -> list[dict]:
    """Open pull requests whose title, body or comments mention a term (GitHub issue search; read-only)."""
    found: dict[int, dict] = {}
    for term in terms:
        query = urllib.parse.quote(f'repo:{client.repo} is:pr is:open "{term}"')
        result = client.get(f"search/issues?q={query}&per_page=10") or {}
        for item in result.get("items", []):
            entry = found.setdefault(int(item["number"]), {"number": int(item["number"]), "title": item.get("title", ""),
                                                           "url": item.get("html_url"), "terms": []})
            entry["terms"].append(term)
    return sorted(found.values(), key=lambda entry: (-len(entry["terms"]), entry["number"]))


# ---------------------------------------------------------------------------
# Local reproduction (--run-local)
# ---------------------------------------------------------------------------


def classify_local(ci_tests: list[dict], local_tests: list[dict], outcomes: dict[str, str]) -> list[dict]:
    """Compare CI failures with a local run: reproduced, passed, skipped or not found locally."""
    rows = []
    local_failed = {t["testName"] for t in local_tests}
    for test in ci_tests:
        name = test["testName"]
        if name in local_failed:
            verdict = "reproduced"
        elif name in outcomes:
            verdict = {"passed": "passed-locally", "skipped": "skipped-locally"}.get(outcomes[name], "not-found-locally")
        else:
            verdict = "not-found-locally"
        rows.append({"testName": name, "verdict": verdict})
    return rows


def _trx_outcomes(directory: Path) -> tuple[list[dict], dict[str, str]]:
    failures: list[dict] = []
    outcomes: dict[str, str] = {}
    for file in sorted(directory.rglob("*.trx")):
        data = file.read_bytes()
        failures += parse_trx(data, file.name)
        root = ET.fromstring(data)
        for result in root.iter():
            if _tag(result) == "UnitTestResult":
                outcome = result.get("outcome", "").lower()
                outcomes[redact(result.get("testName", ""))] = {"notexecuted": "skipped"}.get(outcome, outcome)
    return failures, outcomes


def _vitest_outcomes(path: Path) -> tuple[list[dict], dict[str, str]]:
    if not path.is_file():
        return [], {}
    data = path.read_bytes()
    failures = parse_vitest(data, path.name)
    outcomes = {}
    report = json.loads(data.decode("utf-8"))
    for file_result in report.get("testResults", []):
        for assertion in file_result.get("assertionResults", []) or []:
            status = {"pending": "skipped", "skipped": "skipped", "todo": "skipped"}.get(assertion.get("status"),
                                                                                         assertion.get("status"))
            outcomes[redact(str(assertion.get("fullName") or assertion.get("title")))] = status
    return failures, outcomes


def revision_note(root: Path, run: dict | None) -> str | None:
    """Say when the local rerun tests different code from the CI run (or has uncommitted changes)."""
    if not run or not run.get("headSha"):
        return None
    head = _git(root, "rev-parse", "HEAD")
    dirty = bool(_git(root, "status", "--porcelain", "--untracked-files=no"))
    tested = str(run["headSha"])
    if head == tested:
        return ("The local checkout has uncommitted changes to tracked files; the rerun tests them, not "
                f"exactly {tested[:12]}.") if dirty else None
    relation = ("descends from" if subprocess.run(["git", "merge-base", "--is-ancestor", tested, head], cwd=root,
                                                   capture_output=True, check=False).returncode == 0
                else "does not contain")
    return (f"Local HEAD {head[:12]} {relation} the run's commit {tested[:12]}: the rerun tests different code. "
            f"To reproduce the run exactly, use a worktree at that commit "
            f"(git worktree add --detach ../ci-{tested[:8]} {tested[:12]}).")


def run_local(report: dict, root: Path, out_dir: Path, *, quiet_stdout: bool = False) -> dict:
    """Rerun each command; with quiet_stdout (JSON mode) progress and child output go to stderr."""
    out_dir.mkdir(parents=True, exist_ok=True)
    progress = sys.stderr if quiet_stdout else sys.stdout
    child_stdout = sys.stderr if quiet_stdout else None
    rows: list[dict] = []
    stamp = time.strftime("%Y%m%dT%H%M%S")
    for index, command in enumerate(report["commands"], 1):
        ci_tests = [t for t in report["tests"]
                    if (t.get("projectPath") or f"{DASHBOARD}/{t.get('file')}") == command["target"]]
        if command.get("windowsOnly") and os.name != "nt":
            print(f"\n[ci-failures {index}/{len(report['commands'])}] NOT RUN {command['target']}: WPF tests need Windows.",
                  file=progress)
            rows += [{"testName": t["testName"], "verdict": "not-run-platform"} for t in ci_tests]
            continue
        print(f"\n[ci-failures {index}/{len(report['commands'])}] {_command_line(command)}", file=progress, flush=True)
        try:
            if command["kind"] == "dotnet":
                run_id = f"ci-failures-{stamp}-{index}"
                results = out_dir / "local-results"
                argv = [sys.executable, *command["argv"][1:], "--run-id", run_id, "--results-directory", str(results)]
                code = subprocess.run(argv, cwd=root, check=False, stdout=child_stdout).returncode
                failures, outcomes = _trx_outcomes(results / run_id) if (results / run_id).is_dir() else ([], {})
            else:
                npx = shutil.which("npx") or shutil.which("npx.cmd")
                if not npx:
                    print("ci-failures: npx is not on PATH; install Node.js to rerun browser tests.", file=sys.stderr)
                    rows += [{"testName": t["testName"], "verdict": "not-run-prerequisite"} for t in ci_tests]
                    continue
                report_path = out_dir / f"vitest-{stamp}-{index}.json"
                argv = [npx, *command["argv"][1:], "--reporter=default", "--reporter=json",
                        f"--outputFile.json={report_path}"]
                code = subprocess.run(argv, cwd=root / command["cwd"], check=False, stdout=child_stdout).returncode
                failures, outcomes = _vitest_outcomes(report_path)
        except KeyboardInterrupt:
            print("ci-failures: interrupted; later reruns were not started.", file=sys.stderr)
            rows += [{"testName": t["testName"], "verdict": "interrupted"} for t in ci_tests]
            break
        except (OSError, ET.ParseError, json.JSONDecodeError) as exc:
            print(f"ci-failures: could not rerun or read results for {command['target']}: {exc}", file=sys.stderr)
            rows += [{"testName": t["testName"], "verdict": "not-run-error"} for t in ci_tests]
            continue
        classified = classify_local(ci_tests, failures, outcomes)
        if code != 0 and not failures and not outcomes:
            classified = [{"testName": t["testName"], "verdict": "local-run-failed-before-tests"} for t in ci_tests]
        rows += classified
    summary: dict[str, int] = {}
    for row in rows:
        summary[row["verdict"]] = summary.get(row["verdict"], 0) + 1
    return {"rows": rows, "summary": summary, "localHead": _git(root, "rev-parse", "HEAD") or None,
            "revisionNote": revision_note(root, report.get("run"))}


def render_reproduction(reproduction: dict) -> list[str]:
    lines = ["Local reproduction:"]
    for row in reproduction["rows"]:
        lines.append(f"  {row['verdict']:<28} {row['testName']}")
    counts = ", ".join(f"{count} {verdict}" for verdict, count in sorted(reproduction["summary"].items()))
    lines.append(f"  ({counts or 'nothing rerun'})")
    if reproduction.get("revisionNote"):
        lines.append(f"  {reproduction['revisionNote']}")
    if reproduction["summary"].get("passed-locally"):
        lines.append("  A test that failed in CI but passes here is not fixed: compare the hosted environment "
                     "(time zone, culture, Docker/PostgreSQL, ordering) before treating it as flaky.")
    return lines


# ---------------------------------------------------------------------------
# Command entry point
# ---------------------------------------------------------------------------


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "ci-failures",
        help="Failing tests from a Meridian CI run (or local artifacts) and focused commands to rerun them")
    source = parser.add_mutually_exclusive_group()
    source.add_argument("--run", help="Workflow run id")
    source.add_argument("--pr", type=int, help="Latest Meridian CI run for this pull request's head commit")
    source.add_argument("--sha", help="Latest Meridian CI run for this commit")
    source.add_argument("--branch", help="Latest Meridian CI run on this branch")
    source.add_argument("--from-dir", action="append", default=[],
                        help="Read TRX/Vitest/summary files under a local directory instead of GitHub (repeatable)")
    source.add_argument("--artifact-zip", action="append", default=[],
                        help="Read an already downloaded artifact archive instead of GitHub (repeatable)")
    parser.add_argument("--repo", help="owner/name (default: from the origin remote)")
    parser.add_argument("--include-integrations", action="store_true",
                        help="Also download the integration artifact (~65 MB) when integration-gate passed")
    parser.add_argument("--find-prs", action="store_true",
                        help="Search open pull requests that mention the failing tests or steps (read-only)")
    parser.add_argument("--run-local", action="store_true",
                        help="Rerun the focused commands here and classify each CI failure")
    parser.add_argument("--fresh", action="store_true", help="Use fresh isolated build outputs for .NET reruns")
    parser.add_argument("--json", action="store_true", help="Emit structured JSON")
    parser.add_argument("--output", help="Also write the JSON report to this git-ignored path")


def cmd_ci_failures(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        jobs: list[dict] = []
        run = None
        if args.from_dir or args.artifact_zip:
            evidence = _empty_evidence()
            for directory in args.from_dir:
                collect_dir(Path(directory).resolve(), evidence)
            for archive in args.artifact_zip:
                collect_zip(Path(archive).resolve(), evidence)
            cache_dir = repo_root / CACHE_RELATIVE / "local"
        else:
            overlap = _load_sibling("meridian_ci_failures_pr_overlap", "pr_overlap.py")
            repo = args.repo or overlap.repository_from_remote(repo_root)
            client = GitHub(repo)
            run = resolve_run(client, repo_root, args)
            jobs = (client.get(f"repos/{repo}/actions/runs/{run['id']}/jobs?per_page=100") or {}).get("jobs", [])
            cache_dir = repo_root / CACHE_RELATIVE / str(run["id"])
            evidence = fetch_evidence(client, repo_root, run, jobs, include_integrations=args.include_integrations,
                                      cache_dir=cache_dir)
        report = analyse(evidence, repo_root, run=run, jobs=jobs, fresh=args.fresh)
        if getattr(args, "find_prs", False) and report["status"] == "failed":
            if run is None:
                overlap = _load_sibling("meridian_ci_failures_pr_overlap", "pr_overlap.py")
                client = GitHub(args.repo or overlap.repository_from_remote(repo_root))
            report["searchTerms"] = search_terms(report)
            own = set((run or {}).get("pullRequests") or [])
            report["openPullRequests"] = [pr for pr in find_open_prs(client, report["searchTerms"])
                                          if pr["number"] not in own]
    except GitHubUnavailable as exc:
        print(f"ci-failures: {exc}", file=sys.stderr)
        print("ci-failures: install and authenticate the GitHub CLI (gh), or set GH_TOKEN; or pass "
              "--from-dir/--artifact-zip with artifacts you downloaded.", file=sys.stderr)
        return 3
    except (CiFailuresError, OSError, KeyError, TypeError, ValueError) as exc:
        message = str(exc)
        if "repository" in message.lower() or "remote" in message.lower():
            message += " (pass --repo owner/name)"
        print(f"ci-failures: {message}", file=sys.stderr)
        return 2

    if args.run_local and report["commands"]:
        report["reproduction"] = run_local(report, repo_root, cache_dir, quiet_stdout=args.json)
    elif args.run_local:
        print("ci-failures: no failed tests to rerun locally; see the failed steps instead.", file=sys.stderr)

    if args.output:
        target = Path(args.output)
        target = target if target.is_absolute() else repo_root / target
        relative = os.path.relpath(target, repo_root)
        tracked = subprocess.run(["git", "ls-files", "--error-unmatch", relative], cwd=repo_root,
                                 capture_output=True, check=False).returncode == 0
        if tracked:
            print(f"ci-failures: refusing to overwrite tracked file {relative}.", file=sys.stderr)
            return 2
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    elif report["status"] == "failed" and not (args.from_dir or args.artifact_zip):
        # Retain the analysis beside the cached archives so a later session can read it without GitHub.
        cache_dir.mkdir(parents=True, exist_ok=True)
        (cache_dir / "ci-failures.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")

    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print("\n".join(render(report)))
    if report.get("reproduction"):
        return 1 if report["reproduction"]["summary"].get("reproduced") else 0
    return 1 if report["status"] == "failed" else 0
