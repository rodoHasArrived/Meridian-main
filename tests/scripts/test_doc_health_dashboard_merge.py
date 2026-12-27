#!/usr/bin/env python3
"""Merge behavior of the tracked documentation health dashboard.

The tracked dashboard used to record absolute file, orphan and line counts, file
lists and a digest of them, so any two PRs that added a Markdown file conflicted
on it after the first one merged. These tests merge real Git branches in a
scratch repository to show that:

* the tracked outputs carry the score and ratios but no absolute counts;
* independent Markdown edits merge cleanly, and the merged dashboard is current;
* two PRs that each add a Markdown file merge cleanly, and the merged dashboard
  is current;
* two PRs that move different ratios still merge cleanly.
"""

from __future__ import annotations

import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
SCRIPTS = ROOT / "build" / "scripts" / "docs"
GENERATOR = SCRIPTS / "generate-health-dashboard.py"
DASHBOARD_JSON = "docs/status/doc-health-dashboard.json"
DASHBOARD_MD = "docs/status/doc-health-dashboard.md"
DETAILS_JSON = "artifacts/doc-health-details.json"

if str(SCRIPTS) not in sys.path:
    sys.path.insert(0, str(SCRIPTS))
spec = importlib.util.spec_from_file_location("generate_health_dashboard_merge_under_test", GENERATOR)
assert spec is not None and spec.loader is not None
dashboard = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = dashboard
spec.loader.exec_module(dashboard)


class DocHealthDashboardMergeTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.repo = Path(self.temp.name)
        self.git("init", "--initial-branch=main")
        for key, value in (
            ("user.name", "Doc health merge test"),
            ("user.email", "doc-health-test@example.invalid"),
            ("core.autocrlf", "false"),
            ("commit.gpgsign", "false"),
            ("merge.conflictStyle", "merge"),
        ):
            self.git("config", key, value)
        (self.repo / ".gitignore").write_text("artifacts/\n", encoding="utf-8")
        # Like the real repository (about 230 lines per file, few TODO markers), the
        # fixtures average well over the score's 20-line size threshold and hold no
        # TODO markers. There, line edits cannot move the health score; below the
        # threshold the size term, a tracked signal, would follow line counts.
        filler = "".join(f"Line {number}.\n" for number in range(30))
        self.write("README.md", "# Repo\n\n[A](docs/a.md) [M](docs/m.md) [Z](docs/z.md)\n" + filler)
        for name in ("a", "m", "z"):
            self.write(f"docs/{name}.md", f"# {name.upper()}\n\nBody of {name}.\n" + filler)
        self.generate()
        self.commit("base")

    def git(self, *args: str, check: bool = True) -> subprocess.CompletedProcess:
        return subprocess.run(
            ["git", *args], cwd=self.repo, check=check, capture_output=True, text=True,
        )

    def write(self, path: str, content: str) -> None:
        target = self.repo / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(content, encoding="utf-8")

    def append(self, path: str, content: str) -> None:
        with (self.repo / path).open("a", encoding="utf-8") as stream:
            stream.write(content)

    def generate(self) -> None:
        environment = {key: value for key, value in os.environ.items() if key != "MERIDIAN_DOC_HEALTH_USE_GIT"}
        subprocess.run(
            [
                sys.executable, str(GENERATOR), "--root", str(self.repo),
                "--output", str(self.repo / DASHBOARD_MD),
                "--json-output", str(self.repo / DASHBOARD_JSON),
                "--details-json-output", str(self.repo / DETAILS_JSON),
            ],
            check=True, capture_output=True, text=True, env=environment,
        )

    def commit(self, message: str) -> None:
        self.git("add", "--all")
        self.git("commit", "-m", message)

    def branch(self, name: str, change) -> dict:
        """Create ``name`` from main, apply ``change``, regenerate and commit."""
        self.git("switch", "-c", name, "main")
        change()
        self.generate()
        self.commit(name)
        details = json.loads((self.repo / DETAILS_JSON).read_text(encoding="utf-8"))
        self.git("switch", "main")
        return details

    def tracked(self) -> dict:
        return json.loads((self.repo / DASHBOARD_JSON).read_text(encoding="utf-8"))

    def merge_both(self, first: str, second: str) -> subprocess.CompletedProcess:
        self.git("merge", "--no-ff", "--no-edit", first)
        return self.git("merge", "--no-ff", "--no-edit", second, check=False)

    def assert_merged_dashboard_is_current(self) -> None:
        self.generate()
        self.assertEqual("", self.git("status", "--porcelain").stdout)

    def test_tracked_outputs_keep_score_and_ratios_but_no_absolute_counts(self) -> None:
        tracked = self.tracked()
        self.assertEqual(
            ["health_score", "rating", "components", "scan_time", "root_dir"], list(tracked)
        )
        self.assertIsInstance(tracked["health_score"], int)
        self.assertEqual(0, tracked["components"]["orphans"]["orphaned_percent"])
        self.assertEqual(30, tracked["components"]["orphans"]["weight_points"])
        self.assertTrue(tracked["components"]["average_size"]["meets_size_target"])
        serialised = json.dumps(tracked)
        for absent in ("total_files", "total_lines", "orphaned_count", "no_heading_count",
                       "todo_count", "all_files", "orphaned_files", "signal_digest", "docs/a.md"):
            self.assertNotIn(absent, serialised)

        markdown = (self.repo / DASHBOARD_MD).read_text(encoding="utf-8")
        self.assertNotIn("Total documentation files", markdown)
        self.assertNotIn("more", markdown.split("## Absolute Counts")[0])
        self.assertNotIn("docs/a.md", markdown)
        self.assertIn(f"{tracked['health_score']}/100", markdown)

        details = json.loads((self.repo / DETAILS_JSON).read_text(encoding="utf-8"))
        self.assertEqual(4, details["total_files"])
        self.assertGreater(details["total_lines"], 0)
        self.assertTrue(all("line_count" in item for item in details["all_files"]))

    def test_ignored_files_do_not_change_the_dashboard(self) -> None:
        # A local schema-control run leaves generated pages in an ignored directory. They were counted,
        # so the committed percentages depended on which commands had run on that machine.
        self.append(".gitignore", "/build/schema-control/\n")
        self.commit("ignore local output")
        before = self.tracked()
        for number in range(20):
            self.write(f"build/schema-control/candidate/docs/page-{number}.md", "no heading\n")
        self.generate()
        self.assertEqual(before, self.tracked())
        self.assertEqual("", self.git("status", "--porcelain").stdout)

    def test_new_untracked_documents_count_before_they_are_committed(self) -> None:
        self.write("docs/new.md", "# New\n")
        self.assertEqual(5, dashboard.analyse(self.repo).total_files)
        (self.repo / "docs/a.md").unlink()
        self.assertEqual(4, dashboard.analyse(self.repo).total_files, "a deleted tracked file does not count")

    def test_a_directory_without_its_own_git_checkout_is_walked(self) -> None:
        nested = self.repo / "exported"
        (nested / "docs").mkdir(parents=True)
        (nested / "docs/page.md").write_text("# Page\n", encoding="utf-8")
        self.assertEqual(1, dashboard.analyse(nested).total_files)

    def test_summary_reports_absolute_counts(self) -> None:
        summary = dashboard.generate_summary(dashboard.analyse(self.repo))
        self.assertIn("4 files", summary)
        self.assertIn("0 orphaned", summary)

    def test_older_volatile_option_spelling_still_writes_details(self) -> None:
        target = self.repo / "artifacts" / "old-spelling.json"
        self.assertEqual(0, dashboard.main(["--root", str(self.repo), "--volatile-json-output", str(target)]))
        self.assertEqual(4, json.loads(target.read_text(encoding="utf-8"))["total_files"])

    def test_independent_markdown_edits_merge_cleanly_and_stay_current(self) -> None:
        base_details = json.loads((self.repo / DETAILS_JSON).read_text(encoding="utf-8"))
        first = self.branch("edit-a", lambda: self.append("docs/a.md", "\nMore about a.\n" * 20))
        second = self.branch("edit-z", lambda: self.append("docs/z.md", "\nMore about z.\n" * 7))

        self.assertNotEqual(base_details["total_lines"], first["total_lines"])
        self.assertNotEqual(base_details["total_lines"], second["total_lines"])
        for branch in ("edit-a", "edit-z"):
            self.assertEqual("", self.git("diff", "main", branch, "--", "docs/status").stdout)

        merged = self.merge_both("edit-a", "edit-z")
        self.assertEqual(0, merged.returncode, merged.stdout + merged.stderr)
        self.assert_merged_dashboard_is_current()

    def test_two_prs_that_each_add_a_markdown_file_merge_cleanly(self) -> None:
        filler = "".join(f"Line {number}.\n" for number in range(30))

        def add_b() -> None:
            self.write("docs/b-new.md", "# B new\n" + filler)
            self.append("docs/a.md", "\nSee [B new](b-new.md).\n")

        def add_y() -> None:
            self.write("docs/y-new.md", "# Y new\n" + filler)
            self.append("docs/z.md", "\nSee [Y new](y-new.md).\n")

        first = self.branch("add-b", add_b)
        second = self.branch("add-y", add_y)
        # The old tracked format recorded these totals, so both branches changed it.
        self.assertEqual(5, first["total_files"])
        self.assertEqual(5, second["total_files"])
        for branch in ("add-b", "add-y"):
            self.assertEqual("", self.git("diff", "main", branch, "--", "docs/status").stdout)

        merged = self.merge_both("add-b", "add-y")
        self.assertEqual(0, merged.returncode, merged.stdout + merged.stderr)
        self.assert_merged_dashboard_is_current()

    def test_changes_to_different_ratios_merge_cleanly_when_the_score_holds(self) -> None:
        # At repository scale (about 1,200 files) one added file moves a ratio by a
        # fraction of a point, so the score holds while a ratio occasionally
        # crosses a whole percent. Each ratio sits in its own block, so two such
        # changes to different ratios must merge without conflict.
        def payload(orphaned: int, no_heading: int) -> dict:
            metrics = dashboard.HealthMetrics(
                total_files=1200, total_lines=240000, orphaned_count=orphaned,
                no_heading_count=no_heading, todo_count=290, average_lines=200.0,
                health_score=84, scan_time="1970-01-01T00:00:00+00:00", root_dir=".",
            )
            return metrics.to_tracked_dict()

        base, ours, theirs = payload(347, 239), payload(356, 239), payload(347, 250)
        self.assertNotEqual(base["components"]["orphans"], ours["components"]["orphans"])
        self.assertNotEqual(base["components"]["headings"], theirs["components"]["headings"])

        renderers = {
            "json": lambda value: json.dumps(value, indent=2) + "\n",
            "md": dashboard.generate_markdown_from_json_payload,
        }
        for name, render in renderers.items():
            with self.subTest(output=name):
                paths = []
                for label, value in (("ours", ours), ("base", base), ("theirs", theirs)):
                    path = self.repo / f"merge-{label}.{name}"
                    path.write_text(render(value), encoding="utf-8")
                    paths.append(str(path))
                merged = self.git("merge-file", "-p", *paths, check=False)
                self.assertEqual(0, merged.returncode, merged.stdout)
                expected = payload(356, 250)
                self.assertEqual(render(expected), merged.stdout)


if __name__ == "__main__":
    unittest.main()
