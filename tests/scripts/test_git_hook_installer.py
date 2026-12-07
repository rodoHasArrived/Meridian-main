"""Installer safety for the tracked Git hooks: existing hooks and hooks paths are never lost.

Each test builds a disposable repository with copies of the real installer and hooks, an
isolated global Git config, and synthetic developer hooks in .git/hooks.
"""

from __future__ import annotations

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
COPIED = (
    ".githooks/pre-commit",
    ".githooks/pre-push",
    ".githooks/post-merge",
    ".githooks/lib/chain-local-hook.sh",
    "scripts/dev/install-git-hooks.sh",
)
INSTALLER = "scripts/dev/install-git-hooks.sh"


@unittest.skipUnless(
    os.name == "posix" and shutil.which("bash") and shutil.which("git"),
    "Git hook installer tests require Git and Bash on a POSIX host",
)
class GitHookInstallerTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian hook installer ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name)
        self.repo = self.base / "checkout"
        self.repo.mkdir()
        self.global_config = self.base / "global.gitconfig"
        self.global_config.write_text("", encoding="utf-8")
        self.env = {key: value for key, value in os.environ.items()
                    if not key.startswith("GIT_")}
        self.env.update({
            "GIT_CONFIG_GLOBAL": str(self.global_config),
            "GIT_CONFIG_NOSYSTEM": "1",
            "GIT_AUTHOR_NAME": "Installer Tests",
            "GIT_AUTHOR_EMAIL": "installer-tests@example.invalid",
            "GIT_COMMITTER_NAME": "Installer Tests",
            "GIT_COMMITTER_EMAIL": "installer-tests@example.invalid",
            "TMPDIR": str(self.base),
        })
        for relative in COPIED:
            destination = self.repo / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(REPO_ROOT / relative, destination)
        (self.repo / "README.md").write_text("fixture\n", encoding="utf-8")
        self.git("init", "--template=")
        self.git("config", "commit.gpgsign", "false")
        self.git("add", ".")
        self.git("-c", "core.hooksPath=/dev/null", "commit", "-qm", "Initial fixture")
        self.hooks = self.repo / ".git" / "hooks"

    def run_cmd(self, arguments: list[str], *, check: bool = True, stdin: str | None = None,
                cwd: Path | None = None) -> subprocess.CompletedProcess[str]:
        result = subprocess.run(arguments, cwd=cwd or self.repo, env=self.env, input=stdin,
                                capture_output=True, text=True, timeout=60, check=False)
        if check:
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        return result

    def git(self, *arguments: str, check: bool = True) -> str:
        return self.run_cmd(["git", *arguments], check=check).stdout.strip()

    def install(self, *flags: str, check: bool = True) -> subprocess.CompletedProcess[str]:
        return self.run_cmd(["bash", str(self.repo / INSTALLER), *flags], check=check)

    def local_hooks_path(self) -> str:
        return self.git("config", "--local", "--get", "core.hooksPath", check=False)

    def user_hook(self, name: str, body: str) -> Path:
        self.hooks.mkdir(exist_ok=True)
        path = self.hooks / name
        path.write_text(f"#!/usr/bin/env bash\n{body}\n", encoding="utf-8")
        path.chmod(0o755)
        return path

    def test_existing_user_hook_blocks_first_install_without_changes(self) -> None:
        hook = self.user_hook("pre-commit", "echo mine")
        before = hook.read_bytes()
        result = self.install(check=False)
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("--chain-local-hooks", result.stderr)
        self.assertIn("--skip-local-hooks", result.stderr)
        self.assertEqual(self.local_hooks_path(), "")
        self.assertEqual(hook.read_bytes(), before)
        self.assertTrue(os.access(hook, os.X_OK))

    def test_symlinked_user_hook_is_detected(self) -> None:
        target = self.base / "shared-hook.sh"
        target.write_text("#!/usr/bin/env bash\nexit 0\n", encoding="utf-8")
        target.chmod(0o755)
        self.hooks.mkdir()
        (self.hooks / "pre-push").symlink_to(target)
        result = self.install(check=False)
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
        self.assertIn("pre-push", result.stderr)
        self.assertTrue((self.hooks / "pre-push").is_symlink())

    def test_sample_hooks_do_not_block_install(self) -> None:
        self.hooks.mkdir()
        (self.hooks / "pre-commit.sample").write_text("#!/bin/sh\n", encoding="utf-8")
        self.install()
        self.assertEqual(self.local_hooks_path(), ".githooks")

    def test_chained_pre_commit_and_pre_push_run_user_hooks_with_original_input(self) -> None:
        marker = self.base / "user-hook.log"
        self.user_hook("pre-commit", f'echo "pre-commit $*" >> "{marker}"')
        self.user_hook("pre-push", f'echo "pre-push $*" >> "{marker}"; cat >> "{marker}"')
        self.user_hook("commit-msg", "exit 0")
        result = self.install("--chain-local-hooks")
        self.assertIn("run first", result.stdout)
        self.assertEqual(self.git("config", "--local", "--bool", "meridian.hooks.chainLocal"), "true")

        (self.repo / "README.md").write_text("changed\n", encoding="utf-8")
        self.git("commit", "-qam", "Docs change")
        remote = self.base / "remote.git"
        self.git("init", "-q", "--bare", "--template=", str(remote))
        self.git("remote", "add", "origin", str(remote))
        self.git("push", "-q", "origin", "HEAD:refs/heads/topic")
        log = marker.read_text(encoding="utf-8")
        self.assertIn("pre-commit", log)
        self.assertIn(f"pre-push origin {remote}", log)
        self.assertIn("refs/heads/topic", log)

        status = self.install("--status")
        self.assertIn("local hook pre-commit: chained by .githooks/pre-commit", status.stdout)
        self.assertIn("local hook commit-msg: NOT run while core.hooksPath is set", status.stdout)

    def test_failing_chained_user_hook_blocks_commit(self) -> None:
        self.user_hook("pre-commit", "echo nope >&2; exit 7")
        self.install("--chain-local-hooks")
        (self.repo / "README.md").write_text("blocked\n", encoding="utf-8")
        result = self.run_cmd(["git", "commit", "-qam", "Blocked"], check=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("chained local hook", result.stderr)
        self.assertEqual(self.git("log", "--format=%s", "-1"), "Initial fixture")

    def test_skip_keeps_user_hooks_disabled_and_uninstall_reenables_them(self) -> None:
        marker = self.base / "skipped.log"
        hook = self.user_hook("pre-commit", f'echo ran >> "{marker}"')
        self.install("--skip-local-hooks")
        (self.repo / "README.md").write_text("skip\n", encoding="utf-8")
        self.git("commit", "-qam", "Skip")
        self.assertFalse(marker.exists())

        self.install("--uninstall")
        self.assertEqual(self.local_hooks_path(), "")
        self.assertEqual(self.git("config", "--local", "--get", "meridian.hooks.chainLocal", check=False), "")
        (self.repo / "README.md").write_text("after uninstall\n", encoding="utf-8")
        self.git("commit", "-qam", "After uninstall")
        self.assertTrue(marker.exists())
        self.assertTrue(hook.exists())

    def test_other_local_hooks_path_requires_replace_and_uninstall_restores_it(self) -> None:
        self.git("config", "--local", "core.hooksPath", ".husky")
        refused = self.install(check=False)
        self.assertEqual(refused.returncode, 2)
        self.assertIn("--replace-hooks-path", refused.stderr)
        self.assertEqual(self.local_hooks_path(), ".husky")

        self.install("--replace-hooks-path")
        self.assertEqual(self.local_hooks_path(), ".githooks")
        self.install("--uninstall")
        self.assertEqual(self.local_hooks_path(), ".husky")

    def test_reinstall_is_idempotent_and_restores_executable_bits(self) -> None:
        self.install()
        config_before = (self.repo / ".git" / "config").read_text(encoding="utf-8")
        (self.repo / ".githooks" / "pre-push").chmod(0o644)
        # A user hook added after installation was already inert, so reinstall still succeeds.
        self.user_hook("pre-commit", "exit 0")
        second = self.install()
        self.assertIn("already installed", second.stdout)
        self.assertTrue(os.access(self.repo / ".githooks" / "pre-push", os.X_OK))
        self.assertEqual((self.repo / ".git" / "config").read_text(encoding="utf-8"), config_before)

    def test_status_exit_code_reflects_installation_and_global_config_is_untouched(self) -> None:
        self.global_config.write_text("[core]\n\thooksPath = /opt/corporate-hooks\n", encoding="utf-8")
        before = self.global_config.read_bytes()
        self.assertEqual(self.install("--status", check=False).returncode, 1)
        result = self.install()
        self.assertIn("/opt/corporate-hooks", result.stdout)
        self.assertEqual(self.install("--status", check=False).returncode, 0)
        self.assertEqual(self.global_config.read_bytes(), before)

    def test_unknown_argument_is_rejected_without_changes(self) -> None:
        result = self.install("--force", check=False)
        self.assertEqual(result.returncode, 64)
        self.assertEqual(self.local_hooks_path(), "")

    def test_uninstall_when_not_installed_is_a_no_op(self) -> None:
        result = self.install("--uninstall")
        self.assertIn("nothing to do", result.stdout)


if __name__ == "__main__":
    unittest.main()
