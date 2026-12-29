from __future__ import annotations

import re
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
STORE_PATH = (
    REPO_ROOT
    / "src"
    / "Meridian.Storage"
    / "DirectLending"
    / "PostgresDirectLendingStateStore.cs"
)
OPERATIONS_PATH = (
    REPO_ROOT
    / "src"
    / "Meridian.Storage"
    / "DirectLending"
    / "PostgresDirectLendingStateStore.Operations.cs"
)
MIGRATION_PATH = (
    REPO_ROOT
    / "src"
    / "Meridian.Storage"
    / "DirectLending"
    / "Migrations"
    / "005_direct_lending_operations.sql"
)
README_PATH = REPO_ROOT / "src" / "Meridian.Storage" / "README.md"


class DirectLendingOutboxClaimSqlTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.store_source = STORE_PATH.read_text(encoding="utf-8")
        cls.operations_source = OPERATIONS_PATH.read_text(encoding="utf-8")
        cls.migration_source = MIGRATION_PATH.read_text(encoding="utf-8")
        cls.storage_readme = README_PATH.read_text(encoding="utf-8")

    def test_pending_outbox_poll_claims_rows_with_postgres_skip_locked(self) -> None:
        self.assertIn("with next_messages as", self.operations_source)
        self.assertIn("for update skip locked", self.operations_source)
        self.assertIn('update {Qualified("outbox_message")} message', self.operations_source)
        self.assertIn("where message.outbox_message_id = next_messages.outbox_message_id", self.operations_source)

    def test_pending_outbox_poll_sets_visibility_lease_before_returning_rows(self) -> None:
        self.assertIn("set visible_after = now() + interval '5 minutes'", self.operations_source)
        self.assertIn("returning message.outbox_message_id", self.operations_source)
        self.assertNotIn("select outbox_message_id,\n                   topic,\n                   message_key", self.operations_source)

    def test_outbox_inserts_are_idempotent_by_topic_and_message_key(self) -> None:
        # One row per key. The only permitted change to an existing row is giving a pending message that
        # has no tenant the tenant of the command that asked for the same work; its payload never changes.
        inserts = re.findall(r"on conflict \(topic, message_key\) do (.*?);", self.store_source, re.DOTALL)
        self.assertEqual(1, len(inserts))
        clause = " ".join(inserts[0].split())
        self.assertRegex(clause, r"^update set headers = \(case .*? end\) \|\| jsonb_build_object\('tenantId', excluded\.headers -> 'tenantId'\) where ")
        self.assertEqual(
            "existing.processed_at is null and existing.headers ->> 'tenantId' is null and excluded.headers ->> 'tenantId' is not null",
            clause.split(" where ", 1)[1],
        )
        self.assertIn("ux_outbox_message_topic_message_key", self.migration_source)
        self.assertIn("on __SCHEMA__.outbox_message(topic, message_key)", self.migration_source)

    def test_storage_readme_documents_multi_host_outbox_claiming(self) -> None:
        self.assertIn("FOR UPDATE SKIP LOCKED", self.storage_readme)
        self.assertIn("short lease", self.storage_readme)
        self.assertIn("multiple hosted workers", self.storage_readme)


if __name__ == "__main__":
    unittest.main()
