"""Exercise the public advisory command and the checked-in register readers use."""

import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[1] / "check-plan-checklists.py"
DOCS = SCRIPT.parents[3] / "docs"


class PlanChecklistTests(unittest.TestCase):
    def advisory(self, root):
        result = subprocess.run(
            [sys.executable, str(SCRIPT), "--root", str(root)],
            capture_output=True, text=True, check=True,
        )
        return result.stdout

    def test_missing_inputs_do_not_report_clean(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertIn("no blueprints found", self.advisory(tmp))

    def test_blueprint_discovery_and_section_boundaries(self):
        with tempfile.TemporaryDirectory() as tmp:
            designs = Path(tmp) / "docs/engineering/blueprints"
            (designs / "accounting").mkdir(parents=True)
            (designs.parent / "plans").mkdir()
            for name, body in {
                "README.md": "# Index",
                "../plans/record.md": "# Historical evidence",
                "example.md": "```md\n## Checklist\n- [ ] Example\n```",
                "accounting/fees.md": "## 1. Implementation checklist\n1. Check accruals",
                "marks.md": "## Checklist\n### Phase one\n- [X] Reject stale marks",
                "risk.md": "## Checklist\n- [ ] Prove rejection",
                "accounting/empty.md": "## Checklist\n## Other\n- [ ] Separate task",
                "missing.md": "See checklist below\n- [ ] No heading",
            }.items():
                (designs / name).write_text(body, encoding="utf-8")
            output = self.advisory(tmp)
            self.assertIn("accounting/empty.md", output)
            self.assertIn("missing.md", output)
            self.assertIn("example.md", output)
            self.assertEqual(3, output.count("WARNING:"), output)


class PlanningNavigationTests(unittest.TestCase):
    def test_each_document_has_one_primary_row_in_its_owning_index(self):
        for index, folders in [
            ("engineering/blueprints/README.md", ["engineering/plans", "engineering/blueprints"]),
            ("product/plans/README.md", ["product/plans"]),
            ("product/review-history.md", ["product/reviews/financial-connectivity"]),
        ]:
            with self.subTest(index=index):
                path = DOCS / index
                text = path.read_text(encoding="utf-8")
                expected = [
                    file for folder in folders for file in (DOCS / folder).rglob("*.md")
                    if file.name != "README.md"
                ]
                # Only first-column links count. A mention in another row is not an entry.
                links = re.findall(r"^\|\s*\[[^\]]+\]\(([^)#]+\.md)\)", text, re.MULTILINE)
                rows = [(path.parent / link).resolve() for link in links if "://" not in link]
                roots = [DOCS / folder for folder in folders]
                indexed = [row for row in rows if any(root in row.parents for root in roots)]
                self.assertCountEqual(expected, indexed)
                # A blank line splits a Markdown table and leaves the remaining rows as prose.
                self.assertNotRegex(text, r"(?m)^\|.*\|\n\n\| \[")
