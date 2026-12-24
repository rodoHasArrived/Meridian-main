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
                create(target)
                self.assertEqual(paper_orders(target), accepts)

    @unittest.skipUnless(shutil.which("bash"), "bash is required")
    def test_shell_installer(self) -> None:
        def create(target: Path) -> None:
            subprocess.run(["bash", str(INSTALL / "create-config.sh"), str(SAMPLE), str(target)], check=True, capture_output=True)

        self.check(create)

    @unittest.skipUnless(shutil.which("bash"), "bash is required")
    def test_shell_installer_never_changes_an_existing_file(self) -> None:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as root:
            target = Path(root, "appsettings.json")
            target.write_text(REFUSES, encoding="utf-8")
            subprocess.run(["bash", str(INSTALL / "create-config.sh"), str(SAMPLE), str(target)], check=True, capture_output=True)
            self.assertEqual(target.read_text(encoding="utf-8"), REFUSES)

    @unittest.skipUnless(shutil.which("pwsh"), "PowerShell is required")
    def test_powershell_installers(self) -> None:
        script = (
            "param($helper, $sample, $target) $ErrorActionPreference = 'Stop'; . $helper; "
            "$text = ConvertTo-InstallationConfig -Content (Get-Content -LiteralPath $sample -Raw) -ConfigPath $target; "
            "Set-Content -LiteralPath $target -Value $text -Encoding UTF8 -NoNewline"
        )

        def create(target: Path) -> None:
            subprocess.run(
                ["pwsh", "-NoProfile", "-Command", f"& {{ {script} }} '{INSTALL / 'new-installation.ps1'}' '{SAMPLE}' '{target}'"],
                check=True,
                capture_output=True,
            )

        self.check(create)


if __name__ == "__main__":
    unittest.main()
