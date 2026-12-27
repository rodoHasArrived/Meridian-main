"""Structural regressions for brainstorm triage; these do not evaluate idea quality."""

from __future__ import annotations

import importlib.util
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CHECKER = ROOT / ".codex/skills/meridian-brainstorm/scripts/brainstorm_output_check.py"
SPEC = importlib.util.spec_from_file_location("meridian_brainstorm_output", CHECKER)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class BrainstormOutputTests(unittest.TestCase):
    def setUp(self) -> None:
        self.valid = MODULE.SAMPLES["receipt-table"]

    def test_populated_triage_passes_with_explicit_evidence_scope(self) -> None:
        result = MODULE.validate(self.valid)
        self.assertEqual("pass", result["status"])
        self.assertEqual("output-shape-only", result["evidence_scope"])
        self.assertEqual(1, result["summary"]["idea_row_count"])

    def test_narrative_before_triage_is_rejected(self) -> None:
        result = MODULE.validate(MODULE.SAMPLES["narrative-before-triage"])
        self.assertEqual("fail", result["status"])
        self.assertIn("Ideas at a Glance must immediately follow the receipt", result["failures"])

    def test_header_without_rows_is_rejected(self) -> None:
        result = MODULE.validate(MODULE.SAMPLES["header-with-no-data"])
        self.assertEqual("fail", result["status"])
        self.assertEqual(0, result["summary"]["idea_row_count"])

    def test_separator_without_an_idea_is_rejected(self) -> None:
        self.assertEqual("fail", MODULE.validate(MODULE.SAMPLES["empty-triage"])["status"])

    def test_invalid_separator_is_rejected(self) -> None:
        text = self.valid.replace("| --- | --- | --- | --- | --- | --- |", "| a | b | c | d | e | f |")
        self.assertEqual("fail", MODULE.validate(text)["status"])

    def test_malformed_data_row_is_rejected(self) -> None:
        for replacement in ["| 1 | Example | M | OPS | High |", "| 1 | Example | M | OPS | High | |"]:
            with self.subTest(replacement=replacement):
                text = self.valid.replace(
                    "| 1 | Exception close cockpit | M | Financial operations | High | Shared explorers |",
                    replacement,
                )
                self.assertEqual("fail", MODULE.validate(text)["status"])

    def test_fenced_template_is_not_an_answer(self) -> None:
        for fence in ["```", "~~~~"]:
            with self.subTest(fence=fence):
                self.assertEqual("fail", MODULE.validate(f"{fence}markdown\n{self.valid}{fence}\n")["status"])

    def test_receipt_then_fenced_table_is_rejected(self) -> None:
        receipt, remainder = self.valid.split("## Ideas at a Glance", 1)
        self.assertEqual("fail", MODULE.validate(receipt + "```\n## Ideas at a Glance" + remainder + "```\n")["status"])

    def test_fenced_content_before_receipt_is_not_hidden(self) -> None:
        for fence in ["```", "~~~~"]:
            with self.subTest(fence=fence):
                text = f"{fence}text\nDetailed narrative before receipt\n{fence}\n" + self.valid
                result = MODULE.validate(text)
                self.assertEqual("fail", result["status"])
                self.assertIn("receipt is not the first substantive output", result["failures"])

    def test_fenced_content_between_receipt_and_heading_is_not_hidden(self) -> None:
        text = self.valid.replace(
            "## Ideas at a Glance",
            "```text\nDetailed narrative before triage\n```\n\n## Ideas at a Glance",
        )
        result = MODULE.validate(text)
        self.assertEqual("fail", result["status"])
        self.assertIn("Ideas at a Glance must immediately follow the receipt", result["failures"])

    def test_fenced_content_between_heading_and_table_is_not_hidden(self) -> None:
        text = self.valid.replace(
            "## Ideas at a Glance\n",
            "## Ideas at a Glance\n```text\nDetailed narrative before table\n```\n",
        )
        result = MODULE.validate(text)
        self.assertEqual("fail", result["status"])
        self.assertIn("triage table must immediately follow Ideas at a Glance", result["failures"])

    def test_fence_with_trailing_info_does_not_close_example(self) -> None:
        for opener, false_closer in [
            ("```markdown", "```still-in-the-example"),
            ("~~~~markdown", "~~~~ still-in-the-example"),
        ]:
            with self.subTest(false_closer=false_closer):
                result = MODULE.validate(f"{opener}\n{false_closer}\n" + self.valid)
                self.assertEqual("fail", result["status"])
                self.assertEqual(0, result["summary"]["receipt_count"])
                self.assertEqual(0, result["summary"]["table_count"])

    def test_valid_fenced_examples_after_opening_are_allowed(self) -> None:
        example = "```markdown\n" + self.valid + "```` \t\n"
        text = self.valid.replace("## Idea 1\n", example + "\n## Idea 1\n")
        result = MODULE.validate(text)
        self.assertEqual("pass", result["status"])
        self.assertEqual(1, result["summary"]["receipt_count"])
        self.assertEqual(1, result["summary"]["table_count"])

    def test_duplicate_receipts_are_rejected(self) -> None:
        self.assertEqual("fail", MODULE.validate(self.valid + self.valid)["status"])

    def test_spacing_and_alignment_do_not_change_the_contract(self) -> None:
        text = self.valid.replace(MODULE.TABLE_HEADER, "|#|Idea|Effort|Audience|Impact|Depends On|")
        text = text.replace("| --- | --- | --- | --- | --- | --- |", "|:---|---:|:---:|---|---|---|")
        self.assertEqual("pass", MODULE.validate(text)["status"])

    def test_table_before_heading_is_rejected(self) -> None:
        text = self.valid.replace("## Ideas at a Glance\n", "") + "\n## Ideas at a Glance\n"
        self.assertEqual("fail", MODULE.validate(text)["status"])

    def test_narrative_between_heading_and_table_is_rejected(self) -> None:
        text = self.valid.replace("## Ideas at a Glance\n", "## Ideas at a Glance\nA detailed explanation first.\n")
        self.assertEqual("fail", MODULE.validate(text)["status"])


if __name__ == "__main__":
    unittest.main()
