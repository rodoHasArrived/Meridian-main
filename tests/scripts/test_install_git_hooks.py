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
        self.assertIn("custom hooks would stop running", output)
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

        self.assertIn("restored the previous local core.hooksPath", self.install("--uninstall"))
        self.assertEqual(self.config("core.hooksPath"), ".husky")
        self.assertIsNone(self.config("meridian.previousHooksPath"))

    def test_uninstall_only_removes_meridian_setting(self) -> None:
        self.assertIn("nothing to remove", self.install("--uninstall"))
        self.git("config", "--local", "core.hooksPath", "custom-hooks")
        self.assertIn("leaving other settings in place", self.install("--uninstall"))
        self.assertEqual(self.config("core.hooksPath"), "custom-hooks")

    def test_uninstall_after_plain_install_unsets_and_keeps_files(self) -> None:
        hook, digest = self.user_hook()
        self.install("--force")
        self.install("--uninstall")
        self.assertIsNone(self.config("core.hooksPath"))
        self.assertTrue((self.repo / ".githooks" / "pre-push").is_file())
        self.assertEqual(hashlib.sha256(hook.read_bytes()).hexdigest(), digest)

    def test_included_global_hooks_path_requires_explicit_force_and_returns_on_uninstall(self) -> None:
        sentinel = "/synthetic/credential-canary/hooks"
        included = self.base / "included.gitconfig"
        included.write_text(f"[core]\n\thooksPath = {sentinel}\n", encoding="utf-8")
        self.global_config.write_text("[include]\n\tpath = included.gitconfig\n", encoding="utf-8")
        before = self.global_config.read_bytes()
        local = self.repo / ".git" / "config"
        local_before = local.read_bytes()
        output = self.install(expected=2)
        self.assertIn("global scope", output)
        self.assertNotIn(sentinel, output)
        self.assertEqual(local.read_bytes(), local_before)
        self.install("--force")
        self.assertEqual(self.config("core.hooksPath"), ".githooks")
        self.install("--uninstall")
        self.assertEqual(self.git("config", "--get", "core.hooksPath").stdout.rstrip("\n"), sentinel)
        self.assertEqual(self.global_config.read_bytes(), before)

    def test_executable_symlink_in_default_directory_is_preserved(self) -> None:
        hook, digest = self.user_hook()
        actual = self.base / "external hook"
        hook.rename(actual)
        hook.symlink_to(actual)
        self.assertIn("pre-commit", self.install(expected=2))
        self.assertIsNone(self.config("core.hooksPath"))
        self.assertEqual(hook.readlink(), actual)
        self.assertEqual(hashlib.sha256(actual.read_bytes()).hexdigest(), digest)

    def test_worktree_and_command_overrides_prevent_writes(self) -> None:
        self.install()
        self.git("config", "extensions.worktreeConfig", "true")
        self.git("config", "--worktree", "core.hooksPath", "my-hooks")
        config = self.repo / ".git" / "config"
        before = config.read_bytes()
        self.assertIn("worktree scope", self.install("--check", expected=1))
        self.install("--force", expected=2)
        self.install("--uninstall", expected=2)
        self.assertEqual(config.read_bytes(), before)
        self.env.update(GIT_CONFIG_COUNT="1", GIT_CONFIG_KEY_0="core.hooksPath", GIT_CONFIG_VALUE_0="")
        self.assertIn("command scope", self.install("--check", expected=1))
        self.install("--force", expected=2)
        self.assertEqual(config.read_bytes(), before)

    def test_branch_conditional_hooks_in_sibling_worktree_are_preserved(self) -> None:
        self.git("add", ".")
        self.git("-c", "user.name=Hook Tests", "-c", "user.email=hooks@example.invalid",
                 "-c", "commit.gpgsign=false", "commit", "-qm", "Synthetic starter")
        sibling = self.base / "sibling checkout"
        self.git("worktree", "add", "-qb", "with-custom-hooks", str(sibling))
        (self.base / "custom.gitconfig").write_text("[core]\n\thooksPath = user-hooks\n", encoding="utf-8")
        self.global_config.write_text(
            '[includeIf "onbranch:with-custom-hooks"]\n\tpath = custom.gitconfig\n', encoding="utf-8",
        )
        config = self.repo / ".git" / "config"
        before = config.read_bytes()
        self.assertIn("another linked worktree", self.install(expected=2))
        self.assertEqual(config.read_bytes(), before)
        result = self.git("-C", str(sibling), "config", "--get", "core.hooksPath")
        self.assertEqual(result.stdout.rstrip("\n"), "user-hooks")

    def test_check_preserves_significant_trailing_newline_in_effective_directory(self) -> None:
        self.install()
        (self.repo / ".githooks\n").mkdir()
        self.git("config", "--local", "core.hooksPath", ".githooks\n")
        self.install("--check", expected=1)

    def test_local_include_is_preserved_even_with_force(self) -> None:
        included = self.repo / ".git" / "hooks-policy"
        included.write_text("[core]\n\thooksPath = user-hooks\n", encoding="utf-8")
        self.git("config", "--local", "include.path", "hooks-policy")
        config = self.repo / ".git" / "config"
        before = config.read_bytes()
        self.install("--force", expected=2)
        self.assertEqual(config.read_bytes(), before)

    def test_git_environment_cannot_redirect_installation_to_another_repository(self) -> None:
        foreign = self.base / "another repo"
        self.git("init", "--template=", str(foreign))
        config = foreign / ".git" / "config"
        before = config.read_bytes()
        self.env.update(GIT_DIR=str(foreign / ".git"), GIT_WORK_TREE=str(self.repo))
        self.assertIn("checkout-bound", self.install(expected=1))
        self.assertEqual(config.read_bytes(), before)

    def test_checkout_root_can_end_in_a_newline_without_redirecting_writes(self) -> None:
        foreign = self.repo
        self.repo = foreign.with_name(foreign.name + "\n")
        shutil.copytree(foreign, self.repo)
        config = foreign / ".git" / "config"
        before = config.read_bytes()
        self.install()
        self.assertEqual(config.read_bytes(), before)
        self.assertEqual(self.config("core.hooksPath"), ".githooks")

    def test_forced_uninstall_restores_empty_or_whitespace_path_exactly(self) -> None:
        for old_path in ("", "a path\nwith a trailing newline\n"):
            with self.subTest(old_path=old_path):
                self.git("config", "--local", "core.hooksPath", old_path)
                self.install(expected=2)
                self.install("--force")
                self.install("--uninstall")
                self.assertEqual(self.git("config", "--get", "core.hooksPath").stdout, old_path + "\n")
                self.assertIsNone(self.config("meridian.previousHooksPath"))

    def test_git_config_lock_failure_is_retryable(self) -> None:
        self.git("config", "--local", "core.hooksPath", "user-hooks")
        lock = self.repo / ".git" / "config.lock"
        lock.touch()
        self.install("--force", expected=1)
        self.assertEqual(self.config("core.hooksPath"), "user-hooks")
        self.assertIsNone(self.config("meridian.previousHooksPath"))
        lock.unlink()
        self.install("--force")
        self.install("--uninstall")
        self.assertEqual(self.config("core.hooksPath"), "user-hooks")

    @unittest.skipUnless(shutil.which("make"), "GNU Make is required for setup-dev")
    def test_make_setup_checks_before_writes_and_preserves_local_settings_on_repeat(self) -> None:
        shutil.copy2(REPO_ROOT / "Makefile", self.repo / "Makefile")
        shutil.copytree(REPO_ROOT / "make", self.repo / "make")
        create_config = Path("build/scripts/install/create-config.sh")
        (self.repo / create_config).parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(REPO_ROOT / create_config, self.repo / create_config)
        config_dir = self.repo / "config"
        config_dir.mkdir()
        (config_dir / "appsettings.sample.json").write_text('{"fixture":true}', encoding="utf-8")

        def setup(buildctl: str) -> subprocess.CompletedProcess[str]:
            return subprocess.run(
                ["make", "-j4", "setup-dev", f"BUILDCTL={buildctl}", "FORCE=0"],
                cwd=self.repo, env=self.env, capture_output=True, text=True, timeout=30,
            )

        failure = setup("false")
        self.assertEqual(failure.returncode, 2, failure.stdout + failure.stderr)
        self.assertIn("Checking prerequisites", failure.stdout)
        self.assertNotIn("Configuring hooks", failure.stdout)
        self.assertIsNone(self.config("core.hooksPath"))
        settings = config_dir / "appsettings.json"
        for path in (settings, self.repo / "data", self.repo / "logs"):
            self.assertFalse(path.exists())

        hook, digest = self.user_hook()
        refusal = setup("true")
        self.assertEqual(refusal.returncode, 2, refusal.stdout + refusal.stderr)
        self.assertIn("custom hooks would stop running", refusal.stderr)
        self.assertEqual(hashlib.sha256(hook.read_bytes()).hexdigest(), digest)
        self.assertFalse(settings.exists())
        hook.chmod(0o644)

        success = setup("true")
        self.assertEqual(success.returncode, 0, success.stdout + success.stderr)
        self.assertEqual(settings.read_text(encoding="utf-8"), '{"fixture":true}')
        settings.write_text('{"local":true}', encoding="utf-8")
        repeat = setup("true")
        self.assertEqual(repeat.returncode, 0, repeat.stdout + repeat.stderr)
        self.assertEqual(settings.read_text(encoding="utf-8"), '{"local":true}')
        self.assertEqual(self.config("core.hooksPath"), ".githooks")

    def test_check_detects_non_executable_tracked_hook(self) -> None:
        self.install()
        (self.repo / ".githooks" / "pre-push").chmod(0o644)
        self.assertIn("not executable: ", self.install("--check", expected=1))
        self.install()
        self.install("--check")

    def test_invalid_arguments_are_rejected_without_changes(self) -> None:
        self.install("--bogus", expected=2)
        self.install("--check", "--force", expected=2)
        self.install("--check", "--uninstall", expected=2)
        self.assertIsNone(self.config("core.hooksPath"))

    def test_missing_tracked_hook_fails_install_without_configuring(self) -> None:
        (self.repo / ".githooks" / "post-merge").unlink()
        self.assertIn("missing", self.install(expected=1))
        self.assertIsNone(self.config("core.hooksPath"))


if __name__ == "__main__":
    unittest.main()
