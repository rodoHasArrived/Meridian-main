"""buildctl dev-db: isolated PostgreSQL clusters that cannot reach beyond their own directory.

Pure checks (connection-string redaction, host classification, ownership and path rules,
missing prerequisites) always run. The lifecycle test runs a real cluster when PostgreSQL
server binaries are installed and is skipped otherwise.
"""

from __future__ import annotations

import argparse
import contextlib
import importlib.util
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

REPO_ROOT = Path(__file__).resolve().parents[2]
MODULE = REPO_ROOT / "build/python/cli/dev_db.py"
spec = importlib.util.spec_from_file_location("dev_db", MODULE)
dev_db = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dev_db)

SYNTHETIC_SECRET = "s3cr3t-synthetic-Value!"


def namespace(**values) -> argparse.Namespace:
    defaults = {"name": "default", "pg_bin": None, "port": None, "json": False, "all": False,
                "shell": "bash", "redact": False, "yes": False, "connection": []}
    defaults.update(values)
    return argparse.Namespace(**defaults)


def run(action: str, root: Path, **values) -> tuple[int, str, str]:
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = dev_db.cmd_dev_db(namespace(dev_db_action=action, **values), root)
    return code, out.getvalue(), err.getvalue()


class ConnectionStringTests(unittest.TestCase):
    def test_redaction_hides_passwords_in_both_forms(self):
        key_value = f"Host=db.internal;Port=5432;Username=app;Password={SYNTHETIC_SECRET};Database=ledger"
        url = f"postgresql://app:{SYNTHETIC_SECRET}@db.internal:5432/ledger"
        for value in (key_value, url, key_value.replace("Password", "pwd")):
            with self.subTest(value=value[:20]):
                self.assertNotIn(SYNTHETIC_SECRET, dev_db.redact(value))
                self.assertIn("***", dev_db.redact(value))

    def test_host_classification(self):
        cases = {
            "localhost": "loopback", "127.0.0.1": "loopback", "127.4.5.6": "loopback", "::1": "loopback",
            "[::1]": "loopback", "/var/run/postgresql": "socket", "db.internal": "remote",
            "10.0.0.5": "remote", "localhost,prod.example": "remote", "": "missing",
        }
        for host, expected in cases.items():
            with self.subTest(host=host):
                self.assertEqual(dev_db.classify_host(host), expected)

    def test_parse_aliases_and_url(self):
        parsed = dev_db.parse_connection_string("Server=localhost;User Id=x;Initial Catalog=y")
        self.assertEqual((parsed["host"], parsed["username"], parsed["database"]), ("localhost", "x", "y"))
        parsed = dev_db.parse_connection_string("postgres://u:p%40ss@127.0.0.1:6543/meridian")
        self.assertEqual((parsed["host"], parsed["port"], parsed["password"], parsed["database"]),
                         ("127.0.0.1", "6543", "p@ss", "meridian"))


class GuardTests(unittest.TestCase):
    """Fixture C (production resource protection) and Fixture G (secret redaction)."""

    def setUp(self):
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def test_check_refuses_remote_environment_target_without_disclosing_secret(self):
        environment = {
            "MERIDIAN_LEDGER_CONNECTION_STRING": f"Host=prod-db.example.com;Password={SYNTHETIC_SECRET}",
            "MERIDIAN_TEST_POSTGRES_CONNECTION_STRING": f"Host=127.0.0.1;Port=55401;Password={SYNTHETIC_SECRET}",
            "UNRELATED_CONNECTION_STRING": "Host=elsewhere",
        }
        with mock.patch.dict(os.environ, environment, clear=True):
            code, out, err = run("check", self.root)
        self.assertEqual(code, dev_db.EXIT_REFUSED)
        self.assertIn("REFUSED  MERIDIAN_LEDGER_CONNECTION_STRING: remote", out)
        self.assertIn("ok       MERIDIAN_TEST_POSTGRES_CONNECTION_STRING: loopback", out)
        self.assertNotIn("UNRELATED", out)
        self.assertNotIn(SYNTHETIC_SECRET, out + err)

    def test_check_accepts_loopback_arguments_and_reports_json(self):
        code, out, _ = run("check", self.root, connection=["Host=localhost;Password=x"], json=True)
        self.assertEqual(code, 0)
        self.assertTrue(json.loads(out)[0]["allowed"])

    def test_check_without_targets_is_a_no_op(self):
        with mock.patch.dict(os.environ, {}, clear=True):
            code, out, _ = run("check", self.root)
        self.assertEqual(code, 0)
        self.assertIn("nothing to check", out)

    def test_reset_and_down_refuse_directories_without_marker(self):
        foreign = self.root / dev_db.STATE_ROOT / "default"
        (foreign / "data").mkdir(parents=True)
        (foreign / "data" / "precious.txt").write_text("not ours", encoding="utf-8")
        for action in ("reset", "down", "env"):
            with self.subTest(action=action):
                code, _, err = run(action, self.root, yes=True)
                self.assertEqual(code, dev_db.EXIT_REFUSED)
                self.assertIn("ownership marker", err)
        self.assertTrue((foreign / "data" / "precious.txt").exists())

    def test_up_refuses_foreign_directory_before_looking_for_tools(self):
        foreign = self.root / dev_db.STATE_ROOT / "default"
        foreign.mkdir(parents=True)
        (foreign / "PG_VERSION").write_text("16", encoding="utf-8")
        code, _, err = run("up", self.root, pg_bin=str(self.root / "missing"))
        self.assertEqual(code, dev_db.EXIT_REFUSED)
        self.assertEqual(sorted(p.name for p in foreign.iterdir()), ["PG_VERSION"])

    @unittest.skipIf(os.name == "nt", "symlink creation needs privileges on Windows")
    def test_symlinked_instance_is_refused(self):
        target = self.root / "elsewhere"
        target.mkdir()
        (self.root / dev_db.STATE_ROOT).mkdir(parents=True)
        (self.root / dev_db.STATE_ROOT / "default").symlink_to(target, target_is_directory=True)
        code, _, err = run("reset", self.root, yes=True)
        self.assertEqual(code, dev_db.EXIT_REFUSED)
        self.assertIn("symbolic link", err)
        self.assertTrue(target.exists())

    def test_invalid_instance_names_are_rejected(self):
        for name in ("../escape", "UPPER", "", "a" * 40, "x/y"):
            with self.subTest(name=name):
                code, _, err = run("status", self.root, name=name)
                self.assertEqual(code, dev_db.EXIT_USAGE)
                self.assertIn("Invalid instance name", err)
        self.assertFalse((self.root / "artifacts").exists())

    def test_reset_requires_confirmation(self):
        directory = self.root / dev_db.STATE_ROOT / "default"
        directory.mkdir(parents=True)
        dev_db.write_marker(directory, {"schema": dev_db.MARKER_SCHEMA, "state": "ready"})
        code, _, err = run("reset", self.root)
        self.assertEqual(code, dev_db.EXIT_USAGE)
        self.assertIn("--yes", err)
        self.assertTrue(directory.exists())


class PrerequisiteTests(unittest.TestCase):
    """Fixture A: a missing PostgreSQL installation is diagnosed and nothing is created."""

    def test_missing_tools_exit_with_remediation_and_no_mutation(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            root = Path(temporary)
            with mock.patch.object(dev_db.shutil, "which", return_value=None), \
                    mock.patch.object(dev_db, "_candidate_bin_dirs", return_value=[]), \
                    mock.patch.dict(os.environ, {}, clear=True):
                code, _, err = run("up", root)
            self.assertEqual(code, dev_db.EXIT_MISSING_PREREQUISITE)
            self.assertIn("initdb, pg_ctl", err)
            self.assertIn("Docker/Testcontainers", err)
            instance = root / dev_db.STATE_ROOT / "default"
            self.assertEqual([p.name for p in instance.iterdir()] if instance.exists() else [], [])

    def test_explicit_incomplete_bin_dir_is_reported(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            with self.assertRaises(dev_db.DevDbError) as raised:
                dev_db.find_pg_bin(temporary, environ={})
            self.assertEqual(raised.exception.code, dev_db.EXIT_MISSING_PREREQUISITE)

    def test_default_port_is_stable_per_checkout_and_instance(self):
        first = dev_db.default_port(Path("/work/a"), "default")
        self.assertEqual(first, dev_db.default_port(Path("/work/a"), "default"))
        self.assertTrue(dev_db.PORT_RANGE[0] <= first <= dev_db.PORT_RANGE[1])
        ports = {dev_db.default_port(Path(f"/work/{n}"), "default") for n in range(20)}
        self.assertGreater(len(ports), 15)


class LockTests(unittest.TestCase):
    """Fixture F: an interrupted command leaves recoverable state, never a stuck instance."""

    def test_stale_lock_from_dead_process_is_reclaimed_and_live_lock_blocks(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            directory = Path(temporary) / "instance"
            directory.mkdir()
            (directory / dev_db.LOCK).write_text("999999999", encoding="utf-8")
            with contextlib.redirect_stderr(io.StringIO()):
                with dev_db.instance_lock(directory):
                    self.assertEqual((directory / dev_db.LOCK).read_text(encoding="utf-8"), str(os.getpid()))
                    with self.assertRaises(dev_db.DevDbError):
                        with dev_db.instance_lock(directory):
                            pass
            self.assertFalse((directory / dev_db.LOCK).exists())

    def test_old_empty_lock_is_reclaimed_but_fresh_one_blocks(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            directory = Path(temporary)
            lock = directory / dev_db.LOCK
            lock.write_text("", encoding="utf-8")
            with self.assertRaises(dev_db.DevDbError):
                with dev_db.instance_lock(directory):
                    pass
            os.utime(lock, (0, 0))
            with contextlib.redirect_stderr(io.StringIO()):
                with dev_db.instance_lock(directory):
                    pass
            self.assertFalse(lock.exists())

    def test_interrupted_initialization_requires_explicit_reset(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            root = Path(temporary)
            directory = root / dev_db.STATE_ROOT / "default"
            (directory / "data").mkdir(parents=True)
            (directory / "data" / "partial").write_text("half-written", encoding="utf-8")
            dev_db.write_marker(directory, {"schema": dev_db.MARKER_SCHEMA, "state": "initializing", "port": 55555})
            fake_bin = root / "bin"
            fake_bin.mkdir()
            for tool in dev_db._REQUIRED_TOOLS:
                (fake_bin / tool).write_text("", encoding="utf-8")
            code, _, err = run("up", root, pg_bin=str(fake_bin))
            self.assertEqual(code, dev_db.EXIT_NOT_READY)
            self.assertIn("interrupted during initialization", err)
            self.assertIn("reset", err)
            self.assertTrue((directory / "data" / "partial").exists())
            self.assertFalse((directory / dev_db.LOCK).exists())


def _real_pg_bin() -> Path | None:
    try:
        return dev_db.find_pg_bin(None)
    except dev_db.DevDbError:
        return None


@unittest.skipUnless(_real_pg_bin(), "PostgreSQL server binaries (initdb, pg_ctl) are not installed")
class LifecycleTests(unittest.TestCase):
    """Fixture B (repeatable bootstrap) against a real disposable cluster."""

    def test_up_twice_env_status_down_reset(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            root = Path(temporary)
            if hasattr(os, "geteuid") and os.geteuid() == 0:
                os.chmod(root, 0o755)  # the delegated 'postgres' account must traverse it
            name = "lifecycle-test"
            self.addCleanup(lambda: run("reset", root, name=name, yes=True))
            port = _free_port()

            code, out, err = run("up", root, name=name, port=port)
            self.assertEqual(code, 0, err)
            self.assertNotIn(Path(root / dev_db.STATE_ROOT / name / dev_db.PASSWORD_FILE).read_text().strip(), out)
            marker_before = (root / dev_db.STATE_ROOT / name / dev_db.MARKER).read_text(encoding="utf-8")

            code, out, err = run("up", root, name=name)
            self.assertEqual(code, 0, err)
            self.assertIn("already running", out)
            self.assertEqual((root / dev_db.STATE_ROOT / name / dev_db.MARKER).read_text(encoding="utf-8"),
                             marker_before)

            code, out, _ = run("status", root, name=name, json=True)
            self.assertEqual(code, 0)
            report = json.loads(out)
            self.assertTrue(report["running"])
            self.assertIn("Password=***", report["connection"])

            code, out, _ = run("env", root, name=name, shell="pwsh")
            self.assertTrue(out.startswith(f"$env:{dev_db.TEST_VARIABLE} = 'Host=127.0.0.1;Port={port};"))
            if shutil.which("psql") or (_real_pg_bin() / "psql").exists():
                password = (root / dev_db.STATE_ROOT / name / dev_db.PASSWORD_FILE).read_text().strip()
                psql = shutil.which("psql") or str(_real_pg_bin() / "psql")
                result = subprocess.run(
                    [psql, "-h", "127.0.0.1", "-p", str(port), "-U", dev_db.DEFAULT_USER, "-d",
                     dev_db.DEFAULT_DATABASE, "-tAc", "select current_database()"],
                    env={**os.environ, "PGPASSWORD": password}, capture_output=True, text=True, timeout=30, check=False)
                self.assertEqual(result.stdout.strip(), dev_db.DEFAULT_DATABASE, result.stderr)

            self.assertEqual(run("down", root, name=name)[0], 0)
            code, out, _ = run("down", root, name=name)
            self.assertIn("not running", out)
            self.assertEqual(run("up", root, name=name)[0], 0)  # restart keeps data and port
            self.assertEqual(run("reset", root, name=name, yes=True)[0], 0)
            self.assertFalse((root / dev_db.STATE_ROOT / name).exists())
            self.assertEqual(run("reset", root, name=name, yes=True)[0], 0)  # idempotent


def _free_port() -> int:
    import socket
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


class CliWiringTests(unittest.TestCase):
    def test_buildctl_exposes_dev_db_and_rejects_unknown_actions(self):
        result = subprocess.run([sys.executable, str(REPO_ROOT / "build/python/cli/buildctl.py"), "dev-db", "--help"],
                                capture_output=True, text=True, timeout=60, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        for action in ("up", "status", "env", "down", "reset", "check"):
            self.assertIn(action, result.stdout)
        bad = subprocess.run([sys.executable, str(REPO_ROOT / "build/python/cli/buildctl.py"), "dev-db", "drop-prod"],
                             capture_output=True, text=True, timeout=60, check=False)
        self.assertNotEqual(bad.returncode, 0)


if __name__ == "__main__":
    unittest.main()
