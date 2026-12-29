"""See every linked worktree of this repository, and start a new task in its own worktree safely.

Concurrent work in Meridian (several agent or developer tasks at once) is usually done in linked
worktrees, under ``.claude/worktrees/`` or beside the checkout. Each keeps its own ``bin``/``obj``,
``artifacts/bin`` profile outputs, a ``dev-db`` cluster and possibly uncommitted work, and nothing
showed them together. ``buildctl.py worktrees`` lists them with:

* branch, HEAD and whether the worktree is the current one or the main checkout;
* uncommitted changes (staged, unstaged, untracked, conflicted) read with ``GIT_OPTIONAL_LOCKS=0``,
  so listing never rewrites another worktree's index;
* commits ahead of / behind the base (default ``origin/main``), whether HEAD is already contained
  in the base, and whether the branch's upstream was deleted (``[gone]``, typical after a merged PR);
* whether a ``buildctl`` validation lock or a running ``dev-db`` cluster says it is in use;
* with ``--sizes``, how much ``buildctl clean`` would reclaim there.

It then gives an advisory verdict. ``removable`` is printed only for a clean, unlocked worktree
whose HEAD is contained in the base, together with the ``git worktree remove`` command for you to
run. Nothing is removed, pruned, switched or reset by this module. A squash-merged branch is not
"contained"; the ``[gone]`` upstream hint is shown instead, and the verdict stays ``review``.

``worktrees add <topic>`` creates ``claude/<topic>`` (or ``--prefix codex``, or ``--branch``) from the
base in a new linked worktree. It refuses an existing branch or a non-empty path, never touches the
current checkout, and rerunning it for a worktree it already created reports that worktree.

Exit codes: 0 success, 1 Git failure, 2 refused or usage error.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path

EXIT_OK = 0
EXIT_GIT = 1
EXIT_REFUSED = 2

VALIDATION_LOCK = Path(".ai") / "locks" / "validation.lock"
DEV_DB_ROOT = Path("artifacts") / "dev-db"
DEV_DB_MARKER = "meridian-dev-db.json"
AGENT_PREFIXES = ("claude", "codex")
_TOPIC = re.compile(r"^[a-z0-9][a-z0-9._-]{0,62}$")
_READ_ENV = {**os.environ, "GIT_OPTIONAL_LOCKS": "0"}


class WorktreeError(Exception):
    def __init__(self, message: str, code: int = EXIT_REFUSED, hint: str | None = None):
        super().__init__(message)
        self.code = code
        self.hint = hint


def _git(cwd: Path, *arguments: str, check: bool = True) -> subprocess.CompletedProcess[str]:
    result = subprocess.run(["git", "-C", str(cwd), *arguments], capture_output=True, text=True,
                            env=_READ_ENV, check=False)
    if check and result.returncode != 0:
        raise WorktreeError(f"git {' '.join(arguments)} failed: {result.stderr.strip()}", EXIT_GIT)
    return result


@dataclass
class Worktree:
    path: str
    head: str | None = None
    branch: str | None = None
    detached: bool = False
    bare: bool = False
    locked: str | None = None
    prunable: str | None = None
    main: bool = False
    current: bool = False
    missing: bool = False
    staged: int = 0
    unstaged: int = 0
    untracked: int = 0
    conflicted: int = 0
    ahead: int | None = None
    behind: int | None = None
    contained_in_base: bool | None = None
    upstream: str | None = None
    upstream_gone: bool = False
    validation_lock: dict | None = None
    dev_db: list[dict] = field(default_factory=list)
    reclaimable_bytes: int | None = None
    verdict: str = "review"
    reasons: list[str] = field(default_factory=list)

    @property
    def dirty(self) -> bool:
        return bool(self.staged or self.unstaged or self.untracked or self.conflicted)


def parse_porcelain(text: str) -> list[Worktree]:
    """Parse ``git worktree list --porcelain -z`` output."""
    worktrees: list[Worktree] = []
    current: Worktree | None = None
    for record in text.split("\0"):
        if not record:
            if current is not None:
                worktrees.append(current)
                current = None
            continue
        key, _, value = record.partition(" ")
        if key == "worktree":
            current = Worktree(path=value)
        elif current is None:
            continue
        elif key == "HEAD":
            current.head = value
        elif key == "branch":
            current.branch = value.removeprefix("refs/heads/")
        elif key == "detached":
            current.detached = True
        elif key == "bare":
            current.bare = True
        elif key == "locked":
            current.locked = value or "locked"
        elif key == "prunable":
            current.prunable = value or "prunable"
    if current is not None:
        worktrees.append(current)
    if worktrees:
        worktrees[0].main = True
    return worktrees


def count_status(porcelain_z: str) -> tuple[int, int, int, int]:
    """(staged, unstaged, untracked, conflicted) from ``git status --porcelain=v1 -z``."""
    staged = unstaged = untracked = conflicted = 0
    records = porcelain_z.split("\0")
    index = 0
    while index < len(records):
        record = records[index]
        index += 1
        if len(record) < 3:
            continue
        x, y = record[0], record[1]
        if x in "RC":
            index += 1  # the rename/copy source follows as its own record
        if x == "?" and y == "?":
            untracked += 1
        elif x == "U" or y == "U" or (x, y) in (("A", "A"), ("D", "D")):
            conflicted += 1
        else:
            staged += x not in " !"
            unstaged += y not in " !"
    return staged, unstaged, untracked, conflicted


def _pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if os.name == "nt":
        result = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"], capture_output=True, text=True, check=False)
        return str(pid) in result.stdout
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    return True


def read_validation_lock(root: Path) -> dict | None:
    lock = root / VALIDATION_LOCK
    if not lock.is_file():
        return None
    try:
        payload = json.loads(lock.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {"state": "unreadable"}
    pid = payload.get("pid")
    alive = isinstance(pid, int) and _pid_alive(pid)
    return {"pid": pid, "startedAt": payload.get("startedAt"), "state": "held" if alive else "stale"}


def read_dev_db(root: Path) -> list[dict]:
    """Instances with a dev-db ownership marker; ``running`` from data/postmaster.pid."""
    instances: list[dict] = []
    state_root = root / DEV_DB_ROOT
    if not state_root.is_dir() or state_root.is_symlink():
        return instances
    for directory in sorted(state_root.iterdir()):
        marker = directory / DEV_DB_MARKER
        if directory.is_symlink() or not marker.is_file():
            continue
        try:
            data = json.loads(marker.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        running = False
        try:
            first = (directory / "data" / "postmaster.pid").read_text(encoding="utf-8").splitlines()[0]
            running = first.strip().isdigit() and _pid_alive(int(first.strip()))
        except (OSError, IndexError):
            pass
        instances.append({"name": directory.name, "port": data.get("port"), "running": running})
    return instances


def resolve_base(repo_root: Path, requested: str | None) -> str | None:
    for candidate in ([requested] if requested else ["origin/main", "main"]):
        if _git(repo_root, "rev-parse", "--verify", "--quiet", f"{candidate}^{{commit}}", check=False).returncode == 0:
            return candidate
    if requested:
        raise WorktreeError(f"Base '{requested}' is not a commit here.",
                            hint="Run `git fetch origin main` or pass --base <ref>.")
    return None


def _upstreams(repo_root: Path) -> dict[str, tuple[str, bool]]:
    result = _git(repo_root, "for-each-ref", "--format=%(refname:short)%00%(upstream:short)%00%(upstream:track)",
                  "refs/heads", check=False)
    upstreams: dict[str, tuple[str, bool]] = {}
    for line in result.stdout.splitlines():
        parts = line.split("\0")
        if len(parts) == 3 and parts[1]:
            upstreams[parts[0]] = (parts[1], parts[2] == "[gone]")
    return upstreams


def inspect(repo_root: Path, *, base: str | None, sizes: bool = False) -> tuple[str | None, list[Worktree]]:
    listing = _git(repo_root, "worktree", "list", "--porcelain", "-z")
    worktrees = parse_porcelain(listing.stdout)
    base_ref = resolve_base(repo_root, base)
    upstreams = _upstreams(repo_root)
    here = Path(_git(repo_root, "rev-parse", "--show-toplevel").stdout.strip()).resolve()
    for worktree in worktrees:
        root = Path(worktree.path)
        worktree.current = root.resolve() == here
        if worktree.bare:
            worktree.verdict, worktree.reasons = "keep", ["bare repository"]
            continue
        if not root.is_dir():
            worktree.missing = True
            worktree.verdict = "stale"
            worktree.reasons = ["directory is missing; `git worktree prune` would drop this record"]
            continue
        status = _git(root, "status", "--porcelain=v1", "-z", "--untracked-files=normal", check=False)
        if status.returncode == 0:
            worktree.staged, worktree.unstaged, worktree.untracked, worktree.conflicted = count_status(status.stdout)
        if base_ref and worktree.head:
            counts = _git(repo_root, "rev-list", "--left-right", "--count", f"{base_ref}...{worktree.head}", check=False)
            if counts.returncode == 0 and len(counts.stdout.split()) == 2:
                worktree.behind, worktree.ahead = (int(value) for value in counts.stdout.split())
            worktree.contained_in_base = _git(repo_root, "merge-base", "--is-ancestor", worktree.head, base_ref,
                                              check=False).returncode == 0
        if worktree.branch and worktree.branch in upstreams:
            worktree.upstream, worktree.upstream_gone = upstreams[worktree.branch]
        worktree.validation_lock = read_validation_lock(root)
        worktree.dev_db = read_dev_db(root)
        if sizes:
            from clean_generated import reclaimable_bytes
            try:
                worktree.reclaimable_bytes = reclaimable_bytes(root)
            except Exception:  # sizing is advisory; never fail the listing over it
                worktree.reclaimable_bytes = None
        _assign_verdict(worktree, base_ref)
    return base_ref, worktrees


def _assign_verdict(worktree: Worktree, base_ref: str | None) -> None:
    keep: list[str] = []
    review: list[str] = []
    if worktree.main:
        keep.append("main checkout")
    if worktree.current:
        keep.append("current worktree")
    if worktree.locked:
        keep.append(f"locked: {worktree.locked}")
    lock = worktree.validation_lock
    if lock and lock.get("state") == "held":
        keep.append(f"validation run in progress (pid {lock.get('pid')})")
    elif lock:
        review.append(f"{lock.get('state')} validation lock; see `buildctl validation-status` there")
    running = [instance["name"] for instance in worktree.dev_db if instance.get("running")]
    if running:
        keep.append(f"dev-db running: {', '.join(running)} (`buildctl dev-db down` there first)")
    stopped = [instance["name"] for instance in worktree.dev_db if not instance.get("running")]
    if stopped:
        # git worktree remove deletes ignored files, including a stopped cluster's data.
        review.append(f"dev-db data kept for: {', '.join(stopped)} (`buildctl dev-db reset --yes` there if disposable)")
    if worktree.conflicted:
        keep.append(f"{worktree.conflicted} conflicted path(s)")
    if worktree.dirty and not worktree.conflicted:
        review.append(f"uncommitted: {worktree.staged} staged, {worktree.unstaged} unstaged, {worktree.untracked} untracked")
    if worktree.contained_in_base is False:
        hint = "; upstream branch deleted (often a merged PR)" if worktree.upstream_gone else ""
        review.append(f"{worktree.ahead} commit(s) not in {base_ref}{hint}")
    elif worktree.contained_in_base is None:
        review.append("no base ref to compare with")
    if keep:
        worktree.verdict, worktree.reasons = "keep", keep + review
    elif review:
        worktree.verdict, worktree.reasons = "review", review
    else:
        worktree.verdict = "removable"
        worktree.reasons = [f"clean, unlocked, HEAD contained in {base_ref}"]


def _describe(worktree: Worktree) -> str:
    if worktree.bare:
        return "(bare)"
    if worktree.branch:
        return worktree.branch
    return f"(detached {worktree.head[:10] if worktree.head else '?'})"


def print_report(base_ref: str | None, worktrees: list[Worktree]) -> None:
    from clean_generated import format_bytes
    print(f"{len(worktrees)} worktree(s); base {base_ref or '(none: fetch origin main or pass --base)'}")
    for worktree in worktrees:
        tags = [tag for tag, on in (("main", worktree.main), ("current", worktree.current)) if on]
        print(f"\n{worktree.path}{'  [' + ', '.join(tags) + ']' if tags else ''}")
        position = ""
        if worktree.ahead is not None:
            position = f"  +{worktree.ahead}/-{worktree.behind} vs base"
        upstream = ""
        if worktree.upstream:
            upstream = f"  upstream {worktree.upstream}{' [gone]' if worktree.upstream_gone else ''}"
        print(f"  {_describe(worktree)}{position}{upstream}")
        if worktree.dev_db:
            print("  dev-db: " + ", ".join(f"{d['name']}:{d.get('port')} {'running' if d['running'] else 'stopped'}"
                                           for d in worktree.dev_db))
        if worktree.reclaimable_bytes is not None:
            print(f"  `buildctl clean` would free {format_bytes(worktree.reclaimable_bytes)}")
        print(f"  verdict: {worktree.verdict} - {'; '.join(worktree.reasons)}")
        if worktree.verdict == "removable":
            print(f"    to remove (you run it): git worktree remove {_quote(worktree.path)}")
        elif worktree.verdict == "stale":
            print("    to drop the record (you run it): git worktree prune --dry-run, then git worktree prune")
    print("\nAdvisory only: nothing was changed. Squash-merged branches are not detected as contained.")


def _quote(path: str) -> str:
    return f'"{path}"' if any(ch in path for ch in " '\"$`") else path


# ---------------------------------------------------------------------------
# worktrees add
# ---------------------------------------------------------------------------

def default_location(repo_root: Path, topic: str) -> Path:
    """Beside the main checkout: <parent>/<checkout>.worktrees/<topic>; outside every scanned tree."""
    main_root = Path(_git(repo_root, "rev-parse", "--path-format=absolute", "--git-common-dir").stdout.strip()).parent
    return main_root.parent / f"{main_root.name}.worktrees" / topic


def add(repo_root: Path, *, topic: str, prefix: str, branch: str | None, path: str | None, base: str | None,
        fetch: bool) -> dict:
    if not _TOPIC.match(topic):
        raise WorktreeError(f"Topic '{topic}' must match {_TOPIC.pattern} (lower-case, digits, '.', '_', '-').")
    branch_name = branch or f"{prefix}/{topic}"
    if _git(repo_root, "check-ref-format", "--branch", branch_name, check=False).returncode != 0:
        raise WorktreeError(f"'{branch_name}' is not a valid branch name.")
    if branch_name in ("main", "master"):
        raise WorktreeError("Refusing to create a worktree for a protected branch name.")
    if fetch:
        fetched = subprocess.run(["git", "-C", str(repo_root), "fetch", "origin", "main"], capture_output=True, text=True, check=False)
        if fetched.returncode != 0:
            raise WorktreeError(f"git fetch origin main failed: {fetched.stderr.strip()}", EXIT_GIT)
    base_ref = resolve_base(repo_root, base)
    if base_ref is None:
        raise WorktreeError("No base: neither origin/main nor main resolves.", hint="Run `git fetch origin main` or pass --base.")
    target = Path(path).expanduser() if path else default_location(repo_root, topic)
    target = target if target.is_absolute() else (Path.cwd() / target)
    target = Path(os.path.normpath(target))

    _, existing = inspect(repo_root, base=base_ref)
    for worktree in existing:
        if worktree.branch == branch_name:
            if Path(worktree.path).resolve() == target.resolve():
                return {"created": False, "path": worktree.path, "branch": branch_name, "base": base_ref,
                        "head": worktree.head, "note": "already exists; nothing changed"}
            raise WorktreeError(f"Branch {branch_name} is already checked out at {worktree.path}.",
                                hint="Use that worktree, or pick another topic.")
    if _git(repo_root, "rev-parse", "--verify", "--quiet", f"refs/heads/{branch_name}", check=False).returncode == 0:
        raise WorktreeError(f"Branch {branch_name} already exists locally.",
                            hint=f"Check it out yourself with `git worktree add {_quote(str(target))} {branch_name}`, or pick another topic.")
    if target.exists() and (not target.is_dir() or any(target.iterdir())):
        raise WorktreeError(f"{target} exists and is not an empty directory; refusing to use it.")

    target.parent.mkdir(parents=True, exist_ok=True)
    created = subprocess.run(["git", "-C", str(repo_root), "worktree", "add", "--no-track", "-b", branch_name,
                              str(target), base_ref], capture_output=True, text=True, check=False)
    if created.returncode != 0:
        raise WorktreeError(f"git worktree add failed: {created.stderr.strip()}", EXIT_GIT)
    head = _git(target, "rev-parse", "HEAD").stdout.strip()
    hooks = _git(target, "config", "--get", "core.hooksPath", check=False).stdout.strip()
    from dev_db import DEFAULT_INSTANCE, default_port
    return {"created": True, "path": str(target), "branch": branch_name, "base": base_ref, "head": head,
            "hooksPath": hooks or None, "devDbPort": default_port(target, DEFAULT_INSTANCE)}


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------

def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "worktrees",
        help="List linked worktrees with changes, base position, locks and dev-db state; or add one safely",
        description="Read-only by default. `worktrees add <topic>` creates a branch and worktree from the base.",
    )
    parser.add_argument("--base", help="Base ref to compare with (default: origin/main, else main)")
    parser.add_argument("--sizes", action="store_true", help="Also measure what `buildctl clean` would free in each worktree (slower)")
    parser.add_argument("--json", action="store_true", help="Print the inventory as JSON")
    actions = parser.add_subparsers(dest="worktrees_action")
    create = actions.add_parser("add", help="Create <prefix>/<topic> from the base in a new linked worktree")
    create.add_argument("topic", help="Short task name: lower-case letters, digits, '.', '_' or '-'")
    create.add_argument("--prefix", choices=AGENT_PREFIXES, default="claude", help="Branch prefix (default: claude)")
    create.add_argument("--branch", help="Exact branch name instead of <prefix>/<topic>")
    create.add_argument("--path", help="Worktree directory (default: <parent>/<checkout>.worktrees/<topic>)")
    create.add_argument("--base", dest="add_base", help="Start point (default: origin/main, else main)")
    create.add_argument("--fetch", action="store_true", help="Run `git fetch origin main` first (network)")
    create.add_argument("--json", dest="add_json", action="store_true", help="Print the result as JSON")


def cmd_worktrees(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        if getattr(args, "worktrees_action", None) == "add":
            result = add(repo_root, topic=args.topic, prefix=args.prefix, branch=args.branch, path=args.path,
                         base=args.add_base or args.base, fetch=args.fetch)
            if args.add_json:
                print(json.dumps(result, indent=2))
            elif not result["created"]:
                print(f"{result['branch']} is already at {result['path']}; nothing changed.")
            else:
                print(f"Created {result['branch']} at {result['path']} from {result['base']} ({result['head'][:12]}).")
                print(f"  hooks: {'core.hooksPath=' + result['hooksPath'] if result['hooksPath'] else 'not configured; run bash scripts/dev/install-git-hooks.sh there'}")
                print(f"  dev-db default port there: {result['devDbPort']} (distinct per worktree)")
                print("  next:")
                print(f"    cd {_quote(result['path'])}")
                print("    python build/python/cli/buildctl.py environment --summary")
                print("    python build/python/cli/buildctl.py recommend-validation   # after your first edit")
                print("  This checkout was not changed.")
            return EXIT_OK
        base_ref, worktrees = inspect(repo_root, base=args.base, sizes=args.sizes)
        if args.json:
            payload = [{**asdict(worktree), "dirty": worktree.dirty} for worktree in worktrees]
            print(json.dumps({"base": base_ref, "worktrees": payload}, indent=2))
        else:
            print_report(base_ref, worktrees)
        return EXIT_OK
    except WorktreeError as error:
        print(f"worktrees: {error}", file=sys.stderr)
        if error.hint:
            print(f"  -> {error.hint}", file=sys.stderr)
        return error.code
