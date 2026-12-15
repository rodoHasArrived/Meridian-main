from __future__ import annotations

import importlib.util
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock


SCRIPT_PATH = Path(__file__).resolve().parents[2] / "build" / "scripts" / "ci" / "ledger-write.py"
SPEC = importlib.util.spec_from_file_location("ledger_write", SCRIPT_PATH)
assert SPEC and SPEC.loader
lw = importlib.util.module_from_spec(SPEC)
sys.modules["ledger_write"] = lw
SPEC.loader.exec_module(lw)

BASE = "a" * 40


def git(cwd: Path, *args: str) -> str:
    env = {**os.environ, "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@example.invalid",
           "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@example.invalid"}
    return subprocess.run(["git", *args], cwd=cwd, env=env, check=True, capture_output=True, text=True).stdout.strip()


class PayloadTests(unittest.TestCase):
    def test_round_trip(self) -> None:
        request = lw.Request(BASE, "ledger: x\n", (lw.FileChange("ledger/x.md", "b" * 40, "é row\n"),))
        self.assertEqual(lw.decode_request(lw.encode_request(request)), request)

    def test_rejects_paths_outside_ledger(self) -> None:
        for path in ("src/a.cs", "ledger/../src/a.cs", "ledger/.git/config", "ledger", "/ledger/x.md", "ledger//x"):
            with self.subTest(path=path), self.assertRaises(lw.LedgerWriteError):
                lw.validate_path(path)
        self.assertEqual(lw.validate_path("ledger/sub/branch-delete-approved.tsv"), "ledger/sub/branch-delete-approved.tsv")

    def test_rejects_bad_requests(self) -> None:
        good = lw.FileChange("ledger/x.md", None, "x\n")
        cases = {
            "garbage": "not-base64!",
            "no files": lw.encode_request(lw.Request(BASE, "m", ())),
            "bad base": lw.encode_request(lw.Request("zz", "m", (good,))),
            "empty message": lw.encode_request(lw.Request(BASE, "  ", (good,))),
            "duplicate": lw.encode_request(lw.Request(BASE, "m", (good, good))),
            "delete unread": lw.encode_request(lw.Request(BASE, "m", (lw.FileChange("ledger/x.md", None, None),))),
            "binary": lw.encode_request(lw.Request(BASE, "m", (lw.FileChange("ledger/x.md", None, "a\0b"),))),
        }
        for name, payload in cases.items():
            with self.subTest(name), self.assertRaises(lw.LedgerWriteError):
                lw.decode_request(payload)


class ResolveTests(unittest.TestCase):
    def resolve(self, change, current_blob, current="", base=""):
        return lw.resolve_change(change, current_blob, lambda: current, lambda: base)

    def test_unchanged_base_takes_request(self) -> None:
        self.assertEqual(self.resolve(lw.FileChange("ledger/x.md", "b" * 40, "new\n"), "b" * 40), "new\n")
        self.assertIsNone(self.resolve(lw.FileChange("ledger/x.md", "b" * 40, None), "b" * 40))
        self.assertEqual(self.resolve(lw.FileChange("ledger/x.md", None, "new\n"), None), "new\n")

    def test_concurrent_append_merges(self) -> None:
        base = "# t\n\n| a |\n\n## Run log\n\n- one\n"
        current = base.replace("| a |\n", "| a |\n| b |\n")
        new = base + "- two\n"
        merged = self.resolve(lw.FileChange("ledger/x.md", "b" * 40, new), "c" * 40, current, base)
        self.assertIn("| b |", merged)
        self.assertTrue(merged.endswith("- one\n- two\n"))

    def test_overlapping_edit_fails(self) -> None:
        base = "- one\n"
        with self.assertRaises(lw.LedgerWriteError):
            self.resolve(lw.FileChange("ledger/x.md", "b" * 40, "- one\n- mine\n"), "c" * 40, "- one\n- theirs\n", base)

    def test_add_and_delete_races_fail(self) -> None:
        with self.assertRaises(lw.LedgerWriteError):
            self.resolve(lw.FileChange("ledger/x.md", None, "x\n"), "c" * 40)
        with self.assertRaises(lw.LedgerWriteError):
            self.resolve(lw.FileChange("ledger/x.md", "b" * 40, "x\n"), None)
        with self.assertRaises(lw.LedgerWriteError):
            self.resolve(lw.FileChange("ledger/x.md", "b" * 40, None), "c" * 40)


class CollectTests(unittest.TestCase):
    def test_reports_updates_adds_and_deletes(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            (root / "ledger").mkdir()
            (root / "ledger" / "same.md").write_text("same\n")
            (root / "ledger" / "edited.md").write_text("after\n")
            (root / "ledger" / "new.md").write_text("new\n")
            blobs = {
                "ledger/same.md": lw.git_blob_sha(b"same\n"),
                "ledger/edited.md": lw.git_blob_sha(b"before\n"),
                "ledger/gone.md": lw.git_blob_sha(b"gone\n"),
            }
            changes = {c.path: c for c in lw.collect_changes(root, blobs)}
        self.assertEqual(set(changes), {"ledger/edited.md", "ledger/new.md", "ledger/gone.md"})
        self.assertEqual(changes["ledger/edited.md"].content, "after\n")
        self.assertIsNone(changes["ledger/new.md"].base_blob)
        self.assertIsNone(changes["ledger/gone.md"].content)

    def test_blob_sha_matches_git(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            file = Path(tmp) / "f"
            file.write_bytes(b"row\n")
            self.assertEqual(lw.git_blob_sha(b"row\n"), git(Path(tmp), "hash-object", str(file)))


class ApplyEndToEndTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        root = Path(self.tmp.name)
        self.origin = root / "origin.git"
        git(root, "init", "-q", "--bare", "-b", "main", str(self.origin))
        self.seed = root / "seed"
        git(root, "clone", "-q", str(self.origin), str(self.seed))
        git(self.seed, "checkout", "-q", "-b", lw.LEDGER_BRANCH)
        (self.seed / "ledger").mkdir()
        (self.seed / "ledger" / "task.md").write_text("# task\n\n## Run log\n\n- one\n")
        (self.seed / "src.txt").write_text("not ledger\n")
        git(self.seed, "add", ".")
        git(self.seed, "commit", "-q", "-m", "seed")
        git(self.seed, "push", "-q", "origin", lw.LEDGER_BRANCH)
        self.base = git(self.seed, "rev-parse", "HEAD")
        self.base_blob = git(self.seed, "rev-parse", "HEAD:ledger/task.md")
        self.work = root / "work"
        git(root, "clone", "-q", "--depth=1", "-b", lw.LEDGER_BRANCH, f"file://{self.origin}", str(self.work))

    def tearDown(self) -> None:
        self.tmp.cleanup()

    def apply(self, request) -> int:
        env = {"LEDGER_PAYLOAD": lw.encode_request(request), "GIT_AUTHOR_NAME": "t",
               "GIT_COMMITTER_NAME": "t", "GITHUB_STEP_SUMMARY": ""}
        with mock.patch.dict(os.environ, env), mock.patch.object(lw.time, "sleep"):
            return lw.main(["apply", "--repo-dir", str(self.work), "--request-id", "r1"])

    def test_merges_onto_a_newer_tip_and_pushes(self) -> None:
        # Another run appended a row after this request's pull.
        (self.seed / "ledger" / "task.md").write_text("# task\n\n| row |\n\n## Run log\n\n- one\n")
        git(self.seed, "commit", "-qam", "other run")
        git(self.seed, "push", "-q", "origin", lw.LEDGER_BRANCH)

        request = lw.Request(self.base, "ledger: task 2026-12-15\n", (
            lw.FileChange("ledger/task.md", self.base_blob, "# task\n\n## Run log\n\n- one\n- two\n"),
            lw.FileChange("ledger/new.md", None, "fresh\n"),
        ))
        self.assertEqual(self.apply(request), 0)

        git(self.seed, "pull", "-q", "origin", lw.LEDGER_BRANCH)
        self.assertEqual((self.seed / "ledger" / "task.md").read_text(),
                         "# task\n\n| row |\n\n## Run log\n\n- one\n- two\n")
        self.assertEqual((self.seed / "ledger" / "new.md").read_text(), "fresh\n")
        self.assertEqual((self.seed / "src.txt").read_text(), "not ledger\n")
        self.assertEqual(git(self.seed, "log", "-1", "--format=%s"), "ledger: task 2026-12-15")

    def test_overlapping_edit_is_refused_and_nothing_is_pushed(self) -> None:
        (self.seed / "ledger" / "task.md").write_text("# task\n\n## Run log\n\n- one\n- theirs\n")
        git(self.seed, "commit", "-qam", "other run")
        git(self.seed, "push", "-q", "origin", lw.LEDGER_BRANCH)
        tip = git(self.seed, "rev-parse", "HEAD")

        request = lw.Request(self.base, "ledger: mine\n", (
            lw.FileChange("ledger/task.md", self.base_blob, "# task\n\n## Run log\n\n- one\n- mine\n"),
        ))
        self.assertEqual(self.apply(request), 2)
        self.assertEqual(git(self.origin, "rev-parse", lw.LEDGER_BRANCH), tip)


class WorkflowContractTests(unittest.TestCase):
    def test_workflow_runs_the_script_from_main_only(self) -> None:
        text = (SCRIPT_PATH.parents[3] / ".github" / "workflows" / "ledger-write.yml").read_text()
        self.assertIn("if: github.ref == 'refs/heads/main'", text)
        self.assertIn("ref: claude/scheduled-task-ledger", text)
        self.assertIn("ledger-write.py apply", text)
        self.assertNotIn("concurrency:", text)
        self.assertEqual(lw.WORKFLOW_FILE, "ledger-write.yml")


if __name__ == "__main__":
    unittest.main()
