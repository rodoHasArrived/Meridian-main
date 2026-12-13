"""buildctl clean: portable preview/removal of regenerable output that never touches user work."""
from __future__ import annotations

import argparse
import importlib.util
import io
import json
import os
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "build/python/cli"))
SPEC = importlib.util.spec_from_file_location("clean_generated", REPO / "build/python/cli/clean_generated.py")
clean = importlib.util.module_from_spec(SPEC)
sys.modules["clean_generated"] = clean
SPEC.loader.exec_module(clean)
PS1 = (REPO / "scripts/dev/cleanup-generated.ps1").read_text(encoding="utf-8")


def git(root: Path, *arguments: str) -> str:
    return subprocess.run(["git", "-C", str(root), *arguments], check=True, capture_output=True, text=True).stdout


def write(path: Path, text: str = "x") -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    return path


def args(**overrides) -> argparse.Namespace:
    values = dict(execute=False, include_node_modules=False, include_temp=False, include_logs=False,
                  include_visual_studio=False, json=True)
    values.update(overrides)
    return argparse.Namespace(**values)


def run(root: Path, **overrides) -> tuple[int, dict | None, str]:
    out, err = io.StringIO(), io.StringIO()
    with redirect_stdout(out), redirect_stderr(err):
        code = clean.cmd_clean(args(**overrides), root)
    text = out.getvalue()
    return code, (json.loads(text) if text.strip().startswith("{") else None), err.getvalue()


class SyntheticCheckout(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.root = Path(self._temp.name) / "checkout"
        self.root.mkdir()
        git(self.root, "init", "-q")
        git(self.root, "config", "user.email", "fixture@example.invalid")
        git(self.root, "config", "user.name", "Fixture")
        write(self.root / "src/Meridian.Ledger/Posting.cs", "class Posting {}")
        # A project that deliberately tracks a file under a folder named bin (must be kept).
        write(self.root / "tools/Vendored/bin/tool.ps1", "# tracked")
        write(self.root / "artifacts/provider-validation/keep.json", "{}")
        git(self.root, "add", "-A")
        git(self.root, "commit", "-qm", "fixture")
        # Regenerable output.
        write(self.root / "src/Meridian.Ledger/bin/Debug/Meridian.Ledger.dll", "d" * 2048)
        write(self.root / "src/Meridian.Ledger/obj/project.assets.json", "{}")
        write(self.root / "tests/Meridian.Ledger.Tests/TestResults/run.trx", "<x/>")
        write(self.root / "artifacts/bin/profile-worktree/a.dll", "a")
        write(self.root / "artifacts/obj/run-1/a.obj", "o")
        write(self.root / "src/Meridian.Wpf/Meridian.Wpf_abc_wpftmp.csproj", "<Project/>")
        # User-owned state that must survive.
        write(self.root / "src/Meridian.Ledger/Posting.cs", "class Posting { /* user edit */ }")
        write(self.root / "notes/my-untracked-notes.md", "keep me")
        write(self.root / "artifacts/dev-db/default/meridian-dev-db.json", "{}")
        write(self.root / ".ai/validation-runs/run.json", "{}")

    def tearDown(self) -> None:
        self._temp.cleanup()

    def paths(self, report: dict, *, kept: bool) -> set[str]:
        return {e["path"] for e in report["entries"] if bool(e["skipped"]) == kept}


class PlanTests(SyntheticCheckout):
    def test_preview_lists_generated_output_and_changes_nothing(self) -> None:
        before = git(self.root, "status", "--porcelain=v1", "--ignored")
        code, report, _ = run(self.root)
        self.assertEqual(code, 0)
        self.assertEqual(report["mode"], "preview")
        self.assertEqual(self.paths(report, kept=False), {
            "src/Meridian.Ledger/bin", "src/Meridian.Ledger/obj", "tests/Meridian.Ledger.Tests/TestResults",
            "artifacts/bin/profile-worktree", "artifacts/obj/run-1", "src/Meridian.Wpf/Meridian.Wpf_abc_wpftmp.csproj",
        })
        self.assertGreaterEqual(report["reclaimableBytes"], 2048)
        self.assertTrue((self.root / "src/Meridian.Ledger/bin/Debug/Meridian.Ledger.dll").exists())
        self.assertEqual(before, git(self.root, "status", "--porcelain=v1", "--ignored"))

    def test_directory_holding_tracked_files_is_kept(self) -> None:
        _, report, _ = run(self.root)
        kept = {e["path"]: e["skipped"] for e in report["entries"] if e["skipped"]}
        self.assertEqual(kept, {"tools/Vendored/bin": "Contains tracked files"})

    def test_execute_removes_only_generated_output_and_preserves_user_work(self) -> None:
        user_diff = git(self.root, "diff")
        code, report, _ = run(self.root, execute=True)
        self.assertEqual(code, 0)
        for gone in ("src/Meridian.Ledger/bin", "src/Meridian.Ledger/obj", "artifacts/bin/profile-worktree",
                     "src/Meridian.Wpf/Meridian.Wpf_abc_wpftmp.csproj"):
            self.assertFalse((self.root / gone).exists(), gone)
        for kept in ("tools/Vendored/bin/tool.ps1", "notes/my-untracked-notes.md", "artifacts/dev-db/default/meridian-dev-db.json",
                     ".ai/validation-runs/run.json", "artifacts/provider-validation/keep.json"):
            self.assertTrue((self.root / kept).exists(), kept)
        self.assertEqual(user_diff, git(self.root, "diff"))
        self.assertIn("?? notes/", git(self.root, "status", "--porcelain"))

    def test_rerun_after_execute_is_a_clean_noop(self) -> None:
        run(self.root, execute=True)
        code, report, _ = run(self.root, execute=True)
        self.assertEqual(code, 0)
        self.assertEqual(self.paths(report, kept=False), set())

    def test_execute_refuses_while_validation_lock_is_held(self) -> None:
        write(self.root / ".ai/locks/validation.lock", json.dumps({"pid": os.getpid(), "runId": "x"}))
        code, report, err = run(self.root, execute=True)
        self.assertEqual(code, clean.EXIT_REFUSED)
        self.assertIsNone(report)
        self.assertIn("validation-status", err)
        self.assertTrue((self.root / "src/Meridian.Ledger/bin").exists())
        code, report, _ = run(self.root)  # preview still works and says so
        self.assertEqual(code, 0)
        self.assertTrue(report["lockPresent"])

    def test_nested_checkout_outputs_are_not_touched(self) -> None:
        nested = self.root / "wt/other-task"
        write(nested / ".git", "gitdir: /elsewhere")
        write(nested / "src/Meridian.Ledger/bin/x.dll", "x")
        _, report, _ = run(self.root)
        self.assertFalse(any(path.startswith("wt/") for path in self.paths(report, kept=False)))

    @unittest.skipIf(os.name == "nt", "symlink creation needs privileges on Windows")
    def test_symbolic_links_are_never_followed_or_removed(self) -> None:
        outside = Path(self._temp.name) / "outside"
        write(outside / "precious.txt", "do not delete")
        (self.root / "src/Meridian.Ledger/TestResults").symlink_to(outside, target_is_directory=True)
        (self.root / "artifacts/bin/linked").symlink_to(outside, target_is_directory=True)
        code, report, _ = run(self.root, execute=True)
        self.assertEqual(code, 0)
        self.assertTrue((outside / "precious.txt").exists())
        self.assertTrue((self.root / "artifacts/bin/linked").is_symlink())
        self.assertIn("artifacts/bin/linked", self.paths(report, kept=True))

    def test_optional_categories_are_opt_in(self) -> None:
        write(self.root / "src/Meridian.Ui/dashboard/node_modules/react/index.js", "x")
        write(self.root / ".vs/cache.bin", "x")
        write(self.root / "artifacts/run_stdout.txt", "x")
        write(self.root / ".tmp/codex-session/a.txt", "x")
        write(self.root / ".tmp/unrelated-user-dir/a.txt", "x")
        _, report, _ = run(self.root)
        default = self.paths(report, kept=False)
        self.assertFalse({"src/Meridian.Ui/dashboard/node_modules", ".vs", "artifacts/run_stdout.txt", ".tmp/codex-session"} & default)
        _, report, _ = run(self.root, include_node_modules=True, include_visual_studio=True, include_logs=True, include_temp=True)
        everything = self.paths(report, kept=False)
        self.assertTrue({"src/Meridian.Ui/dashboard/node_modules", ".vs", "artifacts/run_stdout.txt", ".tmp/codex-session"} <= everything)
        self.assertNotIn(".tmp/unrelated-user-dir", everything)

    def test_outside_a_git_checkout_fails_without_deleting(self) -> None:
        plain = Path(self._temp.name) / "plain"
        write(plain / "bin/x.dll", "x")
        code, _, err = run(plain, execute=True)
        self.assertEqual(code, clean.EXIT_PARTIAL)
        self.assertIn("git ls-files failed", err)
        self.assertTrue((plain / "bin/x.dll").exists())


class ReviewRegressionTests(SyntheticCheckout):
    """Findings from review of #4193: protected roots, nested checkouts, and the lock window."""

    def test_include_logs_never_touches_dev_db_state_or_provider_evidence(self) -> None:
        pid = write(self.root / "artifacts/dev-db/default/data/postmaster.pid", "4242\n")
        db_log = write(self.root / "artifacts/dev-db/default/server.log", "x")
        evidence = write(self.root / "artifacts/provider-validation/run-1/capture.log", "evidence")
        sidecar = write(self.root / "artifacts/run-7/build_stdout.txt", "x")
        code, report, _ = run(self.root, include_logs=True, execute=True)
        self.assertEqual(code, 0)
        self.assertTrue(pid.exists() and db_log.exists() and evidence.exists())
        self.assertFalse(sidecar.exists())
        self.assertFalse(any(e["path"].startswith(("artifacts/dev-db", "artifacts/provider-validation"))
                             for e in report["entries"]))

    def test_explicit_temp_candidate_holding_a_checkout_is_kept(self) -> None:
        task = self.root / ".tmp/codex-task"
        git(self.root, "init", "-q", str(task))
        uncommitted = write(task / "work-in-progress.cs", "class Wip {}")
        deeper = self.root / "output/nested"
        write(deeper / "repo/.git", "gitdir: /elsewhere")
        write(deeper / "repo/edit.cs", "class Edit {}")
        code, report, _ = run(self.root, include_temp=True, execute=True)
        self.assertEqual(code, 0)
        self.assertTrue(uncommitted.exists())
        self.assertTrue((deeper / "repo/edit.cs").exists())
        kept = {e["path"]: e["skipped"] for e in report["entries"] if e["skipped"]}
        self.assertEqual(kept[".tmp/codex-task"], "Is or contains a nested Git checkout")
        self.assertEqual(kept["output"], "Is or contains a nested Git checkout")

    def test_execute_holds_the_validation_lock_until_removal_finishes(self) -> None:
        lock = self.root / ".ai/locks/validation.lock"
        observed = []
        original_execute = clean.execute

        def build_starts_mid_cleanup(repo_root, entries):
            # A buildctl build/test taking the lock now must be refused (O_EXCL), as buildctl does.
            try:
                os.close(os.open(str(lock), os.O_CREAT | os.O_EXCL | os.O_WRONLY))
                observed.append("acquired")
            except FileExistsError:
                observed.append("refused")
            observed.append(json.loads(lock.read_text(encoding="utf-8"))["command"])
            return original_execute(repo_root, entries)

        clean.execute = build_starts_mid_cleanup
        try:
            code, _, _ = run(self.root, execute=True)
        finally:
            clean.execute = original_execute
        self.assertEqual(code, 0)
        self.assertEqual(observed, ["refused", "buildctl clean --execute"])
        self.assertFalse(lock.exists(), "cleanup releases its own lock")

    def test_cleanup_never_releases_a_lock_it_does_not_own(self) -> None:
        lock = self.root / ".ai/locks/validation.lock"
        foreign = json.dumps({"runId": "build-1", "pid": os.getpid()})

        def swap_owner(repo_root, entries):
            lock.write_text(foreign, encoding="utf-8")  # simulate a stale-lock takeover by another tool

        original_execute = clean.execute
        clean.execute = swap_owner
        try:
            run(self.root, execute=True)
        finally:
            clean.execute = original_execute
        self.assertEqual(lock.read_text(encoding="utf-8"), foreign)


class SymlinkAncestorTests(unittest.TestCase):
    @unittest.skipIf(os.name == "nt", "symlink creation needs privileges on Windows")
    def test_candidate_beneath_a_linked_directory_is_kept(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            root = Path(temp) / "checkout"
            root.mkdir()
            git(root, "init", "-q")
            git(root, "config", "user.email", "fixture@example.invalid")
            git(root, "config", "user.name", "Fixture")
            source = write(root / "src/bin/important/source.cs", "class Important {}")
            git(root, "add", "-A")
            git(root, "commit", "-qm", "fixture")
            (root / "artifacts").symlink_to(root / "src", target_is_directory=True)
            code, report, _ = run(root, execute=True)
            self.assertEqual(code, 0)
            self.assertTrue(source.exists(), "tracked source must survive deletion through an alias path")
            kept = {e["path"]: e["skipped"] for e in report["entries"] if e["skipped"]}
            self.assertEqual(kept.get("artifacts/bin/important"), "Beneath a symbolic-link directory; not followed or removed")


class NestedCheckoutAncestorTests(unittest.TestCase):
    def test_files_and_directories_beneath_a_nested_checkout_root_are_kept(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temp:
            root = Path(temp) / "checkout"
            root.mkdir()
            git(root, "init", "-q")
            nested = root / "artifacts"
            git(root, "init", "-q", str(nested))
            git(nested, "config", "user.email", "fixture@example.invalid")
            git(nested, "config", "user.name", "Fixture")
            source = write(nested / "bin/important/source.cs", "class Important {}")
            evidence = write(nested / "evidence.log", "committed evidence")
            git(nested, "add", "-A")
            git(nested, "commit", "-qm", "nested")
            code, report, _ = run(root, include_logs=True, execute=True)
            self.assertEqual(code, 0)
            self.assertTrue(source.exists() and evidence.exists())
            kept = {e["path"]: e["skipped"] for e in report["entries"] if e["skipped"]}
            self.assertEqual(kept.get("artifacts/bin/important"), "Beneath a nested Git checkout")
            self.assertEqual(kept.get("artifacts/evidence.log"), "Beneath a nested Git checkout")


class PowerShellParityTests(unittest.TestCase):
    """The PowerShell script stays the Windows entry point; both must select the same categories."""

    def array_after(self, anchor: str) -> tuple[str, ...]:
        match = re.search(re.escape(anchor) + r"\s*@\(([^)]*)\)", PS1)
        self.assertIsNotNone(match, anchor)
        return tuple(re.findall(r"'([^']+)'", match.group(1)))

    def test_generated_directory_names_match(self) -> None:
        self.assertEqual(self.array_after("$generatedDirectoryNames ="), clean.GENERATED_DIRECTORY_NAMES)

    def test_skipped_first_segments_match(self) -> None:
        self.assertEqual(self.array_after("$firstSegment -in"), clean.SKIPPED_FIRST_SEGMENTS)

    def test_artifact_containers_match(self) -> None:
        self.assertEqual(self.array_after("$relativePath -in"), clean.ARTIFACT_CONTAINERS)

    def test_tmp_patterns_match(self) -> None:
        self.assertEqual(self.array_after("$directoryPatterns ="), clean.TMP_DIRECTORY_PATTERNS)

    def test_log_patterns_match(self) -> None:
        self.assertEqual(self.array_after("-RootPath (Join-Path $repoRoot 'artifacts') `\n        -Patterns"),
                         clean.ARTIFACT_LOG_PATTERNS)


if __name__ == "__main__":
    unittest.main()
