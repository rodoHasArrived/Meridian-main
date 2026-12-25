from __future__ import annotations

import json
import tempfile
import unittest
from pathlib import Path

from tools.schema_control.render import contract_pages, render_schema_mermaid, render_snapshot


class SchemaRenderTests(unittest.TestCase):
    def test_large_contract_set_is_paginated_without_omitting_objects(self) -> None:
        contracts = {
            "types": [
                {
                    "full_name": f"Meridian.Contracts.Ledger.Dto{'A' if index < 41 else 'Z'}{index % 41:03d}",
                    "contract_sets": ["ledger-contracts"],
                    "members": [],
                    "references": [],
                }
                for index in range(81)
            ]
        }
        config = {
            "migration_sets": [],
            "contract_sets": [
                {
                    "id": "ledger-contracts",
                    "schemas": ["ledger"],
                    "diagram": True,
                }
            ],
        }
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            render_snapshot(
                root,
                catalog={"schemas": []},
                migrations={"migration_sets": [], "files": []},
                contracts=contracts,
                dependencies={"nodes": [], "edges": []},
                policy_report={"failed": False, "findings": []},
                config=config,
            )

            index = (root / "docs/contracts/ledger-contracts.md").read_text(
                encoding="utf-8"
            )
            second_page = (
                root / "docs/contracts/ledger-contracts-dton-dtoz.md"
            ).read_text(encoding="utf-8")

            pages = "".join(
                path.read_text(encoding="utf-8")
                for path in (root / "docs/contracts").glob("ledger-contracts-*.md")
            )

        self.assertIn("(ledger-contracts-dton-dtoz.md)", index)
        self.assertIn("DtoZ039", second_page)
        for item in contracts["types"]:
            self.assertEqual(1, pages.count(f'["{item["full_name"].rsplit(".", 1)[1]}"]'))

    def test_adding_a_contract_changes_only_the_page_its_name_falls_in(self) -> None:
        def contract(name: str) -> dict:
            return {"full_name": f"Meridian.Contracts.Ledger.{name}"}

        items = [contract(f"{prefix}{index:02d}") for prefix in ("Accrual", "Cash", "Journal", "Period") for index in range(30)]
        before = dict(contract_pages(items, 40))
        self.assertGreater(len(before), 2)
        for name in ("Aardvark", "Journal15b", "Zebra"):
            after = dict(contract_pages([*items, contract(name)], 40))
            changed = [label for label in before.keys() | after.keys() if before.get(label) != after.get(label)]
            self.assertEqual(1, len(changed), name)

    def test_names_that_cannot_be_divided_still_appear_once(self) -> None:
        items = [{"full_name": f"N{index}.Same"} for index in range(5)]
        items += [{"full_name": f"N.{name}"} for name in ("Same1", "SameAbc", "SameAbd", "Samez", "A", "_x")]
        pages = contract_pages(items, 2)
        self.assertCountEqual([item["full_name"] for item in items], [item["full_name"] for _, page in pages for item in page])
        self.assertEqual(len(pages), len({label for label, _ in pages}))

    def test_renders_deterministic_partitioned_docs_and_diagrams(self) -> None:
        catalog = {
            "schemas": [
                {
                    "name": "ledger",
                    "relations": [
                        {
                            "name": "journal_entries",
                            "kind": "table",
                            "comment": "Posted journals",
                            "columns": [
                                {"name": "journal_entry_id", "data_type": "uuid"}
                            ],
                            "constraints": [
                                {
                                    "name": "pk",
                                    "type": "primary_key",
                                    "columns": ["journal_entry_id"],
                                }
                            ],
                            "indexes": [],
                        }
                    ],
                    "functions": [],
                    "triggers": [],
                    "policies": [],
                }
            ]
        }
        migrations = {
            "migration_sets": [{"id": "ledger", "schema": "ledger"}],
            "files": [],
        }
        contracts = {
            "types": [
                {
                    "full_name": "Meridian.Contracts.Ledger.JournalDto",
                    "contract_sets": ["ledger-contracts"],
                    "classification": "dto",
                    "members": [{"name": "Id", "type": "Guid"}],
                    "references": [],
                }
            ]
        }
        config = {
            "migration_sets": [{"id": "ledger", "schema": "ledger"}],
            "contract_sets": [
                {"id": "ledger-contracts", "schemas": ["ledger"], "diagram": True}
            ],
        }
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            first = render_snapshot(
                root,
                catalog=catalog,
                migrations=migrations,
                contracts=contracts,
                dependencies={"nodes": [], "edges": []},
                policy_report={"failed": False, "findings": []},
                config=config,
            )
            second = render_snapshot(
                root,
                catalog=catalog,
                migrations=migrations,
                contracts=contracts,
                dependencies={"nodes": [], "edges": []},
                policy_report={"failed": False, "findings": []},
                config=config,
            )

            self.assertGreater(first["artifact_count"], 8)
            self.assertEqual([], second["changed"])
            schema_doc = (root / "docs/modules/ledger.md").read_text(encoding="utf-8")
            self.assertIn("journal_entries", schema_doc)
            contract_doc = (root / "docs/contracts/ledger-contracts.md").read_text(
                encoding="utf-8"
            )
            self.assertIn("not a claim", contract_doc)

    def test_committed_manifests_hold_no_value_that_every_migration_changes(self) -> None:
        catalog = {
            "database_fingerprint": "a" * 64,
            "schemas": [
                {"name": "ledger", "fingerprint": "b" * 64, "relations": [
                    {"name": "entries", "kind": "table", "fingerprint": "c" * 64, "columns": []}
                ]}
            ],
            "object_fingerprints": [
                {"object": "schema:ledger", "fingerprint": "b" * 64},
                {"object": "table:ledger.entries", "fingerprint": "c" * 64},
            ],
        }
        migrations = {
            "files": [{"path": "001_entries.sql", "sha256": "d" * 64}],
            "findings": [{"severity": "warning"}],
            "summary": {"files": 1},
            "fingerprint": "e" * 64,
        }
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            render_snapshot(
                root, catalog=catalog, migrations=migrations, contracts={"types": []},
                dependencies={"nodes": [], "edges": []}, policy_report={"findings": []},
                config={"migration_sets": [{"id": "ledger", "schema": "ledger"}], "contract_sets": []},
            )
            written = json.loads((root / "manifest/catalog.json").read_text(encoding="utf-8"))
            schema = json.loads((root / "manifest/schemas/ledger.json").read_text(encoding="utf-8"))
            inventory = json.loads((root / "manifest/migrations.json").read_text(encoding="utf-8"))
            table = (root / "docs/schema-catalog.md").read_text(encoding="utf-8")

        self.assertEqual({"schemas", "object_fingerprints"}, set(written))
        self.assertNotIn("fingerprint", schema)
        # Per-object fingerprints and file hashes still identify every change.
        self.assertEqual("c" * 64, schema["relations"][0]["fingerprint"])
        self.assertEqual(["table:ledger.entries"], [item["object"] for item in written["object_fingerprints"]])
        self.assertEqual({"files", "findings"}, set(inventory))
        self.assertEqual("d" * 64, inventory["files"][0]["sha256"])
        self.assertIn("| [`ledger`](modules/ledger.md) | `ledger` |\n", table)
        self.assertEqual("e" * 64, migrations["fingerprint"], "the caller's report is not modified")

    def test_er_diagram_uses_primary_key_marker(self) -> None:
        diagram = render_schema_mermaid(
            {
                "name": "ledger",
                "relations": [
                    {
                        "name": "entries",
                        "columns": [{"name": "id", "data_type": "bigint"}],
                        "constraints": [{"type": "primary_key", "columns": ["id"]}],
                    }
                ],
            }
        )
        self.assertIn("bigint id PK", diagram)

    def test_er_diagram_sanitizes_postgresql_type_syntax(self) -> None:
        diagram = render_schema_mermaid(
            {
                "name": "ledger",
                "relations": [
                    {
                        "name": "entries",
                        "columns": [
                            {"name": "amount", "data_type": "numeric(20, 4)"},
                            {
                                "name": "occurred_at",
                                "data_type": "timestamp with time zone",
                            },
                        ],
                    }
                ],
            }
        )

        self.assertIn("numeric_20__4_ amount", diagram)
        self.assertIn("timestamp_with_time_zone occurred_at", diagram)


if __name__ == "__main__":
    unittest.main()
