"""Safety and behavior checks for `buildctl.py integration-env` (local integration-gate rehearsal).

Every Docker and psql call goes through a fake runner, so these tests never start a container or
touch a database. They read the real suite contract, runner and workflow, so drift between this
tool and Meridian CI / integration-gate fails here.
"""

import argparse
import contextlib
import importlib.util
import io
import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import yaml

ROOT = Path(__file__).resolve().parents[2]
MODULE = ROOT / "build/python/cli/integration_env.py"
spec = importlib.util.spec_from_file_location("integration_env", MODULE)
env = importlib.util.module_from_spec(spec)
spec.loader.exec_module(env)

SECRET = "Synthetic-S3cret-Value"
FOREIGN = "postgres://prod:prod-only-secret@ledger.prod.example:5432/meridian"


def arguments(action, **overrides):
    values = dict(action=action, external=False, host="127.0.0.1", port=None, user="postgres", suite=[],
                  test_filter=None, configuration="Release", no_build=True, results_dir=None, shell="bash",
                  json=False, timeout=1)
    values.update(overrides)
    return argparse.Namespace(**values)


class FakeDocker:
    """Records commands; answers docker/psql the way a real daemon and server would."""

    def __init__(self, *, daemon=True, container=None, databases=("meridian",)):
        self.daemon = daemon
        self.container = container  # None or {"labels": {...}, "running": bool}
        self.databases = set(databases)
        self.commands = []

    def __call__(self, command, **kwargs):
        self.commands.append(list(command))
        ok = lambda out="": subprocess.CompletedProcess(command, 0, out, "")
        fail = lambda err="": subprocess.CompletedProcess(command, 1, "", err)
        if command[0] == "docker" and command[1] == "info":
            return ok("29.0.0") if self.daemon else fail("Cannot connect to the Docker daemon")
        if command[0] == "docker" and command[1] == "inspect":
            if self.container is None:
                return fail("No such container")
            state = {"Config": {"Labels": self.container["labels"]}, "State": {"Running": self.container["running"]}}
            return ok(json.dumps([state]))
        if command[0] == "docker" and command[1] in ("run", "start", "rm"):
            return ok("id")
        if "pg_isready" in command:
            return ok()
        sql = command[-1]
        if sql.startswith("SELECT 1 FROM pg_database"):
            name = sql.split("'")[1]
            return ok("1\n" if name in self.databases else "")
        if sql.startswith("CREATE DATABASE"):
            self.databases.add(sql.split('"')[1])
            return ok()
        if command[0].endswith("python3") or "validate-test-results.py" in " ".join(command):
            return ok()
        raise AssertionError(f"Unexpected command {command}")

    def mutating(self):
        return [c for c in self.commands if (c[0] == "docker" and c[1] in ("run", "start", "rm"))
                or any(str(part).startswith(("CREATE", "DROP", "ALTER")) for part in c)]


def invoke(args, runner, environ=None, reachable=False, which=True):
    stdout, stderr = io.StringIO(), io.StringIO()
    with mock.patch.object(env, "tcp_reachable", return_value=reachable), \
            mock.patch.object(env.shutil, "which", side_effect=lambda name: name if which else None), \
            mock.patch.object(env, "wait_until_ready"), \
            contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
        code = env.cmd_integration_env(args, ROOT, runner=runner, environ=dict(environ or {}))
    return code, stdout.getvalue(), stderr.getvalue()


def owned(running=True, checkout=None):
    return {"labels": {env.ROLE_LABEL: env.ROLE_VALUE, env.CHECKOUT_LABEL: checkout or env.checkout_id(ROOT)},
            "running": running}


class ContractParityTests(unittest.TestCase):
    """The tool must keep mirroring the hosted integration-gate job."""

    def setUp(self):
        workflow = yaml.safe_load((ROOT / ".github/workflows/meridian-ci.yml").read_text(encoding="utf-8"))
        self.job = workflow["jobs"]["integration-gate"]

    def test_connection_variables_match_the_hosted_job(self):
        hosted = sorted(name for name in self.job["env"] if name.endswith("_CONNECTION_STRING"))
        self.assertEqual(sorted(env.CONNECTION_VARIABLES), hosted)

    def test_image_and_disposable_credential_match_the_hosted_service(self):
        service = self.job["services"]["postgres"]
        self.assertEqual(env.POSTGRES_IMAGE, service["image"])
        self.assertEqual(env.CONTAINER_PASSWORD, service["env"]["POSTGRES_PASSWORD"])
        self.assertEqual(env.CONTAINER_USER, service["env"]["POSTGRES_USER"])

    def test_databases_and_suites_come_from_the_shared_contract(self):
        contract = env.load_module(ROOT, env.CONTRACT, "integration_evidence_contract")
        code, out, _ = invoke(arguments("plan", json=True), FakeDocker(daemon=False))
        self.assertEqual(code, 0)
        plan = json.loads(out)
        self.assertEqual(plan["databases"], list(contract.DATABASES))
        self.assertEqual(plan["suites"], list(contract.SUITES))
        self.assertFalse(plan["authoritative"])


class TargetGuardTests(unittest.TestCase):
    def test_non_loopback_hosts_are_refused_for_every_action(self):
        for host in ("ledger.prod.example", "10.0.0.5", "192.168.1.20", "0.0.0.0", "::"):
            for action in ("plan", "up", "env", "run", "down"):
                for external in (False, True):
                    docker = FakeDocker()
                    code, _, err = invoke(arguments(action, host=host, external=external), docker)
                    self.assertEqual(code, env.EXIT_REFUSED, (host, action))
                    self.assertIn("not a loopback address", err)
                    self.assertEqual(docker.commands, [], "refusal must happen before any command runs")

    def test_loopback_forms_are_accepted(self):
        for host in ("localhost", "127.0.0.1", "127.10.0.2", "::1", "[::1]"):
            env.require_loopback(host)

    def test_inherited_database_settings_never_reach_test_processes(self):
        target = env.resolve_target(arguments("run", external=True), ROOT, {env.PASSWORD_VARIABLE: SECRET})
        inherited = {"MERIDIAN_DATABASE_URL": FOREIGN, "MERIDIAN_LEDGER_CONNECTION_STRING": FOREIGN,
                     "MERIDIAN_CRM_CONNECTION_STRING": FOREIGN, env.PASSWORD_VARIABLE: SECRET, "PATH": "/bin"}
        child, withheld = env.child_environment(inherited, target)
        self.assertNotIn("MERIDIAN_DATABASE_URL", child)
        self.assertNotIn("MERIDIAN_CRM_CONNECTION_STRING", child)
        self.assertNotIn(env.PASSWORD_VARIABLE, child)
        self.assertNotIn(FOREIGN, child.values())
        self.assertEqual(child["PATH"], "/bin")
        for name in env.CONNECTION_VARIABLES:
            self.assertIn("Host=127.0.0.1;", child[name])
        self.assertEqual(child["MERIDIAN_DISABLE_DOCKER_TESTS"], "false")
        self.assertEqual(withheld, ["MERIDIAN_CRM_CONNECTION_STRING", "MERIDIAN_DATABASE_URL",
                                    "MERIDIAN_LEDGER_CONNECTION_STRING"])

    def test_password_that_would_break_the_connection_string_is_refused(self):
        code, _, err = invoke(arguments("plan", external=True), FakeDocker(), {env.PASSWORD_VARIABLE: "a;Host=evil"})
        self.assertEqual(code, env.EXIT_REFUSED)
        self.assertNotIn("a;Host=evil", err)

    def test_multiline_filter_is_refused(self):
        code, _, _ = invoke(arguments("plan", test_filter="A\nB"), FakeDocker(daemon=False))
        self.assertEqual(code, env.EXIT_REFUSED)


class SecretRedactionTests(unittest.TestCase):
    def test_plan_never_prints_the_external_password(self):
        environ = {env.PASSWORD_VARIABLE: SECRET, "MERIDIAN_DATABASE_URL": FOREIGN}
        for as_json in (False, True):
            code, out, err = invoke(arguments("plan", external=True, json=as_json), FakeDocker(), environ, reachable=True)
            self.assertEqual(code, 0)
            self.assertNotIn(SECRET, out + err)
            self.assertNotIn("prod-only-secret", out + err)
            self.assertIn("MERIDIAN_DATABASE_URL", out)  # named as withheld, value never shown

    def test_env_references_the_password_variable_instead_of_printing_it(self):
        environ = {env.PASSWORD_VARIABLE: SECRET}
        for shell, reference in (("bash", "${MERIDIAN_LOCAL_PG_PASSWORD}"), ("pwsh", "$env:MERIDIAN_LOCAL_PG_PASSWORD")):
            code, out, _ = invoke(arguments("env", external=True, shell=shell), FakeDocker(), environ)
            self.assertEqual(code, 0)
            self.assertNotIn(SECRET, out)
            self.assertEqual(out.count(reference), len(env.CONNECTION_VARIABLES))

    def test_database_errors_are_redacted(self):
        def failing(command, **kwargs):
            return subprocess.CompletedProcess(command, 2, "", f'FATAL: password={SECRET} authentication failed "{SECRET}"')
        code, out, err = invoke(arguments("up", external=True), failing, {env.PASSWORD_VARIABLE: SECRET}, reachable=True)
        self.assertEqual(code, env.EXIT_UNAVAILABLE)
        self.assertNotIn(SECRET, out + err)


class ContainerLifecycleTests(unittest.TestCase):
    def test_readiness_waits_for_the_final_server_even_when_the_bootstrap_socket_accepts(self):
        target = {"container": "meridian-integration-pg-55433", "port": 55433}
        probes = []

        def probe(command, **kwargs):
            probes.append(command)
            # During initdb the socket is up, but the final TCP listener is still absent.
            tcp = "-h" in command and command[command.index("-h") + 1] == "127.0.0.1"
            return subprocess.CompletedProcess(command, 2 if tcp and len(probes) == 1 else 0)

        pause = mock.Mock()
        env.wait_until_ready(probe, target, timeout=90, sleep=pause)
        pause.assert_called_once_with(1)
        self.assertEqual(len(probes), 2)
        for command in probes:
            self.assertEqual(command[:6], ["docker", "exec", "-u", "postgres", target["container"], "pg_isready"])
            self.assertEqual(command[command.index("-h") + 1], "127.0.0.1")
            self.assertEqual(command[command.index("-p") + 1], "5432")

    def test_readiness_raises_at_deadline_if_the_final_server_never_appears(self):
        target = {"container": "meridian-integration-pg-55433", "port": 55433}
        probe = mock.Mock(return_value=subprocess.CompletedProcess([], 2))
        pause = mock.Mock()
        with mock.patch.object(env.time, "monotonic", side_effect=[1.0, 2.0]):
            with self.assertRaisesRegex(env.Unavailable, "did not become ready"):
                env.wait_until_ready(probe, target, timeout=1, sleep=pause)
        probe.assert_called_once()
        pause.assert_not_called()

    def test_missing_docker_is_reported_without_side_effects(self):
        docker = FakeDocker(daemon=False)
        code, _, err = invoke(arguments("up"), docker)
        self.assertEqual(code, env.EXIT_UNAVAILABLE)
        self.assertIn("--external", err)
        self.assertEqual(docker.mutating(), [])

    def test_up_creates_a_labelled_loopback_container_and_the_declared_databases(self):
        docker = FakeDocker()
        code, out, _ = invoke(arguments("up"), docker)
        self.assertEqual(code, 0, out)
        run = next(c for c in docker.commands if c[:2] == ["docker", "run"])
        self.assertIn(f"{env.ROLE_LABEL}={env.ROLE_VALUE}", run)
        self.assertIn(f"{env.CHECKOUT_LABEL}={env.checkout_id(ROOT)}", run)
        self.assertIn(f"127.0.0.1:{env.DEFAULT_CONTAINER_PORT}:5432", run)
        self.assertEqual(docker.databases, {"meridian", "meridian_tax_lot", "meridian_companion"})

    def test_up_twice_is_idempotent(self):
        docker = FakeDocker(container=owned(), databases=("meridian", "meridian_tax_lot", "meridian_companion"))
        code, out, _ = invoke(arguments("up"), docker, reachable=True)
        self.assertEqual(code, 0)
        self.assertIn("Reusing", out)
        self.assertEqual(docker.mutating(), [])

    def test_interrupted_up_resumes_by_starting_the_stopped_container_and_creating_only_missing_databases(self):
        docker = FakeDocker(container=owned(running=False), databases=("meridian", "meridian_tax_lot"))
        code, _, _ = invoke(arguments("up"), docker)
        self.assertEqual(code, 0)
        self.assertEqual(docker.mutating(), [
            ["docker", "start", "meridian-integration-pg-55432"],
            next(c for c in docker.commands if c[-1].startswith("CREATE"))])
        self.assertTrue(docker.mutating()[1][-1].endswith('"meridian_companion"'))

    def test_foreign_container_is_never_reused_or_removed(self):
        for labels in ({}, {env.ROLE_LABEL: "something-else"}):
            for action in ("up", "down", "run"):
                docker = FakeDocker(container={"labels": labels, "running": True})
                code, _, err = invoke(arguments(action), docker, reachable=True)
                self.assertEqual(code, env.EXIT_REFUSED, action)
                self.assertIn("not created by integration-env", err)
                self.assertEqual(docker.mutating(), [])

    def test_another_checkouts_container_is_left_alone(self):
        docker = FakeDocker(container=owned(checkout="0123456789ab"))
        code, _, err = invoke(arguments("down"), docker)
        self.assertEqual(code, env.EXIT_REFUSED)
        self.assertIn("--port", err)
        self.assertEqual(docker.mutating(), [])

    def test_port_held_by_another_process_is_refused(self):
        docker = FakeDocker()
        code, _, err = invoke(arguments("up"), docker, reachable=True)
        self.assertEqual(code, env.EXIT_REFUSED)
        self.assertIn("already in use", err)
        self.assertEqual(docker.mutating(), [])

    def test_down_removes_only_the_owned_container(self):
        docker = FakeDocker(container=owned())
        code, _, _ = invoke(arguments("down"), docker)
        self.assertEqual(code, 0)
        self.assertEqual(docker.mutating(), [["docker", "rm", "--force", "--volumes", "meridian-integration-pg-55432"]])

    def test_down_never_touches_an_external_server(self):
        docker = FakeDocker()
        code, _, _ = invoke(arguments("down", external=True), docker, reachable=True)
        self.assertEqual(code, env.EXIT_REFUSED)
        self.assertEqual(docker.commands, [])

    def test_no_command_ever_drops_or_alters_a_database(self):
        docker = FakeDocker(databases=())
        invoke(arguments("up"), docker)
        statements = [c[-1] for c in docker.commands if c[0] != "docker" or c[1] == "exec"]
        self.assertTrue(statements)
        self.assertFalse([s for s in statements if s.upper().startswith(("DROP", "ALTER", "TRUNCATE", "DELETE"))])


class RunTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temporary.cleanup)
        self.results = Path(self.temporary.name) / "results"
        self.launched = []

    def run_action(self, launch_code=0, raise_interrupt=False, **overrides):
        def launch(command, environment, name, lock):
            if raise_interrupt:
                raise KeyboardInterrupt
            self.launched.append((name, command, environment))
            return launch_code(name) if callable(launch_code) else launch_code
        docker = FakeDocker(databases=("meridian", "meridian_tax_lot", "meridian_companion"))
        args = arguments("run", external=True, results_dir=self.results, **overrides)
        original = env.action_run
        with mock.patch.dict(env.ACTIONS, {"run": lambda *a: original(*a, launch=launch)}):
            code, out, err = invoke(args, docker, {env.PASSWORD_VARIABLE: SECRET, "MERIDIAN_DATABASE_URL": FOREIGN},
                                    reachable=True)
        summary_path = self.results / "run-summary.json"
        summary = json.loads(summary_path.read_text(encoding="utf-8")) if summary_path.exists() else None
        return code, out, err, summary

    def test_selected_suite_runs_with_its_declared_database_and_a_narrowing_filter(self):
        code, out, err, summary = self.run_action(suite=["direct-lending"], test_filter="FullyQualifiedName~Covenant")
        self.assertEqual(code, 0, err)
        [(name, command, environment)] = self.launched
        self.assertEqual(name, "direct-lending-integrations")
        self.assertIn("(Category=Integration)&(FullyQualifiedName~Covenant)", command)
        self.assertIn("Database=meridian_companion", environment["MERIDIAN_LEDGER_CONNECTION_STRING"])
        self.assertNotIn("MERIDIAN_DATABASE_URL", environment)
        self.assertEqual(summary["outcome"], "passed")
        self.assertFalse(summary["authoritative"])
        self.assertEqual(summary["withheldVariables"], ["MERIDIAN_DATABASE_URL"])
        self.assertNotIn(SECRET, json.dumps(summary))
        self.assertNotIn("prod-only-secret", json.dumps(summary))

    def test_full_run_attempts_every_declared_process_even_after_a_failure(self):
        contract = env.load_module(ROOT, env.CONTRACT, "integration_evidence_contract_run")
        runner = env.load_module(ROOT, env.RUNNER, "runner_contract_run")
        expected = [p["name"] for p in runner.declared_processes(contract.SUITES, contract.PRIMARY_DATABASE)]
        with mock.patch.object(runner, "isolated_output", return_value=Path("/isolated")), \
                mock.patch.object(env, "load_module", side_effect=lambda r, rel, n: runner if rel == env.RUNNER
                                  else contract):
            code, _, err, summary = self.run_action(launch_code=lambda name: 1 if "tax-lot" in name else 0)
        self.assertEqual(code, env.EXIT_FAILED)
        self.assertEqual([name for name, _, _ in self.launched], expected)
        self.assertEqual(summary["outcome"], "failed")
        self.assertIn("tax-lot-journal", err)

    def test_build_failure_stops_before_tests_and_is_recorded(self):
        code, _, _, summary = self.run_action(no_build=False, suite=["demo"], launch_code=1)
        self.assertEqual(code, env.EXIT_FAILED)
        self.assertEqual(summary["outcome"], "build-failed")
        self.assertEqual([name for name, _, _ in self.launched], ["build Meridian.Demo.Tests"])

    def test_interrupt_keeps_a_partial_summary(self):
        code, _, err, summary = self.run_action(raise_interrupt=True, suite=["demo"])
        self.assertEqual(code, env.EXIT_INTERRUPTED)
        self.assertEqual(summary["outcome"], "interrupted")
        self.assertIn("Partial summary", err)

    def test_existing_results_are_never_reused_as_evidence(self):
        self.results.mkdir(parents=True)
        (self.results / "old.trx").write_text("stale", encoding="utf-8")
        code, _, err, _ = self.run_action(suite=["demo"])
        self.assertEqual(code, env.EXIT_REFUSED)
        self.assertIn("not empty", err)
        self.assertEqual(self.launched, [])

    def test_unreachable_server_is_reported_before_any_build(self):
        docker = FakeDocker()
        code, _, err = invoke(arguments("run", external=True, no_build=False), docker,
                              {env.PASSWORD_VARIABLE: SECRET}, reachable=False)
        self.assertEqual(code, env.EXIT_UNAVAILABLE)
        self.assertIn("integration-env up --external", err)
        self.assertEqual(docker.commands, [])

    def test_container_mode_refuses_an_unknown_server_on_the_port(self):
        docker = FakeDocker(daemon=True, container=None)
        code, _, err = invoke(arguments("run"), docker, reachable=True)
        self.assertEqual(code, env.EXIT_REFUSED)
        self.assertIn("unknown server", err)


if __name__ == "__main__":
    unittest.main()
