"""buildctl worktrees: read-only inventory of linked worktrees and safe creation of a new one."""
from __future__ import annotations

import argparse
import importlib.util
import io
import json
import os
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "build/python/cli"))
SPEC = importlib.util.spec_from_file_location("worktrees", REPO / "build/python/cli/worktrees.py")
worktrees = importlib.util.module_from_spec(SPEC)
sys.modules["worktrees"] = worktrees
SPEC.loader.exec_module(worktrees)


def git(root: Path, *arguments: str) -> str:
    return subprocess.run(["git", "-C", str(root), *arguments], check=True, capture_output=True, text=True).stdout


def write(path: Path, text: str = "x") -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    return path


def invoke(root: Path, *argv: str) -> tuple[int, str, str]:
    parser = argparse.ArgumentParser()
    worktrees.add_parser(parser.add_subparsers(dest="command"))
    parsed = parser.parse_args(["worktrees", *argv])
    out, err = io.StringIO(), io.StringIO()
    with redirect_stdout(out), redirect_stderr(err):
        code = worktrees.cmd_worktrees(parsed, root)
    return code, out.getvalue(), err.getvalue()


class PureParsingTests(unittest.TestCase):
    def test_porcelain_records(self) -> None:
        text = ("worktree /r\0HEAD aaa\0branch refs/heads/main\0\0"
                "worktree /r.worktrees/t\0HEAD bbb\0detached\0locked moving disks\0\0"
                "worktree /gone\0HEAD ccc\0branch refs/heads/claude/x\0prunable gitdir file points to non-existent location\0\0")
        parsed = worktrees.parse_porcelain(text)
        self.assertEqual([w.path for w in parsed], ["/r", "/r.worktrees/t", "/gone"])
        self.assertTrue(parsed[0].main and not parsed[1].main)
        self.assertEqual(parsed[0].branch, "main")
        self.assertTrue(parsed[1].detached)
        self.assertEqual(parsed[1].locked, "moving disks")
        self.assertTrue(parsed[2].prunable)

    def test_status_counts_including_renames_and_conflicts(self) -> None:
        text = "M  a.cs\0 M b.cs\0MM c.cs\0?? d.md\0R  new.cs\0old.cs\0UU e.cs\0AA f.cs\0"
        self.assertEqual(worktrees.count_status(text), (3, 2, 1, 2))


class RepositoryFixture(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        base = Path(self._temp.name)
        self.origin = base / "origin.git"
        git(base, "init", "-q", "--bare", "-b", "main", str(self.origin))
        self.root = base / "Meridian-main"
        git(base, "clone", "-q", str(self.origin), str(self.root))
        git(self.root, "config", "user.email", "fixture@example.invalid")
        git(self.root, "config", "user.name", "Fixture")
        git(self.root, "checkout", "-q", "-b", "main")
        write(self.root / "src/Meridian.Ledger/Posting.cs", "class Posting {}")
        git(self.root, "add", "-A")
        git(self.root, "commit", "-qm", "base")
        git(self.root, "push", "-q", "origin", "main")
        git(self.root, "config", "core.hooksPath", ".githooks")

    def tearDown(self) -> None:
        self._temp.cleanup()

    def inventory(self) -> dict:
        code, out, err = invoke(self.root, "--json")
        self.assertEqual(code, 0, err)
        return {Path(w["path"]).name: w for w in json.loads(out)["worktrees"]}


class AddTests(RepositoryFixture):
    def test_add_creates_branch_beside_checkout_and_leaves_current_checkout_alone(self) -> None:
        write(self.root / "src/Meridian.Ledger/Posting.cs", "class Posting { /* user edit */ }")
        write(self.root / "scratch.md", "untracked user notes")
        status_before = git(self.root, "status", "--porcelain")
        branch_before = git(self.root, "branch", "--show-current")
        code, out, err = invoke(self.root, "add", "ledger-fix", "--json")
        self.assertEqual(code, 0, err)
        result = json.loads(out)
        expected = self.root.parent / "Meridian-main.worktrees" / "ledger-fix"
        self.assertEqual(Path(result["path"]), expected)
        self.assertEqual(result["branch"], "claude/ledger-fix")
        self.assertEqual(result["hooksPath"], ".githooks")
        self.assertTrue(55400 <= result["devDbPort"] <= 55999)
        self.assertEqual(git(expected, "branch", "--show-current").strip(), "claude/ledger-fix")
        self.assertEqual(status_before, git(self.root, "status", "--porcelain"))
        self.assertEqual(branch_before, git(self.root, "branch", "--show-current"))
        unset = subprocess.run(["git", "-C", str(expected), "config", "--get", "branch.claude/ledger-fix.remote"],
                               capture_output=True, text=True)
        self.assertEqual(unset.returncode, 1, "--no-track: the new branch must not track origin/main")

    def test_rerunning_add_reports_the_existing_worktree(self) -> None:
        invoke(self.root, "add", "same-task", "--prefix", "codex")
        code, out, _ = invoke(self.root, "add", "same-task", "--prefix", "codex")
        self.assertEqual(code, 0)
        self.assertIn("nothing changed", out)

    def test_add_refuses_existing_branch_non_empty_path_bad_topic_and_protected_names(self) -> None:
        git(self.root, "branch", "claude/taken")
        code, _, err = invoke(self.root, "add", "taken")
        self.assertEqual(code, worktrees.EXIT_REFUSED)
        self.assertIn("already exists locally", err)

        occupied = self.root.parent / "occupied"
        write(occupied / "user-file.txt", "mine")
        code, _, err = invoke(self.root, "add", "fresh", "--path", str(occupied))
        self.assertEqual(code, worktrees.EXIT_REFUSED)
        self.assertEqual((occupied / "user-file.txt").read_text(encoding="utf-8"), "mine")

        for bad in ("Upper", "../escape", "-flag-like"):
            code, _, _ = invoke(self.root, "add", "--", bad) if bad.startswith("-") else invoke(self.root, "add", bad)
            self.assertEqual(code, worktrees.EXIT_REFUSED, bad)

        code, _, err = invoke(self.root, "add", "anything", "--branch", "main")
        self.assertEqual(code, worktrees.EXIT_REFUSED)
        self.assertIn("protected", err)
        self.assertEqual(git(self.root, "worktree", "list").count("\n"), 1)

    def test_unknown_base_is_refused(self) -> None:
        code, _, err = invoke(self.root, "add", "x", "--base", "origin/does-not-exist")
        self.assertEqual(code, worktrees.EXIT_REFUSED)
        self.assertIn("--base", err)


class InventoryTests(RepositoryFixture):
    def test_merged_clean_worktree_is_removable_and_dirty_one_needs_review(self) -> None:
        invoke(self.root, "add", "merged")
        invoke(self.root, "add", "in-progress")
        dirty = self.root.parent / "Meridian-main.worktrees" / "in-progress"
        write(dirty / "src/Meridian.Ledger/Posting.cs", "class Posting { int x; }")
        write(dirty / "new.cs", "class New {}")
        report = self.inventory()
        self.assertEqual(report["Meridian-main"]["verdict"], "keep")
        self.assertEqual(report["merged"]["verdict"], "removable")
        self.assertEqual(report["in-progress"]["verdict"], "review")
        self.assertEqual((report["in-progress"]["unstaged"], report["in-progress"]["untracked"]), (1, 1))
        code, out, _ = invoke(self.root)
        self.assertEqual(code, 0)
        self.assertIn("git worktree remove", out)
        self.assertIn("nothing was changed", out)

    def test_unmerged_commits_and_gone_upstream_keep_review(self) -> None:
        invoke(self.root, "add", "feature")
        tree = self.root.parent / "Meridian-main.worktrees" / "feature"
        write(tree / "src/Meridian.Ledger/Fee.cs", "class Fee {}")
        git(tree, "add", "-A")
        git(tree, "commit", "-qm", "work")
        git(tree, "push", "-q", "-u", "origin", "claude/feature")
        git(self.root, "push", "-q", "origin", "--delete", "claude/feature")
        git(self.root, "fetch", "-q", "--prune", "origin")
        entry = self.inventory()["feature"]
        self.assertEqual(entry["verdict"], "review")
        self.assertEqual(entry["ahead"], 1)
        self.assertFalse(entry["contained_in_base"])
        self.assertTrue(entry["upstream_gone"])

    def test_running_validation_and_dev_db_mark_worktree_in_use(self) -> None:
        invoke(self.root, "add", "busy")
        tree = self.root.parent / "Meridian-main.worktrees" / "busy"
        write(tree / ".ai/locks/validation.lock", json.dumps({"pid": os.getpid(), "runId": "r"}))
        write(tree / "artifacts/dev-db/default/meridian-dev-db.json", json.dumps({"schema": "meridian-dev-db/v1", "port": 55555}))
        write(tree / "artifacts/dev-db/default/data/postmaster.pid", f"{os.getpid()}\n")
        # A directory without the ownership marker is not reported as a dev-db instance.
        write(tree / "artifacts/dev-db/stranger/data/postmaster.pid", f"{os.getpid()}\n")
        entry = self.inventory()["busy"]
        self.assertEqual(entry["verdict"], "keep")
        self.assertEqual(entry["validation_lock"]["state"], "held")
        self.assertEqual(entry["dev_db"], [{"name": "default", "port": 55555, "running": True}])

    def test_stopped_dev_db_data_blocks_removable(self) -> None:
        invoke(self.root, "add", "parked")
        tree = self.root.parent / "Meridian-main.worktrees" / "parked"
        write(tree / "artifacts/dev-db/default/meridian-dev-db.json", json.dumps({"schema": "meridian-dev-db/v1", "port": 55500}))
        entry = self.inventory()["parked"]
        self.assertEqual(entry["verdict"], "review")
        self.assertIn("dev-db data kept for: default", "; ".join(entry["reasons"]))

    def test_missing_directory_is_reported_stale_without_pruning(self) -> None:
        invoke(self.root, "add", "deleted")
        import shutil
        shutil.rmtree(self.root.parent / "Meridian-main.worktrees" / "deleted")
        entry = self.inventory()["deleted"]
        self.assertEqual(entry["verdict"], "stale")
        self.assertIn("deleted", git(self.root, "worktree", "list"))

    def test_listing_does_not_rewrite_another_worktrees_index(self) -> None:
        invoke(self.root, "add", "quiet")
        tree = self.root.parent / "Meridian-main.worktrees" / "quiet"
        index = Path(git(tree, "rev-parse", "--path-format=absolute", "--git-path", "index").strip())
        write(tree / "src/Meridian.Ledger/Posting.cs", "class Posting {}")  # same content, new mtime
        before = index.stat().st_mtime_ns
        self.inventory()
        self.assertEqual(before, index.stat().st_mtime_ns)

    def test_sizes_report_reclaimable_output(self) -> None:
        invoke(self.root, "add", "built")
        tree = self.root.parent / "Meridian-main.worktrees" / "built"
        write(tree / "src/Meridian.Ledger/bin/Debug/x.dll", "d" * 4096)
        code, out, _ = invoke(self.root, "--sizes", "--json")
        self.assertEqual(code, 0)
        sized = {Path(w["path"]).name: w["reclaimable_bytes"] for w in json.loads(out)["worktrees"]}
        self.assertGreaterEqual(sized["built"], 4096)


if __name__ == "__main__":
    unittest.main()
