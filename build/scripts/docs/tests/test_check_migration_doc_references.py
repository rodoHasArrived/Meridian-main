#!/usr/bin/env python3
"""Regression coverage for the documented migration-name drift check."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path


MODULE_PATH = Path(__file__).resolve().parents[1] / "check-migration-doc-references.py"
SPEC = importlib.util.spec_from_file_location("check_migration_doc_references", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
check = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = check
SPEC.loader.exec_module(check)


def _write(root: Path, relative: str, text: str) -> None:
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


class CheckMigrationDocReferencesTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        migrations = "src/Meridian.Storage/Ledger/Migrations"
        _write(self.root, f"{migrations}/V_ledger_029__journal_leg_currency_backfill.sql", "select 1;\n")
        _write(self.root, f"{migrations}/V_ledger_030__journal_immutability.sql", "select 1;\n")
        _write(
            self.root,
            "database/migration-reservations.json",
            json.dumps(
                {
                    "version": 1,
                    "migration_sets": [
                        {
                            "id": "ledger",
                            "filename_template": "V_ledger_{ordinal:03d}__{slug}.sql",
                            "reservations": [{"ordinal": 44, "slug": "equalization_policy"}],
                        }
                    ],
                }
            ),
        )

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def _run(self, doc: str) -> list[str]:
        _write(self.root, "docs/engineering/blueprint.md", doc)
        return [finding.render() for finding in check.scan(self.root, ["docs"])]

    def test_existing_migration_passes(self) -> None:
        self.assertEqual(self._run("Run `V_ledger_030__journal_immutability.sql` first.\n"), [])

    def test_reserved_migration_passes(self) -> None:
        self.assertEqual(self._run("Add `V_ledger_044__equalization_policy.sql`.\n"), [])

    def test_name_on_an_ordinal_taken_by_another_script_is_reported(self) -> None:
        findings = self._run("Add `V_ledger_029__incentive_fee_policy.sql`.\n")
        self.assertEqual(len(findings), 1)
        self.assertIn("V_ledger_029__incentive_fee_policy.sql", findings[0])
        self.assertIn("taken by `V_ledger_029__journal_leg_currency_backfill.sql`", findings[0])

    def test_name_with_no_file_and_no_reservation_is_reported(self) -> None:
        findings = self._run("Add `V_ledger_120__something_new.sql`.\n")
        self.assertEqual(len(findings), 1)
        self.assertIn("no such file exists", findings[0])

    def test_placeholder_names_are_ignored(self) -> None:
        self.assertEqual(self._run("Add `V_ledger_<next>__incentive_fee_policy.sql`.\n"), [])

    def test_historical_marker_skips_the_line(self) -> None:
        doc = "Planned `V_ledger_031__private_capital_commitments.sql`. <!-- migration-ref: historical -->\n"
        self.assertEqual(self._run(doc), [])

    def test_generated_trees_are_excluded(self) -> None:
        _write(self.root, "docs/generated/database/schema.md", "`V_ledger_099__gone.sql`\n")
        self.assertEqual(check.scan(self.root, ["docs"]), [])

    def test_main_returns_one_on_findings(self) -> None:
        _write(self.root, "docs/a.md", "`V_ledger_099__gone.sql`\n")
        self.assertEqual(check.main(["--root", str(self.root), "--summary", "docs"]), 1)


if __name__ == "__main__":
    unittest.main()
