"""Isolated, disposable PostgreSQL clusters for local Meridian development and tests.

``buildctl dev-db`` runs a native PostgreSQL cluster owned by this checkout, so the
PostgreSQL-backed test suites can run without Docker or a shared server:

    python build/python/cli/buildctl.py dev-db up
    eval "$(python build/python/cli/buildctl.py dev-db env)"      # bash / zsh
    python build/python/cli/buildctl.py dev-db env --shell pwsh | Invoke-Expression
    python build/python/cli/buildctl.py dev-db status
    python build/python/cli/buildctl.py dev-db down
    python build/python/cli/buildctl.py dev-db reset --yes

Isolation contract:

* Every instance lives in ``artifacts/dev-db/<name>/`` (git-ignored) and carries an
  ownership marker. ``down`` and ``reset`` act only on directories with that marker,
  inside that root, that are not symbolic links.
* The server listens on 127.0.0.1 only, on a per-checkout port, with SCRAM password
  authentication and a random password stored in a 0600 file next to the marker.
* ``env`` exports only ``MERIDIAN_TEST_POSTGRES_CONNECTION_STRING``, the test-only
  variable that ``PostgresTestServer`` reads after each suite's own variable. Host
  connection variables (``MERIDIAN_LEDGER_CONNECTION_STRING`` and friends) are never set.
* ``check`` classifies connection strings (from arguments or the ``MERIDIAN_*CONNECTION_STRING``
  environment) as loopback or remote and prints them with passwords redacted.

Nothing here installs PostgreSQL, contacts a remote host, or edits files outside the
instance directory.
"""

from __future__ import annotations

import argparse
import contextlib
import glob
import hashlib
import ipaddress
import json
import os
import platform
import re
import secrets
import shutil
import socket
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import unquote, urlsplit

STATE_ROOT = Path("artifacts") / "dev-db"
MARKER = "meridian-dev-db.json"
MARKER_SCHEMA = "meridian-dev-db/v1"
LOCK = ".lock"
PASSWORD_FILE = "password"
DEFAULT_INSTANCE = "default"
DEFAULT_USER = "meridian_dev"
DEFAULT_DATABASE = "meridian_dev"
TEST_VARIABLE = "MERIDIAN_TEST_POSTGRES_CONNECTION_STRING"
PORT_RANGE = (55400, 55999)
_NAME = re.compile(r"^[a-z0-9][a-z0-9-]{0,31}$")
_REQUIRED_TOOLS = ("initdb", "pg_ctl", "pg_isready", "createdb")

EXIT_OK = 0
EXIT_NOT_READY = 1
EXIT_REFUSED = 2
EXIT_MISSING_PREREQUISITE = 3
EXIT_USAGE = 64


class DevDbError(Exception):
    def __init__(self, message: str, code: int = EXIT_REFUSED, hint: str | None = None):
        super().__init__(message)
        self.code = code
        self.hint = hint


# ---------------------------------------------------------------------------
# Connection-string inspection (no network access)
# ---------------------------------------------------------------------------

_SECRET_KEYS = {"password", "pwd", "passfile", "sslpassword", "sslkey"}


def parse_connection_string(value: str) -> dict[str, str]:
    """Parse Npgsql key=value or postgres:// URL forms into lower-case keys."""
    text = value.strip()
    if text.lower().startswith(("postgres://", "postgresql://")):
        parts = urlsplit(text)
        result = {"host": parts.hostname or "", "port": str(parts.port or "")}
        if parts.username:
            result["username"] = unquote(parts.username)
        if parts.password is not None:
            result["password"] = unquote(parts.password)
        database = parts.path.lstrip("/")
        if database:
            result["database"] = unquote(database)
        return result
    result: dict[str, str] = {}
    for segment in text.split(";"):
        if "=" not in segment:
            continue
        key, _, item = segment.partition("=")
        key = key.strip().lower().replace(" ", "")
        aliases = {"server": "host", "user": "username", "userid": "username", "uid": "username",
                   "db": "database", "initialcatalog": "database"}
        result[aliases.get(key, key)] = item.strip()
    return result


def redact(value: str) -> str:
    """Return the connection string with secrets replaced by ``***``."""
    text = value.strip()
    if text.lower().startswith(("postgres://", "postgresql://")):
        return re.sub(r"(://[^:/@]*):[^@]*@", r"\1:***@", text)
    segments = []
    for segment in text.split(";"):
        key, sep, _ = segment.partition("=")
        if sep and key.strip().lower().replace(" ", "") in _SECRET_KEYS:
            segments.append(f"{key}=***")
        else:
            segments.append(segment)
    return ";".join(segments)


def classify_host(host: str) -> str:
    """Return ``loopback``, ``socket``, ``remote`` or ``missing`` for a host value."""
    hosts = [item.strip() for item in host.split(",") if item.strip()]
    if not hosts:
        return "missing"
    kinds = set()
    for item in hosts:
        candidate = item.strip("[]")
        if candidate.startswith("/") or re.match(r"^[A-Za-z]:\\", candidate):
            kinds.add("socket")
            continue
        if candidate.lower() == "localhost":
            kinds.add("loopback")
            continue
        try:
            kinds.add("loopback" if ipaddress.ip_address(candidate).is_loopback else "remote")
        except ValueError:
            kinds.add("remote")
    if "remote" in kinds:
        return "remote"
    return "socket" if kinds == {"socket"} else "loopback"


def check_targets(targets: dict[str, str]) -> list[dict]:
    findings = []
    for source, value in sorted(targets.items()):
        parsed = parse_connection_string(value)
        kind = classify_host(parsed.get("host", ""))
        findings.append({
            "source": source,
            "redacted": redact(value),
            "host_kind": kind,
            "database": parsed.get("database", ""),
            "allowed": kind in ("loopback", "socket"),
        })
    return findings


def _environment_targets(environ: dict[str, str]) -> dict[str, str]:
    return {key: value for key, value in environ.items()
            if key.startswith("MERIDIAN_") and key.endswith("CONNECTION_STRING") and value.strip()}


# ---------------------------------------------------------------------------
# Instance layout and ownership
# ---------------------------------------------------------------------------

def validate_name(name: str) -> str:
    if not _NAME.match(name or ""):
        raise DevDbError(f"Invalid instance name '{name}'.", EXIT_USAGE,
                         "Use 1-32 lower-case letters, digits or hyphens, starting with a letter or digit.")
    return name


def state_root(repo_root: Path) -> Path:
    return (repo_root / STATE_ROOT).resolve()


def instance_dir(repo_root: Path, name: str) -> Path:
    root = state_root(repo_root)
    path = root / validate_name(name)
    if path.is_symlink():
        raise DevDbError(f"{path} is a symbolic link; dev-db only manages real directories it created.")
    if path.resolve().parent != root:
        raise DevDbError(f"{path} resolves outside {root}; refusing.")
    return path


def default_port(repo_root: Path, name: str) -> int:
    """A stable per-checkout, per-instance port so two worktrees do not collide."""
    digest = hashlib.sha256(f"{repo_root.resolve()}|{name}".encode()).digest()
    low, high = PORT_RANGE
    return low + int.from_bytes(digest[:4], "big") % (high - low + 1)


def read_marker(directory: Path) -> dict | None:
    marker = directory / MARKER
    if not marker.is_file():
        return None
    try:
        data = json.loads(marker.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None
    return data if data.get("schema") == MARKER_SCHEMA else None


def require_owned(directory: Path) -> dict:
    marker = read_marker(directory)
    if marker is None:
        raise DevDbError(
            f"{directory} has no valid {MARKER} ownership marker; refusing to touch it.",
            hint="dev-db only stops or removes clusters it created. Inspect the directory yourself.")
    return marker


def write_marker(directory: Path, data: dict) -> None:
    temporary = directory / f".{MARKER}.tmp"
    temporary.write_text(json.dumps(data, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    os.replace(temporary, directory / MARKER)


@contextlib.contextmanager
def instance_lock(directory: Path):
    """Exclusive per-instance lock; a lock left by a dead process is reported, then reclaimed."""
    directory.mkdir(parents=True, exist_ok=True)
    lock = directory / LOCK
    for _ in range(2):
        try:
            descriptor = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
        except FileExistsError:
            owner = lock.read_text(encoding="utf-8", errors="replace").strip()
            # An empty lock means its writer died between creating and writing it.
            unwritten = not owner and time.time() - lock.stat().st_mtime > 30
            if unwritten or (owner.isdigit() and not _pid_alive(int(owner))):
                print(f"dev-db: reclaiming lock left by exited process {owner or '(unknown)'}.", file=sys.stderr)
                lock.unlink(missing_ok=True)
                continue
            raise DevDbError(f"Another dev-db command (pid {owner or 'unknown'}) holds {lock}.",
                             EXIT_NOT_READY, "Wait for it to finish, then retry.")
        with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
            handle.write(str(os.getpid()))
        break
    try:
        yield
    finally:
        lock.unlink(missing_ok=True)


def _pid_alive(pid: int) -> bool:
    if pid <= 0:
        return False
    if os.name == "nt":
        result = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"],
                                capture_output=True, text=True, check=False)
        return str(pid) in result.stdout
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    return True


# ---------------------------------------------------------------------------
# PostgreSQL tool discovery and execution
# ---------------------------------------------------------------------------

def _candidate_bin_dirs() -> list[Path]:
    patterns = []
    if os.name == "nt":
        for base in (os.environ.get("ProgramFiles", r"C:\Program Files"),
                     os.environ.get("ProgramW6432", r"C:\Program Files")):
            patterns.append(str(Path(base) / "PostgreSQL" / "*" / "bin"))
    else:
        patterns += ["/usr/lib/postgresql/*/bin", "/usr/pgsql-*/bin", "/opt/homebrew/opt/postgresql@*/bin",
                     "/usr/local/opt/postgresql@*/bin", "/Applications/Postgres.app/Contents/Versions/*/bin"]

    def version_key(path: str) -> tuple:
        return tuple(int(part) for part in re.findall(r"\d+", path)) or (0,)

    found = []
    for pattern in patterns:
        found += sorted(glob.glob(pattern), key=version_key, reverse=True)
    return [Path(item) for item in found]


def find_pg_bin(explicit: str | None, environ: dict[str, str] | None = None) -> Path:
    environ = os.environ if environ is None else environ
    suffix = ".exe" if os.name == "nt" else ""

    def complete(directory: Path) -> bool:
        return all((directory / f"{tool}{suffix}").is_file() for tool in _REQUIRED_TOOLS)

    requested = explicit or environ.get("MERIDIAN_PG_BIN")
    if requested:
        directory = Path(requested)
        if complete(directory):
            return directory
        raise DevDbError(f"PostgreSQL tools ({', '.join(_REQUIRED_TOOLS)}) were not all found in {directory}.",
                         EXIT_MISSING_PREREQUISITE, "Point --pg-bin or MERIDIAN_PG_BIN at PostgreSQL's bin directory.")
    on_path = shutil.which("pg_ctl")
    if on_path and complete(Path(on_path).parent):
        return Path(on_path).parent
    for directory in _candidate_bin_dirs():
        if complete(directory):
            return directory
    raise DevDbError(
        "PostgreSQL server tools (initdb, pg_ctl) were not found.", EXIT_MISSING_PREREQUISITE,
        "Install PostgreSQL 16+ server binaries (Debian/Ubuntu: apt install postgresql; Windows: the "
        "EDB installer; macOS: brew install postgresql@16), then rerun or pass --pg-bin <dir>. "
        "Without them, PostgreSQL suites still run through Docker/Testcontainers when Docker is available.")


def _is_root() -> bool:
    return hasattr(os, "geteuid") and os.geteuid() == 0


def _service_account() -> str | None:
    """PostgreSQL refuses to run as root; delegate to the conventional 'postgres' account."""
    if not _is_root():
        return None
    try:
        import pwd
        pwd.getpwnam("postgres")
    except (ImportError, KeyError):
        raise DevDbError("PostgreSQL refuses to run as root and no 'postgres' account exists.",
                         EXIT_MISSING_PREREQUISITE, "Run dev-db as an unprivileged user.") from None
    if not shutil.which("runuser"):
        raise DevDbError("Running as root requires 'runuser' to start PostgreSQL as 'postgres'.",
                         EXIT_MISSING_PREREQUISITE, "Run dev-db as an unprivileged user.")
    return "postgres"


def _hand_over(path: Path, account: str | None) -> None:
    if account:
        shutil.chown(path, user=account)


def _pg(pg_bin: Path, tool: str, arguments: list[str], account: str | None,
        env: dict[str, str] | None = None, timeout: int = 120) -> subprocess.CompletedProcess[str]:
    command = [str(pg_bin / tool), *arguments]
    if account:
        command = ["runuser", "-u", account, "--", *command]
    process_env = {**os.environ, **(env or {})}
    try:
        return subprocess.run(command, capture_output=True, text=True, encoding="utf-8",
                              errors="replace", timeout=timeout, env=process_env, check=False)
    except subprocess.TimeoutExpired as error:
        raise DevDbError(f"{tool} timed out after {timeout}s.", EXIT_NOT_READY,
                         "Inspect the instance log, then rerun; the instance directory was kept.") from error


def _port_in_use(port: int) -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
        probe.settimeout(0.5)
        return probe.connect_ex(("127.0.0.1", port)) == 0


def _running(pg_bin: Path, data: Path, account: str | None) -> bool:
    if not (data / "PG_VERSION").is_file():
        return False
    return _pg(pg_bin, "pg_ctl", ["status", "-D", str(data)], account).returncode == 0


def connection_string(marker: dict, password: str | None) -> str:
    parts = ["Host=127.0.0.1", f"Port={marker['port']}", f"Database={marker['database']}",
             f"Username={marker['user']}"]
    if password is not None:
        parts.append(f"Password={password}")
    return ";".join(parts)


# ---------------------------------------------------------------------------
# Commands
# ---------------------------------------------------------------------------

def cmd_up(repo_root: Path, args: argparse.Namespace) -> int:
    directory = instance_dir(repo_root, args.name)
    if directory.exists() and read_marker(directory) is None \
            and any(child.name != LOCK for child in directory.iterdir()):
        require_owned(directory)
    with instance_lock(directory):
        marker = read_marker(directory)
        pg_bin = find_pg_bin(args.pg_bin)
        account = _service_account()
        data = directory / "data"
        port = args.port or (marker or {}).get("port") or default_port(repo_root, args.name)

        if marker and marker.get("state") == "initializing":
            raise DevDbError(
                f"Instance '{args.name}' was interrupted during initialization (state: {marker.get('state')}).",
                EXIT_NOT_READY,
                f"Nothing was changed. Remove it with `buildctl dev-db reset --name {args.name} --yes`, then rerun up.")
        if marker and args.port and args.port != marker["port"]:
            raise DevDbError(f"Instance '{args.name}' already uses port {marker['port']}.", EXIT_USAGE,
                             "Omit --port, or reset the instance to change it.")

        if marker is None:
            if _port_in_use(port):
                raise DevDbError(f"Port {port} on 127.0.0.1 is already in use by another process.",
                                 EXIT_REFUSED, "Pass --port <free port>; dev-db never attaches to a server it did not create.")
            password = secrets.token_urlsafe(24)
            marker = {
                "schema": MARKER_SCHEMA, "instance": args.name, "port": port, "user": DEFAULT_USER,
                "database": DEFAULT_DATABASE, "state": "initializing",
                "created_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                "repo_root": str(repo_root.resolve()), "pg_bin": str(pg_bin), "platform": platform.system(),
            }
            write_marker(directory, marker)
            password_path = directory / PASSWORD_FILE
            descriptor = os.open(password_path, os.O_CREAT | os.O_TRUNC | os.O_WRONLY, 0o600)
            with os.fdopen(descriptor, "w", encoding="utf-8") as handle:
                handle.write(password)
            for child in ("data", "run"):
                (directory / child).mkdir(mode=0o700, exist_ok=True)
                _hand_over(directory / child, account)
            _hand_over(password_path, account)
            init = _pg(pg_bin, "initdb", ["-D", str(data), "-U", DEFAULT_USER, "-A", "scram-sha-256",
                                          f"--pwfile={password_path}", "-E", "UTF8", "--no-instructions"],
                       account, env={"LC_ALL": "C", "LANG": "C"})
            if init.returncode != 0:
                (directory / "initdb.log").write_text(init.stdout + init.stderr, encoding="utf-8")
                raise DevDbError(f"initdb failed (exit {init.returncode}); output kept in {directory / 'initdb.log'}.",
                                 EXIT_NOT_READY, f"Fix the cause, then `buildctl dev-db reset --name {args.name} --yes`.")
            marker["state"] = "initialized"
            write_marker(directory, marker)

        password = (directory / PASSWORD_FILE).read_text(encoding="utf-8").strip()
        if _running(pg_bin, data, account):
            print(f"dev-db: instance '{args.name}' already running on 127.0.0.1:{marker['port']}.")
        else:
            if _port_in_use(marker["port"]):
                raise DevDbError(f"Port {marker['port']} is taken by another process; instance '{args.name}' "
                                 "cannot start.", EXIT_REFUSED, "Stop that process or reset with a different --port.")
            log = directory / "run" / "postgres.log"
            sockets = "" if os.name == "nt" else str(directory / "run")
            # fsync=off: a disposable test cluster trades crash durability for speed.
            options = (f"-c listen_addresses=127.0.0.1 -p {marker['port']} "
                       f"-c unix_socket_directories='{sockets}' -c fsync=off")
            start = _pg(pg_bin, "pg_ctl", ["start", "-D", str(data), "-l", str(log), "-w", "-t", "60",
                                           "-o", options], account)
            if start.returncode != 0:
                raise DevDbError(f"pg_ctl start failed (exit {start.returncode}). See {log}.", EXIT_NOT_READY)
            print(f"dev-db: started instance '{args.name}' on 127.0.0.1:{marker['port']}.")

        if marker["state"] != "ready":
            created = _pg(pg_bin, "createdb", ["-h", "127.0.0.1", "-p", str(marker["port"]), "-U", DEFAULT_USER,
                                               DEFAULT_DATABASE], account, env={"PGPASSWORD": password})
            if created.returncode != 0 and "already exists" not in created.stderr:
                raise DevDbError(f"createdb failed: {redact(created.stderr.strip())}", EXIT_NOT_READY)
            marker["state"] = "ready"
            write_marker(directory, marker)
    print(f"dev-db: {redact(connection_string(marker, password))}")
    print("dev-db: export it for tests with `eval \"$(python build/python/cli/buildctl.py dev-db env)\"`.")
    return EXIT_OK


def _status(repo_root: Path, name: str, pg_bin_arg: str | None) -> dict:
    directory = instance_dir(repo_root, name)
    marker = read_marker(directory)
    report = {"instance": name, "directory": str(directory), "exists": directory.exists(),
              "owned": marker is not None, "state": None, "running": False}
    if marker is None:
        return report
    report.update(state=marker.get("state"), port=marker.get("port"),
                  connection=connection_string(marker, "***"), created_utc=marker.get("created_utc"))
    try:
        pg_bin = find_pg_bin(pg_bin_arg or marker.get("pg_bin"))
        report["running"] = _running(pg_bin, directory / "data", _service_account())
    except DevDbError as error:
        report["tools"] = str(error)
    return report


def cmd_status(repo_root: Path, args: argparse.Namespace) -> int:
    names = [args.name]
    if args.all:
        root = state_root(repo_root)
        names = sorted(p.name for p in root.iterdir() if p.is_dir() and _NAME.match(p.name)) if root.is_dir() else []
    reports = [_status(repo_root, name, args.pg_bin) for name in names]
    if args.json:
        print(json.dumps(reports if args.all else reports[0], indent=2))
    else:
        if not reports:
            print("dev-db: no instances.")
        for report in reports:
            if not report["owned"]:
                print(f"{report['instance']}: not created ({report['directory']})")
                continue
            print(f"{report['instance']}: state={report['state']} running={'yes' if report['running'] else 'no'} "
                  f"{report['connection']}")
            if report.get("tools"):
                print(f"  {report['tools']}")
    return EXIT_OK if all(r.get("running") for r in reports) and reports else EXIT_NOT_READY


def cmd_env(repo_root: Path, args: argparse.Namespace) -> int:
    directory = instance_dir(repo_root, args.name)
    marker = require_owned(directory)
    if marker.get("state") != "ready":
        raise DevDbError(f"Instance '{args.name}' is not ready (state: {marker.get('state')}).", EXIT_NOT_READY,
                         f"Run `buildctl dev-db up --name {args.name}` first.")
    password = None if args.redact else (directory / PASSWORD_FILE).read_text(encoding="utf-8").strip()
    value = connection_string(marker, "***" if args.redact else password)
    if args.shell == "pwsh":
        print(f"$env:{TEST_VARIABLE} = '{value}'")
    elif args.shell == "cmd":
        print(f"set \"{TEST_VARIABLE}={value}\"")
    else:
        print(f"export {TEST_VARIABLE}='{value}'")
    return EXIT_OK


def cmd_down(repo_root: Path, args: argparse.Namespace) -> int:
    directory = instance_dir(repo_root, args.name)
    if not directory.exists():
        print(f"dev-db: instance '{args.name}' does not exist; nothing to stop.")
        return EXIT_OK
    marker = require_owned(directory)
    with instance_lock(directory):
        pg_bin = find_pg_bin(args.pg_bin or marker.get("pg_bin"))
        account = _service_account()
        if not _running(pg_bin, directory / "data", account):
            print(f"dev-db: instance '{args.name}' is not running.")
            return EXIT_OK
        stop = _pg(pg_bin, "pg_ctl", ["stop", "-D", str(directory / "data"), "-m", "fast", "-w"], account)
        if stop.returncode != 0:
            raise DevDbError(f"pg_ctl stop failed (exit {stop.returncode}).", EXIT_NOT_READY)
    print(f"dev-db: stopped instance '{args.name}'. Data kept; `reset --yes` removes it.")
    return EXIT_OK


def cmd_reset(repo_root: Path, args: argparse.Namespace) -> int:
    directory = instance_dir(repo_root, args.name)
    if not directory.exists():
        print(f"dev-db: instance '{args.name}' does not exist; nothing to remove.")
        return EXIT_OK
    marker = require_owned(directory)
    if not args.yes:
        raise DevDbError(f"reset permanently deletes {directory} and all of its databases.", EXIT_USAGE,
                         "Rerun with --yes to confirm.")
    with instance_lock(directory):
        with contextlib.suppress(DevDbError):
            pg_bin = find_pg_bin(args.pg_bin or marker.get("pg_bin"))
            account = _service_account()
            if _running(pg_bin, directory / "data", account):
                _pg(pg_bin, "pg_ctl", ["stop", "-D", str(directory / "data"), "-m", "immediate", "-w"], account)
        for child in directory.iterdir():
            if child.name == LOCK:
                continue
            if child.is_dir() and not child.is_symlink():
                shutil.rmtree(child)
            else:
                child.unlink()
    directory.rmdir()
    print(f"dev-db: removed instance '{args.name}' ({directory}).")
    return EXIT_OK


def cmd_check(repo_root: Path, args: argparse.Namespace) -> int:
    targets = {f"argument {index + 1}": value for index, value in enumerate(args.connection or [])}
    if not targets:
        targets = _environment_targets(dict(os.environ))
    if not targets:
        print("dev-db check: no MERIDIAN_*CONNECTION_STRING variables are set; nothing to check.")
        return EXIT_OK
    findings = check_targets(targets)
    if args.json:
        print(json.dumps(findings, indent=2))
    else:
        for finding in findings:
            verdict = "ok" if finding["allowed"] else "REFUSED"
            print(f"{verdict:8} {finding['source']}: {finding['host_kind']} -> {finding['redacted']}")
    if all(f["allowed"] for f in findings):
        return EXIT_OK
    print("dev-db check: at least one target is not on this machine. Local development and test runs "
          "must use loopback databases; point the variable at `buildctl dev-db env` output instead.",
          file=sys.stderr)
    return EXIT_REFUSED


_HANDLERS = {"up": cmd_up, "status": cmd_status, "env": cmd_env, "down": cmd_down,
             "reset": cmd_reset, "check": cmd_check}


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser("dev-db", help="Manage an isolated local PostgreSQL cluster for tests")
    actions = parser.add_subparsers(dest="dev_db_action", required=True)

    def instance(sub: argparse.ArgumentParser) -> None:
        sub.add_argument("--name", default=DEFAULT_INSTANCE, help="Instance name (default: default)")
        sub.add_argument("--pg-bin", help="PostgreSQL bin directory (default: PATH, MERIDIAN_PG_BIN, common installs)")

    up = actions.add_parser("up", help="Create (once) and start the instance; safe to rerun")
    instance(up)
    up.add_argument("--port", type=int, help=f"Loopback port (default: stable per checkout in {PORT_RANGE[0]}-{PORT_RANGE[1]})")
    status = actions.add_parser("status", help="Show instance state with the password redacted")
    instance(status)
    status.add_argument("--all", action="store_true", help="Show every instance in this checkout")
    status.add_argument("--json", action="store_true")
    env = actions.add_parser("env", help=f"Print a shell command that sets {TEST_VARIABLE}")
    instance(env)
    env.add_argument("--shell", choices=("bash", "pwsh", "cmd"), default="pwsh" if os.name == "nt" else "bash")
    env.add_argument("--redact", action="store_true", help="Print the command with the password masked")
    down = actions.add_parser("down", help="Stop the instance and keep its data")
    instance(down)
    reset = actions.add_parser("reset", help="Stop and delete the instance (requires --yes)")
    instance(reset)
    reset.add_argument("--yes", action="store_true", help="Confirm permanent deletion of this instance")
    check = actions.add_parser("check", help="Refuse non-loopback connection strings (env or arguments)")
    check.add_argument("connection", nargs="*", help="Connection strings to check (default: MERIDIAN_*CONNECTION_STRING env)")
    check.add_argument("--json", action="store_true")


def cmd_dev_db(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        return _HANDLERS[args.dev_db_action](repo_root, args)
    except DevDbError as error:
        print(f"dev-db: {error}", file=sys.stderr)
        if error.hint:
            print(f"  -> {error.hint}", file=sys.stderr)
        return error.code
    except KeyboardInterrupt:
        print("dev-db: interrupted; rerun the same command. Instance state is kept in its marker.", file=sys.stderr)
        return 130
