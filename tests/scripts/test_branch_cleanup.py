from __future__ import annotations

import datetime as dt
import importlib.util
import sys
import unittest
from pathlib import Path


SCRIPT_PATH = Path(__file__).resolve().parents[2] / "build" / "scripts" / "ci" / "branch-cleanup.py"
SPEC = importlib.util.spec_from_file_location("branch_cleanup", SCRIPT_PATH)
assert SPEC and SPEC.loader
cleanup = importlib.util.module_from_spec(SPEC)
sys.modules["branch_cleanup"] = cleanup
SPEC.loader.exec_module(cleanup)

NOW = dt.datetime(2026, 11, 30, tzinfo=dt.timezone.utc)


def pull(number: int, ref: str, sha: str, merged: bool, days_ago: int) -> "cleanup.ClosedPull":
    return cleanup.ClosedPull(number, ref, sha, merged, NOW - dt.timedelta(days=days_ago))


def select(heads, closed=(), open_refs=(), ancestors=(), approved=None, **kwargs):
    found = cleanup.select_candidates(
        heads=heads,
        closed_pulls=list(closed),
        open_pull_refs=set(open_refs),
        ancestors_of_default=set(ancestors),
        approved=approved or {},
        now=NOW,
        **kwargs,
    )
    return {candidate.branch: candidate.reason for candidate in found}


class BranchCleanupSelectionTests(unittest.TestCase):
    def test_squash_merged_branch_is_selected_without_ancestry(self):
        found = select({"claude/done": "a1"}, closed=[pull(10, "claude/done", "a1", True, 0)])
        self.assertEqual(found, {"claude/done": "merged"})

    def test_branch_pushed_after_its_pull_request_closed_is_kept(self):
        found = select({"claude/moved": "b2"}, closed=[pull(11, "claude/moved", "a1", True, 30)])
        self.assertEqual(found, {})

    def test_closed_unmerged_branch_waits_for_the_grace_period(self):
        heads = {"codex/recent": "a1", "codex/old": "b2"}
        closed = [pull(12, "codex/recent", "a1", False, 13), pull(13, "codex/old", "b2", False, 14)]
        self.assertEqual(select(heads, closed=closed), {"codex/old": "closed-unmerged"})

    def test_latest_pull_request_decides_when_a_branch_name_was_reused(self):
        closed = [pull(14, "codex/reused", "a1", True, 40), pull(15, "codex/reused", "a1", False, 2)]
        self.assertEqual(select({"codex/reused": "a1"}, closed=closed), {})

    def test_open_pull_request_head_or_base_is_kept(self):
        heads = {"claude/stack-base": "a1", "claude/reopened": "b2"}
        closed = [pull(16, "claude/stack-base", "a1", True, 5), pull(17, "claude/reopened", "b2", True, 5)]
        found = select(heads, closed=closed, open_refs={"claude/stack-base", "claude/reopened"},
                       ancestors={"claude/stack-base"}, approved={"claude/reopened": "b2"})
        self.assertEqual(found, {})

    def test_protected_names_are_never_selected(self):
        heads = {"main": "a1", "claude/scheduled-task-ledger": "b2", "automation/web-screenshot-capture": "c3"}
        closed = [pull(18, "automation/web-screenshot-capture", "c3", True, 90)]
        found = select(heads, closed=closed, ancestors=set(heads), approved=dict(heads))
        self.assertEqual(found, {})

    def test_extra_keep_pattern_protects_the_dispatching_ref(self):
        found = select({"claude/tooling": "a1"}, ancestors={"claude/tooling"},
                       keep_patterns=(*cleanup.DEFAULT_KEEP_PATTERNS, "claude/tooling"))
        self.assertEqual(found, {})

    def test_branch_without_pull_request_needs_ancestry_or_approval(self):
        heads = {"wip/unknown": "a1", "wip/contained": "b2", "wip/approved": "c3", "wip/approved-then-pushed": "d4"}
        found = select(heads, ancestors={"wip/contained"},
                       approved={"wip/approved": "c3", "wip/approved-then-pushed": "old"})
        self.assertEqual(found, {"wip/contained": "contained-in-default", "wip/approved": "approved"})

    def test_merged_branches_are_ordered_before_the_rest(self):
        heads = {"a/approved": "1", "b/contained": "2", "c/closed": "3", "d/merged-new": "4", "e/merged-old": "5"}
        closed = [pull(1, "c/closed", "3", False, 60), pull(2, "d/merged-new", "4", True, 1),
                  pull(3, "e/merged-old", "5", True, 9)]
        found = cleanup.select_candidates(heads, closed, set(), {"b/contained"}, {"a/approved": "1"}, NOW)
        self.assertEqual([c.branch for c in found],
                         ["e/merged-old", "d/merged-new", "c/closed", "b/contained", "a/approved"])


class RefPathTests(unittest.TestCase):
    def test_escapes_characters_that_would_truncate_the_request_path(self):
        path = cleanup.ref_api_path("repos/o/r", "codex/fix-review-issues-for-pr-#2467")
        self.assertEqual(path, "repos/o/r/git/refs/heads/codex/fix-review-issues-for-pr-%232467")


class ApprovedListParsingTests(unittest.TestCase):
    def test_ignores_comments_blank_lines_and_rows_without_a_commit(self):
        text = "# branch\tsha\treason\n\nwip/a\tabc123\tsuperseded by #9\nwip/no-sha\nwip/b\tdef456\n"
        self.assertEqual(cleanup.parse_approved(text), {"wip/a": "abc123", "wip/b": "def456"})


if __name__ == "__main__":
    unittest.main()
