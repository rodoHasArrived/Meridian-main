"""Prove restored databases against a real, disposable PostgreSQL server.

The server is created in a temporary directory and removed afterwards. These tests are skipped
only where PostgreSQL server binaries or PowerShell are not installed.
"""

import base64
from datetime import datetime
import glob
import json
import os
from pathlib import Path
import shutil
import socket
import stat
import subprocess
import tempfile
import unittest


REPO_ROOT = Path(__file__).resolve().parents[2]
RECOVERY = REPO_ROOT / "build/scripts/recovery"
KEY = base64.b64encode(b"a" * 32).decode("ascii")

SCHEMA = """
create schema "Odd Name";
create function public.refuse_change() returns trigger language plpgsql as
  $$ begin raise exception 'posted rows are immutable'; end $$;
create table public.journal(
  id bigint generated always as identity primary key,
  status varchar(12) not null check (status in ('Open', 'Posted')),
  amount numeric(38, 18) not null check (amount <> 0),
  doubled numeric generated always as (amount * 2) stored,
  ratio double precision, payload jsonb, raw bytea, recorded_at timestamptz not null default now());
create index journal_posted on public.journal(recorded_at) where status in ('Posted', 'Open');
create trigger immutable before update or delete on public.journal
  for each row execute function public.refuse_change();
create table public.partitioned(id int, region text not null) partition by list (region);
create table public.partitioned_eu partition of public.partitioned for values in ('EU');
alter table public.partitioned_eu add constraint ranges check (id between 1 and 9 and length(region) between 2 and 3);
create table "Odd Name"."Quote""d"(meridian_row text, note text);
create view public.posted as select id, amount from public.journal where status in ('Posted');
alter table public.partitioned enable row level security;
create policy eu_only on public.partitioned using (region in ('EU', 'UK'));
create type public.side as enum ('Buy', 'Sell');
create domain public.positive as numeric check (value > 0);
create rule keep_quotes as on delete to "Odd Name"."Quote""d" do instead nothing;
create sequence public.ticket increment by -5;
insert into public.journal(status, amount, ratio, payload, raw)
  select 'Posted', n + 0.123456789012345678, n / 3.0, jsonb_build_object('n', n), decode(md5(n::text), 'hex')
  from generate_series(1, 50) n;
insert into public.partitioned values (1, 'EU');
insert into "Odd Name"."Quote""d" values ('one', E'line\\nbreak | "quoted"'), ('one', E'line\\nbreak | "quoted"'), (null, null);
select nextval('public.ticket'), nextval('public.ticket');
"""


def server_binary(name: str) -> str | None:
    found = sorted(glob.glob(f"/usr/lib/postgresql/*/bin/{name}"), key=lambda path: int(path.split("/")[4]))
    return found[-1] if found else shutil.which(name)


@unittest.skipUnless(server_binary("initdb") and shutil.which("pwsh") and os.name == "posix",
                     "PostgreSQL server binaries and PowerShell 7 are required.")
class DatabaseRestoreVerificationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.cluster = Path(tempfile.mkdtemp(prefix="mdl-restore-pg-", dir="/var/tmp"))
        cls.addClassCleanup(shutil.rmtree, cls.cluster, True)
        # PostgreSQL refuses to run as root, which is the user in some containers.
        cls.as_server = ["runuser", "-u", "postgres", "--"] if os.geteuid() == 0 else []
        if cls.as_server:
            shutil.chown(cls.cluster, "postgres")
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            cls.port = probe.getsockname()[1]
        cls.server("initdb", "-D", str(cls.cluster / "data"), "-A", "trust", "-U", "postgres", "--no-sync")
        cls.addClassCleanup(cls.server, "pg_ctl", "-D", str(cls.cluster / "data"), "-m", "immediate", "stop")
        cls.server("pg_ctl", "-w", "-D", str(cls.cluster / "data"), "-l", str(cls.cluster / "log"), "-o",
                   f"-p {cls.port} -c listen_addresses=127.0.0.1 -c unix_socket_directories={cls.cluster} -c fsync=off "
                   "-c archive_mode=on", "start")
        # Set where a test can change them; command-line settings would win over ALTER SYSTEM.
        cls.sql("postgres", "alter system set archive_command = 'true'")
        cls.sql("postgres", "alter system set archive_timeout = 60")
        cls.sql("postgres", "select pg_reload_conf()")
        cls.sql("postgres", "create database template_source")
        cls.sql("template_source", SCHEMA)

    @classmethod
    def server(cls, tool: str, *arguments: str) -> None:
        subprocess.run([*cls.as_server, server_binary(tool), *arguments], check=True, cwd="/",
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=60)

    @classmethod
    def sql(cls, database: str, statement: str) -> str:
        return subprocess.run(
            [server_binary("psql"), "-XqAt", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1", "-p", str(cls.port),
             "-U", "postgres", "-d", database], input=statement, check=True, capture_output=True, text=True, timeout=30,
        ).stdout.strip()

    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        (self.root / "data").mkdir()
        (self.root / "data/probe.txt").write_text("committed-state", encoding="utf-8")
        for database in ("source", "target"):
            self.sql("postgres", f"drop database if exists {database} with (force)")
        self.sql("postgres", "create database source template template_source")
        self.sql("postgres", "create database target")

    def connection(self, database: str) -> str:
        return f"Host=127.0.0.1;Port={self.port};Database={database};Username=postgres"

    def wrapper(self, tool: str, database: str, statement: str, *, before: bool) -> str:
        """Run a real client tool with one statement committed just before or after it."""
        change = (f"'{server_binary('psql')}' -Xq -v ON_ERROR_STOP=1 -h 127.0.0.1 -p {self.port} -U postgres "
                  f"-d \"${{TARGET:-{database}}}\" <<'SQL' >/dev/null\n{statement}\nSQL\n")
        path = self.root / f"{tool}-wrapper"
        # The nightly check picks its own database name, so read it from the tool's arguments.
        target = "" if before else 'P=; for a in "$@"; do [ "$P" = --dbname ] && TARGET=$a; P=$a; done\n'
        run = f"'{server_binary(tool)}' \"$@\"\n"
        path.write_text(f"#!/bin/bash\nset -e\n{target}{change + run if before else run + change}", encoding="utf-8")
        path.chmod(path.stat().st_mode | stat.S_IXUSR)
        return str(path)

    def run_script(self, script: str, *arguments: str):
        environment = {**os.environ, "MDC_RECOVERY_ENCRYPTION_KEY_BASE64": KEY}
        command = [shutil.which("pwsh"), "-NoLogo", "-NoProfile", "-File", str(RECOVERY / script),
                   "-ConnectionString", self.connection("source"), "-DataRoot", str(self.root / "data"),
                   "-BackupRoot", str(self.root / "backups"), "-SourceCommit", "a" * 40]
        for option, tool in (("-PgDumpPath", "pg_dump"), ("-PgRestorePath", "pg_restore"), ("-PsqlPath", "psql")):
            if option not in arguments:
                command += [option, server_binary(tool)]
        return subprocess.run([*command, *arguments], cwd=REPO_ROOT, env=environment,
                              capture_output=True, text=True, timeout=90)

    def recover(self, mode: str, *arguments: str):
        receipt = self.root / f"receipt-{len(list(self.root.glob('receipt-*')))}.json"
        result = self.run_script(
            "invoke-production-recovery.ps1", "-Mode", mode, "-RestoreConnectionString", self.connection("target"),
            "-RestoreDataRoot", str(self.root / f"restored-{receipt.stem}"), "-AllowDatabaseOverwrite",
            "-ReceiptPath", str(receipt), *arguments)
        return result, json.loads(receipt.read_text(encoding="utf-8-sig"))

    def published_result(self):
        return json.loads((self.root / "data/_restore-check/status.json").read_text(encoding="utf-8-sig"))

    def nightly(self, *arguments: str):
        result = self.run_script("invoke-nightly-restore-check.ps1", "-WorkRoot", str(self.root / "work"), *arguments)
        status = json.loads((self.root / "backups/restore-check-status.json").read_text(encoding="utf-8-sig"))
        self.assertEqual("", self.sql("postgres", "select datname from pg_database where datname like 'meridian_restore%'"))
        self.assertEqual([], list((self.root / "work").glob("*")))
        return result, status

    def test_restore_matches_its_snapshot_while_the_source_keeps_changing(self):
        linked = self.root / "elsewhere"
        linked.mkdir()
        (linked / "ledger.wal").write_text("linked-state", encoding="utf-8")
        (self.root / "data/linked").symlink_to(linked, target_is_directory=True)
        dump = self.wrapper("pg_dump", "source", "insert into public.journal(status, amount) values ('Open', 7);", before=True)
        result, receipt = self.recover("Drill", "-PgDumpPath", dump, "-AllowLiveDataRoot")

        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("committed-state", next(self.root.glob("restored-*/probe.txt")).read_text(encoding="utf-8"))
        self.assertEqual("linked-state", next(self.root.glob("restored-*/linked/ledger.wal")).read_text(encoding="utf-8"))
        verification = receipt["databaseVerification"]
        self.assertEqual("verified", verification["status"])
        # The row committed after the snapshot is in neither the dump nor the fingerprint.
        self.assertEqual((3, 54), (verification["tables"], verification["rows"]))
        self.assertTrue(verification["definitionsCompared"])
        self.assertEqual("51", self.sql("source", "select count(*) from public.journal"))
        self.assertEqual("50", self.sql("target", "select count(*) from public.journal"))
        self.assertEqual({"status": "not-run"}, receipt["ledgerAudit"])
        manifest = next((self.root / "backups").glob("backup-*/manifest.json")).read_text(encoding="utf-8")
        self.assertNotIn("journal", manifest, "table names stay inside the encrypted fingerprint")

    def test_restore_that_lost_or_changed_anything_is_rejected_by_name(self):
        restore = self.wrapper("pg_restore", "target", """
            alter table public.journal disable trigger immutable;
            delete from public.partitioned;
            update "Odd Name"."Quote""d" set note = 'changed' where note is null;
            alter table public.journal drop constraint journal_status_check;
            drop index public.journal_posted;
            create or replace function public.refuse_change() returns trigger language plpgsql as
              $$ begin return new; end $$;
            alter sequence public.journal_id_seq restart;
            alter type public.side rename value 'Sell' to 'Short';
            alter domain public.positive drop constraint positive_check;
            drop rule keep_quotes on "Odd Name"."Quote""d";
        """, before=False)
        result, receipt = self.recover("Drill", "-PgRestorePath", restore)

        self.assertNotEqual(0, result.returncode)
        self.assertEqual(("failed", "failed"), (receipt["status"], receipt["databaseVerification"]["status"]))
        for expected in (
            "10 difference(s)",
            "trigger public.journal immutable has a different definition",
            "table public.partitioned_eu has 0 rows, expected 1",
            'table "Odd Name"."Quote""d" has different content in its 3 rows',
            "constraint public.journal journal_status_check is missing",
            "index public.journal journal_posted is missing",
            "function public.refuse_change() has a different definition",
            "sequence public.journal_id_seq is at '', behind '50'",
            "enum public.side has a different definition",
            "domain public.positive has a different definition",
            'rule "Odd Name"."Quote""d" keep_quotes is missing',
        ):
            self.assertIn(expected, receipt["error"])

    def test_extra_target_objects_fail_a_drill_but_only_warn_in_a_real_restore(self):
        self.sql("target", "create table public.leftover(id int)")
        drill, receipt = self.recover("Drill")
        self.assertNotEqual(0, drill.returncode)
        self.assertIn("table public.leftover is not in the backup", receipt["error"])

        restore, receipt = self.recover("Restore", "-BackupPath", receipt["backupPath"])
        self.assertEqual(0, restore.returncode, restore.stderr)
        self.assertEqual("verified", receipt["databaseVerification"]["status"])
        self.assertEqual(2, receipt["databaseVerification"]["unexpectedObjects"])
        self.assertIn("public.leftover", restore.stdout + restore.stderr)

    def test_backup_without_a_fingerprint_restores_but_claims_no_verification(self):
        result, receipt = self.recover("Drill", "-SkipDatabaseFingerprint")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual({"status": "not-recorded"}, receipt["databaseVerification"])

    def test_ledger_audit_runs_against_the_restored_copy_and_its_failure_fails_the_restore(self):
        meridian = self.root / "Meridian"
        meridian.write_text(
            "#!/bin/bash\n[ \"$1\" = --verify-ledger-audit ] || exit 2\n"
            "case \"$MERIDIAN_LEDGER_CONNECTION_STRING\" in *Database=target*) ;; *) exit 3;; esac\n"
            "echo '{\"status\":\"broken\",\"detail\":\"event 7 was altered\",\"chainedEvents\":6}'; exit 6\n", encoding="utf-8")
        meridian.chmod(0o755)
        result, receipt = self.recover("Drill", "-MeridianPath", str(meridian))
        self.assertNotEqual(0, result.returncode)
        self.assertEqual({"status": "broken", "chainedEvents": 6}, receipt["ledgerAudit"])
        self.assertIn("event 7 was altered", receipt["error"])

        # A program that exits successfully without answering has not checked anything.
        meridian.write_text("#!/bin/bash\nexit 0\n", encoding="utf-8")
        self.sql("postgres", "drop database target")
        self.sql("postgres", "create database target")
        result, receipt = self.recover("Drill", "-MeridianPath", str(meridian))
        self.assertNotEqual(0, result.returncode)
        self.assertEqual({"status": "could-not-check"}, receipt["ledgerAudit"])

    def test_failed_restore_does_not_copy_row_values_into_the_plaintext_receipt(self):
        self.sql("source", "create table public.holder(tax_id text); insert into public.holder values ('SECRET-123'), ('SECRET-123')")
        restore = self.root / "failing-restore"
        restore.write_text(
            f"#!/bin/bash\n'{server_binary('psql')}' -Xq -v ON_ERROR_STOP=1 -h 127.0.0.1 -p {self.port} -U postgres -d source "
            "-c 'create unique index holder_once on public.holder(tax_id)'\n", encoding="utf-8")
        restore.chmod(0o755)
        result, receipt = self.recover("Drill", "-PgRestorePath", str(restore))
        self.assertNotEqual(0, result.returncode)
        self.assertIn("could not create unique index", receipt["error"])
        self.assertNotIn("SECRET-123", json.dumps(receipt) + result.stdout + result.stderr)

    def test_backup_of_a_running_host_fails_when_a_linked_folder_is_unavailable(self):
        (self.root / "data/archive").symlink_to(self.root / "unmounted", target_is_directory=True)
        result, receipt = self.recover("Drill", "-AllowLiveDataRoot")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("link archive points to a location that is not available", receipt["error"])
        self.assertEqual([], list((self.root / "backups").glob("backup-*")))

    def test_plain_backups_never_expire_the_last_backup_proven_to_restore(self):
        def aged(name: str, proven_at: str | None = None) -> Path:
            backup = self.root / "backups" / name
            backup.mkdir(parents=True)
            if proven_at:
                (backup / "restore-verified.json").write_text(json.dumps({"verifiedAtUtc": proven_at}), encoding="utf-8")
            os.utime(backup, (0, 0))
            return backup

        unproven = aged("backup-20200103T000000Z")
        earlier = aged("backup-20200101T000000Z", "2020-01-01T01:00:00+00:00")
        proven = aged("backup-20200102T000000Z", "2020-01-02T01:00:00+00:00")
        result = self.run_script("invoke-production-recovery.ps1", "-Mode", "Backup")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual((True, False, False), (proven.exists(), earlier.exists(), unproven.exists()))

    def test_nightly_check_tells_meridian_when_the_backup_disk_is_unavailable(self):
        (self.root / "data/_restore-check").mkdir()
        (self.root / "data/_restore-check/status.json").write_text(json.dumps({
            "schemaVersion": 1, "status": "passed", "lastPassedAtUtc": "2026-01-01T00:00:00Z", "consecutiveFailures": 0}), encoding="utf-8")
        (self.root / "backups").write_text("not a folder", encoding="utf-8")
        seen = []
        for _ in range(2):
            result = self.run_script("invoke-nightly-restore-check.ps1", "-WorkRoot", str(self.root / "work"))
            self.assertNotEqual(0, result.returncode)
            seen.append(self.published_result())
        self.assertEqual([("failed", 1), ("failed", 2)], [(item["status"], item["consecutiveFailures"]) for item in seen])
        self.assertEqual("2026-01-01T00:00:00Z", seen[1]["lastPassedAtUtc"])
        self.assertEqual(seen[0]["failingSinceUtc"], seen[1]["failingSinceUtc"])

    def test_nightly_check_reports_failures_recovers_and_always_removes_its_copy(self):
        abandoned = "meridian_restore_check_20200101t000000z"
        self.sql("postgres", f"create database {abandoned}")
        (self.root / "work" / abandoned).mkdir(parents=True)
        staging = self.root / "backups" / f".backup-20200101T000000Z-{'0' * 32}"
        staging.mkdir(parents=True)
        os.utime(staging, (0, 0))
        (self.root / "data/writer.lock").touch()
        (self.root / "data/empty").mkdir()
        old = self.root / "backups/backup-20200101T000000Z"
        old.mkdir(parents=True)
        os.utime(old, (0, 0))
        lossy = self.wrapper("pg_restore", "unused", "delete from public.partitioned;", before=False)

        result, status = self.nightly("-PgRestorePath", lossy, "-RequireContinuousArchiving", "-MaximumArchiveTimeoutSeconds", "30")
        self.assertNotEqual(0, result.returncode)
        self.assertEqual(("failed", 1, None), (status["status"], status["consecutiveFailures"], status["lastPassedAtUtc"]))
        self.assertIn("public.partitioned_eu has 0 rows", status["error"])
        self.assertIn("archive_timeout is 60 seconds", status["error"])
        self.assertTrue(Path(status["receiptPath"]).is_file())
        published = self.published_result()
        self.assertEqual(("failed", 1, None), (published["status"], published["consecutiveFailures"], published["lastPassedAtUtc"]))
        self.assertNotIn("partitioned", json.dumps(published), "Meridian's copy carries no error text")

        self.assertFalse(staging.exists(), "an interrupted run's unencrypted staging directory is removed")
        self.assertTrue(old.exists(), "a failed check must not expire older backups")

        result, status = self.nightly("-RequireContinuousArchiving")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(("passed", 0, "verified"), (status["status"], status["consecutiveFailures"], status["continuousArchiving"]))
        self.assertIsNotNone(status["lastPassedAtUtc"])
        published = self.published_result()
        self.assertEqual({"schemaVersion", "status", "completedAtUtc", "lastPassedAtUtc", "consecutiveFailures", "failingSinceUtc", "overdueAtUtc"}, set(published))
        self.assertEqual("passed", published["status"])
        self.assertAlmostEqual(36, (datetime.fromisoformat(published["overdueAtUtc"])
                                    - datetime.fromisoformat(status["startedAtUtc"])).total_seconds() / 3600, places=3)
        self.assertFalse(old.exists(), "a passed check applies retention")
        self.assertEqual(("verified", "not-run"), (status["databaseVerification"], status["ledgerAudit"]))
        self.assertEqual(1, len(list((self.root / "backups").glob("backup-*/restore-verified.json"))))
        self.assertTrue(json.loads(Path(status["receiptPath"]).read_text(encoding="utf-8-sig"))["dataRootCapturedLive"])

        # Archiving that stalls records no failure, and its earlier success must not count.
        self.sql("postgres", "alter system set archive_command = ''")
        self.sql("postgres", "alter system set archive_timeout = 5")
        self.sql("postgres", "select pg_reload_conf()")
        result, status = self.nightly("-RequireContinuousArchiving", "-MaximumArchiveTimeoutSeconds", "5")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("was not archived within 5 seconds", status["error"])
        self.assertIsNotNone(status["lastPassedAtUtc"], "the last good run stays visible")
        self.assertEqual(3, len(list((self.root / "backups").glob("backup-*/manifest.json"))), "every backup is kept")


if __name__ == "__main__":
    unittest.main()
