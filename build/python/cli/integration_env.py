"""Local rehearsal of Meridian CI / integration-gate against an isolated PostgreSQL server.

`buildctl.py integration-env <action>` replaces the hand-assembled sequence a developer or agent
otherwise rebuilds from `.github/workflows/meridian-ci.yml` and the service-backed-integrations
composite action: start PostgreSQL, export eight MERIDIAN_*_CONNECTION_STRING variables, create
the secondary databases, build four test projects, run the suites as their declared processes and
validate the TRX evidence.

Actions:
  plan   read-only: target, guard verdict, reachability, databases, suites and exact commands
  up     start (or reuse) a disposable PostgreSQL container owned by this checkout, then create
         the declared databases; with --external, only create missing databases on a loopback
         server the developer already runs
  env    print shell assignments of the connection strings (bash or pwsh)
  run    build the selected suites, run them with the same suite contract, filters and database
         lanes as the hosted job, validate TRX evidence, and write run-summary.json
  down   remove the container `up` created for this checkout; never touches external servers

Safety rules (each covered by tests/scripts/test_integration_env.py):
  - Only loopback hosts are accepted. There is no override: a shared or production database is
    never a target.
  - Only the databases declared in build/scripts/ci/integration_evidence.py are created; nothing
    is ever dropped.
  - `down` removes a container only when it carries this tool's role label and this checkout's
    label; it never removes a container it did not create.
  - `run` withholds every other MERIDIAN_*_CONNECTION_STRING and MERIDIAN_DATABASE_URL from the
    test processes, so an exported production connection string cannot leak into a test.
  - Passwords are redacted from every report. The container password is the disposable
    credential the hosted job already publishes; an external server's password is read from
    MERIDIAN_LOCAL_PG_PASSWORD and `env` prints a reference to that variable, not its value.

A local pass is rehearsal evidence only. Meridian CI / integration-gate (PostgreSQL 17 on
ubuntu-latest) remains the authoritative check.
"""

from __future__ import annotations

import argparse
import hashlib
import importlib.util
import ipaddress
import json
import os
import re
import shlex
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable

# Mirrors Meridian CI's integration-gate job; test_integration_env.py fails if they drift.
CONNECTION_VARIABLES = (
    "MERIDIAN_LEDGER_CONNECTION_STRING",
    "MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING",
    "MERIDIAN_DIRECT_LENDING_CONNECTION_STRING",
    "MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING",
    "MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING",
    "MERIDIAN_REPORTING_CONNECTION_STRING",
    "MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING",
    "MERIDIAN_SECURITY_MASTER_CONNECTION_STRING",
)
POSTGRES_IMAGE = "postgres:17@sha256:2d2b8998d31037bf721cfdf764d76ba74171b4fab3431b7f72c27c56ddbdf9e3"
CONTAINER_USER = "postgres"
# Disposable credential already published in meridian-ci.yml; it only ever guards a loopback
# container this tool created.
CONTAINER_PASSWORD = "meridian-certification"
DEFAULT_CONTAINER_PORT = 55432  # not 5432, so a developer's own server is never shadowed
DEFAULT_EXTERNAL_PORT = 5432
PASSWORD_VARIABLE = "MERIDIAN_LOCAL_PG_PASSWORD"
ROLE_LABEL = "meridian.dev.role"
ROLE_VALUE = "integration-db"
CHECKOUT_LABEL = "meridian.dev.checkout"
CONTRACT = "build/scripts/ci/integration_evidence.py"
RUNNER = "build/scripts/ci/run-service-backed-integrations.py"
VALIDATOR = "build/scripts/ci/validate-test-results.py"
RESULTS_ROOT = "artifacts/test-results/local-integration"
_DATABASE_NAME = re.compile(r"^[a-z_][a-z0-9_]{0,62}$")
_WITHHELD = re.compile(r"^MERIDIAN_(?:[A-Z0-9_]+_CONNECTION_STRING|DATABASE_URL)$")

EXIT_OK, EXIT_FAILED, EXIT_REFUSED, EXIT_UNAVAILABLE, EXIT_INTERRUPTED = 0, 1, 2, 3, 130


class Refused(ValueError):
    """The request would leave the isolated local environment; nothing was changed."""


class Unavailable(RuntimeError):
    """A prerequisite (Docker, psql, the server) is missing; nothing was changed."""


Runner = Callable[..., subprocess.CompletedProcess]


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "integration-env",
        help="Rehearse Meridian CI / integration-gate locally against an isolated PostgreSQL",
        description=__doc__.split("\n\n", 1)[0],
    )
    parser.add_argument("action", choices=("plan", "up", "env", "run", "down"))
    parser.add_argument("--external", action="store_true",
                        help=f"Use a PostgreSQL server you already run on loopback; password from {PASSWORD_VARIABLE}")
    parser.add_argument("--host", default="127.0.0.1", help="Loopback host only (default 127.0.0.1)")
    parser.add_argument("--port", type=int, help=f"Default {DEFAULT_CONTAINER_PORT} (container) or {DEFAULT_EXTERNAL_PORT} (--external)")
    parser.add_argument("--user", default=CONTAINER_USER, help="Database user for --external (default postgres)")
    parser.add_argument("--suite", action="append", default=[],
                        help="run: limit to a suite (repeatable; prefix match, e.g. direct-lending). Default: all")
    parser.add_argument("--filter", dest="test_filter",
                        help="run: narrow every selected process with an extra dotnet test filter (e.g. to reproduce one failure)")
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--no-build", action="store_true", help="run: reuse existing build outputs")
    parser.add_argument("--results-dir", type=Path, help=f"run: default {RESULTS_ROOT}/<UTC timestamp>")
    parser.add_argument("--shell", choices=("bash", "pwsh"), default="bash", help="env: output syntax")
    parser.add_argument("--json", action="store_true", help="plan: emit JSON")
    parser.add_argument("--timeout", type=int, default=90, help="up: seconds to wait for readiness")


# ---------------------------------------------------------------------------
# Target and guards
# ---------------------------------------------------------------------------

def checkout_id(root: Path) -> str:
    return hashlib.sha256(str(root.resolve()).encode("utf-8")).hexdigest()[:12]


def require_loopback(host: str) -> None:
    candidate = host.strip().strip("[]")
    if candidate.lower() == "localhost":
        return
    try:
        if ipaddress.ip_address(candidate).is_loopback:
            return
    except ValueError:
        pass
    raise Refused(f"{host!r} is not a loopback address. integration-env only targets a PostgreSQL server "
                  "on this machine (localhost, 127.0.0.0/8 or ::1); shared and production databases are never targets.")


def resolve_target(args: argparse.Namespace, root: Path, environ: dict[str, str]) -> dict:
    require_loopback(args.host)
    if args.port is not None and not 1 <= args.port <= 65535:
        raise Refused(f"--port {args.port} is outside 1-65535")
    if args.external:
        password = environ.get(PASSWORD_VARIABLE, "")
        if any(ch in password for ch in ';"\''):
            raise Refused(f"{PASSWORD_VARIABLE} contains ';' or a quote, which cannot be embedded in a connection string")
        if not re.fullmatch(r"[A-Za-z0-9_.-]{1,63}", args.user):
            raise Refused(f"--user {args.user!r} is not a plain PostgreSQL role name")
        return {"mode": "external", "host": args.host, "port": args.port or DEFAULT_EXTERNAL_PORT,
                "user": args.user, "password": password, "container": None}
    port = args.port or DEFAULT_CONTAINER_PORT
    return {"mode": "container", "host": args.host, "port": port, "user": CONTAINER_USER,
            "password": CONTAINER_PASSWORD, "container": f"meridian-integration-pg-{port}",
            "checkout": checkout_id(root)}


def connection_string(target: dict, database: str, password: str | None = None) -> str:
    secret = target["password"] if password is None else password
    return (f"Host={target['host']};Port={target['port']};Database={database};"
            f"Username={target['user']};Password={secret}")


def redact(text: str, target: dict) -> str:
    secret = target.get("password") or ""
    redacted = re.sub(r"(?i)(password=)[^;\s]*", r"\1***", text)
    return redacted.replace(secret, "***") if len(secret) >= 4 else redacted


def load_module(root: Path, relative: str, name: str):
    spec = importlib.util.spec_from_file_location(name, root / relative)
    if spec is None or spec.loader is None:
        raise Unavailable(f"Cannot load {relative}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def declared_databases(contract) -> tuple[str, ...]:
    databases = tuple(contract.DATABASES)
    for database in databases:
        if not _DATABASE_NAME.fullmatch(database):
            raise Refused(f"Declared database {database!r} is not a plain identifier")
    return databases


def narrow(suites: dict, test_filter: str | None) -> dict:
    """AND an extra filter into every suite, keeping the declared filter (and its categories)."""
    if not test_filter:
        return suites
    if any(ch in test_filter for ch in "\r\n\0") or not test_filter.strip():
        raise Refused("--filter must be a single-line dotnet test filter expression")
    return {key: {**suite, "filter": f"({suite['filter']})&({test_filter.strip()})"} for key, suite in suites.items()}


def select_suites(contract, requested: list[str]) -> dict:
    suites = dict(contract.SUITES)
    if not requested:
        return suites
    selected: dict = {}
    for name in requested:
        matches = [key for key in suites if key == name or key.startswith(name)]
        if not matches:
            raise Refused(f"Unknown suite {name!r}; declared suites: {', '.join(suites)}")
        for key in matches:
            selected[key] = suites[key]
    return {key: suites[key] for key in suites if key in selected}  # keep declaration order


def child_environment(environ: dict[str, str], target: dict) -> tuple[dict[str, str], list[str]]:
    """Withhold every inherited database setting, then publish only the isolated target."""
    withheld = sorted(name for name in environ if _WITHHELD.match(name) and name not in CONNECTION_VARIABLES)
    withheld += sorted(name for name in CONNECTION_VARIABLES if name in environ)
    result = {name: value for name, value in environ.items() if not _WITHHELD.match(name)}
    result.pop(PASSWORD_VARIABLE, None)
    for name in CONNECTION_VARIABLES:
        result[name] = connection_string(target, "meridian")
    result["MERIDIAN_DISABLE_DOCKER_TESTS"] = "false"
    return result, withheld


def tcp_reachable(host: str, port: int, timeout: float = 1.5) -> bool:
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except OSError:
        return False


# ---------------------------------------------------------------------------
# Docker and psql
# ---------------------------------------------------------------------------

def _run(runner: Runner, command: list[str], **kwargs) -> subprocess.CompletedProcess:
    try:
        return runner(command, capture_output=True, text=True, encoding="utf-8", errors="replace",
                      check=False, timeout=kwargs.pop("timeout", 60), **kwargs)
    except FileNotFoundError as error:
        raise Unavailable(f"{command[0]} is not installed or not on PATH") from error
    except subprocess.TimeoutExpired as error:
        raise Unavailable(f"{command[0]} {command[1] if len(command) > 1 else ''} timed out") from error


def docker_available(runner: Runner) -> bool:
    if shutil.which("docker") is None:
        return False
    try:
        return _run(runner, ["docker", "info", "--format", "{{.ServerVersion}}"], timeout=15).returncode == 0
    except Unavailable:
        return False


def inspect_container(runner: Runner, name: str) -> dict | None:
    result = _run(runner, ["docker", "inspect", "--type", "container", name])
    if result.returncode != 0:
        return None
    data = json.loads(result.stdout or "[]")
    if not data:
        return None
    entry = data[0]
    return {"labels": (entry.get("Config") or {}).get("Labels") or {},
            "running": bool((entry.get("State") or {}).get("Running"))}


def require_owned(container: dict, target: dict) -> None:
    labels = container["labels"]
    if labels.get(ROLE_LABEL) != ROLE_VALUE:
        raise Refused(f"Container {target['container']} exists but was not created by integration-env; "
                      "it is left untouched. Choose another --port.")
    if labels.get(CHECKOUT_LABEL) != target["checkout"]:
        raise Refused(f"Container {target['container']} belongs to another checkout "
                      f"({labels.get(CHECKOUT_LABEL)}); concurrent checkouts must use different --port values.")


def psql_command(target: dict, sql: str, *, database: str = "postgres") -> tuple[list[str], dict[str, str]]:
    if target["mode"] == "container":
        return (["docker", "exec", "-e", f"PGPASSWORD={target['password']}", "-u", "postgres", target["container"],
                 "psql", "--username", target["user"], "--dbname", database, "-v", "ON_ERROR_STOP=1",
                 "-tAc", sql], {})
    psql = shutil.which("psql")
    if psql is None:
        raise Unavailable("psql is not on PATH; install the PostgreSQL client tools or use container mode")
    environment = dict(os.environ)
    environment["PGPASSWORD"] = target["password"]
    environment["PGCONNECT_TIMEOUT"] = "5"
    return ([psql, "--host", target["host"], "--port", str(target["port"]), "--username", target["user"],
             "--dbname", database, "--no-password", "-v", "ON_ERROR_STOP=1", "-tAc", sql], environment)


def ensure_databases(runner: Runner, target: dict, databases: tuple[str, ...]) -> list[str]:
    """Create missing declared databases. Idempotent; never drops or alters anything."""
    created = []
    for database in databases:
        if not _DATABASE_NAME.fullmatch(database):
            raise Refused(f"Refusing to create {database!r}: not a plain identifier")
        command, environment = psql_command(target, f"SELECT 1 FROM pg_database WHERE datname = '{database}'")
        result = _run(runner, command, **({"env": environment} if environment else {}))
        if result.returncode != 0:
            detail = ((result.stderr or "").strip().splitlines() or ["psql failed"])[-1]
            raise Unavailable(f"Cannot query databases on {target['host']}:{target['port']}: {redact(detail, target)}")
        if result.stdout.strip() == "1":
            continue
        command, environment = psql_command(target, f'CREATE DATABASE "{database}"')
        result = _run(runner, command, **({"env": environment} if environment else {}))
        if result.returncode != 0 and "already exists" not in (result.stderr or ""):
            raise Unavailable(f"Cannot create database {database}: {redact(result.stderr.strip(), target)}")
        created.append(database)
    return created


def wait_until_ready(runner: Runner, target: dict, timeout: int, sleep=time.sleep) -> None:
    deadline = time.monotonic() + timeout
    while True:
        # The image's temporary initialization server accepts Unix socket connections.
        # Only the final server listens on TCP at the container's internal port.
        result = _run(runner, ["docker", "exec", "-u", "postgres", target["container"],
                               "pg_isready", "-h", "127.0.0.1", "-p", "5432",
                               "-U", "postgres", "-d", "meridian"], timeout=15)
        if result.returncode == 0:
            return
        if time.monotonic() >= deadline:
            raise Unavailable(f"{target['container']} did not become ready within {timeout}s; "
                              f"inspect it with: docker logs {target['container']}")
        sleep(1)


# ---------------------------------------------------------------------------
# Actions
# ---------------------------------------------------------------------------

def build_plan(root: Path, args: argparse.Namespace, target: dict, runner: Runner, environ: dict[str, str]) -> dict:
    contract = load_module(root, CONTRACT, "integration_evidence")
    databases = declared_databases(contract)
    suites = narrow(select_suites(contract, args.suite), getattr(args, "test_filter", None))
    runner_module = load_module(root, RUNNER, "run_service_backed_integrations")
    processes = runner_module.declared_processes(suites, contract.PRIMARY_DATABASE)
    _, withheld = child_environment(environ, target)
    projects = list(dict.fromkeys(suite["project"] for suite in suites.values()))
    plan = {
        "authoritative": False,
        "authoritativeCheck": "Meridian CI / integration-gate",
        "target": {key: target[key] for key in ("mode", "host", "port", "user", "container") if target.get(key) is not None},
        "serverVersionNote": "Hosted gate runs PostgreSQL 17; container mode uses the same pinned image."
        if target["mode"] == "container" else "External server: its major version may differ from the hosted PostgreSQL 17.",
        "reachable": tcp_reachable(target["host"], target["port"]),
        "databases": list(databases),
        "connectionVariables": {name: redact(connection_string(target, "meridian"), target) for name in CONNECTION_VARIABLES},
        "withheldVariables": withheld,
        "suites": list(suites),
        "processes": [{"name": p["name"], "database": p["database"], "filter": p["filter"]} for p in processes],
        "builds": [] if args.no_build else [
            ["dotnet", "build", project, "-c", args.configuration] for project in projects],
    }
    if target["mode"] == "container":
        plan["dockerAvailable"] = docker_available(runner)
        existing = inspect_container(runner, target["container"]) if plan["dockerAvailable"] else None
        plan["container"] = None if existing is None else {
            "running": existing["running"],
            "ownedByThisCheckout": existing["labels"].get(ROLE_LABEL) == ROLE_VALUE
            and existing["labels"].get(CHECKOUT_LABEL) == target["checkout"]}
    return plan


def action_plan(root, args, target, runner, environ) -> int:
    plan = build_plan(root, args, target, runner, environ)
    if args.json:
        print(json.dumps(plan, indent=2))
        return EXIT_OK
    t = plan["target"]
    print(f"Target: {t['mode']} PostgreSQL at {t['host']}:{t['port']} as {t['user']}"
          + (f" (container {t['container']})" if t.get("container") else ""))
    print(f"  reachable now: {'yes' if plan['reachable'] else 'no'}")
    if "dockerAvailable" in plan:
        print(f"  docker daemon: {'available' if plan['dockerAvailable'] else 'not reachable'}")
        if plan["container"] is not None:
            state = "running" if plan["container"]["running"] else "stopped"
            owner = "this checkout" if plan["container"]["ownedByThisCheckout"] else "NOT this checkout"
            print(f"  container: {state}, owned by {owner}")
    print(f"  {plan['serverVersionNote']}")
    print(f"Databases (created if missing, never dropped): {', '.join(plan['databases'])}")
    print(f"Suites: {', '.join(plan['suites'])}")
    for process in plan["processes"]:
        print(f"  {process['name']}: database {process['database']}, filter {process['filter']}")
    if plan["withheldVariables"]:
        print("Withheld from test processes (replaced by the isolated target): " + ", ".join(plan["withheldVariables"]))
    for command in plan["builds"]:
        print("Build: " + shlex.join(command))
    nxt = "run" if plan["reachable"] else "up"
    flags = " --external" if t["mode"] == "external" else ""
    print(f"Next: python3 build/python/cli/buildctl.py integration-env {nxt}{flags}")
    print("Local results are rehearsal evidence; Meridian CI / integration-gate stays authoritative.")
    return EXIT_OK


def action_up(root, args, target, runner, environ) -> int:
    contract = load_module(root, CONTRACT, "integration_evidence")
    databases = declared_databases(contract)
    if target["mode"] == "container":
        if not docker_available(runner):
            raise Unavailable("Docker daemon is not reachable. Start Docker, or use a PostgreSQL server you already run: "
                              f"set {PASSWORD_VARIABLE} and add --external (default port {DEFAULT_EXTERNAL_PORT}).")
        existing = inspect_container(runner, target["container"])
        if existing is None:
            if tcp_reachable(target["host"], target["port"]):
                raise Refused(f"Port {target['port']} is already in use by something other than integration-env; choose another --port.")
            command = ["docker", "run", "--detach", "--name", target["container"],
                       "--label", f"{ROLE_LABEL}={ROLE_VALUE}", "--label", f"{CHECKOUT_LABEL}={target['checkout']}",
                       "--env", f"POSTGRES_USER={CONTAINER_USER}", "--env", f"POSTGRES_PASSWORD={CONTAINER_PASSWORD}",
                       "--env", "POSTGRES_DB=meridian",
                       "--publish", f"127.0.0.1:{target['port']}:5432", POSTGRES_IMAGE]
            result = _run(runner, command, timeout=600)
            if result.returncode != 0:
                raise Unavailable(f"docker run failed: {redact(result.stderr.strip(), target)}")
            print(f"Started {target['container']} ({POSTGRES_IMAGE.split('@')[0]}) on 127.0.0.1:{target['port']}")
        else:
            require_owned(existing, target)
            if not existing["running"]:
                result = _run(runner, ["docker", "start", target["container"]])
                if result.returncode != 0:
                    raise Unavailable(f"docker start failed: {redact(result.stderr.strip(), target)}")
                print(f"Restarted {target['container']}")
            else:
                print(f"Reusing running {target['container']}")
        wait_until_ready(runner, target, args.timeout)
    elif not tcp_reachable(target["host"], target["port"]):
        raise Unavailable(f"No PostgreSQL server is listening on {target['host']}:{target['port']}. "
                          "Start your local server, or omit --external to use a disposable container.")
    created = ensure_databases(runner, target, databases)
    print(f"Databases ready: {', '.join(databases)}" + (f" (created {', '.join(created)})" if created else " (all existed)"))
    flags = " --external" if target["mode"] == "external" else ""
    print(f"Next: python3 build/python/cli/buildctl.py integration-env run{flags}")
    return EXIT_OK


def action_env(root, args, target, runner, environ) -> int:
    if target["mode"] == "external":
        reference = "${MERIDIAN_LOCAL_PG_PASSWORD}" if args.shell == "bash" else "$env:MERIDIAN_LOCAL_PG_PASSWORD"
    else:
        reference = None
    lines = []
    for name in CONNECTION_VARIABLES:
        value = connection_string(target, "meridian", reference)
        lines.append(f'export {name}="{value}"' if args.shell == "bash" else f'$env:{name} = "{value}"')
    lines.append('export MERIDIAN_DISABLE_DOCKER_TESTS="false"' if args.shell == "bash"
                 else '$env:MERIDIAN_DISABLE_DOCKER_TESTS = "false"')
    print("\n".join(lines))
    return EXIT_OK


def action_down(root, args, target, runner, environ) -> int:
    if target["mode"] == "external":
        raise Refused("integration-env never stops servers or drops databases it did not create; "
                      "manage your own server directly.")
    if not docker_available(runner):
        raise Unavailable("Docker daemon is not reachable; nothing was removed.")
    existing = inspect_container(runner, target["container"])
    if existing is None:
        print(f"{target['container']} does not exist; nothing to remove.")
        return EXIT_OK
    require_owned(existing, target)
    result = _run(runner, ["docker", "rm", "--force", "--volumes", target["container"]])
    if result.returncode != 0:
        raise Unavailable(f"docker rm failed: {redact(result.stderr.strip(), target)}")
    print(f"Removed {target['container']} and its anonymous data volume.")
    return EXIT_OK


def _git_revision(root: Path) -> dict:
    def git(*arguments):
        try:
            result = subprocess.run(["git", *arguments], cwd=root, capture_output=True, text=True, check=False)
        except OSError:
            return ""
        return result.stdout.strip() if result.returncode == 0 else ""
    return {"commit": git("rev-parse", "HEAD") or None, "dirty": bool(git("status", "--porcelain", "--untracked-files=no"))}


def action_run(root, args, target, runner, environ, launch=None) -> int:
    contract = load_module(root, CONTRACT, "integration_evidence")
    databases = declared_databases(contract)
    suites = narrow(select_suites(contract, args.suite), getattr(args, "test_filter", None))
    module = load_module(root, RUNNER, "run_service_backed_integrations")
    if not tcp_reachable(target["host"], target["port"]):
        flags = " --external" if target["mode"] == "external" else ""
        raise Unavailable(f"Nothing is listening on {target['host']}:{target['port']}. "
                          f"Run: python3 build/python/cli/buildctl.py integration-env up{flags}")
    if target["mode"] == "container":
        existing = inspect_container(runner, target["container"]) if docker_available(runner) else None
        if existing is None:
            raise Refused(f"{target['host']}:{target['port']} answers but {target['container']} is not a container "
                          "integration-env created; refusing to run against an unknown server.")
        require_owned(existing, target)
    ensure_databases(runner, target, databases)

    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    results_dir = (args.results_dir or (root / RESULTS_ROOT / stamp)).resolve()
    if results_dir.exists() and any(results_dir.iterdir()):
        raise Refused(f"{results_dir} is not empty; choose a new --results-dir so earlier TRX files cannot count as evidence.")
    results_dir.mkdir(parents=True, exist_ok=True)
    environment, withheld = child_environment(environ, target)
    summary = {
        "schema": 1, "tool": "buildctl integration-env run", "authoritative": False,
        "authoritativeCheck": "Meridian CI / integration-gate",
        "startedUtc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "revision": _git_revision(root),
        "target": {key: target[key] for key in ("mode", "host", "port", "user", "container") if target.get(key) is not None},
        "suites": list(suites), "filter": getattr(args, "test_filter", None), "withheldVariables": withheld, "steps": [], "outcome": "running",
    }
    launch = launch or module.run
    summary_path = results_dir / "run-summary.json"

    def record(name: str, command: list[str], code: int, started: float) -> None:
        summary["steps"].append({"name": name, "command": shlex.join(command), "exitCode": code,
                                 "seconds": round(time.monotonic() - started, 1)})

    def write_summary() -> None:
        summary["finishedUtc"] = datetime.now(timezone.utc).isoformat(timespec="seconds")
        summary_path.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")

    lock = threading.Lock()
    try:
        if not args.no_build:
            for project in dict.fromkeys(suite["project"] for suite in suites.values()):
                command = ["dotnet", "build", project, "-c", args.configuration]
                started = time.monotonic()
                code = launch(command, environment, "build " + Path(project).stem, lock)
                record("build " + Path(project).stem, command, code, started)
                if code != 0:
                    summary["outcome"] = "build-failed"
                    write_summary()
                    print(f"Build failed for {project}; no tests were run. Summary: {summary_path}", file=sys.stderr)
                    return EXIT_FAILED
        processes = module.declared_processes(suites, contract.PRIMARY_DATABASE)
        with tempfile.TemporaryDirectory(prefix="meridian-local-integrations-", ignore_cleanup_errors=True) as temporary:
            for process in processes:
                private = Path(temporary) / process["name"]
                private.mkdir()
                started = time.monotonic()
                try:
                    output = None
                    if process["isolated"]:
                        output = module.isolated_output(module.built_output(process["project"], args.configuration).resolve(),
                                                        process["name"], Path(process["project"]).stem + ".dll")
                    process_env = module.process_environment(environment, process["database"], str(private),
                                                             contract.PRIMARY_DATABASE)
                    process_env.update(module.suite_environment(process, results_dir))
                    command = module.build_command(process, configuration=args.configuration, results_dir=results_dir,
                                                   settings="tests/coverlet.runsettings", output=output)
                except (OSError, ValueError) as error:
                    record(process["name"], [], module.PREPARATION_FAILED, started)
                    print(f"[{process['name']}] Cannot prepare: {error}", file=sys.stderr)
                    continue
                record(process["name"], command, launch(command, process_env, process["name"], lock), started)
        prefixes = list(dict.fromkeys([*suites, *(p["name"] for p in processes)]))
        command = [sys.executable, VALIDATOR, "--results-dir", str(results_dir),
                   "--output", str(results_dir / "skip-evidence.json")]
        for prefix in prefixes:
            command += ["--require-trx-prefix", prefix]
        started = time.monotonic()
        validation = runner(command, cwd=root, capture_output=True, text=True, check=False)
        record("validate-test-results", command, validation.returncode, started)
        if validation.returncode != 0:
            print(redact((validation.stderr or validation.stdout).strip(), target), file=sys.stderr)
    except KeyboardInterrupt:
        summary["outcome"] = "interrupted"
        write_summary()
        print(f"\nInterrupted. Partial summary: {summary_path}. The database was not changed beyond the tests' own schemas; "
              "rerun with a new --results-dir.", file=sys.stderr)
        return EXIT_INTERRUPTED
    failed = [step["name"] for step in summary["steps"] if step["exitCode"] != 0]
    summary["outcome"] = "failed" if failed else "passed"
    write_summary()
    if failed:
        print(f"Local integration rehearsal FAILED: {', '.join(failed)}. Summary: {summary_path}", file=sys.stderr)
        return EXIT_FAILED
    print(f"Local integration rehearsal passed ({len(processes)} processes). Summary: {summary_path}")
    print("This is rehearsal evidence; Meridian CI / integration-gate remains the authoritative check.")
    return EXIT_OK


ACTIONS = {"plan": action_plan, "up": action_up, "env": action_env, "run": action_run, "down": action_down}


def cmd_integration_env(args: argparse.Namespace, root: Path, runner: Runner = subprocess.run,
                        environ: dict[str, str] | None = None) -> int:
    environ = dict(os.environ) if environ is None else environ
    try:
        target = resolve_target(args, root, environ)
        return ACTIONS[args.action](root, args, target, runner, environ)
    except Refused as error:
        print(f"integration-env {args.action}: refused: {error}", file=sys.stderr)
        return EXIT_REFUSED
    except Unavailable as error:
        print(f"integration-env {args.action}: unavailable: {error}", file=sys.stderr)
        return EXIT_UNAVAILABLE
