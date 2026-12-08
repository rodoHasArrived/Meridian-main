import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "build" / "scripts" / "docs" / "render-roadmap-docs.py"


def load_renderer():
    spec = importlib.util.spec_from_file_location("render_roadmap_docs_readme", SCRIPT)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.path.insert(0, str(SCRIPT.parent))
    spec.loader.exec_module(module)
    return module


renderer = load_renderer()


class ReadmeRoadmapSnapshotTests(unittest.TestCase):
    def test_block_counts_follow_registry(self):
        program = {"program": {"snapshot_date": "2026-01-02"}}
        roadmap = {
            "items": [
                {"id": "W1-A-001", "wave": "W1", "status": "done"},
                {"id": "W1-B-001", "wave": "W1", "status": "planned"},
                {"id": "W10-C-001", "wave": "W10", "status": "in_progress"},
                {"id": "W2-D-001", "wave": "W2", "status": "accepted"},
            ]
        }
        block = renderer.render_readme_snapshot(program, roadmap)
        self.assertTrue(block.startswith(renderer.README_SNAPSHOT_START))
        self.assertTrue(block.endswith(renderer.README_SNAPSHOT_END))
        self.assertIn("Registry snapshot 2026-01-02: 4 roadmap items.", block)
        self.assertIn('"Done" : 1', block)
        self.assertIn('"In progress" : 1', block)
        self.assertNotIn("Ready for acceptance", block)
        # Waves sort numerically, so W10 follows W2.
        self.assertLess(block.index("| W2 |"), block.index("| W10 |"))
        self.assertIn("| W1 | 2 | 1 | 0 | 1 |", block)

    def test_update_rewrites_only_marked_region(self):
        program = {"program": {"snapshot_date": "2026-01-02"}}
        roadmap = {"items": [{"id": "W1-A-001", "wave": "W1", "status": "done"}]}
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            root = Path(temp)
            readme = root / "README.md"
            readme.write_text(
                f"intro\n\n{renderer.README_SNAPSHOT_START}\nstale 75 items\n{renderer.README_SNAPSHOT_END}\n\noutro\n",
                encoding="utf-8",
            )
            self.assertTrue(renderer.update_readme_snapshot(root, program, roadmap))
            text = readme.read_text(encoding="utf-8")
            self.assertNotIn("stale 75 items", text)
            self.assertTrue(text.startswith("intro\n\n"))
            self.assertTrue(text.endswith("\n\noutro\n"))
            self.assertFalse(renderer.update_readme_snapshot(root, program, roadmap))

    def test_missing_markers_leave_readme_untouched(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            readme = Path(temp) / "README.md"
            readme.write_text("no markers\n", encoding="utf-8")
            self.assertFalse(renderer.update_readme_snapshot(Path(temp), {}, {"items": []}))
            self.assertEqual("no markers\n", readme.read_text(encoding="utf-8"))

    def test_checked_in_readme_matches_registry(self):
        program, roadmap, _ = renderer.load_roadmap(ROOT)
        expected = renderer.render_readme_snapshot(program, roadmap)
        self.assertIn(expected, (ROOT / "README.md").read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
