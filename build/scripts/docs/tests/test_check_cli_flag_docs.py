#!/usr/bin/env python3
"""Regression coverage for the documented Meridian CLI flag drift check."""

from __future__ import annotations

import importlib.util
import sys
import tempfile
import unittest
from pathlib import Path


MODULE_PATH = Path(__file__).resolve().parents[1] / "check-cli-flag-docs.py"
SPEC = importlib.util.spec_from_file_location("check_cli_flag_docs", MODULE_PATH)
assert SPEC is not None and SPEC.loader is not None
check = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = check
SPEC.loader.exec_module(check)


def _write(root: Path, relative: str, text: str) -> None:
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


class CheckCliFlagDocsTests(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)
        _write(
            self.root,
            "src/Meridian.Application/Commands/Example.cs",
            'var routes = new[] { "--backfill", "--backfill-symbols", "--seed-demo" };\n',
        )

    def tearDown(self) -> None:
        self._tmp.cleanup()

    def _run(self, doc: str) -> list[str]:
        _write(self.root, "docs/guide.md", doc)
        flags = check.collect_source_flags(self.root / "src")
        return [f.flag for f in check.scan(self.root, ["docs"], flags)]

    def test_removed_flag_in_dotnet_run_example_is_reported(self) -> None:
        findings = self._run(
            "```bash\n"
            "dotnet run --project src/Meridian/Meridian.csproj -- --backfill --backfill-symbols AAPL\n"
            "dotnet run --project src/Meridian/Meridian.csproj -- --recommend-providers\n"
            "```\n"
        )
        self.assertEqual(["--recommend-providers"], findings)

    def test_dotnet_driver_flags_before_separator_are_ignored(self) -> None:
        findings = self._run(
            "dotnet run --no-build -c Release --project src/Meridian/Meridian.csproj -- --seed-demo\n"
        )
        self.assertEqual([], findings)

    def test_installed_executable_examples_are_checked(self) -> None:
        findings = self._run("Run `Meridian --seed-demo` or `./Meridian --old-flag`.\n")
        self.assertEqual(["--old-flag"], findings)

    def test_other_projects_and_prose_flags_are_not_meridian_invocations(self) -> None:
        findings = self._run(
            "dotnet run --project src/Meridian.Mcp/Meridian.Mcp.csproj -- --transport stdio\n"
            "Use `npm run dev -- --fixture-mode` or pass `--some-option` to another tool.\n"
            "dotnet run --project src/Meridian/Meridian.csproj -- --help backfill\n"
        )
        self.assertEqual([], findings)

    def test_generated_and_evidence_trees_are_excluded(self) -> None:
        _write(
            self.root,
            "docs/generated/report.md",
            "dotnet run --project src/Meridian/Meridian.csproj -- --gone\n",
        )
        _write(
            self.root,
            "docs/testing/evidence/run/notes.md",
            "dotnet run --project src/Meridian/Meridian.csproj -- --gone\n",
        )
        self.assertEqual([], self._run("No commands here.\n"))

    def test_main_exit_codes(self) -> None:
        _write(self.root, "docs/ok.md", "Meridian --backfill\n")
        self.assertEqual(0, check.main(["--root", str(self.root), "--summary", "docs"]))
        _write(self.root, "docs/bad.md", "Meridian --nope\n")
        self.assertEqual(1, check.main(["--root", str(self.root), "--summary", "docs"]))
        empty = Path(self._tmp.name) / "empty"
        empty.mkdir()
        self.assertEqual(2, check.main(["--root", str(empty), "--summary"]))


if __name__ == "__main__":
    unittest.main()
