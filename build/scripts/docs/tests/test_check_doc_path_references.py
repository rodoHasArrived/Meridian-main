#!/usr/bin/env python3
"""Regression coverage for the canonical-doc repository path reference check."""

from __future__ import annotations

import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


MODULE_PATH = Path(__file__).resolve().parents[1] / "check-doc-path-references.py"
SPEC = importlib.util.spec_from_file_location("check_doc_path_references", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
check = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = check
SPEC.loader.exec_module(check)


def _write(root: Path, relative: str, text: str) -> None:
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


class CheckDocPathReferencesTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        _write(self.root, ".gitignore", "bin/\nappsettings.json\n")
        _write(self.root, "src/Meridian.Storage/Wal/WriteAheadLog.cs", "class WriteAheadLog {}\n")
        _write(
            self.root,
            "build/scripts/maintained-generation-outputs.json",
            json.dumps(
                {
                    "delivery": {
                        "ci_files": ["docs/status/TODO.md"],
                        "ci_trees": ["docs/reference/source-api"],
                    }
                }
            ),
        )

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def _findings(self, doc: str, relative: str = "docs/reference/example.md") -> list[str]:
        _write(self.root, relative, doc)
        return [finding.path for finding in check.scan(self.root)]

    def test_existing_path_passes(self) -> None:
        self.assertEqual(self._findings("See `src/Meridian.Storage/Wal/WriteAheadLog.cs`.\n"), [])

    def test_moved_file_is_reported(self) -> None:
        self.assertEqual(
            self._findings("Contracts live in `src/Meridian.Ui.Shared/Contracts/Integrations/`.\n"),
            ["src/Meridian.Ui.Shared/Contracts/Integrations"],
        )

    def test_git_ignored_and_ci_delivered_paths_pass(self) -> None:
        doc = (
            "Copy `config/appsettings.json`; build output lands in `src/Meridian.Wpf/bin`.\n"
            "CI writes `docs/status/TODO.md` and `docs/reference/source-api/Meridian.Core.md`.\n"
        )
        self.assertEqual(self._findings(doc), [])

    def test_placeholders_are_skipped(self) -> None:
        self.assertEqual(self._findings("Use `docs/adr/<number>-title.md` or `src/*/Foo.cs`.\n"), [])

    def test_out_of_scope_and_evidence_documents_are_ignored(self) -> None:
        self.assertEqual(self._findings("`src/Gone.cs`\n", "docs/engineering/plans/plan.md"), [])
        self.assertEqual(self._findings("`src/Gone.cs`\n", "docs/testing/evidence/run/notes.md"), [])

    def test_baseline_suppresses_intentional_reference_and_reports_new_ones(self) -> None:
        _write(self.root, "docs/operators/README.md", "| `docs/operations/old.md` | legacy |\n")
        check.write_baseline(self.root, check.scan(self.root))
        new, known, resolved = check.evaluate(self.root)
        self.assertEqual((new, len(known), resolved), ([], 1, set()))

        _write(self.root, "docs/operators/README.md", "| `docs/operations/old.md` | legacy |\n`src/New/Gone.cs`\n")
        new, _, _ = check.evaluate(self.root)
        self.assertEqual([finding.path for finding in new], ["src/New/Gone.cs"])
        self.assertEqual(check.main(["--root", str(self.root), "--summary"]), 1)

    def test_resolved_baseline_entries_are_reported(self) -> None:
        _write(self.root, "docs/operators/README.md", "`docs/operations/old.md`\n")
        check.write_baseline(self.root, check.scan(self.root))
        _write(self.root, "docs/operations/old.md", "# Restored\n")
        new, known, resolved = check.evaluate(self.root)
        self.assertEqual((new, known), ([], []))
        self.assertEqual(resolved, {"docs/operators/README.md::docs/operations/old.md"})


if __name__ == "__main__":
    unittest.main()
