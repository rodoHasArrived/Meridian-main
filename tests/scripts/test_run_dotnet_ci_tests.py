import importlib.util
import io
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
import xml.etree.ElementTree as ET
from concurrent.futures import ThreadPoolExecutor
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import patch

SCRIPT_PATH = Path(__file__).resolve().parents[2] / "build" / "scripts" / "ci" / "run-dotnet-ci-tests.py"
SPEC = importlib.util.spec_from_file_location("run_dotnet_ci_tests", SCRIPT_PATH)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)


class RunDotnetCiTestsTests(unittest.TestCase):
    @staticmethod
    def write_trx(command):
        if len(command) < 2 or command[1] != "test":
            return
        directory = Path(command[command.index("--results-directory") + 1])
        prefix = next(x.split("LogFilePrefix=")[1] for x in command if "LogFilePrefix=" in x)
        directory.mkdir(parents=True, exist_ok=True)
        (directory / f"{prefix}.trx").write_text('<TestRun><Results><UnitTestResult testName="Example" outcome="Passed"/></Results></TestRun>', encoding="utf-8")

    def run_projects(self, projects, results_dir, **kwargs):
        return MODULE.run_tests(
            projects, configuration="Release", test_filter="Category!=Integration&Category!=Performance",
            results_dir=Path(results_dir), dry_run=False, **kwargs,
        )

    def test_long_shards_start_first_but_results_keep_roster_order(self):
        projects = MODULE.parse_project_entries([])
        submitted = []
        class Executor:
            def __init__(self, **kwargs): pass
            def __enter__(self): return self
            def __exit__(self, *args): pass
            def map(self, fn, items):
                submitted.extend(p.name for p in items)
                return [MODULE.TestResult(p.name, p.path, 0, []) for p in items]
        with patch.object(MODULE, "ThreadPoolExecutor", Executor):
            results = MODULE.run_tests(projects, configuration="Release", test_filter="", results_dir=Path("unused"), dry_run=True, max_parallel=2)
        self.assertEqual(submitted[:4], [
            "core-ui-other", "core-ui-workstation-endpoints-map",
            "core-ui-workstation-endpoints", "core-ui-workstation-endpoints-a-c",
        ])
        self.assertCountEqual(submitted, [p.name for p in projects])
        self.assertEqual([r.name for r in results], [p.name for p in projects])

    def test_default_projects_are_used_when_no_overrides_are_supplied(self):
        projects = MODULE.parse_project_entries([])

        self.assertEqual(
            [project.name for project in projects],
            [
                "core-application",
                "core-ui-workstation-endpoints-map",
                "core-ui-workstation-endpoints-a-c",
                "core-ui-workstation-endpoints",
                "core-ui-other",
                "core-infrastructure",
                "core-storage",
                "core-data",
                "core-execution-strategy",
                "core-market-instruments",
                "core-platform-domain-root",
                "core-reporting",
                "storage-unit",
                "execution-unit",
                "contracts-unit",
                "core-unit",
                "demo",
                "rehearsal",
                "fsharp",
                "ui",
                "backtesting",
                "directlending",
                "fundstructure",
                "quantscript",
                "optimization",
                "connectivity-fix",
                "designmodules",
                "lifecycle",
                "core-remainder",
            ],
        )
        self.assertTrue(projects[0].filter_expression)
        self.assertTrue(projects[-1].filter_expression, "core-remainder must carry the catch-all filter")

    def test_duration_hints_name_only_default_shards(self):
        names = {project.name for project in MODULE.parse_project_entries([])}

        self.assertEqual(set(MODULE.SHARD_DURATION_HINTS) - names, set(), "a renamed shard must take its hint with it")

    def test_workstation_endpoint_shards_run_each_test_method_exactly_once(self):
        """Evaluate the generated filters the way VSTest does: '~' is contains, '&' binds before '|'."""
        prefix = f"FullyQualifiedName~{MODULE.WORKSTATION_ENDPOINTS_CLASS}"
        shards = [
            project for project in MODULE.parse_project_entries([])
            if project.path == MODULE.CORE_TEST_PROJECT_PATH and project.filter_expression.lstrip("(").startswith(prefix)
        ]
        self.assertEqual(
            [shard.name for shard in shards],
            [*(name for name, _ in MODULE.WORKSTATION_ENDPOINTS_SPLITS), "core-ui-workstation-endpoints"],
        )

        def matches(filter_expression, fully_qualified_name):
            python = re.sub(
                r"FullyQualifiedName(!?)~([A-Za-z0-9_.]+)",
                lambda term: f"({term.group(2)!r} {'not in' if term.group(1) else 'in'} name)",
                filter_expression,
            ).replace("&", " and ").replace("|", " or ")
            return eval(python, {"__builtins__": {}}, {"name": fully_qualified_name})

        methods = [
            "MapWorkstationEndpoints_FeatureCapabilities_ShouldExposeDescriptors",
            "MapWorkstationEndpoints_A", "AccountOversight_ClosePriceHistory", "BulkCasework_Assigns",
            "ClosePreparation_Plans", "ManualJournalLifecycle_Posts", "MapOther_Route", "OpenLotBackfill_Runs",
            "Zeta_NewlyAddedTest", "a_lowercase_name", "_LeadingUnderscore",
        ]
        owners = {
            method: [s.name for s in shards if matches(s.filter_expression, f"{MODULE.WORKSTATION_ENDPOINTS_CLASS}.{method}")]
            for method in methods
        }
        self.assertEqual({method: len(names) for method, names in owners.items()}, dict.fromkeys(methods, 1))
        self.assertEqual(owners["MapWorkstationEndpoints_A"], ["core-ui-workstation-endpoints-map"])
        self.assertEqual(owners["AccountOversight_ClosePriceHistory"], ["core-ui-workstation-endpoints-a-c"])
        self.assertEqual(owners["Zeta_NewlyAddedTest"], ["core-ui-workstation-endpoints"])
        # Other Ui classes stay in core-ui-other, whose exclusion is the whole class prefix.
        other = next(p for p in MODULE.parse_project_entries([]) if p.name == "core-ui-other")
        self.assertFalse(any(matches(s.filter_expression, "Meridian.Tests.Ui.StrategyDesignerWorkstationEndpointsTests.A") for s in shards))
        self.assertTrue(matches(other.filter_expression, "Meridian.Tests.Ui.StrategyDesignerWorkstationEndpointsTests.A"))
        self.assertFalse(matches(other.filter_expression, f"{MODULE.WORKSTATION_ENDPOINTS_CLASS}.Zeta_NewlyAddedTest"))

    def test_core_reporting_shard_includes_all_reporting_governance_tests(self):
        projects = MODULE.parse_project_entries([])
        reporting = next(project for project in projects if project.name == "core-reporting")

        self.assertEqual(reporting.filter_expression, "FullyQualifiedName~Meridian.Tests.Reporting")

    def test_core_remainder_filter_excludes_every_explicit_core_prefix(self):
        remainder = MODULE.build_core_remainder_filter(MODULE.DEFAULT_TEST_PROJECTS[:-1])

        self.assertTrue(remainder.startswith("FullyQualifiedName~Meridian.Tests&"))
        self.assertIn("FullyQualifiedName!~Meridian.Tests.Application", remainder)
        self.assertIn("FullyQualifiedName!~Meridian.Tests.Reporting", remainder)
        self.assertIn("FullyQualifiedName!~Meridian.Tests.Storage", remainder)
        # The core-ui-other shard's own negation term must not leak in as a positive prefix.
        self.assertNotIn("FullyQualifiedName!~FullyQualifiedName", remainder)
        # Prefixes from non-core projects (paths other than Meridian.Tests) are irrelevant.
        self.assertNotIn("Meridian.Ui.Tests", remainder)
        # A fragment inside an excluded namespace is already excluded by the shorter term.
        self.assertIn("FullyQualifiedName!~Meridian.Tests.Ui&", remainder)
        self.assertNotIn("WorkstationEndpointsTests", remainder)

    def test_verify_test_project_coverage_flags_unwired_projects(self):
        import tempfile

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            repo_root = Path(tmp)
            wired = repo_root / "tests" / "Meridian.Wired.Tests"
            unwired = repo_root / "tests" / "Meridian.Orphan.Tests"
            wired.mkdir(parents=True)
            unwired.mkdir(parents=True)
            (wired / "Meridian.Wired.Tests.csproj").write_text("<Project />", encoding="utf-8")
            (unwired / "Meridian.Orphan.Tests.csproj").write_text("<Project />", encoding="utf-8")

            projects = [MODULE.TestProject("wired", "tests/Meridian.Wired.Tests/Meridian.Wired.Tests.csproj")]

            missing = MODULE.verify_test_project_coverage(repo_root, projects)

            self.assertEqual(missing, ["tests/Meridian.Orphan.Tests/Meridian.Orphan.Tests.csproj"])

    def test_verify_test_project_coverage_accepts_current_repository_roster(self):
        repo_root = Path(__file__).resolve().parents[2]
        projects = MODULE.parse_project_entries([])

        missing = MODULE.verify_test_project_coverage(repo_root, projects)

        self.assertEqual(missing, [], "every tests/ project must be wired to the ubuntu or windows lane")

    def test_process_helper_is_classified_as_support_instead_of_a_test_project(self):
        helper_path = "tests/Meridian.ProcessTestHelper/Meridian.ProcessTestHelper.csproj"

        self.assertIn(helper_path, MODULE.SUPPORT_TEST_PROJECTS)
        self.assertNotIn(helper_path, {project[1] for project in MODULE.DEFAULT_TEST_PROJECTS})

    def test_build_dotnet_test_command_uses_ci_filter_and_trx_prefix(self):
        project = MODULE.TestProject("core", "tests/Meridian.Tests/Meridian.Tests.csproj")
        results_dir = Path("artifacts/test-results/dotnet")

        command = MODULE.build_dotnet_test_command(
            project,
            configuration="Release",
            test_filter="Category!=Integration&Category!=Performance",
            results_dir=results_dir,
        )

        self.assertEqual(command[:4], ["dotnet", "test", "tests/Meridian.Tests/Meridian.Tests.csproj", "-c"])
        self.assertIn("--no-restore", command)
        self.assertIn("--no-build", command)
        self.assertIn("Category!=Integration&Category!=Performance", command)
        self.assertIn("trx;LogFilePrefix=core", command)
        self.assertIn("/p:EnableWindowsTargeting=true", command)

    def test_build_dotnet_test_command_enables_blame_hang_timeout(self):
        project = MODULE.TestProject("core", "tests/Meridian.Tests/Meridian.Tests.csproj")
        results_dir = Path("artifacts/test-results/dotnet")

        command = MODULE.build_dotnet_test_command(
            project,
            configuration="Release",
            test_filter="Category!=Integration&Category!=Performance",
            results_dir=results_dir,
        )

        self.assertIn("--blame-hang", command)
        self.assertIn("--blame-hang-timeout", command)
        timeout_value = command[command.index("--blame-hang-timeout") + 1]
        self.assertEqual(timeout_value, "10m")

    def test_build_dotnet_build_command_uses_no_restore_and_windows_targeting(self):
        project = MODULE.TestProject("core", "tests/Meridian.Tests/Meridian.Tests.csproj")

        command = MODULE.build_dotnet_build_command(project, configuration="Release")

        self.assertEqual(command[:4], ["dotnet", "build", "tests/Meridian.Tests/Meridian.Tests.csproj", "-c"])
        self.assertIn("--no-restore", command)
        self.assertIn("/p:EnableWindowsTargeting=true", command)

    def test_unique_build_projects_deduplicates_sharded_project_paths(self):
        projects = MODULE.parse_project_entries([])

        unique_projects = MODULE.get_unique_build_projects(projects)

        self.assertEqual(
            [project.path for project in unique_projects].count("tests/Meridian.Tests/Meridian.Tests.csproj"),
            1,
        )
        self.assertLess(len(unique_projects), len(projects))

    def test_solution_filter_contains_exactly_default_roots_with_solution_relative_paths(self):
        projects = MODULE.parse_project_entries([])
        repo_root = SCRIPT_PATH.parents[3]
        with tempfile.TemporaryDirectory(prefix="meridian build results ", ignore_cleanup_errors=True) as tmp:
            filter_path = Path(tmp) / "custom results" / "test build.slnf"
            MODULE.write_build_solution_filter(projects, repo_root=repo_root, filter_path=filter_path)
            solution = json.loads(filter_path.read_text(encoding="utf-8"))["solution"]
            resolved_solution = (filter_path.parent / solution["path"]).resolve()
            self.assertEqual(resolved_solution, repo_root / "Meridian.sln")
            self.assertEqual(solution["projects"], [
                project.path.replace("/", "\\") for project in MODULE.get_unique_build_projects(projects)
            ])
            self.assertEqual(len(solution["projects"]), 17)
            self.assertTrue(all((resolved_solution.parent / path.replace("\\", "/")).is_file()
                                for path in solution["projects"]))

    def test_solution_filter_preserves_spaces_and_resolves_relative_results_directory(self):
        with tempfile.TemporaryDirectory(prefix="meridian repo ", ignore_cleanup_errors=True) as tmp:
            repo_root = Path(tmp) / "source tree"
            repo_root.mkdir()
            project_path = "tests/My Tests/My Tests.csproj"
            solution_entry = project_path.replace("/", "\\")
            (repo_root / "Meridian.sln").write_text(
                f'Project("{{type}}") = "My Tests", "{solution_entry}", "{{project}}"\nEndProject\n'
                '{project}.Release|Any CPU.ActiveCfg = Release|Any CPU\n'
                '{project}.Release|Any CPU.Build.0 = Release|Any CPU\n',
                encoding="utf-8",
            )
            projects = [MODULE.TestProject("my-tests", project_path)]
            absolute_filter = Path(tmp) / "nested results" / "build.slnf"
            # Exercise a relative --results-dir without changing the test process cwd.
            filter_path = Path(os.path.relpath(absolute_filter))
            MODULE.write_build_solution_filter(projects, repo_root=repo_root, filter_path=filter_path)
            solution = json.loads(filter_path.read_text(encoding="utf-8"))["solution"]
            self.assertFalse(Path(solution["path"]).is_absolute())
            self.assertEqual((filter_path.parent / solution["path"]).resolve(), repo_root / "Meridian.sln")
            self.assertEqual(solution["projects"], [solution_entry])

    def test_solution_filter_uses_absolute_solution_when_results_are_on_another_drive(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            filter_path = Path(tmp) / "build.slnf"
            with patch.object(MODULE.os.path, "relpath", side_effect=ValueError("different drives")):
                MODULE.write_build_solution_filter(
                    MODULE.parse_project_entries([]), repo_root=SCRIPT_PATH.parents[3], filter_path=filter_path,
                )
            solution = json.loads(filter_path.read_text(encoding="utf-8"))["solution"]
            self.assertEqual(Path(solution["path"]), SCRIPT_PATH.parents[3] / "Meridian.sln")

    def test_solution_filter_rejects_missing_roots_before_writing_filter(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            filter_path = Path(tmp) / "build.slnf"
            with self.assertRaisesRegex(ValueError, "missing from Meridian.sln"):
                MODULE.write_build_solution_filter(
                    [MODULE.TestProject("missing", "tests/Missing.csproj")],
                    repo_root=SCRIPT_PATH.parents[3], filter_path=filter_path,
                )
            self.assertFalse(filter_path.exists())

    def test_solution_filter_rejects_disabled_missing_or_remapped_release_builds(self):
        valid_mappings = {
            "ActiveCfg": "Release|Any CPU",
            "Build.0": "Release|Any CPU",
        }
        for invalid_mapping in valid_mappings:
            for value in (None, "Debug|Any CPU", "Release|x64"):
                with self.subTest(mapping=invalid_mapping, value=value), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
                    repo_root = Path(tmp)
                    mappings = valid_mappings | {invalid_mapping: value}
                    (repo_root / "Meridian.sln").write_text(
                        'Project("{type}") = "Tests", "tests\\Tests.csproj", "{project}"\nEndProject\n' +
                        "".join(f"{{project}}.Release|Any CPU.{name} = {target}\n"
                                for name, target in mappings.items() if target is not None),
                        encoding="utf-8",
                    )
                    filter_path = repo_root / "results" / "build.slnf"
                    with self.assertRaisesRegex(ValueError, "requires Release"):
                        MODULE.write_build_solution_filter(
                            [MODULE.TestProject("tests", "tests/Tests.csproj")],
                            repo_root=repo_root, filter_path=filter_path,
                        )
                    self.assertFalse(filter_path.exists())

    def test_build_dotnet_test_command_combines_project_filter(self):
        project = MODULE.TestProject(
            "core-application",
            "tests/Meridian.Tests/Meridian.Tests.csproj",
            "FullyQualifiedName~Meridian.Tests.Application",
        )
        results_dir = Path("artifacts/test-results/dotnet")

        command = MODULE.build_dotnet_test_command(
            project,
            configuration="Release",
            test_filter="Category!=Integration&Category!=Performance",
            results_dir=results_dir,
        )

        self.assertIn(
            "(Category!=Integration&Category!=Performance)&(FullyQualifiedName~Meridian.Tests.Application)",
            command,
        )
        self.assertIn("trx;LogFilePrefix=core-application", command)

    def test_project_override_does_not_apply_default_shards(self):
        projects = MODULE.parse_project_entries(["custom=tests/Custom.Tests/Custom.Tests.csproj"])

        self.assertEqual(len(projects), 1)
        self.assertEqual(projects[0].name, "custom")
        self.assertEqual(projects[0].path, "tests/Custom.Tests/Custom.Tests.csproj")
        self.assertIsNone(projects[0].filter_expression)

    def test_parallel_option_defaults_to_serial_and_can_be_set_by_environment_or_cli(self):
        with patch.dict(os.environ, {}, clear=True), patch.object(sys, "argv", [str(SCRIPT_PATH)]):
            self.assertEqual(MODULE.parse_args().max_parallel, 1)
        with patch.dict(os.environ, {"MERIDIAN_CI_TEST_MAX_PARALLEL": "2"}):
            with patch.object(sys, "argv", [str(SCRIPT_PATH)]):
                self.assertEqual(MODULE.parse_args().max_parallel, 2)
            with patch.object(sys, "argv", [str(SCRIPT_PATH), "--max-parallel", "3"]):
                self.assertEqual(MODULE.parse_args().max_parallel, 3)

    def test_invalid_parallel_values_fail_before_any_process_starts(self):
        for value in ("0", "-1", "1.5", "invalid", ""):
            with self.subTest(value=value), patch.object(MODULE.subprocess, "run") as run:
                with patch.dict(os.environ, {"MERIDIAN_CI_TEST_MAX_PARALLEL": value}):
                    with patch.object(sys, "argv", [str(SCRIPT_PATH)]), redirect_stderr(io.StringIO()):
                        with self.assertRaises(SystemExit) as exit_result:
                            MODULE.main()
                self.assertEqual(exit_result.exception.code, 2)
                run.assert_not_called()
        with patch.object(sys, "argv", [str(SCRIPT_PATH), "--max-parallel", "0"]):
            with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                MODULE.parse_args()

    def test_project_names_cannot_escape_or_share_shard_directories(self):
        for name in ("../outside", "a/b", "a\\b", ".", "..", "bad name", "CON", "lpt1", "-option", "a" * 65):
            with self.subTest(name=name), self.assertRaises(ValueError):
                MODULE.parse_project_entries([f"{name}=tests/Custom.Tests.csproj"])
        with self.assertRaises(ValueError):
            MODULE.parse_project_entries(["core=a.csproj", "CORE=b.csproj"])

    def test_two_shards_overlap_but_active_processes_never_exceed_limit(self):
        projects = [MODULE.TestProject(f"shard-{i}", f"tests/{i}.csproj") for i in range(6)]
        pair_started = threading.Barrier(2, timeout=10)
        lock = threading.Lock()
        active = 0
        peak_active = 0
        attempted = []

        def complete_shard(command, **kwargs):
            nonlocal active, peak_active
            with lock:
                active += 1
                peak_active = max(peak_active, active)
                attempted.append(command[2])
            try:
                pair_started.wait()
                self.write_trx(command)
                return subprocess.CompletedProcess(command, 0)
            finally:
                with lock:
                    active -= 1

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, patch.object(MODULE.subprocess, "run", side_effect=complete_shard):
            results = self.run_projects(projects, tmp, max_parallel=2)

        self.assertEqual(peak_active, 2)
        self.assertCountEqual(attempted, [project.path for project in projects])
        self.assertEqual([result.name for result in results], [project.name for project in projects])
        self.assertTrue(all(result.exit_code == 0 for result in results))

    def test_serial_default_waits_for_previous_process_to_exit(self):
        projects = [MODULE.TestProject("first", "tests/first.csproj"), MODULE.TestProject("second", "tests/second.csproj")]
        first_started = threading.Event()
        release_first = threading.Event()
        events = []

        def complete_shard(command, **kwargs):
            name = Path(command[2]).stem
            events.append(f"start:{name}")
            if name == "first":
                first_started.set()
                self.assertTrue(release_first.wait(10))
            events.append(f"finish:{name}")
            self.write_trx(command)
            return subprocess.CompletedProcess(command, 0)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, patch.object(MODULE.subprocess, "run", side_effect=complete_shard):
            with ThreadPoolExecutor(max_workers=1) as coordinator:
                future = coordinator.submit(self.run_projects, projects, tmp)
                try:
                    self.assertTrue(first_started.wait(10))
                    self.assertEqual(events, ["start:first"])
                finally:
                    release_first.set()
                results = future.result(timeout=10)

        self.assertEqual(events, ["start:first", "finish:first", "start:second", "finish:second"])
        self.assertEqual(len(results), 2)

    def test_failed_and_unlaunchable_shards_do_not_stop_remaining_shards_or_reorder_summary(self):
        projects = [MODULE.TestProject(name, f"tests/{name}.csproj") for name in ("slow", "failed", "unlaunchable", "last")]
        last_finished = threading.Event()
        completion_order = []

        def complete_shard(command, **kwargs):
            name = Path(command[2]).stem
            if name == "slow":
                self.assertTrue(last_finished.wait(10))
            if name == "unlaunchable":
                raise OSError("test executable missing")
            if name == "failed":
                kwargs["stdout"].write("assertion failed: expected complete ledger evidence\n")
            completion_order.append(name)
            if name == "last":
                last_finished.set()
            self.write_trx(command)
            return subprocess.CompletedProcess(command, 1 if name == "failed" else 0)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, patch.object(MODULE.subprocess, "run", side_effect=complete_shard):
            output = io.StringIO()
            with redirect_stdout(output):
                results = self.run_projects(projects, tmp, max_parallel=2)
            summary_output = Path(tmp) / "summary.md"
            json_output = Path(tmp) / "summary.json"
            MODULE.write_summaries(results, summary_output=summary_output, json_output=json_output)
            payload = json.loads(json_output.read_text(encoding="utf-8"))
            summary = summary_output.read_text(encoding="utf-8")
            self.assertEqual([result.exit_code for result in results], [0, 1, 127, 0])
            self.assertEqual([row["name"] for row in payload["results"]], [project.name for project in projects])
            self.assertEqual(payload["failed"], 2)
            self.assertIn("assertion failed: expected complete ledger evidence", output.getvalue())
            self.assertIn("test executable missing", output.getvalue())
            self.assertIn("test executable missing", Path(results[2].log_path).read_text(encoding="utf-8"))
            self.assertIn("Duration (s)", summary)
            self.assertTrue(all(row["duration_seconds"] >= 0 for row in payload["results"]))
            self.assertTrue(all(row["log_path"] for row in payload["results"]))
            self.assertNotIn("::group::", output.getvalue())
            self.assertNotIn("::endgroup::", output.getvalue())
        self.assertLess(completion_order.index("last"), completion_order.index("slow"))

    def test_real_children_inherit_environment_and_cwd_with_isolated_logs_results_and_temp(self):
        projects = [MODULE.TestProject(name, f"tests/{name}.csproj") for name in ("one", "two")]
        child_script = (
            "import json, os, pathlib, sys; "
            "temporary = pathlib.Path(os.environ['TMPDIR']); "
            "(temporary / 'shared-fixture-name').write_text(sys.argv[1]); "
            "print(json.dumps({'name': sys.argv[1], 'cwd': os.getcwd(), "
            "'inherited': os.environ['MERIDIAN_TEST_SENTINEL'], "
            "'tmp': [os.environ[key] for key in ('TMPDIR', 'TMP', 'TEMP')]}), flush=True); "
            "pathlib.Path(sys.argv[2]).write_text('<TestRun><Results><UnitTestResult testName=\"Example\" outcome=\"Passed\"/></Results></TestRun>'); "
            "print('stderr from ' + sys.argv[1], file=sys.stderr)"
        )
        result_directories = []

        def child_command(project, **kwargs):
            result_directories.append(kwargs["results_dir"])
            return [sys.executable, "-c", child_script, project.name, str(kwargs["results_dir"] / f"{project.name}.trx")]

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            with patch.dict(os.environ, {"MERIDIAN_TEST_SENTINEL": "preserved"}):
                parent_temps = {name: os.environ.get(name) for name in ("TMPDIR", "TMP", "TEMP")}
                with patch.object(MODULE, "build_dotnet_test_command", side_effect=child_command):
                    results = self.run_projects(projects, tmp, max_parallel=2)
                self.assertEqual({name: os.environ.get(name) for name in parent_temps}, parent_temps)
            temporary_dirs = []
            for result in results:
                self.assertEqual(result.exit_code, 0)
                self.assertGreater(result.duration_seconds, 0)
                lines = Path(result.log_path).read_text(encoding="utf-8").splitlines()
                observed = json.loads(next(line for line in lines if line.startswith('{"name":')))
                self.assertEqual(observed["name"], result.name)
                self.assertEqual(observed["cwd"], os.getcwd())
                self.assertEqual(observed["inherited"], "preserved")
                self.assertEqual(len(set(observed["tmp"])), 1)
                temporary_dir = Path(observed["tmp"][0])
                self.assertFalse(temporary_dir.exists(), "fixture temporary data must be removed after exit")
                self.assertFalse(temporary_dir.is_relative_to(Path(tmp)), "fixtures must stay outside uploaded results")
                temporary_dirs.append(temporary_dir)
                self.assertIn(f"stderr from {result.name}", lines)
                self.assertEqual(Path(result.log_path).parent, Path(tmp).resolve() / result.name)
            self.assertEqual(len(set(temporary_dirs)), 2)
            self.assertCountEqual(result_directories, [Path(tmp).resolve() / project.name for project in projects])

    def test_long_fixture_cleanup_preserves_normal_paths_for_child_processes(self):
        child_script = """
import json, os, pathlib, sys
pathlib.Path(sys.argv[1]).write_text('<TestRun><Results><UnitTestResult testName="Example" outcome="Passed"/></Results></TestRun>')
temporary = os.environ['TMPDIR']
assert not temporary.startswith('\\\\\\\\?\\\\'), temporary
target = pathlib.Path(temporary) / ('nested-' + 'x' * 100) / ('fixture-' + 'y' * 100) / 'evidence.json'
assert len(str(target)) > 260
native = str(target)
if os.name == 'nt':
    native = '\\\\\\\\?\\\\UNC\\\\' + native[2:] if native.startswith('\\\\\\\\') else '\\\\\\\\?\\\\' + native
target = pathlib.Path(native)
target.parent.mkdir(parents=True)
target.write_text('retained fixture')
print(json.dumps({'temporary': temporary}), flush=True)
"""
        project = MODULE.TestProject("long-path", "tests/long-path.csproj")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            with patch.object(MODULE, "build_dotnet_test_command", return_value=[sys.executable, "-c", child_script, str(Path(tmp) / "long-path" / "long-path.trx")]):
                result = self.run_projects([project], tmp)[0]
            self.assertEqual(result.exit_code, 0, Path(result.log_path).read_text(encoding="utf-8"))
            lines = Path(result.log_path).read_text(encoding="utf-8").splitlines()
            observed = json.loads(next(line for line in lines if line.startswith('{"temporary":')))
            self.assertFalse(Path(observed["temporary"]).exists(), "all fixture files must be removed")

    def test_noisy_failure_keeps_full_disk_log_but_only_prints_bounded_tail(self):
        project = MODULE.TestProject("noisy", "tests/noisy.csproj")

        def noisy_failure(command, **kwargs):
            self.assertEqual(kwargs["stderr"], subprocess.STDOUT)
            self.assertNotIn("capture_output", kwargs)
            self.assertNotIn("cwd", kwargs)
            kwargs["stdout"].write("x" * 100_000 + "\nfinal failure detail\n")
            self.write_trx(command)
            return subprocess.CompletedProcess(command, 1)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, patch.object(MODULE.subprocess, "run", side_effect=noisy_failure):
            output = io.StringIO()
            with redirect_stdout(output):
                results = self.run_projects([project], tmp, max_parallel=2)
            self.assertGreater(Path(results[0].log_path).stat().st_size, 100_000)
            self.assertLess(len(output.getvalue()), 18_000)
            self.assertIn("final failure detail", output.getvalue())

    def test_unicode_failure_tail_on_legacy_console_preserves_failure_and_runs_later_shards(self):
        projects = [MODULE.TestProject(name, f"tests/{name}.csproj") for name in ("failed", "later")]
        failure = "xUnit failure: expected \u2193 but found \u2191; caf\u00e9\n"
        attempted = []

        def complete(command, **kwargs):
            name = Path(command[2]).stem
            attempted.append(name)
            self.write_trx(command)
            if name == "failed":
                kwargs["stdout"].write(failure)
                directory = Path(command[command.index("--results-directory") + 1])
                for trx in directory.glob("*.trx"):
                    document = ET.parse(trx)
                    ET.SubElement(document.getroot().find("Results"), "UnitTestResult",
                                  testName="FailedExample", outcome="Failed")
                    document.write(trx, encoding="utf-8")
            return subprocess.CompletedProcess(command, 7 if name == "failed" else 0)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, \
                patch.object(MODULE.subprocess, "run", side_effect=complete):
            raw_console = io.BytesIO()
            with io.TextIOWrapper(raw_console, encoding="cp1252", errors="strict") as console:
                with redirect_stdout(console):
                    results = self.run_projects(projects, tmp)
                console.flush()
                displayed = raw_console.getvalue().decode("cp1252")
                self.assertEqual(console.errors, "strict", "the caller's console policy must remain unchanged")
                self.assertIn("expected \\u2193 but found \\u2191; caf\u00e9", displayed)
                self.assertIn("Finished later: passed", displayed)
            self.assertEqual(attempted, ["failed", "later"])
            self.assertEqual([result.exit_code for result in results], [7, 0])
            self.assertEqual([result.status for result in results], ["failed", "passed"])
            self.assertEqual(results[0].evidence["counts"]["failed"], 1)
            self.assertIn(failure.encode("utf-8"), Path(results[0].log_path).read_bytes())
            summary = Path(tmp) / "summary.json"
            MODULE.write_summaries(results, summary_output=Path(tmp) / "summary.md", json_output=summary)
            payload = json.loads(summary.read_text(encoding="utf-8"))
            self.assertEqual(payload["failed"], 1)
            self.assertEqual([result["exit_code"] for result in payload["results"]], [7, 0])

    def test_failed_tests_are_annotated_on_github_and_named_in_the_summary(self):
        projects = [MODULE.TestProject(name, f"tests/{name}.csproj") for name in ("first", "second")]

        def complete(command, **kwargs):
            self.write_trx(command)
            directory = Path(command[command.index("--results-directory") + 1])
            for trx in directory.glob("*.trx"):
                document = ET.parse(trx)
                results = document.getroot().find("Results")
                for index in range(8):
                    failed = ET.SubElement(results, "UnitTestResult", testName=f"{Path(command[2]).stem}.T{index}",
                                           outcome="Failed")
                    ET.SubElement(ET.SubElement(ET.SubElement(failed, "Output"), "ErrorInfo"),
                                  "Message").text = "Expected 1.00 but found 0.99"
                document.write(trx, encoding="utf-8")
            return subprocess.CompletedProcess(command, 1)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, \
                patch.object(MODULE.subprocess, "run", side_effect=complete), \
                patch.dict(os.environ, {"GITHUB_ACTIONS": "true"}):
            output = io.StringIO()
            with redirect_stdout(output):
                results = self.run_projects(projects, tmp)
            annotations = [line for line in output.getvalue().splitlines() if line.startswith("::error")]
            # GitHub keeps ten error annotations per step, shared by every shard; the tenth
            # points to the summary once failures overflow.
            self.assertEqual(len(annotations), 10)
            self.assertTrue(annotations[-1].startswith("::error title=More failed tests::7 more"))
            self.assertIn("::error title=Failed test%3A first.T0::Expected 1.00 but found 0.99 (first.trx)",
                          annotations)
            summary = Path(tmp) / "summary.md"
            MODULE.write_summaries(results, summary_output=summary, json_output=Path(tmp) / "summary.json")
            text = summary.read_text(encoding="utf-8")
            self.assertIn("#### Failed tests", text)
            self.assertIn("| second.T7 | second/second.trx | Expected 1.00 but found 0.99 |", text)
            payload = json.loads((Path(tmp) / "summary.json").read_text(encoding="utf-8"))
            self.assertEqual(len(payload["results"][0]["evidence"]["failedTests"]), 8)

    def test_default_build_unicode_failure_preserves_log_and_exit_code_for_console_encodings(self):
        failure = "Build failed: expected \u2193; caf\u00e9\n"

        def fail(command, **kwargs):
            kwargs["stdout"].write(failure)
            return subprocess.CompletedProcess(command, 7)

        for encoding in ("cp1252", "utf-8"):
            with self.subTest(encoding=encoding), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, \
                    patch.object(MODULE.subprocess, "run", side_effect=fail):
                raw_console = io.BytesIO()
                with io.TextIOWrapper(raw_console, encoding=encoding, errors="strict") as console:
                    with redirect_stdout(console):
                        result = MODULE.run_default_build(
                            MODULE.parse_project_entries([]), repo_root=SCRIPT_PATH.parents[3],
                            configuration="Release", results_dir=Path(tmp), dry_run=False)
                    console.flush()
                    displayed = raw_console.getvalue().decode(encoding)
                    self.assertIn("Build failed: expected " + ("\\u2193" if encoding == "cp1252" else "\u2193")
                                  + "; caf\u00e9", displayed)
                self.assertEqual(result.exit_code, 7)
                self.assertEqual(result.status, "failed")
                self.assertIn(failure.encode("utf-8"), Path(result.log_path).read_bytes())

    def test_parallel_default_roster_preserves_every_filter_timeout_and_result_directory(self):
        projects = MODULE.parse_project_entries([])
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            results = MODULE.run_tests(
                projects, configuration="Release", test_filter="Category!=Integration&Category!=Performance",
                results_dir=Path(tmp), dry_run=True, max_parallel=2,
            )
            for project, result in zip(projects, results, strict=True):
                command = result.command
                self.assertEqual(command[command.index("--filter") + 1], MODULE.combine_filters(
                    "Category!=Integration&Category!=Performance", project.filter_expression,
                ))
                self.assertEqual(command[command.index("--blame-hang-timeout") + 1], "10m")
                self.assertIn("--no-build", command)
                self.assertIn("--no-restore", command)
                self.assertEqual(Path(command[command.index("--results-directory") + 1]), Path(tmp).resolve() / project.name)
            self.assertEqual(len(results), len(projects))

    def test_builds_complete_serially_once_per_project_before_any_parallel_tests_start(self):
        projects = [MODULE.TestProject("one", "tests/shared.csproj"), MODULE.TestProject("two", "tests/shared.csproj"),
                    MODULE.TestProject("other", "tests/other.csproj")]
        events = []

        def complete(command, **kwargs):
            events.append((command[1], command[2]))
            self.write_trx(command)
            return subprocess.CompletedProcess(command, 0)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=["custom=tests/shared.csproj"], max_parallel=2)
            with patch.object(MODULE, "parse_args", return_value=args), patch.object(MODULE, "parse_project_entries", return_value=projects):
                with patch.object(MODULE.subprocess, "run", side_effect=complete):
                    self.assertEqual(MODULE.main(), 0)
        self.assertEqual(events[:2], [("build", "tests/shared.csproj"), ("build", "tests/other.csproj")])
        self.assertTrue(all(kind == "test" for kind, _ in events[2:]))
        self.assertEqual(len(events), 5)

    def test_default_roster_builds_once_before_every_unchanged_parallel_test_slice(self):
        projects = MODULE.parse_project_entries([])
        commands = []

        def complete(command, **kwargs):
            commands.append(command)
            self.write_trx(command)
            return subprocess.CompletedProcess(command, 0)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=[])
            with patch.object(MODULE, "parse_args", return_value=args):
                with patch.object(MODULE.subprocess, "run", side_effect=complete):
                    with patch.object(MODULE, "run_tests", wraps=MODULE.run_tests) as tests:
                        self.assertEqual(MODULE.main(), 0)
            self.assertEqual(tests.call_args.kwargs["max_parallel"], 2)
            filter_path = Path(args.results_dir).resolve() / "ci-dotnet-test-build.slnf"
            self.assertEqual(commands[0], [
                "dotnet", "build", str(filter_path), "-c", "Release", "--no-restore",
                "/p:EnableWindowsTargeting=true",
            ])
            self.assertEqual(len(commands), 1 + len(projects))
            expected = [MODULE.build_dotnet_test_command(
                project, configuration="Release", test_filter=args.filter,
                results_dir=Path(args.results_dir).resolve() / project.name,
            ) for project in projects]
            self.assertCountEqual(commands[1:], expected)
            payload = json.loads(Path(args.json_output).read_text(encoding="utf-8"))
            self.assertEqual(payload["total"], len(projects))
            self.assertEqual(payload["passed"], len(projects))
            self.assertEqual([row["name"] for row in payload["results"]], [p.name for p in projects])
            self.assertEqual(len(payload["build_results"]), 1)
            build = payload["build_results"][0]
            self.assertEqual(build["status"], "passed")
            self.assertGreaterEqual(build["duration_seconds"], 0)
            self.assertEqual(Path(build["log_path"]), filter_path.parent / "dotnet-build.log")
            self.assertTrue(Path(build["log_path"]).is_file())
            self.assertIn("Build evidence", Path(args.summary_output).read_text(encoding="utf-8"))

    def test_default_group_failure_keeps_original_failure_after_all_diagnostic_builds_pass(self):
        projects = MODULE.parse_project_entries([])
        roots = MODULE.get_unique_build_projects(projects)
        for failure in (7, OSError("dotnet executable missing")):
            with self.subTest(failure=failure), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
                args = self.main_args(tmp, project=[])
                commands = []

                def complete(command, **kwargs):
                    commands.append(command)
                    if command[2].endswith(".slnf"):
                        if isinstance(failure, OSError):
                            raise failure
                        kwargs["stdout"].write("group build failure evidence\n")
                        self.write_trx(command)
                        return subprocess.CompletedProcess(command, failure)
                    self.write_trx(command)
                    return subprocess.CompletedProcess(command, 0)

                with patch.object(MODULE, "parse_args", return_value=args):
                    with patch.object(MODULE.subprocess, "run", side_effect=complete):
                        with patch.object(MODULE, "run_tests") as tests, redirect_stderr(io.StringIO()):
                            self.assertEqual(MODULE.main(), 1)
                tests.assert_not_called()
                self.assertEqual([command[2] for command in commands[1:]], [root.path for root in roots])
                self.assertTrue(all(command[1] == "build" for command in commands))
                payload = json.loads(Path(args.json_output).read_text(encoding="utf-8"))
                self.assertEqual(payload["total"], 1 + len(roots))
                self.assertEqual(payload["failed"], 1)
                self.assertEqual(payload["results"][0]["exit_code"], 127 if isinstance(failure, OSError) else failure)
                self.assertTrue(all(result["exit_code"] == 0 for result in payload["results"][1:]))
                log = Path(payload["results"][0]["log_path"]).read_text(encoding="utf-8")
                self.assertIn(str(failure) if isinstance(failure, OSError) else "group build failure evidence", log)

    def test_default_non_release_configuration_builds_serially_without_solution_filter(self):
        projects = MODULE.parse_project_entries([])
        roots = MODULE.get_unique_build_projects(projects)
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=[])
            args.configuration = "CustomConfiguration"
            with patch.object(MODULE, "parse_args", return_value=args):
                with patch.object(MODULE, "write_build_solution_filter") as write_filter:
                    with patch.object(MODULE.subprocess, "run", side_effect=lambda command, **kw: (self.write_trx(command), subprocess.CompletedProcess(command, 0))[1]) as run:
                        self.assertEqual(MODULE.main(), 0)
            write_filter.assert_not_called()
            commands = [call.args[0] for call in run.call_args_list]
            self.assertEqual([command[2] for command in commands[:len(roots)]], [root.path for root in roots])
            self.assertTrue(all(command[1] == "build" for command in commands[:len(roots)]))
            self.assertTrue(all(command[1] == "test" for command in commands[len(roots):]))
            self.assertEqual(len(commands), len(roots) + len(projects))
            self.assertTrue(all(command[command.index("-c") + 1] == args.configuration for command in commands))

    def test_invalid_release_mapping_retains_failure_after_serial_diagnostics_and_never_tests(self):
        roots = MODULE.get_unique_build_projects(MODULE.parse_project_entries([]))
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=[])
            with patch.object(MODULE, "parse_args", return_value=args):
                with patch.object(MODULE, "write_build_solution_filter", side_effect=ValueError("invalid Release mapping")):
                    with patch.object(MODULE.subprocess, "run", side_effect=lambda command, **kw: (self.write_trx(command), subprocess.CompletedProcess(command, 0))[1]) as run:
                        with patch.object(MODULE, "run_tests") as tests, redirect_stderr(io.StringIO()):
                            self.assertEqual(MODULE.main(), 1)
            tests.assert_not_called()
            self.assertEqual([call.args[0][2] for call in run.call_args_list], [root.path for root in roots])
            payload = json.loads(Path(args.json_output).read_text(encoding="utf-8"))
            self.assertEqual(payload["total"], len(roots) + 1)
            self.assertEqual(payload["failed"], 1)
            self.assertEqual(payload["results"][0]["exit_code"], 127)
            self.assertIn("invalid Release mapping", Path(payload["results"][0]["log_path"]).read_text(encoding="utf-8"))

    def test_default_group_and_diagnostic_launch_failures_attempt_all_builds_and_never_tests(self):
        roots = MODULE.get_unique_build_projects(MODULE.parse_project_entries([]))
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=[])
            with patch.object(MODULE, "parse_args", return_value=args):
                with patch.object(MODULE.subprocess, "run", side_effect=OSError("dotnet missing")) as run:
                    with patch.object(MODULE, "run_tests") as tests, redirect_stderr(io.StringIO()):
                        self.assertEqual(MODULE.main(), 1)
            tests.assert_not_called()
            self.assertEqual(run.call_count, len(roots) + 1)
            payload = json.loads(Path(args.json_output).read_text(encoding="utf-8"))
            self.assertEqual(payload["failed"], len(roots) + 1)
            self.assertTrue(all(result["exit_code"] == 127 for result in payload["results"]))

    def test_default_build_filter_error_produces_failed_result_and_evidence_without_launch(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            with patch.object(MODULE.subprocess, "run") as run:
                result = MODULE.run_default_build(
                    [MODULE.TestProject("missing", "tests/Missing.csproj")],
                    repo_root=SCRIPT_PATH.parents[3], configuration="Release", results_dir=Path(tmp), dry_run=False,
                )
            run.assert_not_called()
            self.assertEqual(result.exit_code, 127)
            self.assertIn("missing from Meridian.sln", Path(result.log_path).read_text(encoding="utf-8"))

    def test_noisy_group_failure_keeps_full_log_and_prints_only_bounded_tail(self):
        def noisy_failure(command, **kwargs):
            self.assertEqual(kwargs["stderr"], subprocess.STDOUT)
            self.assertNotIn("capture_output", kwargs)
            self.assertNotIn("cwd", kwargs)
            kwargs["stdout"].write("x" * 100_000 + "\nlast build error\n")
            self.write_trx(command)
            return subprocess.CompletedProcess(command, 1)

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp, patch.object(MODULE.subprocess, "run", side_effect=noisy_failure):
            output = io.StringIO()
            with redirect_stdout(output):
                result = MODULE.run_default_build(
                    MODULE.parse_project_entries([]), repo_root=SCRIPT_PATH.parents[3],
                    configuration="Release", results_dir=Path(tmp), dry_run=False,
                )
            self.assertGreater(Path(result.log_path).stat().st_size, 100_000)
            self.assertLess(len(output.getvalue()), 18_000)
            self.assertIn("last build error", output.getvalue())

    def test_default_dry_run_writes_filter_log_and_all_test_evidence_without_processes(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=[])
            args.dry_run = True
            with patch.object(MODULE, "parse_args", return_value=args):
                with patch.object(MODULE.subprocess, "run") as run:
                    self.assertEqual(MODULE.main(), 0)
            run.assert_not_called()
            payload = json.loads(Path(args.json_output).read_text(encoding="utf-8"))
            self.assertEqual(payload["total"], len(MODULE.DEFAULT_TEST_PROJECTS))
            build = payload["build_results"][0]
            self.assertTrue(Path(build["path"]).is_file())
            self.assertTrue(Path(build["log_path"]).is_file())
            self.assertTrue(all(Path(result["log_path"]).is_file() for result in payload["results"]))

    def main_args(self, tmp, *, project, max_parallel=2):
        return MODULE.argparse.Namespace(
            project=project, configuration="Release", filter="Category!=Integration&Category!=Performance",
            results_dir=str(Path(tmp) / "results"), summary_output=str(Path(tmp) / "summary.md"),
            json_output=str(Path(tmp) / "summary.json"), dry_run=False, max_parallel=max_parallel,
        )

    def test_build_failure_or_launch_error_attempts_remaining_builds_and_prevents_tests(self):
        for first_result in (1, OSError("dotnet missing")):
            with self.subTest(first_result=first_result), tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
                args = self.main_args(tmp, project=["first=tests/first.csproj", "second=tests/second.csproj"])
                def complete(command, **kwargs):
                    if command[2] == "tests/first.csproj":
                        if isinstance(first_result, OSError):
                            raise first_result
                        self.write_trx(command)
                        return subprocess.CompletedProcess(command, first_result)
                    self.write_trx(command)
                    return subprocess.CompletedProcess(command, 0)
                with patch.object(MODULE, "parse_args", return_value=args), patch.object(MODULE.subprocess, "run", side_effect=complete) as run:
                    with patch.object(MODULE, "run_tests") as tests, redirect_stderr(io.StringIO()):
                        self.assertEqual(MODULE.main(), 1)
                    tests.assert_not_called()
                self.assertEqual(run.call_count, 2)
                payload = json.loads(Path(args.json_output).read_text(encoding="utf-8"))
                self.assertEqual(payload["failed"], 1)
                self.assertEqual(payload["total"], 2)

    def test_unwired_project_stops_default_run_before_builds_or_tests(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            args = self.main_args(tmp, project=[])
            with patch.object(MODULE, "parse_args", return_value=args):
                with patch.object(MODULE, "verify_test_project_coverage", return_value=["tests/Orphan.csproj"]):
                    with patch.object(MODULE, "write_build_solution_filter") as write_filter:
                        with patch.object(MODULE.subprocess, "run") as run, redirect_stderr(io.StringIO()):
                            self.assertEqual(MODULE.main(), 2)
                    write_filter.assert_not_called()
                    run.assert_not_called()

    def test_summary_reproduction_command_preserves_shell_sensitive_arguments(self):
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            root = Path(tmp)
            probe = root / "argv probe.py"
            probe.write_text("import json, sys\nprint(json.dumps(sys.argv[1:]))\n", encoding="utf-8")
            arguments = ["--filter", "(Category!=Integration)&(Name~One|Name~Two)",
                         "--logger", "trx;LogFilePrefix=core", "a path/O'Brien/$HOME"]
            result = MODULE.TestResult("probe", str(probe), 0, [sys.executable, str(probe), *arguments])
            summary_path = root / "summary.md"
            MODULE.write_summaries([result], summary_output=summary_path, json_output=root / "summary.json")
            summary = summary_path.read_text(encoding="utf-8")
            shell = "powershell" if os.name == "nt" else "sh"
            command = summary.split(f"```{shell}\n", 1)[1].split("\n```", 1)[0]
            launcher = ([shutil.which("pwsh") or "powershell", "-NoProfile", "-NonInteractive", "-Command"]
                        if os.name == "nt" else ["sh", "-c"])
            completed = subprocess.run([*launcher, command], capture_output=True, text=True, check=True)
            self.assertEqual(json.loads(completed.stdout), arguments)

    def test_write_summaries_records_all_project_statuses(self):
        with self.subTest("summary output"):
            tmp_path = Path("artifacts/test-results/unit-summary")
            tmp_path.mkdir(parents=True, exist_ok=True)
            summary_output = tmp_path / "summary.md"
            json_output = tmp_path / "summary.json"

            results = [
                MODULE.TestResult("core", "tests/Meridian.Tests/Meridian.Tests.csproj", 0, ["dotnet", "test"]),
                MODULE.TestResult("ui", "tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj", 1, ["dotnet", "test"]),
            ]

            MODULE.write_summaries(results, summary_output=summary_output, json_output=json_output)

            payload = json.loads(json_output.read_text(encoding="utf-8"))
            self.assertEqual(payload["total"], 2)
            self.assertEqual(payload["passed"], 1)
            self.assertEqual(payload["failed"], 1)
            summary = summary_output.read_text(encoding="utf-8")
            self.assertIn("tests/Meridian.Tests/Meridian.Tests.csproj", summary)
            self.assertIn("tests/Meridian.Ui.Tests/Meridian.Ui.Tests.csproj", summary)
            self.assertIn("❌ failed", summary)


class ExtractedDemoProjectTests(unittest.TestCase):
    REPO = Path(__file__).resolve().parents[2]
    PROJECT_PATH = "tests/Meridian.Demo.Tests/Meridian.Demo.Tests.csproj"

    def test_demo_project_runs_every_test_without_building_the_monolithic_test_project(self):
        projects = MODULE.parse_project_entries([])
        demo = next(project for project in projects if project.path == self.PROJECT_PATH)
        self.assertEqual(demo.name, "demo")
        self.assertIsNone(demo.filter_expression)
        project = ET.parse(self.REPO / self.PROJECT_PATH).getroot()
        references = {
            item.get("Include").replace("\\", "/") for item in project.iter("ProjectReference")
        }
        self.assertEqual(references, {
            "../../src/Meridian/Meridian.csproj",
            "../Meridian.TestSupport/Meridian.TestSupport.csproj",
        })
        self.assertFalse(list(project.iter("EnableDefaultCompileItems")))
        links = {item.get("Include").replace("\\", "/") for item in project.iter("Compile")}
        self.assertIn("../Meridian.Tests/TestCollections.cs", links)
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            path = Path(temporary) / "build.slnf"
            MODULE.write_build_solution_filter(projects, repo_root=self.REPO, filter_path=path)
            roots = json.loads(path.read_text(encoding="utf-8"))["solution"]["projects"]
            self.assertIn(self.PROJECT_PATH.replace("/", "\\"), roots)

    def test_demo_sources_have_exactly_one_compile_owner(self):
        directory = self.REPO / "tests/Meridian.Demo.Tests/Demo"
        expected = {
            "DemoWorkspaceGuardTests.cs", "DemoWorkspaceSeederTests.cs",
            "DemoWorkspaceSmokeTests.cs", "DemoWorkstationAssetTreeTests.cs",
        }
        self.assertEqual({source.name for source in directory.glob("*.cs")}, expected)
        self.assertFalse((self.REPO / "tests/Meridian.Tests/Demo").exists())
        for project in (self.REPO / "tests").glob("*/*.csproj"):
            for item in ET.parse(project).getroot().iter("Compile"):
                include = item.get("Include", "").replace("\\", "/")
                if include and "$(" not in include:
                    linked = {source.resolve() for source in project.parent.glob(include)}
                    self.assertFalse(linked.intersection(directory.glob("*.cs")),
                                     f"{project} links an already owned demo source")


class ExtractedUnitProjectTests(unittest.TestCase):
    """The first extracted suites stay independently buildable and in the full gate."""

    REPO = Path(__file__).resolve().parents[2]
    MIGRATED_FILES = {
        "Meridian.Contracts.UnitTests": (
            "Api/UiApiClientTests.cs DataProvenanceTests.cs "
            "FundStructureContractsJsonContextTests.cs InstrumentJournalContractCompatibilityTests.cs "
            "Integrity/Sha256DigestTests.cs Ledger/LedgerDimensionTagsTests.cs "
            "LedgerReconciliationContractCompatibilityTests.cs OperationalFinanceContractTests.cs "
            "Operations/OperationsOriginGuardTests.cs ProviderIntegrationContractsTests.cs "
            "ProviderIntegrationManifestIdentityTests.cs Text/TextPrimitivesTests.cs VerifiedOperationOutcomeTests.cs"
        ).split(),
        "Meridian.Core.UnitTests": (
            "BackoffTests.cs CircuitBreakerTests.cs Config/AppConfigJsonOptionsTests.cs "
            "Config/ConfigEnvironmentOverrideTests.cs Config/ConfigJsonSchemaGeneratorTests.cs "
            "Config/ConfigTemplateGeneratorTests.cs Config/ConfigValidationPipelineTests.cs "
            "Config/ConfigValidatorTests.cs Config/ConfigWatcherTests.cs Config/CredentialPlaceholderDetectorTests.cs "
            "Config/DataSourceKindConverterTests.cs Config/DefaultConfigPathResolverTests.cs "
            "Contracts/AppConfigDtoRoundTripTests.cs"
        ).split(),
    }

    def test_migrated_sources_have_exactly_one_compile_owner(self):
        for project_name, files in self.MIGRATED_FILES.items():
            subsystem = project_name.split(".")[1]
            directory = self.REPO / "tests" / project_name
            for relative in files:
                with self.subTest(project=project_name, source=relative):
                    relative_path = relative if relative.startswith("Contracts/") else subsystem + "/" + relative
                    source = directory / relative_path
                    self.assertTrue(source.is_file(), "migrated test must remain in the focused project")
                    self.assertFalse((self.REPO / "tests/Meridian.Tests" / relative_path).exists())
                    # SDK default Compile items own the source once; no link brings it back
                    # into the old assembly or another focused assembly.
                    for project in (self.REPO / "tests").glob("*/*.csproj"):
                        xml = ET.parse(project).getroot()
                        for compile_item in xml.iter("Compile"):
                            include = compile_item.get("Include", "").replace("\\", "/")
                            if include and "$(" not in include:
                                self.assertNotIn(source.resolve(), {
                                    item.resolve() for item in project.parent.glob(include)
                                }, f"{project} links an already owned migrated source")
                    self.assertRegex(source.read_text(encoding="utf-8-sig"),
                                     r"namespace Meridian\.Tests\." + relative_path.split("/")[0] + r"(?:[.;])")

    def test_unit_projects_keep_narrow_dependencies_and_default_compile_items(self):
        roster = {project.path: project for project in MODULE.parse_project_entries([])}
        for name in self.MIGRATED_FILES:
            with self.subTest(project=name):
                project_path = f"tests/{name}/{name}.csproj"
                self.assertIn(project_path, roster)
                self.assertIsNone(roster[project_path].filter_expression,
                                  "every test in a focused assembly must run")
                xml = ET.parse(self.REPO / project_path).getroot()
                references = [item.get("Include", "").replace("\\", "/") for item in xml.iter("ProjectReference")]
                source_name = name.removesuffix(".UnitTests")
                # The contracts compile into two assemblies; the second references only the first.
                sources = [source_name, "Meridian.Contracts.Workflows"] if source_name == "Meridian.Contracts" else [source_name]
                self.assertEqual(references, [f"../../src/{name}/{name}.csproj" for name in sources])
                self.assertFalse(list(xml.iter("EnableDefaultCompileItems")))
                self.assertFalse(any(item.get("Remove") for item in xml.iter("Compile")))
                self.assertTrue(any(item.text == "true" for item in xml.iter("IsTestProject")))

    def test_core_environment_collections_keep_serial_execution(self):
        xml = ET.parse(self.REPO / "tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj").getroot()
        self.assertIn("../Meridian.Tests/TestCollections.cs", [
            item.get("Include", "").replace("\\", "/") for item in xml.iter("Compile")])
        definition = (self.REPO / "tests/Meridian.Tests/TestCollections.cs").read_text()
        self.assertIn('[CollectionDefinition("Sequential", DisableParallelization = true)]', definition)

    def test_isolation_key_reaches_all_runner_commands(self):
        with tempfile.TemporaryDirectory(prefix="meridian isolated ", ignore_cleanup_errors=True) as temporary:
            root = Path(temporary)
            isolation_key = "local-cold-run-1"
            projects = [MODULE.TestProject("unit", "tests/unit.csproj")]
            expected = f"/p:MeridianBuildIsolationKey={isolation_key}"
            with patch.object(MODULE.subprocess, "run", side_effect=lambda command, **kwargs: (
                RunDotnetCiTestsTests.write_trx(command), subprocess.CompletedProcess(command, 0))[1]) as run:
                MODULE.run_builds(projects, configuration="Release", dry_run=False, isolation_key=isolation_key)
                MODULE.run_tests(projects, configuration="Release", test_filter="", results_dir=root / "results",
                                 dry_run=False, isolation_key=isolation_key)
            for invocation in run.call_args_list:
                self.assertIn(expected, invocation.args[0])
                self.assertFalse(any("ArtifactsPath=" in arg for arg in invocation.args[0]))
            with patch.object(MODULE, "write_build_solution_filter"), \
                    patch.object(MODULE.subprocess, "run", return_value=subprocess.CompletedProcess([], 0)) as run:
                MODULE.run_default_build(projects, repo_root=self.REPO, configuration="Release",
                                         results_dir=root / "grouped", dry_run=False, isolation_key=isolation_key)
                self.assertIn(expected, run.call_args.args[0])
                self.assertFalse(any("ArtifactsPath=" in arg for arg in run.call_args.args[0]))

    def test_isolation_key_rejects_path_escapes_and_reserved_names(self):
        for value in ("../outside", "/tmp/output", "a/b", "a\\b", "a b", "..", "con", "LPT1", "x" * 81):
            with self.subTest(key=value), self.assertRaises(MODULE.argparse.ArgumentTypeError):
                MODULE.build_isolation_properties(value)
        self.assertEqual(MODULE.build_isolation_properties(None), [])
        self.assertEqual(MODULE.build_isolation_properties("cold-run_1"),
                         ["/p:MeridianBuildIsolationKey=cold-run_1"])


class LinkedUnitProjectCoverageTests(unittest.TestCase):
    REPO = Path(__file__).resolve().parents[2]

    def test_linked_unit_suites_do_not_strand_service_backed_integration_tests(self):
        spec = importlib.util.spec_from_file_location(
            "linked_unit_integration_evidence", self.REPO / "build/scripts/ci/integration_evidence.py")
        evidence = importlib.util.module_from_spec(spec)
        assert spec.loader is not None
        spec.loader.exec_module(evidence)
        service_backed_projects = {suite["project"] for suite in evidence.SUITES.values()}
        main_project = "tests/Meridian.Tests/Meridian.Tests.csproj"
        self.assertIn(main_project, service_backed_projects)
        main_xml = ET.parse(self.REPO / main_project).getroot()

        for subsystem, item_name in (("Storage", "StorageCoreTestSource"),
                                     ("Execution", "ExecutionTestSource")):
            project = f"tests/Meridian.{subsystem}.Tests/Meridian.{subsystem}.Tests.csproj"
            manifest = self.REPO / "tests" / f"Meridian.{subsystem}.Tests" / f"{item_name}s.props"
            with self.subTest(project=project):
                self.assertNotIn(project, service_backed_projects)
                # Both assemblies use this item list: linked sources compile in the
                # focused suite and are removed from the service-backed main suite.
                self.assertIn(f"../Meridian.{subsystem}.Tests/{manifest.name}",
                              [item.get("Project") for item in main_xml.iter("Import")])
                self.assertIn(f"@({item_name})", [item.get("Remove") for item in main_xml.iter("Compile")])
                project_xml = ET.parse(self.REPO / project).getroot()
                self.assertIn(manifest.name, [item.get("Project") for item in project_xml.iter("Import")])
                self.assertTrue({f"@({item_name})", f"@({item_name}->Distinct())"}.intersection(
                    item.get("Include") for item in project_xml.iter("Compile")))

                def expand(patterns):
                    return {source.resolve() for pattern in patterns.split(";") if pattern
                            for source in manifest.parent.glob(
                                pattern.removeprefix("$(MSBuildThisFileDirectory)"))}

                sources = set()
                for item in ET.parse(manifest).getroot().iter(item_name):
                    sources.update(expand(item.get("Include", "")) - expand(item.get("Exclude", "")))
                    sources.difference_update(expand(item.get("Remove", "")))
                self.assertTrue(sources, "the ownership guard must inspect the linked sources")
                stranded = [source.relative_to(self.REPO).as_posix() for source in sorted(sources)
                            if re.search(r'\[\s*Trait\s*\(\s*"Category"\s*,\s*"Integration"\s*\)\s*\]',
                                         source.read_text(encoding="utf-8-sig"))]
                self.assertEqual(stranded, [],
                                 "integration sources must stay in the service-backed main assembly")


class UnitAggregateCommandTests(unittest.TestCase):
    REPO = Path(__file__).resolve().parents[2]
    DEFAULTS = [
        "tests/Meridian.Tests/Meridian.Tests.csproj",
        "tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj",
        "tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj",
    ]

    def run_make(self, target, *, project=None, fail_project=None):
        make = shutil.which("make")
        if make is None:
            self.skipTest("GNU Make is an optional wrapper and is not installed")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            directory = Path(temporary)
            stub = directory / "buildctl_stub.py"
            log = directory / "commands.jsonl"
            stub.write_text(
                "import json, os, sys\n"
                "from pathlib import Path\n"
                "with Path(os.environ['MERIDIAN_AGGREGATE_TEST_LOG']).open('a') as stream:\n"
                "    stream.write(json.dumps(sys.argv[1:]) + '\\n')\n"
                "project = sys.argv[sys.argv.index('--project') + 1]\n"
                "sys.exit(7 if project == os.environ.get('MERIDIAN_AGGREGATE_FAIL_PROJECT') else 0)\n",
                encoding="utf-8",
            )
            command = [make, "--no-print-directory", target,
                       f"BUILDCTL={shlex.quote(sys.executable)} {shlex.quote(str(stub))}"]
            if project is not None:
                command.append(f"TEST_PROJECT={project}")
            environment = os.environ | {"MERIDIAN_AGGREGATE_TEST_LOG": str(log)}
            if fail_project is not None:
                environment["MERIDIAN_AGGREGATE_FAIL_PROJECT"] = fail_project
            completed = subprocess.run(command, cwd=self.REPO, env=environment, capture_output=True, text=True)
            records = [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []
        return completed, records

    @staticmethod
    def projects(records):
        return [record[record.index("--project") + 1] for record in records]

    def test_make_unit_default_keeps_migrated_suites(self):
        completed, records = self.run_make("test-unit")
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(self.projects(records), self.DEFAULTS)
        self.assertTrue(all("Category!=Integration" in record for record in records))

    def run_ci_make(self, target, *, fail_project=None, fail_restore=False):
        make = shutil.which("make")
        if make is None or os.name == "nt":
            self.skipTest("Requires GNU Make and a POSIX executable stub")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            directory = Path(temporary)
            log = directory / "commands.jsonl"
            stub = directory / "dotnet"
            stub.write_text(
                "#!/usr/bin/env python3\n"
                "import json, os, sys\n"
                "from pathlib import Path\n"
                "command = sys.argv[1:]\n"
                "with Path(os.environ['MERIDIAN_AGGREGATE_TEST_LOG']).open('a') as stream:\n"
                "    stream.write(json.dumps(command) + '\\n')\n"
                "if command[0] == 'restore' and os.environ.get('MERIDIAN_AGGREGATE_FAIL_RESTORE'):\n"
                "    sys.exit(8)\n"
                "if command[0] == 'test':\n"
                "    directory = Path(command[command.index('--results-directory') + 1])\n"
                "    prefix = next(x.split('LogFilePrefix=')[1] for x in command if 'LogFilePrefix=' in x)\n"
                "    directory.mkdir(parents=True, exist_ok=True)\n"
                "    (directory / (prefix + '.trx')).write_text('<TestRun><Results><UnitTestResult testName=\"Example\" outcome=\"Passed\"/></Results></TestRun>')\n"
                "    sys.exit(7 if command[1] == os.environ.get('MERIDIAN_AGGREGATE_FAIL_PROJECT') else 0)\n",
                encoding="utf-8",
            )
            stub.chmod(0o755)
            runner_args = shlex.join([
                "--results-dir", str(directory / "results"),
                "--summary-output", str(directory / "summary.md"),
                "--json-output", str(directory / "summary.json"),
            ])
            environment = os.environ | {
                "PATH": str(directory) + os.pathsep + os.environ.get("PATH", ""),
                "MERIDIAN_AGGREGATE_TEST_LOG": str(log),
                "MERIDIAN_CI_TEST_MAX_PARALLEL": "1",
            }
            if fail_project is not None:
                environment["MERIDIAN_AGGREGATE_FAIL_PROJECT"] = fail_project
            if fail_restore:
                environment["MERIDIAN_AGGREGATE_FAIL_RESTORE"] = "1"
            completed = subprocess.run(
                [make, "--no-print-directory", target, f"DOTNET_CI_TEST_ARGS={runner_args}"],
                cwd=self.REPO, env=environment, capture_output=True, text=True,
            )
            records = [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []
        return completed, records

    def test_make_test_and_pre_pr_run_every_ci_shard(self):
        for target in ("test", "pre-pr"):
            with self.subTest(target=target):
                completed, records = self.run_ci_make(target)
                self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
                self.assertEqual(records[0][0], "format" if target == "pre-pr" else "restore")
                restore_index = next(i for i, record in enumerate(records) if record[0] == "restore")
                build_index = next(i for i, record in enumerate(records) if record[0] == "build")
                self.assertLess(restore_index, build_index)
                tests = [record for record in records if record[0] == "test"]
                self.assertEqual([record[1] for record in tests],
                                 [path for _, path, _ in MODULE.DEFAULT_TEST_PROJECTS])
                self.assertEqual([next(value.split("LogFilePrefix=")[1] for value in record
                                       if "LogFilePrefix=" in value) for record in tests],
                                 [name for name, _, _ in MODULE.DEFAULT_TEST_PROJECTS])
                self.assertTrue(all("Category!=Integration&Category!=Performance" in
                                    record[record.index("--filter") + 1] for record in tests))

    def test_make_test_stops_when_restore_fails(self):
        completed, records = self.run_ci_make("test", fail_restore=True)
        self.assertNotEqual(completed.returncode, 0)
        self.assertEqual([record[0] for record in records], ["restore"])

    def test_make_verify_fast_delegates_to_canonical_lane(self):
        make = shutil.which("make")
        if make is None:
            self.skipTest("GNU Make is not installed")
        completed = subprocess.run([make, "-n", "verify-fast"], cwd=self.REPO,
                                   capture_output=True, text=True)
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(completed.stdout.strip(), "bash scripts/ci.sh --lane verify-fast")

    def test_make_custom_project_remains_focused(self):
        override = "tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj"
        completed, records = self.run_make("test-unit", project=override)
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual(self.projects(records), [override])

    def test_make_aggregate_reports_failure_after_attempting_all_ci_shards(self):
        completed, records = self.run_ci_make("test", fail_project=self.DEFAULTS[1])
        self.assertNotEqual(completed.returncode, 0)
        self.assertEqual([record[1] for record in records if record[0] == "test"],
                         [path for _, path, _ in MODULE.DEFAULT_TEST_PROJECTS])

    def run_local_quality(self, *, project=None, fail_project=None):
        powershell = shutil.which("pwsh")
        if powershell is None:
            self.skipTest("PowerShell is not installed")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            directory = Path(temporary)
            harness = directory / "local-quality-harness.ps1"
            log = directory / "commands.jsonl"
            harness.write_text('''$ErrorActionPreference = "Stop"
function global:dotnet {
    $record = @($args)
    Add-Content -LiteralPath $env:MERIDIAN_AGGREGATE_TEST_LOG -Value (ConvertTo-Json -Compress -InputObject $record)
    $global:LASTEXITCODE = if ($record[1] -eq $env:MERIDIAN_AGGREGATE_FAIL_PROJECT) { 7 } else { 0 }
}
$parameters = @{
    DotnetTestFilter = "FullyQualifiedName~Meridian.Tests.Contracts"
    SkipDotnetFormat = $true
    SkipWarningSuppressionCheck = $true
    SkipDashboardTests = $true
    SkipDashboardBuild = $true
    SkipSecretScan = $true
}
if ($env:MERIDIAN_AGGREGATE_PROJECT) { $parameters.DotnetTestProject = $env:MERIDIAN_AGGREGATE_PROJECT }
& $env:MERIDIAN_LOCAL_QUALITY_SCRIPT @parameters
''', encoding="utf-8")
            environment = os.environ | {
                "MERIDIAN_AGGREGATE_TEST_LOG": str(log),
                "MERIDIAN_AGGREGATE_PROJECT": project or "",
                "MERIDIAN_AGGREGATE_FAIL_PROJECT": fail_project or "",
                "MERIDIAN_LOCAL_QUALITY_SCRIPT": str(self.REPO / "scripts/dev/run-local-quality.ps1"),
            }
            completed = subprocess.run([powershell, "-NoLogo", "-NoProfile", "-NonInteractive", "-File", str(harness)],
                                       cwd=self.REPO, env=environment, capture_output=True, text=True)
            records = [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []
        return completed, records

    def test_local_quality_default_filter_reaches_migrated_suites(self):
        completed, records = self.run_local_quality()
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual([record[1] for record in records], self.DEFAULTS)
        self.assertTrue(all("FullyQualifiedName~Meridian.Tests.Contracts" in record for record in records))

    def test_local_quality_explicit_project_remains_focused(self):
        override = "tests/Meridian.Core.UnitTests/Meridian.Core.UnitTests.csproj"
        completed, records = self.run_local_quality(project=override)
        self.assertEqual(completed.returncode, 0, completed.stdout + completed.stderr)
        self.assertEqual([record[1] for record in records], [override])

    def test_local_quality_aggregate_propagates_failure(self):
        completed, records = self.run_local_quality(fail_project=self.DEFAULTS[1])
        self.assertNotEqual(completed.returncode, 0)
        self.assertEqual([record[1] for record in records], self.DEFAULTS[:2])


if __name__ == "__main__":
    unittest.main()
