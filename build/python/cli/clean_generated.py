"""Preview or remove regenerable build output in this checkout on any platform.

`buildctl.py clean` is the cross-platform counterpart of ``scripts/dev/cleanup-generated.ps1``,
which needs PowerShell and so did nothing on a Linux checkout or container without ``pwsh``. It
selects the same categories (pinned by ``tests/scripts/test_buildctl_clean.py`` against the
PowerShell lists) and applies the same tracked-content guard, with three extra guards:

* It previews by default. Nothing is deleted without ``--execute``.
* ``--execute`` takes ``.ai/locks/validation.lock`` (the lock ``buildctl build``/``test`` use) for the
  whole plan-and-remove and refuses if another run holds it, because removing ``bin``/``obj`` under
  a running build corrupts that run. ``buildctl validation-status`` shows the holder.
* It never descends into, or removes a directory containing, a nested Git checkout (a ``.git`` file
  or folder), so a linked worktree placed inside this tree keeps its work and outputs, and it never
  follows or removes symbolic links.

It never touches ``artifacts/dev-db`` (use ``buildctl dev-db reset``), ``artifacts/provider-validation``,
``.ai/validation-runs`` evidence, tracked files, or anything outside the repository root.

Exit codes: 0 preview or clean removal, 1 some removals failed, 2 usage error, 3 refused (lock held).
"""
from __future__ import annotations

import argparse
import contextlib
import fnmatch
import json
import os
import shutil
import stat
import subprocess
import sys
from dataclasses import asdict, dataclass
from datetime import datetime, timezone
from pathlib import Path
import uuid

EXIT_OK = 0
EXIT_PARTIAL = 1
EXIT_USAGE = 2
EXIT_REFUSED = 3

VALIDATION_LOCK = Path(".ai") / "locks" / "validation.lock"

# --- Category lists. Keep in step with scripts/dev/cleanup-generated.ps1 (parity test enforces). ---
GENERATED_DIRECTORY_NAMES = ("bin", "obj", "TestResults", "BenchmarkDotNet.Artifacts")
SKIPPED_DIRECTORY_NAMES = (".git", ".vs", ".idea", "node_modules")
SKIPPED_FIRST_SEGMENTS = (
    ".agents", ".claude", ".codex", ".tmp", "archive", "artifacts", "data", "docs",
    "Meridian Design System", "output", "plugins", "wwwroot",
)
ARTIFACT_CONTAINERS = ("artifacts/bin", "artifacts/obj", "artifacts/publish")
TMP_DIRECTORY_PATTERNS = (
    "codex-*", "dashboard-dev", "gh-run-*", "gitleaks-*", "localappdata", "logs", "MSBuildTemp*", "tools",
)
TMP_FILE_PATTERNS = ("*.log", "*.tmp", "*.pid", "*.exitcode")
TEMP_DIRECTORIES = (".buildtmp", "temp", "output", "src/Meridian.Ui/dashboard/.tmp")
LOG_DIRECTORIES = ("logs", "diagnostic-logs")
ARTIFACT_LOG_PATTERNS = ("*.log", "*.tmp", "*.pid", "*.exitcode", "*_stdout.txt", "*_stderr.txt")
# Never candidates, even under --include-logs: database lifecycle state and retained evidence.
PROTECTED_ARTIFACT_ROOTS = ("artifacts/dev-db", "artifacts/provider-validation")


@dataclass
class Entry:
    path: str          # repository-relative, forward slashes
    kind: str          # "directory" or "file"
    reason: str
    bytes: int = 0
    skipped: str | None = None
    error: str | None = None


class CleanError(Exception):
    def __init__(self, message: str, code: int = EXIT_REFUSED):
        super().__init__(message)
        self.code = code


def _rel(repo_root: Path, path: Path) -> str:
    return path.relative_to(repo_root).as_posix()


def _is_nested_checkout(directory: Path) -> bool:
    return (directory / ".git").exists()


def _skip_traversal(repo_root: Path, directory: Path, *, node_modules_scan: bool) -> bool:
    if directory.is_symlink():
        return True
    skipped_names = (".git", ".vs", ".idea") if node_modules_scan else SKIPPED_DIRECTORY_NAMES
    if directory.name in skipped_names:
        return True
    relative = _rel(repo_root, directory)
    if relative.split("/", 1)[0] in SKIPPED_FIRST_SEGMENTS:
        return True
    if relative in ARTIFACT_CONTAINERS:
        return True
    return _is_nested_checkout(directory)


def _walk_for(repo_root: Path, names: tuple[str, ...], reason: str, *, node_modules_scan: bool = False) -> list[Entry]:
    found: list[Entry] = []
    pending = [repo_root]
    while pending:
        current = pending.pop()
        try:
            children = sorted((child for child in current.iterdir() if child.is_dir()), key=lambda p: p.name)
        except OSError:
            continue
        for child in children:
            if _skip_traversal(repo_root, child, node_modules_scan=node_modules_scan):
                continue
            if child.name in names:
                found.append(Entry(_rel(repo_root, child), "directory", reason))
                continue
            pending.append(child)
    return found


def _children(repo_root: Path, relative_root: str, reason: str) -> list[Entry]:
    root = repo_root / relative_root
    if root.is_symlink() or not root.is_dir():
        return []
    return [Entry(_rel(repo_root, child), "directory", reason)
            for child in sorted(root.iterdir()) if child.is_dir()]


def _matching_files(repo_root: Path, root: Path, patterns: tuple[str, ...], reason: str, *, recurse: bool) -> list[Entry]:
    if root.is_symlink() or not root.is_dir():
        return []
    if not recurse:
        files = list(root.iterdir())
    else:
        files = []
        for current, directories, names in os.walk(root, followlinks=False):
            here = Path(current)
            # Prune protected roots, nested checkouts and symlinked directories before descending.
            directories[:] = [name for name in directories
                              if not (here / name).is_symlink()
                              and _rel(repo_root, here / name) not in PROTECTED_ARTIFACT_ROOTS
                              and not _is_nested_checkout(here / name)]
            files.extend(here / name for name in names)
    return [Entry(_rel(repo_root, path), "file", reason)
            for path in sorted(files)
            if path.is_file() and not path.is_symlink() and any(fnmatch.fnmatch(path.name, pattern) for pattern in patterns)]


def _ancestor_problem(repo_root: Path, relative: str) -> str | None:
    """Why a candidate must be kept because of a directory between it and the repository root.

    The tracked-content checks consult this repository's index through the candidate's own path, so
    they say nothing about files reached through a symbolic-link parent or owned by a nested checkout.
    """
    current = repo_root
    for part in relative.split("/")[:-1]:
        current = current / part
        if current.is_symlink():
            return "Beneath a symbolic-link directory; not followed or removed"
        if _is_nested_checkout(current):
            return "Beneath a nested Git checkout"
    return None


def _contains_checkout(directory: Path) -> bool:
    """True when the directory is, or holds anywhere below it, a Git checkout (``.git`` file or folder)."""
    for _current, directories, names in os.walk(directory, followlinks=False):
        if ".git" in directories or ".git" in names:
            return True
    return False


def collect_candidates(repo_root: Path, *, include_temp: bool = False, include_logs: bool = False,
                       include_visual_studio: bool = False, include_node_modules: bool = False) -> list[Entry]:
    entries = _walk_for(repo_root, GENERATED_DIRECTORY_NAMES, "Generated .NET build/test output")
    wpf = repo_root / "src" / "Meridian.Wpf"
    entries += _matching_files(repo_root, wpf, ("*_wpftmp.csproj",), "Stale WPF temporary project file", recurse=False)
    entries += _children(repo_root, "artifacts/bin", "Isolated MSBuild output")
    entries += _children(repo_root, "artifacts/obj", "Isolated MSBuild intermediate output")
    entries += _children(repo_root, "artifacts/publish", "Generated publish output")
    if include_temp:
        for relative in TEMP_DIRECTORIES:
            if (repo_root / relative).is_dir():
                entries.append(Entry(relative, "directory", "Temporary workspace output"))
        tmp = repo_root / ".tmp"
        if tmp.is_dir() and not tmp.is_symlink():
            for child in sorted(tmp.iterdir()):
                if child.is_dir() and any(fnmatch.fnmatch(child.name, p) for p in TMP_DIRECTORY_PATTERNS):
                    entries.append(Entry(_rel(repo_root, child), "directory", "Temporary workspace output"))
            entries += _matching_files(repo_root, tmp, TMP_FILE_PATTERNS, "Temporary workspace output", recurse=False)
    if include_logs:
        for relative in LOG_DIRECTORIES:
            if (repo_root / relative).is_dir():
                entries.append(Entry(relative, "directory", "Generated log files"))
        entries += _matching_files(repo_root, repo_root / "artifacts", ARTIFACT_LOG_PATTERNS,
                                   "Generated artifact log or process sidecar", recurse=True)
    if include_visual_studio and (repo_root / ".vs").is_dir():
        entries.append(Entry(".vs", "directory", "Visual Studio local cache"))
    if include_node_modules:
        entries += _walk_for(repo_root, ("node_modules",), "Restorable Node.js dependencies", node_modules_scan=True)
    unique: dict[str, Entry] = {}
    for entry in entries:
        unique.setdefault(entry.path, entry)
    return [unique[key] for key in sorted(unique)]


def _tracked_paths(repo_root: Path) -> list[str]:
    result = subprocess.run(["git", "-C", str(repo_root), "ls-files", "-z"],
                            capture_output=True, text=True, check=False)
    if result.returncode != 0:
        raise CleanError(f"git ls-files failed: {result.stderr.strip() or 'not a Git checkout'}", EXIT_PARTIAL)
    return [path for path in result.stdout.split("\0") if path]


def _size(path: Path) -> int:
    if path.is_symlink():
        return 0
    if path.is_file():
        return path.stat().st_size
    total = 0
    for root, _dirs, files in os.walk(path, followlinks=False):
        for name in files:
            try:
                total += os.lstat(os.path.join(root, name)).st_size
            except OSError:
                pass
    return total


def plan(repo_root: Path, **options: bool) -> list[Entry]:
    """Resolve candidates, then mark the ones that must be kept and why."""
    repo_root = repo_root.resolve()
    tracked = _tracked_paths(repo_root)
    tracked_set = set(tracked)
    tracked_dirs: set[str] = set()
    for path in tracked:
        parts = path.split("/")[:-1]
        for index in range(1, len(parts) + 1):
            tracked_dirs.add("/".join(parts[:index]))
    entries = collect_candidates(repo_root, **options)
    for entry in entries:
        absolute = repo_root / entry.path
        if absolute.is_symlink():
            entry.skipped = "Symbolic link; not followed or removed"
            continue
        ancestor = _ancestor_problem(repo_root, entry.path)
        if ancestor:
            entry.skipped = ancestor
            continue
        try:
            absolute.resolve().relative_to(repo_root)
        except ValueError:
            entry.skipped = "Resolves outside the repository"
            continue
        if entry.kind == "file" and entry.path in tracked_set:
            entry.skipped = "File is tracked content"
            continue
        if entry.kind == "directory" and entry.path in tracked_dirs:
            entry.skipped = "Contains tracked files"
            continue
        if entry.kind == "directory" and _contains_checkout(absolute):
            # The outer repository's tracked list says nothing about a nested checkout's work.
            entry.skipped = "Is or contains a nested Git checkout"
            continue
        entry.bytes = _size(absolute)
    return entries


def _remove_readonly(function, path, _excinfo) -> None:
    # Windows marks some restored/generated files read-only; clear it and retry once.
    os.chmod(path, stat.S_IWRITE)
    function(path)


def execute(repo_root: Path, entries: list[Entry]) -> None:
    for entry in entries:
        if entry.skipped:
            continue
        absolute = repo_root.resolve() / entry.path
        try:
            if not absolute.exists():
                continue  # removed by an earlier run or a parent entry; rerunning is safe
            if entry.kind == "directory":
                if sys.version_info >= (3, 12):
                    shutil.rmtree(absolute, onexc=_remove_readonly)
                else:
                    shutil.rmtree(absolute, onerror=_remove_readonly)
            else:
                absolute.unlink()
        except OSError as error:
            entry.error = f"{type(error).__name__}: {error.strerror or error}"


def format_bytes(count: int) -> str:
    for unit, size in (("GB", 1 << 30), ("MB", 1 << 20), ("KB", 1 << 10)):
        if count >= size:
            return f"{count / size:.2f} {unit}"
    return f"{count} B"


def reclaimable_bytes(repo_root: Path) -> int:
    """Bytes the default (no --include-*) clean would free; used by `buildctl worktrees --sizes`."""
    return sum(entry.bytes for entry in plan(repo_root) if not entry.skipped)


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "clean",
        help="Preview (default) or remove regenerable build output in this checkout on any platform",
        description="Cross-platform counterpart of scripts/dev/cleanup-generated.ps1. Previews unless --execute.",
    )
    parser.add_argument("--execute", action="store_true", help="Remove the previewed paths (refused while a validation run holds the lock)")
    parser.add_argument("--include-node-modules", action="store_true", help="Also remove restorable node_modules directories")
    parser.add_argument("--include-temp", action="store_true", help="Also remove .buildtmp, temp, output and known .tmp/ workspaces")
    parser.add_argument("--include-logs", action="store_true", help="Also remove logs/, diagnostic-logs/ and artifact log sidecars")
    parser.add_argument("--include-visual-studio", action="store_true", help="Also remove the .vs cache")
    parser.add_argument("--json", action="store_true", help="Print the plan or result as JSON")


@contextlib.contextmanager
def validation_lock(repo_root: Path):
    """Take buildctl's validation lock (same file, O_EXCL protocol and payload) for the whole removal.

    A build or test that starts while cleanup runs then waits or refuses, instead of losing its
    outputs mid-run. Released only if it is still ours.
    """
    lock = repo_root / VALIDATION_LOCK
    lock.parent.mkdir(parents=True, exist_ok=True)
    run_id = f"clean-{datetime.now(timezone.utc):%Y%m%dT%H%M%SZ}-{uuid.uuid4().hex[:8]}"
    try:
        descriptor = os.open(str(lock), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
    except FileExistsError:
        raise CleanError(
            f"{VALIDATION_LOCK.as_posix()} exists, so a build or test run may be writing these outputs. "
            "Run `python build/python/cli/buildctl.py validation-status` and retry when it is released.") from None
    with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
        handle.write(json.dumps({"runId": run_id, "pid": os.getpid(), "command": "buildctl clean --execute",
                                 "startedAt": datetime.now(timezone.utc).isoformat()}, indent=2, sort_keys=True) + "\n")
    try:
        yield
    finally:
        try:
            if json.loads(lock.read_text(encoding="utf-8")).get("runId") == run_id:
                lock.unlink()
        except (OSError, ValueError):
            pass


def cmd_clean(args: argparse.Namespace, repo_root: Path) -> int:
    repo_root = repo_root.resolve()
    lock = repo_root / VALIDATION_LOCK
    options = dict(include_temp=args.include_temp, include_logs=args.include_logs,
                   include_visual_studio=args.include_visual_studio, include_node_modules=args.include_node_modules)
    try:
        if args.execute:
            with validation_lock(repo_root):
                entries = plan(repo_root, **options)
                execute(repo_root, entries)
        else:
            entries = plan(repo_root, **options)
    except CleanError as error:
        print(f"clean: {error}", file=sys.stderr)
        return error.code
    removable = [entry for entry in entries if not entry.skipped]
    failed = [entry for entry in removable if entry.error]
    total = sum(entry.bytes for entry in removable if not entry.error)
    if args.json:
        print(json.dumps({"mode": "execute" if args.execute else "preview", "repository": str(repo_root),
                          "lockPresent": lock.exists(), "reclaimableBytes": total,
                          "entries": [asdict(entry) for entry in entries]}, indent=2))
    else:
        print(f"Cleanup mode: {'EXECUTE' if args.execute else 'PREVIEW'}")
        print(f"Repository: {repo_root}")
        if not args.execute and lock.exists():
            print(f"Note: {VALIDATION_LOCK.as_posix()} is held; --execute will refuse until it is released.")
        if not removable:
            print("No removable generated directories or files were found.")
        for entry in sorted(removable, key=lambda e: e.bytes, reverse=True):
            status = f"  FAILED {entry.error}" if entry.error else ""
            print(f"  {format_bytes(entry.bytes):>10}  {entry.path}  ({entry.reason}){status}")
        for entry in (e for e in entries if e.skipped):
            print(f"  kept        {entry.path}  ({entry.skipped})")
        verb = "Freed" if args.execute else "Would free"
        print(f"{verb}: {format_bytes(total)} across {len(removable) - len(failed)} path(s).")
        if not args.execute and removable:
            print("Run again with --execute to remove them. Builds and restores recreate everything listed.")
    return EXIT_PARTIAL if failed else EXIT_OK
