"""Exercise the strategy scaffold in an empty synthetic checkout."""

import argparse
import contextlib
import importlib.util
import io
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("strategy_scaffold", ROOT / "build/python/cli/strategy_scaffold.py")
scaffold = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(scaffold)


class StrategyScaffoldTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        for _, pattern in scaffold.OUTPUTS:
            (self.root / pattern).parent.mkdir(parents=True, exist_ok=True)

    def generate(self, identifier="sample-income", dry_run=False):
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            result = scaffold.cmd_scaffold(argparse.Namespace(identifier=identifier, dry_run=dry_run), self.root)
        return result, stdout.getvalue(), stderr.getvalue()

    def files(self):
        return [path for path in self.root.rglob("*") if path.is_file()]

    def test_preview_and_actual_output_are_identical_and_opt_in(self):
        result, planned, _ = self.generate(dry_run=True)
        self.assertEqual(result, 0)
        self.assertEqual(self.files(), [])
        result, output, _ = self.generate()
        self.assertEqual(result, 0)
        self.assertTrue(output.startswith(planned))
        self.assertCountEqual(planned.splitlines(), [path.relative_to(self.root).as_posix() for path in self.files()])
        self.assertEqual(len(self.files()), 4)
        contents = "\n".join(path.read_text(encoding="utf-8") for path in self.files())
        self.assertNotIn("@NAME@", contents)
        self.assertNotIn("@ID@", contents)
        self.assertIn("AddSampleIncomeStrategy", contents)
        self.assertIn('StrategyId: "synthetic-sample-income"', contents)
        self.assertIn("SupportedModes: [StrategyEngineRunMode.ReviewOnly]", contents)
        self.assertIn("StrategyDefinitionContractTests", contents)

    def test_real_designer_id_does_not_displace_an_existing_revision(self):
        result, _, _ = self.generate("options-payoff")
        self.assertEqual(result, 0)
        provider = next(path for path in self.files() if path.name.endswith("DefinitionProvider.cs"))
        self.assertIn('StrategyId: "synthetic-options-payoff"', provider.read_text(encoding="utf-8"))

    def test_invalid_ids_cannot_form_paths_or_source_code(self):
        for identifier in ("", "../tmp", "sample--foo", "x-", "Foo", "9foo", 'a"b', "x\n", "é", "a" * 57):
            with self.subTest(identifier=identifier):
                result, _, error = self.generate(identifier)
                self.assertNotEqual(result, 0)
                self.assertIn("lowercase", error)
                self.assertEqual(self.files(), [])

    def test_preexisting_late_output_prevents_any_writes_even_on_case_sensitive_hosts(self):
        guide = self.root / "docs/development/Strategy-Sample-Income.md"
        guide.write_text("retained", encoding="utf-8")
        result, _, error = self.generate()
        self.assertNotEqual(result, 0)
        self.assertIn("Refusing to replace", error)
        self.assertEqual(self.files(), [guide])
        self.assertEqual(guide.read_text(encoding="utf-8"), "retained")

    def test_an_interrupted_write_removes_only_files_owned_by_this_invocation(self):
        original = Path.open

        def fail_registration(path, mode="r", *args, **kwargs):
            if mode == "x" and path.name.endswith("Registration.cs"):
                with original(path, "x", encoding="utf-8") as stream:
                    stream.write("concurrent")
            return original(path, mode, *args, **kwargs)

        with mock.patch.object(Path, "open", fail_registration):
            result, _, _ = self.generate()
        self.assertNotEqual(result, 0)
        self.assertEqual(len(self.files()), 1)
        self.assertEqual(self.files()[0].read_text(encoding="utf-8"), "concurrent")

    def test_rollback_preserves_a_replacement_at_an_earlier_destination(self):
        original = Path.open

        def replace_then_fail(path, mode="r", *args, **kwargs):
            if mode == "x" and path.name.endswith("Registration.cs"):
                provider = next(self.root.rglob("*DefinitionProvider.cs"))
                replacement = self.root / "other"
                replacement.write_text("another writer", encoding="utf-8")
                replacement.replace(provider)
                raise OSError("interrupted")
            return original(path, mode, *args, **kwargs)

        with mock.patch.object(Path, "open", replace_then_fail):
            result, _, _ = self.generate()
        self.assertNotEqual(result, 0)
        self.assertEqual(len(self.files()), 1)
        self.assertEqual(self.files()[0].read_text(encoding="utf-8"), "another writer")

    def test_real_buildctl_preview(self):
        command = [sys.executable, str(ROOT / "build/python/cli/buildctl.py"), "scaffold-strategy", "preview-example", "--dry-run"]
        result = subprocess.run(command, capture_output=True, text=True, cwd=ROOT, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("PreviewExampleStrategyTests.cs", result.stdout)


if __name__ == "__main__":
    unittest.main()
