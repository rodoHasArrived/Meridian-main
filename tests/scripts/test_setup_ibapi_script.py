"""Exercise scripts/dev/setup-ibapi.ps1 against a fake TWS API layout in a throwaway repository.

The real SDK is licensed by Interactive Brokers and is never available to CI, so these tests cover
finding, version-checking and installing the SDK (with -SkipBuild/-Check), not the vendor build.
"""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT = REPO_ROOT / "scripts/dev/setup-ibapi.ps1"
PWSH = shutil.which("pwsh")
PROJECT = "source/CSharpClient/client/CSharpAPI.csproj"


@unittest.skipIf(PWSH is None or shutil.which("git") is None, "pwsh and git are required")
class SetupIbApiScriptTests(unittest.TestCase):
    def setUp(self):
        self.temp = Path(tempfile.mkdtemp(prefix="setup-ibapi-test-"))
        self.addCleanup(shutil.rmtree, self.temp, ignore_errors=True)
        self.repo = self.temp / "repo"
        (self.repo / "scripts/dev").mkdir(parents=True)
        shutil.copy2(SCRIPT, self.repo / "scripts/dev/setup-ibapi.ps1")
        (self.repo / ".gitignore").write_text("external/IBApi/\n", encoding="utf-8")
        subprocess.run(["git", "init", "-q", str(self.repo)], check=True)
        self.home = self.temp / "home"
        self.home.mkdir()

    def make_sdk(self, version: str | None = "10.30.01") -> Path:
        root = self.temp / "download" / "IBJts"
        client = root / PROJECT
        client.parent.mkdir(parents=True)
        client.write_text("<Project />", encoding="utf-8")
        (client.parent / "bin/Release").mkdir(parents=True)
        (client.parent / "bin/Release/CSharpAPI.dll").write_text("vendor build output", encoding="utf-8")
        if version is not None:
            (root / "API_VersionNum.txt").write_text(f"API_Version={version}\n", encoding="utf-8")
        return root

    def run_script(self, *args: str) -> subprocess.CompletedProcess[str]:
        env = dict(os.environ, HOME=str(self.home), NO_COLOR="1")
        return subprocess.run(
            [PWSH, "-NoProfile", "-NonInteractive", "-File", str(self.repo / "scripts/dev/setup-ibapi.ps1"), *args],
            capture_output=True,
            text=True,
            env=env,
            timeout=120,
        )

    @property
    def installed(self) -> Path:
        return self.repo / "external/IBApi/TWS API"

    def test_check_without_sdk_explains_how_to_download_and_fails(self):
        result = self.run_script("-Check")
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("No official TWS API SDK was found", result.stdout)
        self.assertFalse(self.installed.exists())

    def test_installs_sdk_from_zip_without_vendor_build_outputs(self):
        sdk = self.make_sdk()
        archive = self.temp / "twsapi.zip"
        with zipfile.ZipFile(archive, "w") as zf:
            for path in sdk.rglob("*"):
                zf.write(path, path.relative_to(sdk.parent))

        result = self.run_script("-SdkPath", str(archive), "-SkipBuild")

        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue((self.installed / PROJECT).is_file())
        self.assertFalse((self.installed / "source/CSharpClient/client/bin").exists())
        receipt = json.loads((self.repo / "external/IBApi/meridian-ibapi-install.json").read_text(encoding="utf-8-sig"))
        self.assertEqual(receipt["sdkVersion"], "10.30.01")
        status = subprocess.run(["git", "-C", str(self.repo), "status", "--porcelain", "external"], capture_output=True, text=True, check=True)
        self.assertEqual(status.stdout.strip(), "", "the installed SDK must stay git-ignored")

        check = self.run_script("-Check")
        self.assertEqual(check.returncode, 0, check.stdout + check.stderr)
        self.assertIn("Installed at", check.stdout)

    def test_refuses_sdk_older_than_supported_baseline(self):
        sdk = self.make_sdk(version="10.10.01")
        result = self.run_script("-SdkPath", str(sdk), "-SkipBuild")
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("older than the 10.19", result.stdout)
        self.assertFalse(self.installed.exists())

    def test_refuses_to_replace_installed_sdk_without_force(self):
        sdk = self.make_sdk()
        self.assertEqual(self.run_script("-SdkPath", str(sdk), "-SkipBuild").returncode, 0)

        again = self.run_script("-SdkPath", str(sdk), "-SkipBuild")
        self.assertEqual(again.returncode, 1)
        self.assertIn("-Force", again.stdout)

        forced = self.run_script("-SdkPath", str(sdk), "-SkipBuild", "-Force")
        self.assertEqual(forced.returncode, 0, forced.stdout + forced.stderr)

    def test_keeps_sdk_found_nested_inside_install_folder(self):
        # An IBJts folder extracted inside external/IBApi/TWS API is found by the recursive search
        # when -SdkPath is omitted; replacing the install folder would delete the SDK before copying it.
        nested = self.installed / "IBJts"
        project = nested / PROJECT
        project.parent.mkdir(parents=True)
        project.write_text("<Project />", encoding="utf-8")
        (nested / "API_VersionNum.txt").write_text("API_Version=10.30.01\n", encoding="utf-8")

        for args in (("-SkipBuild",), ("-SkipBuild", "-Force")):
            result = self.run_script(*args)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn("Already installed at", result.stdout)
            self.assertTrue(project.is_file(), "the SDK inside the install folder must not be deleted")

        check = self.run_script("-Check")
        self.assertEqual(check.returncode, 0, check.stdout + check.stderr)
        self.assertIn("Installed at", check.stdout)
        self.assertTrue(project.is_file())

    def test_refuses_source_that_contains_install_folder(self):
        sdk = self.make_sdk()
        self.repo = sdk
        (self.repo / "scripts/dev").mkdir(parents=True)
        shutil.copy2(SCRIPT, self.repo / "scripts/dev/setup-ibapi.ps1")
        (self.repo / ".gitignore").write_text("external/IBApi/\n", encoding="utf-8")
        subprocess.run(["git", "init", "-q", str(self.repo)], check=True)

        result = self.run_script("-SdkPath", str(sdk), "-SkipBuild", "-Force")

        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("contains the install folder", result.stdout)
        self.assertTrue((sdk / PROJECT).is_file())

    def test_refuses_to_install_when_folder_is_not_git_ignored(self):
        (self.repo / ".gitignore").write_text("", encoding="utf-8")
        sdk = self.make_sdk()
        result = self.run_script("-SdkPath", str(sdk), "-SkipBuild")
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertIn("not ignored by git", result.stdout)
        self.assertFalse(self.installed.exists())

    def test_points_msi_users_at_the_installed_folder(self):
        msi = self.temp / "tws-api.msi"
        msi.write_bytes(b"")
        result = self.run_script("-SdkPath", str(msi))
        self.assertEqual(result.returncode, 1)
        self.assertIn("Run it first", result.stdout)


if __name__ == "__main__":
    unittest.main()
