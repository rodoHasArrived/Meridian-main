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
