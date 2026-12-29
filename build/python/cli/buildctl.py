#!/usr/bin/env python3
"""buildctl - Meridian build control utility.

Provides environment health checks, build diagnostics, and tooling utilities
for the Meridian project.

Usage:
    python3 build/python/cli/buildctl.py doctor [--quick] [--no-fail-on-warn] [--profile <name>] [--json]
    python3 build/python/cli/buildctl.py build --project <path> --configuration <cfg>
    python3 build/python/cli/buildctl.py test --project <path> [--filter <expr>]
    python3 build/python/cli/buildctl.py validation-status
    python3 build/python/cli/buildctl.py environment --profile fixture-only [--restore]
    python3 build/python/cli/buildctl.py validation-metrics [--summary]
    python3 build/python/cli/buildctl.py collect-debug --project <path> --configuration <cfg>
    python3 build/python/cli/buildctl.py build-profile
    python3 build/python/cli/buildctl.py validate-data --directory <dir>
    python3 build/python/cli/buildctl.py analyze-errors
    python3 build/python/cli/buildctl.py build-graph --project <path>
    python3 build/python/cli/buildctl.py fingerprint --configuration <cfg>
    python3 build/python/cli/buildctl.py env-capture <name>
    python3 build/python/cli/buildctl.py env-diff <env1> <env2>
    python3 build/python/cli/buildctl.py impact [--file <path>]... [--from-git] [--base <ref>]
    python3 build/python/cli/buildctl.py bisect --good <ref> --bad <ref>
    python3 build/python/cli/buildctl.py metrics
    python3 build/python/cli/buildctl.py history
    python3 build/python/cli/buildctl.py regen [--fix] [--docs-only]
"""

from __future__ import annotations

import argparse
import json
import os
import platform
import re
import shutil
import socket
import subprocess
import sys
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from build_profiles import prepare_profile, mark_profile_built, mark_profile_build_started, normalize_properties
import run_console

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from prerequisites import PROFILE_NAMES, check_node, check_prerequisites, check_python

# ---------------------------------------------------------------------------
# Constants
# ---------------------------------------------------------------------------

REPO_ROOT = Path(__file__).resolve().parents[3]
GREEN = "\033[0;32m"
YELLOW = "\033[1;33m"
RED = "\033[0;31m"
BLUE = "\033[0;34m"
NC = "\033[0m"

PASS = f"{GREEN}✓ pass{NC}"
WARN = f"{YELLOW}⚠ warn{NC}"
FAIL = f"{RED}✗ FAIL{NC}"
_DEFAULT_ISOLATION_RETENTION_DAYS = 14
_DEFAULT_ISOLATION_RETAIN_LATEST = 10
_DEFAULT_ISOLATION_MAX_ROOT_SIZE_MB = 4096
# `dotnet test` exits 0 when no test ran; buildctl reports that as this distinct failure.
NO_TESTS_EXECUTED_EXIT_CODE = 3
_ISOLATED_BUILD_ARTIFACT_ROOTS = ("artifacts/bin", "artifacts/obj")
_VALIDATION_LOCK_RELATIVE_PATH = ".ai/locks/validation.lock"
_VALIDATION_RUNS_RELATIVE_PATH = ".ai/validation-runs"
_CONTENTIOUS_PROCESS_NAMES = ("dotnet.exe", "MSBuild.exe", "testhost.exe", "csc.exe", "VBCSCompiler.exe")


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------


def _color(text: str, code: str) -> str:
    """Apply ANSI colour if stdout is a TTY."""
    if sys.stdout.isatty():
        return f"{code}{text}{NC}"
    return text


def _run(cmd: list[str], *, capture: bool = True) -> "subprocess.CompletedProcess[str]":
    return subprocess.run(
        cmd,
        capture_output=capture,
        text=True,
        cwd=REPO_ROOT,
    )


def _run_passthrough(cmd: list[str]) -> int:
    result = subprocess.run(
        cmd,
        cwd=REPO_ROOT,
        text=True,
    )
    return result.returncode


def _build_msbuild_args(args: argparse.Namespace) -> list[str]:
    msbuild_args = ["/p:EnableWindowsTargeting=true", "-maxcpucount:1", "/nr:false"]

    framework = getattr(args, "framework", None)
    if framework:
        msbuild_args.append(f"/p:TargetFramework={framework}")

    runtime = getattr(args, "runtime", None)
    if runtime:
        msbuild_args.extend(["-r", runtime])

    isolation_key = getattr(args, "isolation_key", None)
    if isolation_key:
        msbuild_args.append(f"/p:MeridianBuildIsolationKey={isolation_key}")

    if getattr(args, "full_wpf_build", False):
        msbuild_args.append("/p:EnableFullWpfBuild=true")

    for prop in getattr(args, "property", []) or []:
        if not prop:
            continue
        if prop.lower().startswith(("/p:", "-p:")):
            msbuild_args.append(prop)
        else:
            msbuild_args.append(f"/p:{prop}")

    return msbuild_args


def _build_serialized_msbuild_args(args: argparse.Namespace) -> list[str]:
    return [
        *_build_msbuild_args(args),
        "/p:BuildInParallel=false",
        "/p:UseSharedCompilation=false",
    ]


def _console_verbosity(args: argparse.Namespace) -> tuple[str, bool]:
    """(dotnet verbosity, concise). An explicit --verbosity or BUILD_VERBOSITY streams dotnet's own output."""
    chosen = getattr(args, "verbosity", None) or os.environ.get("BUILD_VERBOSITY") or None
    return (chosen or "normal"), chosen is None


def _have(tool: str) -> bool:
    return shutil.which(tool) is not None


def _utc_now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _safe_slug(value: str) -> str:
    slug = re.sub(r"[^a-zA-Z0-9]+", "-", value).strip("-").lower()
    return slug or "validation"


def _new_run_id(prefix: str) -> str:
    timestamp = datetime.now(timezone.utc).strftime("%Y%m%d%H%M%S")
    return f"{_safe_slug(prefix)}-{timestamp}-{uuid.uuid4().hex}"


def _write_json(path: Path, payload: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(f".{path.name}.{uuid.uuid4().hex}.tmp")
    try:
        temporary.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def _validation_lock_path(repo_root: Path | None = None) -> Path:
    return (repo_root or REPO_ROOT) / _VALIDATION_LOCK_RELATIVE_PATH


def _validation_runs_dir(repo_root: Path | None = None) -> Path:
    return (repo_root or REPO_ROOT) / _VALIDATION_RUNS_RELATIVE_PATH


def _read_validation_lock(repo_root: Path | None = None) -> dict | None:
    lock_path = _validation_lock_path(repo_root)
    if not lock_path.exists():
        return None
    try:
        return json.loads(lock_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return {
            "path": str(lock_path),
            "error": "validation lock exists but could not be parsed",
        }


def _acquire_validation_lock(
    repo_root: Path,
    *,
    run_id: str,
    command: str,
    queue: bool,
    timeout_seconds: int,
) -> bool:
    lock_path = _validation_lock_path(repo_root)
    lock_path.parent.mkdir(parents=True, exist_ok=True)
    deadline = time.monotonic() + max(0, timeout_seconds)
    payload = {
        "runId": run_id,
        "pid": os.getpid(),
        "command": command,
        "startedAt": _utc_now(),
    }

    while True:
        try:
            fd = os.open(str(lock_path), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            with os.fdopen(fd, "w", encoding="utf-8") as handle:
                handle.write(json.dumps(payload, indent=2, sort_keys=True) + "\n")
            return True
        except FileExistsError:
            if not queue or time.monotonic() >= deadline:
                return False
            time.sleep(2)


def _release_validation_lock(repo_root: Path, run_id: str) -> None:
    lock_path = _validation_lock_path(repo_root)
    try:
        current = _read_validation_lock(repo_root)
        if current and current.get("runId") != run_id:
            return
        lock_path.unlink(missing_ok=True)
    except OSError as exc:
        print(f"WARN: Failed to release validation lock '{lock_path}': {exc}", file=sys.stderr)


def _run_dotnet_writer(cmd: list[str], *, capture: bool = True) -> subprocess.CompletedProcess[str]:
    """Keep legacy diagnostic builds/restores in the same writer protocol."""
    run_id = _new_run_id("diagnostic")
    if not _acquire_validation_lock(REPO_ROOT, run_id=run_id, command=" ".join(cmd), queue=False, timeout_seconds=0):
        message = "Build outputs are locked; wait for the current build/test run to finish."
        if not capture:
            print(message, file=sys.stderr)
        return subprocess.CompletedProcess(cmd, 3, "", message)
    try:
        return _run(cmd, capture=capture)
    finally:
        _release_validation_lock(REPO_ROOT, run_id)


def _find_powershell() -> str | None:
    return shutil.which("pwsh") or shutil.which("powershell")


def _get_active_repo_build_processes(repo_root: Path | None = None) -> list[dict[str, object]]:
    repo_root = repo_root or REPO_ROOT
    if platform.system().lower() != "windows":
        return []

    powershell = _find_powershell()
    if not powershell:
        return []

    repo = "'" + str(repo_root.resolve()).replace("'", "''") + "'"
    names = " OR ".join(f"Name = '{name}'" for name in _CONTENTIOUS_PROCESS_NAMES)
    script = f"""
$repo = [System.IO.Path]::GetFullPath({repo})
$processes = @(Get-CimInstance Win32_Process -Filter "{names}" -ErrorAction SilentlyContinue)
$repoBuildProcessIds = @(
  $processes | Where-Object {{
    $_.ProcessId -ne {os.getpid()} -and
    $_.CommandLine -and
    (
      $_.CommandLine.IndexOf($repo, [System.StringComparison]::OrdinalIgnoreCase) -ge 0 -or
      $_.CommandLine.IndexOf("Meridian.Wpf", [System.StringComparison]::OrdinalIgnoreCase) -ge 0
    ) -and
    (
      $_.Name -eq "MSBuild.exe" -or
      $_.Name -eq "testhost.exe" -or
      $_.CommandLine -match '(?i)\\bdotnet(\\.exe)?"?\\s+(build|test|restore|msbuild|clean)\\b' -or
      $_.CommandLine.IndexOf("MSBuild.dll", [System.StringComparison]::OrdinalIgnoreCase) -ge 0
    )
  }} | Select-Object -ExpandProperty ProcessId
)
$result = @(
  $processes | Where-Object {{
    $_.ProcessId -ne {os.getpid()} -and
    (
      $repoBuildProcessIds -contains $_.ProcessId -or
      (($_.Name -eq "csc.exe" -or $_.Name -eq "VBCSCompiler.exe") -and $repoBuildProcessIds -contains $_.ParentProcessId)
    )
  }} | ForEach-Object {{
    [pscustomobject]@{{
      processId = $_.ProcessId
      parentProcessId = $_.ParentProcessId
      name = $_.Name
      commandLine = $_.CommandLine
    }}
  }}
)
$result | ConvertTo-Json -Compress
"""
    result = subprocess.run(
        [powershell, "-NoProfile", "-Command", script],
        capture_output=True,
        text=True,
        cwd=repo_root,
    )
    if result.returncode != 0 or not result.stdout.strip():
        return []

    try:
        payload = json.loads(result.stdout)
    except json.JSONDecodeError:
        return []

    if isinstance(payload, dict):
        return [payload]
    if isinstance(payload, list):
        return [item for item in payload if isinstance(item, dict)]
    return []


def _wait_for_no_active_repo_build_processes(timeout_seconds: int) -> list[dict[str, object]]:
    deadline = time.monotonic() + max(0, timeout_seconds)
    active = _get_active_repo_build_processes()
    while active and time.monotonic() < deadline:
        time.sleep(2)
        active = _get_active_repo_build_processes()
    return active


def _resolve_isolation_key(raw_key: str | None, *, run_id: str, disabled: bool) -> str | None:
    if disabled:
        return None
    if not raw_key or raw_key == "auto":
        _validate_output_name(run_id, "run ID")
        if run_id.lower().startswith("profile-"):
            raise ValueError("The profile- prefix is reserved and cannot be used for a fresh run ID.")
        return run_id
    _validate_output_name(raw_key, "isolation key")
    if raw_key.lower().startswith("profile-"):
        raise ValueError("The profile- isolation-key prefix is reserved; select --profile instead.")
    return raw_key


def _validate_output_name(value: str, label: str) -> None:
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,179}", value) or value.endswith("."):
        raise ValueError(f"Invalid {label}: use a portable name containing letters, digits, '.', '_' or '-'.")


def _uses_auto_isolation(args: argparse.Namespace) -> bool:
    return (
        not getattr(args, "profile", None)
        and not getattr(args, "no_isolation", False)
        and getattr(args, "isolation_key", None) in (None, "", "auto")
    )


def _validate_output_options(args: argparse.Namespace) -> None:
    # Output overrides must not bypass fresh isolation or a persistent manifest.
    normalize_properties(getattr(args, "property", []))
    for option in ("configuration", "framework", "runtime"):
        value = getattr(args, option, None)
        if value and any(char in value for char in (";", ",", "\n", "\r")):
            raise ValueError(f"--{option} requires a single value, not compound build-property assignments.")
    for logger in getattr(args, "logger", None) or []:
        for parameter in logger.split(";")[1:]:
            name, separator, value = parameter.partition("=")
            if separator and name.casefold() in ("logfilename", "logfileprefix"):
                # VSTest accepts absolute filenames that escape --results-directory.
                if not value or value in (".", "..") or any(char in value for char in ("/", "\\", ":")):
                    raise ValueError("Logger LogFileName/LogFilePrefix must be a filename inside the unique run directory.")
    profile = getattr(args, "profile", None)
    fresh = getattr(args, "fresh", False)
    key = getattr(args, "isolation_key", None)
    if (profile or fresh) and (getattr(args, "no_isolation", False) or key not in (None, "auto")):
        raise ValueError("--profile/--fresh cannot be combined with --no-isolation or an explicit --isolation-key.")
    if profile and fresh:
        raise ValueError("--profile and --fresh are mutually exclusive.")


def _prepare_outputs(args: argparse.Namespace, run_id: str, command: str = "test") -> tuple[argparse.Namespace, dict | None]:
    effective = argparse.Namespace(**vars(args))
    effective.property = [f"{name}={value}" for name, value in normalize_properties(getattr(args, "property", []))]
    profile = None
    if getattr(args, "profile", None):
        sdk = _run(["dotnet", "--version"])
        if sdk.returncode != 0 or not sdk.stdout.strip():
            raise ValueError("Unable to resolve the .NET SDK for profile compatibility.")
        profile = prepare_profile(REPO_ROOT, args, sdk.stdout.strip())
        effective.isolation_key = profile["isolationKey"]
    elif getattr(args, "fresh", False) or command == "test":
        effective.isolation_key = _resolve_isolation_key(
            getattr(args, "isolation_key", "auto"), run_id=run_id,
            disabled=getattr(args, "no_isolation", False),
        )
    elif getattr(args, "isolation_key", None):
        effective.isolation_key = _resolve_isolation_key(args.isolation_key, run_id=run_id, disabled=False)
    if _uses_auto_isolation(args) and getattr(effective, "isolation_key", None) == run_id:
        if any((REPO_ROOT / "artifacts" / root / run_id).exists() for root in ("bin", "obj")):
            raise ValueError("Fresh output already exists; choose a new run ID for independent validation.")
    return effective, profile


def _prune_for_isolation(args: argparse.Namespace, isolation_key: str | None) -> None:
    if not isolation_key:
        return

    isolation_retention_days = getattr(args, "isolation_retention_days", _DEFAULT_ISOLATION_RETENTION_DAYS)
    isolation_retain_latest = getattr(args, "isolation_retain_latest", _DEFAULT_ISOLATION_RETAIN_LATEST)
    isolation_max_root_size_mb = getattr(
        args,
        "isolation_max_root_size_mb",
        _DEFAULT_ISOLATION_MAX_ROOT_SIZE_MB,
    )
    deleted_count, freed_bytes = _prune_isolated_build_artifacts(
        REPO_ROOT,
        max_age_days=isolation_retention_days,
        retain_latest=isolation_retain_latest,
        max_root_size_mb=isolation_max_root_size_mb,
        active_isolation_key=isolation_key,
    )
    if deleted_count:
        policies = []
        if isolation_retention_days > 0:
            policies.append(f"older than {isolation_retention_days} days")
        if isolation_retain_latest > 0:
            policies.append(f"beyond latest {isolation_retain_latest} per root")
        if isolation_max_root_size_mb > 0:
            policies.append(f"above {isolation_max_root_size_mb} MB per root")

        print(
            "INFO: Pruned "
            f"{deleted_count} isolated build artifact "
            f"{'directory' if deleted_count == 1 else 'directories'} "
            f"using age/count/size retention ({' or '.join(policies)}) "
            "from artifacts/bin and artifacts/obj "
            f"({_format_bytes(freed_bytes)} recovered)."
        )


def _default_isolation_retention_days() -> int:
    raw = os.environ.get("MERIDIAN_BUILD_ARTIFACT_RETENTION_DAYS")
    if raw is None:
        return _DEFAULT_ISOLATION_RETENTION_DAYS
    try:
        return int(raw)
    except ValueError:
        return _DEFAULT_ISOLATION_RETENTION_DAYS


def _default_isolation_retain_latest() -> int:
    raw = os.environ.get("MERIDIAN_BUILD_ARTIFACT_RETAIN_LATEST")
    if raw is None:
        return _DEFAULT_ISOLATION_RETAIN_LATEST
    try:
        return int(raw)
    except ValueError:
        return _DEFAULT_ISOLATION_RETAIN_LATEST


def _default_isolation_max_root_size_mb() -> int:
    raw = os.environ.get("MERIDIAN_BUILD_ARTIFACT_MAX_ROOT_SIZE_MB")
    if raw is None:
        return _DEFAULT_ISOLATION_MAX_ROOT_SIZE_MB
    try:
        return int(raw)
    except ValueError:
        return _DEFAULT_ISOLATION_MAX_ROOT_SIZE_MB


def _format_bytes(byte_count: int) -> str:
    if byte_count >= 1024**3:
        return f"{byte_count / 1024**3:.2f} GB"
    if byte_count >= 1024**2:
        return f"{byte_count / 1024**2:.2f} MB"
    if byte_count >= 1024:
        return f"{byte_count / 1024:.2f} KB"
    return f"{byte_count} B"


def _path_is_relative_to(path: Path, root: Path) -> bool:
    try:
        path.relative_to(root)
        return True
    except ValueError:
        return False


def _directory_stats(path: Path) -> tuple[int, float]:
    total = 0
    newest_mtime = path.stat().st_mtime
    for child in path.rglob("*"):
        try:
            child_stat = child.stat()
        except OSError:
            continue
        newest_mtime = max(newest_mtime, child_stat.st_mtime)
        if child.is_file():
            total += child_stat.st_size
    return total, newest_mtime


def _prune_isolated_build_artifacts(
    repo_root: Path,
    *,
    max_age_days: int,
    retain_latest: int = _DEFAULT_ISOLATION_RETAIN_LATEST,
    max_root_size_mb: int = _DEFAULT_ISOLATION_MAX_ROOT_SIZE_MB,
    active_isolation_key: str | None = None,
    now: datetime | None = None,
) -> tuple[int, int]:
    """Remove stale isolated MSBuild output directories under artifacts/bin and artifacts/obj."""
    if max_age_days <= 0 and retain_latest <= 0 and max_root_size_mb <= 0:
        return 0, 0

    reference_time = now or datetime.now(timezone.utc)
    if reference_time.tzinfo is None:
        reference_time = reference_time.replace(tzinfo=timezone.utc)
    cutoff_timestamp = reference_time.timestamp() - (max_age_days * 24 * 60 * 60)
    max_root_bytes = max_root_size_mb * 1024 * 1024 if max_root_size_mb > 0 else 0
    active_key = active_isolation_key.casefold() if active_isolation_key else None
    deleted_count = 0
    freed_bytes = 0

    resolved_repo_root = repo_root.resolve()

    for relative_root in _ISOLATED_BUILD_ARTIFACT_ROOTS:
        artifact_root_link = repo_root / relative_root
        if artifact_root_link.is_symlink():
            print(
                f"WARN: Skipping isolated build artifact root symlink: {artifact_root_link}",
                file=sys.stderr,
            )
            continue

        artifact_root = artifact_root_link.resolve()
        if not _path_is_relative_to(artifact_root, resolved_repo_root):
            print(
                f"WARN: Skipping isolated build artifact root outside repository: {artifact_root}",
                file=sys.stderr,
            )
            continue

        if not artifact_root.is_dir():
            continue

        candidates: list[tuple[Path, int, float]] = []
        active_bytes = 0
        for directory in artifact_root.iterdir():
            if not directory.is_dir() or directory.is_symlink():
                continue
            # Persistent profile outputs have an explicit lifecycle, outside run retention.
            if directory.name.casefold().startswith("profile-"):
                continue

            candidate_path = directory.resolve()
            if not _path_is_relative_to(candidate_path, artifact_root):
                print(
                    f"WARN: Skipping isolated build artifact candidate outside expected root: {candidate_path}",
                    file=sys.stderr,
                )
                continue

            if active_key and directory.name.casefold() == active_key:
                try:
                    active_bytes, _ = _directory_stats(candidate_path)
                except OSError as exc:
                    print(
                        f"WARN: Failed to inspect active isolated build artifact directory '{candidate_path}': {exc}",
                        file=sys.stderr,
                    )
                continue

            try:
                candidate_bytes, newest_mtime = _directory_stats(candidate_path)
            except OSError as exc:
                print(
                    f"WARN: Failed to inspect isolated build artifact directory '{candidate_path}': {exc}",
                    file=sys.stderr,
                )
                continue

            candidates.append((candidate_path, candidate_bytes, newest_mtime))

        retained_by_count: set[Path] = set()
        if retain_latest > 0:
            retained_by_count = {
                path
                for path, _, _ in sorted(candidates, key=lambda item: item[2], reverse=True)[:retain_latest]
            }

        candidates_by_path = {path: (candidate_bytes, newest_mtime) for path, candidate_bytes, newest_mtime in candidates}
        delete_paths: set[Path] = set()
        for candidate_path, candidate_bytes, newest_mtime in candidates:
            age_expired = max_age_days > 0 and newest_mtime < cutoff_timestamp
            count_exceeded = retain_latest > 0 and candidate_path not in retained_by_count
            if age_expired or count_exceeded:
                delete_paths.add(candidate_path)

        if max_root_bytes > 0:
            projected_root_bytes = active_bytes + sum(candidate_bytes for _, candidate_bytes, _ in candidates)
            projected_root_bytes -= sum(candidates_by_path[path][0] for path in delete_paths)
            for candidate_path, candidate_bytes, _ in sorted(candidates, key=lambda item: item[2]):
                if projected_root_bytes <= max_root_bytes:
                    break
                if candidate_path in delete_paths:
                    continue

                delete_paths.add(candidate_path)
                projected_root_bytes -= candidate_bytes

        for candidate_path in delete_paths:
            resolved_candidate = candidate_path.resolve()
            if candidate_path.is_symlink() or not _path_is_relative_to(resolved_candidate, artifact_root):
                print(
                    f"WARN: Skipping isolated build artifact delete outside expected root: {candidate_path}",
                    file=sys.stderr,
                )
                continue

            try:
                shutil.rmtree(candidate_path)
            except OSError as exc:
                print(
                    f"WARN: Failed to prune isolated build artifact directory '{candidate_path}': {exc}",
                    file=sys.stderr,
                )
                continue

            deleted_count += 1
            freed_bytes += candidates_by_path[candidate_path][0]

    return deleted_count, freed_bytes


# ---------------------------------------------------------------------------
# doctor command
# ---------------------------------------------------------------------------

_REQUIRED_FILES = [
    "Meridian.sln",
    "Directory.Packages.props",
    "Directory.Build.props",
    "config/appsettings.sample.json",
]

_REQUIRED_DIRS = [
    "src",
    "tests",
    "build",
    "docs",
]

_DOTNET_MIN = (10, 0)

# ---------------------------------------------------------------------------
# Provider environment variable registry
# Each tuple: (env_var_name, provider_label, affected_capability)
# ---------------------------------------------------------------------------

_PROVIDER_ENV_VARS: list[tuple[str, str, str]] = [
    ("ALPACA_KEY_ID",         "Alpaca",          "streaming and historical data"),
    ("ALPACA_SECRET_KEY",     "Alpaca",          "streaming and historical data"),
    ("POLYGON_API_KEY",       "Polygon",         "streaming and historical tests"),
    ("NYSE_API_KEY",          "NYSE",            "TAQ streaming"),
    ("TIINGO_API_TOKEN",      "Tiingo",          "historical data"),
    ("FINNHUB_API_KEY",       "Finnhub",         "historical data and symbol search"),
    ("ALPHA_VANTAGE_API_KEY", "Alpha Vantage",   "historical data"),
    ("NASDAQ_API_KEY",        "Nasdaq Data Link","historical data"),
]

_POSTGRES_DEFAULT_HOST = "localhost"
_POSTGRES_DEFAULT_PORT = 5432
_POSTGRES_DOCKER_FIX = (
    "python build/python/cli/buildctl.py dev-db up  # isolated loopback cluster, no Docker; then "
    "`dev-db env` exports MERIDIAN_TEST_POSTGRES_CONNECTION_STRING (or start Docker for Testcontainers)"
)


def _check_dotnet() -> tuple[bool, bool, str]:
    """Returns (ok, is_warning, message)."""
    if not _have("dotnet"):
        return False, False, "dotnet SDK not found — install .NET 10.0 SDK"
    result = _run(["dotnet", "--version"])
    if result.returncode != 0:
        return False, False, "dotnet --version failed"
    version_str = result.stdout.strip()
    try:
        parts = version_str.split(".")
        major, minor = int(parts[0]), int(parts[1])
        if (major, minor) < _DOTNET_MIN:
            return (
                False,
                True,
                f"dotnet {version_str} found, {_DOTNET_MIN[0]}.{_DOTNET_MIN[1]}+ required",
            )
        return True, False, f"dotnet {version_str}"
    except (IndexError, ValueError):
        return True, True, f"dotnet {version_str} (could not parse version)"


def _check_python() -> tuple[bool, bool, str]:
    result = check_python()
    detail = f"{result.details}; expected {result.expected}"
    if result.fix:
        detail += f"; fix: {result.fix}"
    return result.status == "pass", result.status == "warn", detail


def _check_git() -> tuple[bool, bool, str]:
    if not _have("git"):
        return False, True, "git not found — version control unavailable"
    result = _run(["git", "--version"])
    version = result.stdout.strip() if result.returncode == 0 else "unknown"
    return True, False, version


def _check_files() -> list[tuple[str, bool, bool, str]]:
    results = []
    for rel in _REQUIRED_FILES:
        path = REPO_ROOT / rel
        if path.exists():
            results.append((rel, True, False, "present"))
        else:
            results.append((rel, False, False, f"missing: {path}"))
    return results


def _check_dirs() -> list[tuple[str, bool, bool, str]]:
    results = []
    for rel in _REQUIRED_DIRS:
        path = REPO_ROOT / rel
        if path.is_dir():
            results.append((rel, True, False, "present"))
        else:
            results.append((rel, False, False, f"missing directory: {path}"))
    return results


def _check_solution_restore(quick: bool) -> tuple[bool, bool, str]:
    if quick:
        sln = REPO_ROOT / "Meridian.sln"
        if sln.exists():
            return True, False, "Meridian.sln found (restore skipped in quick mode)"
        return False, False, "Meridian.sln not found"
    result = _run_dotnet_writer(
        [
            "dotnet",
            "restore",
            "Meridian.sln",
            "/p:EnableWindowsTargeting=true",
            "--verbosity",
            "quiet",
        ]
    )
    if result.returncode == 0:
        return True, False, "dotnet restore succeeded"
    return False, False, f"dotnet restore failed: {result.stderr.strip()[:200]}"


def _check_docker_daemon() -> tuple[bool, bool, str, str | None]:
    """Check that Docker is installed AND its daemon is reachable."""
    if not _have("docker"):
        return (
            False,
            True,
            "Docker not installed (optional — needed for Testcontainers and PostgreSQL)",
            "Install Docker Desktop or Engine from https://docs.docker.com/get-docker/",
        )
    result = _run(["docker", "info"])
    if result.returncode == 0:
        ver_result = _run(["docker", "--version"])
        ver = (
            ver_result.stdout.strip().splitlines()[0]
            if ver_result.returncode == 0
            else "unknown"
        )
        return True, False, f"daemon reachable ({ver})", None
    return (
        False,
        True,
        "Docker installed but daemon not running",
        "Start Docker Desktop, or run: sudo systemctl start docker",
    )


def _check_postgres() -> tuple[bool, bool, str, str | None]:
    """Attempt a TCP connection to the PostgreSQL port and report fix hints."""
    # Strip each variable before the `or`: a whitespace-only scoped value is truthy in Python,
    # so selecting before trimming would pick it over a real MERIDIAN_DATABASE_URL and probe the
    # localhost default. Runtime propagation treats the scoped value as unset via
    # IsNullOrWhiteSpace and falls back to the unified URL — mirror that here. Keep the name of the
    # selected variable so diagnostics point the operator at the setting that actually supplied the
    # value rather than always naming MERIDIAN_DATABASE_URL.
    security_master = os.getenv("MERIDIAN_SECURITY_MASTER_CONNECTION_STRING", "").strip()
    database_url = os.getenv("MERIDIAN_DATABASE_URL", "").strip()
    if security_master:
        conn_str, conn_var = security_master, "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING"
    else:
        conn_str, conn_var = database_url, "MERIDIAN_DATABASE_URL"
    host = _POSTGRES_DEFAULT_HOST
    port = _POSTGRES_DEFAULT_PORT

    # The runtime trims the unified URL and matches the scheme case-insensitively in
    # MeridianDatabaseEnvironment.NormalizeToConnectionString; mirror that here so an
    # uppercase or whitespace-padded URL is parsed rather than skipped.
    if conn_str.lower().startswith(("postgres://", "postgresql://")):
        # URL form: postgres://user:pass@host:port/db
        from urllib.parse import urlsplit

        try:
            parts = urlsplit(conn_str)
            resolved_host = parts.hostname
            resolved_port = parts.port
        except ValueError:
            # A structurally malformed URL (bad host, or a non-numeric/out-of-range
            # port that urlsplit or the port property rejects) is a configuration
            # error, not an unreachable server: the runtime rejects the same URL in
            # MeridianDatabaseEnvironment.NormalizeToConnectionString, so report it
            # loudly instead of probing a default port and masking the problem.
            return (
                False,
                True,
                f"{conn_var} is not a valid connection URL and would fail at startup",
                f"Fix {conn_var} to postgres://user:password@host:port/database"
                " with a numeric port in 1-65535",
            )
        if resolved_host:
            host = resolved_host
        if resolved_port:
            port = resolved_port
    elif conn_str:
        host_m = re.search(r"[Hh]ost=([^;, ]+)", conn_str)
        port_m = re.search(r"[Pp]ort=(\d+)", conn_str)
        if host_m:
            host = host_m.group(1)
        if port_m:
            port = int(port_m.group(1))

    try:
        with socket.create_connection((host, port), timeout=1.0):
            pass
        label = f"PostgreSQL on {host}:{port}"
        return True, False, f"{label} — reachable", None
    except (socket.timeout, ConnectionRefusedError, OSError):
        label = f"PostgreSQL on {host}:{port}"
        if conn_str:
            fix = f"Check {conn_var} or start your PostgreSQL server"
        else:
            fix = _POSTGRES_DOCKER_FIX
        return (
            False,
            True,
            (
                f"{label} — UNAVAILABLE"
                " (set MERIDIAN_SECURITY_MASTER_CONNECTION_STRING, run `buildctl dev-db up`, or start Docker)"
            ),
            fix,
        )


def _check_env_vars() -> list[tuple[str, bool, bool, str, str | None]]:
    """Return a check row per provider credential env var."""
    results: list[tuple[str, bool, bool, str, str | None]] = []
    for var, provider, purpose in _PROVIDER_ENV_VARS:
        value = os.getenv(var, "")
        if value:
            if len(value) > 4:
                masked = f"{value[:2]}***{value[-1]}"
            else:
                masked = "****"
            results.append((var, True, False, f"set ({masked})", None))
        else:
            fix = f"export {var}=<your-key>  # enables {provider} {purpose}"
            results.append(
                (
                    var,
                    False,
                    True,
                    "not set — related tests will skip",
                    fix,
                )
            )
    return results


def _check_global_json() -> tuple[bool, bool, str, str | None]:
    """Verify the installed .NET SDK satisfies the global.json version constraint."""
    global_json = REPO_ROOT / "global.json"
    if not global_json.exists():
        return True, False, "global.json not found (no constraint to verify)", None

    try:
        data = json.loads(global_json.read_text(encoding="utf-8"))
        required = data.get("sdk", {}).get("version", "")
        roll_forward = data.get("sdk", {}).get("rollForward", "latestMinor")
    except (json.JSONDecodeError, OSError) as exc:
        return False, True, f"global.json could not be parsed: {exc}", None

    if not required:
        return True, False, "global.json: no SDK version constraint", None

    if not _have("dotnet"):
        return False, False, "dotnet SDK not found", "Install from https://dot.net/download"

    result = _run(["dotnet", "--version"])
    if result.returncode != 0:
        return False, False, "dotnet SDK not found", "Install from https://dot.net/download"

    installed = result.stdout.strip()

    try:
        req_parts = [int(x) for x in required.split(".")]
        ins_parts = [int(x) for x in installed.split(".")]
        # For latestMinor / latestPatch / minor / patch: major must match,
        # installed must be >= required
        if roll_forward in ("latestMinor", "latestPatch", "minor", "patch", "feature"):
            ok = ins_parts[0] == req_parts[0] and ins_parts >= req_parts
        elif roll_forward == "disable":
            ok = ins_parts == req_parts
        else:
            # "latestMajor" or unknown — only require installed >= required
            ok = ins_parts >= req_parts
    except (ValueError, IndexError):
        return (
            True,
            True,
            f"global.json constraint could not be verified (installed {installed})",
            None,
        )

    if ok:
        return (
            True,
            False,
            f"satisfied — requires {required} (rollForward={roll_forward}), installed {installed}",
            None,
        )
    return (
        False,
        True,
        f"requires {required} (rollForward={roll_forward}), installed {installed}",
        f"Install .NET SDK {required} from https://dot.net/download",
    )


def _check_packages_props() -> tuple[bool, bool, str, str | None]:
    """Verify every PackageVersion entry in Directory.Packages.props has a Version."""
    props = REPO_ROOT / "Directory.Packages.props"
    if not props.exists():
        return False, False, "Directory.Packages.props not found", None

    try:
        content = props.read_text(encoding="utf-8")
    except OSError as exc:
        return False, True, f"could not read Directory.Packages.props: {exc}", None

    # Entries that have Include= but no Version=
    no_version = re.findall(
        r'<PackageVersion\s+Include="([^"]+)"(?![^>]*Version=)[^>]*/?>',
        content,
    )
    if no_version:
        sample = ", ".join(no_version[:3])
        return (
            False,
            True,
            f"PackageVersion entries without Version attribute: {sample}",
            "Add Version=\"x.y.z\" to each flagged PackageVersion in Directory.Packages.props",
        )

    total = len(re.findall(r'<PackageVersion\s+Include=', content))
    return True, False, f"all {total} package versions present", None


def _print_check(label: str, ok: bool, is_warn: bool, detail: str, *, width: int = 38) -> None:
    if is_warn:
        status = WARN if sys.stdout.isatty() else "warn"
    elif ok:
        status = PASS if sys.stdout.isatty() else "pass"
    else:
        status = FAIL if sys.stdout.isatty() else "FAIL"
    padded = label.ljust(width)
    print(f"  {padded} {status}  {detail}")


def _print_fix(fix: str) -> None:
    """Print an actionable fix hint indented below the check line."""
    arrow = _color("  →", YELLOW) if sys.stdout.isatty() else "  ->"
    print(f"  {arrow} Run: {fix}")


def cmd_doctor(args: argparse.Namespace) -> int:
    quick: bool = getattr(args, "quick", False)
    no_fail_on_warn: bool = getattr(args, "no_fail_on_warn", False)
    profile: str | None = getattr(args, "profile", None)
    json_output: bool = getattr(args, "json", False)

    if profile:
        results = check_prerequisites(REPO_ROOT, profile)
        if json_output:
            print(json.dumps([result.__dict__ for result in results], indent=2))
        else:
            print(f"Meridian Prerequisite Check ({profile})")
            print("=" * 50)
            for result in results:
                _print_check(
                    result.name,
                    result.status == "pass",
                    result.status == "warn",
                    f"{result.details}; expected {result.expected}",
                )
                if result.fix:
                    _print_fix(result.fix)
            print()
            failures = sum(result.status == "fail" for result in results)
            warnings = sum(result.status == "warn" for result in results)
            print(f"{failures} failure(s), {warnings} warning(s).")
        return int(
            any(result.status == "fail" for result in results)
            or (not no_fail_on_warn and any(result.status == "warn" for result in results))
        )

    if json_output:
        print("doctor --json requires --profile; select a prerequisite profile.", file=sys.stderr)
        return 2

    print()
    print(_color("Meridian Environment Health Check", BLUE) if sys.stdout.isatty() else "Meridian Environment Health Check")
    print(_color("=" * 50, BLUE) if sys.stdout.isatty() else "=" * 50)
    print()

    failures: list[str] = []
    warnings: list[str] = []
    prerequisite_failed = False

    # --- Tooling ---
    print(_color("Tooling", BLUE) if sys.stdout.isatty() else "Tooling")

    ok, is_warn, detail = _check_python()
    _print_check("Python 3.11+", ok, is_warn, detail)
    prerequisite_failed |= not ok or is_warn
    if not ok or is_warn:
        (warnings if is_warn else failures).append(f"Python: {detail}")

    ok, is_warn, detail = _check_dotnet()
    _print_check(".NET SDK 10+", ok, is_warn, detail)
    prerequisite_failed |= not ok or is_warn
    if not ok or is_warn:
        (warnings if is_warn else failures).append(f".NET SDK: {detail}")

    ok, is_warn, detail = _check_git()
    _print_check("Git", ok, is_warn, detail)
    if not ok:
        (warnings if is_warn else failures).append(f"Git: {detail}")

    node = check_node(REPO_ROOT)
    supported = node.status == "pass"
    _print_check("Node.js", supported, not supported, f"{node.details}; expected {node.expected} (optional browser tooling)")
    if node.fix:
        _print_fix(node.fix)
    if not supported:
        warnings.append(f"Node.js: {node.details}; expected {node.expected} (optional)")

    print()

    # --- Services ---
    print(_color("Services", BLUE) if sys.stdout.isatty() else "Services")

    ok, is_warn, detail, fix = _check_docker_daemon()
    _print_check("Docker daemon", ok, is_warn, detail)
    if fix:
        _print_fix(fix)
    if not ok:
        (warnings if is_warn else failures).append(f"Docker: {detail}")

    ok, is_warn, detail, fix = _check_postgres()
    _print_check("PostgreSQL", ok, is_warn, detail)
    if fix:
        _print_fix(fix)
    if not ok:
        (warnings if is_warn else failures).append(f"PostgreSQL: {detail}")

    print()

    # --- Provider credentials ---
    print(_color("Provider credentials", BLUE) if sys.stdout.isatty() else "Provider credentials")

    for var, ok, is_warn, detail, fix in _check_env_vars():
        _print_check(var, ok, is_warn, detail)
        if fix:
            _print_fix(fix)
        if not ok:
            (warnings if is_warn else failures).append(f"{var}: {detail}")

    print()

    # --- Repository files ---
    print(_color("Repository files", BLUE) if sys.stdout.isatty() else "Repository files")

    ok, is_warn, detail, fix = _check_global_json()
    _print_check("global.json SDK constraint", ok, is_warn, detail)
    prerequisite_failed |= not ok or is_warn
    if fix:
        _print_fix(fix)
    if not ok or is_warn:
        (warnings if is_warn else failures).append(f"global.json: {detail}")

    ok, is_warn, detail, fix = _check_packages_props()
    _print_check("Directory.Packages.props", ok, is_warn, detail)
    prerequisite_failed |= not ok or is_warn
    if fix:
        _print_fix(fix)
    if not ok or is_warn:
        (warnings if is_warn else failures).append(f"Directory.Packages.props: {detail}")

    for rel, ok, is_warn, detail in _check_files():
        _print_check(rel, ok, is_warn, detail)
        if not ok:
            (warnings if is_warn else failures).append(f"File {rel}: {detail}")
            prerequisite_failed = True

    print()

    # --- Repository directories ---
    print(_color("Repository directories", BLUE) if sys.stdout.isatty() else "Repository directories")

    for rel, ok, is_warn, detail in _check_dirs():
        _print_check(rel, ok, is_warn, detail)
        if not ok:
            (warnings if is_warn else failures).append(f"Directory {rel}: {detail}")
            prerequisite_failed = True

    print()

    # --- Solution restore ---
    print(_color("Solution", BLUE) if sys.stdout.isatty() else "Solution")

    if prerequisite_failed or failures:
        _print_check("dotnet restore", False, True, "Skipped: fix prerequisite failures before restoring")
        if not quick:
            failures.append("Restore: prerequisite failures prevented the requested solution restore")
    else:
        ok, is_warn, detail = _check_solution_restore(quick)
        _print_check("dotnet restore", ok, is_warn, detail)
        if not ok:
            (warnings if is_warn else failures).append(f"Restore: {detail}")

    print()

    # --- Summary ---
    if failures:
        print(_color(f"✗ {len(failures)} check(s) failed:", RED) if sys.stdout.isatty() else f"FAIL: {len(failures)} check(s) failed:")
        for msg in failures:
            print(f"  - {msg}")
        print()
        return 1

    if warnings:
        msg = f"⚠ {len(warnings)} warning(s):"
        print(_color(msg, YELLOW) if sys.stdout.isatty() else f"WARN: {len(warnings)} warning(s):")
        for w in warnings:
            print(f"  - {w}")
        print()
        if no_fail_on_warn:
            print(_color("Environment check passed (warnings present, --no-fail-on-warn set).", YELLOW) if sys.stdout.isatty() else "WARN: Environment check passed with warnings.")
            return 0
        return 1

    print(_color("✓ Environment check passed.", GREEN) if sys.stdout.isatty() else "OK: Environment check passed.")
    return 0


# ---------------------------------------------------------------------------
# build command
# ---------------------------------------------------------------------------


def cmd_build(args: argparse.Namespace) -> int:
    project = getattr(args, "project", "Meridian.sln")
    configuration = getattr(args, "configuration", "Release")
    verbosity, concise = _console_verbosity(args)
    run_id = _new_run_id(f"build-{Path(project).stem}")
    try:
        _validate_output_options(args)
        if getattr(args, "fresh", False) and getattr(args, "skip_restore", False):
            raise ValueError("--fresh requires restore; remove --skip-restore.")
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2
    if not _acquire_validation_lock(
        REPO_ROOT, run_id=run_id, command=f"buildctl build --project {project}",
        queue=getattr(args, "queue", False),
        timeout_seconds=getattr(args, "queue_timeout_seconds", 300),
    ):
        print("Build outputs are locked; rerun with --queue to wait.", file=sys.stderr)
        return 3
    try:
        active = _wait_for_no_active_repo_build_processes(
            getattr(args, "queue_timeout_seconds", 300) if getattr(args, "queue", False) else 0
        )
        if active:
            print("Active repo-owned build processes detected; refusing overlapping writes.", file=sys.stderr)
            return 3
        effective, profile = _prepare_outputs(args, run_id, command="build")
        msbuild_args = _build_serialized_msbuild_args(effective)
        changed = run_console.changed_paths(REPO_ROOT) if concise else set()

        def run_step(name: str, command: list[str]) -> int:
            if not concise:
                return _run_passthrough(command)
            result = run_console.run_step(name, command, REPO_ROOT,
                                          run_console.prepare_log(REPO_ROOT, run_id, name), changed=changed)
            print("\n".join(run_console.render_build_step(name, result)))
            return result.exit_code

        _prune_for_isolation(args, getattr(effective, "isolation_key", None))
        if profile:
            print(f"Build profile: {profile['profileName']} ({profile['isolationKey']})")
            mark_profile_build_started(profile)
        if getattr(args, "shutdown_build_servers", False):
            code = _run_passthrough(["dotnet", "build-server", "shutdown"])
            if code != 0:
                return code
        if not getattr(args, "skip_restore", False):
            code = run_step("restore", [
                "dotnet", "restore", project, "--verbosity", verbosity,
                f"/p:Configuration={configuration}", *msbuild_args,
            ])
            if code != 0:
                return code
        code = run_step("build", [
            "dotnet", "build", project, "-c", configuration,
            "--verbosity", verbosity, "-nologo", "--no-restore", *msbuild_args,
        ])
        if code == 0 and profile:
            mark_profile_built(profile)
        return code
    except (ValueError, OSError) as exc:
        print(str(exc), file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        return 130
    finally:
        _release_validation_lock(REPO_ROOT, run_id)


# ---------------------------------------------------------------------------
# test and validation status commands
# ---------------------------------------------------------------------------


def _record_validation_run(run_path: Path, payload: dict, **updates: object) -> None:
    payload.update(updates)
    _write_json(run_path, payload)


def cmd_validation_status(args: argparse.Namespace) -> int:
    lock = _read_validation_lock()
    active_processes = _get_active_repo_build_processes()
    blocked = bool(lock or active_processes)
    status = {
        "timestamp": _utc_now(),
        "lock": lock,
        "activeRepoBuildProcesses": active_processes,
        "blocked": blocked,
    }

    if getattr(args, "json_output", None):
        _write_json(Path(args.json_output), status)

    if getattr(args, "summary", False) or not getattr(args, "json_output", None):
        print(f"blocked={str(blocked).lower()}")
        print(f"lock={'present' if lock else 'none'}")
        print(f"active_processes={len(active_processes)}")
        for process in active_processes[:10]:
            print(
                "  PID {pid} {name}: {command}".format(
                    pid=process.get("processId"),
                    name=process.get("name"),
                    command=str(process.get("commandLine", ""))[:240],
                )
            )

    return 1 if blocked and getattr(args, "fail_on_active", False) else 0


def _edit_start(value: str | None, invocation: datetime) -> datetime | None:
    """An explicit observation, never a source mtime or inferred editing duration."""
    if value is None:
        return None
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            raise ValueError("missing timezone")
        parsed = parsed.astimezone(timezone.utc)
    except (ValueError, TypeError, AttributeError, OverflowError) as exc:
        raise ValueError("--edit-started-at requires an ISO 8601 timestamp with a timezone.") from exc
    if parsed > invocation:
        raise ValueError("--edit-started-at must not be later than invocation time.")
    return parsed


def _test_cache_state(args: argparse.Namespace, profile: dict | None, isolation_key: str | None) -> str:
    if getattr(args, "no_build", False):
        return "explicit-output-reuse"
    if profile is not None:
        outputs = [REPO_ROOT / "artifacts" / root / isolation_key for root in ("bin", "obj")]
        return "profile-warm" if profile.get("built") is True and all(path.is_dir() for path in outputs) else "profile-cold"
    if _uses_auto_isolation(args):
        return "fresh-isolated"
    return "shared-output" if isolation_key is None else "explicit-output"


def cmd_test(args: argparse.Namespace) -> int:
    if getattr(args, "lane", "dotnet") != "dotnet":
        print("Only lane=dotnet is currently supported by buildctl test.", file=sys.stderr)
        return 2

    invocation = datetime.now(timezone.utc)
    feedback_started = time.monotonic()
    project: str = getattr(args, "project", "tests/Meridian.Tests/Meridian.Tests.csproj")
    configuration: str = getattr(args, "configuration", "Release")
    verbosity, concise = _console_verbosity(args)
    no_build = getattr(args, "no_build", False)
    run_id = getattr(args, "run_id", None) or _new_run_id(f"test-{Path(project).stem}")
    try:
        edit_start = _edit_start(getattr(args, "edit_started_at", None), invocation)
        _validate_output_options(args)
        _validate_output_name(run_id, "run ID")
        if getattr(args, "task_id", None) is not None:
            _validate_output_name(args.task_id, "task ID")
        isolation_key = None if getattr(args, "profile", None) else _resolve_isolation_key(
            getattr(args, "isolation_key", "auto"), run_id=run_id,
            disabled=getattr(args, "no_isolation", False),
        )
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2

    if (no_build or getattr(args, "skip_restore", False)) and _uses_auto_isolation(args):
        print(
            "--no-build/--skip-restore requires an existing --isolation-key or --no-isolation, "
            "or a compatible --profile. Fresh isolation requires restore and build. "
            "Build first with the same project, configuration, framework, runtime, and properties.",
            file=sys.stderr,
        )
        return 2

    run_path = _validation_runs_dir() / f"{run_id}.json"
    run_payload: dict = {
        "schemaVersion": 2,
        "runId": run_id,
        "taskId": getattr(args, "task_id", None),
        "command": "test",
        "lane": "dotnet",
        "project": project,
        "filter": getattr(args, "filter", ""),
        "configuration": configuration,
        "framework": getattr(args, "framework", None),
        "runtime": getattr(args, "runtime", None),
        "isolationKey": isolation_key,
        "profile": getattr(args, "profile", None),
        "cacheState": None,
        "editStartedAt": edit_start.isoformat() if edit_start is not None else None,
        "warmEditToResultSeconds": None,
        "startedAt": invocation.isoformat(),
        "status": "started",
        "steps": [],
    }
    queue_started = feedback_started
    execution_started: float | None = None
    phase = "queue"

    def finish_run(**updates: object) -> None:
        now = time.monotonic()
        feedback = round(max(0, now - feedback_started), 3)
        if execution_started is None:
            run_payload["queueSeconds"] = round(max(0, now - queue_started), 3)
        _record_validation_run(
            run_path, run_payload,
            finishedAt=datetime.now(timezone.utc).isoformat(),
            feedbackSeconds=feedback,
            warmEditToResultSeconds=(
                round((invocation - edit_start).total_seconds() + feedback, 3)
                if run_payload.get("cacheState") == "profile-warm" and edit_start is not None else None
            ),
            executionSeconds=round(max(0, now - execution_started), 3) if execution_started is not None else None,
            failurePhase=phase if updates.get("status") != "passed" else None,
            **updates,
        )
    try:
        run_path.parent.mkdir(parents=True, exist_ok=True)
        # Reserve the evidence ID atomically, including explicitly supplied IDs.
        with run_path.open("x", encoding="utf-8") as handle:
            handle.write(json.dumps(run_payload, indent=2, sort_keys=True) + "\n")
    except FileExistsError:
        print(f"Run ID already exists: {run_id}; choose a new --run-id.", file=sys.stderr)
        return 2

    lock_acquired = False
    try:
        lock_acquired = _acquire_validation_lock(
            REPO_ROOT,
            run_id=run_id,
            command=f"buildctl test --project {project}",
            queue=getattr(args, "queue", False),
            timeout_seconds=getattr(args, "queue_timeout_seconds", 300),
        )
        if not lock_acquired:
            lock = _read_validation_lock()
            finish_run(status="blocked", blockReason="validation lock is held by another run", lock=lock)
            print("Build outputs are locked; rerun with --queue to wait.", file=sys.stderr)
            if lock:
                print(json.dumps(lock, indent=2, sort_keys=True), file=sys.stderr)
            return 3

        active_processes = _wait_for_no_active_repo_build_processes(
            getattr(args, "queue_timeout_seconds", 300) if getattr(args, "queue", False) else 0
        )
        if active_processes and not getattr(args, "allow_concurrent", False):
            finish_run(
                status="blocked",
                blockReason="repo-owned build/test/compiler processes are already active",
                activeRepoBuildProcesses=active_processes,
            )
            print("Active repo-owned build/test/compiler processes detected; refusing to start shared validation.", file=sys.stderr)
            for process in active_processes[:10]:
                print(
                    "PID {pid} {name}: {command}".format(
                        pid=process.get("processId"),
                        name=process.get("name"),
                        command=str(process.get("commandLine", ""))[:240],
                    ),
                    file=sys.stderr,
                )
            return 3

        execution_started = time.monotonic()
        phase = "prepare"
        _record_validation_run(run_path, run_payload, queueSeconds=round(max(0, execution_started - queue_started), 3))
        effective_args, profile = _prepare_outputs(args, run_id)
        isolation_key = effective_args.isolation_key
        _record_validation_run(run_path, run_payload, isolationKey=isolation_key,
                               cacheState=_test_cache_state(args, profile, isolation_key))
        _prune_for_isolation(args, isolation_key)
        msbuild_args = _build_serialized_msbuild_args(effective_args)
        results_directory = Path(getattr(args, "results_directory", "") or (REPO_ROOT / ".ai/test-results")) / run_id
        if not results_directory.is_absolute():
            results_directory = REPO_ROOT / results_directory
        results_directory.mkdir(parents=True, exist_ok=False)
        _record_validation_run(run_path, run_payload, resultsDirectory=str(results_directory))
        changed = run_console.changed_paths(REPO_ROOT) if concise and not no_build else set()

        step_results: list[dict[str, object]] = []

        def run_step(name: str, command: list[str], *, stream: bool = not concise) -> int:
            nonlocal phase
            phase = name
            started = time.monotonic()
            log = None
            if stream:
                print(f"{name}: {' '.join(command)}")
                code = _run_passthrough(command)
            else:
                log = run_console.prepare_log(REPO_ROOT, run_id, name)
                result = run_console.run_step(name, command, REPO_ROOT, log, changed=changed)
                code = result.exit_code
                print("\n".join(run_console.render_test_step(result, results_directory, REPO_ROOT) if name == "test"
                                else run_console.render_build_step(name, result)))
            step_results.append(
                {
                    "name": name,
                    "command": command,
                    "exitCode": code,
                    "durationSeconds": round(time.monotonic() - started, 2),
                    **({"log": str(log)} if log else {}),
                }
            )
            _record_validation_run(run_path, run_payload, steps=step_results)
            return code

        if getattr(args, "shutdown_build_servers", False):
            shutdown_code = run_step("shutdown-build-servers", ["dotnet", "build-server", "shutdown"], stream=True)
            if shutdown_code != 0:
                finish_run(status="failed", exitCode=shutdown_code)
                return shutdown_code

        if profile and not no_build:
            mark_profile_build_started(profile)
        if not no_build and not getattr(args, "skip_restore", False):
            restore_code = run_step("restore", ["dotnet", "restore", project, "--verbosity", verbosity, f"/p:Configuration={configuration}", *msbuild_args])
            if restore_code != 0:
                finish_run(status="failed", exitCode=restore_code)
                return restore_code

        if not no_build:
            build_code = run_step(
                "build",
                [
                    "dotnet",
                    "build",
                    project,
                    "-c",
                    configuration,
                    "--verbosity",
                    verbosity,
                    "-nologo",
                    "--no-restore",
                    *msbuild_args,
                ],
            )
            if build_code != 0:
                finish_run(status="failed", exitCode=build_code)
                return build_code
            if profile:
                mark_profile_built(profile)

        test_command = [
            "dotnet",
            "test",
            project,
            "-c",
            configuration,
            "--verbosity",
            verbosity,
            "-nologo",
            "--no-build",
            "--no-restore",
            "--results-directory",
            str(results_directory),
        ]
        if getattr(args, "filter", ""):
            test_command.extend(["--filter", getattr(args, "filter")])
        if getattr(args, "settings", None):
            test_command.extend(["--settings", getattr(args, "settings")])
        loggers = list(getattr(args, "logger", None) or ["console;verbosity=normal"])
        if not any(logger.split(";", 1)[0].strip().lower() == "trx" for logger in loggers):
            # A TRX file lets the run report what was skipped and why (see gated_tests.summarize_trx).
            from gated_tests import SUMMARY_TRX
            loggers.append(f"trx;LogFileName={SUMMARY_TRX}")
        for logger in loggers:
            test_command.extend(["--logger", logger])
        for collector in getattr(args, "collect", []) or []:
            test_command.extend(["--collect", collector])
        test_command.extend(msbuild_args)

        # A console logger the caller chose is output they asked to see.
        own_console = any(logger.split(";", 1)[0].strip().lower() == "console" for logger in getattr(args, "logger", None) or [])
        test_code = run_step("test", test_command, stream=not concise or own_console)
        if test_code != 0 and no_build:
            print(
                "Tests failed while reusing outputs (--no-build --no-restore). "
                "If outputs are missing or incompatible, rerun without --no-build using the same "
                "project, configuration, framework, runtime, properties, and isolation selection.",
                file=sys.stderr,
            )
        test_results = None
        try:
            from gated_tests import render_trx_summary, summarize_trx
            test_results = summarize_trx(results_directory)
            if test_results:
                print("\n".join(render_trx_summary(test_results)))
        except (OSError, ValueError, ImportError) as exc:
            print(f"WARN: could not summarize TRX results: {exc}", file=sys.stderr)
        failure_reason = None
        if test_code == 0 and test_results is not None and test_results.get("total") == 0:
            # `dotnet test` exits 0 when nothing ran ("No test matches the given testcase filter").
            # A run that executed no test is not evidence, so it is not recorded as passed.
            test_code = NO_TESTS_EXECUTED_EXIT_CODE
            failure_reason = "no-tests-executed"
            test_filter = getattr(args, "filter", "")
            print(
                "No tests executed: "
                + (f"the filter `{test_filter}` matched nothing in {project}. Check the class or method name "
                   "(FullyQualifiedName~<TestClass>) and that the test lives in this project."
                   if test_filter else f"{project} ran zero tests.")
                + " This run is recorded as failed, not passed.",
                file=sys.stderr,
            )
        status = "passed" if test_code == 0 else "failed"
        finish_run(
            status=status,
            exitCode=test_code,
            resultsDirectory=str(results_directory),
            testResults=test_results,
            failureReason=failure_reason,
        )
        print(f"Validation run artifact: {run_path}")
        return test_code
    except (ValueError, OSError) as exc:
        finish_run(status="failed", exitCode=2, error=str(exc))
        print(str(exc), file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        finish_run(status="interrupted", exitCode=130)
        return 130
    finally:
        if lock_acquired:
            _release_validation_lock(REPO_ROOT, run_id)


# ---------------------------------------------------------------------------
# collect-debug command
# ---------------------------------------------------------------------------


def cmd_collect_debug(args: argparse.Namespace) -> int:
    project: str = getattr(args, "project", "Meridian.sln")
    configuration: str = getattr(args, "configuration", "Release")
    bundle_dir = REPO_ROOT / "debug-bundle"
    bundle_dir.mkdir(exist_ok=True)

    print(f"Collecting debug bundle for {project} ({configuration}) -> {bundle_dir}")

    info: dict = {
        "timestamp": _utc_now(),
        "project": project,
        "configuration": configuration,
        "platform": platform.platform(),
        "python": platform.python_version(),
    }

    result = _run(["dotnet", "--version"])
    info["dotnet"] = result.stdout.strip() if result.returncode == 0 else "unavailable"

    result = _run(["git", "rev-parse", "HEAD"])
    info["git_sha"] = result.stdout.strip() if result.returncode == 0 else "unavailable"

    result = _run(["git", "status", "--short"])
    info["git_status"] = result.stdout.strip() if result.returncode == 0 else "unavailable"

    out_file = bundle_dir / "debug-info.json"
    out_file.write_text(json.dumps(info, indent=2), encoding="utf-8")
    print(f"Debug bundle written to {out_file}")
    return 0


# ---------------------------------------------------------------------------
# build-profile command
# ---------------------------------------------------------------------------


def cmd_build_profile(_args: argparse.Namespace) -> int:
    print("Building with timing information...")
    start = datetime.now(timezone.utc)
    result = _run_dotnet_writer(
        [
            "dotnet",
            "build",
            "Meridian.sln",
            "-c",
            "Release",
            "/p:EnableWindowsTargeting=true",
            "--verbosity",
            "normal",
        ],
        capture=False,
    )
    elapsed = (datetime.now(timezone.utc) - start).total_seconds()
    print(f"\nBuild completed in {elapsed:.1f}s (exit code {result.returncode})")
    return result.returncode


# ---------------------------------------------------------------------------
# validate-data command
# ---------------------------------------------------------------------------


def cmd_validate_data(args: argparse.Namespace) -> int:
    directory: str = getattr(args, "directory", "data/")
    data_dir = REPO_ROOT / directory

    if not data_dir.is_dir():
        print(f"Data directory not found: {data_dir}")
        print("Nothing to validate.")
        return 0

    jsonl_files = list(data_dir.rglob("*.jsonl"))
    if not jsonl_files:
        print(f"No .jsonl files found under {data_dir}")
        return 0

    errors = 0
    for f in jsonl_files:
        for lineno, line in enumerate(f.read_text(encoding="utf-8").splitlines(), start=1):
            line = line.strip()
            if not line:
                continue
            try:
                json.loads(line)
            except json.JSONDecodeError as exc:
                print(f"  {f.relative_to(REPO_ROOT)}:{lineno}: {exc}")
                errors += 1

    if errors:
        print(f"\n{errors} JSON parse error(s) found.")
        return 1

    print(f"Validated {len(jsonl_files)} JSONL file(s) — no errors.")
    return 0


# ---------------------------------------------------------------------------
# analyze-errors command
# ---------------------------------------------------------------------------

_ERROR_PATTERNS: list[tuple[re.Pattern, str]] = [
    (re.compile(r"error NU1008"), "CPM violation: remove Version= from PackageReference"),
    (re.compile(r"error NETSDK1100"), "Add /p:EnableWindowsTargeting=true to build command"),
    (re.compile(r"error CS\d+"), "C# compile error"),
    (re.compile(r"error FS\d+"), "F# compile error"),
    (re.compile(r"error MSB\d+"), "MSBuild error"),
]


def cmd_analyze_errors(_args: argparse.Namespace) -> int:
    """Read build output from stdin and report known error patterns."""
    lines = sys.stdin.read().splitlines()
    found: list[str] = []
    for line in lines:
        print(line)
        for pattern, hint in _ERROR_PATTERNS:
            if pattern.search(line):
                found.append(f"  Hint: {hint}  ({line.strip()[:120]})")

    if found:
        print()
        print("Known error patterns detected:")
        for msg in found:
            print(msg)
        return 1
    return 0


# ---------------------------------------------------------------------------
# build-graph command
# ---------------------------------------------------------------------------


def cmd_build_graph(args: argparse.Namespace) -> int:
    project: str = getattr(args, "project", "Meridian.sln")
    print(f"Generating dependency graph for {project}...")
    result = _run_dotnet_writer(
        ["dotnet", "build", project, "/p:EnableWindowsTargeting=true", "--graph", "--verbosity", "quiet"],
        capture=False,
    )
    return result.returncode


# ---------------------------------------------------------------------------
# fingerprint command
# ---------------------------------------------------------------------------


def cmd_fingerprint(args: argparse.Namespace) -> int:
    configuration: str = getattr(args, "configuration", "Release")
    print(f"Generating build fingerprint ({configuration})...")

    result = _run(["git", "rev-parse", "HEAD"])
    sha = result.stdout.strip() if result.returncode == 0 else "unknown"

    result = _run(["git", "describe", "--tags", "--always"])
    tag = result.stdout.strip() if result.returncode == 0 else "unknown"

    result = _run(["dotnet", "--version"])
    dotnet_ver = result.stdout.strip() if result.returncode == 0 else "unknown"

    fingerprint = {
        "timestamp": _utc_now(),
        "configuration": configuration,
        "git_sha": sha,
        "git_tag": tag,
        "dotnet": dotnet_ver,
        "platform": platform.platform(),
    }
    print(json.dumps(fingerprint, indent=2))
    return 0




def _is_sensitive_env_var(name: str) -> bool:
    lowered = name.lower()
    sensitive_markers = (
        "key",
        "secret",
        "token",
        "password",
        "connection_string",
        "connectionstring",
        "connstr",
        "sas",
        "private",
        "credential",
    )
    return any(marker in lowered for marker in sensitive_markers)


def _mask_env_value(value: str) -> str:
    if not value:
        return ""
    if len(value) <= 4:
        return "****"
    return f"{value[:2]}***{value[-1]}"


def _safe_env_snapshot() -> dict[str, str]:
    return {
        key: ("<redacted>" if _is_sensitive_env_var(key) else value)
        for key, value in os.environ.items()
    }

# ---------------------------------------------------------------------------
# env-capture command
# ---------------------------------------------------------------------------


def cmd_env_capture(args: argparse.Namespace) -> int:
    name: str = getattr(args, "name", "snapshot")
    snapshots_dir = REPO_ROOT / ".ai" / "env-snapshots"
    snapshots_dir.mkdir(parents=True, exist_ok=True)

    snapshot: dict = {
        "name": name,
        "timestamp": _utc_now(),
        "platform": platform.platform(),
        "python": platform.python_version(),
        "env": _safe_env_snapshot(),
    }

    result = _run(["dotnet", "--version"])
    snapshot["dotnet"] = result.stdout.strip() if result.returncode == 0 else "unavailable"

    out = snapshots_dir / f"{name}.json"
    out.write_text(json.dumps(snapshot, indent=2), encoding="utf-8")
    print(f"Environment snapshot saved to {out}")
    return 0


# ---------------------------------------------------------------------------
# env-diff command
# ---------------------------------------------------------------------------


def cmd_env_diff(args: argparse.Namespace) -> int:
    env1: str = args.env1
    env2: str = args.env2
    snapshots_dir = REPO_ROOT / ".ai" / "env-snapshots"

    f1 = snapshots_dir / f"{env1}.json"
    f2 = snapshots_dir / f"{env2}.json"

    if not f1.exists():
        print(f"Snapshot not found: {f1}")
        return 1
    if not f2.exists():
        print(f"Snapshot not found: {f2}")
        return 1

    d1: dict = json.loads(f1.read_text(encoding="utf-8"))
    d2: dict = json.loads(f2.read_text(encoding="utf-8"))

    def _flat(d: dict, prefix: str = "") -> dict:
        out: dict = {}
        for k, v in d.items():
            key = f"{prefix}.{k}" if prefix else k
            if isinstance(v, dict):
                out.update(_flat(v, key))
            else:
                out[key] = str(v)
        return out

    flat1 = _flat(d1)
    flat2 = _flat(d2)
    all_keys = sorted(set(flat1) | set(flat2))

    diffs = 0
    for key in all_keys:
        v1 = flat1.get(key, "<missing>")
        v2 = flat2.get(key, "<missing>")
        if v1 != v2:
            print(f"  {key}:")
            display_v1 = "<redacted>" if _is_sensitive_env_var(key) else _mask_env_value(v1)
            display_v2 = "<redacted>" if _is_sensitive_env_var(key) else _mask_env_value(v2)
            print(f"    {env1}: {display_v1}")
            print(f"    {env2}: {display_v2}")
            diffs += 1

    if diffs == 0:
        print("No differences found.")
    else:
        print(f"\n{diffs} difference(s) between {env1} and {env2}.")
    return 0


# ---------------------------------------------------------------------------
# bisect command
# ---------------------------------------------------------------------------


def cmd_bisect(args: argparse.Namespace) -> int:
    good: str = args.good
    bad: str = args.bad
    print(f"Build bisect: good={good}, bad={bad}")
    print("To bisect manually, run:")
    print(f"  git bisect start")
    print(f"  git bisect bad {bad}")
    print(f"  git bisect good {good}")
    print("  git bisect run dotnet build Meridian.sln /p:EnableWindowsTargeting=true -c Release -q")
    return 0


# ---------------------------------------------------------------------------
# metrics command
# ---------------------------------------------------------------------------


def cmd_metrics(_args: argparse.Namespace) -> int:
    print("Build metrics summary")
    print("=" * 40)

    result = _run(["git", "log", "--oneline", "-20"])
    commits = result.stdout.strip().splitlines() if result.returncode == 0 else []
    print(f"  Recent commits analysed : {len(commits)}")

    def count_cs_files(base: Path) -> int:
        # Prune before descending: src/ also holds the dashboard's node_modules tree.
        count = 0
        for _current, directories, files in base.walk():
            directories[:] = [name for name in directories if name != "node_modules"]
            count += sum(1 for name in files if name.endswith(".cs"))
        return count

    src_count = count_cs_files(REPO_ROOT / "src") if (REPO_ROOT / "src").is_dir() else 0
    test_count = count_cs_files(REPO_ROOT / "tests") if (REPO_ROOT / "tests").is_dir() else 0
    print(f"  C# source files         : {src_count}")
    print(f"  C# test files           : {test_count}")
    return 0


# ---------------------------------------------------------------------------
# history command
# ---------------------------------------------------------------------------


def cmd_history(_args: argparse.Namespace) -> int:
    print("Build history (last 10 commits)")
    print("=" * 40)
    result = _run(["git", "log", "--oneline", "-10"])
    if result.returncode == 0:
        for line in result.stdout.strip().splitlines():
            print(f"  {line}")
    else:
        print("  Unable to retrieve git history.")
    return 0


# ---------------------------------------------------------------------------
# Argument parser
# ---------------------------------------------------------------------------


def cmd_regen(args: argparse.Namespace) -> int:
    """Use the maintained catalog without staging or blessing review baselines."""
    unmerged = _run(["git", "ls-files", "--unmerged", "-z"])
    if unmerged.returncode:
        print("Could not inspect the merge state; regeneration was not started.", file=sys.stderr)
        return 2
    if unmerged.stdout:
        print("Resolve source/prose conflicts with the generated merge recovery procedure before regeneration.", file=sys.stderr)
        return 2
    # Someone may be editing this checkout while generators run, above all from the post-merge hook.
    command = [sys.executable, "build/scripts/run-maintained-generation.py", "--keep-unexpected"]
    if args.docs_only:
        command.append("--docs-only")
    result = _run_passthrough(command)
    if result or args.fix:
        return result
    return _run_passthrough([sys.executable, "build/scripts/ci/check-generated-output.py"])


VERBOSITY_HELP = ("Stream dotnet's own output at this level. By default only errors, warnings in changed files, "
                  "failed tests and progress are shown, and the full output is kept in .ai/build-logs/.")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="buildctl",
        description="Meridian build control utility",
    )
    sub = parser.add_subparsers(dest="command", required=True)

    # read-only focused validation recommendations
    p_recommend = sub.add_parser("recommend-validation", help="Recommend focused checks without running them")
    p_recommend.add_argument("--root", type=Path, default=REPO_ROOT)
    p_recommend.add_argument("--changed-file", action="append", default=[])
    p_recommend.add_argument("--from-git", action="store_true", help="Include staged, unstaged and untracked changes")
    p_recommend.add_argument("--base", help="Include committed changes since the merge base with REF, plus local changes")
    p_recommend.add_argument("--json", action="store_true", help="Emit structured JSON instead of text")
    p_recommend.add_argument("--output", type=Path)
    p_recommend.add_argument("--fresh", action="store_true", help="Recommend fresh .NET outputs instead of incremental session profiles.")

    # doctor
    p_doctor = sub.add_parser("doctor", help="Run environment health check")
    p_doctor.add_argument("--quick", action="store_true", help="Skip dotnet restore")
    p_doctor.add_argument(
        "--profile", choices=PROFILE_NAMES,
        help="Check prerequisites for the selected workflow without restoring or building",
    )
    p_doctor.add_argument(
        "--json", action="store_true",
        help="Output prerequisite profile checks as JSON (requires --profile)",
    )
    p_doctor.add_argument(
        "--no-fail-on-warn",
        action="store_true",
        dest="no_fail_on_warn",
        help="Exit 0 even if warnings are present",
    )

    # build
    p_build = sub.add_parser("build", help="Restore once and build, showing errors and keeping the full log")
    p_build.add_argument("--project", default="Meridian.sln")
    p_build.add_argument("--configuration", default="Release")
    p_build.add_argument("--framework")
    p_build.add_argument("--runtime")
    p_build.add_argument("--verbosity", help=VERBOSITY_HELP)
    p_build.add_argument("--skip-restore", action="store_true")
    p_build.add_argument("--full-wpf-build", action="store_true")
    p_build.add_argument("--shutdown-build-servers", action="store_true")
    p_build.add_argument("--isolation-key")
    build_output = p_build.add_mutually_exclusive_group()
    build_output.add_argument("--profile", help="Persistent worktree or session:<name> build outputs.")
    build_output.add_argument("--fresh", action="store_true", help="Build with a fresh isolation key.")
    p_build.add_argument("--queue", action="store_true", help="Wait for the shared output lock.")
    p_build.add_argument("--queue-timeout-seconds", type=int, default=300)
    p_build.add_argument(
        "--isolation-retention-days",
        type=int,
        default=_default_isolation_retention_days(),
        help=(
            "Prune isolated artifacts/bin and artifacts/obj output directories older than this "
            "many days before an isolated build; set 0 to disable age-based pruning."
        ),
    )
    p_build.add_argument(
        "--isolation-retain-latest",
        type=int,
        default=_default_isolation_retain_latest(),
        help=(
            "Retain this many newest isolated artifacts/bin and artifacts/obj output directories "
            "per root before count-based pruning; set 0 to disable count-based pruning."
        ),
    )
    p_build.add_argument(
        "--isolation-max-root-size-mb",
        type=int,
        default=_default_isolation_max_root_size_mb(),
        help=(
            "Prune oldest isolated artifacts/bin and artifacts/obj output directories when either "
            "root exceeds this many MB; set 0 to disable size-based pruning."
        ),
    )
    p_build.add_argument("--property", action="append", default=[])

    # test
    p_test = sub.add_parser("test", help="Run contention-aware .NET tests with optional isolated outputs")
    p_test.add_argument("--lane", default="dotnet", choices=["dotnet"], help="Validation lane to run.")
    p_test.add_argument("--project", default="tests/Meridian.Tests/Meridian.Tests.csproj")
    p_test.add_argument("--configuration", default="Release")
    p_test.add_argument("--framework")
    p_test.add_argument("--runtime")
    p_test.add_argument("--filter", default="")
    p_test.add_argument("--verbosity", help=VERBOSITY_HELP)
    p_test.add_argument("--skip-restore", action="store_true")
    p_test.add_argument(
        "--no-build",
        action="store_true",
        help="Skip restore and build; reuse compatible outputs with --profile, an existing --isolation-key, or --no-isolation.",
    )
    p_test.add_argument("--no-isolation", action="store_true")
    p_test.add_argument("--full-wpf-build", action="store_true")
    p_test.add_argument("--shutdown-build-servers", action="store_true")
    p_test.add_argument("--allow-concurrent", action="store_true", help="Ignore external process detection; the shared output lock remains mandatory.")
    p_test.add_argument("--queue", action="store_true", help="Wait for the validation lock and active repo build processes.")
    p_test.add_argument("--queue-timeout-seconds", type=int, default=300)
    p_test.add_argument("--run-id")
    p_test.add_argument("--task-id", help="Explicit task identity for observed validation attempts; use a unique ID per task.")
    p_test.add_argument("--edit-started-at", help="Observed edit start as an ISO 8601 timestamp with timezone; warm edit-to-result timing is unavailable when omitted.")
    p_test.add_argument("--isolation-key", default="auto")
    test_output = p_test.add_mutually_exclusive_group()
    test_output.add_argument("--profile", help="Persistent worktree or session:<name> build outputs.")
    test_output.add_argument("--fresh", action="store_true", help="Use fresh isolation (the default) for independent validation.")
    p_test.add_argument("--results-directory", help="Report root; each run writes a unique run-ID subdirectory.")
    p_test.add_argument("--settings")
    p_test.add_argument("--logger", action="append", default=None)
    p_test.add_argument("--collect", action="append", default=[])
    p_test.add_argument(
        "--isolation-retention-days",
        type=int,
        default=_default_isolation_retention_days(),
        help="Prune isolated artifacts/bin and artifacts/obj output directories older than this many days.",
    )
    p_test.add_argument(
        "--isolation-retain-latest",
        type=int,
        default=_default_isolation_retain_latest(),
        help="Retain this many newest isolated artifacts/bin and artifacts/obj output directories per root.",
    )
    p_test.add_argument(
        "--isolation-max-root-size-mb",
        type=int,
        default=_default_isolation_max_root_size_mb(),
        help="Prune oldest isolated artifacts when either root exceeds this many MB.",
    )
    p_test.add_argument("--property", action="append", default=[])

    # regen
    p_regen = sub.add_parser("regen", help="Regenerate maintained outputs and check committed review material freshness")
    p_regen.add_argument("--fix", action="store_true", help="Keep regenerated outputs for review without requiring an already-fresh commit; never stage or commit")
    p_regen.add_argument("--docs-only", action="store_true", help="Run documentation generation without the browser build")

    # validation-status
    p_status = sub.add_parser("validation-status", help="Show local validation lock and active build/test processes")
    p_status.add_argument("--summary", action="store_true")
    p_status.add_argument("--json-output")
    p_status.add_argument("--fail-on-active", action="store_true")

    # collect-debug
    p_cd = sub.add_parser("collect-debug", help="Collect debug bundle")
    p_cd.add_argument("--project", default="Meridian.sln")
    p_cd.add_argument("--configuration", default="Release")

    # build-profile
    sub.add_parser("build-profile", help="Build with timing information")

    # validate-data
    p_vd = sub.add_parser("validate-data", help="Validate JSONL data files")
    p_vd.add_argument("--directory", default="data/")

    # analyze-errors
    sub.add_parser("analyze-errors", help="Analyse build output for known error patterns (reads stdin)")

    # build-graph
    p_bg = sub.add_parser("build-graph", help="Generate dependency graph")
    p_bg.add_argument("--project", default="Meridian.sln")

    # fingerprint
    p_fp = sub.add_parser("fingerprint", help="Generate build fingerprint")
    p_fp.add_argument("--configuration", default="Release")

    # env-capture
    p_ec = sub.add_parser("env-capture", help="Capture environment snapshot")
    p_ec.add_argument("name", nargs="?", default="snapshot")

    # env-diff
    p_ed = sub.add_parser("env-diff", help="Compare two environment snapshots")
    p_ed.add_argument("env1")
    p_ed.add_argument("env2")

    # bisect
    p_bisect = sub.add_parser("bisect", help="Build bisect helper")
    p_bisect.add_argument("--good", required=True)
    p_bisect.add_argument("--bad", required=True)

    # metrics
    sub.add_parser("metrics", help="Show build metrics summary")

    # history
    sub.add_parser("history", help="Show build history summary")

    from dev_environment import add_parser as add_environment_parser
    from validation_metrics import add_parser as add_validation_metrics_parser
    from dev_db import add_parser as add_dev_db_parser
    from fixture_index import add_parser as add_fixtures_parser
    from strategy_scaffold import add_parser as add_scaffold_parser
    from push_readiness import add_parser as add_push_readiness_parser
    from landing import add_parser as add_landing_parser
    from pr_overlap import add_parser as add_pr_overlap_parser
    from integration_env import add_parser as add_integration_env_parser
    from gated_tests import add_parser as add_gated_tests_parser
    from worktrees import add_parser as add_worktrees_parser
    from clean_generated import add_parser as add_clean_parser
    from first_ring import add_parser as add_first_ring_parser
    from consumer_impact import add_parser as add_impact_parser
    from ci_failures import add_parser as add_ci_failures_parser
    add_environment_parser(sub)
    add_integration_env_parser(sub)
    add_push_readiness_parser(sub)
    add_pr_overlap_parser(sub)
    add_landing_parser(sub)
    add_validation_metrics_parser(sub)
    add_dev_db_parser(sub)
    add_fixtures_parser(sub)
    add_scaffold_parser(sub)
    add_gated_tests_parser(sub)
    add_worktrees_parser(sub)
    add_clean_parser(sub)
    add_first_ring_parser(sub)
    add_impact_parser(sub)
    add_ci_failures_parser(sub)

    return parser


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------

def cmd_recommend_validation(args: argparse.Namespace) -> int:
    from validation_plan import run_cli
    return run_cli(args)


_COMMANDS = {
    "regen": cmd_regen,
    "recommend-validation": cmd_recommend_validation,
    "doctor": cmd_doctor,
    "build": cmd_build,
    "test": cmd_test,
    "validation-status": cmd_validation_status,
    "collect-debug": cmd_collect_debug,
    "build-profile": cmd_build_profile,
    "validate-data": cmd_validate_data,
    "analyze-errors": cmd_analyze_errors,
    "build-graph": cmd_build_graph,
    "fingerprint": cmd_fingerprint,
    "env-capture": cmd_env_capture,
    "env-diff": cmd_env_diff,
    "bisect": cmd_bisect,
    "metrics": cmd_metrics,
    "history": cmd_history,
}


def main() -> int:
    parser = build_parser()
    args = parser.parse_args()
    if args.command == "scaffold-strategy":
        from strategy_scaffold import cmd_scaffold
        return cmd_scaffold(args, REPO_ROOT)
    if args.command == "environment":
        from dev_environment import cmd_environment
        return cmd_environment(args, REPO_ROOT)
    if args.command == "push-readiness":
        from push_readiness import cmd_push_readiness
        return cmd_push_readiness(args, REPO_ROOT)
    if args.command == "landing":
        from landing import cmd_landing
        return cmd_landing(args, REPO_ROOT)
    if args.command == "pr-overlap":
        from pr_overlap import cmd_pr_overlap
        return cmd_pr_overlap(args, REPO_ROOT)
    if args.command == "integration-env":
        from integration_env import cmd_integration_env
        return cmd_integration_env(args, REPO_ROOT)
    if args.command == "validation-metrics":
        from validation_metrics import cmd_validation_metrics
        return cmd_validation_metrics(args, REPO_ROOT)
    if args.command == "dev-db":
        from dev_db import cmd_dev_db
        return cmd_dev_db(args, REPO_ROOT)
    if args.command == "fixtures":
        from fixture_index import cmd_fixtures
        return cmd_fixtures(args, REPO_ROOT)
    if args.command == "defects":
        from fixture_index import cmd_defects
        return cmd_defects(args, REPO_ROOT)
    if args.command == "gated-tests":
        from gated_tests import cmd_gated_tests
        return cmd_gated_tests(args, REPO_ROOT)
    if args.command == "worktrees":
        from worktrees import cmd_worktrees
        return cmd_worktrees(args, REPO_ROOT)
    if args.command == "clean":
        from clean_generated import cmd_clean
        return cmd_clean(args, REPO_ROOT)
    if args.command == "first-ring":
        from first_ring import cmd_first_ring
        return cmd_first_ring(args, REPO_ROOT)
    if args.command == "impact":
        from consumer_impact import cmd_impact
        return cmd_impact(args, REPO_ROOT)
    if args.command == "ci-failures":
        from ci_failures import cmd_ci_failures
        return cmd_ci_failures(args, REPO_ROOT)
    handler = _COMMANDS.get(args.command)
    if handler is None:
        print(f"Unknown command: {args.command}", file=sys.stderr)
        return 2
    return handler(args)


if __name__ == "__main__":
    run_console.prepare_stdout()
    sys.exit(main())
