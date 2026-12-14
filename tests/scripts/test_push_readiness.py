"""push-readiness predicts pre-push outcomes without changing the checkout, index or config."""
from __future__ import annotations

import argparse
from contextlib import redirect_stderr, redirect_stdout
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "build/python/cli"))
SPEC = importlib.util.spec_from_file_location("push_readiness", REPO / "build/python/cli/push_readiness.py")
readiness = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(readiness)


@unittest.skipUnless(os.name == "posix" and shutil.which("git") and shutil.which("bash"),
                     "push-readiness fixtures need Git and Bash on a POSIX host")
class PushReadinessTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian push readiness ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name)
        self.repo = self.base / "checkout"
        self.remote = self.base / "remote.git"
        self.repo.mkdir()
        environment = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
        (self.base / "global.gitconfig").write_text("", encoding="utf-8")
        environment.update({
            "GIT_CONFIG_GLOBAL": str(self.base / "global.gitconfig"), "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_AUTHOR_NAME": "Readiness", "GIT_AUTHOR_EMAIL": "readiness@example.invalid",
            "GIT_COMMITTER_NAME": "Readiness", "GIT_COMMITTER_EMAIL": "readiness@example.invalid",
        })
        patcher = patch.dict(os.environ, environment, clear=True)
        patcher.start()
        self.addCleanup(patcher.stop)
        self.git("init", "--template=", "-b", "main")
        self.git("config", "commit.gpgsign", "false")
        (self.repo / ".githooks").mkdir()
        for name in ("pre-commit", "pre-push", "post-merge"):
            shutil.copy2(REPO / ".githooks" / name, self.repo / ".githooks" / name)
        self.write("README.md", "fixture\n")
        self.write(".gitignore", "artifacts/\n")
        self.write("docs/guide.md", "guide\n")
        self.write(readiness.POLICY, json.dumps({"whole_files": ["docs/status/generated.md"],
                                                 "whole_trees": ["src/Generated"]}))
        self.commit("Initial fixture")
        subprocess.run(["git", "init", "--bare", "--template=", str(self.remote)], check=True, capture_output=True)
        self.git("remote", "add", "origin", str(self.remote))
        self.git("push", "-q", "origin", "main")
        self.git("switch", "-q", "-c", "claude/feature")

    def git(self, *arguments: str) -> str:
        return subprocess.run(["git", *arguments], cwd=self.repo, check=True, capture_output=True,
                              text=True).stdout.strip()

    def write(self, relative: str, content: str) -> None:
        path = self.repo / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")

    def commit(self, message: str) -> None:
        self.git("add", "--all")
        self.git("-c", "core.hooksPath=/dev/null", "commit", "-q", "-m", message)

    def stamp(self, tree: str) -> None:
        self.write(readiness.STAMP, json.dumps({"tree": tree, "docs_only": False}))

    def inspect(self, **options) -> dict:
        options.setdefault("recommendations", False)
        return readiness.inspect_push_readiness(self.repo, "origin/main", **options)

    def status(self, report: dict, check_id: str) -> str:
        return next(item["status"] for item in report["checks"] if item["id"] == check_id)

    def state(self) -> tuple:
        files = {}
        for directory, subdirectories, names in os.walk(self.repo):
            subdirectories[:] = [name for name in subdirectories if name != ".git"]
            for name in names:
                path = Path(directory) / name
                files[path.relative_to(self.repo).as_posix()] = hashlib.sha256(path.read_bytes()).hexdigest()
        git_dir = self.repo / ".git"
        return (hashlib.sha256((git_dir / "index").read_bytes()).hexdigest(),
                (git_dir / "config").read_bytes(), self.git("for-each-ref"), files)

    def test_protected_branch_is_blocked(self) -> None:
        self.git("switch", "-q", "main")
        self.write("README.md", "direct\n")
        self.commit("Direct change")
        report = self.inspect()
        self.assertEqual(self.status(report, "branch"), "blocked")
        self.assertEqual(report["status"], "blocked")

    def test_generator_input_change_needs_stamp_matching_head(self) -> None:
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        self.assertEqual(self.status(self.inspect(), "generated-freshness"), "blocked")
        self.stamp(self.git("rev-parse", "HEAD~1^{tree}"))
        report = self.inspect()
        self.assertEqual(self.status(report, "generated-freshness"), "blocked")
        self.assertIn("different tree", next(i["detail"] for i in report["checks"] if i["id"] == "generated-freshness"))
        self.stamp(self.git("rev-parse", "HEAD^{tree}"))
        report = self.inspect()
        self.assertEqual(self.status(report, "generated-freshness"), "pass")
        self.assertNotEqual(report["status"], "blocked")

    def test_regenerated_but_uncommitted_is_explained(self) -> None:
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        self.write("docs/status/generated.md", "regenerated output\n")
        self.stamp(readiness.working_tree_snapshot(self.repo))
        report = self.inspect()
        detail = next(i["detail"] for i in report["checks"] if i["id"] == "generated-freshness")
        self.assertIn("not all committed", detail)

    def test_non_generator_change_needs_no_stamp(self) -> None:
        self.write("README.md", "readme only\n")
        self.commit("Readme")
        report = self.inspect()
        self.assertEqual(self.status(report, "generated-freshness"), "pass")

    def test_range_follows_upstream_like_the_hook(self) -> None:
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        self.git("push", "-q", "-u", "origin", "claude/feature")
        self.assertEqual(self.status(self.inspect(), "generated-freshness"), "info")
        self.write("README.md", "after upstream\n")
        self.commit("Readme after push")
        self.assertEqual(self.status(self.inspect(), "generated-freshness"), "pass")

    def test_report_never_changes_checkout_index_refs_or_config(self) -> None:
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        self.write("README.md", "unrelated uncommitted work\n")
        self.write("scratch/untracked.txt", "user file\n")
        self.git("add", "README.md")
        self.write("README.md", "unrelated uncommitted work, partially staged\n")
        self.stamp("0" * 40)
        before = self.state()
        report = self.inspect(run_pre_push=True)
        self.assertEqual(before, self.state())
        self.assertEqual(self.status(report, "worktree"), "attention")

    def test_hooks_not_installed_is_attention(self) -> None:
        self.assertEqual(self.status(self.inspect(), "hooks"), "attention")
        self.git("config", "core.hooksPath", str(self.repo / ".githooks"))
        self.assertEqual(self.status(self.inspect(), "hooks"), "pass")

    def test_hooks_require_executable_files_and_effective_path(self) -> None:
        self.git("config", "core.hooksPath", ".githooks")
        hook = self.repo / ".githooks/pre-push"
        hook.chmod(0o644)
        self.assertEqual(self.status(self.inspect(), "hooks"), "attention")
        hook.chmod(0o755)
        self.assertEqual(self.status(self.inspect(), "hooks"), "pass")
        self.git("config", "extensions.worktreeConfig", "true")
        self.git("config", "--worktree", "core.hooksPath", ".githooks ")
        self.assertEqual(self.status(self.inspect(), "hooks"), "attention")

    def test_run_pre_push_executes_the_tracked_hook(self) -> None:
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        report = self.inspect(run_pre_push=True)
        self.assertEqual(report["prePushExitCode"], 1)
        self.assertIn("no regeneration stamp", report["_prePushOutput"])
        self.assertEqual(self.status(report, "pre-push-run"), "blocked")
        self.stamp(self.git("rev-parse", "HEAD^{tree}"))
        report = self.inspect(run_pre_push=True)
        self.assertEqual(report["prePushExitCode"], 0, report["_prePushOutput"])
        self.assertEqual(self.status(report, "pre-push-run"), "pass")

    def test_missing_bash_is_reported_not_passed(self) -> None:
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        real_which = shutil.which
        with patch.object(readiness.shutil, "which", side_effect=lambda name: None if name == "bash" else real_which(name)):
            report = self.inspect(run_pre_push=True)
        self.assertEqual(self.status(report, "pre-push-run"), "attention")
        self.assertNotIn("prePushExitCode", report)

    def test_explicit_rehearsal_refuses_symlinked_hook(self) -> None:
        self.write("README.md", "changed\n")
        self.commit("Change to push")
        outside = self.base / "outside.sh"
        outside.write_text("touch should-not-exist\n", encoding="utf-8")
        hook = self.repo / ".githooks/pre-push"
        hook.unlink()
        hook.symlink_to(outside)
        report = self.inspect(run_pre_push=True)
        self.assertEqual(self.status(report, "pre-push-run"), "blocked")
        self.assertFalse((self.repo / "should-not-exist").exists())

    def test_branch_without_remotes_uses_the_empty_tree_like_the_hook(self) -> None:
        self.git("remote", "remove", "origin")
        self.git("branch", "-q", "base-ref", "main")
        report = readiness.inspect_push_readiness(self.repo, "base-ref", recommendations=False)
        # The root commit was never pushed, so the hook diffs it against the empty tree.
        self.assertEqual(self.status(report, "generated-freshness"), "blocked")
        empty_tree = subprocess.run(["git", "hash-object", "-t", "tree", "--stdin"], cwd=self.repo, input="",
                                    capture_output=True, text=True, check=True).stdout.strip()
        self.assertEqual(readiness.pushed_range_base(self.repo), (empty_tree, "1 commit(s) not on any remote"))

    def test_csharp_without_sdk_is_blocked_and_with_sdk_shows_fix_command(self) -> None:
        self.write("README.md", "x\n")
        self.write("lib/Example.cs", "class Example {}\n")
        self.commit("Source")
        with patch.object(readiness.shutil, "which", return_value=None):
            self.assertEqual(self.status(self.inspect(), "whitespace"), "blocked")
        with patch.object(readiness.shutil, "which", return_value="/usr/bin/dotnet"):
            report = self.inspect()
        item = next(i for i in report["checks"] if i["id"] == "whitespace")
        self.assertEqual(item["status"], "info")
        self.assertIn("./lib/Example.cs", item["remedy"])
        self.assertIn("run --run-pre-push", item["detail"])
        real_run = subprocess.run

        def stub_hook(command, *args, **kwargs):
            if command[0] == "bash":  # the tracked hook would run dotnet format; not under test here
                return subprocess.CompletedProcess(command, 0, "", "")
            return real_run(command, *args, **kwargs)

        with patch.object(readiness.shutil, "which", return_value="/usr/bin/dotnet"), \
                patch.object(readiness.subprocess, "run", side_effect=stub_hook):
            report = self.inspect(run_pre_push=True)
        detail = next(i["detail"] for i in report["checks"] if i["id"] == "whitespace")
        self.assertIn("see pre-push-run below", detail)
        self.assertEqual(self.status(report, "pre-push-run"), "pass")

    def test_pr_size_excludes_declared_generated_outputs(self) -> None:
        for index in range(readiness.HAND_AUTHORED_FILE_BUDGET):
            self.write(f"notes/note{index}.txt", "n\n")
        self.write("docs/status/generated.md", "generated\n")
        for index in range(5):
            self.write(f"src/Generated/file{index}.txt", "g\n")
        self.commit("At budget")
        report = self.inspect()
        self.assertEqual(self.status(report, "pr-size"), "pass")
        self.assertIn("6 generated", next(i["detail"] for i in report["checks"] if i["id"] == "pr-size"))
        self.write("notes/one-more.txt", "n\n")
        self.commit("Over budget")
        self.assertEqual(self.status(self.inspect(), "pr-size"), "attention")

    def test_snapshot_matches_the_generator_stamp_function(self) -> None:
        sys.path.insert(0, str(REPO / "build/scripts"))
        try:
            spec = importlib.util.spec_from_file_location("run_maintained_generation", REPO / "build/scripts/run-maintained-generation.py")
            generator = importlib.util.module_from_spec(spec)
            sys.modules[spec.name] = generator
            spec.loader.exec_module(generator)
        except ImportError as exc:  # pragma: no cover - optional dependency missing
            self.skipTest(f"generator dependencies unavailable: {exc}")
        finally:
            sys.path.remove(str(REPO / "build/scripts"))
            sys.modules.pop("run_maintained_generation", None)
        self.write("docs/new.md", "untracked\n")
        self.write("README.md", "modified\n")
        self.assertEqual(readiness.working_tree_snapshot(self.repo), generator.working_tree_snapshot(self.repo))

    def test_cli_exit_codes_json_and_output_guard(self) -> None:
        def run(*arguments: str) -> tuple[int, str, str]:
            parser = argparse.ArgumentParser()
            readiness.add_parser(parser.add_subparsers(dest="command"))
            args = parser.parse_args(["push-readiness", "--no-recommendations", *arguments])
            out, err = io.StringIO(), io.StringIO()
            with redirect_stdout(out), redirect_stderr(err):
                code = readiness.cmd_push_readiness(args, self.repo)
            return code, out.getvalue(), err.getvalue()

        self.assertEqual(run("--base=--output=x")[0], 2)
        code, _, err = run("--base", "origin/missing")
        self.assertEqual(code, 2)
        self.assertIn("not found", err)
        self.write("docs/guide.md", "changed\n")
        self.commit("Docs change")
        code, out, _ = run("--json")
        self.assertEqual(code, 1)
        self.assertEqual(json.loads(out)["status"], "blocked")
        code, _, err = run("--output", str(self.repo / "README.md"))
        self.assertEqual(code, 2)
        self.assertIn("tracked file", err)
        self.assertEqual((self.repo / "README.md").read_text(encoding="utf-8"), "fixture\n")
        report_path = self.base / "reports" / "readiness.json"
        code, out, _ = run("--output", str(report_path))
        self.assertIn("Meridian CI / quality-gate", out)
        self.assertEqual(json.loads(report_path.read_text(encoding="utf-8"))["status"], "blocked")

    def test_recommendations_are_labelled_advisory(self) -> None:
        self.write("README.md", "changed\n")
        self.commit("Readme")
        report = self.inspect(recommendations=True)
        self.assertIsNotNone(report["recommendations"])
        rendered = readiness.render(report)
        self.assertIn("not complete validation", rendered)
        self.assertIn("Meridian CI / quality-gate", rendered)


if __name__ == "__main__":
    unittest.main()
