"""Regression tests for build/scripts/docs/check-adr-index-status.py."""

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODULE_PATH = ROOT / "build" / "scripts" / "docs" / "check-adr-index-status.py"

spec = importlib.util.spec_from_file_location("check_adr_index_status", MODULE_PATH)
assert spec is not None and spec.loader is not None
module = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = module
spec.loader.exec_module(module)

INDEX_HEADER = "# ADRs\n\n| Record | Decision status |\n| --- | --- |\n"


def write_adr(directory: Path, name: str, status: str) -> None:
    (directory / name).write_text(f"# {name}\n\n**Status:** {status}\n**Date:** 2026-12-13\n", encoding="utf-8")


def write_index(directory: Path, rows: list[tuple[str, str]]) -> None:
    body = "".join(f"| [{name}]({name}) | {status} |\n" for name, status in rows)
    (directory / "README.md").write_text(INDEX_HEADER + body, encoding="utf-8")


def messages(directory: Path) -> list[str]:
    return [f"{f.record}: {f.message}" for f in module.check(directory)]


class AdrIndexStatusTests(unittest.TestCase):
    def test_repository_index_matches_records(self) -> None:
        self.assertEqual(messages(ROOT / "docs" / "adr"), [])

    def test_matching_index_passes(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            write_adr(root, "040-example.md", "Proposed; first increment implemented")
            write_index(root, [("040-example.md", "Proposed; first increment implemented")])
            self.assertEqual(messages(root), [])

    def test_unlisted_record_is_reported(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            write_adr(root, "040-example.md", "Accepted")
            write_index(root, [])
            self.assertEqual(messages(root), ["040-example.md: record is not listed in the index"])

    def test_different_decision_word_is_reported(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            write_adr(root, "040-example.md", "Proposed")
            write_index(root, [("040-example.md", "Accepted")])
            [message] = messages(root)
            self.assertIn("index says 'accepted' but the record says 'proposed'", message)

    def test_dropped_pending_qualifier_is_reported_even_if_other_pending_text_exists(self) -> None:
        # The shape of the real drift this check was written for: the index mentioned an
        # unrelated pending item, so a bare "pending" substring test would have passed.
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            write_adr(root, "040-example.md", "Accepted (amendment 2026-11-13 proposed, pending human review)")
            write_index(root, [("040-example.md", "Accepted; retirement pending backfill evidence")])
            [message] = messages(root)
            self.assertIn("'pending human review'", message)

    def test_duplicate_and_dangling_rows_are_reported(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            write_adr(root, "040-example.md", "Accepted")
            write_index(root, [("040-example.md", "Accepted"), ("040-example.md", "Accepted"), ("041-gone.md", "Proposed")])
            self.assertEqual(
                messages(root),
                [
                    "040-example.md: record is listed 2 times in the index",
                    "041-gone.md: index links a record that does not exist",
                ],
            )

    def test_record_without_status_line_is_reported(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            (root / "040-example.md").write_text("# No status\n", encoding="utf-8")
            write_index(root, [("040-example.md", "Accepted")])
            self.assertEqual(messages(root), ["040-example.md: record has no '**Status:**' line"])

    def test_cli_exit_codes(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            write_adr(root, "040-example.md", "Proposed")
            write_index(root, [("040-example.md", "Accepted")])
            self.assertEqual(module.main(["--adr-dir", str(root)]), 1)
            write_index(root, [("040-example.md", "Proposed")])
            self.assertEqual(module.main(["--adr-dir", str(root)]), 0)


if __name__ == "__main__":
    unittest.main()
