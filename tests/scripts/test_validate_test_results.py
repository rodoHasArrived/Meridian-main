import importlib.util
import json
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT_PATH = Path(__file__).resolve().parents[2] / "build" / "scripts" / "ci" / "validate-test-results.py"
SPEC = importlib.util.spec_from_file_location("validate_test_results", SCRIPT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MODULE)
sys.path.insert(0, str(SCRIPT_PATH.parent))
import test_evidence  # noqa: E402


class ValidateTestResultsTests(unittest.TestCase):
    def write_trx(self, root: Path, name: str, outcomes: list[tuple[str, str]]) -> None:
        results = "".join(
            f'<UnitTestResult testName="{test_name}" outcome="{outcome}" />'
            for test_name, outcome in outcomes
        )
        (root / name).write_text(
            f'<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>{results}</Results></TestRun>',
            encoding="utf-8",
        )

    def test_accepts_passing_required_suites(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary_directory:
            root = Path(temporary_directory)
            self.write_trx(root, "meridian-integrations.trx", [("api", "Passed")])
            self.write_trx(root, "direct-lending-integrations.trx", [("ledger", "Passed")])

            evidence = MODULE.collect_evidence(
                root,
                ["meridian-integrations", "direct-lending-integrations"],
            )

            self.assertTrue(evidence["certifiable"])
            self.assertEqual(MODULE.validation_errors(evidence), [])

    def test_rejects_failed_skipped_and_unknown_outcomes(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary_directory:
            root = Path(temporary_directory)
            self.write_trx(
                root,
                "certification.trx",
                [("pass", "Passed"), ("fail", "Failed"), ("skip", "NotExecuted"), ("unknown", "Timeout")],
            )

            evidence = MODULE.collect_evidence(root)
            errors = MODULE.validation_errors(evidence)

            self.assertFalse(evidence["certifiable"])
            self.assertEqual(evidence["totals"], {"passed": 1, "failed": 1, "skipped": 1, "other": 1})
            self.assertEqual(len(errors), 3)

    def test_rejects_required_suite_without_passing_result(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary_directory:
            root = Path(temporary_directory)
            self.write_trx(root, "meridian-integrations.trx", [("api", "Passed")])

            evidence = MODULE.collect_evidence(root, ["missing-suite"])

            self.assertFalse(evidence["certifiable"])
            self.assertIn("required TRX suite 'missing-suite' produced no passing tests", MODULE.validation_errors(evidence))

    def test_rejects_empty_results_directory(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary_directory:
            with self.assertRaisesRegex(ValueError, "produced no TRX files"):
                MODULE.collect_evidence(Path(temporary_directory))

    def test_rejects_zero_discovery_even_when_the_other_required_suite_passes(self):
        for empty_prefix in ("meridian-integrations", "direct-lending-integrations"):
            with self.subTest(empty_prefix=empty_prefix), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                root = Path(directory)
                prefixes = ["meridian-integrations", "direct-lending-integrations"]
                for prefix in prefixes:
                    self.write_trx(root, f"{prefix}.trx", [] if prefix == empty_prefix else [("api", "Passed")])
                evidence = MODULE.collect_evidence(root, prefixes)
                self.assertFalse(evidence["certifiable"])
                self.assertIn(f"required TRX suite '{empty_prefix}' produced no passing tests", MODULE.validation_errors(evidence))

    def test_rejects_zero_discovery_without_required_prefixes(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_trx(root, "empty.trx", [])
            evidence = MODULE.collect_evidence(root)
            self.assertFalse(evidence["certifiable"])
            self.assertIn("production certification executed no passing tests", MODULE.validation_errors(evidence))

    def test_rejects_empty_trx_beside_passing_trx_with_the_same_prefix(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_trx(root, "meridian-integrations_net10.trx", [("api", "Passed")])
            self.write_trx(root, "meridian-integrations_net11.trx", [])
            self.write_trx(root, "direct-lending-integrations_net10.trx", [("ledger", "Passed")])
            evidence = MODULE.collect_evidence(root, ["meridian-integrations", "direct-lending-integrations"])
            self.assertFalse(evidence["certifiable"])
            self.assertTrue(any("meridian-integrations_net11.trx' contains zero discovered tests" in error
                                for error in MODULE.validation_errors(evidence)))

    def test_cli_retains_failure_summary_for_missing_or_malformed_trx(self):
        for scenario in ("missing-directory", "empty-directory", "malformed-trx"):
            with self.subTest(scenario=scenario), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
                root = Path(directory)
                results = root / "results"
                if scenario != "missing-directory":
                    results.mkdir()
                if scenario == "malformed-trx":
                    (results / "ibapi-runtime-reconnect.trx").write_text("<TestRun>", encoding="utf-8")
                output = root / "evidence" / "test-evidence.json"

                result = subprocess.run(
                    [sys.executable, str(SCRIPT_PATH), "--results-dir", str(results),
                     "--require-trx-prefix", "ibapi-runtime-reconnect", "--output", str(output)],
                    capture_output=True, text=True, check=False,
                )

                self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
                evidence = json.loads(output.read_text(encoding="utf-8"))
                self.assertFalse(evidence["certifiable"])
                self.assertEqual(evidence["resultsDirectory"], results.as_posix())
                self.assertEqual(evidence["requiredTrxPrefixes"], ["ibapi-runtime-reconnect"])
                self.assertTrue(evidence["errors"])
                self.assertIn(evidence["errors"][0], result.stderr)

    def test_cli_retains_passing_evidence(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_trx(root, "ibapi-runtime-reconnect.trx", [("reconnect", "Passed")])
            output = root / "evidence" / "test-evidence.json"

            result = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--results-dir", str(root),
                 "--require-trx-prefix", "ibapi-runtime-reconnect", "--output", str(output)],
                capture_output=True, text=True, check=False,
            )

            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            evidence = json.loads(output.read_text(encoding="utf-8"))
            self.assertTrue(evidence["certifiable"])
            self.assertEqual(evidence["totals"], {"passed": 1, "failed": 0, "skipped": 0, "other": 0})



    def write_failed_trx(self, root: Path, name: str, failures: list[tuple[str, str]]) -> None:
        ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
        results = '<UnitTestResult testName="Ok" outcome="Passed" />' + "".join(
            f'<UnitTestResult testName="{test}" outcome="Failed"><Output><ErrorInfo>'
            f"<Message>{message}</Message><StackTrace>at X()</StackTrace></ErrorInfo></Output></UnitTestResult>"
            for test, message in failures)
        (root / name).write_text(f'<TestRun xmlns="{ns}"><Results>{results}</Results></TestRun>', encoding="utf-8")

    def test_evidence_names_failed_tests_with_their_first_message(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_failed_trx(root, "meridian-integrations-remainder_net10.trx",
                                  [("Ns.Store.Probe", "Expected null\n   but found UNREACHABLE")])

            evidence = MODULE.collect_evidence(root, ["meridian-integrations"])

            self.assertEqual(evidence["failedTests"], [{
                "test": "Ns.Store.Probe", "trx": "meridian-integrations-remainder_net10.trx",
                "message": "Expected null but found UNREACHABLE"}])

    def test_cli_annotates_and_summarizes_failed_tests_on_github(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_failed_trx(root, "demo-integrations.trx", [("Demo.Fails", "boom | 100%")])
            summary = root / "summary.md"
            env = dict(os.environ, GITHUB_ACTIONS="true", GITHUB_STEP_SUMMARY=str(summary))

            result = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--results-dir", str(root),
                 "--output", str(root / "evidence.json")],
                capture_output=True, text=True, check=False, env=env,
            )

            self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
            self.assertIn("::error title=Failed test%3A Demo.Fails::boom | 100%25 (demo-integrations.trx)",
                          result.stdout)
            self.assertIn("- failed: Demo.Fails (demo-integrations.trx): boom | 100%", result.stderr)
            self.assertIn("| Demo.Fails | demo-integrations.trx | boom \\| 100% |",
                          summary.read_text(encoding="utf-8"))

    def test_cli_does_not_emit_workflow_commands_outside_github(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_failed_trx(root, "demo-integrations.trx", [("Demo.Fails", "boom")])
            env = {k: v for k, v in os.environ.items() if k not in ("GITHUB_ACTIONS", "GITHUB_STEP_SUMMARY")}

            result = subprocess.run(
                [sys.executable, str(SCRIPT_PATH), "--results-dir", str(root),
                 "--output", str(root / "evidence.json")],
                capture_output=True, text=True, check=False, env=env,
            )

            self.assertEqual(result.returncode, 1)
            self.assertNotIn("::error", result.stdout + result.stderr)

    def test_annotations_escape_workflow_commands_and_cap_at_the_step_limit(self):
        failures = [{"test": f"T{i}, a:b", "trx": "x.trx", "message": "line\n::set-output name=x::y"}
                    for i in range(12)]

        lines = test_evidence.failed_test_annotations(failures, total=15)

        self.assertEqual(len(lines), test_evidence.ANNOTATION_LIMIT)
        self.assertTrue(all("\n" not in line for line in lines))
        self.assertEqual(lines[0], "::error title=Failed test%3A T0%2C a%3Ab::line%0A::set-output name=x::y (x.trx)")
        self.assertIn("6 more failed test(s)", lines[-1])

    def test_failed_test_reader_stops_at_its_limit(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
            root = Path(directory)
            self.write_failed_trx(root, "a.trx", [(f"T{i}", "m") for i in range(5)])

            self.assertEqual(len(test_evidence.failed_tests([root / "a.trx"], limit=3)), 3)
            markdown = test_evidence.failed_tests_markdown(
                test_evidence.failed_tests([root / "a.trx"], limit=3), total=5)
            self.assertIn("| … 2 more | | see TRX artifacts |", markdown)

if __name__ == "__main__":
    unittest.main()
