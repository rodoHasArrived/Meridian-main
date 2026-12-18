#!/usr/bin/env python3
"""Run Meridian's CI .NET test projects and report all failures.

The GitHub Actions CI lane should not stop at the first failing test project: a
single run is more useful when it identifies every broken test slice and uploads
a compact summary alongside TRX artifacts. This runner executes each configured
project, records every exit code, writes JSON/Markdown summaries, and exits
non-zero only after all projects have been attempted.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import hashlib
import shlex
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from concurrent.futures import ThreadPoolExecutor
from dataclasses import asdict, dataclass
from pathlib import Path
from threading import Lock
from typing import Sequence, TextIO

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_evidence import ANNOTATION_LIMIT, collect_trx, failed_test_annotations, failed_tests_markdown

CORE_TEST_PROJECT_PATH = "tests/Meridian.Tests/Meridian.Tests.csproj"

# xUnit runs one class serially, and WorkstationEndpointsTests was the longest unit in the roster
# while every test compiled its own route graph. Separate processes were the only way to overlap
# it. The tests now reuse compiled graphs within a process (tests/Meridian.Tests/TestHelpers/
# SharedEndpointGraph.cs); the split stays until hosted durations show it is no longer needed.
# Each fragment below names one extra process; the base shard keeps everything they leave.
WORKSTATION_ENDPOINTS_CLASS = "Meridian.Tests.Ui.WorkstationEndpointsTests"
WORKSTATION_ENDPOINTS_SPLITS = [
    ("core-ui-workstation-endpoints-map", ("MapWorkstationEndpoints_",)),
    ("core-ui-workstation-endpoints-a-c", ("A", "B", "C")),
]

# Hosted observations (seconds) are scheduling hints only. The workstation-endpoints figures
# predate shared endpoint graphs and overstate those shards until they are observed again. Filters and report order remain
# authoritative; unknown shards retain their roster order.
SHARD_DURATION_HINTS = {
    "core-ui-other": 346, "core-ui-workstation-endpoints-map": 345,
    "core-ui-workstation-endpoints": 265, "core-ui-workstation-endpoints-a-c": 215,
    "core-platform-domain-root": 161, "quantscript": 72, "core-execution-strategy": 53,
    "core-application": 49, "core-market-instruments": 42, "core-infrastructure": 36,
    "core-storage": 34, "core-remainder": 31,
}

# Roster entries without an observation still cost a process start, so they spread across
# hosted shards instead of all landing on whichever shard is momentarily lightest.
UNOBSERVED_SHARD_SECONDS = 5

# Test projects that cannot execute on the ubuntu PR lane and are exercised by the
# windows-desktop workflows instead: Meridian.Wpf.Tests compiles an empty stub off-Windows
# (EnableDefaultCompileItems=false) and Meridian.LifecycleSupervisor.Tests targets
# net10.0-windows. verify_test_project_coverage() accepts these as wired.
WINDOWS_ONLY_TEST_PROJECTS = [
    "tests/Meridian.Wpf.Tests/Meridian.Wpf.Tests.csproj",
    "tests/Meridian.LifecycleSupervisor.Tests/Meridian.LifecycleSupervisor.Tests.csproj",
    # Targets net10.0-windows, like the supervisor tests above, so it cannot run on the ubuntu
    # lane. Added with the installer work but never wired to a lane, which failed this gate.
    "tests/Meridian.Setup.Tests/Meridian.Setup.Tests.csproj",
]

# Projects that are shared support libraries, not runnable test projects.
SUPPORT_TEST_PROJECTS = {
    "tests/Meridian.ProcessTestHelper/Meridian.ProcessTestHelper.csproj",
    "tests/Meridian.TestSupport/Meridian.TestSupport.csproj",
}

def build_workstation_endpoint_shards() -> list[tuple[str, str, str]]:
    """Split WorkstationEndpointsTests by method-name prefix into disjoint process shards.

    Every split shard selects its own prefixes and excludes the prefixes of the splits before
    it. The base shard selects the class and excludes every split prefix, so a test that
    matches no prefix, including one added later, still runs exactly once.
    """
    shards: list[tuple[str, str, str]] = []
    claimed: list[str] = []
    for name, method_prefixes in WORKSTATION_ENDPOINTS_SPLITS:
        selected = [f"{WORKSTATION_ENDPOINTS_CLASS}.{prefix}" for prefix in method_prefixes]
        positive = "|".join(f"FullyQualifiedName~{fragment}" for fragment in selected)
        terms = [f"({positive})", *(f"FullyQualifiedName!~{fragment}" for fragment in claimed)]
        shards.append((name, CORE_TEST_PROJECT_PATH, "&".join(terms)))
        claimed.extend(selected)
    terms = [
        f"FullyQualifiedName~{WORKSTATION_ENDPOINTS_CLASS}",
        *(f"FullyQualifiedName!~{fragment}" for fragment in claimed),
    ]
    shards.append(("core-ui-workstation-endpoints", CORE_TEST_PROJECT_PATH, "&".join(terms)))
    return shards


DEFAULT_TEST_PROJECTS = [
    ("core-application", "tests/Meridian.Tests/Meridian.Tests.csproj", "FullyQualifiedName~Meridian.Tests.Application"),
    *build_workstation_endpoint_shards(),
    (
        "core-ui-other",
        "tests/Meridian.Tests/Meridian.Tests.csproj",
        "FullyQualifiedName~Meridian.Tests.Ui&FullyQualifiedName!~Meridian.Tests.Ui.WorkstationEndpointsTests",
    ),
    ("core-infrastructure", "tests/Meridian.Tests/Meridian.Tests.csproj", "FullyQualifiedName~Meridian.Tests.Infrastructure"),
    ("core-storage", "tests/Meridian.Tests/Meridian.Tests.csproj", "FullyQualifiedName~Meridian.Tests.Storage"),
    ("core-data", "tests/Meridian.Tests/Meridian.Tests.csproj", "FullyQualifiedName~Meridian.Tests.DataIntegration"),
    (
        "core-execution-strategy",
        "tests/Meridian.Tests/Meridian.Tests.csproj",
        (
            "FullyQualifiedName~Meridian.Tests.Execution|FullyQualifiedName~Meridian.Tests.Strategies|"
            "FullyQualifiedName~Meridian.Tests.Backfill|FullyQualifiedName~Meridian.Tests.SecurityMaster"
        ),
    ),
    (
        "core-market-instruments",
        "tests/Meridian.Tests/Meridian.Tests.csproj",
        (
            "FullyQualifiedName~Meridian.Tests.Integration|FullyQualifiedName~Meridian.Tests.PortfolioRecords|"
            "FullyQualifiedName~Meridian.Tests.Credentials|FullyQualifiedName~Meridian.Tests.Commodities|"
            "FullyQualifiedName~Meridian.Tests.CertificatesOfDeposit|FullyQualifiedName~Meridian.Tests.CryptoCurrency|"
            "FullyQualifiedName~Meridian.Tests.Deposits|FullyQualifiedName~Meridian.Tests.MoneyMarketFunds|"
            "FullyQualifiedName~Meridian.Tests.Entities|FullyQualifiedName~Meridian.Tests.Futures|"
            "FullyQualifiedName~Meridian.Tests.Options|FullyQualifiedName~Meridian.Tests.Equity|"
            "FullyQualifiedName~Meridian.Tests.FixedIncome|FullyQualifiedName~Meridian.Tests.FxSpot"
        ),
    ),
    (
        "core-platform-domain-root",
        "tests/Meridian.Tests/Meridian.Tests.csproj",
        (
            "FullyQualifiedName~Meridian.Tests.Pipeline|FullyQualifiedName~Meridian.Tests.Platform|"
            "FullyQualifiedName~Meridian.Tests.ProviderSdk|FullyQualifiedName~Meridian.Tests.Providers|"
            "FullyQualifiedName~Meridian.Tests.Monitoring|FullyQualifiedName~Meridian.Tests.FinancialOperations|"
            "FullyQualifiedName~Meridian.Tests.Ledger|FullyQualifiedName~Meridian.Tests.Core|"
            "FullyQualifiedName~Meridian.Tests.Domain|FullyQualifiedName~Meridian.Tests.Models|"
            "FullyQualifiedName~Meridian.Tests.Reconciliation|FullyQualifiedName~Meridian.Tests.Treasury|"
            "FullyQualifiedName~Meridian.Tests.Instruments|FullyQualifiedName~Meridian.Tests.Contracts|"
            "FullyQualifiedName~Meridian.Tests.Risk|FullyQualifiedName~Meridian.Tests.Config|"
            "FullyQualifiedName~Meridian.Tests.Architecture|FullyQualifiedName~Meridian.Tests.Workflow|"
            "FullyQualifiedName~Meridian.Tests.Services|FullyQualifiedName~Meridian.Tests.Derivatives|"
            "FullyQualifiedName~Meridian.Tests.Indicators|FullyQualifiedName~Meridian.Tests.AssetOperations|"
            "FullyQualifiedName~Meridian.Tests.ReferenceData|FullyQualifiedName~Meridian.Tests.Identity|"
            "FullyQualifiedName~Meridian.Tests.Wpf|FullyQualifiedName~Meridian.Tests.Compliance|"
            "FullyQualifiedName~Meridian.Tests.Serialization|FullyQualifiedName~Meridian.Tests.TradingCalendarTests|"
            "FullyQualifiedName~Meridian.Tests.CronExpressionParserTests|FullyQualifiedName~Meridian.Tests.SymbolSearch|"
            "FullyQualifiedName~Meridian.Tests.OrderEventPayloadTests|FullyQualifiedName~Meridian.Tests.MarketDepthCollectorTests|"
            "FullyQualifiedName~Meridian.Tests.CliModeResolverTests|FullyQualifiedName~Meridian.Tests.OptionContractSpecTests|"
            "FullyQualifiedName~Meridian.Tests.L3OrderBookCollectorTests|FullyQualifiedName~Meridian.Tests.OptionQuoteTests|"
            "FullyQualifiedName~Meridian.Tests.GreeksSnapshotTests|FullyQualifiedName~Meridian.Tests.TradeDataCollectorTests|"
            "FullyQualifiedName~Meridian.Tests.OptionTradeTests|FullyQualifiedName~Meridian.Tests.OptionChainSnapshotTests|"
            "FullyQualifiedName~Meridian.Tests.GracefulShutdownTests|FullyQualifiedName~Meridian.Tests.OpenInterestUpdateTests|"
            "FullyQualifiedName~Meridian.Tests.LiveDataAccessTests|FullyQualifiedName~Meridian.Tests.FilePermissionsServiceTests|"
            "FullyQualifiedName~Meridian.Tests.TradeModelTests|FullyQualifiedName~Meridian.Tests.BboQuotePayloadTests|"
            "FullyQualifiedName~Meridian.Tests.OrderBookLevelTests|FullyQualifiedName~Meridian.Tests.AlpacaQuoteRoutingTests|"
            "FullyQualifiedName~Meridian.Tests.PrometheusMetricsTests|FullyQualifiedName~Meridian.Tests.SessionStatsCollectorTests|"
            "FullyQualifiedName~Meridian.Tests.QuoteCollectorTests|FullyQualifiedName~Meridian.Tests.StatementReconciliationServiceTests|"
            "FullyQualifiedName~Meridian.Tests.WebSocketResiliencePolicyTests|FullyQualifiedName~Meridian.Tests.CompositePublisherTests|"
            "FullyQualifiedName~Meridian.Tests.ConnectionRetryIntegrationTests|FullyQualifiedName~Meridian.Tests.FilePermissionsDiagnosticTests|"
            "FullyQualifiedName~Meridian.Tests.WebSocketHeartbeatTests|FullyQualifiedName~Meridian.Tests.PrometheusMetricsUpdaterTests|"
            "FullyQualifiedName~Meridian.Tests.ExponentialBackoffTests|FullyQualifiedName~Meridian.Tests.CircuitBreakerTests"
        ),
    ),
    (
        "core-reporting",
        "tests/Meridian.Tests/Meridian.Tests.csproj",
        "FullyQualifiedName~Meridian.Tests.Reporting",
    ),
    ("storage-unit", "tests/Meridian.Storage.Tests/Meridian.Storage.Tests.csproj", None),
    ("execution-unit", "tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj", None),
    ("contracts-unit", "tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj", None),
    ("core-unit", "tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj", None),
    ("demo", "tests/Meridian.Demo.Tests/Meridian.Demo.Tests.csproj", None),
    ("rehearsal", "tests/Meridian.Rehearsal.Tests/Meridian.Rehearsal.Tests.csproj", None),
    ("fsharp", "tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj", None),
    ("ui", "tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj", None),
    ("backtesting", "tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj", None),
    ("directlending", "tests/Meridian.DirectLending.Tests/Meridian.DirectLending.Tests.csproj", None),
    ("fundstructure", "tests/Meridian.FundStructure.Tests/Meridian.FundStructure.Tests.csproj", None),
    ("quantscript", "tests/Meridian.QuantScript.Tests/Meridian.QuantScript.Tests.csproj", None),
    ("optimization", "tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj", None),
    ("connectivity-fix", "tests/Meridian.Connectivity.Fix.Tests/Meridian.Connectivity.Fix.Tests.csproj", None),
    ("designmodules", "tests/Meridian.DesignModules.Tests/Meridian.DesignModules.Tests.csproj", None),
    ("lifecycle", "tests/Meridian.Lifecycle.Tests/Meridian.Lifecycle.Tests.csproj", None),
]

_POSITIVE_FILTER_PREFIX = re.compile(r"(?<!!)FullyQualifiedName~([A-Za-z0-9_.]+)")


def build_core_remainder_filter(projects: Sequence[tuple[str, str, str | None]]) -> str:
    """Build a catch-all filter for Meridian.Tests namespaces no explicit core shard matches.

    The shard roster is a hand-maintained whitelist; before this remainder existed, a test
    namespace that matched no shard fragment (Meridian.Tests.Reporting was one) silently
    never ran on the PR lane. The remainder shard executes everything in Meridian.Tests
    minus the prefixes already claimed by the explicit core shards, so a newly created
    namespace runs automatically instead of being skipped.
    """
    excluded: list[str] = []
    seen: set[str] = set()
    for _, path, filter_expression in projects:
        if path != CORE_TEST_PROJECT_PATH or not filter_expression:
            continue
        for prefix in _POSITIVE_FILTER_PREFIX.findall(filter_expression):
            if prefix not in seen:
                seen.add(prefix)
                excluded.append(prefix)

    # The operator is "contains": a fragment that contains a shorter excluded fragment is
    # already excluded by it, so shards split inside one namespace add no terms here.
    minimal = [
        prefix for prefix in excluded
        if not any(other != prefix and other in prefix for other in excluded)
    ]

    terms = ["FullyQualifiedName~Meridian.Tests"]
    terms.extend(f"FullyQualifiedName!~{prefix}" for prefix in sorted(minimal))
    return "&".join(terms)


DEFAULT_TEST_PROJECTS.append(
    ("core-remainder", CORE_TEST_PROJECT_PATH, build_core_remainder_filter(DEFAULT_TEST_PROJECTS))
)


def discover_test_project_paths(repo_root: Path) -> list[str]:
    tests_dir = repo_root / "tests"
    paths: list[str] = []
    for pattern in ("*/*.csproj", "*/*.fsproj"):
        for project_file in sorted(tests_dir.glob(pattern)):
            paths.append(project_file.relative_to(repo_root).as_posix())
    return paths


def verify_test_project_coverage(repo_root: Path, projects: Sequence["TestProject"]) -> list[str]:
    """Return the tests/* projects that no CI lane runs.

    Every runnable project under tests/ must be either in the shard roster (this lane) or in
    WINDOWS_ONLY_TEST_PROJECTS (the windows-desktop lane). Anything else is a silent coverage
    gap — exactly how four whole test projects previously never ran on pull requests.
    """
    wired = {project.path for project in projects}
    wired.update(WINDOWS_ONLY_TEST_PROJECTS)
    return [
        path
        for path in discover_test_project_paths(repo_root)
        if path not in wired and path not in SUPPORT_TEST_PROJECTS
    ]


@dataclass(frozen=True)
class TestProject:
    name: str
    path: str
    filter_expression: str | None = None


@dataclass(frozen=True)
class TestResult:
    name: str
    path: str
    exit_code: int
    command: list[str]
    duration_seconds: float = 0.0
    log_path: str | None = None
    evidence: dict | None = None
    evidence_error: str | None = None

    @property
    def status(self) -> str:
        return "passed" if self.exit_code == 0 else "failed"


def positive_integer(value: str) -> int:
    try:
        parsed = int(value)
    except ValueError as exc:
        raise argparse.ArgumentTypeError("must be a positive integer") from exc
    if parsed < 1:
        raise argparse.ArgumentTypeError("must be a positive integer")
    return parsed


def portable_isolation_key(value: str) -> str:
    reserved = {"con", "prn", "aux", "nul"}
    reserved.update(f"{prefix}{number}" for prefix in ("com", "lpt") for number in range(1, 10))
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,79}", value) or value.casefold() in reserved:
        raise argparse.ArgumentTypeError("isolation key must be a portable name of 1-80 letters, digits, '-' or '_'")
    return value


def parse_shard(value: str) -> tuple[int, int] | None:
    """Parse INDEX/TOTAL (1-based). An empty value selects the complete roster."""
    if not value:
        return None
    match = re.fullmatch(r"([1-9][0-9]*)/([1-9][0-9]*)", value)
    if not match or int(match.group(1)) > int(match.group(2)):
        raise argparse.ArgumentTypeError("shard must be INDEX/TOTAL with 1 <= INDEX <= TOTAL")
    return int(match.group(1)), int(match.group(2))


def partition_projects(projects: Sequence["TestProject"], total: int) -> list[list["TestProject"]]:
    """Split the roster into `total` disjoint groups that together contain every entry once.

    Assignment depends only on the roster and its duration hints, so every hosted shard
    computes the same partition independently. Longest entries are placed first on the
    lightest group; ties keep roster order and the lowest group. Groups retain roster order.
    """
    if total < 1:
        raise ValueError("total must be a positive integer")
    order = {project.name: position for position, project in enumerate(projects)}
    weights = {
        project.name: SHARD_DURATION_HINTS.get(project.name, UNOBSERVED_SHARD_SECONDS)
        for project in projects
    }
    groups: list[list[TestProject]] = [[] for _ in range(total)]
    loads = [0] * total
    for project in sorted(projects, key=lambda p: (-weights[p.name], order[p.name])):
        target = loads.index(min(loads))
        groups[target].append(project)
        loads[target] += weights[project.name]
    return [sorted(group, key=lambda p: order[p.name]) for group in groups]


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Run Meridian .NET CI test projects with aggregate reporting.")
    parser.add_argument("--configuration", default="Release", help="dotnet test configuration.")
    parser.add_argument(
        "--isolation-key", type=portable_isolation_key,
        help="Use this portable build-isolation key for every build and test invocation.",
    )
    parser.add_argument(
        "--max-parallel",
        type=positive_integer,
        default=os.environ.get("MERIDIAN_CI_TEST_MAX_PARALLEL", "1"),
        help="Maximum concurrent test processes (MERIDIAN_CI_TEST_MAX_PARALLEL; default: 1). Tests start after builds finish.",
    )
    parser.add_argument(
        "--filter",
        default="Category!=Integration&Category!=Performance",
        help="dotnet test filter expression.",
    )
    parser.add_argument(
        "--results-dir",
        default="artifacts/test-results/dotnet",
        help="Directory where TRX files and summaries should be written.",
    )
    parser.add_argument(
        "--summary-output",
        default="artifacts/test-results/dotnet/ci-dotnet-test-summary.md",
        help="Markdown summary output path.",
    )
    parser.add_argument(
        "--json-output",
        default="artifacts/test-results/dotnet/ci-dotnet-test-summary.json",
        help="JSON summary output path.",
    )
    parser.add_argument(
        "--project",
        action="append",
        default=[],
        metavar="NAME=PATH",
        help="Override/default-add a test project entry. Repeatable; when present, replaces defaults.",
    )
    parser.add_argument(
        "--shard",
        type=parse_shard,
        default=os.environ.get("MERIDIAN_CI_DOTNET_SHARD", ""),
        metavar="INDEX/TOTAL",
        help=(
            "Run one deterministic slice of the default roster (MERIDIAN_CI_DOTNET_SHARD). "
            "The TOTAL slices are disjoint and together run every roster entry once."
        ),
    )
    parser.add_argument("--dry-run", action="store_true", help="Print commands and write summaries without running tests.")
    return parser.parse_args()


def parse_project_entries(entries: Sequence[str]) -> list[TestProject]:
    if not entries:
        projects = [TestProject(name=name, path=path, filter_expression=filter_expression) for name, path, filter_expression in DEFAULT_TEST_PROJECTS]
        validate_project_names(projects)
        return projects

    projects: list[TestProject] = []
    for entry in entries:
        if "=" not in entry:
            raise ValueError(f"Project entry '{entry}' must use NAME=PATH format.")
        name, path = entry.split("=", 1)
        name = name.strip()
        path = path.strip()
        if not name or not path:
            raise ValueError(f"Project entry '{entry}' must include non-empty NAME and PATH values.")
        projects.append(TestProject(name=name, path=path))
    validate_project_names(projects)
    return projects


def validate_project_names(projects: Sequence[TestProject]) -> None:
    """Require portable, unique directory names before starting any processes."""
    reserved = {"con", "prn", "aux", "nul"}
    reserved.update(f"{prefix}{number}" for prefix in ("com", "lpt") for number in range(1, 10))
    seen: set[str] = set()
    for project in projects:
        name = project.name
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}", name) or name.casefold() in reserved:
            raise ValueError(f"Project name '{name}' must be a safe directory name of 1-64 letters, digits, '-' or '_'.")
        if name.casefold() in seen:
            raise ValueError(f"Duplicate project name '{name}'; each shard needs a unique output directory.")
        seen.add(name.casefold())


def combine_filters(base_filter: str, project_filter: str | None) -> str:
    if not project_filter:
        return base_filter
    if not base_filter:
        return project_filter
    return f"({base_filter})&({project_filter})"


def build_dotnet_test_command(
    project: TestProject,
    *,
    configuration: str,
    test_filter: str,
    results_dir: Path,
    isolation_key: str | None = None,
) -> list[str]:
    combined_filter = combine_filters(test_filter, project.filter_expression)
    return [
        "dotnet",
        "test",
        project.path,
        "-c",
        configuration,
        "--no-restore",
        "--no-build",
        "--filter",
        combined_filter,
        # Abort and identify a hung test rather than letting the whole CI job wall-clock out.
        # xunit.runner.json's longRunningTestSeconds only warns; blame-hang actively terminates
        # the test host after the timeout and emits a sequence file naming the offending test.
        # Mirrors the full-coverage lane in .github/workflows/ci.yml.
        "--blame-hang",
        "--blame-hang-timeout",
        "10m",
        "--logger",
        f"trx;LogFilePrefix={project.name}",
        "--results-directory",
        str(results_dir),
        "/p:EnableWindowsTargeting=true",
        *build_isolation_properties(isolation_key),
    ]


def build_isolation_properties(isolation_key: str | None) -> list[str]:
    if isolation_key is None:
        return []
    return [f"/p:MeridianBuildIsolationKey={portable_isolation_key(isolation_key)}"]


def build_dotnet_build_command(
    project: TestProject,
    *,
    configuration: str,
    isolation_key: str | None = None,
) -> list[str]:
    return [
        "dotnet",
        "build",
        project.path,
        "-c",
        configuration,
        "--no-restore",
        "/p:EnableWindowsTargeting=true",
        *build_isolation_properties(isolation_key),
    ]


def get_unique_build_projects(projects: Sequence[TestProject]) -> list[TestProject]:
    seen_paths: set[str] = set()
    unique_projects: list[TestProject] = []
    for project in projects:
        if project.path in seen_paths:
            continue
        seen_paths.add(project.path)
        unique_projects.append(project)
    return unique_projects


def write_build_solution_filter(
    projects: Sequence[TestProject], *, repo_root: Path, filter_path: Path,
) -> None:
    """Select Release build roots, retaining normal project-reference traversal."""
    solution_path = (repo_root / "Meridian.sln").resolve()
    solution_text = solution_path.read_text(encoding="utf-8-sig")
    solution_projects = {
        path.replace("\\", "/"): (path, project_id)
        for path, project_id in re.findall(
            r'^Project\("[^"]+"\)\s*=\s*"[^"]+",\s*"([^"]+)",\s*"([^"]+)"',
            solution_text, re.MULTILINE,
        )
    }
    selected_paths = []
    for project in get_unique_build_projects(projects):
        solution_project = solution_projects.get(project.path.replace("\\", "/"))
        if solution_project is None:
            raise ValueError(f"Default test project is missing from Meridian.sln: {project.path}")
        solution_project_path, project_id = solution_project
        for mapping in ("ActiveCfg", "Build.0"):
            values = re.findall(
                rf'^\s*{re.escape(project_id)}\.Release\|Any CPU\.{re.escape(mapping)}\s*=\s*([^\r\n]+)',
                solution_text, re.MULTILINE,
            )
            if [value.strip() for value in values] != ["Release|Any CPU"]:
                raise ValueError(
                    f"Default test project requires Release|Any CPU.{mapping} = Release|Any CPU "
                    f"in Meridian.sln: {project.path}"
                )
        selected_paths.append(solution_project_path)

    # MSBuild resolves the solution relative to the filter, and project entries relative
    # to the solution. Keep the latter exactly as declared in Meridian.sln.
    try:
        relative_solution = os.path.relpath(solution_path, filter_path.resolve().parent)
    except ValueError:
        # A custom results directory can live on another Windows drive.
        relative_solution = str(solution_path)
    filter_path.parent.mkdir(parents=True, exist_ok=True)
    filter_path.write_text(json.dumps({
        "solution": {"path": relative_solution, "projects": selected_paths},
    }, indent=2) + "\n", encoding="utf-8")


def print_console_safe(text: str, *, file: TextIO | None = None) -> None:
    """Display diagnostics in the console's encoding without changing UTF-8 log artifacts."""
    stream = file if file is not None else sys.stdout
    encoding = getattr(stream, "encoding", None)
    if encoding:
        text = text.encode(encoding, errors="backslashreplace").decode(encoding)
    print(text, file=stream, flush=True)


def run_default_build(
    projects: Sequence[TestProject], *, repo_root: Path, configuration: str,
    results_dir: Path, dry_run: bool, isolation_key: str | None = None,
) -> TestResult:
    """Build all default roots once, streaming output to a persistent log."""
    filter_path = results_dir.resolve() / "ci-dotnet-test-build.slnf"
    log_path = filter_path.parent / "dotnet-build.log"
    project = TestProject("default-roster", str(filter_path))
    command = build_dotnet_build_command(project, configuration=configuration, isolation_key=isolation_key)
    print(f"Starting default test build; log: {log_path}", flush=True)
    print(" ".join(command), flush=True)
    started = time.perf_counter()
    try:
        log_path.parent.mkdir(parents=True, exist_ok=True)
        with log_path.open("w", encoding="utf-8") as log:
            log.write(" ".join(command) + "\n")
            log.flush()
            try:
                write_build_solution_filter(projects, repo_root=repo_root, filter_path=filter_path)
                if dry_run:
                    exit_code = 0
                else:
                    completed = subprocess.run(command, check=False, stdout=log, stderr=subprocess.STDOUT)
                    exit_code = completed.returncode
            except (OSError, ValueError) as exc:
                log.write(f"Unable to prepare or launch default test build: {exc}\n")
                exit_code = 127
    except OSError as exc:
        print(f"Unable to prepare build log: {exc}", file=sys.stderr, flush=True)
        exit_code = 127
    duration = round(time.perf_counter() - started, 3)
    result = TestResult(f"build:{project.name}", project.path, exit_code, command, duration, str(log_path))
    print(f"Finished default test build: {result.status} (exit {exit_code}, {duration:.3f}s)", flush=True)
    if exit_code != 0:
        print(f"Last 16 KiB of {log_path}:", flush=True)
        try:
            with log_path.open("rb") as log:
                log.seek(0, os.SEEK_END)
                log.seek(max(0, log.tell() - 16 * 1024))
                print_console_safe(log.read(16 * 1024).decode("utf-8", errors="replace"))
        except OSError as exc:
            print(f"Unable to read build log: {exc}", file=sys.stderr, flush=True)
    return result


def run_builds(
    projects: Sequence[TestProject],
    *,
    configuration: str,
    dry_run: bool,
    isolation_key: str | None = None,
) -> list[TestResult]:
    results: list[TestResult] = []
    for project in get_unique_build_projects(projects):
        command = build_dotnet_build_command(project, configuration=configuration, isolation_key=isolation_key)
        print(f"::group::dotnet build {project.path}", flush=True)
        print(" ".join(command), flush=True)
        started = time.perf_counter()
        if dry_run:
            exit_code = 0
        else:
            try:
                completed = subprocess.run(command, check=False)
                exit_code = completed.returncode
            except OSError as exc:
                print(f"Unable to launch build: {exc}", file=sys.stderr, flush=True)
                exit_code = 127
        print(f"::endgroup::", flush=True)
        results.append(TestResult(
            f"build:{project.name}", project.path, exit_code, command,
            duration_seconds=round(time.perf_counter() - started, 3),
        ))
    return results


def run_tests(
    projects: Sequence[TestProject],
    *,
    configuration: str,
    test_filter: str,
    results_dir: Path,
    dry_run: bool,
    max_parallel: int = 1,
    properties: Sequence[str] = (),
    isolation_key: str | None = None,
) -> list[TestResult]:
    if max_parallel < 1:
        raise ValueError("max_parallel must be a positive integer")
    validate_project_names(projects)
    output_lock = Lock()

    def run_project(project: TestProject) -> TestResult:
        shard_dir = (results_dir / project.name).resolve()
        log_path = shard_dir / "dotnet-test.log"
        command = build_dotnet_test_command(
            project,
            configuration=configuration,
            test_filter=test_filter,
            results_dir=shard_dir,
            isolation_key=isolation_key,
        )
        command.extend(properties)
        filter_index = command.index("--filter") if "--filter" in command else -1
        if filter_index >= 0 and not command[filter_index + 1]:
            del command[filter_index:filter_index + 2]
        with output_lock:
            print(f"Starting {project.name}; log: {log_path}", flush=True)
            if dry_run:
                print(" ".join(command), flush=True)
        started = time.perf_counter()
        error: str | None = None
        try:
            shard_dir.mkdir(parents=True, exist_ok=True)
            if not dry_run:
                # Never accept evidence left by an earlier invocation of this shard.
                for stale in shard_dir.glob("*.trx"):
                    stale.unlink()
            # Fixture data is isolated outside uploaded results and removed after exit.
            temp_root = str(Path(tempfile.gettempdir()).resolve())
            if os.name == "nt" and not temp_root.startswith("\\\\?\\"):
                temp_root = (
                    "\\\\?\\UNC\\" + temp_root[2:]
                    if temp_root.startswith("\\\\") else "\\\\?\\" + temp_root
                )
            with tempfile.TemporaryDirectory(prefix=f"meridian-ci-{project.name}-", dir=temp_root) as temporary_dir:
                child_env = os.environ.copy()
                child_temp = str(Path(temporary_dir).resolve())
                if os.name == "nt":
                    # Keep Python's extended path for long-name cleanup, while application
                    # URI, drive and relative-path APIs receive a normal Windows path.
                    if child_temp.startswith("\\\\?\\UNC\\"):
                        child_temp = "\\\\" + child_temp[8:]
                    elif child_temp.startswith("\\\\?\\"):
                        child_temp = child_temp[4:]
                child_env.update({name: child_temp for name in ("TMPDIR", "TMP", "TEMP")})
                # Send output straight to disk: a long-running/noisy shard must not consume
                # unbounded memory or interleave GitHub workflow commands with another shard.
                with log_path.open("w", encoding="utf-8") as log:
                    log.write(" ".join(command) + "\n")
                    log.flush()
                    if dry_run:
                        exit_code = 0
                    else:
                        try:
                            completed = subprocess.run(
                                command, check=False, stdout=log, stderr=subprocess.STDOUT, env=child_env,
                            )
                            exit_code = completed.returncode
                        except OSError as exc:
                            log.write(f"Unable to launch test process: {exc}\n")
                            exit_code = 127
        except OSError as exc:
            error = f"Unable to prepare or clean shard output: {exc}"
            exit_code = 127
        evidence = None
        evidence_error = None
        if not dry_run:
            try:
                evidence = collect_trx(shard_dir, project.name)
                if evidence["counts"]["failed"] or evidence["counts"]["other"]:
                    exit_code = exit_code or 1
            except (ValueError, OSError, ET.ParseError) as exc:
                evidence_error = f"Invalid test evidence: {exc}"
                exit_code = exit_code or 1
                print(evidence_error, file=sys.stderr, flush=True)
        duration = round(time.perf_counter() - started, 3)
        result = TestResult(project.name, project.path, exit_code, command, duration, str(log_path), evidence, evidence_error)
        with output_lock:
            print(f"Finished {project.name}: {result.status} (exit {exit_code}, {duration:.3f}s)", flush=True)
            if error:
                print(error, file=sys.stderr, flush=True)
            elif exit_code != 0:
                failures = (evidence or {}).get("failedTests", [])
                if failures and os.environ.get("GITHUB_ACTIONS") == "true":
                    # Shards share one step, so cap annotations across the run, not per shard.
                    budget = ANNOTATION_LIMIT - annotations_emitted[0]
                    lines = failed_test_annotations(failures, total=evidence["counts"]["failed"],
                                                    limit=max(budget, 0))
                    for line in lines:
                        print_console_safe(line)
                    annotations_emitted[0] += len(lines)
                print(f"Last 16 KiB of {log_path}:", flush=True)
                try:
                    with log_path.open("rb") as log:
                        log.seek(0, os.SEEK_END)
                        log.seek(max(0, log.tell() - 16 * 1024))
                        print_console_safe(log.read(16 * 1024).decode("utf-8", errors="replace"))
                except OSError as exc:
                    print(f"Unable to read shard log: {exc}", file=sys.stderr, flush=True)
        return result

    annotations_emitted = [0]
    # Start long shards first when parallel; local sequential runs retain their order.
    # Every submitted shard runs, including after another process fails to launch.
    scheduled = sorted(projects, key=lambda p: -SHARD_DURATION_HINTS.get(p.name, 0)) if max_parallel > 1 else projects
    with ThreadPoolExecutor(max_workers=max_parallel) as executor:
        by_name = {result.name: result for result in executor.map(run_project, scheduled)}
    return [by_name[project.name] for project in projects]


def write_summaries(
    results: Sequence[TestResult], *, summary_output: Path, json_output: Path,
    build_results: Sequence[TestResult] = (),
    test_duration_seconds: float | None = None,
    shard: tuple[int, int] | None = None,
) -> None:
    summary_output.parent.mkdir(parents=True, exist_ok=True)
    json_output.parent.mkdir(parents=True, exist_ok=True)

    failed = [result for result in results if result.exit_code != 0]
    payload = {
        "total": len(results),
        "passed": len(results) - len(failed),
        "failed": len(failed),
        "results": [asdict(result) | {"status": result.status} for result in results],
    }
    identities = sorted(f"{r.path}|{identity}" for r in results if r.evidence
                        for identity in r.evidence["testIdentities"])
    payload.update({
        "counts": {key: sum(r.evidence["counts"][key] for r in results if r.evidence)
                   for key in ("passed", "failed", "skipped", "other")},
        "testIdentityDigest": hashlib.sha256(json.dumps(identities, ensure_ascii=True).encode()).hexdigest() if identities else None,
        "testSeconds": test_duration_seconds,
        "commitSha": os.environ.get("GITHUB_SHA"), "runId": os.environ.get("GITHUB_RUN_ID"),
        "runAttempt": os.environ.get("GITHUB_RUN_ATTEMPT"),
        "cacheHit": os.environ.get("MERIDIAN_DEPENDENCY_CACHE_HIT", "not reported"),
        "queueSeconds": None,
        "shard": {"index": shard[0], "total": shard[1]} if shard else None,
    })
    if build_results:
        # Keep successful test totals and results compatible with artifact consumers.
        payload["build_results"] = [asdict(result) | {"status": result.status} for result in build_results]
    json_output.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    lines = [
        "### .NET CI test project summary",
        "",
        f"- Total projects: {payload['total']}",
        f"- Passed: {payload['passed']}",
        f"- Failed: {payload['failed']}",
        "",
        f"- Tests: {json.dumps(payload['counts'])}",
        f"- Run attempt: {payload['runAttempt'] or 'local'}; cache hit: {payload['cacheHit']}",
        "- Queue time is reported separately by ci-metrics.py from completed Actions jobs.",
        "",
        "| Shard | Project | Status | Exit code | Duration (s) | Passed / failed / skipped | Log |",
        "| --- | --- | --- | ---: | ---: | --- | --- |",
    ]
    for result in results:
        icon = "✅" if result.exit_code == 0 else "❌"
        log = f"`{result.log_path}`" if result.log_path else "—"
        counts = result.evidence["counts"] if result.evidence else {}
        lines.append(
            f"| `{result.name}` | `{result.path}` | {icon} {result.status} | "
            f"{result.exit_code} | {result.duration_seconds:.3f} | "
            f"{counts.get('passed', '?')} / {counts.get('failed', '?')} / {counts.get('skipped', '?')} | {log} |"
        )
    failures = [f | {"trx": f"{r.name}/{f['trx']}"} for r in results if r.evidence for f in r.evidence.get("failedTests", [])]
    if failures:
        lines.extend(["", *failed_tests_markdown(
            failures, total=sum(r.evidence["counts"]["failed"] for r in results if r.evidence))])
    lines.extend(["", "#### Reproduce (after restore/build)", ""])
    for result in results:
        # list2cmdline targets the Windows argv parser, not a shell: filters containing
        # &, |, parentheses and logger semicolons need PowerShell literal quoting.
        shell = "powershell" if os.name == "nt" else "sh"
        command = ("& " + " ".join("'" + arg.replace("'", "''") + "'" for arg in result.command)
                   if os.name == "nt" else shlex.join(result.command))
        lines.extend([f"{result.name}: {result.evidence_error or result.status}", "", f"```{shell}", command, "```", ""])
    if build_results:
        lines.extend(["", "#### Build evidence", "", "| Build | Status | Duration (s) | Log |",
                      "| --- | --- | ---: | --- |"])
        for result in build_results:
            lines.append(
                f"| `{result.name}` | {result.status} | {result.duration_seconds:.3f} | `{result.log_path}` |"
            )
    summary_output.write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> int:
    args = parse_args()
    try:
        projects = parse_project_entries(args.project)
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    # Only enforce wiring completeness for the default roster: --project overrides are
    # deliberate narrow runs (e.g. the targeted-test workflow).
    if not args.project:
        repo_root = Path(__file__).resolve().parents[3]
        unwired = verify_test_project_coverage(repo_root, projects)
        if unwired:
            print("Test projects not wired to any CI lane:", file=sys.stderr)
            for path in unwired:
                print(f"- {path}", file=sys.stderr)
            print(
                "Add each project to DEFAULT_TEST_PROJECTS (ubuntu lane) or "
                "WINDOWS_ONLY_TEST_PROJECTS (windows-desktop lane) in "
                "build/scripts/ci/run-dotnet-ci-tests.py.",
                file=sys.stderr,
            )
            return 2

    shard = getattr(args, "shard", None)
    if shard is not None:
        if args.project:
            print("--shard selects from the default roster and cannot be combined with --project.", file=sys.stderr)
            return 2
        # Coverage wiring above was checked against the complete roster; only then narrow it.
        projects = partition_projects(projects, shard[1])[shard[0] - 1]
        print(f"Shard {shard[0]}/{shard[1]}: {', '.join(project.name for project in projects) or 'no roster entries'}", flush=True)
        if not projects:
            print("Shard count exceeds the roster; this shard would prove nothing.", file=sys.stderr)
            return 2

    results_dir = Path(args.results_dir)
    use_group_build = not args.project and args.configuration == "Release"
    if not use_group_build:
        # Overrides may target projects or configurations absent from Meridian.sln.
        build_results = run_builds(projects, configuration=args.configuration, dry_run=args.dry_run,
                                   isolation_key=getattr(args, "isolation_key", None))
    else:
        group_result = run_default_build(
            projects, repo_root=repo_root, configuration=args.configuration,
            results_dir=results_dir, dry_run=args.dry_run,
            isolation_key=getattr(args, "isolation_key", None),
        )
        build_results = [group_result]
        if group_result.exit_code != 0:
            print("Default test build failed; building each project once for diagnostics.", file=sys.stderr)
            # Diagnostic retries cannot turn the original failure green or permit tests.
            build_results.extend(run_builds(projects, configuration=args.configuration, dry_run=args.dry_run,
                                            isolation_key=getattr(args, "isolation_key", None)))
    build_failures = [result for result in build_results if result.exit_code != 0]
    if build_failures:
        write_summaries(build_results, summary_output=Path(args.summary_output), json_output=Path(args.json_output),
                        shard=shard)
        print("Failing .NET test project builds:", file=sys.stderr)
        for result in build_failures:
            print(f"- {result.name}: {result.path} exited {result.exit_code}", file=sys.stderr)
        return 1

    test_started = time.perf_counter()
    results = run_tests(
        projects,
        configuration=args.configuration,
        test_filter=args.filter,
        results_dir=results_dir,
        dry_run=args.dry_run,
        max_parallel=args.max_parallel,
        isolation_key=getattr(args, "isolation_key", None),
    )
    write_summaries(
        results, summary_output=Path(args.summary_output), json_output=Path(args.json_output),
        build_results=build_results if use_group_build else (),
        test_duration_seconds=time.perf_counter() - test_started,
        shard=shard,
    )

    failed = [result for result in results if result.exit_code != 0]
    if failed:
        print("Failing .NET test projects:", file=sys.stderr)
        for result in failed:
            print(f"- {result.name}: {result.path} exited {result.exit_code}", file=sys.stderr)
        return 1

    print(f"All {len(results)} .NET test projects passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
