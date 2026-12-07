"""Installer safety: existing hook setups are never silently replaced or deleted."""
from __future__ import annotations

import hashlib
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
INSTALLER = "scripts/dev/install-git-hooks.sh"
TRACKED = (".githooks/pre-commit", ".githooks/pre-push", ".githooks/post-merge", INSTALLER)


@unittest.skipUnless(
    os.name == "posix" and shutil.which("bash") and shutil.which("git"),
    "Installer tests require Git and Bash on a POSIX host",
)
class GitHookInstallerTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="meridian installer ", ignore_cleanup_errors=True)
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name)
        self.repo = self.base / "checkout"
        self.repo.mkdir()
        self.global_config = self.base / "global.gitconfig"
        self.global_config.write_text("", encoding="utf-8")
        self.env = {key: value for key, value in os.environ.items()
                    if not key.startswith("GIT_")}
        self.env.update({"GIT_CONFIG_GLOBAL": str(self.global_config), "GIT_CONFIG_NOSYSTEM": "1"})
        for relative in TRACKED:
            destination = self.repo / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(REPO_ROOT / relative, destination)
        self.git("init", "--template=")

    def git(self, *arguments: str, check: bool = True) -> subprocess.CompletedProcess[str]:
        return subprocess.run(["git", *arguments], cwd=self.repo, env=self.env, capture_output=True,
                              text=True, timeout=30, check=check)

    def config(self, key: str) -> str | None:
        result = self.git("config", "--local", "--get", key, check=False)
        return result.stdout.strip() if result.returncode == 0 else None

    def install(self, *arguments: str, expected: int = 0) -> str:
        result = subprocess.run(["bash", str(self.repo / INSTALLER), *arguments], cwd=self.base,
                                env=self.env, capture_output=True, text=True, timeout=30)
        self.assertEqual(result.returncode, expected, result.stdout + result.stderr)
        return result.stdout + result.stderr

    def user_hook(self) -> tuple[Path, str]:
        hook = self.repo / ".git" / "hooks" / "pre-commit"
        hook.parent.mkdir(parents=True, exist_ok=True)
        hook.write_text("#!/bin/sh\necho user hook\n", encoding="utf-8")
        hook.chmod(0o755)
        return hook, hashlib.sha256(hook.read_bytes()).hexdigest()

    def test_install_is_idempotent_and_check_reports_installed(self) -> None:
        self.install("--check", expected=1)
        self.install()
        self.assertEqual(self.config("core.hooksPath"), ".githooks")
        self.assertIn("already installed", self.install())
        self.assertIn("hooks: installed", self.install("--check"))
        self.assertIsNone(self.config("meridian.previousHooksPath"))

    def test_check_never_mutates_configuration(self) -> None:
        config = self.repo / ".git" / "config"
        before = config.read_bytes()
        self.install("--check", expected=1)
        self.assertEqual(config.read_bytes(), before)

    def test_existing_user_hook_is_preserved_and_install_refuses_without_force(self) -> None:
        hook, digest = self.user_hook()
        (hook.parent / "pre-push.sample").write_text("#!/bin/sh\n", encoding="utf-8")
        output = self.install(expected=2)
        self.assertIn("custom hooks would stop running: pre-commit", output)
        self.assertNotIn("pre-push.sample", output)
        self.assertIsNone(self.config("core.hooksPath"))
        self.assertEqual(hashlib.sha256(hook.read_bytes()).hexdigest(), digest)

        output = self.install("--force")
        self.assertIn("Custom hooks in", output)
        self.assertEqual(self.config("core.hooksPath"), ".githooks")
        self.assertEqual(hashlib.sha256(hook.read_bytes()).hexdigest(), digest)

    def test_foreign_hooks_path_is_refused_then_restored_by_uninstall(self) -> None:
        self.git("config", "--local", "core.hooksPath", ".husky")
        self.assertIn("managed outside Meridian", self.install("--check", expected=1))
        self.install(expected=2)
        self.assertEqual(self.config("core.hooksPath"), ".husky")

        self.install("--force")
        self.assertEqual(self.config("core.hooksPath"), ".githooks")
        self.assertEqual(self.config("meridian.previousHooksPath"), ".husky")

        self.assertIn("restored core.hooksPath='.husky'", self.install("--uninstall"))
        self.assertEqual(self.config("core.hooksPath"), ".husky")
        self.assertIsNone(self.config("meridian.previousHooksPath"))

    def test_uninstall_only_removes_meridian_setting(self) -> None:
        self.assertIn("nothing to remove", self.install("--uninstall"))
        self.git("config", "--local", "core.hooksPath", "custom-hooks")
        self.assertIn("leaving it unchanged", self.install("--uninstall"))
        self.assertEqual(self.config("core.hooksPath"), "custom-hooks")

    def test_uninstall_after_plain_install_unsets_and_keeps_files(self) -> None:
        hook, digest = self.user_hook()
        self.install("--force")
        self.install("--uninstall")
        self.assertIsNone(self.config("core.hooksPath"))
        self.assertTrue((self.repo / ".githooks" / "pre-push").is_file())
        self.assertEqual(hashlib.sha256(hook.read_bytes()).hexdigest(), digest)

    def test_global_hooks_path_is_reported_but_not_changed(self) -> None:
        self.global_config.write_text("[core]\n\thooksPath = /opt/global-hooks\n", encoding="utf-8")
        before = self.global_config.read_bytes()
        output = self.install()
        self.assertIn("Global core.hooksPath '/opt/global-hooks' will be overridden", output)
        self.assertEqual(self.global_config.read_bytes(), before)

    def test_check_detects_non_executable_tracked_hook(self) -> None:
        self.install()
        (self.repo / ".githooks" / "pre-push").chmod(0o644)
        self.assertIn("not executable: ", self.install("--check", expected=1))
        self.install()
        self.install("--check")

    def test_invalid_arguments_are_rejected_without_changes(self) -> None:
        self.install("--bogus", expected=2)
        self.install("--check", "--force", expected=2)
        self.assertIsNone(self.config("core.hooksPath"))

    def test_missing_tracked_hook_fails_install_without_configuring(self) -> None:
        (self.repo / ".githooks" / "post-merge").unlink()
        self.assertIn("missing", self.install(expected=1))
        self.assertIsNone(self.config("core.hooksPath"))


if __name__ == "__main__":
    unittest.main()
