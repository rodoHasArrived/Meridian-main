import importlib.util
from contextlib import redirect_stderr, redirect_stdout
import io
import json
from pathlib import Path
import re
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("windows_ci_runner", ROOT / "build/scripts/ci/run-windows-ci-tests.py")
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class WindowsCiRunnerTests(unittest.TestCase):
    @staticmethod
    def write_result_fixture(directory):
        path = Path(directory) / "full_1.trx"
        path.write_text('''<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <TestDefinitions>
            <UnitTest id="theory"><TestMethod className="Example.WriterTests" name="Theory" /></UnitTest>
            <UnitTest id="fact"><TestMethod className="Example.OtherTests" name="Fact" /></UnitTest>
          </TestDefinitions>
          <Results>
            <UnitTestResult testId="theory" testName="Theory(1)" outcome="Passed" />
            <UnitTestResult testId="theory" testName="Theory(2)" outcome="Failed" />
            <UnitTestResult testId="theory" testName="Theory(3)" outcome="NotExecuted" />
            <UnitTestResult testId="fact" testName="Fact" outcome="Passed" />
            <UnitTestResult testId="missing" testName="Unresolved" outcome="Timeout" />
          </Results>
        </TestRun>''', encoding="utf-8")
        return path

    def test_class_outcomes_count_actual_theory_rows_and_preserve_all_outcomes(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            path = self.write_result_fixture(tmp)
            self.assertEqual(module.class_outcomes([str(path)]), {
                "Example.WriterTests": dict(passed=1, failed=1, skipped=1, other=0),
                "Example.OtherTests": dict(passed=1, failed=0, skipped=0, other=0),
                "<unresolved class>": dict(passed=0, failed=0, skipped=0, other=1),
            })

    def test_console_report_uses_only_the_same_collected_trx_evidence(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            self.write_result_fixture(tmp)
            evidence = module.runner.collect_trx(Path(tmp), "full")
            # An unrelated file left after collection must not become invented execution proof.
            (Path(tmp) / "full_stale.trx").write_text("not current evidence", encoding="utf-8")
            result = module.runner.TestResult("full", "tests.csproj", 1, [], evidence=evidence)
            output = io.StringIO()
            with redirect_stdout(output):
                module.print_class_outcomes([result])
            rows = [json.loads(line.split(": ", 1)[1]) for line in output.getvalue().splitlines()]
            writer = next(row for row in rows if row["class"] == "Example.WriterTests")
            self.assertEqual(writer, {
                "class": "Example.WriterTests", "passed": 1, "failed": 1, "skipped": 1, "other": 0, "total": 3
            })
            self.assertEqual(sum(row["total"] for row in rows), 5)
            self.assertEqual(result.exit_code, 1)

    def test_missing_invalid_or_changed_evidence_never_reports_class_success(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            path = self.write_result_fixture(tmp)
            evidence = module.runner.collect_trx(Path(tmp), "full")
            result = module.runner.TestResult("full", "tests.csproj", 1, [], evidence=evidence)
            original = path.read_text(encoding="utf-8")
            for content in ("<invalid", "<TestRun />", original.replace("Example.WriterTests", "Forged.WriterTests")):
                path.write_text(content, encoding="utf-8")
                output = io.StringIO()
                with redirect_stdout(output):
                    module.print_class_outcomes([result])
                self.assertIn("TRX class evidence unavailable [full]", output.getvalue())
                self.assertNotIn("TRX class outcomes", output.getvalue())
                self.assertEqual(result.exit_code, 1)
            output = io.StringIO()
            with redirect_stdout(output):
                module.print_class_outcomes([module.runner.TestResult("build-only", "tests.csproj", 0, [])])
            self.assertEqual(output.getvalue(), "")

    def test_default_run_skips_only_subset_slices_that_full_already_covers(self):
        roster = json.loads((ROOT / "build/ci/windows-test-slices.json").read_text(encoding="utf-8"))
        manual = {row["name"] for row in roster if row.get("automatic", True) is False}
        self.assertEqual(manual, {"dev-loop", "position-blotter-route", "operator-inbox-route"})
        full = next(row for row in roster if row["name"] == "full")
        for row in roster:
            if row["name"] in manual:
                # Positive-only filters in the same project as full: every test they select also
                # runs in full unless it is integration-tagged, which none of these filters target.
                self.assertEqual(row["project"], full["project"])
                self.assertNotIn("!", row["filter"])
                self.assertNotIn("Integration", row["filter"])
        self.assertEqual({p.name for p in module.selected_projects([])}, {"full", "supervisor", "setup"})
        # Manual dispatch can still name any of them.
        self.assertEqual([p.name for p in module.selected_projects(["dev-loop"])], ["dev-loop"])

    def test_every_existing_filter_and_windows_project_remains_selected(self):
        rows = {p.name: p for p in module.selected_projects(
            ["full", "dev-loop", "position-blotter-route", "operator-inbox-route", "supervisor", "setup"])}
        self.assertEqual(set(rows), {"full", "dev-loop", "position-blotter-route", "operator-inbox-route", "supervisor", "setup"})
        for name in ("position-blotter-route", "operator-inbox-route"):
            old = (ROOT / f"scripts/dev/validate-{name}.ps1").read_text(encoding="utf-8")
            self.assertEqual(rows[name].filter_expression, re.search(r'\[string\]\$Filter = "([^"]+)"', old)[1])
        self.assertEqual(rows["full"].filter_expression, "Category!=Integration&FullyQualifiedName!~Integration")
        self.assertEqual(rows["dev-loop"].filter_expression, "FullyQualifiedName~DesktopWorkflowScriptTests")
        self.assertEqual(rows["setup"].filter_expression, "")
        self.assertEqual({p.path for p in rows.values()}, set(module.runner.WINDOWS_ONLY_TEST_PROJECTS))

    def test_override_is_scoped_and_unknown_slice_is_rejected(self):
        with self.assertRaises(ValueError):
            module.selected_projects([], "FullyQualifiedName~Example")
        with self.assertRaises(ValueError):
            module.selected_projects(["missing"])
        self.assertEqual(module.selected_projects(["dev-loop"], "MyFilter")[0].filter_expression, "MyFilter")

    def test_build_once_precedes_all_slices_and_propagates_failures(self):
        calls = []
        def command(cmd, **kwargs):
            calls.append(cmd)
            return type("Completed", (), {"returncode": 0})()
        def test_slices(projects, **kwargs):
            self.assertEqual([c[1] for c in calls], ["restore", "build", "build-server"])
            self.assertIn("--no-restore", calls[1])
            # Parallel by default: no serial or compiler-server opt-outs on the build.
            self.assertIn("/m", calls[1])
            self.assertNotIn("/m:1", calls[1])
            self.assertNotIn("/p:UseSharedCompilation=false", calls[1])
            self.assertEqual(calls[2], ["dotnet", "build-server", "shutdown"])
            graph = json.loads(Path(calls[0][2]).read_text())["solution"]["projects"]
            self.assertEqual(len(graph), 3)
            self.assertEqual(len(projects), 3)
            self.assertEqual(kwargs["properties"], calls[0][3:])
            return [module.runner.TestResult(p.name, p.path, int(i == 1), ["dotnet", "test"])
                    for i, p in enumerate(projects)]
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, patch.object(sys, "argv", ["runner", "--results-dir", tmp]):
            with patch.object(module.platform, "system", return_value="Windows"), patch.object(module.subprocess, "run", side_effect=command), patch.object(module.runner, "run_tests", side_effect=test_slices):
                self.assertEqual(module.main(), 1)

    def test_serial_build_restores_one_project_at_a_time_without_compiler_server(self):
        calls = []
        def command(cmd, **kwargs):
            calls.append(cmd)
            return type("Completed", (), {"returncode": 0})()
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, \
                patch.object(sys, "argv", ["runner", "--results-dir", tmp, "--serial-build", "--build-only"]), \
                patch.object(module.platform, "system", return_value="Windows"), \
                patch.object(module.subprocess, "run", side_effect=command):
            self.assertEqual(module.main(), 0)
        self.assertEqual([c[1] for c in calls], ["restore", "build"])
        self.assertIn("/m:1", calls[1])
        self.assertIn("/p:UseSharedCompilation=false", calls[1])
        self.assertNotIn("/m:1", calls[0])

    def test_unicode_build_failure_tail_on_legacy_console_preserves_failure_and_utf8_log(self):
        failure = "Build failed: expected \u2193; caf\u00e9\n"
        calls = []

        def command(cmd, **kwargs):
            calls.append(cmd)
            if cmd[1] == "build":
                kwargs["stdout"].write(failure)
            return type("Completed", (), {"returncode": 7 if cmd[1] == "build" else 0})()

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, \
                patch.object(sys, "argv", ["runner", "--results-dir", tmp]), \
                patch.object(module.platform, "system", return_value="Windows"), \
                patch.object(module.subprocess, "run", side_effect=command), \
                patch.object(module.runner, "run_tests") as run_tests, \
                patch.dict(module.os.environ):
            raw_console = io.BytesIO()
            with io.TextIOWrapper(raw_console, encoding="cp1252", errors="strict") as console:
                with redirect_stderr(console), redirect_stdout(io.StringIO()):
                    self.assertEqual(module.main(), 1)
                console.flush()
                self.assertIn("Build failed: expected \\u2193; caf\u00e9", raw_console.getvalue().decode("cp1252"))
            run_tests.assert_not_called()
            self.assertEqual([cmd[1] for cmd in calls], ["restore", "build", "build-server"])
            self.assertIn(failure.encode("utf-8"), (Path(tmp) / "build.log").read_bytes())
            payload = json.loads((Path(tmp) / "summary.json").read_text(encoding="utf-8"))
            self.assertEqual([result["exit_code"] for result in payload["build_results"]], [0, 7])

    def test_automatic_paths_include_every_manual_slice_dependency(self):
        workflow = (ROOT / ".github/workflows/windows-desktop-build.yml").read_text()
        for path in ("scripts/dev/desktop-workflows.json", "scripts/dev/validate-position-blotter-route.ps1",
                     "scripts/dev/validate-operator-inbox-route.ps1", "tests/Meridian.Setup.Tests/**"):
            self.assertEqual(workflow.count(f'"{path}"'), 1)  # pull_request paths; main runs nightly
        # Manual WPF dev-loop and route dispatch lives in Targeted Test; the automatic lane above
        # still runs every slice, including dev-loop and both routes.
        for name in ("wpf-dev-validation.yml", "wpf-route-validation.yml"):
            self.assertFalse((ROOT / ".github/workflows" / name).exists())
        targeted = (ROOT / ".github/workflows/targeted-test.yml").read_text()
        self.assertNotIn("  pull_request:", targeted)
        self.assertNotIn("  push:", targeted)
        for script in ("validate-wpf-dev.ps1", "validate-position-blotter-route.ps1",
                       "validate-operator-inbox-route.ps1"):
            self.assertIn(f"scripts/dev/{script}", targeted)
