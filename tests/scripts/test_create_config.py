"""The installers accept paper orders only for a new installation (both shells, same scenarios)."""

from __future__ import annotations

import json
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
INSTALL = REPO / "build" / "scripts" / "install"
SAMPLE = REPO / "config" / "appsettings.sample.json"
REFUSES = '{ "Execution": { "Brokerage": { "BrokerFlows": { "paper": { "PaperOrderFlowEnabled": false } } } } }'

# name -> (files that exist beforehand, whether the created file accepts paper orders)
SCENARIOS: dict[str, tuple[dict[str, str], bool]] = {
    "new installation": ({}, True),
    "unrelated environment file": ({"config/appsettings.Production.json": '{ "DataRoot": "data" }'}, True),
    "last known good copy": ({"config/appsettings.json.last-known-good": "{}"}, False),
    "damaged copy": ({"config/appsettings.json.invalid-1.bak": "{"}, False),
    "backup": ({"config/appsettings.json.backup-20261224": "{}"}, False),
    "save record": ({"config/appsettings.json.runtime-revision.json": "{}"}, False),
    "environment file refuses": ({"config/appsettings.Production.json": REFUSES}, False),
    "file in the parent folder": ({"appsettings.json": "{}"}, False),
    "copy in the parent folder": ({"appsettings.json.last-known-good": "{}"}, False),
    "save record in the parent folder": ({"appsettings.json.runtime-revision.json": "{}"}, False),
    "start record": ({"config/appsettings.json.host-started": ""}, False),
    "start record in the data root": ({"data/.started-with-configuration": ""}, False),
    "environment file in the parent folder refuses": ({"appsettings.Production.json": REFUSES}, False),
    "environment file in the working folder refuses": ({"work/appsettings.Production.json": REFUSES}, False),
    "generated template in the parent folder": ({"appsettings.generated.json": REFUSES.replace("false", "true")}, True),
}


def paper_orders(path: Path) -> bool:
    values = re.findall(r'"PaperOrderFlowEnabled"\s*:\s*(true|false)', path.read_text(encoding="utf-8-sig"))
    assert len(values) == 1, values
    return json.loads(values[0])


class CreateConfigTests(unittest.TestCase):
    def check(self, create) -> None:
        for name, (files, accepts) in SCENARIOS.items():
            with self.subTest(name), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as root:
                for relative, content in files.items():
                    path = Path(root, relative)
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_text(content, encoding="utf-8")
                target = Path(root, "config", "appsettings.json")
                target.parent.mkdir(exist_ok=True)
                working = Path(root, "work")
                working.mkdir(exist_ok=True)
                create(target, working)
                self.assertEqual(paper_orders(target), accepts)

    @unittest.skipUnless(shutil.which("bash"), "bash is required")
    def test_shell_installer(self) -> None:
        def create(target: Path, working: Path) -> None:
            subprocess.run(
                ["bash", str(INSTALL / "create-config.sh"), str(SAMPLE), str(target)], cwd=working, check=True, capture_output=True
            )

        self.check(create)

    @unittest.skipUnless(shutil.which("bash"), "bash is required")
    def test_shell_installer_never_changes_an_existing_file(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as root:
            target = Path(root, "appsettings.json")
            target.write_text(REFUSES, encoding="utf-8")
            subprocess.run(["bash", str(INSTALL / "create-config.sh"), str(SAMPLE), str(target)], check=True, capture_output=True)
            self.assertEqual(target.read_text(encoding="utf-8"), REFUSES)

    @unittest.skipUnless(shutil.which("bash"), "bash is required")
    def test_install_script_stops_when_the_file_cannot_be_created(self) -> None:
        installer = (INSTALL / "install.sh").read_text(encoding="utf-8")
        setup = re.search(r"^setup_config\(\) \{\n.*?^\}\n", installer, re.MULTILINE | re.DOTALL)
        assert setup is not None
        script = "set -euo pipefail\nsuccess() { :; }\nwarn() { :; }\ninfo() { :; }\n" + setup.group() + "setup_config\necho continued\n"
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as root:
            helper = Path(root, "build/scripts/install/create-config.sh")
            helper.parent.mkdir(parents=True)
            helper.write_text("exit 1\n", encoding="utf-8")
            result = subprocess.run(["bash", "-c", script], cwd=root, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertNotIn("continued", result.stdout)

    def test_dev_container_uses_the_same_rule(self) -> None:
        container = (REPO / ".devcontainer" / "devcontainer.json").read_text(encoding="utf-8")
        self.assertIn("bash build/scripts/install/create-config.sh config/appsettings.sample.json config/appsettings.json", container)
        self.assertNotRegex(container, r"\bcp\b[^&]*appsettings\.sample\.json")

    @unittest.skipUnless(shutil.which("pwsh"), "PowerShell is required")
    def test_powershell_installers(self) -> None:
        script = (
            "param($helper, $sample, $target) $ErrorActionPreference = 'Stop'; . $helper; "
            "$text = ConvertTo-InstallationConfig -Content (Get-Content -LiteralPath $sample -Raw) -ConfigPath $target; "
            "Set-Content -LiteralPath $target -Value $text -Encoding UTF8 -NoNewline"
        )

        def create(target: Path, working: Path) -> None:
            subprocess.run(
                ["pwsh", "-NoProfile", "-Command", f"& {{ {script} }} '{INSTALL / 'new-installation.ps1'}' '{SAMPLE}' '{target}'"],
                cwd=working,
                check=True,
                capture_output=True,
            )

        self.check(create)


if __name__ == "__main__":
    unittest.main()
