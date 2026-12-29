import importlib.util
import sys
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "build" / "scripts" / "docs" / "render-roadmap-docs.py"


def load_renderer():
    spec = importlib.util.spec_from_file_location("render_roadmap_docs_charter", SCRIPT)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.path.insert(0, str(SCRIPT.parent))
    spec.loader.exec_module(module)
    return module


renderer = load_renderer()

DECISIONS = {
    "decisions": [
        {
            "id": "DEC-DEPTH-SLATE-001",
            "summary": "The adopted rank is W10-B-001, W10-A-001, then W10-C-001. Other text W10-Z-001.",
            "related_roadmap_items": ["W10-A-001"],
        },
        {"id": "DEC-OTHER-001", "summary": "x", "related_roadmap_items": ["W12-X-001"]},
    ]
}


class CharterOpenRowsTests(unittest.TestCase):
    def render(self, items):
        return renderer.render_charter_open_rows({"items": items}, DECISIONS)

    def test_excludes_done_rows_and_wraps_in_markers(self):
        block = self.render([
            {"id": "W1-A-001", "wave": "W1", "status": "done", "title": "Done row"},
            {"id": "W1-B-001", "wave": "W1", "status": "planned", "title": "Open row"},
        ])
        self.assertTrue(block.startswith(renderer.CHARTER_STATUS_START))
        self.assertTrue(block.endswith(renderer.CHARTER_STATUS_END))
        self.assertNotIn("W1-A-001", block)
        self.assertIn("| W1 · unranked | `W1-B-001` | `planned` | — | Open row |", block)

    def test_ranks_come_from_slate_decision_and_w9_suffix(self):
        block = self.render([
            {"id": "W10-Z-001", "wave": "W10", "status": "planned", "title": "z"},
            {"id": "W10-A-001", "wave": "W10", "status": "planned", "title": "a"},
            {"id": "W10-B-001", "wave": "W10", "status": "planned", "title": "b"},
            {"id": "W9-T-003", "wave": "W9", "status": "accepted", "title": "t"},
            {"id": "W9-R-012", "wave": "W9", "status": "planned", "title": "r"},
        ])
        lines = [line for line in block.splitlines() if line.startswith("| W")]
        self.assertEqual(
            [line.split("`")[1] for line in lines],
            ["W9-T-003", "W9-R-012", "W10-B-001", "W10-A-001", "W10-Z-001"],
        )
        self.assertIn("| W9 · 3 |", block)
        self.assertIn("| W9 · unranked | `W9-R-012`", block)
        self.assertIn("| W10 · 2 | `W10-A-001`", block)
        self.assertIn("| W10 · unranked | `W10-Z-001`", block)

    def test_decisions_merge_row_ids_and_related_items(self):
        block = self.render([
            {"id": "W12-X-001", "wave": "W12", "status": "in_progress", "title": "x", "decision_ids": ["DEC-ROW-001"]},
        ])
        self.assertIn("`DEC-ROW-001`, `DEC-OTHER-001`", block)

    def test_charter_block_is_current(self):
        charter = (ROOT / renderer.CHARTER_PATH).read_text(encoding="utf-8")
        import yaml

        roadmap = yaml.safe_load((ROOT / "docs/roadmap/data/roadmap-items.yml").read_text(encoding="utf-8"))
        decisions = yaml.safe_load((ROOT / "docs/roadmap/data/decision-log.yml").read_text(encoding="utf-8"))
        self.assertIn(renderer.render_charter_open_rows(roadmap, decisions), charter)


if __name__ == "__main__":
    unittest.main()
